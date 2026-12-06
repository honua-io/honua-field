#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc.
# SPDX-License-Identifier: Apache-2.0
"""Check Android timing and process attribution against stable dumpsys examples."""
import io
import hashlib
import json
from pathlib import Path
import re
import runpy
import subprocess
import tempfile
import unittest
from unittest.mock import Mock, patch

from PIL import Image

capture = runpy.run_path(str(Path(__file__).with_name("check-offline-mapview-capture.py")))
PACKAGE = capture["PACKAGE"]


class Device:
    def __init__(self):
        self.frame = 0

    def shell(self, *args):
        if args == ("dumpsys", "gfxinfo", PACKAGE, "reset"):
            return ""
        if args[0].startswith("log -t FieldGesture "):
            self.frame += 1
            self.token = re.search(r"FieldGesture (\w+)-start", args[0])[1]
            return ""
        if args[0] == "logcat":
            return (f"{self.frame}.100000 12 12 I FieldGesture: {self.token}-start\n"
                    f"{self.frame}.650000 12 12 I FieldGesture: {self.token}-end")
        if args == ("dumpsys", "gfxinfo", PACKAGE, "framestats"):
            base = self.frame * 1_000_000_000
            block = "Flags,IntendedVsync,FrameCompleted\n" + "\n".join(
                f"0,{base + i * 10_000_000},{base + i * 10_000_000 + 5_000_000}" for i in [0, 20, 21, 22, 23, 80]
            )
            return f"---PROFILEDATA---\n{block}\n---PROFILEDATA---\n" * 2
        if args[0] == "ps":
            return f"""PID PPID NAME ARGS
100 1 {PACKAGE} {PACKAGE}
250 1 com.android.webview:sandboxed_process0 --type=renderer
251 100 com.android.webview:privileged_process0 --type=gpu-process
350 1 com.android.webview:sandboxed_process1 --type=renderer"""
        if args == ("dumpsys", "activity", "services"):
            return f"""  * ServiceRecord{{...}}
    app=ProcessRecord{{abcd 250:com.android.webview:sandboxed_process0/u0i0}}
    Client AppBindRecord{{def ProcessRecord{{aaa 100:{PACKAGE}/u0a123}}}}
  * ServiceRecord{{...}}
    app=ProcessRecord{{dcba 350:com.android.webview:sandboxed_process1/u0i1}}
    Client AppBindRecord{{fed ProcessRecord{{bbb 99:other.app/u0a123}}}}
"""
        if args[:3] == ("dumpsys", "meminfo", "-s") and args[3] in {"250", "251"}:
            return "TOTAL PSS: 1,234"
        if args == ("dumpsys", "meminfo"):
            return ""
        raise AssertionError(args)


