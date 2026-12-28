package org.openmeld.helper;

import android.graphics.Matrix;
import android.inputmethodservice.InputMethodService;
import android.os.Handler;
import android.os.Looper;
import android.view.View;
import android.view.inputmethod.CursorAnchorInfo;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.InputConnection;

import org.json.JSONObject;

/**
 * Collaborative cursor-following IME: hides the bulky on-screen Android keyboard while connected
 * to OpenMeld Desktop, reports real-time caret screen coordinates so Windows/macOS places its
 * native IME candidate window right under the Android text cursor, and commits composing/final text.
 */
public final class MeldInputMethodService extends InputMethodService implements HelperWire.MessageListener {
    private final Handler mainHandler = new Handler(Looper.getMainLooper());

    @Override
    public void onCreate() {
        super.onCreate();
        HelperWire.ensureStarted();
        HelperWire.addListener(this);
    }

    @Override
    public void onDestroy() {
        HelperWire.removeListener(this);
        super.onDestroy();
    }

    @Override
    public View onCreateInputView() {
        // Zero-height transparent view so the Android screen is never obscured while typing from PC/Mac
        View v = new View(this);
        v.setMinimumHeight(0);
        return v;
    }

    @Override
    public boolean onEvaluateInputViewShown() {
        super.onEvaluateInputViewShown();
        return !HelperWire.isConnected();
    }

    @Override
    public boolean onEvaluateFullscreenMode() {
        return false;
    }

    @Override
    public void onStartInput(EditorInfo attribute, boolean restarting) {
        super.onStartInput(attribute, restarting);
        InputConnection ic = getCurrentInputConnection();
        if (ic != null) {
            ic.requestCursorUpdates(InputConnection.CURSOR_UPDATE_IMMEDIATE | InputConnection.CURSOR_UPDATE_MONITOR);
        }
    }

    @Override
    public void onFinishInput() {
        super.onFinishInput();
        emitCaret(false, 0f, 0f, 0f);
    }

    @Override
    public void onUpdateCursorAnchorInfo(CursorAnchorInfo info) {
        super.onUpdateCursorAnchorInfo(info);
        if (info == null) return;
        float h = info.getInsertionMarkerHorizontal();
        float top = info.getInsertionMarkerTop();
        float bottom = info.getInsertionMarkerBottom();
        if (Float.isNaN(h) || Float.isNaN(bottom)) {
            return;
        }
        Matrix m = info.getMatrix();
        float[] pts = new float[]{h, top, h, bottom};
        if (m != null) {
            m.mapPoints(pts);
        }
        float screenX = pts[2];
        float screenY = pts[3];
        float caretHeight = Math.max(16f, Math.abs(pts[3] - pts[1]));
        emitCaret(true, screenX, screenY, caretHeight);
    }

    private void emitCaret(boolean active, float x, float y, float height) {
        try {
            int displayId = 0;
            if (getWindow() != null && getWindow().getWindow() != null
                    && getWindow().getWindow().getDecorView().getDisplay() != null) {
                displayId = getWindow().getWindow().getDecorView().getDisplay().getDisplayId();
            }
            JSONObject ev = new JSONObject();
            ev.put("type", "ime_caret_updated");
            ev.put("display_id", displayId);
            ev.put("active", active);
            ev.put("caret_x", x);
            ev.put("caret_y", y);
            ev.put("caret_height", height);
            HelperWire.sendJson(ev);
        } catch (Exception ignored) {
        }
    }

    @Override
    public void onServerJson(final JSONObject msg) {
        final String type = msg.optString("type", "");
        if (!type.startsWith("ime_")) return;
        mainHandler.post(() -> {
            InputConnection ic = getCurrentInputConnection();
            if (ic == null) return;
            switch (type) {
                case "ime_set_composing":
                    String comp = msg.optString("text", "");
                    if (comp.isEmpty()) {
                        ic.finishComposingText();
                    } else {
                        ic.setComposingText(comp, 1);
                    }
                    break;
                case "ime_commit_text":
                    String txt = msg.optString("text", "");
                    ic.commitText(txt, 1);
                    break;
                case "ime_key_action":
                    int action = msg.optInt("editor_action", EditorInfo.IME_ACTION_DONE);
                    ic.performEditorAction(action);
                    break;
                default:
                    break;
            }
        });
    }
}
