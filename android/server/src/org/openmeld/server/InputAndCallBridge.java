package org.openmeld.server;

import android.os.SystemClock;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;

import java.lang.reflect.Method;
import java.nio.ByteBuffer;

/**
 * Multi-display touch, smooth scroll, 2-finger pinch, predictive back edge gesture,
 * physical keycode injector, and UID 2000 Telecom call control bridge.
 */
public final class InputAndCallBridge {
    private Object inputManager;
    private Method injectInputEventMethod;
    private Method setDisplayIdMethod;
    private long touchDownTimeMs = 0L;

    public InputAndCallBridge() {
        try {
            Class<?> imCls = Class.forName("android.hardware.input.InputManager");
            Method getInst = null;
            try {
                getInst = imCls.getDeclaredMethod("getInstance");
            } catch (NoSuchMethodException e) {
                Class<?> imGlobal = Class.forName("android.hardware.input.InputManagerGlobal");
                getInst = imGlobal.getDeclaredMethod("getInstance");
                imCls = imGlobal;
            }
            getInst.setAccessible(true);
            inputManager = getInst.invoke(null);
            injectInputEventMethod = imCls.getMethod("injectInputEvent", InputEvent.class, int.class);
            setDisplayIdMethod = InputEvent.class.getDeclaredMethod("setDisplayId", int.class);
            setDisplayIdMethod.setAccessible(true);
        } catch (Throwable ignored) {
        }
    }

    private void inject(InputEvent ev, int displayId) {
        if (inputManager == null || injectInputEventMethod == null) {
            return;
        }
        try {
            if (setDisplayIdMethod != null && displayId >= 0) {
                setDisplayIdMethod.invoke(ev, displayId);
            }
            injectInputEventMethod.invoke(inputManager, ev, 0); // INJECT_INPUT_EVENT_MODE_ASYNC
        } catch (Throwable ignored) {
        }
    }

    public void handleFastInputPayload(byte[] payload) {
        if (payload.length < 39) {
            return;
        }
        ByteBuffer bb = ByteBuffer.wrap(payload);
        int kind = bb.get() & 0xFF;
        int displayId = bb.getInt();
        int action = bb.get() & 0xFF;
        int pointerCount = bb.get() & 0xFF;
        float x1 = bb.getFloat();
        float y1 = bb.getFloat();
        float x2 = bb.getFloat();
        float y2 = bb.getFloat();
        float scrollX = bb.getFloat();
        float scrollY = bb.getFloat();
        int keycode = bb.getInt();
        int metaState = bb.getInt();

        long now = SystemClock.uptimeMillis();
        switch (kind) {
            case 0: // Touch
            case 4: // Predictive Back edge gesture (starts at edge x=2..x1)
                injectSingleTouch(displayId, action, x1, y1, now);
                break;
            case 1: // Smooth Trackpad / Wheel Scroll
                injectScroll(displayId, x1, y1, scrollX, scrollY, now);
                break;
            case 2: // KeyEvent
                int keyAction = (action == 0) ? KeyEvent.ACTION_DOWN : KeyEvent.ACTION_UP;
                KeyEvent kev = new KeyEvent(now, now, keyAction, keycode, 0, metaState,
                        KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD);
                inject(kev, displayId);
                break;
            case 3: // 2-Finger Pinch-to-Zoom
                if (pointerCount >= 2) {
                    injectDualTouch(displayId, action, x1, y1, x2, y2, now);
                }
                break;
            default:
                break;
        }
    }

