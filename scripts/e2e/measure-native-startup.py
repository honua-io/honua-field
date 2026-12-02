#!/usr/bin/env python3
"""Time five offline process-cold launcher-to-local-Outbox journeys on a disposable Android emulator."""
import argparse
from contextlib import ExitStack
import csv
import json
from pathlib import Path
import re
import runpy
import statistics

HERE = Path(__file__).resolve().parent
capture = runpy.run_path(str(HERE / "measure-native-capture.py"))
installed = runpy.run_path(str(HERE / "run-installed-published-android-upgrade.py"))["installed"]
Android, PACKAGE, tap = (capture[k] for k in ("Android", "PACKAGE", "tap"))
HELPER = "io.honua.fixtureinput"
HEADER = "Outbox 1 · Conflicts 0 · Sent 0 · Failed 0"
STAGES = ("launchNs", "captureNs", "countNs", "pressNs", "endNs")


def observe(probe, gfxinfo, launcher):
    if not re.search(r"^INSTRUMENTATION_CODE: -1$", probe, re.M):
        raise ValueError("Startup observation did not complete: " + probe)
    stamps = []
    for stage in STAGES:
        matches = re.findall(rf"^INSTRUMENTATION_RESULT: {stage}=(\d+)$", probe, re.M)
        if len(matches) != 1:
            raise ValueError("Missing or duplicate timing stage " + stage)
        stamps.append(int(matches[0]))
    if stamps != sorted(stamps) or stamps[0] <= 0:
        raise ValueError("Invalid device monotonic timestamps")
    launch, opened, count, press, end = stamps
    frame_ends = {}
    parts = gfxinfo.split("---PROFILEDATA---")
    if len(parts) % 2 != 1:
        raise ValueError("Incomplete gfxinfo window profile")
    for meta, data in zip(parts[::2], parts[1::2]):
        windows = re.findall(r"^Window: (.+)$", meta, re.M)
        if not windows or windows[-1].strip() != launcher:
            continue
        rows = csv.DictReader(data.strip().splitlines())
        for row in rows:
            flags, start, finish = (int(row[k]) for k in ("Flags", "IntendedVsync", "FrameCompleted"))
            if flags == 0 and count <= start < finish <= end:
                frame_ends[start] = max(frame_ends.get(start, 0), finish)
    if len(frame_ends) < 2:
        raise ValueError(f"Expected two complete {launcher} frames after the saved count, got {len(frame_ends)}")
    first, second = sorted(frame_ends.items(), key=lambda pair: pair[1])[:2]
    return {
        "launcherToCaptureMs": (opened - launch) / 1e6,
        "captureToVerifiedOutboxMs": (count - opened) / 1e6,
        "launcherToVerifiedOutboxMs": (count - launch) / 1e6,
        "launcherToSecondCompletedFrameMs": (second[1] - launch) / 1e6,
        "secondFrameAtOrAfterProbePress": second[0] >= press,
        "observedFrameCount": len(frame_ends),
        "completedFramesNs": [first, second],
    }


def seed(device):
    device.launch()
    tap(device, ["Sample Inspection Demo"], scroll=True)
    tap(device, ["site_name"])
    device.shell("input", "text", "ColdStartFixture")
    device.element("ColdStartFixture")
    device.shell("input", "keyevent", "4")
    tap(device, ["status"])
    tap(device, ["New"])
    tap(device, ["Submit"])
    tap(device, ["Sync"])

    def saved(root):
        ids = capture["visible_outbox_ids"](root, HEADER)
        return next(iter(ids)) if len(ids) == 1 else None

    return device.screen(saved, "one persisted offline form and its local pending count")


def is_installed(device, package):
    return f"package:{package}" in device.shell("pm", "list", "packages", "-u", package).splitlines()


def uninstall(device, package):
    if is_installed(device, package):
        device.adb("uninstall", package)


