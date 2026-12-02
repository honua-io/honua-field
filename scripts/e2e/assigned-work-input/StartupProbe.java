package io.honua.fixtureinput;

import android.app.Instrumentation;
import android.app.UiAutomation;
import android.graphics.Rect;
import android.os.Bundle;
import android.os.ParcelFileDescriptor;
import android.os.SystemClock;
import android.view.InputDevice;
import android.view.MotionEvent;
import android.view.accessibility.AccessibilityNodeInfo;

import java.io.BufferedReader;
import java.io.InputStreamReader;

/** External release-APK observer. All timestamps share gfxinfo's CLOCK_MONOTONIC. */
public class StartupProbe extends Instrumentation {
    private static final String HEADER = "Outbox 1 · Conflicts 0 · Sent 0 · Failed 0";
    private Bundle args;
    private UiAutomation ui;

    public void onCreate(Bundle args) {
        super.onCreate(args);
        this.args = args;
        start();
    }

    private AccessibilityNodeInfo find(AccessibilityNodeInfo root, String label) {
        if (root == null || !"io.honua.collect".equals(String.valueOf(root.getPackageName()))) return null;
        for (var node : root.findAccessibilityNodeInfosByText(label)) {
            if (node.isVisibleToUser() && (label.equalsIgnoreCase(String.valueOf(node.getText())) ||
                    label.equalsIgnoreCase(String.valueOf(node.getContentDescription())))) return node;
        }
        return null;
    }

    private AccessibilityNodeInfo await(String label, String alsoVisible) {
        long until = SystemClock.uptimeMillis() + 45_000;
        do {
            var root = ui.getRootInActiveWindow();
            var control = find(root, label);
            if (control != null && find(root, alsoVisible) != null) return control;
            SystemClock.sleep(20);
        } while (SystemClock.uptimeMillis() < until);
        throw new IllegalStateException("Missing visible Field controls: " + label + " / " + alsoVisible);
    }

    private void gesture(AccessibilityNodeInfo button, int endAction, long holdMs) {
        Rect bounds = new Rect();
        button.getBoundsInScreen(bounds);
        if (bounds.isEmpty()) throw new IllegalStateException("Control has empty bounds");
        long down = SystemClock.uptimeMillis();
        for (int action : new int[] {MotionEvent.ACTION_DOWN, endAction}) {
            MotionEvent event = MotionEvent.obtain(down, SystemClock.uptimeMillis(), action,
                    bounds.centerX(), bounds.centerY(), 0);
            event.setSource(InputDevice.SOURCE_TOUCHSCREEN);
            try {
                if (!ui.injectInputEvent(event, true)) throw new IllegalStateException("Input rejected");
            } finally {
                event.recycle();
            }
            if (action == MotionEvent.ACTION_DOWN) SystemClock.sleep(holdMs);
        }
    }

    public void onStart() {
        Bundle result = new Bundle();
        try {
            String launcher = args.getString("launcher", "");
            String record = args.getString("record", "");
            if (!launcher.matches("io\\.honua\\.collect/[A-Za-z0-9_.$]+") || !record.matches("[0-9a-f]{32}"))
                throw new IllegalArgumentException("Invalid launch component or record ID");
            ui = getUiAutomation();
            result.putLong("launchNs", System.nanoTime());
            try (var input = new ParcelFileDescriptor.AutoCloseInputStream(ui.executeShellCommand(
                    "am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n " + launcher));
                 var reader = new BufferedReader(new InputStreamReader(input))) {
                String line;
                while ((line = reader.readLine()) != null) {
                    if (line.contains("Error") || line.contains("Exception")) throw new IllegalStateException(line);
                }
            }
            var syncTab = await("Sync", "Sample Inspection Demo");
            result.putLong("captureNs", System.nanoTime());
            gesture(syncTab, MotionEvent.ACTION_UP, 0);
            await(HEADER, record);
            result.putLong("countNs", System.nanoTime());
            // Even a static screen should redraw twice. Cancel the button's press without navigating.
            SystemClock.sleep(80);
            var button = await("Download scope", HEADER);
            result.putLong("pressNs", System.nanoTime());
            for (int i = 0; i < 3; i++) {
                gesture(button, MotionEvent.ACTION_CANCEL, 120);
                SystemClock.sleep(80);
            }
            await(HEADER, record);
            result.putLong("endNs", System.nanoTime());
            finish(-1, result);
        } catch (Exception error) {
            result.putString("error", error.toString());
            finish(0, result);
        }
    }
}
