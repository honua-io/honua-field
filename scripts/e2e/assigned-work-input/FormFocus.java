package io.honua.fixtureinput;

import android.accessibilityservice.AccessibilityServiceInfo;
import android.app.Activity;
import android.app.Instrumentation;
import android.app.UiAutomation;
import android.os.Bundle;
import android.os.ParcelFileDescriptor;
import android.os.SystemClock;
import android.util.Log;
import android.view.accessibility.AccessibilityEvent;
import android.view.accessibility.AccessibilityManager;
import android.view.accessibility.AccessibilityNodeInfo;
import java.io.IOException;
import org.json.JSONException;
import org.json.JSONObject;

/** Observe native accessibility focus while TalkBack interprets ordinary right swipes. */
public final class FormFocus extends Instrumentation {
    private static final String TAG = "HonuaFormFocus";
    private static final String TALKBACK = "com.google.android.marvin.talkback";
    private String fieldPackage;

    @Override public void onCreate(Bundle args) {
        super.onCreate(args);
        fieldPackage = args.getString("field");
        start();
    }

    @Override public void onStart() {
        var result = new Bundle();
        try {
            UiAutomation ui = getUiAutomation(UiAutomation.FLAG_DONT_SUPPRESS_ACCESSIBILITY_SERVICES);
            var info = ui.getServiceInfo();
            info.flags |= AccessibilityServiceInfo.FLAG_REPORT_VIEW_IDS;
            ui.setServiceInfo(info);
            var manager = getContext().getSystemService(AccessibilityManager.class);
            if (!talkBackActive(manager)) {
                throw new IllegalStateException("TalkBack with touch exploration is required");
            }
            ui.setOnAccessibilityEventListener(this::observe);
            var screen = getContext().getResources().getDisplayMetrics();
            int x = screen.widthPixels / 2;
            int y = screen.heightPixels / 2;
            for (int i = 1; i <= 36; i++) {
                Log.i(TAG, "{\"swipe\":" + i + "}");
                shell(ui, "input touchscreen swipe " + (x / 2) + " " + y + " " + (x + x / 2) + " " + y + " 180");
                SystemClock.sleep(500);
            }
            if (!talkBackActive(manager)) {
                throw new IllegalStateException("TalkBack stopped during observation");
            }
            result.putInt("swipes", 36);
            finish(Activity.RESULT_OK, result);
        } catch (Exception e) {
            result.putString("error", e.toString());
            finish(Activity.RESULT_CANCELED, result);
        }
    }

    private boolean talkBackActive(AccessibilityManager manager) {
        return manager.isTouchExplorationEnabled()
            && manager.getEnabledAccessibilityServiceList(AccessibilityServiceInfo.FEEDBACK_ALL_MASK)
                .stream().anyMatch(service -> service.getId().startsWith(TALKBACK + "/"));
    }

    private void observe(AccessibilityEvent event) {
        int type = event.getEventType();
        if (type != AccessibilityEvent.TYPE_VIEW_ACCESSIBILITY_FOCUSED
            && type != AccessibilityEvent.TYPE_ANNOUNCEMENT
            && type != AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED) return;
        try {
            var row = new JSONObject();
            row.put("timeMs", event.getEventTime());
            row.put("type", AccessibilityEvent.eventTypeToString(type));
            row.put("package", event.getPackageName());
            if (fieldPackage.contentEquals(event.getPackageName() == null ? "" : event.getPackageName())) {
                AccessibilityNodeInfo node = event.getSource();
                if (node != null) {
                    row.put("class", node.getClassName());
                    row.put("id", node.getViewIdResourceName());
                    row.put("text", node.getText());
                    row.put("hint", node.getHintText());
                    row.put("description", node.getContentDescription());
                    var label = node.getLabeledBy();
                    if (label != null) row.put("label", label.getText());
                }
                row.put("eventText", event.getText().toString());
            }
            Log.i(TAG, row.toString());
        } catch (JSONException e) {
            Log.e(TAG, "Could not encode focus event", e);
        }
    }

    private void shell(UiAutomation ui, String command) throws IOException {
        try (var input = new ParcelFileDescriptor.AutoCloseInputStream(ui.executeShellCommand(command))) {
            while (input.read() != -1) { /* Wait for input dispatch. */ }
        }
    }
}
