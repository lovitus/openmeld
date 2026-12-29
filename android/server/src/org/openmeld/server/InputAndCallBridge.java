package org.openmeld.server;

import android.os.SystemClock;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;

import java.lang.reflect.Field;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.List;

/**
 * Multi-display microsecond-paced touch, mouse hover, smooth scroll, 10-slot multi-touch & 2-finger pinch,
 * 4-phase Predictive Back / System Edge gestures (`LeftEdgeBack`, `BottomNav`, `TopNotif`),
 * physical keycode injector, global drag-out drop synthesizer, MIUI `INJECT_EVENTS` detector,
 * and Telecom call command bridge (`X0.X2` / `X0.W1` 1:1 parity).
 */
public final class InputAndCallBridge {
    private static final long MAX_TIMING_LAG_MS = 1000L;

    public interface CompatibilityListener {
        void onCompatibilityIssue(int code, String message);
    }

    public interface TouchDownListener {
        void onTouchDown(int displayId);
    }

    private static final class ActivePointer {
        final int virtualId;
        final MotionEvent.PointerProperties props;
        final MotionEvent.PointerCoords coords;
        final long downTimeMs;

        ActivePointer(int virtualId, int slotId, float x, float y, long downTimeMs) {
            this.virtualId = virtualId;
            this.props = new MotionEvent.PointerProperties();
            this.props.id = slotId;
            this.props.toolType = MotionEvent.TOOL_TYPE_FINGER;
            this.coords = new MotionEvent.PointerCoords();
            this.coords.x = x;
            this.coords.y = y;
            this.coords.pressure = 1.0f;
            this.coords.size = 1.0f;
            this.downTimeMs = downTimeMs;
        }
    }

    private Object inputManager;
    private Method injectInputEventMethod;
    private Method setDisplayIdMethod;
    private int injectModeAsync = 0;
    private final DisplaySessionManager displayManager;
    private volatile CompatibilityListener compatibilityListener;
    private volatile TouchDownListener touchDownListener;
    private long lastMiuiSecurityReportMs = 0L;

    // Stateful 10-slot multi-pointer & microsecond pacing state (`X0.X2`)
    private final List<ActivePointer> activePointers = new ArrayList<>(10);
    private MotionEvent.PointerProperties[] scratchProps = new MotionEvent.PointerProperties[0];
    private MotionEvent.PointerCoords[] scratchCoords = new MotionEvent.PointerCoords[0];
    private long gestureDownTimeMs = 0L;
    private long lastEventTimeMs = 0L;
    private int activeDisplayId = -1;

    // Hover state per active hover display
    private int hoveringDisplayId = -1;
    private float lastHoverX = 0f;
    private float lastHoverY = 0f;

    public InputAndCallBridge(DisplaySessionManager displayManager) {
        this.displayManager = displayManager;
        try {
            Class<?> imCls;
            Method getInst;
            try {
                imCls = Class.forName("android.hardware.input.InputManagerGlobal");
                getInst = imCls.getDeclaredMethod("getInstance");
            } catch (ClassNotFoundException e) {
                imCls = Class.forName("android.hardware.input.InputManager");
                getInst = imCls.getDeclaredMethod("getInstance");
            }
            getInst.setAccessible(true);
            inputManager = getInst.invoke(null);
            injectInputEventMethod = imCls.getMethod("injectInputEvent", InputEvent.class, int.class);
            setDisplayIdMethod = InputEvent.class.getDeclaredMethod("setDisplayId", int.class);
            setDisplayIdMethod.setAccessible(true);
            try {
                Field asyncField = Class.forName("android.hardware.input.InputManager")
                        .getDeclaredField("INJECT_INPUT_EVENT_MODE_ASYNC");
                asyncField.setAccessible(true);
                injectModeAsync = asyncField.getInt(null);
            } catch (Throwable ignored) {
                injectModeAsync = 0;
            }
        } catch (Throwable ignored) {
        }
    }

    public void setCompatibilityListener(CompatibilityListener listener) {
        this.compatibilityListener = listener;
    }

