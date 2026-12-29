package org.openmeld.helper;

import android.content.ClipDescription;
import android.content.res.Configuration;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Matrix;
import android.graphics.RectF;
import android.inputmethodservice.InputMethodService;
import android.net.Uri;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Base64;
import android.view.Display;
import android.view.KeyEvent;
import android.view.View;
import android.view.inputmethod.CursorAnchorInfo;
import android.view.inputmethod.EditorBoundsInfo;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.ExtractedText;
import android.view.inputmethod.ExtractedTextRequest;
import android.view.inputmethod.InputConnection;
import android.view.inputmethod.InputContentInfo;

import org.json.JSONObject;

import java.io.File;
import java.io.FileOutputStream;
import java.text.BreakIterator;

/**
 * Multi-Display Cursor-Following Collaborative IME:
 * - Zero screen occlusion via `onComputeInsets` (`TOUCHABLE_INSETS_REGION = 3` + empty region).
 * - Multi-display `displayId` resolution across Display 0 and Fusion VirtualDisplays (`setDisplayImePolicy(..., 0)`).
 * - Full `CursorAnchorInfo` + API 33+ `EditorBoundsInfo` + `dark_appearance` reporting in `ime_caret_updated`.
 * - Atomic `beginBatchEdit()` / `endBatchEdit()` text commits & pre-edit composition.
 * - Direct `InputConnection.commitContent` image paste into chat apps (`clipboard_update` with `image_png_b64` + `paste_now: true`).
 * - Complete `ime_editor_command` (`1..10`: Copy, Paste, SelectAll, grapheme- & Bidi-aware `BreakIterator`
 *   SelectLeft/Right/Up/Down, Cut, Undo, Redo) + `set_ime_bridge_enabled` live keyboard yield.
 */
public final class MeldInputMethodService extends InputMethodService implements HelperWire.MessageListener {
    private static volatile Uri latestClipboardImageUri = null;

    private final Handler mainHandler = new Handler(Looper.getMainLooper());
    private View inputRootView;
    private volatile boolean editorActive = false;
    private volatile boolean bridgeEnabled = true;

