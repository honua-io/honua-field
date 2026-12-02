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
import java.nio.charset.StandardCharsets;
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
            info.eventTypes = AccessibilityEvent.TYPES_ALL_MASK;
            ui.setServiceInfo(info);
            var manager = getContext().getSystemService(AccessibilityManager.class);
            if (!talkBackActive(manager)) {
                throw new IllegalStateException("TalkBack with touch exploration is required");
            }
            ui.setOnAccessibilityEventListener(this::observe);
            Log.i(TAG, "{\"observerReady\":true}");
            long deadline = SystemClock.elapsedRealtime() + 240_000;
            String requestFile = "/data/local/tmp/honua-form-focus-request";
            boolean done = false;
            while (SystemClock.elapsedRealtime() < deadline && !done) {
                SystemClock.sleep(350);
                try (var input = new ParcelFileDescriptor.AutoCloseInputStream(ui.executeShellCommand(
                    "cat " + requestFile))) {
                    String request = new String(input.readAllBytes(), StandardCharsets.UTF_8).trim();
                    done = request.equals("done");
                    if (request.equals("missing-status") || request.equals("resolved-status")
                        || request.equals("remove-photo-2")) {
                        var root = ui.getRootInActiveWindow();
                        if (root != null && fieldPackage.equals(root.getPackageName())) {
                            var row = new JSONObject().put("snapshot", request)
                                .put("package", fieldPackage).put("requiredError", false);
                            snapshot(root, row);
                            Log.i(TAG, row.toString());
                        }
                    }
                }
            }
            if (!done) throw new IllegalStateException("Host did not finish touch gestures");
            if (!talkBackActive(manager)) {
                throw new IllegalStateException("TalkBack stopped during observation");
            }
            finish(Activity.RESULT_OK, result);
        } catch (Exception e) {
            result.putString("error", e.toString());
            finish(Activity.RESULT_CANCELED, result);
        }
    }

    private void snapshot(AccessibilityNodeInfo node, JSONObject row) throws JSONException {
        if (node.isVisibleToUser()) {
            String id = node.getViewIdResourceName();
            String text = node.getText() == null ? "" : node.getText().toString();
            if (id != null && id.endsWith("/status") && (node.isEditable()
                || "android.widget.EditText".equals(node.getClassName())
                || "android.widget.Spinner".equals(node.getClassName()))) {
                row.put("statusValue", text);
            }
            if (text.equals("Status is required.") || "Status is required.".equals(node.getContentDescription()))
                row.put("requiredError", true);
            if (text.equals("Remove attachment")) row.put("dialogTitle", text);
            if (text.equals("Remove Photo 2?")) row.put("dialogMessage", text);
            if (node.isEnabled() && node.isClickable() && id != null) {
                if (text.equalsIgnoreCase("Remove") && id.endsWith("/button1")) row.put("hasRemove", true);
                if (text.equalsIgnoreCase("Cancel") && id.endsWith("/button2")) row.put("hasCancel", true);
            }
        }
        for (int i = 0; i < node.getChildCount(); i++) {
            var child = node.getChild(i);
            if (child != null) snapshot(child, row);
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
            && type != AccessibilityEvent.TYPE_VIEW_TEXT_CHANGED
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
                    row.put("enabled", node.isEnabled());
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
}