class DeviceMetricsTests(unittest.TestCase):
    def test_standalone_retains_primary_failure_when_final_screenshot_fails(self):
        def adb(command, **kwargs):
            args = command[3:]
            if args == ["shell", "getprop", "ro.kernel.qemu"]:
                return b"1"
            if args[:3] == ["shell", "cmd", "connectivity"]:
                raise subprocess.CalledProcessError(31, command, stderr=b"offline denied")
            if args == ["exec-out", "screencap", "-p"]:
                raise subprocess.TimeoutExpired(command, 120, stderr=b"screenshot unavailable")
            return b""

        script = str(Path(__file__).with_name("run-installed-android-basemap.py"))
        with tempfile.TemporaryDirectory() as scratch:
            report = Path(scratch)
            apk = report / "test.apk"
            apk.write_bytes(b"fixture")
            argv = [script, "--previous", str(apk), "--candidate", str(apk), "--report", scratch, "--profile", "test"]
            with (patch("sys.argv", argv), patch("subprocess.check_output", side_effect=adb),
                  patch("sys.stderr", new_callable=io.StringIO) as stderr, self.assertRaises(SystemExit) as failure):
                runpy.run_path(script, run_name="__main__")
            evidence = json.loads((report / "results.json").read_text())
            self.assertIn("offline denied", str(failure.exception))
            self.assertIn("offline denied", evidence["error"])
            self.assertIn("screenshot unavailable", stderr.getvalue())
            self.assertIn("screenshot unavailable", evidence["screenshotError"])

    def test_standalone_reports_nonzero_pipeline_and_partial_utf8(self):
        device = Mock()
        device.shell.side_effect = [
            subprocess.CalledProcessError(23, ["adb", "shell"], output=b"copy\xff", stderr=b"x" * 4095 + "é".encode()),
            "",
        ]
        with self.assertRaises(subprocess.CalledProcessError) as failure:
            capture["basemap"]["write_private"](device, "cat > fixture", b"fixture")
        detail = capture["basemap"]["error_detail"](failure.exception)
        self.assertIn("exit status 23", detail)
        self.assertIn(r"copy\\xff", detail)
        self.assertIn("x" * 4095 + r"\\xc3", detail)
        self.assertEqual(("rm", "-f"), device.shell.call_args.args[:2])

    def test_staging_reports_original_timeout_and_remote_cleanup_failure(self):
        device = Mock()
        stalled = subprocess.TimeoutExpired(["adb", "push"], 120, output=b"copying", stderr=b"device offline")
        device.adb.side_effect = stalled
        for cleanup_error in (None, subprocess.CalledProcessError(1, ["rm"], stderr=b"read-only")):
            with self.subTest(cleanup_error=cleanup_error):
                device.shell.side_effect = cleanup_error
                with self.assertRaises((subprocess.TimeoutExpired, RuntimeError)) as failure:
                    capture["basemap"]["write_private"](device, "cat > fixture", b"fixture")
                detail = capture["error_detail"](failure.exception)
                self.assertIn("timed out after 120", detail)
                self.assertIn("stdout='copying'", detail)
                self.assertIn("stderr='device offline'", detail)
                if cleanup_error:
                    self.assertIn("remote cleanup failed", detail)
                    self.assertIn("stderr='read-only'", detail)
                else:
                    self.assertIs(failure.exception, stalled)

    def test_malformed_device_digest_keeps_raw_evidence(self):
        class MalformedOutput:
            def shell(self, *args):
                return "sha256sum: inaccessible file"

        seed = capture["basemap"]["seed_legacy"]
        evidence = {}
        with patch.dict(seed.__globals__, {"write_private": lambda *args: None}):
            with self.assertRaisesRegex(RuntimeError, "Malformed sha256sum"):
                seed(MalformedOutput(), b"fixture", evidence=evidence)
        self.assertEqual("sha256sum: inaccessible file", evidence["invalidSha256Output"])
        self.assertEqual(121, len(evidence["expectedSha256ByTile"]))

    def test_visible_fixture_identity_excludes_pixels_outside_map(self):
        basemap = capture["basemap"]
        markers = basemap["fixture_markers"]()
        first, second = list(markers)[:2]
        canvas = Image.new("RGB", (512, 256))
        for i, key in enumerate([first, second]):
            data = basemap["solid_png"](basemap["LEGACY_COLOR"], markers[key])
            with Image.open(io.BytesIO(data)) as tile:
                canvas.paste(tile, (i * 256, 0))
        observed = capture["observe_pixels"](canvas, (256, 0, 512, 256), markers)
        self.assertEqual(61440, observed["seededPixels"])
        self.assertEqual({second: 4096}, observed["renderedTilePixels"])

    def test_rejects_sqlite_rows_for_different_visible_coordinates(self):
        source = hashlib.sha256(capture["basemap"]["LEGACY_TEMPLATE"].encode()).hexdigest().upper()
        fixture = {"onDeviceSha256ByTile": {"12/1/2.png": "hash"}}
        rows = [{"source": source, "tile": "12/1/2.png", "sha256": "hash"}]
        capture["verified_sqlite_tiles"](rows, fixture, ["12/1/2.png"])
        with self.assertRaisesRegex(RuntimeError, "12/3/2.png"):
            capture["verified_sqlite_tiles"](rows, fixture, ["12/3/2.png"])

    def test_failed_postinstall_probe_preserves_apk_digest_and_cleanup_error(self):
        class PostinstallFailure:
            def __init__(self, cleanup_fails):
                self.installed = False
                self.cleanup_fails = cleanup_fails

            def install(self, apk, *, verify_run_as):
                self.installed = True
                self.sha = hashlib.sha256(apk.read_bytes()).hexdigest()

            def shell(self, *args):
                if args[:3] == ("pm", "list", "packages") and self.installed:
                    return f"package:{PACKAGE}"
                if args[:2] == ("pm", "path"):
                    return "package:/data/app/base.apk"
                if args[0] == "sha256sum":
                    return self.sha + "  /data/app/base.apk"
                if args == ("am", "get-current-user"):
                    return "0"
                if args == ("run-as", PACKAGE, "id"):
                    raise subprocess.CalledProcessError(1, args, output=b"device message", stderr=b"run-as denied")
                return ""

            def adb(self, *args):
                if args == ("uninstall", PACKAGE):
                    if self.cleanup_fails:
                        raise RuntimeError("uninstall failed")
                    self.installed = False

        exercise = capture["exercise"]
        for cleanup_fails in (False, True):
            with self.subTest(cleanup_fails=cleanup_fails), tempfile.TemporaryDirectory() as tmp:
                device, result = PostinstallFailure(cleanup_fails), {}
                directory = Path(tmp)
                apk = directory / "field.apk"
                apk.write_bytes(b"test")
                with patch.dict(exercise.__globals__["geometry"], {"snapshot": Mock(side_effect=RuntimeError("no screenshot"))}):
                    with self.assertRaises(subprocess.CalledProcessError):
                        exercise(device, apk, directory / "report", False, result)
                self.assertIn("exit status 1", result["error"])
                self.assertIn("stdout='device message'", result["error"])
                self.assertIn("stderr='run-as denied'", result["error"])
                self.assertEqual({"androidUser": "0"}, json.loads((directory / "report/fixture.json").read_text()))
                self.assertEqual(device.sha, result["installedApkSha256"])
                self.assertEqual(cleanup_fails, device.installed)
                self.assertEqual("uninstall failed" if cleanup_fails else None, result.get("cleanupError"))

    def test_baseline_failure_still_exercises_clean_candidate(self):
        class CleanDevice:
            def shell(self, *args):
                return ""

        attempted = []

        def exercise(device, apk, directory, candidate, result):
            attempted.append(apk)
            if not candidate:
                raise ValueError("baseline failed")
            result["performance"] = {"frames": 3}

        compare = capture["compare_variants"]
        report = {}
        with tempfile.TemporaryDirectory() as tmp, patch.dict(compare.__globals__, {"exercise": exercise}):
            with self.assertRaisesRegex(RuntimeError, "baseline failed"):
                compare(CleanDevice(), [("legacy", "legacy.apk"), ("mapview", "mapview.apk")], Path(tmp), report)
        self.assertEqual(["legacy.apk", "mapview.apk"], attempted)
        self.assertFalse(report["legacy"]["passed"])
        self.assertTrue(report["mapview"]["passed"])
        self.assertEqual({"frames": 3}, report["mapview"]["performance"])

    def test_counts_distinct_frames_over_full_swipes_including_leading_and_trailing_stalls(self):
        with tempfile.TemporaryDirectory() as tmp:
            result = capture["sample_gestures"](Device(), Path(tmp), "pan", (10, 20), (60, 50))
            self.assertEqual(6, len(list(Path(tmp).glob("pan-*-framestats.txt"))))
        self.assertEqual([4] * 6, result["framesPerGesture"])
        self.assertEqual(24, result["sampledWindowFrames"])
        self.assertAlmostEqual(4 / 0.55, result["windowFramesPerSecond"])
        self.assertEqual([1_100_000_000, 1_650_000_000], result["gestureMonotonicNs"][0])
        self.assertEqual(5.0, result["p95WindowFrameMs"])
        self.assertEqual(0, result["jankyWindowFrames"])
        self.assertEqual(0.0, result["windowJankPercent"])
        self.assertNotIn("gfxinfoJankPercent", result)

    def test_reports_window_and_gfxinfo_jank_percentages(self):
        class JankyDevice(Device):
            def shell(self, *args):
                if args == ("dumpsys", "gfxinfo", PACKAGE, "framestats"):
                    base = self.frame * 1_000_000_000
                    # 2 frames at 5 ms (smooth), 2 frames at 25 ms (janky > 16.67 ms)
                    rows = [
                        (20, 5_000_000),
                        (21, 25_000_000),
                        (22, 5_000_000),
                        (23, 25_000_000),
                    ]
                    block = "Flags,IntendedVsync,FrameCompleted\n" + "\n".join(
                        f"0,{base + i * 10_000_000},{base + i * 10_000_000 + dur}" for i, dur in rows
                    )
                    return ("Total frames rendered: 4\nJanky frames: 2 (50.00%)\n"
                            f"---PROFILEDATA---\n{block}\n---PROFILEDATA---\n")
                return super().shell(*args)

        with tempfile.TemporaryDirectory() as tmp:
            result = capture["sample_gestures"](JankyDevice(), Path(tmp), "pan", (10, 20), (60, 50))
        self.assertEqual(24, result["sampledWindowFrames"])
        self.assertEqual(12, result["jankyWindowFrames"])
        self.assertEqual(50.0, result["windowJankPercent"])
        self.assertEqual(25.0, result["p95WindowFrameMs"])
        self.assertEqual(24, result["gfxinfoTotalFrames"])
        self.assertEqual(12, result["gfxinfoJankyFrames"])
        self.assertEqual(50.0, result["gfxinfoJankPercent"])

    def test_includes_full_duration_of_zero_frame_swipe(self):
        class StalledDevice(Device):
            def shell(self, *args):
                if self.frame == 3 and args[-1] == "framestats":
                    return "---PROFILEDATA---\nFlags,IntendedVsync,FrameCompleted,\n---PROFILEDATA---"
                return super().shell(*args)

        with tempfile.TemporaryDirectory() as tmp:
            result = capture["sample_gestures"](StalledDevice(), Path(tmp), "pan", (10, 20), (60, 50))
        self.assertEqual([4, 4, 0, 4, 4, 4], result["framesPerGesture"])
        self.assertAlmostEqual(20 / 3.3, result["windowFramesPerSecond"])

    def test_rejects_missing_and_malformed_profile(self):
        invalid_rows = ("garbled", "0,,", "0,123,no-timestamp", "1,malformed,215")
        profile = "---PROFILEDATA---\nFlags,IntendedVsync,FrameCompleted,\n{}\n---PROFILEDATA---"
        for dump in ("", "---PROFILEDATA---", "---PROFILEDATA---\nFlags,OtherColumn\n---PROFILEDATA---",
                     *(profile.format(row) for row in invalid_rows)):
            with self.subTest(dump=dump), self.assertRaises(RuntimeError):
                capture["frame_timings"](dump)

    def test_only_counts_process_memory_with_evidence_of_field_ownership(self):
        with tempfile.TemporaryDirectory() as tmp:
            result = capture["webview_processes"](Device(), Path(tmp))
        self.assertEqual([], result["attributionLimits"])
        renderer, gpu, unrelated = result["processes"]
        self.assertEqual(("renderer", "Field service binding", 1234),
                         (renderer["role"], renderer["attribution"], renderer["pssKiB"]))
        self.assertEqual(("gpu", "Field child process", 1234), (gpu["role"], gpu["attribution"], gpu["pssKiB"]))
        self.assertIsNone(unrelated["pssKiB"])

    def test_explicitly_records_when_android_exposes_no_renderer_or_gpu(self):
        class EmptyDevice:
            def shell(self, *args):
                return ""

        with tempfile.TemporaryDirectory() as tmp:
            result = capture["webview_processes"](EmptyDevice(), Path(tmp))
        self.assertEqual([], result["processes"])
        self.assertEqual(2, len(result["attributionLimits"]))

    def test_isolated_process_falls_back_to_its_own_pss_only(self):
        class IsolatedDevice(Device):
            def shell(self, *args):
                if args == ("dumpsys", "meminfo"):
                    return ("Total RSS by process:\n 9,999K: com.android.webview:sandboxed_process0 (pid 250)\n\n"
                            "Total PSS by process:\n 6,789K: com.android.webview:sandboxed_process0:service (pid 250)\n"
                            " 7,000K: unrelated.app (pid 251)\n"
                            " 4,000K: com.android.webview:sandboxed_process1 (pid 350)\n\n"
                            "Total PSS by OOM adjustment:\n 8,888K: com.android.webview:sandboxed_process0 (pid 250)\n")
                if args[:3] == ("dumpsys", "meminfo", "-s"):
                    return "Applications Memory Usage (in Kilobytes):"
                return super().shell(*args)

        with tempfile.TemporaryDirectory() as tmp:
            result = capture["webview_processes"](IsolatedDevice(), Path(tmp))
        self.assertEqual([6789, None, None], [entry["pssKiB"] for entry in result["processes"]])


if __name__ == "__main__":
    unittest.main()