    public void setTouchDownListener(TouchDownListener listener) {
        this.touchDownListener = listener;
    }

    private boolean inject(InputEvent ev, int displayId) {
        if (inputManager == null || injectInputEventMethod == null) {
            return false;
        }
        try {
            if (setDisplayIdMethod != null && displayId >= 0) {
                setDisplayIdMethod.invoke(ev, Math.max(0, displayId));
            }
            Object res = injectInputEventMethod.invoke(inputManager, ev, injectModeAsync);
            return !(res instanceof Boolean) || ((Boolean) res).booleanValue();
        } catch (InvocationTargetException ite) {
            Throwable cause = ite.getCause();
            if (cause instanceof SecurityException) {
                String msg = cause.getMessage();
                if (msg != null && (msg.contains("INJECT_EVENTS") || msg.contains("injectInputEvent"))) {
                    long now = System.currentTimeMillis();
                    if (now - lastMiuiSecurityReportMs >= 3000L) {
                        lastMiuiSecurityReportMs = now;
                        CompatibilityListener l = compatibilityListener;
                        if (l != null) {
                            l.onCompatibilityIssue(
                                    1,
                                    "Xiaomi/MIUI/HyperOS blocked input injection (INJECT_EVENTS). "
                                            + "Enable 'Developer options -> USB debugging (Security settings)' on your phone.");
                        }
                    }
                }
            }
            return false;
        } catch (Throwable ignored) {
            return false;
        }
    }

    /**
     * Parses both legacy 39-byte and upgraded 43-byte (`timing_us: u32_be` at bytes 39..43) InputFast packets.
     */
    public void handleFastInputPayload(byte[] payload) {
        if (payload == null || payload.length < 39) {
            return;
        }
        ByteBuffer bb = ByteBuffer.wrap(payload);
        int kind = bb.get() & 0xFF;
        int displayId = bb.getInt();
        int action = bb.get() & 0xFF;
        int pointerCount = bb.get() & 0xFF;
        float rawX1 = bb.getFloat();
        float rawY1 = bb.getFloat();
        float rawX2 = bb.getFloat();
        float rawY2 = bb.getFloat();
        float scrollX = bb.getFloat();
        float scrollY = bb.getFloat();
        int keycode = bb.getInt();
        int metaState = bb.getInt();
        long timingUs = (payload.length >= 43) ? Integer.toUnsignedLong(bb.getInt()) : 0L;

        float x1 = displayManager != null ? displayManager.mapStreamToDisplayX(displayId, rawX1) : rawX1;
        float y1 = displayManager != null ? displayManager.mapStreamToDisplayY(displayId, rawY1) : rawY1;
        float x2 = displayManager != null ? displayManager.mapStreamToDisplayX(displayId, rawX2) : rawX2;
        float y2 = displayManager != null ? displayManager.mapStreamToDisplayY(displayId, rawY2) : rawY2;

        long now = SystemClock.uptimeMillis();
        switch (kind) {
            case 0: { // Touch: 10-slot multi-touch virtual ID (`0` for primary, `pointerCount - 1` when `pointerCount >= 2`)
                if (action == 0) {
                    if (displayManager != null) {
                        displayManager.pokeDisplayInteractiveOnInput(displayId);
                    }
                    TouchDownListener tdl = this.touchDownListener;
                    if (tdl != null) {
                        tdl.onTouchDown(displayId);
                    }
                }
                exitHoverIfActive(displayId, x1, y1, now);
                int virtualSlotId = (pointerCount >= 2) ? (pointerCount - 1) : 0;
                handleTouchPointer(displayId, virtualSlotId, action, x1, y1, timingUs, now);
                break;
            }
            case 1: // Smooth Trackpad / Wheel Scroll
                if (displayManager != null) {
                    displayManager.pokeDisplayInteractiveOnInput(displayId);
                }
                injectScroll(displayId, x1, y1, scrollX, scrollY, now);
                break;
            case 2: // KeyEvent
                if (action == 0 && displayManager != null) {
                    displayManager.pokeDisplayInteractiveOnInput(displayId);
                }
                int keyAction = (action == 0) ? KeyEvent.ACTION_DOWN : KeyEvent.ACTION_UP;
                KeyEvent kev = new KeyEvent(now, now, keyAction, keycode, 0, metaState,
                        KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD);
                inject(kev, displayId);
                break;
            case 3: // Stateful 2-Finger Pinch-to-Zoom
                if (action == 0 && displayManager != null) {
                    displayManager.pokeDisplayInteractiveOnInput(displayId);
                }
                exitHoverIfActive(displayId, x1, y1, now);
                handlePinchGesture(displayId, action, x1, y1, x2, y2, timingUs, now);
                break;
            case 4: // 4-Phase System Edge Gesture (1=LeftEdgeBack, 2=BottomNav, 3=TopNotif)
                if (action == 0 && displayManager != null) {
                    displayManager.pokeDisplayInteractiveOnInput(displayId);
                }
                exitHoverIfActive(displayId, x1, y1, now);
                handleSystemEdgeGesture(displayId, pointerCount, action, x1, y1, timingUs, now);
                break;
            case 5: // Mouse Hover (`ACTION_HOVER_MOVE`, `SOURCE_MOUSE`, `TOOL_TYPE_MOUSE`)
                handleMouseHover(displayId, action, x1, y1, now);
                break;
            default:
                break;
        }
    }

