package org.openmeld.helper;

import android.app.KeyguardManager;
import android.content.ClipData;
import android.content.ClipDescription;
import android.content.Context;
import android.content.res.Configuration;
import android.content.res.TypedArray;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Color;
import android.graphics.Matrix;
import android.graphics.Rect;
import android.graphics.RectF;
import android.inputmethodservice.InputMethodService;
import android.net.Uri;
import android.os.Binder;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.Process;
import android.os.SystemClock;
import android.util.Base64;
import android.view.Display;
import android.view.DragAndDropPermissions;
import android.view.DragEvent;
import android.view.Gravity;
import android.view.KeyEvent;
import android.view.View;
import android.view.WindowManager;
import android.view.inputmethod.CursorAnchorInfo;
import android.view.inputmethod.EditorBoundsInfo;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.ExtractedText;
import android.view.inputmethod.ExtractedTextRequest;
import android.view.inputmethod.InputConnection;
import android.view.inputmethod.InputContentInfo;
import android.widget.FrameLayout;

import org.json.JSONObject;

import java.io.File;
import java.io.FileOutputStream;
import java.lang.reflect.Method;
import java.text.Bidi;
import java.text.BreakIterator;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;

/**
 * Multi-Display Cursor-Following Collaborative IME & Armed Global Drag-Out Catcher:
 * - Zero screen occlusion via `onComputeInsets` (`TOUCHABLE_INSETS_REGION = 3`, empty region when idle,
 *   `3dp x 3dp` `dragCatcherView` region only while an active global drag is in flight).
 * - Multi-display `displayId` resolution across Display 0 and Fusion VirtualDisplays (`setDisplayImePolicy(..., 0)`
 *   and Android 16+ `VirtualDeviceParams.setInputMethodComponent`).
 * - Exact `CursorAnchorInfo` matrix mapping (`[insertionMarkerHorizontal, top, bottom]` + composing fallback +
 *   API 33+ `EditorBoundsInfo` mapped through `info.getMatrix()` + `getLocationOnScreen` + dark/light theme luminance)
 *   emitted in `ime_caret_updated`.
 * - Armed `OnDragListener` (`DRAG_FLAG_GLOBAL | DRAG_FLAG_GLOBAL_URI_READ`) acquiring transient `DragAndDropPermissions`
 *   and streaming outbound dragged files to PC via `MeldFileSaveActivity.stageAndOfferUrisAsync`.
 * - Direct `InputConnection.commitContent` PNG image paste + complete `ime_editor_command` (`1..10`).
 */
public final class MeldInputMethodService extends InputMethodService implements HelperWire.MessageListener {
    private static volatile Uri latestClipboardImageUri = null;

    private final Handler mainHandler = new Handler(Looper.getMainLooper());
    private FrameLayout inputRootView;
    private View dragCatcherView;
    private volatile boolean editorActive = false;
    private volatile boolean bridgeEnabled = true;
    private volatile boolean dragInProgress = false;
    private boolean composingActive = false;
    private final ArrayDeque<PendingCommit> pendingCommits = new ArrayDeque<>();
    private final Binder transientPermOwner = new Binder();

    private static final class PendingCommit {
        final int displayId;
        final String text;

        PendingCommit(int displayId, String text) {
            this.displayId = displayId;
            this.text = text;
        }
    }

    // Caret & binding deduplication state (`MirrorInputMethodService.java:1862-1872` parity)
    private int activeBoundDisplayId = -1;
    private Boolean lastNotifiedBound = null;
    private int lastNotifiedBoundDisplayId = -1;
    private boolean lastCaretActive = false;
    private int lastCaretDisplayId = -1;
    private int lastCaretX = Integer.MIN_VALUE;
    private int lastCaretY = Integer.MIN_VALUE;
    private int lastCaretH = Integer.MIN_VALUE;
    private boolean lastCaretDark = false;
    private int lastEditorL = 0;
    private int lastEditorT = 0;
    private int lastEditorR = 0;
    private int lastEditorB = 0;

    public static void setLatestClipboardImageUri(Uri uri) {
        latestClipboardImageUri = uri;
    }

