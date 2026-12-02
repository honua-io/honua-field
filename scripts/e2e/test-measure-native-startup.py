#!/usr/bin/env python3
import runpy
import unittest
from pathlib import Path


driver = runpy.run_path(str(Path(__file__).with_name("measure-native-startup.py")))
observe = driver["observe"]
window = "io.honua.collect/crc1234.MainActivity"


def probe(stamps=(10, 20, 30, 60, 110)):
    return "\n".join([f"INSTRUMENTATION_RESULT: {name}={value}" for name, value in zip(driver["STAGES"], stamps)]
                     + ["INSTRUMENTATION_CODE: -1"])


def profile(name, rows):
    return (f"Window: {name}\n---PROFILEDATA---\nFlags,IntendedVsync,FrameCompleted,\n"
            + "\n".join(rows) + "\n---PROFILEDATA---\n")


class StartupTests(unittest.TestCase):
    def test_only_unique_complete_main_window_frames_after_verified_count(self):
        raw = profile("Launcher", ["0,30,31", "0,32,33"]) + profile(window, [
            "0,10,40", "1,31,38", "0,32,46", "0,32,48", "0,50,59", "0,61,75", "0,70,200"])
        result = observe(probe(), raw, window)
        self.assertEqual(result["observedFrameCount"], 3)
        self.assertEqual(result["completedFramesNs"], [(32, 48), (50, 59)])
        self.assertEqual(result["launcherToSecondCompletedFrameMs"], 49 / 1e6)
        self.assertFalse(result["secondFrameAtOrAfterProbePress"])

    def test_marks_controlled_repaints(self):
        result = observe(probe(), profile(window, ["0,50,55", "0,70,80"]), window)
        self.assertTrue(result["secondFrameAtOrAfterProbePress"])

    def test_rejects_unfinished_observation_or_invalid_stages(self):
        for raw in (probe().replace("CODE: -1", "CODE: 0"), probe((10, 20, 30, 60)),
                    probe((10, 20, 60, 30, 110)), probe() + "\nINSTRUMENTATION_RESULT: countNs=50"):
            with self.subTest(raw=raw), self.assertRaises(ValueError):
                observe(raw, profile(window, []), window)

    def test_other_windows_and_one_frame_do_not_pass(self):
        with self.assertRaisesRegex(ValueError, "two complete"):
            observe(probe(), profile("Launcher", ["0,35,50"]) + profile(window, ["0,40,42"]), window)


if __name__ == "__main__":
    unittest.main()