    /**
     * Synthesizes `ACTION_MOVE` + `ACTION_UP` directly onto `MeldInputMethodService`'s `dragCatcherView`
     * screen center when a desktop border-crossing drag handoff occurs (`MirrorServerMain.Q()` parity).
     */
    public synchronized boolean synthesizeDropAtDisplayPoint(int displayId, float rawDisplayX, float rawDisplayY) {
        if (activePointers.isEmpty() || (activeDisplayId >= 0 && activeDisplayId != displayId)) {
            return false;
        }
        long now = Math.max(SystemClock.uptimeMillis(), lastEventTimeMs + 1L);
        ActivePointer primary = activePointers.get(0);
        pointerMove(primary.virtualId, rawDisplayX, rawDisplayY, now);
        while (!activePointers.isEmpty()) {
            ActivePointer top = activePointers.get(activePointers.size() - 1);
            pointerUp(top.virtualId, rawDisplayX, rawDisplayY, now + 2L);
        }
        return true;
    }

    public synchronized void cancelDisplayPointers(int displayId) {
        long now = SystemClock.uptimeMillis();
        if (hoveringDisplayId == displayId) {
            injectMouseHoverEvent(displayId, MotionEvent.ACTION_HOVER_EXIT, lastHoverX, lastHoverY, now);
            hoveringDisplayId = -1;
        }
        if (!activePointers.isEmpty() && (displayId < 0 || activeDisplayId == displayId)) {
            emitPointerMotionEvent(MotionEvent.ACTION_CANCEL, Math.max(now, lastEventTimeMs));
            clearPointerState();
        }
    }

    /**
     * 1:1 port of `X0.X2.l()`: converts relative `timingUs` elapsed since pointer `Down` into a
     * strictly monotonic `SystemClock.uptimeMillis()` timestamp clamped to `[now - 1000ms, now]`.
     */
    private synchronized long resolvePacedEventTime(
            int virtualId,
            long timingUs,
            long now,
            boolean allowRelativeTiming) {
        int idx = findPointerIndex(virtualId);
        if (idx < 0) {
            long t = activePointers.isEmpty() ? now : Math.max(lastEventTimeMs, now);
            lastEventTimeMs = t;
            return t;
        }
        long downTime = activePointers.get(idx).downTimeMs;
        if (allowRelativeTiming && timingUs > 0L && downTime > 0L) {
            long target = downTime + (timingUs / 1000L);
            long clamped = Math.max(Math.min(target, now), now - MAX_TIMING_LAG_MS);
            long monotonic = Math.max(clamped, lastEventTimeMs);
            lastEventTimeMs = monotonic;
            return monotonic;
        }
        long monotonic = Math.max(lastEventTimeMs, now);
        lastEventTimeMs = monotonic;
        return monotonic;
    }