    public static void setLatestClipboardImageUri(Uri uri) {
        latestClipboardImageUri = uri;
    }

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
        View v = new View(this);
        v.setMinimumHeight(0);
        this.inputRootView = v;
        return v;
    }

    @Override
    public void onComputeInsets(InputMethodService.Insets outInsets) {
        super.onComputeInsets(outInsets);
        int height = 0;
        if (getWindow() != null && getWindow().getWindow() != null) {
            View decor = getWindow().getWindow().getDecorView();
            if (decor != null && decor.getHeight() > 0) {
                height = decor.getHeight();
            }
        }
        if (height <= 0 && inputRootView != null) {
            height = Math.max(inputRootView.getHeight(), inputRootView.getMeasuredHeight());
        }
        // Push contentTopInsets & visibleTopInsets all the way to the bottom and use TOUCHABLE_INSETS_REGION (3)
        // with an empty touchableRegion so the IME takes ZERO screen space and passes 100% of touches through!
        outInsets.contentTopInsets = height;
        outInsets.visibleTopInsets = height;
        outInsets.touchableInsets = InputMethodService.Insets.TOUCHABLE_INSETS_REGION; // 3
        outInsets.touchableRegion.setEmpty();
    }

    @Override
    public boolean onEvaluateInputViewShown() {
        super.onEvaluateInputViewShown();
        return true;
    }

    @Override
    public boolean onEvaluateFullscreenMode() {
        return false;
    }

    @Override
    public void onUpdateExtractingVisibility(EditorInfo ei) {
        if (ei != null) {
            ei.imeOptions |= EditorInfo.IME_FLAG_NO_EXTRACT_UI;
        }
        super.onUpdateExtractingVisibility(ei);
    }

    @Override
    public void onStartInput(EditorInfo attribute, boolean restarting) {
        super.onStartInput(attribute, restarting);
        if (!bridgeEnabled) {
            yieldToPreviousKeyboard();
            return;
        }
        InputConnection ic = getCurrentInputConnection();
        boolean bound = (ic != null && attribute != null && (attribute.inputType & EditorInfo.TYPE_MASK_CLASS) != 0);
        editorActive = bound;
        notifyBindingState(bound);
        if (ic != null) {
            ic.requestCursorUpdates(InputConnection.CURSOR_UPDATE_IMMEDIATE | InputConnection.CURSOR_UPDATE_MONITOR);
        }
    }

    @Override
    public void onStartInputView(EditorInfo info, boolean restarting) {
        super.onStartInputView(info, restarting);
        InputConnection ic = getCurrentInputConnection();
        boolean bound = (ic != null && info != null && (info.inputType & EditorInfo.TYPE_MASK_CLASS) != 0);
        editorActive = bound;
        notifyBindingState(bound);
        if (ic != null) {
            ic.requestCursorUpdates(InputConnection.CURSOR_UPDATE_IMMEDIATE | InputConnection.CURSOR_UPDATE_MONITOR);
        }
    }

    @Override
    public void onUpdateSelection(
            int oldSelStart,
            int oldSelEnd,
            int newSelStart,
            int newSelEnd,
            int candidatesStart,
            int candidatesEnd) {
        super.onUpdateSelection(oldSelStart, oldSelEnd, newSelStart, newSelEnd, candidatesStart, candidatesEnd);
        InputConnection ic = getCurrentInputConnection();
        if (ic != null) {
            ic.requestCursorUpdates(InputConnection.CURSOR_UPDATE_IMMEDIATE | InputConnection.CURSOR_UPDATE_MONITOR);
        }
    }

    @Override
    public void onFinishInput() {
        super.onFinishInput();
        editorActive = false;
        notifyBindingState(false);
        emitCaret(false, 0f, 0f, 0f, 0f, 0f, 0f, 0f);
    }

    /**
     * Resolves the exact displayId (Display 0 or secondary Fusion VirtualDisplay) this IME window is attached to.
     */
    private int currentImeDisplayId() {
        try {
            if (getWindow() != null && getWindow().getWindow() != null) {
                View decor = getWindow().getWindow().getDecorView();
                if (decor != null && decor.getDisplay() != null) {
                    return decor.getDisplay().getDisplayId();
                }
            }
        } catch (Throwable ignored) {
        }
        try {
            if (inputRootView != null && inputRootView.getDisplay() != null) {
                return inputRootView.getDisplay().getDisplayId();
            }
        } catch (Throwable ignored) {
        }
        if (Build.VERSION.SDK_INT >= 30) {
            try {
                Display d = getDisplay();
                if (d != null) {
                    return d.getDisplayId();
                }
            } catch (Throwable ignored) {
            }
        }
        return 0;
    }

    private boolean isDarkAppearance() {
        int nightMode = getResources().getConfiguration().uiMode & Configuration.UI_MODE_NIGHT_MASK;
        return nightMode == Configuration.UI_MODE_NIGHT_YES;
    }

    private void notifyBindingState(boolean bound) {
        try {
            JSONObject st = new JSONObject();
            st.put("type", "helper_ime_state");
            st.put("bound", bound);
            st.put("display_id", currentImeDisplayId());
            HelperWire.sendJson(st);
        } catch (Exception ignored) {
        }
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
        if (Float.isNaN(top)) {
            top = bottom - (20f * getResources().getDisplayMetrics().density);
        }
        Matrix m = info.getMatrix();
        float[] pts = new float[]{h, top, h, bottom};
        if (m != null) {
            m.mapPoints(pts);
        }
        float screenX = pts[0];
        float topY = Math.min(pts[1], pts[3]);
        float bottomY = Math.max(pts[1], pts[3]);
        float caretHeight = Math.max(16f, bottomY - topY);

        float edLeft = 0f, edTop = 0f, edRight = 0f, edBottom = 0f;
        if (Build.VERSION.SDK_INT >= 33) {
            try {
                EditorBoundsInfo ebi = info.getEditorBoundsInfo();
                if (ebi != null) {
                    RectF eb = ebi.getEditorBounds();
                    if (eb != null) {
                        edLeft = eb.left;
                        edTop = eb.top;
                        edRight = eb.right;
                        edBottom = eb.bottom;
                    }
                }
            } catch (Throwable ignored) {
            }
        }
        emitCaret(true, screenX, bottomY, caretHeight, edLeft, edTop, edRight, edBottom);
    }

    private void emitCaret(
            boolean active,
            float x,
            float y,
            float height,
            float editorLeft,
            float editorTop,
            float editorRight,
            float editorBottom) {
        try {
            int displayId = currentImeDisplayId();
            JSONObject ev = new JSONObject();
            ev.put("type", "ime_caret_updated");
            ev.put("display_id", displayId);
            ev.put("active", active);
            ev.put("caret_x", x);
            ev.put("caret_y", y);
            ev.put("caret_height", height);
            ev.put("dark_appearance", isDarkAppearance());
            ev.put("editor_left", editorLeft);
            ev.put("editor_top", editorTop);
            ev.put("editor_right", editorRight);
            ev.put("editor_bottom", editorBottom);
            HelperWire.sendJson(ev);
        } catch (Exception ignored) {
        }
    }

    @Override
    public void onServerJson(final JSONObject msg) {
        final String type = msg.optString("type", "");
        if ("_helper_wire_connected".equals(type)) {
            mainHandler.post(() -> {
                InputConnection ic = getCurrentInputConnection();
                EditorInfo ei = getCurrentInputEditorInfo();
                boolean bound = (ic != null && ei != null && (ei.inputType & EditorInfo.TYPE_MASK_CLASS) != 0);
                editorActive = bound;
                notifyBindingState(bound);
            });
            return;
        }
        if (!type.startsWith("ime_") && !"set_ime_bridge_enabled".equals(type) && !"clipboard_update".equals(type)) {
            return;
        }
        mainHandler.post(() -> {
            if ("set_ime_bridge_enabled".equals(type)) {
                bridgeEnabled = msg.optBoolean("enabled", true);
                if (!bridgeEnabled) {
                    yieldToPreviousKeyboard();
                }
                return;
            }

            if ("clipboard_update".equals(type)) {
                handleClipboardPasteIfRequested(msg);
                return;
            }

            InputConnection ic = getCurrentInputConnection();
            int dispId = msg.optInt("display_id", 0);
            if (ic == null) {
                if ("ime_commit_text".equals(type)) {
                    sendFallbackInject(dispId, msg.optString("text", ""));
                }
                return;
            }
            switch (type) {
                case "ime_set_composing": {
                    String comp = msg.optString("text", "");
                    ic.beginBatchEdit();
                    try {
                        if (comp.isEmpty()) {
                            ic.finishComposingText();
                        } else {
                            ic.setComposingText(comp, 1);
                        }
                    } finally {
                        ic.endBatchEdit();
                    }
                    break;
                }
                case "ime_commit_text": {
                    String txt = msg.optString("text", "");
                    boolean ok;
                    ic.beginBatchEdit();
                    try {
                        ok = ic.commitText(txt, 1);
                    } finally {
                        ic.endBatchEdit();
                    }
                    if (!ok) {
                        sendFallbackInject(dispId, txt);
                    }
                    break;
                }
                case "ime_key_action": {
                    int action = msg.optInt("editor_action", EditorInfo.IME_ACTION_DONE);
                    ic.performEditorAction(action);
                    break;
                }
                case "ime_editor_command": {
                    int command = msg.optInt("command", 0);
                    executeEditorCommand(ic, command);
                    break;
                }
                default:
                    break;
            }
        });
    }

    private void handleClipboardPasteIfRequested(JSONObject msg) {
        boolean pasteNow = msg.optBoolean("paste_now", false);
        if (!pasteNow) return;

        InputConnection ic = getCurrentInputConnection();
        int targetDisp = msg.optInt("target_display_id", 0);
        if (ic == null) return;
        int myDisp = currentImeDisplayId();
        if (targetDisp > 0 && myDisp > 0 && targetDisp != myDisp) {
            return;
        }

        if (msg.has("image_png_b64") && !msg.isNull("image_png_b64")) {
            try {
                byte[] png = Base64.decode(msg.getString("image_png_b64"), Base64.DEFAULT);
                Bitmap bmp = BitmapFactory.decodeByteArray(png, 0, png.length);
                if (bmp != null) {
                    File sharedDir = new File(getCacheDir(), "shared");
                    sharedDir.mkdirs();
                    File imgFile = new File(sharedDir, "clipboard_paste.png");
                    try (FileOutputStream fos = new FileOutputStream(imgFile)) {
                        bmp.compress(Bitmap.CompressFormat.PNG, 100, fos);
                    }
                    bmp.recycle();
                    Uri uri = MeldFileProvider.uriForFile(imgFile);
                    latestClipboardImageUri = uri;
                    if (!commitImageUri(ic, uri)) {
                        if (!ic.performContextMenuAction(android.R.id.paste)) {
                            sendDownUpKeyEvents(KeyEvent.KEYCODE_PASTE);
                        }
                    }
                }
            } catch (Throwable ignored) {
            }
            return;
        }

        if (msg.has("text") && !msg.isNull("text")) {
            String txt = msg.optString("text", "");
            if (!txt.isEmpty()) {
                ic.beginBatchEdit();
                try {
                    ic.commitText(txt, 1);
                } finally {
                    ic.endBatchEdit();
                }
            }
        }
    }

    private boolean commitImageUri(InputConnection ic, Uri uri) {
        EditorInfo ei = getCurrentInputEditorInfo();
        if (ic == null || ei == null || uri == null) {
            return false;
        }
        String mime = getContentResolver().getType(uri);
        if (mime == null || mime.isEmpty()) {
            mime = "image/png";
        }
        try {
            InputContentInfo info = new InputContentInfo(
                    uri,
                    new ClipDescription("OpenMeld Image", new String[]{mime}),
                    null);
            try {
                info.requestPermission();
            } catch (Throwable ignored) {
            }
            return ic.commitContent(info, InputConnection.INPUT_CONTENT_GRANT_READ_URI_PERMISSION, null);
        } catch (Throwable ignored) {
            return false;
        }
    }

    /**
     * Executes the 10 desktop editor commands (`1..10`):
     * `1=Copy, 2=Paste, 3=SelectAll, 4=SelectLeft, 5=SelectRight, 6=SelectUp, 7=SelectDown, 8=Cut, 9=Undo, 10=Redo`.
     */
    private void executeEditorCommand(InputConnection ic, int command) {
        switch (command) {
            case 1: // Copy
                ic.performContextMenuAction(android.R.id.copy);
                break;
            case 2: // Paste (prefer InputContentInfo image paste if clipboard holds an image!)
                if (latestClipboardImageUri != null && commitImageUri(ic, latestClipboardImageUri)) {
                    break;
                }
                if (!ic.performContextMenuAction(android.R.id.paste)) {
                    sendDownUpKeyEvents(KeyEvent.KEYCODE_PASTE);
                }
                break;
            case 3: // SelectAll
                ic.performContextMenuAction(android.R.id.selectAll);
                break;
            case 4: // SelectLeft
                extendSelectionWithBreakIterator(ic, KeyEvent.KEYCODE_DPAD_LEFT);
                break;
            case 5: // SelectRight
                extendSelectionWithBreakIterator(ic, KeyEvent.KEYCODE_DPAD_RIGHT);
                break;
            case 6: // SelectUp
                extendSelectionWithBreakIterator(ic, KeyEvent.KEYCODE_DPAD_UP);
                break;
            case 7: // SelectDown
                extendSelectionWithBreakIterator(ic, KeyEvent.KEYCODE_DPAD_DOWN);
                break;
            case 8: // Cut
                ic.performContextMenuAction(android.R.id.cut);
                break;
            case 9: // Undo (Ctrl+Z)
                sendCtrlKey(ic, KeyEvent.KEYCODE_Z, KeyEvent.META_CTRL_ON);
                break;
            case 10: // Redo (Ctrl+Shift+Z)
                sendCtrlKey(ic, KeyEvent.KEYCODE_Z, KeyEvent.META_CTRL_ON | KeyEvent.META_SHIFT_ON);
                break;
            default:
                break;
        }
    }

    /**
     * Exact grapheme-cluster (`BreakIterator.getCharacterInstance()`) & RTL/LTR (`Character.getDirectionality`)
     * `Shift+Arrow` selection algorithm from decompiled `MirrorInputMethodService.w(int)`.
     */
    private static void extendSelectionWithBreakIterator(InputConnection ic, int dpadKeyCode) {
        ExtractedText et = ic.getExtractedText(new ExtractedTextRequest(), 0);
        if (et == null || et.text == null) {
            sendShiftedDpadKey(ic, dpadKeyCode);
            return;
        }
        String text = et.text.toString();
        int startOffset = et.startOffset;
        int selStart = et.selectionStart;
        int curEnd = Math.max(0, Math.min(et.selectionEnd - startOffset, text.length()));
        BreakIterator bi = BreakIterator.getCharacterInstance();
        bi.setText(text);

        int newEnd = 0;
        switch (dpadKeyCode) {
            case KeyEvent.KEYCODE_DPAD_UP: { // 19
                int prevNl = text.lastIndexOf('\n', curEnd - 1);
                int lineStart = prevNl + 1;
                int col = curEnd - lineStart;
                if (lineStart > 0 || startOffset != 0) {
                    if (lineStart <= 0) {
                        sendShiftedDpadKey(ic, dpadKeyCode);
                        return;
                    }
                    int aboveLineStart = text.lastIndexOf('\n', prevNl - 1) + 1;
                    int target = aboveLineStart + Math.min(col, prevNl - aboveLineStart);
                    if (!bi.isBoundary(target)) {
                        int prec = bi.preceding(target);
                        if (prec != BreakIterator.DONE) target = prec;
                    }
                    newEnd = target + startOffset;
                }
                ic.setSelection(selStart, newEnd);
                break;
            }
            case KeyEvent.KEYCODE_DPAD_DOWN: { // 20
                int col = curEnd - (text.lastIndexOf('\n', curEnd - 1) + 1);
                int nextNl = text.indexOf('\n', curEnd);
                if (nextNl < 0) {
                    newEnd = text.length() + startOffset;
                } else {
                    int belowStart = nextNl + 1;
                    int belowEnd = text.indexOf('\n', belowStart);
                    if (belowEnd < 0) belowEnd = text.length();
                    int target = belowStart + Math.min(col, belowEnd - belowStart);
                    if (!bi.isBoundary(target)) {
                        int prec = bi.preceding(target);
                        if (prec != BreakIterator.DONE) target = prec;
                    }
                    newEnd = target + startOffset;
                }
                ic.setSelection(selStart, newEnd);
                break;
            }
            case KeyEvent.KEYCODE_DPAD_LEFT:  // 21
            case KeyEvent.KEYCODE_DPAD_RIGHT: { // 22
                boolean isRtl = detectLocalRtl(text, curEnd);
                boolean moveForward = (dpadKeyCode == KeyEvent.KEYCODE_DPAD_RIGHT) != isRtl;
                if (moveForward) {
                    int fol = bi.following(curEnd);
                    newEnd = (fol == BreakIterator.DONE) ? (text.length() + startOffset) : (startOffset + fol);
                } else {
                    int prec = bi.preceding(curEnd);
                    newEnd = (prec == BreakIterator.DONE) ? 0 : (startOffset + prec);
                }
                ic.setSelection(selStart, newEnd);
                break;
            }
            default:
                break;
        }
    }

    private static boolean detectLocalRtl(String text, int pos) {
        int fwdLimit = Math.min(pos + 4, text.length());
        for (int i = pos; i < fwdLimit; i++) {
            byte dir = Character.getDirectionality(text.charAt(i));
            if (dir == Character.DIRECTIONALITY_RIGHT_TO_LEFT
                    || dir == Character.DIRECTIONALITY_RIGHT_TO_LEFT_ARABIC) {
                return true;
            }
            if (dir == Character.DIRECTIONALITY_LEFT_TO_RIGHT) {
                return false;
            }
        }
        int backLimit = Math.max(pos - 4, 0);
        for (int i = pos - 1; i >= backLimit; i--) {
            byte dir = Character.getDirectionality(text.charAt(i));
            if (dir == Character.DIRECTIONALITY_RIGHT_TO_LEFT
                    || dir == Character.DIRECTIONALITY_RIGHT_TO_LEFT_ARABIC) {
                return true;
            }
            if (dir == Character.DIRECTIONALITY_LEFT_TO_RIGHT) {
                return false;
            }
        }
        return false;
    }

    private static void sendShiftedDpadKey(InputConnection ic, int keyCode) {
        long now = SystemClock.uptimeMillis();
        int meta = KeyEvent.META_SHIFT_ON | KeyEvent.META_SHIFT_LEFT_ON; // 65
        int flags = KeyEvent.FLAG_SOFT_KEYBOARD | KeyEvent.FLAG_KEEP_TOUCH_MODE; // 6
        ic.sendKeyEvent(new KeyEvent(now, now, KeyEvent.ACTION_DOWN, keyCode, 0, meta, -1, 0, flags));
        ic.sendKeyEvent(new KeyEvent(now, SystemClock.uptimeMillis(), KeyEvent.ACTION_UP, keyCode, 0, meta, -1, 0, flags));
    }

    private static void sendCtrlKey(InputConnection ic, int keyCode, int metaState) {
        long now = SystemClock.uptimeMillis();
        int flags = KeyEvent.FLAG_SOFT_KEYBOARD | KeyEvent.FLAG_KEEP_TOUCH_MODE; // 6
        ic.sendKeyEvent(new KeyEvent(now, now, KeyEvent.ACTION_DOWN, keyCode, 0, metaState, -1, 0, flags));
        ic.sendKeyEvent(new KeyEvent(now, SystemClock.uptimeMillis(), KeyEvent.ACTION_UP, keyCode, 0, metaState, -1, 0, flags));
    }

    private void yieldToPreviousKeyboard() {
        try {
            if (!switchToPreviousInputMethod()) {
                switchToNextInputMethod(false);
            }
        } catch (Throwable ignored) {
        }
    }

    private static void sendFallbackInject(int displayId, String text) {
        if (text == null || text.isEmpty()) return;
        try {
            JSONObject fb = new JSONObject();
            fb.put("type", "ime_fallback_inject");
            fb.put("display_id", displayId);
            fb.put("text", text);
            HelperWire.sendJson(fb);
        } catch (Exception ignored) {
        }
    }
}