def run(args):
    device = Android(args.adb, args.serial)
    if device.shell("getprop", "ro.kernel.qemu") != "1" or any(is_installed(device, p) for p in (PACKAGE, HELPER)):
        raise RuntimeError("Select a dedicated emulator with neither Field nor the fixture helper installed")
    airplane = device.shell("settings", "get", "global", "airplane_mode_on")
    args.output.mkdir(parents=True, exist_ok=True)
    report = {
        "device": device.shell("getprop", "ro.build.fingerprint"),
        "abi": device.shell("getprop", "ro.product.cpu.abi"),
        "clock": "Android CLOCK_MONOTONIC nanoseconds across launcher dispatch, UI observation and HWUI",
        "path": "launcher > Capture > tapped Sync tab > local count and saved ID > two completed MainActivity frames",
        "trials": [],
    }

    def persist():
        (args.output / "startup.json").write_text(json.dumps(report, indent=2) + "\n")

    with ExitStack() as cleanup:
        cleanup.callback(capture["set_airplane_mode"], device, airplane == "1")
        for path, package in ((args.apk, PACKAGE), (args.helper, HELPER)):
            cleanup.callback(uninstall, device, package)
            device.install(path, verify_run_as=False)
        report["installedApp"] = installed(device, args.apk)
        launcher = device.shell("cmd", "package", "resolve-activity", "--brief", "-a", "android.intent.action.MAIN",
                                "-c", "android.intent.category.LAUNCHER", PACKAGE).splitlines()[-1]
        if not re.fullmatch(r"io\.honua\.collect/[A-Za-z0-9_.$]+", launcher):
            raise ValueError("Could not resolve the Field launcher")
        report["launcher"] = launcher
        capture["set_airplane_mode"](device, True)
        persist()
        try:
            record = report["recordId"] = seed(device)
            order = ["late", "early"] + ["early", "late", "late", "early"] * 3
            for trial, mode in enumerate(order, 1):
                print(f"Process-cold offline launch {trial}/{len(order)} ({mode})", flush=True)
                device.shell("setprop", "log.tag.FieldEarlyStore", "DEBUG" if mode == "early" else "WARN")
                device.shell("input", "keyevent", "KEYCODE_HOME")
                device.shell("am", "force-stop", PACKAGE)
                if device.shell("pidof " + PACKAGE + " || true"):
                    raise RuntimeError("Field continued running after force-stop")
                device.adb("logcat", "-c")
                result = device.shell("am", "instrument", "-w", "-e", "record", record, "-e", "launcher", launcher,
                                      HELPER + "/.StartupProbe")
                (args.output / f"probe-{trial}.txt").write_text(result)
                frames = device.shell("dumpsys", "gfxinfo", PACKAGE, "framestats")
                (args.output / f"frames-{trial}.txt").write_text(frames)
                profile = device.adb("logcat", "-d", "-v", "monotonic", "-s", "FieldStartupStage:I").decode()
                (args.output / f"stages-{trial}.txt").write_text(profile)
                required = ["window-entry-" + mode, "loaded", "store-start", "store-ready", "shell-start", "shell-installed"]
                if any(sum(line.strip().endswith(stage) for line in profile.splitlines()) != 1 for stage in required):
                    raise ValueError("Startup stage marker missing or duplicate: " + profile)
                report["trials"].append(dict(observe(result, frames, launcher), mode=mode, trial=trial,
                                             warmup=trial <= 2))
                persist()
            report["medianMs"] = {
                mode: {k: statistics.median(t[k] for t in report["trials"]
                                            if t["mode"] == mode and not t["warmup"])
                       for k in report["trials"][0] if k.endswith("Ms")}
                for mode in ("early", "late")
            }
            persist()
        except Exception:
            (args.output / "failure.png").write_bytes(device.adb("exec-out", "screencap", "-p"))
            (args.output / "failure-logcat.txt").write_bytes(device.adb("logcat", "-d", "-t", "1000"))
            raise


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adb", default="adb")
    parser.add_argument("--serial", required=True)
    parser.add_argument("--apk", type=Path, required=True)
    parser.add_argument("--helper", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    run(parser.parse_args())