    private synchronized void handleTouchPointer(
            int displayId,
            int virtualId,
            int wireAction,
            float x,
            float y,
            long timingUs,
            long now) {
        long eventTime = resolvePacedEventTime(virtualId, timingUs, now, wireAction != 0);
        if (wireAction == 0) { // Down / Begin
            pointerDown(displayId, virtualId, x, y, eventTime);
        } else if (wireAction == 2) { // Move
            if (findPointerIndex(virtualId) < 0) {
                pointerDown(displayId, virtualId, x, y, eventTime);
            } else {
                pointerMove(virtualId, x, y, eventTime);
            }
        } else if (wireAction == 1) { // Up / End
            pointerUp(virtualId, x, y, eventTime);
        } else { // Cancel (3)
            pointerCancel(virtualId, x, y, eventTime);
        }
    }

    private synchronized void handlePinchGesture(
            int displayId,
            int wireAction,
            float x1,
            float y1,
            float x2,
            float y2,
            long timingUs,
            long now) {
        long eventTime = resolvePacedEventTime(10, timingUs, now, wireAction != 0);
        if (wireAction == 0) { // Begin
            if (findPointerIndex(10) >= 0 || findPointerIndex(11) >= 0) {
                emitPointerMotionEvent(MotionEvent.ACTION_CANCEL, eventTime);
                clearPointerState();
            }
            pointerDown(displayId, 10, x1, y1, eventTime);
            pointerDown(displayId, 11, x2, y2, eventTime);
        } else if (wireAction == 2) { // Move
            if (findPointerIndex(10) < 0 || findPointerIndex(11) < 0) {
                pointerDown(displayId, 10, x1, y1, eventTime);
                pointerDown(displayId, 11, x2, y2, eventTime);
            } else {
                updatePointerCoords(10, x1, y1);
                updatePointerCoords(11, x2, y2);
                if (!emitPointerMotionEvent(MotionEvent.ACTION_MOVE, eventTime)) {
                    clearPointerState();
                }
            }
        } else if (wireAction == 1) { // End
            pointerUp(11, x2, y2, eventTime);
            pointerUp(10, x1, y1, eventTime);
        } else { // Cancel
            pointerCancel(11, x2, y2, eventTime);
            pointerCancel(10, x1, y1, eventTime);
        }
    }

    /**
     * Continuous 4-phase system edge gestures (`kind = 4`):
     * `gestureSubtype` (`pointer_count`): `1 = LeftEdgeBack`, `2 = BottomNav`, `3 = TopNotif`
     * `wireAction`: `0 = Begin, 2 = Move, 1 = End, 3 = Cancel`
     * Anchors `ACTION_DOWN` cleanly on the system gesture edge (`x=1`, `y=dispH-2`, or `y=1`)
     * so Android 14-16 Predictive Back cross-activity animations scrub interactively with microsecond timing!
     */
    private synchronized void handleSystemEdgeGesture(
            int displayId,
            int gestureSubtype,
            int wireAction,
            float x,
            float y,
            long timingUs,
            long now) {
        final int gestureId = 20;
        float adjX = x;
        float adjY = y;
        if (wireAction == 0) {
            if (gestureSubtype == 1) { // LeftEdgeBack
                adjX = Math.min(x, 1.5f);
            } else if (gestureSubtype == 2 && displayManager != null) { // BottomNav
                float bottomEdge = displayManager.mapStreamToDisplayY(displayId, 99999f);
                if (bottomEdge > 10f) {
                    adjY = Math.max(y, bottomEdge - 2.0f);
                }
            } else if (gestureSubtype == 3) { // TopNotif
                adjY = Math.min(y, 1.5f);
            }
        }
        handleTouchPointer(displayId, gestureId, wireAction, adjX, adjY, timingUs, now);
    }