    @Override
    public void onCreate() {
        super.onCreate();
        HelperWire.setImeServiceActive(true);
        HelperWire.ensureStarted();
        HelperWire.addListener(this);
        if (HelperWire.isConnected()) {
            mainHandler.post(() -> {
                InputConnection ic = getCurrentInputConnection();
                boolean bound = (ic != null);
                editorActive = bound;
                emitHelperImeState(bound, true);
            });
        }
    }

    @Override
    public void onDestroy() {
        dragInProgress = false;
        composingActive = false;
        pendingCommits.clear();
        HelperWire.removeListener(this);
        HelperWire.setImeServiceActive(false);
        super.onDestroy();
    }

    private int dpToPx(float dp) {
        return Math.max(1, Math.round(dp * getResources().getDisplayMetrics().density));
    }

    @Override
    public View onCreateInputView() {
        FrameLayout root = new FrameLayout(this);
        root.setMinimumHeight(0);
        root.setBackgroundColor(Color.TRANSPARENT);

        // Armed 3dp x 3dp transparent drag catcher (`MirrorInputMethodService` parity)
        View catcher = new View(this);
        catcher.setAlpha(0.05f);
        catcher.setBackgroundColor(0x01000000);
        int sizePx = dpToPx(3f);
        FrameLayout.LayoutParams lp = new FrameLayout.LayoutParams(sizePx, sizePx, Gravity.CENTER);
        catcher.setLayoutParams(lp);
        catcher.setOnDragListener(this::handleGlobalDragEvent);

        root.addView(catcher, lp);
        this.inputRootView = root;
        this.dragCatcherView = catcher;
        refreshDragCatcherLayout();
        return root;
    }

    private void refreshDragCatcherLayout() {
        if (inputRootView == null || dragCatcherView == null) return;
        int fullH = 0;
        if (dragInProgress) {
            try {
                WindowManager wm = (WindowManager) getSystemService(WINDOW_SERVICE);
                if (wm != null && Build.VERSION.SDK_INT >= 30) {
                    Rect bounds = wm.getCurrentWindowMetrics().getBounds();
                    fullH = bounds.height();
                }
            } catch (Throwable ignored) {
            }
            if (fullH <= 0) {
                fullH = getResources().getDisplayMetrics().heightPixels;
            }
        }
        int targetMinH = dragInProgress ? Math.max(dpToPx(64f), fullH) : 0;
        if (inputRootView.getMinimumHeight() != targetMinH) {
            inputRootView.setMinimumHeight(targetMinH);
            inputRootView.requestLayout();
        }
        inputRootView.requestApplyInsets();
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
        // Push contentTopInsets & visibleTopInsets all the way down and use TOUCHABLE_INSETS_REGION (3)
        // so the IME occupies ZERO screen space and passes 100% of normal touches straight through!
        outInsets.contentTopInsets = height;
        outInsets.visibleTopInsets = height;
        outInsets.touchableInsets = InputMethodService.Insets.TOUCHABLE_INSETS_REGION; // 3
        outInsets.touchableRegion.setEmpty();

        if (dragInProgress && dragCatcherView != null && dragCatcherView.getVisibility() == View.VISIBLE) {
            int w = dragCatcherView.getWidth();
            int h = dragCatcherView.getHeight();
            if (w > 0 && h > 0) {
                int[] loc = new int[2];
                dragCatcherView.getLocationInWindow(loc);
                outInsets.touchableRegion.set(loc[0], loc[1], loc[0] + w, loc[1] + h);
            }
        }
    }

