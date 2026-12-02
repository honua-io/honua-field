package io.honua.fixtureinput;

import android.accessibilityservice.AccessibilityServiceInfo;
import android.app.Activity;
import android.app.Instrumentation;
import android.app.UiAutomation;
import android.graphics.Rect;
import android.os.Bundle;
import android.os.SystemClock;
import android.util.Log;
import android.view.InputDevice;
import android.view.MotionEvent;
import android.view.accessibility.AccessibilityNodeInfo;

import java.util.regex.Pattern;

/** Drives the timed part of capture through the visible camera and Field controls. */
public final class CaptureInput extends Instrumentation {
    private static final String TAG = "FieldCaptureInput";
    private static final Pattern GPS = Pattern.compile("GPS 45\\.52000, -122\\.67000(?: \\([^)]*\\))?");
    private static final String[] SHUTTER = {"shutter_button", "photo_capture", "Take photo", "Take picture", "Shutter"};
    private static final String[] CONFIRM = {"done_button", "btn_done", "review_done", "done", "Use photo", "Confirm"};
    private String token;
    private String camera;
    private String field;
    private UiAutomation ui;

    @Override
    public void onCreate(Bundle args) {
        super.onCreate(args);
        token = args.getString("token");
        camera = args.getString("camera");
        field = args.getString("field");
        start();
    }

    @Override
    public void onStart() {
        Bundle result = new Bundle();
        try {
            ui = getUiAutomation(UiAutomation.FLAG_DONT_SUPPRESS_ACCESSIBILITY_SERVICES);
            AccessibilityServiceInfo info = ui.getServiceInfo();
            info.flags |= AccessibilityServiceInfo.FLAG_REPORT_VIEW_IDS;
            ui.setServiceInfo(info);
            touch("shutter", await(camera, SHUTTER, false).target);
            touch("confirm", await(camera, CONFIRM, false).target);
            Screen form = await(field, new String[]{"Submit"}, true);
            touch("submit", form.target);
            result.putString("geotag", form.geotag);
            finish(Activity.RESULT_OK, result);
        } catch (RuntimeException error) {
            result.putString("error", error.toString());
            finish(Activity.RESULT_CANCELED, result);
        }
    }

    private static final class Screen {
        Rect target;
        boolean onePhoto;
        String geotag;

        void read(AccessibilityNodeInfo node, String[] names) {
            if (node == null || !node.isVisibleToUser()) return;
            String label = node.getText() == null ? "" : node.getText().toString();
            if (label.equals("1 attached")) onePhoto = true;
            if (label.startsWith("Photo · ")) {
                for (String detail : label.split(" · ")) {
                    if (GPS.matcher(detail).matches()) geotag = detail;
                }
            }
            String id = node.getViewIdResourceName();
            if (id != null) id = id.substring(id.lastIndexOf('/') + 1);
            String description = node.getContentDescription() == null ? "" : node.getContentDescription().toString();
            if (target == null && node.isEnabled()) {
                for (String name : names) {
                    if (name.equalsIgnoreCase(id) || name.equalsIgnoreCase(description) || name.equalsIgnoreCase(label)) {
                        Rect bounds = new Rect();
                        node.getBoundsInScreen(bounds);
                        if (!bounds.isEmpty()) target = bounds;
                        break;
                    }
                }
            }
            for (int index = 0; index < node.getChildCount(); index++) read(node.getChild(index), names);
        }
    }

    private Screen await(String pkg, String[] names, boolean requireGeotag) {
        long deadline = SystemClock.elapsedRealtime() + 30_000;
        long retryConfirmationAfter = SystemClock.elapsedRealtime() + 2_000;
        while (SystemClock.elapsedRealtime() < deadline) {
            AccessibilityNodeInfo root = ui.getRootInActiveWindow();
            if (root != null && pkg.equals(String.valueOf(root.getPackageName()))) {
                Screen screen = new Screen();
                screen.read(root, names);
                if (screen.target != null && (!requireGeotag || (screen.onePhoto && screen.geotag != null))) {
                    return screen;
                }
            } else if (requireGeotag && root != null && camera.equals(String.valueOf(root.getPackageName()))
                    && SystemClock.elapsedRealtime() >= retryConfirmationAfter) {
                // Camera2 can expose Done before its review transition accepts a tap.
                // Retry only while the same enabled review button is still on screen.
                Screen review = new Screen();
                review.read(root, CONFIRM);
                if (review.target != null) {
                    Log.i("FieldCaptureRetry", token + "-confirm");
                    tap(review.target);
                    retryConfirmationAfter = SystemClock.elapsedRealtime() + 2_000;
                }
            }
            SystemClock.sleep(50);
        }
        throw new IllegalStateException("Timed out observing " + pkg + " " + names[0]);
    }

    private void touch(String stage, Rect target) {
        Log.i(TAG, token + "-" + stage);
        tap(target);
    }

    private void tap(Rect target) {
        long down = SystemClock.uptimeMillis();
        int x = target.centerX();
        int y = target.centerY();
        dispatch(MotionEvent.ACTION_DOWN, down, x, y);
        dispatch(MotionEvent.ACTION_UP, down, x, y);
    }

    private void dispatch(int action, long down, int x, int y) {
        MotionEvent event = MotionEvent.obtain(down, SystemClock.uptimeMillis(), action, x, y, 0);
        try {
            event.setSource(InputDevice.SOURCE_TOUCHSCREEN);
            if (!ui.injectInputEvent(event, true)) throw new IllegalStateException("Touch injection failed");
        } finally {
            event.recycle();
        }
    }
}