    private synchronized void handleMouseHover(int displayId, int wireAction, float x, float y, long now) {
        if (!activePointers.isEmpty()) {
            return;
        }
        if (wireAction == 3) { // Hover exit / cancel
            exitHoverIfActive(displayId, x, y, now);
            return;
        }
        if (hoveringDisplayId != displayId) {
            if (hoveringDisplayId >= 0) {
                injectMouseHoverEvent(hoveringDisplayId, MotionEvent.ACTION_HOVER_EXIT, lastHoverX, lastHoverY, now);
            }
            hoveringDisplayId = displayId;
            injectMouseHoverEvent(displayId, MotionEvent.ACTION_HOVER_ENTER, x, y, now);
        } else if (Math.abs(x - lastHoverX) < 1.0f && Math.abs(y - lastHoverY) < 1.0f) {
            return;
        }
        lastHoverX = x;
        lastHoverY = y;
        injectMouseHoverEvent(displayId, MotionEvent.ACTION_HOVER_MOVE, x, y, now);
    }

    private synchronized void exitHoverIfActive(int displayId, float x, float y, long now) {
        if (hoveringDisplayId >= 0) {
            int prevDisp = hoveringDisplayId;
            hoveringDisplayId = -1;
            float hx = (prevDisp == displayId) ? x : lastHoverX;
            float hy = (prevDisp == displayId) ? y : lastHoverY;
            injectMouseHoverEvent(prevDisp, MotionEvent.ACTION_HOVER_EXIT, hx, hy, now);
        }
    }

    private void injectMouseHoverEvent(int displayId, int meAction, float x, float y, long now) {
        MotionEvent.PointerProperties[] props = new MotionEvent.PointerProperties[1];
        props[0] = new MotionEvent.PointerProperties();
        props[0].id = 0;
        props[0].toolType = MotionEvent.TOOL_TYPE_MOUSE;

        MotionEvent.PointerCoords[] coords = new MotionEvent.PointerCoords[1];
        coords[0] = new MotionEvent.PointerCoords();
        coords[0].x = x;
        coords[0].y = y;

        MotionEvent ev = MotionEvent.obtain(
                now, now, meAction, 1, props, coords,
                0, 0, 1.0f, 1.0f, 0, 0, InputDevice.SOURCE_MOUSE, 0);
        inject(ev, displayId);
        ev.recycle();
    }

    private void pointerDown(int displayId, int virtualId, float x, float y, long eventTime) {
        int existing = findPointerIndex(virtualId);
        if (existing >= 0) {
            pointerMove(virtualId, x, y, eventTime);
            return;
        }
        if (!activePointers.isEmpty() && activeDisplayId != displayId) {
            emitPointerMotionEvent(MotionEvent.ACTION_CANCEL, eventTime);
            clearPointerState();
        }
        if (activePointers.size() >= 10) {
            return;
        }
        boolean first = activePointers.isEmpty();
        if (first) {
            gestureDownTimeMs = eventTime;
            activeDisplayId = displayId;
            lastEventTimeMs = eventTime;
        }
        int usedMask = 0;
        for (ActivePointer p : activePointers) {
            usedMask |= (1 << p.props.id);
        }
        int slotId = Integer.numberOfTrailingZeros(~usedMask);
        if (slotId < 0 || slotId >= 32) {
            return;
        }
        activePointers.add(new ActivePointer(virtualId, slotId, x, y, eventTime));
        int action = first
                ? MotionEvent.ACTION_DOWN
                : (MotionEvent.ACTION_POINTER_DOWN | ((activePointers.size() - 1) << MotionEvent.ACTION_POINTER_INDEX_SHIFT));
        if (!emitPointerMotionEvent(action, eventTime)) {
            clearPointerState();
        }
    }

    private void pointerMove(int virtualId, float x, float y, long eventTime) {
        int idx = findPointerIndex(virtualId);
        if (idx < 0) return;
        ActivePointer p = activePointers.get(idx);
        if (Math.abs(p.coords.x - x) < 0.05f && Math.abs(p.coords.y - y) < 0.05f) {
            return;
        }
        p.coords.x = x;
        p.coords.y = y;
        p.coords.pressure = 1.0f;
        if (!emitPointerMotionEvent(MotionEvent.ACTION_MOVE, eventTime)) {
            clearPointerState();
        }
    }