    private boolean handleGlobalDragEvent(View v, DragEvent event) {
        if (event == null) return false;
        switch (event.getAction()) {
            case DragEvent.ACTION_DRAG_STARTED: {
                ClipDescription desc = event.getClipDescription();
                if (!isSupportedDragDescription(desc)) {
                    return false;
                }
                dragInProgress = true;
                refreshDragCatcherLayout();
                if (dragCatcherView != null) {
                    dragCatcherView.post(this::reportDragCatcherScreenCenter);
                }
                return true;
            }
            case DragEvent.ACTION_DRAG_ENTERED:
            case DragEvent.ACTION_DRAG_LOCATION:
            case DragEvent.ACTION_DRAG_EXITED:
                return dragInProgress;

            case DragEvent.ACTION_DROP: {
                if (!dragInProgress) return false;
                ClipData clip = event.getClipData();
                if (clip == null || clip.getItemCount() == 0) {
                    return false;
                }
                final DragAndDropPermissions perms = acquireDragPermissionsReflect(event);
                List<Uri> uris = new ArrayList<>();
                StringBuilder textFallback = new StringBuilder();
                LinkedHashSet<Uri> dedup = new LinkedHashSet<>();

                int count = Math.min(clip.getItemCount(), 64);
                for (int i = 0; i < count; i++) {
                    ClipData.Item item = clip.getItemAt(i);
                    if (item == null) continue;
                    Uri u = item.getUri();
                    if (u != null && u.getScheme() != null && !u.getScheme().trim().isEmpty()) {
                        dedup.add(u);
                    } else if (item.getText() != null && item.getText().length() > 0) {
                        if (textFallback.length() > 0) textFallback.append('\n');
                        textFallback.append(item.getText());
                    }
                }
                uris.addAll(dedup);
                int dispId = currentImeDisplayId();
                if (!uris.isEmpty()) {
                    MeldFileSaveActivity.stageAndOfferUrisAsync(
                            getApplicationContext(),
                            uris,
                            dispId,
                            () -> releaseDragPermissionsQuietly(perms));
                    return true;
                }
                if (textFallback.length() > 0) {
                    MeldFileSaveActivity.stageAndOfferTextAsync(textFallback.toString(), dispId);
                    releaseDragPermissionsQuietly(perms);
                    return true;
                }
                releaseDragPermissionsQuietly(perms);
                return false;
            }

            case DragEvent.ACTION_DRAG_ENDED: {
                dragInProgress = false;
                refreshDragCatcherLayout();
                if (!editorActive) {
                    try { requestHideSelf(0); } catch (Throwable ignored) {}
                }
                return true;
            }
            default:
                return false;
        }
    }

    private static boolean isSupportedDragDescription(ClipDescription desc) {
        if (desc == null || desc.getMimeTypeCount() <= 0) {
            return false;
        }
        for (int i = 0; i < desc.getMimeTypeCount(); i++) {
            String mime = desc.getMimeType(i);
            if (mime != null && !mime.trim().isEmpty()) {
                // Skip Android internal intent-only launcher icon drags that carry no URI/text
                if (!ClipDescription.MIMETYPE_TEXT_INTENT.equals(mime) || desc.getMimeTypeCount() > 1) {
                    return true;
                }
            }
        }
        return false;
    }

    private void reportDragCatcherScreenCenter() {
        if (!dragInProgress || dragCatcherView == null) return;
        try {
            int[] loc = new int[2];
            dragCatcherView.getLocationOnScreen(loc);
            float cx = loc[0] + (Math.max(1, dragCatcherView.getWidth()) * 0.5f);
            float cy = loc[1] + (Math.max(1, dragCatcherView.getHeight()) * 0.5f);
            JSONObject ev = new JSONObject();
            ev.put("type", "helper_drag_started");
            ev.put("display_id", currentImeDisplayId());
            ev.put("catcher_x", cx);
            ev.put("catcher_y", cy);
            HelperWire.sendJson(ev);
        } catch (Throwable ignored) {
        }
    }

    private DragAndDropPermissions acquireDragPermissionsReflect(DragEvent event) {
        try {
            Method obtain = DragAndDropPermissions.class.getDeclaredMethod("obtain", DragEvent.class);
            obtain.setAccessible(true);
            DragAndDropPermissions perms = (DragAndDropPermissions) obtain.invoke(null, event);
            if (perms == null) return null;
            try {
                Method takeTransient = DragAndDropPermissions.class.getDeclaredMethod("takeTransient");
                takeTransient.setAccessible(true);
                Object ok = takeTransient.invoke(perms);
                if (Boolean.TRUE.equals(ok)) {
                    return perms;
                }
            } catch (NoSuchMethodException ignored) {
            }
            try {
                Method take = DragAndDropPermissions.class.getDeclaredMethod("take", IBinder.class);
                take.setAccessible(true);
                Object ok = take.invoke(perms, transientPermOwner);
                if (Boolean.TRUE.equals(ok)) {
                    return perms;
                }
            } catch (Throwable ignored) {
            }
        } catch (Throwable ignored) {
        }
        return null;
    }