    private void injectSingleTouch(int displayId, int wireAction, float x, float y, long now) {
        int meAction;
        if (wireAction == 0) {
            touchDownTimeMs = now;
            meAction = MotionEvent.ACTION_DOWN;
        } else if (wireAction == 1) {
            meAction = MotionEvent.ACTION_UP;
        } else if (wireAction == 2) {
            meAction = MotionEvent.ACTION_MOVE;
        } else {
            meAction = MotionEvent.ACTION_CANCEL;
        }
        if (touchDownTimeMs == 0L) {
            touchDownTimeMs = now;
        }

        MotionEvent.PointerProperties[] props = new MotionEvent.PointerProperties[1];
        props[0] = new MotionEvent.PointerProperties();
        props[0].id = 0;
        props[0].toolType = MotionEvent.TOOL_TYPE_FINGER;

        MotionEvent.PointerCoords[] coords = new MotionEvent.PointerCoords[1];
        coords[0] = new MotionEvent.PointerCoords();
        coords[0].x = x;
        coords[0].y = y;
        coords[0].pressure = (meAction == MotionEvent.ACTION_UP) ? 0f : 1.0f;
        coords[0].size = 1.0f;

        MotionEvent ev = MotionEvent.obtain(
                touchDownTimeMs, now, meAction, 1, props, coords,
                0, 0, 1.0f, 1.0f, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
        inject(ev, displayId);
        ev.recycle();
    }

    private void injectDualTouch(int displayId, int wireAction, float x1, float y1, float x2, float y2, long now) {
        MotionEvent.PointerProperties[] props = new MotionEvent.PointerProperties[2];
        MotionEvent.PointerCoords[] coords = new MotionEvent.PointerCoords[2];
        for (int i = 0; i < 2; i++) {
            props[i] = new MotionEvent.PointerProperties();
            props[i].id = i;
            props[i].toolType = MotionEvent.TOOL_TYPE_FINGER;
            coords[i] = new MotionEvent.PointerCoords();
            coords[i].x = (i == 0) ? x1 : x2;
            coords[i].y = (i == 0) ? y1 : y2;
            coords[i].pressure = (wireAction == 1) ? 0f : 1.0f;
            coords[i].size = 1.0f;
        }

        if (wireAction == 0) {
            touchDownTimeMs = now;
            MotionEvent d1 = MotionEvent.obtain(touchDownTimeMs, now, MotionEvent.ACTION_DOWN, 1, props, coords, 0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
            inject(d1, displayId);
            d1.recycle();
            int p2Down = MotionEvent.ACTION_POINTER_DOWN | (1 << MotionEvent.ACTION_POINTER_INDEX_SHIFT);
            MotionEvent d2 = MotionEvent.obtain(touchDownTimeMs, now, p2Down, 2, props, coords, 0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
            inject(d2, displayId);
            d2.recycle();
        } else if (wireAction == 2) {
            MotionEvent mv = MotionEvent.obtain(touchDownTimeMs, now, MotionEvent.ACTION_MOVE, 2, props, coords, 0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
            inject(mv, displayId);
            mv.recycle();
        } else {
            int p2Up = MotionEvent.ACTION_POINTER_UP | (1 << MotionEvent.ACTION_POINTER_INDEX_SHIFT);
            MotionEvent u2 = MotionEvent.obtain(touchDownTimeMs, now, p2Up, 2, props, coords, 0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
            inject(u2, displayId);
            u2.recycle();
            MotionEvent u1 = MotionEvent.obtain(touchDownTimeMs, now, MotionEvent.ACTION_UP, 1, props, coords, 0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
            inject(u1, displayId);
            u1.recycle();
        }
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

    /**
     * Ultra-fast (< 0.2ms) in-process ASCII KeyCharacterMap injection onto a specific displayId.
     * Returns true if every character in text was directly mapped and injected without needing IME/Clipboard.
     */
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

    /**
     * Executes zero-root privileged phone call operations (Answer, Decline, Hangup, Dial, DTMF)
     * and forwards audio routing requests to the companion Helper APK.
     */
    public void executeCallCommand(String action, String argument, WireProtocol.Writer helperWriter) {
        if (action == null) return;
        switch (action) {
            case "answer":
                WireProtocol.execShellCapture("cmd telecom accept-ringing-call || input keyevent 5");
                break;
            case "decline":
            case "hangup":
                WireProtocol.execShellCapture("cmd telecom end-call || input keyevent 6");
                break;
            case "dial":
                if (argument != null && !argument.isEmpty()) {
                    String sanitized = argument.replaceAll("[^0-9+*#,;]", "");
                    if (!sanitized.isEmpty()) {
                        WireProtocol.execShellCapture("am start -a android.intent.action.CALL -d tel:" + sanitized);
                    }
                }
                break;
            case "send_dtmf":
                if (argument != null && !argument.isEmpty()) {
                    char ch = argument.charAt(0);
                    int kc = dtmfCharToKeycode(ch);
                    if (kc > 0) {
                        long now = SystemClock.uptimeMillis();
                        inject(new KeyEvent(now, now, KeyEvent.ACTION_DOWN, kc, 0), 0);
                        inject(new KeyEvent(now, now, KeyEvent.ACTION_UP, kc, 0), 0);
                    }
                }
                break;
            default:
                break;
        }

        // Also forward audio route / mute / speaker state requests to Helper APK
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