    private void pointerUp(int virtualId, float x, float y, long eventTime) {
        int idx = findPointerIndex(virtualId);
        if (idx < 0) return;
        ActivePointer ptr = activePointers.get(idx);
        ptr.coords.x = x;
        ptr.coords.y = y;
        ptr.coords.pressure = 0.0f;
        int action = (activePointers.size() == 1)
                ? MotionEvent.ACTION_UP
                : (MotionEvent.ACTION_POINTER_UP | (idx << MotionEvent.ACTION_POINTER_INDEX_SHIFT));
        boolean ok = emitPointerMotionEvent(action, eventTime);
        activePointers.remove(idx);
        if (!ok || activePointers.isEmpty()) {
            clearPointerState();
        }
    }

    private void pointerCancel(int virtualId, float x, float y, long eventTime) {
        int idx = findPointerIndex(virtualId);
        if (idx < 0) return;
        if (activePointers.size() > 1) {
            pointerUp(virtualId, x, y, eventTime);
            return;
        }
        updatePointerCoords(virtualId, x, y);
        emitPointerMotionEvent(MotionEvent.ACTION_CANCEL, eventTime);
        clearPointerState();
    }

    private void updatePointerCoords(int virtualId, float x, float y) {
        int idx = findPointerIndex(virtualId);
        if (idx >= 0) {
            ActivePointer p = activePointers.get(idx);
            p.coords.x = x;
            p.coords.y = y;
            p.coords.pressure = 1.0f;
        }
    }

    private int findPointerIndex(int virtualId) {
        for (int i = 0; i < activePointers.size(); i++) {
            if (activePointers.get(i).virtualId == virtualId) {
                return i;
            }
        }
        return -1;
    }

    private boolean emitPointerMotionEvent(int action, long eventTime) {
        int count = activePointers.size();
        if (count == 0) return true;
        if (scratchProps.length != count) {
            scratchProps = new MotionEvent.PointerProperties[count];
            scratchCoords = new MotionEvent.PointerCoords[count];
        }
        for (int i = 0; i < count; i++) {
            ActivePointer p = activePointers.get(i);
            scratchProps[i] = p.props;
            scratchCoords[i] = p.coords;
        }
        lastEventTimeMs = Math.max(lastEventTimeMs, eventTime);
        MotionEvent ev = MotionEvent.obtain(
                gestureDownTimeMs,
                lastEventTimeMs,
                action,
                count,
                scratchProps,
                scratchCoords,
                0,
                0,
                1.0f,
                1.0f,
                0,
                0,
                InputDevice.SOURCE_TOUCHSCREEN,
                0);
        boolean ok = inject(ev, activeDisplayId);
        ev.recycle();
        return ok;
    }

    private void clearPointerState() {
        activePointers.clear();
        gestureDownTimeMs = 0L;
        lastEventTimeMs = 0L;
        activeDisplayId = -1;
    }

    private void injectScroll(int displayId, float x, float y, float hScroll, float vScroll, long now) {
        MotionEvent.PointerProperties[] props = new MotionEvent.PointerProperties[1];
        props[0] = new MotionEvent.PointerProperties();
        props[0].id = 0;
        props[0].toolType = MotionEvent.TOOL_TYPE_MOUSE;

        MotionEvent.PointerCoords[] coords = new MotionEvent.PointerCoords[1];
        coords[0] = new MotionEvent.PointerCoords();
        coords[0].x = x;
        coords[0].y = y;
        coords[0].setAxisValue(MotionEvent.AXIS_HSCROLL, hScroll);
        coords[0].setAxisValue(MotionEvent.AXIS_VSCROLL, vScroll);

        MotionEvent ev = MotionEvent.obtain(
                now, now, MotionEvent.ACTION_SCROLL, 1, props, coords,
                0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_MOUSE, 0);
        inject(ev, displayId);
        ev.recycle();
    }