    private static void releaseDragPermissionsQuietly(DragAndDropPermissions perms) {
        if (perms == null) return;
        try {
            perms.release();
        } catch (Throwable ignored) {
        }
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
        // Match decompiled MirrorInputMethodService.java:1788 — treat ic != null as bound even when
        // attribute == null or TYPE_MASK_CLASS == 0 (TYPE_NULL is used by WeChat custom views, search, mini-programs!)
        boolean bound = (ic != null);
        editorActive = bound;
        activeBoundDisplayId = bound ? currentImeDisplayId() : -1;
        emitHelperImeState(bound, false);
        if (ic != null) {
            drainPendingCommitsToConnection(ic);
            ic.requestCursorUpdates(InputConnection.CURSOR_UPDATE_IMMEDIATE | InputConnection.CURSOR_UPDATE_MONITOR);
        }
    }

    @Override
    public void onStartInputView(EditorInfo info, boolean restarting) {
        super.onStartInputView(info, restarting);
        InputConnection ic = getCurrentInputConnection();
        boolean bound = (ic != null);
        editorActive = bound;
        int disp = currentImeDisplayId();
        if (bound && disp > 0) {
            activeBoundDisplayId = disp;
        } else if (!bound) {
            activeBoundDisplayId = -1;
        }
        emitHelperImeState(bound, false);
        if (ic != null) {
            drainPendingCommitsToConnection(ic);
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
        composingActive = false;
        activeBoundDisplayId = -1;
        emitHelperImeState(false, false);
        emitCaret(false, 0f, 0f, 0f, 0f, 0f, 0f, 0f);
    }

    /**
     * Multi-tier display resolution matching `MirrorInputMethodService.B()`:
     * prefers attached decorView -> attached inputRootView -> Service.getDisplay() -> detached views -> 0.
     */
    private int currentImeDisplayId() {
        View decor = null;
        try {
            if (getWindow() != null && getWindow().getWindow() != null) {
                decor = getWindow().getWindow().getDecorView();
                if (decor != null && decor.isAttachedToWindow() && decor.getDisplay() != null) {
                    return Math.max(0, decor.getDisplay().getDisplayId());
                }
            }
        } catch (Throwable ignored) {
        }
        try {
            if (inputRootView != null && inputRootView.isAttachedToWindow() && inputRootView.getDisplay() != null) {
                return Math.max(0, inputRootView.getDisplay().getDisplayId());
            }
        } catch (Throwable ignored) {
        }
        if (Build.VERSION.SDK_INT >= 30) {
            try {
                Display d = getDisplay();
                if (d != null) {
                    return Math.max(0, d.getDisplayId());
                }
            } catch (Throwable ignored) {
            }
        }
        try {
            if (decor != null && decor.getDisplay() != null) {
                return Math.max(0, decor.getDisplay().getDisplayId());
            }
        } catch (Throwable ignored) {
        }
        try {
            if (inputRootView != null && inputRootView.getDisplay() != null) {
                return Math.max(0, inputRootView.getDisplay().getDisplayId());
            }
        } catch (Throwable ignored) {
        }
        return 0;
    }

    /**
     * Determines dark vs light appearance from display/VDM night mode (`UI_MODE_NIGHT_MASK`)
     * with theme background luminance (`android.R.attr.colorBackground`) inspection fallback.
     */
    private boolean resolveDarkAppearance() {
        int nightMask = getResources().getConfiguration().uiMode & Configuration.UI_MODE_NIGHT_MASK;
        if (nightMask == Configuration.UI_MODE_NIGHT_YES) {
            return true;
        }
        if (nightMask == Configuration.UI_MODE_NIGHT_NO) {
            return false;
        }
        TypedArray ta = null;
        try {
            ta = getTheme().obtainStyledAttributes(new int[]{android.R.attr.colorBackground});
            int bg = ta.getColor(0, Color.WHITE);
            return Color.luminance(bg) < 0.5f;
        } catch (Throwable ignored) {
            return false;
        } finally {
            if (ta != null) {
                try { ta.recycle(); } catch (Throwable ignored) {}
            }
        }
    }

    private void notifyBindingState(boolean bound) {
        emitHelperImeState(bound, false);
    }

    private void notifyBindingState(boolean bound, boolean force) {
        emitHelperImeState(bound, force);
    }

    private void emitHelperImeState(boolean bound, boolean force) {
        int dispId = currentImeDisplayId();
        if (!force
                && lastNotifiedBound != null
                && lastNotifiedBound.booleanValue() == bound
                && lastNotifiedBoundDisplayId == dispId) {
            return;
        }
        lastNotifiedBound = Boolean.valueOf(bound);
        lastNotifiedBoundDisplayId = dispId;
        try {
            JSONObject st = new JSONObject();
            st.put("type", "helper_ime_state");
            st.put("bound", bound);
            st.put("display_id", dispId);
            st.put("user_id", Process.myUid() / 100000);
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

        // Fallback to composing character bounds if custom view omits insertionMarkerHorizontal
        if (Float.isNaN(h) || Float.isNaN(bottom)) {
            int compStart = info.getComposingTextStart();
            if (compStart >= 0) {
                RectF cb = info.getCharacterBounds(compStart);
                if (cb != null) {
                    h = cb.left;
                    top = cb.top;
                    bottom = cb.bottom;
                }
            }
        }
        if (Float.isNaN(h) || Float.isNaN(bottom)) {
            return;
        }
        if (Float.isNaN(top)) {
            top = bottom - (20f * getResources().getDisplayMetrics().density);
        }

        Matrix m = info.getMatrix();
        float[] pts = new float[]{h, top, h, bottom};
        boolean hasValidMatrix = false;
        if (m != null) {
            float[] vals = new float[9];
            m.getValues(vals);
            hasValidMatrix = !Float.isNaN(vals[Matrix.MTRANS_X]) && !Float.isNaN(vals[Matrix.MTRANS_Y]);
            if (hasValidMatrix) {
                m.mapPoints(pts);
            }
        }

        // Window screen-offset guard if an unusual custom InputConnection supplied un-offset coordinates
        if (!hasValidMatrix && inputRootView != null) {
            int[] winLoc = new int[2];
            inputRootView.getLocationOnScreen(winLoc);
            pts[0] += winLoc[0];
            pts[2] += winLoc[0];
        }

        float screenX = pts[0];
        float topY = Math.min(pts[1], pts[3]);
        float bottomY = Math.max(pts[1], pts[3]);
        if (bottomY <= topY) {
            bottomY = topY + dpToPx(20f);
        }
        float caretHeight = Math.max(16f, bottomY - topY);

        float edLeft = 0f, edTop = 0f, edRight = 0f, edBottom = 0f;
        if (Build.VERSION.SDK_INT >= 33) {
            try {
                EditorBoundsInfo ebi = info.getEditorBoundsInfo();
                if (ebi != null) {
                    RectF eb = ebi.getEditorBounds();
                    if (eb != null) {
                        RectF mappedEb = new RectF(eb);
                        if (m != null && hasValidMatrix) {
                            m.mapRect(mappedEb, eb);
                        }
                        edLeft = mappedEb.left;
                        edTop = mappedEb.top;
                        edRight = mappedEb.right;
                        edBottom = mappedEb.bottom;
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
            if (active && displayId > 0 && activeBoundDisplayId != displayId) {
                activeBoundDisplayId = displayId;
                emitHelperImeState(true, false);
            }
            boolean dark = resolveDarkAppearance();
            int rx = Math.round(x);
            int ry = Math.round(y);
            int rh = Math.round(height);
            int el = Math.round(editorLeft);
            int et = Math.round(editorTop);
            int er = Math.round(editorRight);
            int eb = Math.round(editorBottom);

            // Deduplicate identical integer-pixel caret updates so 500ms cursor blinks never spam loopback/wire JSON
            if (active == lastCaretActive
                    && displayId == lastCaretDisplayId
                    && (!active
                            || (rx == lastCaretX
                                    && ry == lastCaretY
                                    && rh == lastCaretH
                                    && dark == lastCaretDark
                                    && el == lastEditorL
                                    && et == lastEditorT
                                    && er == lastEditorR
                                    && eb == lastEditorB))) {
                return;
            }
            lastCaretActive = active;
            lastCaretDisplayId = displayId;
            lastCaretX = rx;
            lastCaretY = ry;
            lastCaretH = rh;
            lastCaretDark = dark;
            lastEditorL = el;
            lastEditorT = et;
            lastEditorR = er;
            lastEditorB = eb;

            JSONObject ev = new JSONObject();
            ev.put("type", "ime_caret_updated");
            ev.put("display_id", displayId);
            ev.put("active", active);
            ev.put("caret_x", x);
            ev.put("caret_y", y);
            ev.put("caret_height", height);
            ev.put("dark_appearance", dark);
            ev.put("editor_left", editorLeft);
            ev.put("editor_top", editorTop);
            ev.put("editor_right", editorRight);
            ev.put("editor_bottom", editorBottom);
            HelperWire.sendJson(ev);
        } catch (Exception ignored) {
        }
    }

    private void commitTextAtomically(InputConnection ic, String txt) {
        if (ic == null || txt == null || txt.isEmpty()) {
            return;
        }
        ic.beginBatchEdit();
        try {
            ic.commitText(txt, 1);
        } finally {
            ic.endBatchEdit();
        }
        composingActive = false;
    }

    private boolean isDeviceKeyguardLockedNow() {
        try {
            KeyguardManager km = (KeyguardManager) getSystemService(Context.KEYGUARD_SERVICE);
            return km != null && (km.isKeyguardLocked() || km.isDeviceLocked());
        } catch (Throwable ignored) {
            return false;
        }
    }

    private int resolveBoundDisplayId() {
        int curDisp = currentImeDisplayId();
        return (curDisp > 0) ? curDisp : activeBoundDisplayId;
    }

    private void drainPendingCommitsToConnection(InputConnection ic) {
        if (ic == null || pendingCommits.isEmpty()) {
            return;
        }
        boolean keyguardLocked = isDeviceKeyguardLockedNow();
        int boundDisp = resolveBoundDisplayId();
        while (!pendingCommits.isEmpty()) {
            PendingCommit head = pendingCommits.pollFirst();
            if (head != null && head.text != null && !head.text.isEmpty()) {
                if ((head.displayId == 0 && keyguardLocked)
                        || (boundDisp > 0 && head.displayId != boundDisp)) {
                    sendFallbackInject(head.displayId, head.text);
                } else {
                    commitTextAtomically(ic, head.text);
                }
            }
        }
    }

    @Override
    public void onServerJson(final JSONObject msg) {
        final String type = msg.optString("type", "");
        if ("_helper_wire_connected".equals(type)) {
            mainHandler.post(() -> {
                lastCaretDisplayId = -1;
                InputConnection ic = getCurrentInputConnection();
                boolean bound = (ic != null);
                editorActive = bound;
                emitHelperImeState(bound, true);
            });
            return;
        }
        if (!type.startsWith("ime_")
                && !"set_ime_bridge_enabled".equals(type)
                && !"clipboard_update".equals(type)) {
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

            if ("ime_arm_drag_catcher".equals(type)) {
                if (bridgeEnabled) {
                    try {
                        requestShowSelf(0);
                    } catch (Throwable ignored) {
                    }
                }
                return;
            }

            if ("clipboard_update".equals(type)) {
                handleClipboardUpdateAndOptionalPaste(msg);
                return;
            }

            final int reqDisplayId = msg.optInt("display_id", 0);
            KeyguardManager km = (KeyguardManager) getSystemService(Context.KEYGUARD_SERVICE);
            boolean keyguardLocked = (km != null && (km.isKeyguardLocked() || km.isDeviceLocked()));
            int boundDisp = resolveBoundDisplayId();

            if (reqDisplayId == 0 && keyguardLocked) {
                if ("ime_commit_text".equals(type)) {
                    final String txt = msg.optString("text", "");
                    if (!txt.isEmpty()) {
                        sendFallbackInject(0, txt);
                    }
                }
                return;
            }

            if (boundDisp > 0 && reqDisplayId != boundDisp) {
                if ("ime_commit_text".equals(type)) {
                    final String txt = msg.optString("text", "");
                    if (!txt.isEmpty()) {
                        sendFallbackInject(reqDisplayId, txt);
                    }
                }
                return;
            }

            if ("ime_commit_text".equals(type)) {
                final String txt = msg.optString("text", "");
                if (txt.isEmpty()) {
                    return;
                }
                InputConnection ic = getCurrentInputConnection();
                if (ic != null) {
                    drainPendingCommitsToConnection(ic);
                    commitTextAtomically(ic, txt);
                } else {
                    // Retry ONCE after +30ms so clicking a WeChat input box and immediately typing never drops the first word
                    final PendingCommit item = new PendingCommit(reqDisplayId, txt);
                    pendingCommits.addLast(item);
                    mainHandler.postDelayed(() -> {
                        if (!pendingCommits.contains(item)) {
                            return;
                        }
                        InputConnection retryIc = getCurrentInputConnection();
                        int retryBoundDisp = resolveBoundDisplayId();
                        boolean retryLocked = isDeviceKeyguardLockedNow();
                        if (retryIc != null
                                && !(reqDisplayId == 0 && retryLocked)
                                && !(retryBoundDisp > 0 && reqDisplayId != retryBoundDisp)) {
                            drainPendingCommitsToConnection(retryIc);
                        } else {
                            while (!pendingCommits.isEmpty()) {
                                PendingCommit expired = pendingCommits.pollFirst();
                                if (expired != null) {
                                    sendFallbackInject(expired.displayId, expired.text);
                                }
                                if (expired == item) {
                                    break;
                                }
                            }
                        }
                    }, 30L);
                }
                return;
            }

            InputConnection ic = getCurrentInputConnection();
            if (ic == null) {
                return;
            }
            drainPendingCommitsToConnection(ic);
            switch (type) {
                case "ime_set_composing": {
                    String comp = msg.optString("text", "");
                    ic.beginBatchEdit();
                    try {
                        if (comp.isEmpty()) {
                            if (composingActive) {
                                ic.setComposingText("", 1);
                            }
                            ic.finishComposingText();
                            composingActive = false;
                        } else {
                            ic.setComposingText(comp, 1);
                            composingActive = true;
                        }
                    } finally {
                        ic.endBatchEdit();
                    }
                    break;
                }
                case "ime_key_action": {
                    int action = msg.optInt("editor_action", EditorInfo.IME_ACTION_DONE);
                    if (!ic.performEditorAction(action)) {
                        sendDownUpKeyEvents(KeyEvent.KEYCODE_ENTER);
                    }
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

    /**
     * Stages incoming PNG clipboard images unconditionally so subsequent `ime_editor_command(2=Paste)`
     * (`Ctrl+V`) ALWAYS has `latestClipboardImageUri` ready for `InputConnection.commitContent(...)`,
     * and performs immediate paste when `paste_now == true`.
     */
    private void handleClipboardUpdateAndOptionalPaste(JSONObject msg) {
        boolean pasteNow = msg.optBoolean("paste_now", false);
        boolean hasImage = msg.has("image_png_b64") && !msg.isNull("image_png_b64");
        boolean hasText = msg.has("text") && !msg.isNull("text");

        Uri stagedImageUri = null;
        if (hasImage) {
            try {
                String b64 = msg.optString("image_png_b64", "");
                if (!b64.isEmpty()) {
                    byte[] png = Base64.decode(b64, Base64.DEFAULT);
                    Bitmap bmp = BitmapFactory.decodeByteArray(png, 0, png.length);
                    if (bmp != null) {
                        File sharedDir = new File(getCacheDir(), "shared");
                        sharedDir.mkdirs();
                        File imgFile = new File(sharedDir, "clipboard_paste.png");
                        try (FileOutputStream fos = new FileOutputStream(imgFile)) {
                            bmp.compress(Bitmap.CompressFormat.PNG, 100, fos);
                            fos.flush();
                        }
                        bmp.recycle();
                        stagedImageUri = MeldFileProvider.uriForFile(imgFile);
                        latestClipboardImageUri = stagedImageUri;
                    }
                }
            } catch (Throwable ignored) {
            }
        } else if (hasText) {
            latestClipboardImageUri = null;
        }

        if (!pasteNow) {
            return;
        }

        InputConnection ic = getCurrentInputConnection();
        int targetDisp = msg.optInt("target_display_id", 0);
        if (ic == null) return;
        if (targetDisp == 0 && isDeviceKeyguardLockedNow()) {
            return;
        }
        int myDisp = resolveBoundDisplayId();
        if (myDisp > 0 && targetDisp != myDisp) {
            return;
        }

        if (stagedImageUri != null) {
            if (!commitImageUri(ic, stagedImageUri)) {
                if (!ic.performContextMenuAction(android.R.id.paste)) {
                    sendDownUpKeyEvents(KeyEvent.KEYCODE_PASTE);
                }
            }
            return;
        }

        if (hasText) {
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
        // Check EditorInfo.contentMimeTypes if explicitly declared, while still allowing direct commitContent probe
        if (ei.contentMimeTypes != null && ei.contentMimeTypes.length > 0) {
            boolean acceptsImage = false;
            for (String supported : ei.contentMimeTypes) {
                if (supported == null) continue;
                String lower = supported.toLowerCase(Locale.US);
                if ("*/*".equals(lower) || "image/*".equals(lower) || lower.equals(mime.toLowerCase(Locale.US))) {
                    acceptsImage = true;
                    break;
                }
            }
            if (!acceptsImage) {
                return false;
            }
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
                if (!ic.performContextMenuAction(android.R.id.copy)) {
                    sendDownUpKeyEvents(KeyEvent.KEYCODE_COPY);
                }
                break;
            case 2: // Paste (prefer InputContentInfo PNG image paste if clipboard holds an image!)
                if (latestClipboardImageUri != null && commitImageUri(ic, latestClipboardImageUri)) {
                    break;
                }
                if (!ic.performContextMenuAction(android.R.id.paste)) {
                    sendDownUpKeyEvents(KeyEvent.KEYCODE_PASTE);
                }
                break;
            case 3: // SelectAll
                if (!ic.performContextMenuAction(android.R.id.selectAll)) {
                    sendCtrlKey(ic, KeyEvent.KEYCODE_A, KeyEvent.META_CTRL_ON | KeyEvent.META_CTRL_LEFT_ON);
                }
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
                if (!ic.performContextMenuAction(android.R.id.cut)) {
                    sendDownUpKeyEvents(KeyEvent.KEYCODE_CUT);
                }
                break;
            case 9: // Undo (context menu action -> Ctrl+Z fallback)
                if (!ic.performContextMenuAction(android.R.id.undo)) {
                    sendCtrlKey(ic, KeyEvent.KEYCODE_Z, KeyEvent.META_CTRL_ON | KeyEvent.META_CTRL_LEFT_ON);
                }
                break;
            case 10: // Redo (context menu action -> Ctrl+Shift+Z fallback)
                if (!ic.performContextMenuAction(android.R.id.redo)) {
                    sendCtrlKey(
                            ic,
                            KeyEvent.KEYCODE_Z,
                            KeyEvent.META_CTRL_ON | KeyEvent.META_CTRL_LEFT_ON
                                    | KeyEvent.META_SHIFT_ON | KeyEvent.META_SHIFT_LEFT_ON);
                }
                break;
            default:
                break;
        }
    }

    /**
     * Exact grapheme-cluster (`BreakIterator.getCharacterInstance()`) & RTL/LTR (`Bidi` + directionality)
     * `Shift+Arrow` selection algorithm from decompiled `MirrorInputMethodService.w(int)`, falling back
     * to DPAD key injection with `META_SHIFT_ON`.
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
        if (text == null || text.isEmpty()) return false;
        if (Bidi.requiresBidi(text.toCharArray(), 0, text.length())) {
            try {
                int lineStart = text.lastIndexOf('\n', Math.max(0, pos - 1)) + 1;
                int lineEnd = text.indexOf('\n', pos);
                if (lineEnd < 0) lineEnd = text.length();
                if (lineEnd > lineStart) {
                    Bidi bidi = new Bidi(text.substring(lineStart, lineEnd), Bidi.DIRECTION_DEFAULT_LEFT_TO_RIGHT);
                    int localIdx = Math.max(0, Math.min(pos - lineStart, (lineEnd - lineStart) - 1));
                    return (bidi.getLevelAt(localIdx) & 1) != 0;
                }
            } catch (Throwable ignored) {
            }
        }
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
