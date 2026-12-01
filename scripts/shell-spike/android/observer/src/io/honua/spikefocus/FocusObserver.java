package io.honua.spikefocus;
import android.accessibilityservice.AccessibilityService;
import android.view.accessibility.AccessibilityEvent;
import android.view.accessibility.AccessibilityNodeInfo;
import android.util.Log;
public final class FocusObserver extends AccessibilityService {
    public void onAccessibilityEvent(AccessibilityEvent e){
        AccessibilityNodeInfo n=e.getSource();
        if(n==null)return;
        AccessibilityNodeInfo label=n.getLabeledBy();
        Log.i("HONUA168FOCUS","pkg="+e.getPackageName()+" class="+n.getClassName()+" text="+n.getText()+
            " desc="+n.getContentDescription()+" hint="+n.getHintText()+" label="+(label==null?null:label.getText())+" event="+e.getText());
    }
    public void onInterrupt(){}
}