    public void injectKeyTap(int displayId, int keycode, int metaState) {
        long now = SystemClock.uptimeMillis();
        KeyEvent down = new KeyEvent(now, now, KeyEvent.ACTION_DOWN, keycode, 0, metaState,
                KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD);
        KeyEvent up = new KeyEvent(now, now, KeyEvent.ACTION_UP, keycode, 0, metaState,
                KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD);
        inject(down, displayId);
        inject(up, displayId);
    }

    public boolean tryInjectAsciiKeyEvents(int displayId, String text) {
        if (text == null || text.isEmpty()) return true;
        for (int i = 0; i < text.length(); i++) {
            char c = text.charAt(i);
            if (c < 0x20 || c > 0x7E) {
                return false;
            }
        }
        try {
            KeyCharacterMap kcm = KeyCharacterMap.load(KeyCharacterMap.VIRTUAL_KEYBOARD);
            KeyEvent[] events = kcm.getEvents(text.toCharArray());
            if (events == null || events.length == 0) {
                return false;
            }
            for (KeyEvent ev : events) {
                inject(ev, displayId);
            }
            return true;
        } catch (Throwable t) {
            return false;
        }
    }

    public void executeCallCommand(String action, String argument, PstnCallEngine pstnEngine, WireProtocol.Writer helperWriter) {
        if (action == null) return;
        switch (action) {
            case "answer":
                if (pstnEngine == null || !pstnEngine.answerCall()) {
                    WireProtocol.execShellCapture("cmd telecom accept-ringing-call || input keyevent 5");
                }
                break;
            case "decline":
            case "hangup":
                if (pstnEngine == null || !pstnEngine.endCall()) {
                    WireProtocol.execShellCapture("cmd telecom end-call || input keyevent 6");
                }
                break;
            case "dial":
                if (argument != null && !argument.isEmpty()) {
                    String sanitized = argument.replaceAll("[^0-9+*#,;]", "");
                    if (!sanitized.isEmpty()) {
                        if (pstnEngine != null) {
                            pstnEngine.recordOutboundDialNumber(sanitized);
                        }
                        WireProtocol.execShellCapture("am start -a android.intent.action.CALL -d tel:" + sanitized);
                    }
                }
                break;
            case "open_dialer":
                if (pstnEngine != null) {
                    pstnEngine.openActiveDialerUi();
                } else {
                    WireProtocol.execShellCapture("am start -a android.intent.action.DIAL >/dev/null 2>&1 || true");
                }
                break;
            case "send_dtmf":
                if (argument != null && !argument.isEmpty()) {
                    int kc = dtmfCharToKeycode(argument.charAt(0));
                    if (kc > 0) {
                        long now = SystemClock.uptimeMillis();
                        inject(new KeyEvent(now, now, KeyEvent.ACTION_DOWN, kc, 0), 0);
                        inject(new KeyEvent(now, now, KeyEvent.ACTION_UP, kc, 0), 0);
                    }
                }
                break;
            case "set_mute":
                if (pstnEngine != null) {
                    boolean mute = "true".equalsIgnoreCase(argument) || "1".equals(argument);
                    pstnEngine.setMicrophoneMute(mute);
                }
                break;
            case "set_speaker":
                if (pstnEngine != null) {
                    boolean spk = "true".equalsIgnoreCase(argument) || "1".equals(argument);
                    pstnEngine.setSpeakerphone(spk);
                }
                break;
            case "route_to_phone":
                if (pstnEngine != null) {
                    pstnEngine.setCallAudioOnHost(false);
                }
                break;
            default:
                break;
        }

        if (helperWriter != null) {
            try {
                org.json.JSONObject fwd = new org.json.JSONObject();
                fwd.put("type", "call_command");
                fwd.put("action", action);
                if (argument != null) fwd.put("argument", argument);
                helperWriter.sendJson(fwd);
            } catch (Exception ignored) {
            }
        }
    }

    private static int dtmfCharToKeycode(char c) {
        if (c >= '0' && c <= '9') return KeyEvent.KEYCODE_0 + (c - '0');
        if (c == '*') return KeyEvent.KEYCODE_STAR;
        if (c == '#') return KeyEvent.KEYCODE_POUND;
        return -1;
    }
}
