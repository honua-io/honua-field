// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

namespace Honua.Field.App.Capture;

internal static class CaptureTiming
{
    // Enable for an installed benchmark with adb shell setprop log.tag.FieldCapturePerf DEBUG.
    // Emit fixed stage names only. Android's log buffer timestamps app and input events on one clock.
    [System.Diagnostics.Conditional("ANDROID")]
    internal static void Mark(string stage)
    {
#if ANDROID
        const string tag = "FieldCapturePerf";
        if (Android.Util.Log.IsLoggable(tag, Android.Util.LogPriority.Debug))
        {
            Android.Util.Log.Debug(tag, stage);
        }
#endif
    }
}
