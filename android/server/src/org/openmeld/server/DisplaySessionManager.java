package org.openmeld.server;

import android.app.ActivityOptions;
import android.app.KeyguardManager;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ActivityInfo;
import android.content.pm.LauncherActivityInfo;
import android.content.pm.LauncherApps;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.content.res.Configuration;
import android.graphics.Rect;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.os.Binder;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.IBinder;
import android.os.IInterface;
import android.os.Looper;
import android.os.Parcel;
import android.os.ParcelFileDescriptor;
import android.os.PowerManager;
import android.os.Process;
import android.os.SystemClock;
import android.os.UserHandle;
import android.os.UserManager;
import android.net.Uri;
import android.provider.Settings;
import android.util.DisplayMetrics;
import android.util.Log;
import android.view.Display;
import android.view.KeyEvent;
import android.view.RoundedCorner;
import android.view.Surface;
import android.view.WindowInsets;

import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.lang.reflect.Constructor;
import java.lang.reflect.Field;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.Executor;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Multi-window display, VirtualDisplay (Fusion), Android 16+ `VirtualDeviceManager` (`X0.H3` parity),
 * async MediaCodec + FrameAck ABR (`X0.K1`/`S1`), `IWindowManager.setDisplayImePolicy(displayId, 0)`,
 * forwarded titlebar insets with `24 x 250ms` retry (`X0.W1.c()`), per-display `DisplayKeepAwakeController`
 * (`X0.Y2`/`Z2`), `FLAG_SECURE` sweep-line coverage watcher (`X0.C0107d3`), and `display_task_changed` monitor.
 */
public final class DisplaySessionManager {
    // Public & hidden VirtualDisplay flags for Android 12-16 (0xFECB = 65227)
    private static final int VD_FLAG_PUBLIC                         = 1 << 0;  // 1
    private static final int VD_FLAG_PRESENTATION                   = 1 << 1;  // 2
    private static final int VD_FLAG_SECURE                         = 1 << 2;  // 4
    private static final int VD_FLAG_OWN_CONTENT_ONLY               = 1 << 3;  // 8
    private static final int VD_FLAG_AUTO_MIRROR                    = 1 << 4;  // 16
    private static final int VD_FLAG_SUPPORTS_TOUCH                 = 1 << 6;  // 64
    private static final int VD_FLAG_ROTATES_WITH_CONTENT           = 1 << 7;  // 128
    private static final int VD_FLAG_DESTROY_CONTENT_ON_REMOVAL     = 1 << 8;  // 256
    private static final int VD_FLAG_SHOULD_SHOW_SYSTEM_DECORATIONS = 1 << 9;  // 512
    private static final int VD_FLAG_TRUSTED                        = 1 << 10; // 1024
    private static final int VD_FLAG_OWN_DISPLAY_GROUP              = 1 << 11; // 2048
    private static final int VD_FLAG_ALWAYS_UNLOCKED                = 1 << 12; // 4096
    private static final int VD_FLAG_TOUCH_FEEDBACK_DISABLED        = 1 << 13; // 8192
    private static final int VD_FLAG_OWN_FOCUS                      = 1 << 14; // 16384
    private static final int VD_FLAG_DEVICE_DISPLAY_GROUP           = 1 << 15; // 32768
    private static final int FUSION_BASE_FLAGS                      = 0xFFCB;  // 65483 (includes VD_FLAG_DESTROY_CONTENT_ON_REMOVAL)
    // Flags managed directly by Android 16+ VirtualDeviceManager (`X0.C0188u0`: 512 | 2048 | 4096 | 32768 = 0x9A00 = 39424)
    private static final int VDM_STRIPPED_FLAGS_MASK                = 0x9A00;

    private static final int DISPLAY_IME_POLICY_LOCAL = 0;
    public static final int REMOVE_MODE_MOVE_CONTENT_TO_PRIMARY = 1;
    public static final int REMOVE_MODE_DESTROY_CONTENT = 2;
    private static final int MOVE_TASK_NO_USER_ACTION = 2;
    private static final int SCALED_MAX_CAP = 2400;
    private static final int PINNED_COMPAT_MAX_CAP = 2400;
    private static final int MIN_DIMENSION = 240;
    private static final long MAX_UNACKED_BYTES = 3L * 1024L * 1024L; // 3 MB congestion gate
    private static final int MAX_INSET_RETRIES = 24; // 24 x 250ms = 6s (`X0.W1.c()`)
    private static final long INSET_RETRY_INTERVAL_MS = 250L;
    private static final String LOG_TAG = "OpenMeld";

    public interface EventSink {
        void onControlEvent(JSONObject event);
        void onDisplayResetInput(int displayId);
    }

    private final Context systemContext;
    private final DisplayKeepAwakeController keepAwakeController;
    private final HandlerThread insetThread;
    private final Handler insetHandler;
    private final Map<Integer, ActiveStream> activeStreams = new ConcurrentHashMap<>();
    // Strict cycle-free lock hierarchy (ZERO nested OpenMeld locks):
    // - displayLifecycleLock: stream creation / replacement / teardown on activeStreams (only ever calls pure-leaf ActiveStream.codecLock)
    // - taskStackLock: pure leaf lock guarding IActivityTaskManager TaskStackListener registration
    // - monitorLock: pure leaf condition lock (NEVER calls any method or acquires any lock inside synchronized (monitorLock))
    private final Object displayLifecycleLock = new Object();
    private final Object taskStackLock = new Object();
    private final Object monitorLock = new Object();
    private final Object keyguardStateLock = new Object();
    private volatile EventSink eventSink;
    private volatile Runnable taskStackWakeListener;
    private volatile Runnable telemetryStateWakeListener;
    private static volatile Object cachedWmForRemoveMode;
    private static volatile Method cachedSetRemoveContentModeMethod;
    private static volatile boolean setRemoveContentModeProbed;
    private Object iActivityTaskManager;
    private Object taskStackListenerProxy;
    private volatile boolean taskStackListenerRegistered = false;
    private volatile KeyguardManager cachedKeyguardManager;
    private volatile Object cachedWmServiceForKeyguard;
    private volatile Method cachedWmsIsKeyguardLockedMethod;
    private Boolean lastKeyguardLocked = null;
    private Boolean lastKeyguardBouncerSecure = null;
    private volatile Boolean defaultFusionDarkMode = null;
    private volatile boolean windowTopologyDirty = true;
    private volatile long nextScheduledMonitorWakeUptimeMs = 0L;
    private volatile long lastSecureCoverageCheckMs = 0L;
    private DisplayManager.DisplayListener rotationListener;
    private int lastMainMaxSize = 1920;
    private int lastMainBitrate = 12_000_000;
    private int lastMainFps = 60;
    private volatile WireProtocol.Writer mainMirrorWriter;
    private int lastPhysicalW = 0;
    private int lastPhysicalH = 0;

    private final Runnable keyguardCheck220Runnable = () -> {
        if (!activeStreams.containsKey(0)) {
            return;
        }
        synchronized (monitorLock) {
            monitorLock.notifyAll();
        }
    };

    private final Runnable keyguardCheck600Runnable = () -> {
        if (!activeStreams.containsKey(0)) {
            return;
        }
        synchronized (monitorLock) {
            monitorLock.notifyAll();
        }
    };

    private final Runnable keyguardPostInputArmRunnable = this::armPostInputKeyguardCheck;

    public DisplaySessionManager(Context systemContext) {
        this.systemContext = systemContext;
        this.keepAwakeController = new DisplayKeepAwakeController(systemContext);
        this.insetThread = new HandlerThread("OpenMeld-Insets");
        this.insetThread.start();
        this.insetHandler = new Handler(this.insetThread.getLooper());
        registerMainRotationWatcher();
        startTaskAndSecureMonitor();
    }

    /**
     * Non-blocking async keep-awake poke (`MirrorServerMain.s0()` / `X0.Z2` parity):
     * Performs ONLY an in-memory timestamp check (<50ns, ZERO synchronous Binder IPC on the input thread!)
     * and dispatches any `IPowerManager.userActivity` / wake maintenance onto `DisplayKeepAwakeController`'s
     * background `HandlerThread`.
     */
    public void pokeDisplayInteractiveOnInput(int displayId) {
        int safeId = Math.max(0, displayId);
        boolean mainOpen = (safeId == 0) && activeStreams.containsKey(0);
        if (safeId == 0 && !mainOpen) {
            return;
        }
        keepAwakeController.pokeOnInputAsync(safeId, mainOpen);
    }

    /**
     * Non-blocking post-input Keyguard transition probe (+220ms & +600ms) for `Display 0`:
     * Zero Binder IPC on the input thread, zero heap allocations, and zero steady-state polling when idle.
     */
    public void scheduleKeyguardCheckAfterInputAsync(int displayId) {
        if (displayId != 0 || insetHandler == null || !activeStreams.containsKey(0)) {
            return;
        }
        insetHandler.post(keyguardPostInputArmRunnable);
    }

    private void armPostInputKeyguardCheck() {
        if (!activeStreams.containsKey(0) || insetHandler == null) {
            return;
        }
        boolean locked;
        synchronized (keyguardStateLock) {
            locked = Boolean.TRUE.equals(lastKeyguardLocked);
        }
        if (!locked && !isDeviceKeyguardLocked()) {
            return;
        }
        insetHandler.removeCallbacks(keyguardCheck220Runnable);
        insetHandler.removeCallbacks(keyguardCheck600Runnable);
        insetHandler.postDelayed(keyguardCheck220Runnable, 220L);
        insetHandler.postDelayed(keyguardCheck600Runnable, 600L);
    }

    /**
     * Fast in-process Keyguard lock check via `KeyguardManager` with reflection fallback on
     * `WindowManagerGlobal.getWindowManagerService().isKeyguardLocked()` for 100% reliability in `app_process`.
     */
    public boolean isDeviceKeyguardLocked() {
        KeyguardManager km = this.cachedKeyguardManager;
        if (km == null && systemContext != null) {
            try {
                km = (KeyguardManager) systemContext.getSystemService(Context.KEYGUARD_SERVICE);
                this.cachedKeyguardManager = km;
            } catch (Throwable ignored) {
            }
        }
        if (km != null) {
            try {
                if (km.isKeyguardLocked() || km.isDeviceLocked()) {
                    return true;
                }
            } catch (Throwable ignored) {
            }
        }
        try {
            Object wms = this.cachedWmServiceForKeyguard;
            if (wms == null) {
                try {
                    Class<?> wmgCls = Class.forName("android.view.WindowManagerGlobal");
                    wms = wmgCls.getMethod("getWindowManagerService").invoke(null);
                } catch (Throwable ignored) {
                }
                if (wms == null) {
                    Class<?> smCls = Class.forName("android.os.ServiceManager");
                    IBinder wmBinder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "window");
                    if (wmBinder != null) {
                        wms = Class.forName("android.view.IWindowManager$Stub")
                                .getMethod("asInterface", IBinder.class)
                                .invoke(null, wmBinder);
                    }
                }
                this.cachedWmServiceForKeyguard = wms;
            }
            if (wms != null) {
                Method isLockedMethod = this.cachedWmsIsKeyguardLockedMethod;
                if (isLockedMethod == null) {
                    isLockedMethod = wms.getClass().getMethod("isKeyguardLocked");
                    this.cachedWmsIsKeyguardLockedMethod = isLockedMethod;
                }
                Object res = isLockedMethod.invoke(wms);
                if (res instanceof Boolean && ((Boolean) res).booleanValue()) {
                    return true;
                }
            }
        } catch (Throwable ignored) {
        }
        return false;
    }

    /**
     * Streams `wmBinder.dump(..., new String[]{"windows"})` line-by-line ONLY while `Display 0` is mirrored
     * AND Keyguard is locked (0% overhead during normal unlocked use or Fusion-only use) to detect Samsung One UI /
     * SystemUI `NotificationShade` / `Keyguard` / `Bouncer` PIN pad with `FLAG_SECURE` (`0x2000`) or
     * `userActivityTimeout=10000` on `mDisplayId=0`.
     */
    private boolean isKeyguardBouncerSecureInProcess() {
        if (!activeStreams.containsKey(0) || !isDeviceKeyguardLocked()) {
            return false;
        }
        try {
            Class<?> smCls = Class.forName("android.os.ServiceManager");
            final IBinder wmBinder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "window");
            if (wmBinder == null) {
                return false;
            }

            ParcelFileDescriptor[] pipe = ParcelFileDescriptor.createPipe();
            final ParcelFileDescriptor readSide = pipe[0];
            final ParcelFileDescriptor writeSide = pipe[1];

            Thread writerThread = new Thread(() -> {
                try {
                    wmBinder.dump(writeSide.getFileDescriptor(), new String[]{"windows"});
                } catch (Throwable ignored) {
                } finally {
                    try { writeSide.close(); } catch (Throwable ignored) {}
                }
            }, "OpenMeld-WmKeyguardDump");
            writerThread.setDaemon(true);
            writerThread.start();

            try (BufferedReader br = new BufferedReader(
                    new InputStreamReader(new ParcelFileDescriptor.AutoCloseInputStream(readSide), StandardCharsets.UTF_8))) {
                boolean inCandidateWindow = false;
                int curDisplayId = 0;
                boolean sawViewVisZero = false;
                boolean hiddenOrOffscreen = false;
                boolean secureOrBouncerTimeout = false;
                String line;
                while ((line = br.readLine()) != null) {
                    int leadingSpaces = 0;
                    while (leadingSpaces < line.length() && line.charAt(leadingSpaces) == ' ') {
                        leadingSpaces++;
                    }
                    String t = line.trim();
                    if (t.isEmpty()) {
                        continue;
                    }
                    if (t.startsWith("Window #") && t.contains("Window{")) {
                        if (inCandidateWindow
                                && curDisplayId == 0
                                && sawViewVisZero
                                && !hiddenOrOffscreen
                                && secureOrBouncerTimeout) {
                            return true;
                        }
                        String lower = t.toLowerCase(Locale.US);
                        inCandidateWindow = lower.contains("notificationshade")
                                || lower.contains("keyguard")
                                || lower.contains("bouncer");
                        curDisplayId = 0;
                        sawViewVisZero = false;
                        hiddenOrOffscreen = false;
                        secureOrBouncerTimeout = false;
                        continue;
                    }
                    if (leadingSpaces < 4) {
                        if (inCandidateWindow
                                && curDisplayId == 0
                                && sawViewVisZero
                                && !hiddenOrOffscreen
                                && secureOrBouncerTimeout) {
                            return true;
                        }
                        inCandidateWindow = false;
                        continue;
                    }
                    if (!inCandidateWindow) {
                        continue;
                    }
                    int dIdx = t.indexOf("mDisplayId=");
                    if (dIdx >= 0) {
                        curDisplayId = parseLeadingInt(t, dIdx + 11, 0);
                    }
                    if (hasExactTokenValue(t, "mViewVisibility=", "0x0")) {
                        sawViewVisZero = true;
                    }
                    if (t.contains("mViewVisibility=0x4")
                            || t.contains("mViewVisibility=0x8")
                            || t.contains("isOnScreen=false")
                            || t.contains("mHasSurface=false")) {
                        hiddenOrOffscreen = true;
                    }
                    if (t.contains("FLAG_SECURE")
                            || (t.contains("fl=") && (hasHexFlag(t, "fl=", 0x2000) || hasSymbolicSecureFlag(t)))) {
                        secureOrBouncerTimeout = true;
                    } else {
                        int uaIdx = t.indexOf("userActivityTimeout=");
                        if (uaIdx >= 0 && parseLeadingInt(t, uaIdx + 20, -1) == 10000) {
                            secureOrBouncerTimeout = true;
                        }
                    }
                }
                return inCandidateWindow
                        && curDisplayId == 0
                        && sawViewVisZero
                        && !hiddenOrOffscreen
                        && secureOrBouncerTimeout;
            }
        } catch (Throwable ignored) {
            return false;
        }
    }

    private static boolean hasExactTokenValue(String line, String prefix, String expected) {
        int idx = line.indexOf(prefix);
        if (idx < 0) {
            return false;
        }
        int start = idx + prefix.length();
        int end = start + expected.length();
        if (end > line.length() || !line.regionMatches(start, expected, 0, expected.length())) {
            return false;
        }
        if (end == line.length()) {
            return true;
        }
        char next = line.charAt(end);
        return Character.isWhitespace(next) || next == '}' || next == ',' || next == ';';
    }

    private static boolean hasSymbolicSecureFlag(String line) {
        int idx = line.indexOf("fl=");
        if (idx < 0) {
            return false;
        }
        int pos = idx + 3;
        while (pos < line.length()) {
            int found = line.indexOf("SECURE", pos);
            if (found < 0) {
                return false;
            }
            boolean leftBoundary = (found == idx + 3)
                    || !Character.isLetterOrDigit(line.charAt(found - 1));
            int rightIdx = found + 6;
            boolean rightBoundary = (rightIdx >= line.length())
                    || (!Character.isLetterOrDigit(line.charAt(rightIdx)) && line.charAt(rightIdx) != '_');
            if (leftBoundary && rightBoundary) {
                return true;
            }
            pos = rightIdx;
        }
        return false;
    }

    public void emitKeyguardStateIfChanged(boolean force) {
        EventSink sink = this.eventSink;
        if (sink == null) {
            return;
        }
        boolean locked = isDeviceKeyguardLocked();
        boolean bouncerSecure = locked && activeStreams.containsKey(0) && isKeyguardBouncerSecureInProcess();
        boolean shouldEmit;
        synchronized (keyguardStateLock) {
            boolean changed = (lastKeyguardLocked == null || lastKeyguardLocked.booleanValue() != locked)
                    || (lastKeyguardBouncerSecure == null || lastKeyguardBouncerSecure.booleanValue() != bouncerSecure);
            if (changed) {
                lastKeyguardLocked = Boolean.valueOf(locked);
                lastKeyguardBouncerSecure = Boolean.valueOf(bouncerSecure);
            }
            shouldEmit = force || changed;
        }
        if (!shouldEmit) {
            return;
        }
        try {
            JSONObject ev = new JSONObject();
            ev.put("type", "keyguard_state_changed");
            ev.put("display_id", 0);
            ev.put("locked", locked);
            ev.put("bouncer_secure", bouncerSecure);
            sink.onControlEvent(ev);
        } catch (Exception ignored) {
        }
        notifyTelemetryStateMaybeChanged();
    }

    private void clearKeyguardMonitorStateOnMainClose() {
        if (insetHandler != null) {
            insetHandler.removeCallbacks(keyguardPostInputArmRunnable);
            insetHandler.removeCallbacks(keyguardCheck220Runnable);
            insetHandler.removeCallbacks(keyguardCheck600Runnable);
        }
        synchronized (keyguardStateLock) {
            lastKeyguardLocked = null;
            lastKeyguardBouncerSecure = null;
        }
    }

    public void notifyForegroundPackageChanged() {
        this.windowTopologyDirty = true;
    }

    public void setEventSink(EventSink sink) {
        this.eventSink = sink;
    }

    public void setTaskStackWakeListener(Runnable listener) {
        this.taskStackWakeListener = listener;
    }

    public void setTelemetryStateWakeListener(Runnable listener) {
        this.telemetryStateWakeListener = listener;
    }

    public void rescheduleOnBackgroundHandler(Runnable task, long delayMs) {
        if (task == null) {
            return;
        }
        if (insetHandler == null) {
            if (delayMs <= 0L) {
                task.run();
            }
            return;
        }
        insetHandler.removeCallbacks(task);
        if (delayMs <= 0L) {
            insetHandler.post(task);
        } else {
            insetHandler.postDelayed(task, delayMs);
        }
    }

    private void notifyTelemetryStateMaybeChanged() {
        final Runnable listener = this.telemetryStateWakeListener;
        if (listener == null) {
            return;
        }
        if (insetHandler != null) {
            insetHandler.removeCallbacks(listener);
            insetHandler.post(listener);
        } else {
            try {
                listener.run();
            } catch (Throwable ignored) {
            }
        }
    }

    public boolean hasActiveStream(int displayId) {
        return activeStreams.containsKey(displayId);
    }

    public int getStreamUserId(int displayId) {
        if (displayId <= 0) {
            return 0;
        }
        ActiveStream s = activeStreams.get(displayId);
        return (s != null && s.isVirtual) ? Math.max(0, s.userId) : 0;
    }

    private void notifyStreamOpened() {
        ensureTaskStackListenerRegistered();
        synchronized (monitorLock) {
            windowTopologyDirty = true;
            monitorLock.notifyAll();
        }
    }

    private void notifyStreamsChanged() {
        synchronized (monitorLock) {
            monitorLock.notifyAll();
        }
    }

    private void ensureTaskStackListenerRegistered() {
        if (taskStackListenerRegistered) {
            return;
        }
        synchronized (taskStackLock) {
            if (taskStackListenerRegistered) {
                return;
            }
            try {
                if (iActivityTaskManager == null) {
                    try {
                        Class<?> smCls = Class.forName("android.os.ServiceManager");
                        IBinder binder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "activity_task");
                        if (binder != null) {
                            iActivityTaskManager = Class.forName("android.app.IActivityTaskManager$Stub")
                                    .getMethod("asInterface", IBinder.class)
                                    .invoke(null, binder);
                        }
                    } catch (Throwable ignored) {
                    }
                    if (iActivityTaskManager == null) {
                        Class<?> atmCls = Class.forName("android.app.ActivityTaskManager");
                        Method getSvc = atmCls.getDeclaredMethod("getService");
                        getSvc.setAccessible(true);
                        iActivityTaskManager = getSvc.invoke(null);
                    }
                }
                if (iActivityTaskManager == null) {
                    return;
                }
                Class<?> listenerIface = Class.forName("android.app.ITaskStackListener");
                if (taskStackListenerProxy == null) {
                    Class<?> stubCls = Class.forName("android.app.ITaskStackListener$Stub");
                    TaskStackBinderStub rawBinder = new TaskStackBinderStub();
                    taskStackListenerProxy = stubCls.getMethod("asInterface", IBinder.class).invoke(null, rawBinder);
                }
                if (taskStackListenerProxy != null) {
                    Method reg = iActivityTaskManager.getClass().getMethod("registerTaskStackListener", listenerIface);
                    reg.invoke(iActivityTaskManager, taskStackListenerProxy);
                    taskStackListenerRegistered = true;
                }
            } catch (Throwable ignored) {
                taskStackListenerRegistered = false;
            }
        }
    }

    private void unregisterTaskStackListenerIfNeeded() {
        if (!taskStackListenerRegistered) {
            return;
        }
        synchronized (taskStackLock) {
            if (!taskStackListenerRegistered || iActivityTaskManager == null || taskStackListenerProxy == null) {
                taskStackListenerRegistered = false;
                return;
            }
            try {
                Class<?> listenerIface = Class.forName("android.app.ITaskStackListener");
                Method unreg = iActivityTaskManager.getClass().getMethod("unregisterTaskStackListener", listenerIface);
                unreg.invoke(iActivityTaskManager, taskStackListenerProxy);
            } catch (Throwable ignored) {
            } finally {
                taskStackListenerRegistered = false;
            }
        }
    }

    /**
     * Pure-reflection AIDL Binder receiver for `android.app.ITaskStackListener`:
     * Zero compile-time dependency on hidden framework stubs; returns `null` from `queryLocalInterface`
     * so `ITaskStackListener.Stub.asInterface(this)` wraps `this` in `ITaskStackListener.Stub.Proxy`,
     * delivering all `oneway` task-stack transitions from `system_server` directly to `onTransact`.
     */
    private final class TaskStackBinderStub extends Binder {
        private static final String DESCRIPTOR = "android.app.ITaskStackListener";

        @Override
        public IInterface queryLocalInterface(String descriptor) {
            return null;
        }

        @Override
        protected boolean onTransact(int code, Parcel data, Parcel reply, int flags) {
            if (code == INTERFACE_TRANSACTION) {
                if (reply != null) {
                    reply.writeString(DESCRIPTOR);
                }
                return true;
            }
            windowTopologyDirty = true;
            synchronized (monitorLock) {
                monitorLock.notifyAll();
            }
            Runnable wake = taskStackWakeListener;
            if (wake != null) {
                try {
                    wake.run();
                } catch (Throwable ignored) {
                }
            }
            return true;
        }
    }

    public boolean hasNonVdmImeStreamsOpen() {
        for (ActiveStream s : activeStreams.values()) {
            if (!s.vdmImeBound) {
                return true;
            }
        }
        return false;
    }

    /**
     * Hardware H.264/HEVC YUV420 requires even-2 dimensions (never distort aspect ratio with align8!).
     */
    public static int alignEven2(int v) {
        int clamped = Math.max(MIN_DIMENSION, v);
        return clamped & ~1;
    }

    /**
     * Fusion VirtualDisplay geometry calculation (1:1 parity with Desktop `MirrorViewport.ForWindow`):
     * - `pinsDensity == false`: caps max side to 2400 while preserving requested `dpi` verbatim so
     *   live window width/height resizes never trigger `CONFIG_DENSITY (0x1000)` activity relaunches.
     * - `pinsDensity == true`: Compatibility Resolution mode — caps max side to 2400 and preserves `dpi`.
     */
    public static int[] computeFusionGeometry(int reqW, int reqH, int reqDpi, boolean pinsDensity) {
        int w = reqW > 0 ? reqW : 960;
        int h = reqH > 0 ? reqH : 1280;
        int dpi = Math.max(72, reqDpi > 0 ? reqDpi : 220);
        int maxCap = pinsDensity ? PINNED_COMPAT_MAX_CAP : SCALED_MAX_CAP;
        int maxSide = Math.max(w, h);
        float scale = maxSide > maxCap ? ((float) maxCap / (float) maxSide) : 1.0f;
        int outW = alignEven2(Math.round(w * scale));
        int outH = alignEven2(Math.round(h * scale));
        return new int[]{outW, outH, dpi};
    }

    public float mapStreamToDisplayX(int displayId, float x) {
        ActiveStream s = activeStreams.get(displayId);
        if (s == null || s.width <= 0 || s.srcWidth <= 0 || s.width == s.srcWidth) {
            return x;
        }
        return Math.max(0f, Math.min((x / (float) s.width) * (float) s.srcWidth, s.srcWidth - 1));
    }

    public float mapStreamToDisplayY(int displayId, float y) {
        ActiveStream s = activeStreams.get(displayId);
        if (s == null || s.height <= 0 || s.srcHeight <= 0 || s.height == s.srcHeight) {
            return y;
        }
        return Math.max(0f, Math.min((y / (float) s.height) * (float) s.srcHeight, s.srcHeight - 1));
    }

    public float mapDisplayToStreamX(int displayId, float x) {
        ActiveStream s = activeStreams.get(displayId);
        if (s == null || s.srcWidth <= 0 || s.width <= 0 || s.width == s.srcWidth) {
            return x;
        }
        return x * ((float) s.width / (float) s.srcWidth);
    }

    public float mapDisplayToStreamY(int displayId, float y) {
        ActiveStream s = activeStreams.get(displayId);
        if (s == null || s.srcHeight <= 0 || s.height <= 0 || s.height == s.srcHeight) {
            return y;
        }
        return y * ((float) s.height / (float) s.srcHeight);
    }

    private void registerMainRotationWatcher() {
        if (systemContext == null) return;
        try {
            final DisplayManager dm = (DisplayManager) systemContext.getSystemService(Context.DISPLAY_SERVICE);
            if (dm == null) return;
            Handler h = new Handler(Looper.getMainLooper());
            rotationListener = new DisplayManager.DisplayListener() {
                @Override
                public void onDisplayAdded(int displayId) {}

                @Override
                public void onDisplayRemoved(int displayId) {}

                @Override
                public void onDisplayChanged(int displayId) {
                    if (displayId != Display.DEFAULT_DISPLAY) return;
                    notifyTelemetryStateMaybeChanged();
                    if (!activeStreams.containsKey(0) || mainMirrorWriter == null) return;
                    int[] cur = queryRotatedDisplayMetrics(systemContext);
                    if (cur[0] != lastPhysicalW || cur[1] != lastPhysicalH) {
                        reopenMainDisplayOnRotationIfActive(cur);
                    }
                }
            };
            dm.registerDisplayListener(rotationListener, h);
        } catch (Throwable ignored) {
        }
    }

    public static int[] queryRotatedDisplayMetrics(Context ctx) {
        try {
            Class<?> dmgCls = Class.forName("android.hardware.display.DisplayManagerGlobal");
            Object dmg = dmgCls.getMethod("getInstance").invoke(null);
            Object info = dmgCls.getMethod("getDisplayInfo", int.class).invoke(dmg, 0);
            if (info != null) {
                Class<?> ic = info.getClass();
                int lw = ic.getDeclaredField("logicalWidth").getInt(info);
                int lh = ic.getDeclaredField("logicalHeight").getInt(info);
                int ldpi = ic.getDeclaredField("logicalDensityDpi").getInt(info);
                if (lw > 0 && lh > 0) {
                    return new int[]{lw, lh, ldpi > 0 ? ldpi : 420};
                }
            }
        } catch (Throwable ignored) {
        }
        if (ctx != null) {
            try {
                DisplayManager dm = (DisplayManager) ctx.getSystemService(Context.DISPLAY_SERVICE);
                if (dm != null) {
                    Display d = dm.getDisplay(Display.DEFAULT_DISPLAY);
                    if (d != null) {
                        DisplayMetrics metrics = new DisplayMetrics();
                        d.getRealMetrics(metrics);
                        if (metrics.widthPixels > 0 && metrics.heightPixels > 0) {
                            return new int[]{metrics.widthPixels, metrics.heightPixels, metrics.densityDpi};
                        }
                    }
                }
            } catch (Throwable ignored) {
            }
        }
        return queryPhysicalDisplayMetrics();
    }

    public static int[] queryPhysicalDisplayMetrics() {
        int w = 1080, h = 2400, dpi = 420;
        try {
            String wmSize = WireProtocol.execShellCapture("wm size");
            for (String line : wmSize.split("\n")) {
                if (line.contains("size:")) {
                    String dim = line.substring(line.indexOf("size:") + 5).trim();
                    String[] parts = dim.split("x");
                    if (parts.length == 2) {
                        w = Integer.parseInt(parts[0].trim());
                        h = Integer.parseInt(parts[1].trim());
                    }
                }
            }
            dpi = queryPhoneDensityDpi(dpi);
        } catch (Exception ignored) {
        }
        return new int[]{w, h, dpi};
    }

    public static int queryPhoneDensityDpi(int fallbackDpi) {
        // Fast in-process IWindowManager Binder lookup (<0.2ms, zero shell forks!)
        try {
            Class<?> smCls = Class.forName("android.os.ServiceManager");
            IBinder wmBinder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "window");
            if (wmBinder != null) {
                Object wm = Class.forName("android.view.IWindowManager$Stub")
                        .getMethod("asInterface", IBinder.class)
                        .invoke(null, wmBinder);
                if (wm != null) {
                    int baseDpi = -1;
                    int initDpi = -1;
                    try {
                        Object b = wm.getClass().getMethod("getBaseDisplayDensity", int.class).invoke(wm, 0);
                        if (b instanceof Integer) baseDpi = ((Integer) b).intValue();
                    } catch (Throwable ignored) {
                    }
                    try {
                        Object i = wm.getClass().getMethod("getInitialDisplayDensity", int.class).invoke(wm, 0);
                        if (i instanceof Integer) initDpi = ((Integer) i).intValue();
                    } catch (Throwable ignored) {
                    }
                    if (baseDpi > 0) return baseDpi;
                    if (initDpi > 0) return initDpi;
                }
            }
        } catch (Throwable ignored) {
        }
        try {
            String lcdDpi = ShellAttributionContext.getSystemProperty("ro.sf.lcd_density");
            if (!lcdDpi.isEmpty()) {
                int parsed = Integer.parseInt(lcdDpi);
                if (parsed > 0) return parsed;
            }
        } catch (Throwable ignored) {
        }
        return fallbackDpi > 0 ? fallbackDpi : 420;
    }

    public static int queryDisplayCornerRadiusPx(Context ctx) {
        if (ctx != null && Build.VERSION.SDK_INT >= 31) {
            try {
                DisplayManager dm = (DisplayManager) ctx.getSystemService(Context.DISPLAY_SERVICE);
                if (dm != null) {
                    Display d = dm.getDisplay(Display.DEFAULT_DISPLAY);
                    if (d != null) {
                        RoundedCorner rc = d.getRoundedCorner(RoundedCorner.POSITION_TOP_LEFT);
                        if (rc != null && rc.getRadius() > 0) {
                            return rc.getRadius();
                        }
                    }
                }
            } catch (Throwable ignored) {
            }
        }
        if (ctx != null) {
            try {
                android.content.res.Resources sysUiRes =
                        ctx.getPackageManager().getResourcesForApplication("com.android.systemui");
                int id = sysUiRes.getIdentifier("rounded_corner_radius", "dimen", "com.android.systemui");
                if (id != 0) {
                    return Math.max(0, sysUiRes.getDimensionPixelSize(id));
                }
            } catch (Throwable ignored) {
            }
        }
        return 0;
    }

    /**
     * Configures `IWindowManager.setRemoveContentMode(displayId, removeMode)` on secondary VirtualDisplays:
     * - `REMOVE_MODE_DESTROY_CONTENT (2)`: destroys tasks/activities in-place on `displayId` when the VirtualDisplay
     *   is released so dying/pausing tasks NEVER reparent, shift focus, or relaunch/resume onto physical `Display 0`.
     * - `REMOVE_MODE_MOVE_CONTENT_TO_PRIMARY (0)`: preserves tasks when explicitly minimizing or keeping handoff.
     */
    public static void setDisplayRemoveContentMode(int displayId, int removeMode) {
        if (displayId <= 0) {
            return;
        }
        try {
            Object wm = cachedWmForRemoveMode;
            if (wm == null) {
                try {
                    Class<?> wmgCls = Class.forName("android.view.WindowManagerGlobal");
                    wm = wmgCls.getMethod("getWindowManagerService").invoke(null);
                } catch (Throwable ignored) {
                }
                if (wm == null) {
                    Class<?> smCls = Class.forName("android.os.ServiceManager");
                    IBinder wmBinder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "window");
                    if (wmBinder != null) {
                        wm = Class.forName("android.view.IWindowManager$Stub")
                                .getMethod("asInterface", IBinder.class)
                                .invoke(null, wmBinder);
                    }
                }
                cachedWmForRemoveMode = wm;
            }
            if (wm == null) {
                return;
            }
            Method m = cachedSetRemoveContentModeMethod;
            if (m == null && !setRemoveContentModeProbed) {
                setRemoveContentModeProbed = true;
                m = wm.getClass().getMethod("setRemoveContentMode", int.class, int.class);
                m.setAccessible(true);
                cachedSetRemoveContentModeMethod = m;
            }
            if (m != null) {
                m.invoke(wm, Integer.valueOf(displayId), Integer.valueOf(removeMode));
            }
        } catch (Throwable t) {
            System.err.println("[OpenMeld] setRemoveContentMode(" + displayId + ", " + removeMode + ") notice: " + t);
        }
    }

    /**
     * Forces `DISPLAY_IME_POLICY_LOCAL (0)` on secondary VirtualDisplays (`displayId > 0`)
     * via `IWindowManager.setDisplayImePolicy` so `MeldInputMethodService` attaches directly
     * to the Fusion VirtualDisplay instead of falling back to Display 0!
     */
    public static void enforceLocalDisplayImePolicy(int displayId) {
        if (displayId <= 0) {
            return;
        }
        try {
            Class<?> smCls = Class.forName("android.os.ServiceManager");
            IBinder wmBinder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "window");
            if (wmBinder == null) return;
            Class<?> stubCls = Class.forName("android.view.IWindowManager$Stub");
            Object wm = stubCls.getMethod("asInterface", IBinder.class).invoke(null, wmBinder);
            if (wm == null) return;
            Method setPolicy = wm.getClass().getMethod("setDisplayImePolicy", int.class, int.class);
            setPolicy.setAccessible(true);
            setPolicy.invoke(wm, displayId, DISPLAY_IME_POLICY_LOCAL);
        } catch (Throwable t) {
            System.err.println("[OpenMeld] setDisplayImePolicy(" + displayId + ", 0) notice: " + t);
        }
    }

    private void ensureDeviceAwakeForInteractiveSession() {
        keepAwakeController.ensureDeviceAwakeInProcess();
    }

    private void scheduleStartupSyncFrameNudges(final int displayId, final ActiveStream expectedStream) {
        if (insetHandler == null || expectedStream == null) {
            return;
        }
        final long[] delaysMs = new long[]{120L, 400L};
        for (final long delayMs : delaysMs) {
            insetHandler.postDelayed(() -> {
                if (activeStreams.get(displayId) != expectedStream
                        || !expectedStream.running.get()
                        || expectedStream.closing) {
                    return;
                }
                if (!keepAwakeController.isDisplayInteractive(displayId)) {
                    keepAwakeController.maintainAwakeAsync(displayId);
                }
                expectedStream.requestSyncFrame();
            }, delayMs);
        }
    }

    /**
     * Defeats Samsung One UI / Android 14-16 asynchronous `WindowManager.onDisplayAdded -> startHomeActivity`
     * race where `SecondaryLauncher` (`SECONDARY_HOME`, `topActivityType=2`) opens ~200-300ms after
     * `createVirtualDisplay()` and covers an already-warm target task (`START_DELIVERED_TO_TOP` / `result code=3`).
     * Schedules two demand-only one-shot checks at +320ms and +750ms (0.0% steady-state idle CPU) that bring
     * `(packageName, userId)` back to the front of the existing `displayId` ONLY if covered by Home/Empty.
     */
    private void schedulePostDisplayAddedHomeDefeat(
            final int displayId,
            final ActiveStream expectedStream,
            final String packageName,
            final String activityOpt,
            final int userId) {
        if (insetHandler == null || expectedStream == null || displayId <= 0
                || packageName == null || packageName.isEmpty()) {
            return;
        }
        final long[] checkDelaysMs = new long[]{320L, 750L};
        for (final long delayMs : checkDelaysMs) {
            insetHandler.postDelayed(() -> {
                if (activeStreams.get(displayId) != expectedStream
                        || !expectedStream.running.get()
                        || expectedStream.closing
                        || expectedStream.handedOffToPhysicalDisplay) {
                    return;
                }
                if (!isTargetAppVisibleTopOnDisplay(displayId, packageName, userId)) {
                    if ((activityOpt == null || activityOpt.isEmpty()) && expectedStream.lastKnownTaskId > 0) {
                        ScannedTaskInfo existingTask = findTaskByIdInProcess(expectedStream.lastKnownTaskId);
                        if (existingTask != null && existingTask.numActivities > 0 && !existingTask.isSecondaryHome) {
                            if (existingTask.displayId != displayId) {
                                moveTaskToDisplayIfExists(existingTask.taskId, existingTask.token, displayId);
                            }
                            moveTaskToFrontInProcess(existingTask.taskId, existingTask.token, displayId, false);
                        }
                    }
                    if (!isTargetAppVisibleTopOnDisplay(displayId, packageName, userId)) {
                        launchAppOnDisplay(packageName, activityOpt, displayId, userId);
                    }
                    expectedStream.requestSyncFrame();
                }
            }, delayMs);
        }
    }

    private boolean isTargetAppVisibleTopOnDisplay(int targetDisplayId, String expectedPkg, int expectedUserId) {
        if (targetDisplayId <= 0 || expectedPkg == null || expectedPkg.isEmpty()) {
            return false;
        }
        try {
            Class<?> atmCls = Class.forName("android.app.ActivityTaskManager");
            Object atm = atmCls.getMethod("getInstance").invoke(null);
            Object listObj = atmCls.getMethod("getTasks", int.class).invoke(atm, 64);
            if (!(listObj instanceof List)) {
                return false;
            }
            Field dispField = null;
            Field topActField = null;
            Field baseActField = null;
            Field actTypeField = null;
            Field visibleField = null;
            Field userIdField = null;
            Field effectiveUidField = null;
            for (Object task : (List<?>) listObj) {
                if (task == null) continue;
                if (dispField == null) {
                    Class<?> tc = task.getClass();
                    dispField = findField(tc, "displayId");
                    topActField = findField(tc, "topActivity");
                    baseActField = findField(tc, "baseActivity");
                    actTypeField = findField(tc, "topActivityType");
                    visibleField = findField(tc, "isVisible");
                    userIdField = findField(tc, "userId");
                    effectiveUidField = findField(tc, "effectiveUid");
                }
                if (dispField == null) return false;
                if (dispField.getInt(task) != targetDisplayId) continue;
                boolean vis = visibleField == null || visibleField.getBoolean(task);
                if (!vis) continue;
                int actType = actTypeField != null ? actTypeField.getInt(task) : 1;
                if (actType == 2 || actType == 3) {
                    return false;
                }
                String pkg = "";
                String clsName = "";
                if (topActField != null) {
                    Object cn = topActField.get(task);
                    if (cn instanceof ComponentName) {
                        pkg = ((ComponentName) cn).getPackageName();
                        clsName = ((ComponentName) cn).getClassName();
                    }
                }
                String basePkg = "";
                if (baseActField != null) {
                    Object bcn = baseActField.get(task);
                    if (bcn instanceof ComponentName) {
                        basePkg = ((ComponentName) bcn).getPackageName();
                    }
                }
                if (ShellAttributionContext.HELPER_PACKAGE.equals(pkg)
                        && clsName.endsWith("FusionSecondaryHomeActivity")) {
                    return false;
                }
                int taskUserId = 0;
                if (userIdField != null) {
                    taskUserId = Math.max(0, userIdField.getInt(task));
                } else if (effectiveUidField != null) {
                    taskUserId = Math.max(0, effectiveUidField.getInt(task) / 100000);
                }
                return (expectedPkg.equals(pkg) || expectedPkg.equals(basePkg))
                        && taskUserId == Math.max(0, expectedUserId);
            }
        } catch (Throwable ignored) {
        }
        return false;
    }

    private void cleanupFailedStream(int displayId, ActiveStream stream) {
        if (stream == null) return;
        boolean removed = false;
        synchronized (displayLifecycleLock) {
            stream.closing = true;
            if (displayId >= 0 && activeStreams.get(displayId) == stream) {
                activeStreams.remove(displayId);
                removed = true;
            }
        }
        if (removed && !activeStreams.containsKey(displayId)) {
            keepAwakeController.releaseForDisplay(displayId, activeStreams.isEmpty());
        }
        if (displayId > 0 && stream.isVirtual) {
            setDisplayRemoveContentMode(displayId, REMOVE_MODE_DESTROY_CONTENT);
        }
        synchronized (displayLifecycleLock) {
            stream.stop();
        }
        if (removed) {
            notifyStreamsChanged();
        }
    }

    private void reopenMainDisplayOnRotationIfActive(int[] rotatedMetrics) {
        int srcW = rotatedMetrics[0], srcH = rotatedMetrics[1], dpi = rotatedMetrics[2];
        final WireProtocol.Writer writer;
        final ActiveStream stream;
        final boolean replacedExisting;
        synchronized (displayLifecycleLock) {
            if (!activeStreams.containsKey(0) || mainMirrorWriter == null) {
                return;
            }
            if (srcW == this.lastPhysicalW && srcH == this.lastPhysicalH) {
                return;
            }
            writer = this.mainMirrorWriter;
            int cap = this.lastMainMaxSize > 0 ? this.lastMainMaxSize : SCALED_MAX_CAP;
            int outW = srcW, outH = srcH;
            if (Math.max(srcW, srcH) > cap) {
                float scale = (float) cap / (float) Math.max(srcW, srcH);
                outW = Math.round(srcW * scale);
                outH = Math.round(srcH * scale);
            }
            outW = alignEven2(outW);
            outH = alignEven2(outH);

            ActiveStream prev = activeStreams.remove(0);
            replacedExisting = (prev != null);
            if (prev != null) {
                prev.stop();
            }
            this.lastPhysicalW = srcW;
            this.lastPhysicalH = srcH;
            stream = new ActiveStream(
                    0, null, 0, srcW, srcH, outW, outH, dpi, this.lastMainBitrate, this.lastMainFps, false, false, insetHandler);
            try {
                stream.startMainMirror(systemContext, writer);
                activeStreams.put(0, stream);
            } catch (Throwable err) {
                stream.stop();
                Log.e(LOG_TAG, "reopenMainDisplayOnRotationIfActive failed", err);
                return;
            }
        }
        try {
            if (replacedExisting) {
                EventSink sink = this.eventSink;
                if (sink != null) {
                    sink.onDisplayResetInput(0);
                }
            }
            if (activeStreams.get(0) == stream) {
                keepAwakeController.acquireForDisplay(0);
            }
            notifyStreamOpened();
            JSONObject opened = new JSONObject();
            opened.put("type", "display_opened");
            opened.put("display_id", 0);
            opened.put("width", stream.width);
            opened.put("height", stream.height);
            opened.put("dpi", stream.dpi);
            opened.put("is_virtual", false);
            opened.put("user_id", 0);
            writer.sendJson(opened);
            JSONObject powerState = new JSONObject();
            powerState.put("type", "display_power_changed");
            powerState.put("display_id", 0);
            powerState.put("power_on", !DisplayPowerController.isPhysicalDisplayPoweredOff());
            writer.sendJson(powerState);
            emitKeyguardStateIfChanged(true);
            stream.requestSyncFrame();
            scheduleStartupSyncFrameNudges(0, stream);
        } catch (Throwable err) {
            Log.w(LOG_TAG, "Failed emitting rotated main display_opened", err);
        }
    }

    public void openMainDisplay(WireProtocol.Writer writer, int maxSize, int bitrate, int maxFps) throws Exception {
        ensureDeviceAwakeForInteractiveSession();
        int resolvedMaxSize = maxSize > 0 ? maxSize : SCALED_MAX_CAP;
        int resolvedBitrate = bitrate > 0 ? bitrate : 8_000_000;
        int resolvedFps = maxFps > 0 ? maxFps : 60;

        int[] phys = queryRotatedDisplayMetrics(systemContext);
        int srcW = phys[0], srcH = phys[1], dpi = phys[2];

        int outW = srcW, outH = srcH;
        if (resolvedMaxSize > 0 && Math.max(srcW, srcH) > resolvedMaxSize) {
            float scale = (float) resolvedMaxSize / (float) Math.max(srcW, srcH);
            outW = Math.round(srcW * scale);
            outH = Math.round(srcH * scale);
        }
        outW = alignEven2(outW);
        outH = alignEven2(outH);

        ActiveStream stream = new ActiveStream(
                0, null, 0, srcW, srcH, outW, outH, dpi, resolvedBitrate, resolvedFps, false, false, insetHandler);
        boolean replacedExisting = false;
        synchronized (displayLifecycleLock) {
            this.mainMirrorWriter = writer;
            this.lastMainMaxSize = resolvedMaxSize;
            this.lastMainBitrate = resolvedBitrate;
            this.lastMainFps = resolvedFps;
            this.lastPhysicalW = srcW;
            this.lastPhysicalH = srcH;

            ActiveStream prev = activeStreams.remove(0);
            if (prev != null) {
                replacedExisting = true;
                prev.stop();
            }
            stream.startMainMirror(systemContext, writer);
            activeStreams.put(0, stream);
        }

        try {
            if (replacedExisting) {
                EventSink sink = this.eventSink;
                if (sink != null) {
                    sink.onDisplayResetInput(0);
                }
            }
            if (activeStreams.get(0) == stream) {
                keepAwakeController.acquireForDisplay(0);
                keepAwakeController.awaitDisplayStateOn(0, 60L);
            }
            notifyStreamOpened();

            JSONObject opened = new JSONObject();
            opened.put("type", "display_opened");
            opened.put("display_id", 0);
            opened.put("width", stream.width);
            opened.put("height", stream.height);
            opened.put("dpi", stream.dpi);
            opened.put("is_virtual", false);
            opened.put("user_id", 0);
            writer.sendJson(opened);
            JSONObject powerState = new JSONObject();
            powerState.put("type", "display_power_changed");
            powerState.put("display_id", 0);
            powerState.put("power_on", !DisplayPowerController.isPhysicalDisplayPoweredOff());
            writer.sendJson(powerState);
            emitKeyguardStateIfChanged(true);

            stream.requestSyncFrame();
            scheduleStartupSyncFrameNudges(0, stream);
            Log.i(LOG_TAG, "Opened main display mirror 0 (" + stream.width + "x" + stream.height + "@" + stream.dpi + "dpi)");
        } catch (Throwable err) {
            cleanupFailedStream(0, stream);
            if (err instanceof Exception) {
                throw (Exception) err;
            }
            throw new RuntimeException(err);
        }
    }

    public int openMeldAppDisplay(
            WireProtocol.Writer writer,
            String packageName,
            String activityOpt,
            int width,
            int height,
            int dpi,
            int bitrate,
            boolean pinsDensity) throws Exception {
        return openMeldAppDisplay(writer, packageName, activityOpt, width, height, dpi, bitrate, pinsDensity, 0);
    }

    public int openMeldAppDisplay(
            WireProtocol.Writer writer,
            String packageName,
            String activityOpt,
            int width,
            int height,
            int dpi,
            int bitrate,
            boolean pinsDensity,
            int userId) throws Exception {
        if (packageName == null || packageName.trim().isEmpty()) {
            throw new IllegalArgumentException("package_name must not be empty");
        }
        int safeUserId = Math.max(0, userId);
        int[] geom = computeFusionGeometry(width, height, dpi, pinsDensity);
        int outW = geom[0], outH = geom[1], outDpi = geom[2];

        ActiveStream stream = new ActiveStream(
                -1,
                packageName,
                safeUserId,
                outW,
                outH,
                outW,
                outH,
                outDpi,
                bitrate > 0 ? bitrate : 12_000_000,
                60,
                true,
                pinsDensity,
                insetHandler);
        final int vdId;
        synchronized (displayLifecycleLock) {
            vdId = stream.startIndependentVirtualDisplay(systemContext, writer);
            if (vdId > 0) {
                setDisplayRemoveContentMode(vdId, REMOVE_MODE_DESTROY_CONTENT);
            }
            ActiveStream prev = activeStreams.put(vdId, stream);
            if (prev != null && prev != stream) {
                prev.stop();
            }
        }

        try {
            // Wake `vdId` synchronously and ensure its DisplayGroup is STATE_ON BEFORE launching the target activity,
            // so SurfaceFlinger immediately composites the first frame even when physical Display 0 is OFF/Dozing!
            if (activeStreams.get(vdId) == stream) {
                keepAwakeController.acquireForDisplay(vdId);
                keepAwakeController.awaitDisplayStateOn(vdId, 90L);
                if (vdId > 0) {
                    setDisplayRemoveContentMode(vdId, REMOVE_MODE_DESTROY_CONTENT);
                }
            }
            notifyStreamOpened();

            // Enforce local IME policy on this secondary VirtualDisplay!
            enforceLocalDisplayImePolicy(vdId);

            Boolean darkPref = defaultFusionDarkMode;
            if (darkPref != null) {
                stream.applyNightMode(darkPref.booleanValue());
            }

            // Seamless Fusion Resume: if an existing live background task for `(packageName, safeUserId)` is on Display 0
            // (e.g. minimized via `close_mode="minimize"`), migrate & bring that exact task to front without resetting its stack!
            boolean resumedExistingTask = false;
            if (activityOpt == null || activityOpt.isEmpty()) {
                ScannedTaskInfo existing = findStreamTaskForMigration(stream, 0);
                if (existing != null && existing.taskId > 0) {
                    if (safeUserId > 0) {
                        ensureUserProfileUnpaused(FileAndPackageEngine.userHandleForId(safeUserId), safeUserId);
                    }
                    stream.lastKnownTaskId = existing.taskId;
                    moveTaskToDisplayIfExists(existing.taskId, existing.token, vdId);
                    moveTaskToFrontInProcess(existing.taskId, existing.token, vdId, false);
                    resumedExistingTask = isTargetAppVisibleTopOnDisplay(vdId, packageName, safeUserId);
                    if (!resumedExistingTask) {
                        for (int waitStep = 0; waitStep < 3 && !resumedExistingTask; waitStep++) {
                            SystemClock.sleep(20L);
                            resumedExistingTask = isTargetAppVisibleTopOnDisplay(vdId, packageName, safeUserId);
                        }
                    }
                    if (resumedExistingTask) {
                        notifyTopologyChanged();
                        Log.i(LOG_TAG, "Resumed existing background task " + existing.taskId
                                + " for " + packageName + " (user=" + safeUserId + ") onto VirtualDisplay " + vdId);
                    }
                }
            }

            if (!resumedExistingTask) {
                // Launch requested Android application (Personal or Work Profile `safeUserId`) onto this dedicated VirtualDisplay
                launchAppOnDisplay(packageName, activityOpt, vdId, safeUserId);
            }

            JSONObject opened = new JSONObject();
            opened.put("type", "display_opened");
            opened.put("display_id", vdId);
            opened.put("package_name", packageName);
            opened.put("width", stream.width);
            opened.put("height", stream.height);
            opened.put("dpi", stream.dpi);
            opened.put("is_virtual", true);
            opened.put("vdm_backed", stream.vdmHandle != null);
            opened.put("user_id", stream.userId);
            writer.sendJson(opened);

            stream.requestSyncFrame();
            scheduleStartupSyncFrameNudges(vdId, stream);
            schedulePostDisplayAddedHomeDefeat(vdId, stream, packageName, activityOpt, safeUserId);
            Log.i(LOG_TAG, "Opened Fusion VirtualDisplay " + vdId + " for " + packageName
                    + " (user=" + safeUserId + ", " + stream.width + "x" + stream.height + "@" + stream.dpi + "dpi)");
            return vdId;
        } catch (Throwable err) {
            cleanupFailedStream(vdId, stream);
            if (err instanceof Exception) {
                throw (Exception) err;
            }
            throw new RuntimeException(err);
        }
    }

    public void launchAppOnDisplay(String packageName, String activityOpt, int displayId) {
        launchAppOnDisplay(packageName, activityOpt, displayId, 0);
    }

    /**
     * Launches a target package/activity onto `displayId` (`0` or Fusion `VirtualDisplay`) as `userId` (`0` or Work Profile `>0`)
     * with automatic Quiet Mode unpausing, Xiaomi Dual Apps (`auth_to_call_xspace`), Motorola multi-display (`addMotoFlags(1)`),
     * and 4-tier cross-user execution (`IActivityTaskManager`/`IActivityManager` `startActivityAsUser` -> `createContextAsUser` ->
     * `LauncherApps.startMainActivity` -> `cmd activity start-activity --user`).
     */
    public void launchAppOnDisplay(String packageName, String activityOpt, int displayId, int userId) {
        int safeUserId = Math.max(0, userId);
        UserHandle userHandle = FileAndPackageEngine.userHandleForId(safeUserId);
        if (safeUserId > 0) {
            ensureUserProfileUnpaused(userHandle, safeUserId);
        }

        ComponentName cn = null;
        if (activityOpt != null && !activityOpt.isEmpty() && activityOpt.contains("/")) {
            cn = ComponentName.unflattenFromString(activityOpt.trim());
        }
        LauncherApps la = null;
        if (systemContext != null) {
            try { la = systemContext.getSystemService(LauncherApps.class); } catch (Throwable ignored) {}
        }
        if (cn == null && systemContext != null && packageName != null && !packageName.isEmpty()) {
            // Tier 1 in-process: LauncherApps.getActivityList(packageName, userHandle) (`LaunchableAppsMain.i()` 1:1)
            if (la != null) {
                try {
                    List<LauncherActivityInfo> list = la.getActivityList(packageName, userHandle);
                    if (list != null && !list.isEmpty() && list.get(0) != null) {
                        cn = list.get(0).getComponentName();
                    }
                } catch (Throwable ignored) {
                }
            }
            // Tier 2 in-process: PackageManager.queryIntentActivitiesAsUser
            if (cn == null) {
                try {
                    PackageManager pm = systemContext.getPackageManager();
                    if (pm != null) {
                        Intent query = new Intent(Intent.ACTION_MAIN)
                                .addCategory(Intent.CATEGORY_LAUNCHER)
                                .setPackage(packageName);
                        List<ResolveInfo> resolved = null;
                        if (safeUserId > 0) {
                            try {
                                Method qAsUser = PackageManager.class.getMethod(
                                        "queryIntentActivitiesAsUser", Intent.class, int.class, int.class);
                                @SuppressWarnings("unchecked")
                                List<ResolveInfo> list = (List<ResolveInfo>) qAsUser.invoke(pm, query, 0, safeUserId);
                                resolved = list;
                            } catch (Throwable ignored) {
                            }
                        } else {
                            resolved = pm.queryIntentActivities(query, 0);
                        }
                        if (resolved != null && !resolved.isEmpty()) {
                            ActivityInfo ai = resolved.get(0).activityInfo;
                            if (ai != null && ai.name != null) {
                                cn = new ComponentName(ai.packageName, ai.name);
                            }
                        }
                    }
                } catch (Throwable ignored) {
                }
            }
        }

        Bundle opts = null;
        if (displayId >= 0) {
            ActivityOptions ao = ActivityOptions.makeBasic();
            ao.setLaunchDisplayId(displayId);
            try {
                // Force WINDOWING_MODE_FULLSCREEN (1) so tasks migrated across Display 0 / Fusion VirtualDisplays fill the target display
                Method setWinMode = ActivityOptions.class.getMethod("setLaunchWindowingMode", int.class);
                setWinMode.invoke(ao, Integer.valueOf(1));
            } catch (Throwable ignored) {
            }
            opts = ao.toBundle();
        }

        if (cn != null && systemContext != null) {
            Intent launchIntent = new Intent(Intent.ACTION_MAIN)
                    .addCategory(Intent.CATEGORY_LAUNCHER)
                    .setComponent(cn)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED);
            launchIntent.putExtra("android.intent.extra.auth_to_call_xspace", true);
            try {
                Method addMotoFlags = Intent.class.getMethod("addMotoFlags", int.class);
                addMotoFlags.invoke(launchIntent, 1);
            } catch (Throwable ignored) {
            }

            // Launch Tier A: IActivityTaskManager / IActivityManager startActivityAsUser (`S0.a.d()` 1:1 parity)
            if (tryStartActivityAsUserInProcess(systemContext, launchIntent, opts, safeUserId)) {
                notifyTopologyChanged();
                return;
            }

            // Launch Tier B: Context.createContextAsUser(userHandle, 0).startActivity(launchIntent, opts)
            try {
                Context targetCtx = (safeUserId == 0)
                        ? systemContext
                        : (Context) Context.class.getMethod("createContextAsUser", UserHandle.class, int.class)
                                .invoke(systemContext, userHandle, 0);
                if (targetCtx != null) {
                    targetCtx.startActivity(launchIntent, opts);
                    notifyTopologyChanged();
                    return;
                }
            } catch (Throwable ignored) {
            }

            // Launch Tier C: LauncherApps.startMainActivity(cn, userHandle, null, opts)
            if (la != null) {
                try {
                    la.startMainActivity(cn, userHandle, null, opts);
                    notifyTopologyChanged();
                    return;
                } catch (Throwable ignored) {
                }
            }
        }

        // Launch Tier D: Shell `cmd activity start-activity --user <userId> --display <displayId> -n <flatComponent>`
        String resolvedComponent = (cn != null) ? cn.flattenToShortString() : activityOpt;
        if ((resolvedComponent == null || !resolvedComponent.contains("/")) && packageName != null && !packageName.isEmpty()) {
            String safePkg = sanitizePackageToken(packageName);
            if (!safePkg.isEmpty()) {
                String resolved = WireProtocol.execShellCapture(
                        "cmd package resolve-activity --user " + safeUserId
                                + " --brief -c android.intent.category.LAUNCHER " + safePkg + " | tail -n 1");
                if (!resolved.contains("/")) {
                    resolved = WireProtocol.execShellCapture(
                            "cmd package resolve-activity --user " + safeUserId
                                    + " --brief -a android.intent.action.MAIN -c android.intent.category.INFO "
                                    + safePkg + " | tail -n 1");
                }
                if (resolved.contains("/")) {
                    resolvedComponent = resolved.trim();
                }
            }
        }
        if (resolvedComponent != null && resolvedComponent.contains("/")) {
            WireProtocol.execShellCapture(
                    "cmd activity start-activity --user " + safeUserId
                            + " --display " + Math.max(0, displayId)
                            + " --ez android.intent.extra.auth_to_call_xspace true"
                            + " -n '" + resolvedComponent.replace("'", "") + "' >/dev/null 2>&1 &");
        } else if (displayId <= 0 && packageName != null && !packageName.isEmpty()) {
            // Never invoke `monkey` when displayId > 0 because `monkey` has no `--display` flag and targets Display 0!
            String safePkg = sanitizePackageToken(packageName);
            if (!safePkg.isEmpty()) {
                WireProtocol.execShellCapture(
                        "monkey --pct-syskeys 0 -p " + safePkg + " -c android.intent.category.LAUNCHER 1 >/dev/null 2>&1 &");
            }
        }
        notifyTopologyChanged();
    }

    /**
     * Opens system App Info (`APPLICATION_DETAILS_SETTINGS` or `ACTION_SHOW_APP_INFO`) for `(packageName, userId)`
     * onto `displayId` (`LaunchableAppsMain.j()` 1:1 parity).
     */
    public void openAppInfoOnDisplay(String packageName, String managerPackageOpt, int displayId, int userId) {
        if (packageName == null || packageName.isEmpty()) return;
        int safeUserId = Math.max(0, userId);
        UserHandle userHandle = FileAndPackageEngine.userHandleForId(safeUserId);
        Intent infoIntent;
        if (managerPackageOpt == null || managerPackageOpt.isEmpty() || "-".equals(managerPackageOpt)) {
            infoIntent = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS)
                    .setData(Uri.fromParts("package", packageName, null));
        } else {
            infoIntent = new Intent(Intent.ACTION_SHOW_APP_INFO)
                    .setPackage(managerPackageOpt)
                    .putExtra(Intent.EXTRA_PACKAGE_NAME, packageName);
        }
        infoIntent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        infoIntent.putExtra(Intent.EXTRA_USER, userHandle);

        Bundle opts = null;
        if (displayId >= 0) {
            ActivityOptions ao = ActivityOptions.makeBasic();
            ao.setLaunchDisplayId(displayId);
            try {
                // Force WINDOWING_MODE_FULLSCREEN (1) so tasks migrated across Display 0 / Fusion VirtualDisplays fill the target display
                Method setWinMode = ActivityOptions.class.getMethod("setLaunchWindowingMode", int.class);
                setWinMode.invoke(ao, Integer.valueOf(1));
            } catch (Throwable ignored) {
            }
            opts = ao.toBundle();
        }
        if (tryStartActivityAsUserInProcess(systemContext, infoIntent, opts, 0)) {
            notifyTopologyChanged();
            return;
        }
        if (systemContext != null) {
            try {
                systemContext.startActivity(infoIntent, opts);
                notifyTopologyChanged();
                return;
            } catch (Throwable ignored) {
            }
        }
        String safePkg = sanitizePackageToken(packageName);
        if (!safePkg.isEmpty()) {
            WireProtocol.execShellCapture(
                    "cmd activity start-activity --user 0 --display " + Math.max(0, displayId)
                            + " -a android.settings.APPLICATION_DETAILS_SETTINGS -d package:" + safePkg
                            + " >/dev/null 2>&1 &");
        }
        notifyTopologyChanged();
    }

    private void notifyTopologyChanged() {
        windowTopologyDirty = true;
        synchronized (monitorLock) {
            monitorLock.notifyAll();
        }
    }

    private static String sanitizePackageToken(String raw) {
        if (raw == null) return "";
        StringBuilder sb = new StringBuilder(raw.length());
        for (int i = 0; i < raw.length(); i++) {
            char c = raw.charAt(i);
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                    || (c >= '0' && c <= '9') || c == '.' || c == '_') {
                sb.append(c);
            }
        }
        return sb.toString();
    }

    private void ensureUserProfileUnpaused(UserHandle userHandle, int userId) {
        if (systemContext == null || userHandle == null || userId <= 0) return;
        try {
            UserManager um = systemContext.getSystemService(UserManager.class);
            if (um != null && um.isQuietModeEnabled(userHandle)) {
                boolean requested = false;
                try {
                    requested = um.requestQuietModeEnabled(false, userHandle);
                } catch (Throwable ignored) {
                }
                if (!requested) {
                    try {
                        Class<?> smCls = Class.forName("android.os.ServiceManager");
                        IBinder b = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "user");
                        if (b != null) {
                            Object ium = Class.forName("android.os.IUserManager$Stub")
                                    .getMethod("asInterface", IBinder.class)
                                    .invoke(null, b);
                            for (Method m : ium.getClass().getMethods()) {
                                if ("requestQuietModeEnabled".equals(m.getName())) {
                                    Class<?>[] pts = m.getParameterTypes();
                                    if (pts.length == 5 && pts[0] == String.class && pts[1] == boolean.class && pts[2] == int.class) {
                                        m.invoke(ium, ShellAttributionContext.SHELL_PACKAGE, Boolean.FALSE, Integer.valueOf(userId), null, Integer.valueOf(0));
                                        break;
                                    } else if (pts.length == 4 && pts[0] == String.class && pts[1] == boolean.class && pts[2] == int.class) {
                                        m.invoke(ium, ShellAttributionContext.SHELL_PACKAGE, Boolean.FALSE, Integer.valueOf(userId), null);
                                        break;
                                    }
                                }
                            }
                        }
                    } catch (Throwable ignored) {
                    }
                }
                for (int i = 0; i < 15; i++) {
                    if (!um.isQuietModeEnabled(userHandle)) {
                        break;
                    }
                    SystemClock.sleep(40L);
                }
            }
        } catch (Throwable ignored) {
        }
    }

    private static boolean tryStartActivityAsUserInProcess(Context ctx, Intent intent, Bundle opts, int userId) {
        if (intent == null) return false;
        String resolvedType = null;
        if (ctx != null) {
            try {
                resolvedType = intent.resolveTypeIfNeeded(ctx.getContentResolver());
            } catch (Throwable ignored) {
            }
        }
        String[] serviceClasses = new String[]{
                "android.app.ActivityTaskManager",
                "android.app.ActivityManager"
        };
        for (String svcClass : serviceClasses) {
            try {
                Method getSvc = Class.forName(svcClass).getDeclaredMethod("getService");
                getSvc.setAccessible(true);
                Object svc = getSvc.invoke(null);
                if (svc == null) continue;
                for (Method m : svc.getClass().getMethods()) {
                    if (!"startActivityAsUser".equals(m.getName())) continue;
                    Class<?>[] pts = m.getParameterTypes();
                    Object[] args = null;
                    if (pts.length == 12
                            && "android.app.IApplicationThread".equals(pts[0].getName())
                            && pts[1] == String.class
                            && pts[2] == String.class
                            && pts[3] == Intent.class) {
                        args = new Object[]{
                                null, ShellAttributionContext.SHELL_PACKAGE, null, intent, resolvedType,
                                null, null, Integer.valueOf(0), Integer.valueOf(Intent.FLAG_ACTIVITY_NEW_TASK),
                                null, opts, Integer.valueOf(Math.max(0, userId))
                        };
                    } else if (pts.length == 11
                            && "android.app.IApplicationThread".equals(pts[0].getName())
                            && pts[1] == String.class
                            && pts[2] == Intent.class) {
                        args = new Object[]{
                                null, ShellAttributionContext.SHELL_PACKAGE, intent, resolvedType,
                                null, null, Integer.valueOf(0), Integer.valueOf(Intent.FLAG_ACTIVITY_NEW_TASK),
                                null, opts, Integer.valueOf(Math.max(0, userId))
                        };
                    }
                    if (args != null) {
                        m.setAccessible(true);
                        Object rcObj = m.invoke(svc, args);
                        if (rcObj instanceof Integer && ((Integer) rcObj).intValue() >= 0) {
                            return true;
                        }
                    }
                }
            } catch (Throwable ignored) {
            }
        }
        return false;
    }

    public void resizeVirtualDisplay(
            int displayId,
            int width,
            int height,
            int dpi,
            boolean pinsDensity,
            WireProtocol.Writer writer) {
        ActiveStream stream = activeStreams.get(displayId);
        if (stream == null || !stream.isVirtual) {
            return;
        }
        try {
            int reqDpi = dpi > 0 ? dpi : stream.dpi;
            int[] geom = computeFusionGeometry(width, height, reqDpi, pinsDensity);
            int newW = geom[0], newH = geom[1], newDpi = geom[2];
            EventSink sink = this.eventSink;
            if (sink != null) {
                sink.onDisplayResetInput(displayId);
            }
            synchronized (displayLifecycleLock) {
                if (stream.closing || activeStreams.get(displayId) != stream) {
                    return;
                }
                stream.resize(newW, newH, newDpi, pinsDensity, writer);
            }
            if (stream.closing || activeStreams.get(displayId) != stream) {
                return;
            }
            setDisplayRemoveContentMode(displayId, REMOVE_MODE_DESTROY_CONTENT);
            keepAwakeController.acquireForDisplay(displayId);
            enforceLocalDisplayImePolicy(displayId);
            if (stream.forwardedTopInsetPx > 0) {
                stream.scheduleForwardedTopInset(stream.forwardedTopInsetPx);
            }
            if (writer != null) {
                JSONObject resized = new JSONObject();
                resized.put("type", "display_opened");
                resized.put("display_id", displayId);
                if (stream.packageName != null) resized.put("package_name", stream.packageName);
                resized.put("width", stream.width);
                resized.put("height", stream.height);
                resized.put("dpi", stream.dpi);
                resized.put("is_virtual", true);
                resized.put("vdm_backed", stream.vdmHandle != null);
                resized.put("user_id", stream.userId);
                writer.sendJson(resized);
            }
            scheduleResizeSyncFrameNudges(displayId, stream);
        } catch (Exception e) {
            Log.w(LOG_TAG, "resizeVirtualDisplay(" + displayId + ") failed", e);
        }
    }

    public void requestSyncFrame(int displayId) {
        ActiveStream stream = activeStreams.get(displayId);
        if (stream != null) {
            stream.requestSyncFrame();
        }
    }

    public void handleFrameAck(int displayId, long cumulativeBytes) {
        ActiveStream stream = activeStreams.get(displayId);
        if (stream != null) {
            stream.onFrameAck(cumulativeBytes);
        }
    }

    public void setForwardedInsets(int displayId, int topPx) {
        ActiveStream stream = activeStreams.get(displayId);
        if (stream != null && stream.isVirtual) {
            stream.scheduleForwardedTopInset(Math.max(0, topPx));
        }
    }

    /**
     * Temporarily hands off a `FLAG_SECURE` Fusion VirtualDisplay's task (`displayId > 0`) onto physical `Display 0`
     * while suppressing `pollFusionDisplayTasks()` task-escape auto-reparenting and `"empty"`/`"home"` exit veils.
     */
    public void handoffToPhysicalDisplay(int displayId) {
        if (displayId <= 0) {
            return;
        }
        ActiveStream s = activeStreams.get(displayId);
        if (s == null || !s.isVirtual || !s.running.get()) {
            return;
        }
        s.handedOffToPhysicalDisplay = true;
        s.emptyCandidateSinceUptimeMs = 0L;
        s.suspendForwardedTopInsetForPhysicalHandoff();
        ensureDeviceAwakeForInteractiveSession();

        ScannedTaskInfo match = findStreamTaskForMigration(s, displayId);
        int taskId = (match != null && match.taskId > 0) ? match.taskId : s.lastKnownTaskId;
        Object taskToken = (match != null) ? match.token : null;
        if (taskId > 0) {
            s.lastKnownTaskId = taskId;
            if (taskToken != null) {
                moveTaskToDisplayIfExists(taskId, taskToken, 0);
            } else {
                moveTaskToDisplayIfExists(taskId, 0);
            }
        }
        if (s.packageName != null && !s.packageName.isEmpty()) {
            launchAppOnDisplay(s.packageName, null, 0, s.userId);
        }
        emitPhysicalHandoffStateChanged(displayId, true);
    }

    /**
     * Reclaims a handed-off Fusion task from physical `Display 0` back onto its dedicated VirtualDisplay (`displayId > 0`)
     * in `WINDOWING_MODE_FULLSCREEN`, restores forwarded top insets, requests an immediate IDR sync frame, and emits
     * `{"type":"physical_handoff_state_changed","display_id":displayId,"active":false}`.
     */
    public void reclaimFromPhysicalDisplay(int displayId) {
        if (displayId <= 0) {
            return;
        }
        ActiveStream s = activeStreams.get(displayId);
        if (s == null || !s.isVirtual || !s.running.get()) {
            return;
        }
        keepAwakeController.acquireForDisplay(displayId);
        enforceLocalDisplayImePolicy(displayId);

        ScannedTaskInfo match = findStreamTaskForMigration(s, 0);
        int taskId = (match != null && match.taskId > 0) ? match.taskId : s.lastKnownTaskId;
        Object taskToken = (match != null) ? match.token : null;
        if (taskId > 0) {
            s.lastKnownTaskId = taskId;
            if (taskToken != null) {
                moveTaskToDisplayIfExists(taskId, taskToken, s.displayId);
            } else {
                moveTaskToDisplayIfExists(taskId, s.displayId);
            }
        }
        if (s.packageName != null && !s.packageName.isEmpty()) {
            launchAppOnDisplay(s.packageName, null, s.displayId, s.userId);
        }
        s.lastResizeUptimeMs = SystemClock.uptimeMillis();
        s.emptyCandidateSinceUptimeMs = 0L;
        s.handedOffToPhysicalDisplay = false;
        if (s.forwardedTopInsetPx > 0) {
            s.scheduleForwardedTopInset(s.forwardedTopInsetPx);
        }
        s.requestSyncFrame();
        scheduleResizeSyncFrameNudges(s.displayId, s);
        emitPhysicalHandoffStateChanged(displayId, false);
        notifyTopologyChanged();
        scheduleMonitorWakeAfter(300L);
    }

    private void emitPhysicalHandoffStateChanged(int displayId, boolean active) {
        EventSink sink = this.eventSink;
        if (sink == null) {
            return;
        }
        try {
            JSONObject ev = new JSONObject();
            ev.put("type", "physical_handoff_state_changed");
            ev.put("display_id", displayId);
            ev.put("active", active);
            sink.onControlEvent(ev);
        } catch (Exception ignored) {
        }
    }

    /**
     * Live per-display dark/light mode sync (`set_display_night_mode`, `X0.H3.f1622k` parity):
     * Calls `VirtualDevice.setDisplayUiMode(displayId, UI_MODE_NIGHT_YES / UI_MODE_NIGHT_NO)` on Android 16+ VDM displays.
     */
    public void setDisplayNightMode(int displayId, boolean darkMode) {
        defaultFusionDarkMode = Boolean.valueOf(darkMode);
        if (displayId > 0) {
            ActiveStream target = activeStreams.get(displayId);
            if (target != null && target.isVirtual) {
                target.applyNightMode(darkMode);
            }
        } else {
            for (ActiveStream s : activeStreams.values()) {
                if (s.isVirtual) {
                    s.applyNightMode(darkMode);
                }
            }
        }
    }

    /**
     * Manually locks physical `Display 0` (`lock_main_display`) while keeping all `OWN_DISPLAY_GROUP`
     * Fusion VirtualDisplays (`displayId > 0`) 100% awake and unlocked:
     * 1) Releases only `Display 0`'s keep-awake bright lock (until the next explicit `Display 0` user input).
     * 2) Invokes `IWindowManager.lockNow(null)` best-effort and injects `KeyEvent.KEYCODE_SLEEP` (`223`) on `displayId = 0`.
     * 3) Schedules non-blocking Keyguard broadcasts at `+300ms` and `+700ms`.
     */
    public void lockMainDisplay(InputAndCallBridge inputAndCall) {
        boolean hasOtherActiveStreams = false;
        for (Integer id : activeStreams.keySet()) {
            if (id != null && id.intValue() > 0) {
                hasOtherActiveStreams = true;
                break;
            }
        }
        keepAwakeController.releaseForDisplay(0, !hasOtherActiveStreams);

        try {
            Object wms = this.cachedWmServiceForKeyguard;
            if (wms == null) {
                try {
                    Class<?> wmgCls = Class.forName("android.view.WindowManagerGlobal");
                    wms = wmgCls.getMethod("getWindowManagerService").invoke(null);
                } catch (Throwable ignored) {
                }
                if (wms == null) {
                    Class<?> smCls = Class.forName("android.os.ServiceManager");
                    IBinder wmBinder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "window");
                    if (wmBinder != null) {
                        wms = Class.forName("android.view.IWindowManager$Stub")
                                .getMethod("asInterface", IBinder.class)
                                .invoke(null, wmBinder);
                    }
                }
                this.cachedWmServiceForKeyguard = wms;
            }
            if (wms != null) {
                Method lockNowMethod = null;
                try {
                    lockNowMethod = wms.getClass().getMethod("lockNow", Bundle.class);
                } catch (NoSuchMethodException ignored) {
                    for (Method m : wms.getClass().getMethods()) {
                        if ("lockNow".equals(m.getName())) {
                            lockNowMethod = m;
                            break;
                        }
                    }
                }
                if (lockNowMethod != null) {
                    Object[] args = new Object[lockNowMethod.getParameterCount()];
                    lockNowMethod.invoke(wms, args);
                }
            }
        } catch (Throwable ignored) {
        }

        if (inputAndCall != null) {
            try {
                inputAndCall.injectKeyTapAllowingUnmirroredMain(KeyEvent.KEYCODE_SLEEP);
            } catch (Throwable ignored) {
            }
        }

        if (insetHandler != null) {
            insetHandler.postDelayed(() -> emitKeyguardStateIfChanged(true), 300L);
            insetHandler.postDelayed(() -> emitKeyguardStateIfChanged(true), 700L);
        } else {
            emitKeyguardStateIfChanged(true);
        }
    }

    /**
     * Wakes physical `Display 0` once via `wakeAndTouchDisplay(0, true)` WITHOUT acquiring a persistent
     * `WakeLock` unless Main Screen Mirror (`hasActiveStream(0)`) is currently open.
     */
    public void wakePhysicalDisplayZeroOnce() {
        if (activeStreams.containsKey(0)) {
            keepAwakeController.acquireForDisplay(0);
        } else {
            keepAwakeController.wakeDisplayZeroOnce();
        }
        keepAwakeController.awaitDisplayStateOn(0, 90L);
    }

    /**
     * Puts physical `Display 0` to sleep while keeping all `OWN_DISPLAY_GROUP` Fusion VirtualDisplays (`displayId > 0`)
     * 100% awake and interactive.
     */
    public void sleepPhysicalDisplayZero(InputAndCallBridge inputAndCall) {
        boolean hasOtherActiveStreams = false;
        for (Integer id : activeStreams.keySet()) {
            if (id != null && id.intValue() > 0) {
                hasOtherActiveStreams = true;
                break;
            }
        }
        keepAwakeController.releaseForDisplay(0, !hasOtherActiveStreams);
        boolean sleptInProcess = keepAwakeController.trySleepDisplayZeroInProcess(false);
        if (inputAndCall != null && (!sleptInProcess || keepAwakeController.isPhysicalDisplayZeroStateOn())) {
            try {
                inputAndCall.injectKeyTapAllowingUnmirroredMain(KeyEvent.KEYCODE_SLEEP);
            } catch (Throwable ignored) {
            }
        }
        keepAwakeController.awaitDisplayZeroStateOff(60L);
        if (!hasOtherActiveStreams && keepAwakeController.isPhysicalDisplayZeroStateOn()) {
            keepAwakeController.trySleepDisplayZeroInProcess(true);
            keepAwakeController.awaitDisplayZeroStateOff(60L);
        }
    }

    /**
     * Wakes physical `Display 0` once and attempts to dismiss Keyguard in-process + `wm dismiss-keyguard` /
     * `KEYCODE_MENU (82)` so non-secure / Smart-Lock devices unlock immediately and secure devices reveal the bouncer.
     */
    public void unlockPhysicalDisplayZero(InputAndCallBridge inputAndCall) {
        wakePhysicalDisplayZeroOnce();
        keepAwakeController.dismissKeyguardInProcess();
        if (isDeviceKeyguardLocked()) {
            WireProtocol.execShellCapture(
                    "wm dismiss-keyguard >/dev/null 2>&1 || cmd window dismiss-keyguard >/dev/null 2>&1 || true");
        }
        if (isDeviceKeyguardLocked() && inputAndCall != null) {
            try {
                inputAndCall.injectKeyTapAllowingUnmirroredMain(KeyEvent.KEYCODE_MENU);
            } catch (Throwable ignored) {
            }
        }
        if (isDeviceKeyguardLocked()) {
            SystemClock.sleep(35L);
        }
    }

    public void closeDisplay(int displayId, WireProtocol.Writer writer, boolean notify) {
        closeDisplay(displayId, "", writer, notify);
    }

    public void closeDisplay(int displayId, String closeMode, WireProtocol.Writer writer, boolean notify) {
        final String normalizedMode = (closeMode != null) ? closeMode.trim() : "";
        final ActiveStream target = (displayId > 0) ? activeStreams.get(displayId) : null;
        boolean runMinimizePostGuard = false;
        boolean display0InteractiveAtStart = false;
        ScannedTaskInfo prevTop0 = null;
        final Set<Integer> minimizedTaskIds = new LinkedHashSet<>();
        final Set<Integer> removedTaskIds = new LinkedHashSet<>();

        if (displayId > 0 && target != null && target.isVirtual) {
            target.closing = true;
            boolean keepHandoff = "keep_handoff".equalsIgnoreCase(normalizedMode)
                   || (target.handedOffToPhysicalDisplay && normalizedMode.isEmpty());
            if (keepHandoff) {
                // Mode 1: Do NOT remove or destroy the task explicitly handed off to physical Display 0
                setDisplayRemoveContentMode(displayId, REMOVE_MODE_MOVE_CONTENT_TO_PRIMARY);
                target.clearForwardedTopInsetNow();
                List<ScannedTaskInfo> handoffTasks = scanRecentTasksInProcess(null);
                if (handoffTasks != null) {
                    for (ScannedTaskInfo candidate : handoffTasks) {
                        if (candidate != null
                                && candidate.taskId > 0
                                && !candidate.isSecondaryHome
                                && candidate.displayId == displayId) {
                            moveTaskToDisplayIfExists(candidate.taskId, candidate.token, 0);
                        }
                    }
                }
            } else if ("minimize".equalsIgnoreCase(normalizedMode)) {
                // Mode 2: Close Window & Minimize App / Preserve Live State Without Showing or Waking Display 0
                setDisplayRemoveContentMode(displayId, REMOVE_MODE_MOVE_CONTENT_TO_PRIMARY);
                display0InteractiveAtStart = keepAwakeController.isDisplayInteractive(0);
                prevTop0 = display0InteractiveAtStart ? findTopVisibleTaskOnDisplay0() : null;
                target.clearForwardedTopInsetNow();

                List<ScannedTaskInfo> allTasks = scanRecentTasksInProcess(null);
                List<ScannedTaskInfo> tasksToMinimize = new ArrayList<>();
                if (allTasks != null) {
                    for (ScannedTaskInfo candidate : allTasks) {
                        if (candidate == null || candidate.taskId <= 0 || candidate.isSecondaryHome) {
                            continue;
                        }
                        if (candidate.displayId == displayId) {
                            tasksToMinimize.add(candidate);
                            minimizedTaskIds.add(candidate.taskId);
                        }
                    }
                    if (target.lastKnownTaskId > 0 && !minimizedTaskIds.contains(target.lastKnownTaskId)) {
                        for (ScannedTaskInfo candidate : allTasks) {
                            if (candidate != null
                                    && candidate.taskId == target.lastKnownTaskId
                                    && candidate.displayId == displayId
                                    && !candidate.isSecondaryHome) {
                                tasksToMinimize.add(candidate);
                                minimizedTaskIds.add(candidate.taskId);
                                break;
                            }
                        }
                    }
                }

                runMinimizePostGuard = true;
                for (ScannedTaskInfo task : tasksToMinimize) {
                    reorderTaskToBottomInProcess(task.taskId, task.token);
                    moveTaskToDisplayIfExists(task.taskId, task.token, 0);
                    if (!reorderTaskToBottomInProcess(task.taskId, task.token)) {
                        reorderTaskToBottomInProcess(task.taskId, null);
                    }
                }
            } else {
                // Mode 3 (Default: "", "remove_task", "stop"): Stop/Remove Task Like Swiping Away in Android Recents.
                // Enforce REMOVE_MODE_DESTROY_CONTENT (2) so RootWindowContainer.removeDisplay(displayId) destroys
                // any still-pausing activities in place on displayId and NEVER reparents or resumes them on Display 0!
                setDisplayRemoveContentMode(displayId, REMOVE_MODE_DESTROY_CONTENT);
                target.clearForwardedTopInsetNow();

                List<ScannedTaskInfo> allTasks = scanRecentTasksInProcess(null);
                if (allTasks != null) {
                    for (ScannedTaskInfo candidate : allTasks) {
                        if (candidate == null || candidate.taskId <= 0 || candidate.isSecondaryHome) {
                            continue;
                        }
                        if (candidate.displayId == displayId) {
                            removedTaskIds.add(candidate.taskId);
                        } else if (!target.handedOffToPhysicalDisplay
                                && target.lastKnownTaskId > 0
                                && candidate.taskId == target.lastKnownTaskId
                                && !activeStreams.containsKey(candidate.displayId)) {
                            removedTaskIds.add(candidate.taskId);
                        }
                    }
                } else if (!target.handedOffToPhysicalDisplay && target.lastKnownTaskId > 0) {
                    removedTaskIds.add(target.lastKnownTaskId);
                }

                for (Integer taskIdObj : removedTaskIds) {
                    if (taskIdObj != null && taskIdObj.intValue() > 0) {
                        removeTaskInProcess(taskIdObj.intValue());
                    }
                }
            }
        }

        final ActiveStream old;
        synchronized (displayLifecycleLock) {
            old = activeStreams.remove(displayId);
            if (old != null) {
                old.closing = true;
            }
        }

        // ALWAYS release WakeLock BEFORE calling old.stop() / virtualDisplay.release()!
        if (!activeStreams.containsKey(displayId)) {
            keepAwakeController.releaseForDisplay(displayId, activeStreams.isEmpty());
            if (displayId == 0) {
                clearKeyguardMonitorStateOnMainClose();
                DisplayPowerController.restoreOnShutdown();
            }
        }

        if (old != null) {
            synchronized (displayLifecycleLock) {
                old.stop();
            }
        }

        if (runMinimizePostGuard && !minimizedTaskIds.isEmpty()) {
            for (Integer minTaskId : minimizedTaskIds) {
                if (minTaskId != null && minTaskId.intValue() > 0) {
                    reorderTaskToBottomInProcess(minTaskId.intValue(), null);
                }
            }
            boolean display0Interactive = display0InteractiveAtStart && keepAwakeController.isDisplayInteractive(0);
            if (display0Interactive) {
                ScannedTaskInfo topAfter = findTopVisibleTaskOnDisplay0();
                if (topAfter != null && minimizedTaskIds.contains(topAfter.taskId)) {
                    boolean restoredPrev = false;
                    if (prevTop0 != null
                            && !prevTop0.isSecondaryHome
                            && prevTop0.taskId > 0
                            && !minimizedTaskIds.contains(prevTop0.taskId)) {
                        moveTaskToFrontInProcess(prevTop0.taskId, prevTop0.token, 0, true);
                        ScannedTaskInfo verifyTop = findTopVisibleTaskOnDisplay0();
                        restoredPrev = (verifyTop == null || !minimizedTaskIds.contains(verifyTop.taskId));
                    }
                    if (!restoredPrev) {
                        startHomeOnDisplay0Quietly();
                   }
                }
            }
        } else if (!removedTaskIds.isEmpty()) {
            List<ScannedTaskInfo> remaining = scanRecentTasksInProcess(null);
            if (remaining != null) {
                for (ScannedTaskInfo rem : remaining) {
                    if (rem != null && rem.taskId > 0 && removedTaskIds.contains(rem.taskId)) {
                        removeTaskInProcess(rem.taskId);
                    }
                }
            }
        }

        if (old != null) {
            EventSink sink = this.eventSink;
            if (sink != null) {
                sink.onDisplayResetInput(displayId);
            }
            notifyStreamsChanged();
            if (notify && writer != null) {
                try {
                    JSONObject closed = new JSONObject();
                    closed.put("type", "display_closed");
                    closed.put("display_id", displayId);
                    writer.sendJson(closed);
                } catch (Exception ignored) {
                }
            }
            Log.i(LOG_TAG, "Closed display " + displayId
                    + (displayId > 0 ? " (mode=" + (normalizedMode.isEmpty() ? "remove_task" : normalizedMode) + ")" : ""));
        }
    }

    public void closeAll() {
        final List<Integer> closedIds;
        final List<ActiveStream> streamsToStop;
        synchronized (displayLifecycleLock) {
            closedIds = new ArrayList<>(activeStreams.keySet());
            streamsToStop = new ArrayList<>(activeStreams.values());
            for (ActiveStream s : streamsToStop) {
                if (s != null) {
                    s.closing = true;
                }
            }
            activeStreams.clear();
        }
        keepAwakeController.releaseAll();
        clearKeyguardMonitorStateOnMainClose();
        for (ActiveStream s : streamsToStop) {
            if (s == null) continue;
            if (s.isVirtual && s.displayId > 0) {
                setDisplayRemoveContentMode(
                        s.displayId,
                        s.handedOffToPhysicalDisplay
                                ? REMOVE_MODE_MOVE_CONTENT_TO_PRIMARY
                                : REMOVE_MODE_DESTROY_CONTENT);
            }
            synchronized (displayLifecycleLock) {
                s.stop();
            }
        }
        EventSink sink = this.eventSink;
        if (sink != null) {
            for (Integer id : closedIds) {
                if (id != null) {
                    sink.onDisplayResetInput(id.intValue());
                }
            }
        }
        notifyStreamsChanged();
    }

    private void startTaskAndSecureMonitor() {
        Thread monitor = new Thread(() -> {
            long lastKeepAwakeMaintainMs = 0L;
            while (true) {
                try {
                    if (activeStreams.isEmpty()) {
                        unregisterTaskStackListenerIfNeeded();
                    }
                    synchronized (monitorLock) {
                        if (activeStreams.isEmpty()) {
                            monitorLock.wait();
                            continue;
                        }
                    }
                    long now = SystemClock.uptimeMillis();
                    if (now - lastKeepAwakeMaintainMs >= 5000L) {
                        lastKeepAwakeMaintainMs = now;
                        for (Integer dispId : activeStreams.keySet()) {
                            if (dispId != null && dispId >= 0) {
                                keepAwakeController.maintainAwakeAsync(dispId);
                            }
                        }
                    }
                    if (activeStreams.containsKey(0)) {
                        emitKeyguardStateIfChanged(false);
                    }
                    boolean taskChanged = pollFusionDisplayTasks();
                    long secureIntervalMs = taskStackListenerRegistered ? 20_000L : 8_000L;
                    if (taskChanged || windowTopologyDirty || (now - lastSecureCoverageCheckMs >= secureIntervalMs)) {
                        windowTopologyDirty = false;
                        lastSecureCoverageCheckMs = now;
                        pollSecureWindowCoverage();
                    }
                    synchronized (monitorLock) {
                        if (!activeStreams.isEmpty() && !windowTopologyDirty) {
                            monitorLock.wait(2500L);
                        }
                    }
                } catch (Throwable ignored) {
                }
            }
        }, "OpenMeld-DisplayMonitor");
        monitor.setDaemon(true);
        monitor.start();
    }

    private void scheduleResizeSyncFrameNudges(final int displayId, final ActiveStream expectedStream) {
        if (insetHandler == null || expectedStream == null) {
            return;
        }
        final long[] delaysMs = new long[]{45L, 160L};
        for (final long delayMs : delaysMs) {
            insetHandler.postDelayed(() -> {
                if (activeStreams.get(displayId) != expectedStream
                        || !expectedStream.running.get()
                        || expectedStream.closing) {
                    return;
                }
                expectedStream.requestSyncFrame();
            }, delayMs);
        }
    }

    private void scheduleMonitorWakeAfter(long delayMs) {
        long clampedDelay = Math.max(25L, delayMs);
        if (insetHandler == null) {
            notifyTopologyChanged();
            return;
        }
        long now = SystemClock.uptimeMillis();
        long targetUptime = now + clampedDelay;
        long existingTarget = nextScheduledMonitorWakeUptimeMs;
        if (existingTarget > now && existingTarget <= targetUptime + 15L) {
            return;
        }
        nextScheduledMonitorWakeUptimeMs = targetUptime;
        insetHandler.postAtTime(() -> {
            if (nextScheduledMonitorWakeUptimeMs <= SystemClock.uptimeMillis() + 15L) {
                nextScheduledMonitorWakeUptimeMs = 0L;
            }
            windowTopologyDirty = true;
            synchronized (monitorLock) {
                monitorLock.notifyAll();
            }
        }, targetUptime);
    }

    private Object getActivityTaskManagerService() {
        Object atmSvc = this.iActivityTaskManager;
        if (atmSvc != null) {
            return atmSvc;
        }
        try {
            Class<?> smCls = Class.forName("android.os.ServiceManager");
            IBinder binder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "activity_task");
            if (binder != null) {
                atmSvc = Class.forName("android.app.IActivityTaskManager$Stub")
                        .getMethod("asInterface", IBinder.class)
                        .invoke(null, binder);
            }
        } catch (Throwable ignored) {
        }
        if (atmSvc == null) {
            try {
                Class<?> atmCls = Class.forName("android.app.ActivityTaskManager");
                Method getSvc = atmCls.getDeclaredMethod("getService");
                getSvc.setAccessible(true);
                atmSvc = getSvc.invoke(null);
            } catch (Throwable ignored) {
            }
        }
        return atmSvc;
    }

    private ScannedTaskInfo findTopVisibleTaskOnDisplay0() {
        List<ScannedTaskInfo> tasks = scanRecentTasksInProcess(null);
        if (tasks == null || tasks.isEmpty()) {
            return null;
        }
        ScannedTaskInfo firstOnDisplay0 = null;
        for (ScannedTaskInfo t : tasks) {
            if (t == null || t.displayId != 0 || t.taskId <= 0) {
                continue;
            }
            if (firstOnDisplay0 == null) {
                firstOnDisplay0 = t;
            }
            if (t.isVisible) {
                return t;
            }
        }
        return firstOnDisplay0;
    }

    private ScannedTaskInfo findTaskByIdInProcess(int taskId) {
        if (taskId <= 0) {
            return null;
        }
        List<ScannedTaskInfo> tasks = scanRecentTasksInProcess(null);
        if (tasks == null) {
            return null;
        }
        for (ScannedTaskInfo t : tasks) {
            if (t != null && t.taskId == taskId) {
                return t;
            }
        }
        return null;
    }

    private boolean hasAnyTaskOnDisplayInProcess(int targetDisplayId, Set<Integer> candidateIds) {
        if (candidateIds == null || candidateIds.isEmpty()) {
            return false;
        }
        List<ScannedTaskInfo> tasks = scanRecentTasksInProcess(null);
        if (tasks == null) {
            return false;
        }
        for (ScannedTaskInfo t : tasks) {
            if (t != null && t.displayId == targetDisplayId && candidateIds.contains(t.taskId)) {
                return true;
            }
        }
        return false;
    }

    private boolean reorderTaskToBottomInProcess(int taskId, Object taskTokenOpt) {
        Object token = taskTokenOpt;
        if (token == null && taskId > 0) {
            ScannedTaskInfo refreshed = findTaskByIdInProcess(taskId);
            if (refreshed != null) {
                token = refreshed.token;
            }
        }
        if (token == null) {
            return false;
        }
        try {
            Class<?> wctCls = Class.forName("android.window.WindowContainerTransaction");
            Class<?> tokenCls = Class.forName("android.window.WindowContainerToken");
            Object wct = wctCls.getConstructor().newInstance();
            try {
                wctCls.getMethod("setWindowingMode", tokenCls, int.class)
                        .invoke(wct, token, Integer.valueOf(1));
            } catch (Throwable ignored) {
            }
            try {
                wctCls.getMethod("setBounds", tokenCls, Rect.class)
                        .invoke(wct, token, (Rect) null);
            } catch (Throwable ignored) {
            }
            wctCls.getMethod("reorder", tokenCls, boolean.class)
                    .invoke(wct, token, Boolean.FALSE);
            Class<?> orgCls = Class.forName("android.window.WindowOrganizer");
            Object org = orgCls.getConstructor().newInstance();
            orgCls.getMethod("applyTransaction", wctCls).invoke(org, wct);
            return true;
        } catch (Throwable ignored) {
            return false;
        }
    }

    private void moveTaskToFrontInProcess(int taskId, int targetDisplayId) {
        moveTaskToFrontInProcess(taskId, null, targetDisplayId, false);
    }

    private void moveTaskToFrontInProcess(int taskId, Object taskTokenOpt, int targetDisplayId, boolean noUserAction) {
        if (taskId <= 0) {
            return;
        }
        Object token = taskTokenOpt;
        if (token == null) {
            ScannedTaskInfo refreshed = findTaskByIdInProcess(taskId);
            if (refreshed != null) {
                token = refreshed.token;
            }
        }
        if (token != null) {
            try {
                Class<?> wctCls = Class.forName("android.window.WindowContainerTransaction");
                Class<?> tokenCls = Class.forName("android.window.WindowContainerToken");
                Object wct = wctCls.getConstructor().newInstance();
                try {
                    wctCls.getMethod("setWindowingMode", tokenCls, int.class)
                            .invoke(wct, token, Integer.valueOf(1));
                } catch (Throwable ignored) {
                }
                try {
                    wctCls.getMethod("setBounds", tokenCls, Rect.class)
                            .invoke(wct, token, (Rect) null);
                } catch (Throwable ignored) {
                }
                wctCls.getMethod("reorder", tokenCls, boolean.class)
                        .invoke(wct, token, Boolean.TRUE);
                Class<?> orgCls = Class.forName("android.window.WindowOrganizer");
                Object org = orgCls.getConstructor().newInstance();
                orgCls.getMethod("applyTransaction", wctCls).invoke(org, wct);
            } catch (Throwable ignored) {
            }
        }

        Bundle opts = null;
        if (targetDisplayId >= 0) {
            ActivityOptions ao = ActivityOptions.makeBasic();
            ao.setLaunchDisplayId(targetDisplayId);
            try {
                Method setWinMode = ActivityOptions.class.getMethod("setLaunchWindowingMode", int.class);
                setWinMode.invoke(ao, Integer.valueOf(1));
            } catch (Throwable ignored) {
            }
            opts = ao.toBundle();
        }
        int flags = noUserAction ? MOVE_TASK_NO_USER_ACTION : 0;

        boolean movedToFront = false;
        Object atmSvc = getActivityTaskManagerService();
        if (atmSvc != null) {
            try {
                for (Method m : atmSvc.getClass().getMethods()) {
                    if ("moveTaskToFront".equals(m.getName())) {
                        Class<?>[] pts = m.getParameterTypes();
                        if (pts.length == 5
                                && pts[1] == String.class
                                && pts[2] == int.class
                                && pts[3] == int.class
                                && pts[4] == Bundle.class) {
                            m.invoke(
                                    atmSvc,
                                    null,
                                    ShellAttributionContext.SHELL_PACKAGE,
                                    Integer.valueOf(taskId),
                                    Integer.valueOf(flags),
                                    opts);
                            movedToFront = true;
                            break;
                        }
                    }
                }
            } catch (Throwable ignored) {
            }
            if (!movedToFront) {
                try {
                    Method startFromRecents = atmSvc.getClass().getMethod(
                            "startActivityFromRecents", int.class, Bundle.class);
                    Object rc = startFromRecents.invoke(atmSvc, Integer.valueOf(taskId), opts);
                    if (!(rc instanceof Integer) || ((Integer) rc).intValue() >= 0) {
                        movedToFront = true;
                    }
                } catch (Throwable ignored) {
                }
            }
        }
        if (!movedToFront) {
            try {
                Method getAm = Class.forName("android.app.ActivityManager").getDeclaredMethod("getService");
                getAm.setAccessible(true);
                Object amSvc = getAm.invoke(null);
                if (amSvc != null) {
                    for (Method m : amSvc.getClass().getMethods()) {
                        if ("moveTaskToFront".equals(m.getName())) {
                            Class<?>[] pts = m.getParameterTypes();
                            if (pts.length == 5
                                    && pts[1] == String.class
                                    && pts[2] == int.class
                                    && pts[3] == int.class
                                    && pts[4] == Bundle.class) {
                                m.invoke(
                                        amSvc,
                                        null,
                                        ShellAttributionContext.SHELL_PACKAGE,
                                        Integer.valueOf(taskId),
                                        Integer.valueOf(flags),
                                        opts);
                                break;
                            }
                        }
                    }
                }
            } catch (Throwable ignored) {
            }
        }
    }

    /**
     * Quietly starts Launcher/Home on physical {@code Display 0} WITHOUT waking {@link PowerManager}
     * so minimized Fusion tasks never remain visible on top of {@code Display 0}.
     */
    private void startHomeOnDisplay0Quietly() {
        Intent homeIntent = new Intent(Intent.ACTION_MAIN)
                .addCategory(Intent.CATEGORY_HOME)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        ActivityOptions ao = ActivityOptions.makeBasic();
        ao.setLaunchDisplayId(0);
        Bundle opts = ao.toBundle();
        if (tryStartActivityAsUserInProcess(systemContext, homeIntent, opts, 0)) {
            return;
        }
        if (systemContext != null) {
            try {
                systemContext.startActivity(homeIntent, opts);
                return;
            } catch (Throwable ignored) {
            }
        }
        WireProtocol.execShellCapture(
                "cmd activity start-activity --user 0 --display 0"
                        + " -a android.intent.action.MAIN -c android.intent.category.HOME >/dev/null 2>&1 || true");
    }

    /**
     * Removes {@code taskId} 1:1 with swiping away in Android Recents (NEVER {@code am force-stop},
     * preserving background push notifications and services).
     */
    private void removeTaskInProcess(int taskId) {
        if (taskId <= 0) {
            return;
        }
        boolean removed = false;
        Object atmSvc = getActivityTaskManagerService();
        if (atmSvc != null) {
            try {
                Method m = atmSvc.getClass().getMethod("removeTask", int.class);
                Object res = m.invoke(atmSvc, Integer.valueOf(taskId));
                removed = !(res instanceof Boolean) || ((Boolean) res).booleanValue();
            } catch (Throwable ignored) {
            }
        }
        if (!removed) {
            try {
                Method getAm = Class.forName("android.app.ActivityManager").getDeclaredMethod("getService");
                getAm.setAccessible(true);
                Object amSvc = getAm.invoke(null);
                if (amSvc != null) {
                    Method m = amSvc.getClass().getMethod("removeTask", int.class);
                    Object res = m.invoke(amSvc, Integer.valueOf(taskId));
                    removed = !(res instanceof Boolean) || ((Boolean) res).booleanValue();
                }
            } catch (Throwable ignored) {
            }
        }
        if (!removed) {
            WireProtocol.execShellCapture(
                    "cmd activity stack remove " + taskId + " >/dev/null 2>&1 || "
                            + "am stack remove " + taskId + " >/dev/null 2>&1 || "
                            + "am task remove " + taskId + " >/dev/null 2>&1 || true");
        }
    }

    private void moveTaskToDisplayIfExists(int taskId, int targetDisplayId) {
        moveTaskToDisplayIfExists(taskId, null, targetDisplayId);
    }

    private void moveTaskToDisplayIfExists(int taskId, Object taskTokenOpt, int targetDisplayId) {
        if (taskId <= 0 || targetDisplayId < 0) {
            return;
        }
        // Reset any freeform windowing mode / bounds left by Samsung One UI Display 0 escape before/while reparenting
        if (taskTokenOpt != null) {
            try {
                Class<?> wctCls = Class.forName("android.window.WindowContainerTransaction");
                Class<?> tokenCls = Class.forName("android.window.WindowContainerToken");
                Object wct = wctCls.getConstructor().newInstance();
                try {
                    // WINDOWING_MODE_FULLSCREEN = 1
                    wctCls.getMethod("setWindowingMode", tokenCls, int.class).invoke(wct, taskTokenOpt, Integer.valueOf(1));
                } catch (Throwable ignored) {
                }
                try {
                    wctCls.getMethod("setBounds", tokenCls, Rect.class).invoke(wct, taskTokenOpt, (Rect) null);
                } catch (Throwable ignored) {
                }
                Class<?> orgCls = Class.forName("android.window.WindowOrganizer");
                Object org = orgCls.getConstructor().newInstance();
                orgCls.getMethod("applyTransaction", wctCls).invoke(org, wct);
            } catch (Throwable ignored) {
            }
        }

        boolean movedInProcess = false;
        try {
            Object atmSvc = getActivityTaskManagerService();
            if (atmSvc != null) {
                try {
                    Method moveRoot = atmSvc.getClass().getMethod("moveRootTaskToDisplay", int.class, int.class);
                    moveRoot.invoke(atmSvc, Integer.valueOf(taskId), Integer.valueOf(targetDisplayId));
                    movedInProcess = true;
                } catch (NoSuchMethodException nsme) {
                    Method moveStack = atmSvc.getClass().getMethod("moveStackToDisplay", int.class, int.class);
                    moveStack.invoke(atmSvc, Integer.valueOf(taskId), Integer.valueOf(targetDisplayId));
                    movedInProcess = true;
                }
            }
        } catch (Throwable ignored) {
        }

        if (!movedInProcess) {
            WireProtocol.execShellCapture(
                    "cmd activity display move-stack " + taskId + " " + targetDisplayId + " >/dev/null 2>&1 || true");
        }
    }

    private static final class ScannedTaskInfo {
        final int displayId;
        final int taskId;
        final int userId;
        final int numActivities;
        final boolean isVisible;
        final ComponentName topActivity;
        final String topPackage;
        final String basePackage;
        final boolean isSecondaryHome;
        final Object token;

        ScannedTaskInfo(
                int displayId,
                int taskId,
                int userId,
                int numActivities,
                boolean isVisible,
                ComponentName topActivity,
                String topPackage,
                String basePackage,
                boolean isSecondaryHome,
                Object token) {
            this.displayId = displayId;
            this.taskId = taskId;
            this.userId = Math.max(0, userId);
            this.numActivities = numActivities;
            this.isVisible = isVisible;
            this.topActivity = topActivity;
            this.topPackage = topPackage != null ? topPackage : "";
            this.basePackage = basePackage != null ? basePackage : "";
            this.isSecondaryHome = isSecondaryHome;
            this.token = token;
        }
    }

    private List<ScannedTaskInfo> scanRecentTasksInProcess(Map<Integer, TaskSnapshot> topByDisplayOut) {
        List<ScannedTaskInfo> allTasks = new ArrayList<>();
        try {
            Class<?> atmCls = Class.forName("android.app.ActivityTaskManager");
            Object atm = atmCls.getMethod("getInstance").invoke(null);
            Object listObj = atmCls.getMethod("getTasks", int.class).invoke(atm, 128);
            if (listObj instanceof List) {
                Field dispField = null;
                Field taskIdField = null;
                Field topActField = null;
                Field baseActField = null;
                Field numActField = null;
                Field actTypeField = null;
                Field visibleField = null;
                Field userIdField = null;
                Field effectiveUidField = null;
                Field tokenField = null;
                for (Object task : (List<?>) listObj) {
                    if (task == null) continue;
                    if (dispField == null) {
                        Class<?> tc = task.getClass();
                        dispField = findField(tc, "displayId");
                        taskIdField = findField(tc, "taskId");
                        topActField = findField(tc, "topActivity");
                        baseActField = findField(tc, "baseActivity");
                        numActField = findField(tc, "numActivities");
                        actTypeField = findField(tc, "topActivityType");
                        visibleField = findField(tc, "isVisible");
                        userIdField = findField(tc, "userId");
                        effectiveUidField = findField(tc, "effectiveUid");
                        tokenField = findField(tc, "token");
                    }
                    if (dispField == null) break;
                    int dId = dispField.getInt(task);
                    boolean vis = visibleField == null || visibleField.getBoolean(task);
                    int tId = taskIdField != null ? taskIdField.getInt(task) : -1;
                    int actType = actTypeField != null ? actTypeField.getInt(task) : 1;
                    int taskUserId = 0;
                    if (userIdField != null) {
                        taskUserId = Math.max(0, userIdField.getInt(task));
                    } else if (effectiveUidField != null) {
                        taskUserId = Math.max(0, effectiveUidField.getInt(task) / 100000);
                    }
                    ComponentName topCn = null;
                    String pkg = "";
                    String clsName = "";
                    if (topActField != null) {
                        Object cn = topActField.get(task);
                        if (cn instanceof ComponentName) {
                            topCn = (ComponentName) cn;
                            pkg = topCn.getPackageName();
                            clsName = topCn.getClassName();
                        }
                    }
                    String basePkg = "";
                    if (baseActField != null) {
                        Object bcn = baseActField.get(task);
                        if (bcn instanceof ComponentName) {
                            basePkg = ((ComponentName) bcn).getPackageName();
                        }
                    }
                    int numAct = (numActField != null) ? numActField.getInt(task) : (topCn != null ? 1 : 0);
                    Object tok = (tokenField != null) ? tokenField.get(task) : null;
                    boolean isSecondaryHome = (actType == 2 || actType == 3)
                            || (ShellAttributionContext.HELPER_PACKAGE.equals(pkg)
                                    && clsName.endsWith("FusionSecondaryHomeActivity"));
                    allTasks.add(new ScannedTaskInfo(
                            dId, tId, taskUserId, numAct, vis, topCn, pkg, basePkg, isSecondaryHome, tok));

                    if (topByDisplayOut != null && dId > 0 && vis && !topByDisplayOut.containsKey(dId)) {
                        String state = isSecondaryHome ? "home" : (pkg.isEmpty() ? "empty" : "app");
                        topByDisplayOut.put(dId, new TaskSnapshot(state, pkg, tId, isSecondaryHome ? 0 : taskUserId));
                    }
                }
            }
        } catch (Throwable ignored) {
            return null;
        }
        return allTasks;
    }

    private ScannedTaskInfo findStreamTaskForMigration(ActiveStream s, int preferredSourceDisplayId) {
        if (s == null) {
            return null;
        }
        List<ScannedTaskInfo> tasks = scanRecentTasksInProcess(null);
        if (tasks == null || tasks.isEmpty()) {
            return null;
        }
        ScannedTaskInfo byIdAnyDisplay = null;
        ScannedTaskInfo byPkgPreferred = null;
        ScannedTaskInfo byPkgAnyDisplay = null;
        ScannedTaskInfo topVisibleOnVirtual = null;
        for (ScannedTaskInfo candidate : tasks) {
            if (candidate == null || candidate.isSecondaryHome || candidate.numActivities <= 0) {
                continue;
            }
            if (preferredSourceDisplayId == 0
                    && candidate.displayId > 0
                    && candidate.displayId != s.displayId
                    && activeStreams.containsKey(candidate.displayId)) {
                continue;
            }
            if (s.lastKnownTaskId > 0 && candidate.taskId == s.lastKnownTaskId) {
                if (candidate.displayId == preferredSourceDisplayId) {
                    return candidate;
                }
                if (byIdAnyDisplay == null) {
                    byIdAnyDisplay = candidate;
                }
            }
            boolean pkgMatches = s.packageName != null
                    && !s.packageName.isEmpty()
                    && candidate.userId == s.userId
                    && (s.packageName.equals(candidate.topPackage) || s.packageName.equals(candidate.basePackage));
            if (pkgMatches) {
                if (candidate.displayId == preferredSourceDisplayId && byPkgPreferred == null) {
                    byPkgPreferred = candidate;
                } else if (byPkgAnyDisplay == null) {
                    byPkgAnyDisplay = candidate;
                }
            }
            if (preferredSourceDisplayId > 0
                    && candidate.displayId == preferredSourceDisplayId
                    && candidate.isVisible
                    && topVisibleOnVirtual == null) {
                topVisibleOnVirtual = candidate;
            }
        }
        if (byPkgPreferred != null) return byPkgPreferred;
        if (topVisibleOnVirtual != null) return topVisibleOnVirtual;
        if (byIdAnyDisplay != null) return byIdAnyDisplay;
        return byPkgAnyDisplay;
    }

    private boolean pollFusionDisplayTasks() {
        EventSink sink = this.eventSink;
        if (sink == null) return false;
        boolean hasVirtual = false;
        for (ActiveStream s : activeStreams.values()) {
            if (s.isVirtual && s.displayId > 0) {
                hasVirtual = true;
                break;
            }
        }
        if (!hasVirtual) return false;

        Map<Integer, TaskSnapshot> topByDisplay = new HashMap<>();
        List<ScannedTaskInfo> allTasks = scanRecentTasksInProcess(topByDisplay);
        if (allTasks == null) {
            return false;
        }

        long now = SystemClock.uptimeMillis();
        boolean anyChanged = false;
        for (ActiveStream s : activeStreams.values()) {
            if (!s.isVirtual || s.displayId <= 0 || !s.running.get() || s.closing) continue;
            if (s.handedOffToPhysicalDisplay) {
                s.emptyCandidateSinceUptimeMs = 0L;
                continue;
            }
            TaskSnapshot snap = topByDisplay.get(s.displayId);
            long ageMs = now - s.createdAtUptimeMs;

            if (snap != null && "app".equals(snap.state)) {
                s.lastKnownTaskId = snap.taskId;
                s.lastAppVisibleUptimeMs = now;
                s.emptyCandidateSinceUptimeMs = 0L;
                if (now - s.lastTaskReparentUptimeMs > 4000L) {
                    s.recentReparentCount = 0;
                }
                if (s.pendingInsetRetry && s.forwardedTopInsetPx > 0) {
                    s.scheduleForwardedTopInset(s.forwardedTopInsetPx);
                }
                s.lastTaskState = "app";
                String sig = snap.state + "|" + snap.packageName + "|" + snap.taskId + "|" + snap.userId;
                if (!sig.equals(s.lastTaskSignature)) {
                    s.lastTaskSignature = sig;
                    anyChanged = true;
                    try {
                        JSONObject ev = new JSONObject();
                        ev.put("type", "display_task_changed");
                        ev.put("display_id", s.displayId);
                        ev.put("state", snap.state);
                        ev.put("package_name", snap.packageName);
                        ev.put("task_id", snap.taskId);
                        ev.put("user_id", snap.userId);
                        sink.onControlEvent(ev);
                    } catch (Exception ignored) {
                    }
                }
                continue;
            }

            // Task-Escape Auto-Reparent (e.g. WeChat ChattingUI -> LauncherUI FLAG_ACTIVITY_NEW_TASK moved to Display 0 freeform)
            if ("app".equals(s.lastTaskState)
                    && (now - s.lastAppVisibleUptimeMs) <= 2500L
                    && (now - s.lastTaskReparentUptimeMs) >= 500L
                    && s.recentReparentCount < 2) {
                ScannedTaskInfo escaped = null;
                for (ScannedTaskInfo candidate : allTasks) {
                    if (candidate.displayId != 0 || candidate.isSecondaryHome) continue;
                    if (candidate.numActivities <= 0 || candidate.topActivity == null) continue;
                    if (s.lastKnownTaskId > 0 && candidate.taskId == s.lastKnownTaskId) {
                        escaped = candidate;
                        break;
                    }
                    if (escaped == null
                            && candidate.isVisible
                            && s.packageName != null
                            && !s.packageName.isEmpty()
                            && s.packageName.equals(candidate.topPackage)
                            && candidate.userId == s.userId) {
                        escaped = candidate;
                    }
                }
                if (escaped != null && s.running.get()) {
                    s.recentReparentCount++;
                    s.lastTaskReparentUptimeMs = now;
                    s.emptyCandidateSinceUptimeMs = 0L;
                    Log.i(LOG_TAG, "Auto-reparenting escaped task " + escaped.taskId + " (" + s.packageName
                            + ") from Display 0 back to VirtualDisplay " + s.displayId);
                    moveTaskToDisplayIfExists(escaped.taskId, escaped.token, s.displayId);
                    launchAppOnDisplay(s.packageName, null, s.displayId, s.userId);
                    s.requestSyncFrame();
                    scheduleMonitorWakeAfter(350L);
                    continue;
                }
            }

            // Initial VirtualDisplay launch grace before first app appearance
            if (!"app".equals(s.lastTaskState)) {
                if (snap == null && ageMs < 2500L) {
                    scheduleMonitorWakeAfter(2500L - ageMs);
                    continue;
                }
                if (snap != null && "home".equals(snap.state) && ageMs < 1200L) {
                    scheduleMonitorWakeAfter(1200L - ageMs);
                    continue;
                }
            }
            if (snap == null) {
                snap = new TaskSnapshot("empty", "", -1, s.userId);
            }

            // 1500ms Post-Resize Grace & 750ms Exit Debounce: NEVER emit "empty"/"home" instantaneously!
            long sinceResizeMs = now - s.lastResizeUptimeMs;
            if (s.lastResizeUptimeMs > 0L && sinceResizeMs < 1500L) {
                s.emptyCandidateSinceUptimeMs = 0L;
                scheduleMonitorWakeAfter((1500L - sinceResizeMs) + 30L);
                continue;
            }
            if (s.emptyCandidateSinceUptimeMs == 0L) {
                s.emptyCandidateSinceUptimeMs = now;
                scheduleMonitorWakeAfter(780L);
                continue;
            }
            long emptyElapsedMs = now - s.emptyCandidateSinceUptimeMs;
            if (emptyElapsedMs < 750L) {
                scheduleMonitorWakeAfter((750L - emptyElapsedMs) + 30L);
                continue;
            }

            String sig = snap.state + "|" + snap.packageName + "|" + snap.taskId + "|" + snap.userId;
            if (!sig.equals(s.lastTaskSignature)) {
                s.lastTaskSignature = sig;
                s.lastTaskState = snap.state;
                anyChanged = true;
                try {
                    JSONObject ev = new JSONObject();
                    ev.put("type", "display_task_changed");
                    ev.put("display_id", s.displayId);
                    ev.put("state", snap.state);
                    ev.put("package_name", snap.packageName);
                    ev.put("task_id", snap.taskId);
                    ev.put("user_id", snap.userId);
                    sink.onControlEvent(ev);
                } catch (Exception ignored) {
                }
            }
        }
        return anyChanged;
    }

    private void pollSecureWindowCoverage() {
        EventSink sink = this.eventSink;
        if (sink == null) return;
        boolean needsUnprotectedCheck = false;
        for (ActiveStream s : activeStreams.values()) {
            if (s.displayId >= 0 && !(s.isVirtual && s.capturesSecureOutput)) {
                needsUnprotectedCheck = true;
                break;
            }
        }
        if (!needsUnprotectedCheck) return;

        Map<Integer, List<Rect>> secureRectsByDisplay = dumpVisibleSecureWindowsInProcess();
        if (secureRectsByDisplay == null) return;

        for (ActiveStream s : activeStreams.values()) {
            if (s.displayId < 0) continue;
            if (s.isVirtual && s.capturesSecureOutput) {
                continue;
            }
            List<Rect> rects = secureRectsByDisplay.get(s.displayId);
            int dispW = Math.max(1, s.srcWidth);
            int dispH = Math.max(1, s.srcHeight);
            boolean isSecure = rects != null && !rects.isEmpty()
                    && computeUnionCoverageRatio(rects, dispW, dispH) >= 0.70d;
            if (s.lastSecureCovered == null || s.lastSecureCovered.booleanValue() != isSecure) {
                s.lastSecureCovered = Boolean.valueOf(isSecure);
                try {
                    JSONObject ev = new JSONObject();
                    ev.put("type", "secure_window_changed");
                    ev.put("display_id", s.displayId);
                    ev.put("is_secure", isSecure);
                    sink.onControlEvent(ev);
                } catch (Exception ignored) {
                }
            }
        }
    }

    private static Map<Integer, List<Rect>> dumpVisibleSecureWindowsInProcess() {
        try {
            Class<?> smCls = Class.forName("android.os.ServiceManager");
            final IBinder wmBinder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "window");
            if (wmBinder == null) return null;

            ParcelFileDescriptor[] pipe = ParcelFileDescriptor.createPipe();
            final ParcelFileDescriptor readSide = pipe[0];
            final ParcelFileDescriptor writeSide = pipe[1];

            Thread writerThread = new Thread(() -> {
                try {
                    wmBinder.dump(writeSide.getFileDescriptor(), new String[]{"visible-apps"});
                } catch (Throwable ignored) {
                } finally {
                    try { writeSide.close(); } catch (Throwable ignored) {}
                }
            }, "OpenMeld-WmDump");
            writerThread.setDaemon(true);
            writerThread.start();

            Map<Integer, List<Rect>> result = new HashMap<>();
            try (BufferedReader br = new BufferedReader(
                    new InputStreamReader(new ParcelFileDescriptor.AutoCloseInputStream(readSide), StandardCharsets.UTF_8))) {
                int curDisplay = 0;
                boolean curSecure = false;
                boolean curVisible = true;
                Rect curFrame = null;
                String line;
                while ((line = br.readLine()) != null) {
                    String t = line.trim();
                    if (t.startsWith("Window #")) {
                        if (curSecure && curVisible && curFrame != null && !curFrame.isEmpty()) {
                            List<Rect> list = result.get(curDisplay);
                            if (list == null) {
                                list = new ArrayList<>();
                                result.put(curDisplay, list);
                            }
                            list.add(curFrame);
                        }
                        curDisplay = 0;
                        curSecure = false;
                        curVisible = true;
                        curFrame = null;
                    } else {
                        int dIdx = t.indexOf("mDisplayId=");
                        if (dIdx >= 0) {
                            curDisplay = parseLeadingInt(t, dIdx + 11, 0);
                        }
                        if (t.contains("FLAG_SECURE") || (t.contains("fl=") && hasHexFlag(t, "fl=", 0x2000))) {
                            curSecure = true;
                        }
                        if (t.contains("mViewVisibility=0x4") || t.contains("mViewVisibility=0x8") || t.contains("isOnScreen=false")) {
                            curVisible = false;
                        }
                        int fIdx = t.indexOf("frame=[");
                        if (fIdx < 0) fIdx = t.indexOf("mFrame=[");
                        if (fIdx >= 0) {
                            Rect parsed = parseBracketRect(t.substring(t.indexOf('[', fIdx)));
                            if (parsed != null) {
                                curFrame = parsed;
                            }
                        }
                    }
                }
                if (curSecure && curVisible && curFrame != null && !curFrame.isEmpty()) {
                    List<Rect> list = result.get(curDisplay);
                    if (list == null) {
                        list = new ArrayList<>();
                        result.put(curDisplay, list);
                    }
                    list.add(curFrame);
                }
            }
            return result;
        } catch (Throwable ignored) {
            return null;
        }
    }

    private static double computeUnionCoverageRatio(List<Rect> rawRects, int displayW, int displayH) {
        Rect bounds = new Rect(0, 0, displayW, displayH);
        List<Rect> clipped = new ArrayList<>(rawRects.size());
        for (Rect r : rawRects) {
            Rect c = new Rect(r);
            if (c.intersect(bounds) && !c.isEmpty()) {
                clipped.add(c);
            }
        }
        if (clipped.isEmpty()) return 0.0d;
        double totalArea = Math.max(1.0d, (double) displayW * (double) displayH);
        if (clipped.size() == 1) {
            Rect only = clipped.get(0);
            return ((double) only.width() * (double) only.height()) / totalArea;
        }
        int n = clipped.size();
        int[] ys = new int[n * 2];
        for (int i = 0; i < n; i++) {
            ys[i * 2] = clipped.get(i).top;
            ys[i * 2 + 1] = clipped.get(i).bottom;
        }
        Arrays.sort(ys);
        int[] xs = new int[n * 2];
        long unionArea = 0L;
        for (int i = 1; i < ys.length; i++) {
            int y0 = ys[i - 1];
            int y1 = ys[i];
            int dy = y1 - y0;
            if (dy <= 0) continue;
            int xCount = 0;
            for (int j = 0; j < n; j++) {
                Rect r = clipped.get(j);
                if (r.top < y1 && r.bottom > y0) {
                    xs[xCount++] = r.left;
                    xs[xCount++] = r.right;
                }
            }
            if (xCount == 0) continue;
            long[][] intervals = new long[xCount / 2][2];
            for (int k = 0; k < xCount; k += 2) {
                intervals[k / 2][0] = xs[k];
                intervals[k / 2][1] = xs[k + 1];
            }
            Arrays.sort(intervals, (a, b) -> Long.compare(a[0], b[0]));
            long curL = intervals[0][0];
            long curR = intervals[0][1];
            long coveredX = 0L;
            for (int k = 1; k < intervals.length; k++) {
                if (intervals[k][0] <= curR) {
                    curR = Math.max(curR, intervals[k][1]);
                } else {
                    coveredX += (curR - curL);
                    curL = intervals[k][0];
                    curR = intervals[k][1];
                }
            }
            coveredX += (curR - curL);
            unionArea += coveredX * dy;
        }
        return (double) unionArea / totalArea;
    }

    private static int parseLeadingInt(String s, int start, int fallback) {
        int end = start;
        while (end < s.length() && (Character.isDigit(s.charAt(end)) || (end == start && s.charAt(end) == '-'))) {
            end++;
        }
        if (end == start) return fallback;
        try {
            return Integer.parseInt(s.substring(start, end));
        } catch (NumberFormatException e) {
            return fallback;
        }
    }

    private static boolean hasHexFlag(String line, String prefix, int bit) {
        int idx = line.indexOf(prefix);
        if (idx < 0) return false;
        int start = idx + prefix.length();
        if (line.startsWith("0x", start) || line.startsWith("0X", start)) {
            start += 2;
        }
        int end = start;
        while (end < line.length() && Character.digit(line.charAt(end), 16) >= 0) {
            end++;
        }
        if (end == start) return false;
        try {
            long flags = Long.parseUnsignedLong(line.substring(start, end), 16);
            return (flags & bit) != 0;
        } catch (NumberFormatException e) {
            return false;
        }
    }

    private static Rect parseBracketRect(String s) {
        try {
            int c1 = s.indexOf(',');
            int b1 = s.indexOf(']', c1);
            int o2 = s.indexOf('[', b1);
            int c2 = s.indexOf(',', o2);
            int b2 = s.indexOf(']', c2);
            if (c1 < 0 || b1 < 0 || o2 < 0 || c2 < 0 || b2 < 0) return null;
            int l = Integer.parseInt(s.substring(1, c1).trim());
            int t = Integer.parseInt(s.substring(c1 + 1, b1).trim());
            int r = Integer.parseInt(s.substring(o2 + 1, c2).trim());
            int b = Integer.parseInt(s.substring(c2 + 1, b2).trim());
            return new Rect(l, t, r, b);
        } catch (Throwable ignored) {
            return null;
        }
    }

    private static Field findField(Class<?> cls, String name) {
        Class<?> cur = cls;
        while (cur != null && cur != Object.class) {
            try {
                Field f = cur.getDeclaredField(name);
                f.setAccessible(true);
                return f;
            } catch (NoSuchFieldException ignored) {
                cur = cur.getSuperclass();
            }
        }
        return null;
    }

    private static final class TaskSnapshot {
        final String state;
        final String packageName;
        final int taskId;
        final int userId;

        TaskSnapshot(String state, String packageName, int taskId, int userId) {
            this.state = state;
            this.packageName = packageName;
            this.taskId = taskId;
            this.userId = Math.max(0, userId);
        }
    }

    private static final class SentFrameEntry {
        final long cumulativeEndBytes;
        final int sizeBytes;
        final long sentElapsedNs;

        SentFrameEntry(long cumulativeEndBytes, int sizeBytes, long sentElapsedNs) {
            this.cumulativeEndBytes = cumulativeEndBytes;
            this.sizeBytes = sizeBytes;
            this.sentElapsedNs = sentElapsedNs;
        }
    }

    /**
     * Android 16+ (`SDK_INT >= 36`) `VirtualDeviceManager` Companion App-Streaming VirtualDevice bridge.
     * Invokes 100% of API 34-36 hidden/system classes via reflection so compilation against
     * standard `android-34/android.jar` succeeds with zero compile-time dependencies!
     */
    private static final class FusionVirtualDeviceBridge implements AutoCloseable {
        private static final Pattern ASSOC_ID_PATTERN = Pattern.compile("mId=(\\d+)");
        private static final String PROFILE_APP_STREAMING = "android.app.role.COMPANION_DEVICE_APP_STREAMING";
        private static final String SELF_MANAGED_MAC = "FA:CE:FE:ED:F0:18";

        final Object virtualDevice;
        final Method createVirtualDisplayMethod;
        final Method setDisplayUiModeMethod;
        final Method closeMethod;
        final int virtualDeviceId;
        final boolean imeBound;

        private FusionVirtualDeviceBridge(
                Object virtualDevice,
                Method createVirtualDisplayMethod,
                Method setDisplayUiModeMethod,
                Method closeMethod,
                int virtualDeviceId,
                boolean imeBound) {
            this.virtualDevice = virtualDevice;
            this.createVirtualDisplayMethod = createVirtualDisplayMethod;
            this.setDisplayUiModeMethod = setDisplayUiModeMethod;
            this.closeMethod = closeMethod;
            this.virtualDeviceId = virtualDeviceId;
            this.imeBound = imeBound;
        }

        static FusionVirtualDeviceBridge tryCreate(Context shellCtx) {
            if (shellCtx == null || Build.VERSION.SDK_INT < 36) {
                return null;
            }
            String vdmProp = ShellAttributionContext.getSystemProperty("debug.openmeld.fusion.vdm");
            if (!vdmProp.isEmpty()) {
                String lower = vdmProp.toLowerCase(Locale.US);
                if ("0".equals(lower) || "false".equals(lower) || "off".equals(lower)) {
                    return null;
                }
            }
            try {
                Class<?> vdmCls = Class.forName("android.companion.virtual.VirtualDeviceManager");
                Object rawVdm = shellCtx.getSystemService(vdmCls);
                if (rawVdm == null) {
                    return null;
                }
                Object contextualVdm = rawVdm;
                try {
                    Field serviceField = vdmCls.getDeclaredField("mService");
                    serviceField.setAccessible(true);
                    Object iService = serviceField.get(rawVdm);
                    contextualVdm = vdmCls.getConstructor(serviceField.getType(), Context.class)
                            .newInstance(iService, shellCtx);
                } catch (Throwable ignored) {
                }

                int associationId = ensureShellAppStreamingAssociation();
                if (associationId < 0) {
                    System.err.println("[OpenMeld] Fusion VDM bridge: no CDM APP_STREAMING association available, falling back");
                    return null;
                }

                BuiltParams built = buildVirtualDeviceParams(shellCtx);
                Class<?> paramsCls = Class.forName("android.companion.virtual.VirtualDeviceParams");
                Object vd = vdmCls.getMethod("createVirtualDevice", int.class, paramsCls)
                        .invoke(contextualVdm, Integer.valueOf(associationId), built.params);
                if (vd == null) {
                    return null;
                }

                Class<?> vdCls = vd.getClass();
                Class<?> vcCls = Class.forName("android.hardware.display.VirtualDisplayConfig");
                Method createDisp = vdCls.getMethod(
                        "createVirtualDisplay", vcCls, Executor.class, VirtualDisplay.Callback.class);
                Method closeM = vdCls.getMethod("close");

                Method uiModeM = null;
                try {
                    uiModeM = vdCls.getMethod("setDisplayUiMode", int.class, int.class);
                } catch (NoSuchMethodException e1) {
                    try {
                        uiModeM = vdCls.getDeclaredMethod("setDisplayUiMode", int.class, int.class);
                        uiModeM.setAccessible(true);
                    } catch (NoSuchMethodException ignored) {
                    }
                }

                int devId = 0;
                try {
                    Object idObj = vdCls.getMethod("getDeviceId").invoke(vd);
                    if (idObj instanceof Integer) {
                        devId = Math.max(0, ((Integer) idObj).intValue());
                    }
                } catch (Throwable ignored) {
                }

                System.err.println("[OpenMeld] Fusion VDM bridge created (assoc=" + associationId
                        + ", vdmId=" + devId + ", imeBound=" + built.imeBound + ")");
                return new FusionVirtualDeviceBridge(vd, createDisp, uiModeM, closeM, devId, built.imeBound);
            } catch (Throwable t) {
                Throwable cause = (t instanceof InvocationTargetException && t.getCause() != null) ? t.getCause() : t;
                System.err.println("[OpenMeld] Fusion VDM bridge unavailable, using direct VirtualDisplayConfig fallback: " + cause);
                return null;
            }
        }

        VirtualDisplay createVirtualDisplay(
                String name,
                String uniqueId,
                int width,
                int height,
                int dpi,
                int baseFlags,
                Surface surface) throws Exception {
            int strippedFlags = baseFlags & ~VDM_STRIPPED_FLAGS_MASK;
            Class<?> builderCls = Class.forName("android.hardware.display.VirtualDisplayConfig$Builder");
            Constructor<?> ctor = builderCls.getConstructor(String.class, int.class, int.class, int.class);
            Object builder = ctor.newInstance(name, width, height, dpi);
            builderCls.getMethod("setFlags", int.class).invoke(builder, strippedFlags);
            builderCls.getMethod("setSurface", Surface.class).invoke(builder, surface);
            if (uniqueId != null && !uniqueId.isEmpty()) {
                try {
                    builderCls.getMethod("setUniqueId", String.class).invoke(builder, uniqueId);
                } catch (NoSuchMethodException ignored) {
                }
            }
            try {
                builderCls.getMethod("setHomeSupported", boolean.class).invoke(builder, Boolean.TRUE);
            } catch (NoSuchMethodException ignored) {
            }
            try {
                builderCls.getMethod("setIgnoreActivitySizeRestrictions", boolean.class).invoke(builder, Boolean.TRUE);
            } catch (NoSuchMethodException ignored) {
            }
            Object config = builderCls.getMethod("build").invoke(builder);
            return (VirtualDisplay) createVirtualDisplayMethod.invoke(virtualDevice, config, null, null);
        }

        void setDisplayNightMode(int displayId, boolean darkMode) {
            if (setDisplayUiModeMethod == null || displayId <= 0) return;
            int uiMode = darkMode ? Configuration.UI_MODE_NIGHT_YES : Configuration.UI_MODE_NIGHT_NO;
            try {
                setDisplayUiModeMethod.invoke(virtualDevice, Integer.valueOf(displayId), Integer.valueOf(uiMode));
            } catch (Throwable ignored) {
            }
        }

        private final AtomicBoolean closed = new AtomicBoolean(false);

        @Override
        public void close() {
            if (closed.compareAndSet(false, true)) {
                try {
                    closeMethod.invoke(virtualDevice);
                } catch (Throwable ignored) {
                }
            }
        }

        private static final class BuiltParams {
            final Object params;
            final boolean imeBound;

            BuiltParams(Object params, boolean imeBound) {
                this.params = params;
                this.imeBound = imeBound;
            }
        }

        private static BuiltParams buildVirtualDeviceParams(Context shellCtx) throws Exception {
            Class<?> paramsCls = Class.forName("android.companion.virtual.VirtualDeviceParams");
            Class<?> builderCls = Class.forName("android.companion.virtual.VirtualDeviceParams$Builder");
            Object builder = builderCls.getConstructor().newInstance();

            Object b1 = builderCls.getMethod("setName", String.class).invoke(builder, "OpenMeld");
            if (b1 != null) builder = b1;
            // LOCK_STATE_ALWAYS_UNLOCKED = 1
            Object b2 = builderCls.getMethod("setLockState", int.class).invoke(builder, Integer.valueOf(1));
            if (b2 != null) builder = b2;

            builder = trySetCustomPolicy(paramsCls, builderCls, builder, "POLICY_TYPE_CLIPBOARD");
            builder = trySetCustomPolicy(paramsCls, builderCls, builder, "POLICY_TYPE_CAMERA");
            builder = trySetCustomPolicy(paramsCls, builderCls, builder, "POLICY_TYPE_AUDIO");

            // Bind lightweight dark secondary home so closing a Fusion app never triggers Samsung DeX
            try {
                ComponentName homeCn = new ComponentName(
                        ShellAttributionContext.HELPER_PACKAGE,
                        ShellAttributionContext.HELPER_PACKAGE + ".FusionSecondaryHomeActivity");
                Object bh = builderCls.getMethod("setHomeComponent", ComponentName.class).invoke(builder, homeCn);
                if (bh != null) builder = bh;
            } catch (Throwable ignored) {
            }

            // Bind MeldInputMethodService exclusively to this VirtualDevice (`imeBound = true`)
            boolean imeBound = false;
            try {
                ComponentName imeCn = new ComponentName(
                        ShellAttributionContext.HELPER_PACKAGE,
                        ShellAttributionContext.HELPER_PACKAGE + ".MeldInputMethodService");
                Object bi = builderCls.getMethod("setInputMethodComponent", ComponentName.class).invoke(builder, imeCn);
                if (bi != null) {
                    builder = bi;
                    imeBound = true;
                }
            } catch (Throwable ignored) {
            }

            try {
                Set<UserHandle> set = new HashSet<>();
                for (FileAndPackageEngine.UserProfileInfo p : FileAndPackageEngine.discoverUserProfiles(shellCtx)) {
                    if (p != null && p.userHandle != null) {
                        set.add(p.userHandle);
                    }
                }
                if (!set.isEmpty()) {
                    Object bu = builderCls.getMethod("setUsersWithMatchingAccounts", Set.class).invoke(builder, set);
                    if (bu != null) builder = bu;
                }
            } catch (Throwable ignored) {
            }

            Object built = builderCls.getMethod("build").invoke(builder);
            return new BuiltParams(built, imeBound);
        }

        private static Object trySetCustomPolicy(Class<?> paramsCls, Class<?> builderCls, Object builder, String fieldName) {
            try {
                int policyType = readStaticIntField(paramsCls, fieldName);
                int customVal = readStaticIntField(paramsCls, "DEVICE_POLICY_CUSTOM");
                Object next = builderCls.getMethod("setDevicePolicy", int.class, int.class)
                        .invoke(builder, Integer.valueOf(policyType), Integer.valueOf(customVal));
                return next != null ? next : builder;
            } catch (Throwable ignored) {
                return builder;
            }
        }

        private static int readStaticIntField(Class<?> cls, String name) throws Exception {
            try {
                return cls.getField(name).getInt(null);
            } catch (NoSuchFieldException e) {
                Field f = cls.getDeclaredField(name);
                f.setAccessible(true);
                return f.getInt(null);
            }
        }

        private static int ensureShellAppStreamingAssociation() {
            int userId = Math.max(0, Process.myUid() / 100000);
            String pkg = ShellAttributionContext.SHELL_PACKAGE;
            int existing = queryAppStreamingAssociationId(userId, pkg);
            if (existing >= 0) {
                return existing;
            }

            WireProtocol.execShellCapture(
                    "cmd companiondevice associate " + userId + " '" + pkg + "'"
                            + " --mac-address '" + SELF_MANAGED_MAC + "'"
                            + " --profile '" + PROFILE_APP_STREAMING + "'"
                            + " --display-name 'OpenMeld'"
                            + " --self-managed true");
            int created = queryAppStreamingAssociationId(userId, pkg);
            if (created >= 0) {
                return created;
            }

            cleanupConflictingAssociation(userId, pkg);
            WireProtocol.execShellCapture(
                    "cmd companiondevice associate " + userId + " '" + pkg + "' '"
                            + SELF_MANAGED_MAC + "' '" + PROFILE_APP_STREAMING + "' true");
            int legacyCreated = queryAppStreamingAssociationId(userId, pkg);
            if (legacyCreated >= 0) {
                return legacyCreated;
            }
            cleanupConflictingAssociation(userId, pkg);
            return -1;
        }

        private static int queryAppStreamingAssociationId(int userId, String pkg) {
            int id = parseAssociationId(WireProtocol.execShellCapture("cmd companiondevice list " + userId), pkg);
            if (id >= 0) return id;
            return parseAssociationId(WireProtocol.execShellCapture("dumpsys companiondevice"), pkg);
        }

        private static int parseAssociationId(String dump, String pkg) {
            if (dump == null || dump.isEmpty()) return -1;
            for (String line : dump.split("\\r?\\n")) {
                if (line.startsWith("Last Removed Association")) {
                    break;
                }
                if (matchesField(line, "mPackageName", pkg)
                        && matchesField(line, "mDeviceProfile", PROFILE_APP_STREAMING)
                        && !line.contains("mRevoked=true")) {
                    Matcher m = ASSOC_ID_PATTERN.matcher(line);
                    if (m.find()) {
                        try {
                            return Integer.parseInt(m.group(1));
                        } catch (NumberFormatException ignored) {
                        }
                    }
                }
            }
            return -1;
        }

        private static void cleanupConflictingAssociation(int userId, String pkg) {
            String dump = WireProtocol.execShellCapture("cmd companiondevice list " + userId);
            if (dump == null || !dump.contains("mPackageName")) {
                dump = WireProtocol.execShellCapture("dumpsys companiondevice");
            }
            if (dump == null || dump.isEmpty()) return;
            for (String line : dump.split("\\r?\\n")) {
                if (line.startsWith("Last Removed Association")) return;
                if (matchesField(line, "mPackageName", pkg)
                        && !matchesField(line, "mDeviceProfile", PROFILE_APP_STREAMING)
                        && !line.contains("mRevoked=true")
                        && (matchesField(line, "mDeviceMacAddress", SELF_MANAGED_MAC)
                                || matchesField(line, "mMacAddress", SELF_MANAGED_MAC))) {
                    Matcher m = ASSOC_ID_PATTERN.matcher(line);
                    if (m.find()) {
                        String id = m.group(1);
                        WireProtocol.execShellCapture(
                                "cmd companiondevice disassociate " + userId + " '" + pkg + "' --id " + id
                                        + " >/dev/null 2>&1 || true");
                    }
                }
            }
        }

        private static boolean matchesField(String line, String key, String val) {
            return line.contains(key + "='" + val + "'") || line.contains(key + "=" + val);
        }
    }

    private static final class ActiveStream {
        volatile int displayId;
        final String packageName;
        final int userId;
        volatile int srcWidth;
        volatile int srcHeight;
        volatile int width;
        volatile int height;
        volatile int dpi;
        final int maxBitrate;
        final int minBitrate;
        int currentBitrate;
        int maxFps;
        final boolean isVirtual;
        volatile boolean pinsDensity;
        final Handler insetHandler;
        final String uniqueToken = UUID.randomUUID().toString().substring(0, 8);
        final long createdAtUptimeMs = SystemClock.uptimeMillis();

        boolean capturesSecureOutput = false;
        boolean vdmImeBound = false;
        FusionVirtualDeviceBridge vdmHandle = null;
        String lastTaskSignature = "";
        volatile String lastTaskState = "";
        Boolean lastSecureCovered = null;

        // Task-escape pinning & debounced exit detection state
        volatile boolean closing = false;
        volatile boolean handedOffToPhysicalDisplay = false;
        volatile int lastKnownTaskId = -1;
        volatile long lastAppVisibleUptimeMs = 0L;
        volatile long lastResizeUptimeMs = 0L;
        volatile long emptyCandidateSinceUptimeMs = 0L;
        volatile int recentReparentCount = 0;
        volatile long lastTaskReparentUptimeMs = 0L;

        // Forwarded top titlebar inset state (`X0.W1` 24 x 250ms retry; insetTaskToken confined to single insetHandler thread)
        final Binder insetsOwnerBinder = new Binder();
        Object insetTaskToken = null;
        volatile int forwardedTopInsetPx = 0;
        volatile boolean pendingInsetRetry = false;
        final AtomicInteger insetRequestGeneration = new AtomicInteger(0);

        // Async MediaCodec & FrameAck congestion control state (codecLock is a pure leaf lock)
        private final Object codecLock = new Object();
        private final AtomicBoolean running = new AtomicBoolean(false);
        private volatile MediaCodec encoder;
        private Surface encoderSurface;
        private volatile int activeTierIndex = 0;
        private HandlerThread callbackThread;
        private Handler callbackHandler;
        private VirtualDisplay virtualDisplay;
        private IBinder surfaceControlDisplay;

        private final Object rateLock = new Object();
        private final ArrayDeque<SentFrameEntry> inFlightFrames = new ArrayDeque<>();
        private long totalSentBytes = 0L;
        private long totalAckedBytes = 0L;
        private boolean droppingInputFrames = false;
        private long dropStartedElapsedNs = 0L;
        private long lastBitrateAdjustNs = 0L;
        private long healthySinceNs = 0L;

        ActiveStream(
                int displayId,
                String packageName,
                int userId,
                int srcWidth,
                int srcHeight,
                int width,
                int height,
                int dpi,
                int bitrate,
                int maxFps,
                boolean isVirtual,
                boolean pinsDensity,
                Handler insetHandler) {
            this.displayId = displayId;
            this.packageName = packageName;
            this.userId = Math.max(0, userId);
            this.srcWidth = srcWidth;
            this.srcHeight = srcHeight;
            this.width = width;
            this.height = height;
            this.dpi = dpi;
            this.maxBitrate = Math.max(1_000_000, bitrate);
            this.minBitrate = Math.max(500_000, this.maxBitrate / 4);
            this.currentBitrate = this.maxBitrate;
            this.maxFps = maxFps;
            this.isVirtual = isVirtual;
            this.pinsDensity = pinsDensity;
            this.insetHandler = insetHandler;
        }

        private static int[] scaleDownToCapEven(int w, int h, int maxCap) {
            int maxDim = Math.max(w, h);
            if (maxCap <= 0 || maxDim <= maxCap) {
                return new int[]{alignEven2(w), alignEven2(h)};
            }
            float s = (float) maxCap / (float) maxDim;
            return new int[]{alignEven2(Math.round(w * s)), alignEven2(Math.round(h * s))};
        }

        /**
         * Applies Constrained Baseline / Baseline profile WITHOUT inflating `KEY_LEVEL` to `AVCLevel42`
         * so multi-window hardware VPU macroblock/s quotas are sized strictly to `(encW, encH, encFps)`
         * (`MirrorServerMain.B()` multi-display compatibility).
         */
        private static void applyZeroReorderAvcProfileIfSupported(MediaCodec codec, MediaFormat fmt) {
            try {
                MediaCodecInfo.CodecCapabilities caps =
                        codec.getCodecInfo().getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_AVC);
                if (caps == null || caps.profileLevels == null || caps.profileLevels.length == 0) {
                    return;
                }
                boolean hasConstrained = false;
                boolean hasBaseline = false;
                for (MediaCodecInfo.CodecProfileLevel pl : caps.profileLevels) {
                    if (pl == null) continue;
                    if (pl.profile == MediaCodecInfo.CodecProfileLevel.AVCProfileConstrainedBaseline) {
                        hasConstrained = true;
                    } else if (pl.profile == MediaCodecInfo.CodecProfileLevel.AVCProfileBaseline) {
                        hasBaseline = true;
                    }
                }
                if (hasConstrained) {
                    fmt.setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.AVCProfileConstrainedBaseline);
                } else if (hasBaseline) {
                    fmt.setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.AVCProfileBaseline);
                }
            } catch (Throwable ignored) {
            }
        }

        private static byte[] extractAnnexBConfigFromFormat(MediaFormat format) {
            if (format == null) return null;
            try {
                ByteBuffer csd0 = format.getByteBuffer("csd-0");
                ByteBuffer csd1 = format.getByteBuffer("csd-1");
                if (csd0 == null || !csd0.hasRemaining()) return null;
                ByteBuffer sps = csd0.duplicate();
                ByteBuffer pps = (csd1 != null && csd1.hasRemaining()) ? csd1.duplicate() : null;
                int total = sps.remaining() + (pps != null ? pps.remaining() : 0);
                byte[] combined = new byte[total];
                int pos = sps.remaining();
                sps.get(combined, 0, pos);
                if (pps != null) {
                    pps.get(combined, pos, pps.remaining());
                }
                return combined;
            } catch (Throwable ignored) {
                return null;
            }
        }

        private Surface tryStartSingleEncoderAttempt(
                final WireProtocol.Writer writer,
                final int tierIndex,
                final int encW,
                final int encH,
                final int encFps,
                final int encBitrate,
                final boolean enableLowLatencyKey,
                final boolean enforceBaselineProfile,
                final String explicitCodecName,
                final VirtualDisplay attachBeforeStartVd,
                final Surface fallbackSurfaceOnFail) throws Exception {
            final boolean isExplicitSoftwareCodec = (explicitCodecName != null && !explicitCodecName.isEmpty());
            final MediaCodec codec = isExplicitSoftwareCodec
                    ? MediaCodec.createByCodecName(explicitCodecName)
                    : MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC);

            MediaFormat fmt = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, encW, encH);
            fmt.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
            fmt.setInteger(MediaFormat.KEY_BIT_RATE, encBitrate);
            fmt.setInteger(MediaFormat.KEY_FRAME_RATE, encFps);
            fmt.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 10);
            // 100ms single settle repeat: flushes final settled UI frame without 25ms repeat churn
            // now that Windows MFT runs at 0-frame DPB reorder lag.
            fmt.setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000L);
            if (!isExplicitSoftwareCodec) {
                fmt.setFloat("max-fps-to-encoder", (float) encFps);
                // Enforce ZERO B-frames & realtime priority across hardware tiers (`MirrorServerMain.B()` parity),
                // WITHOUT setting inflated KEY_LEVEL / KEY_OPERATING_RATE / vendor single-session VPU locks!
                fmt.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0);
                fmt.setInteger(MediaFormat.KEY_PRIORITY, 0);
                fmt.setInteger("prepend-sps-pps-to-idr-frames", 1);
            }

            if (enforceBaselineProfile && !isExplicitSoftwareCodec) {
                applyZeroReorderAvcProfileIfSupported(codec, fmt);
            }
            if (enableLowLatencyKey && !isExplicitSoftwareCodec && Build.VERSION.SDK_INT >= 30) {
                fmt.setInteger(MediaFormat.KEY_LOW_LATENCY, 1);
            }

            Surface surf = null;
            try {
                codec.setCallback(new MediaCodec.Callback() {
                    private byte[] scratch = new byte[512 * 1024];
                    private byte[] pendingFormatCsd = null;
                    private boolean emittedCodecConfig = false;

                    @Override
                    public void onInputBufferAvailable(MediaCodec mc, int index) {}

                    @Override
                    public void onOutputBufferAvailable(MediaCodec mc, int outIdx, MediaCodec.BufferInfo info) {
                        if (!running.get() || mc != encoder) {
                            try { mc.releaseOutputBuffer(outIdx, false); } catch (Throwable ignored) {}
                            return;
                        }
                        try {
                            if (info.size > 0) {
                                ByteBuffer ob = mc.getOutputBuffer(outIdx);
                                if (ob != null) {
                                    ob.position(info.offset);
                                    ob.limit(info.offset + info.size);
                                    if (info.size > scratch.length) {
                                        scratch = new byte[info.size];
                                    }
                                    ob.get(scratch, 0, info.size);
                                    byte flags = 0;
                                    boolean isKey = (info.flags & MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0;
                                    boolean isConfig = (info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0;
                                    if (isKey) flags |= 0x01;
                                    if (isConfig) {
                                        flags |= 0x02;
                                        emittedCodecConfig = true;
                                    } else if (!emittedCodecConfig) {
                                        byte[] csd = (pendingFormatCsd != null)
                                                ? pendingFormatCsd
                                                : extractAnnexBConfigFromFormat(mc.getOutputFormat());
                                        if (csd != null && csd.length > 0) {
                                            writer.sendVideoFrame(
                                                    displayId, info.presentationTimeUs, (byte) 0x02,
                                                    encW, encH, csd, 0, csd.length);
                                        }
                                        emittedCodecConfig = true;
                                    }
                                    writer.sendVideoFrame(
                                            displayId, info.presentationTimeUs, flags,
                                            encW, encH, scratch, 0, info.size);
                                    if (!isConfig) {
                                        recordFrameSent(info.size);
                                    }
                                }
                            }
                        } catch (Throwable ignored) {
                        } finally {
                            try { mc.releaseOutputBuffer(outIdx, false); } catch (Throwable ignored) {}
                        }
                    }

                    @Override
                    public void onError(MediaCodec mc, MediaCodec.CodecException e) {
                        if (!running.get() || mc != encoder) {
                            return;
                        }
                        System.err.println("[OpenMeld] Async MediaCodec onError on display " + displayId
                                + " tier " + tierIndex + " (" + e + ") -> hot-falling back to tier " + (tierIndex + 1));
                        Handler h = callbackHandler;
                        if (h != null) {
                            h.post(() -> recoverFromAsyncEncoderError(writer, mc, tierIndex + 1));
                        }
                    }

                    @Override
                    public void onOutputFormatChanged(MediaCodec mc, MediaFormat format) {
                        pendingFormatCsd = extractAnnexBConfigFromFormat(format);
                    }
                }, callbackHandler);

                codec.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
                surf = codec.createInputSurface();
                if (attachBeforeStartVd != null) {
                    attachBeforeStartVd.setSurface(surf);
                }
                encoder = codec;
                encoderSurface = surf;
                activeTierIndex = tierIndex;
                running.set(true);
                codec.start();
                return surf;
            } catch (Throwable err) {
                running.set(false);
                if (encoder == codec) encoder = null;
                if (encoderSurface == surf) encoderSurface = null;
                if (attachBeforeStartVd != null && surf != null) {
                    try { attachBeforeStartVd.setSurface(fallbackSurfaceOnFail); } catch (Throwable ignored) {}
                }
                if (surf != null) {
                    try { surf.release(); } catch (Throwable ignored) {}
                }
                try { codec.release(); } catch (Throwable ignored) {}
                if (err instanceof Exception) {
                    throw (Exception) err;
                }
                throw new RuntimeException(err);
            }
        }

        private void recoverFromAsyncEncoderError(
                final WireProtocol.Writer writer,
                final MediaCodec failedCodec,
                final int nextTierIndex) {
            synchronized (codecLock) {
                if (encoder != failedCodec) {
                    return;
                }
                final Surface oldSurface = this.encoderSurface;
                this.running.set(false);
                this.encoder = null;
                this.encoderSurface = null;
                try { failedCodec.stop(); } catch (Throwable ignored) {}
                try { failedCodec.reset(); } catch (Throwable ignored) {}
                try { failedCodec.release(); } catch (Throwable ignored) {}

                Surface newSurface = null;
                try {
                    newSurface = configureAndStartAsyncEncoderFromTier(writer, nextTierIndex, virtualDisplay, oldSurface);
                    if (virtualDisplay != null) {
                        if (isVirtual) {
                            try { virtualDisplay.resize(this.width, this.height, this.dpi); } catch (Throwable ignored) {}
                        }
                    } else if (surfaceControlDisplay != null) {
                        updateSurfaceControlMirrorSurface(surfaceControlDisplay, newSurface, srcWidth, srcHeight, width, height);
                    }
                    requestSyncFrame();
                } catch (Throwable fallbackErr) {
                    releaseEncoderWithoutStoppingCallbackThread();
                    Log.e(LOG_TAG, "Async encoder hot-fallback failed on display " + displayId, fallbackErr);
                    System.err.println("[OpenMeld] Async encoder hot-fallback failed on display " + displayId + ": " + fallbackErr);
                } finally {
                    if (oldSurface != null && oldSurface != newSurface) {
                        try { oldSurface.release(); } catch (Throwable ignored) {}
                    }
                }
            }
        }

        private static void updateSurfaceControlMirrorSurface(IBinder token, Surface surface, int srcW, int srcH, int dstW, int dstH) {
            if (token == null || surface == null) return;
            try {
                Class<?> sc = Class.forName("android.view.SurfaceControl");
                sc.getMethod("openTransaction").invoke(null);
                try {
                    sc.getMethod("setDisplaySurface", IBinder.class, Surface.class).invoke(null, token, surface);
                    sc.getMethod("setDisplayProjection", IBinder.class, int.class, Rect.class, Rect.class)
                            .invoke(null, token, 0, new Rect(0, 0, srcW, srcH), new Rect(0, 0, dstW, dstH));
                } finally {
                    sc.getMethod("closeTransaction").invoke(null);
                }
            } catch (Throwable ignored) {
            }
        }

        private Surface configureAndStartAsyncEncoder(final WireProtocol.Writer writer) throws Exception {
            return configureAndStartAsyncEncoderFromTier(writer, 0, null, null);
        }

        /**
         * Multi-Tier Zero-Latency Hardware/Software MediaCodec H.264 Fallback Ladder:
         * Supports both synchronous `configure()`/`start()` fallback AND asynchronous `Callback.onError`
         * (`CCodec` `NO_MEMORY` `0xfffffff4`) hot-fallback across concurrent multi-display sessions!
         */
        private Surface configureAndStartAsyncEncoderFromTier(
                final WireProtocol.Writer writer,
                final int startTier,
                final VirtualDisplay attachBeforeStartVd,
                final Surface fallbackSurfaceOnFail) throws Exception {
            if (callbackThread == null || !callbackThread.isAlive() || callbackHandler == null) {
                callbackThread = new HandlerThread("OpenMeld-Codec-" + (displayId >= 0 ? displayId : uniqueToken));
                callbackThread.start();
                callbackHandler = new Handler(callbackThread.getLooper());
            }

            final int origW = width;
            final int origH = height;
            final int origDpi = dpi;
            final int[] dim1600 = scaleDownToCapEven(origW, origH, 1600);
            final int[] dim1280 = scaleDownToCapEven(origW, origH, 1280);
            final int[] dim960  = scaleDownToCapEven(origW, origH, 960);

            final int[][] attempts = new int[][]{
                    // {w, h, fps, maxBitrateCap, lowLatencyKey(1/0), baselineProfile(1/0), swCodecIdx(0=hw, 1=c2.android, 2=OMX.google)}
                    {origW, origH, maxFps, currentBitrate, 1, 0, 0},
                    {origW, origH, maxFps, currentBitrate, 0, 0, 0},
                    {origW, origH, 30, Math.min(currentBitrate, 8_000_000), 0, 0, 0},
                    {dim1600[0], dim1600[1], 30, Math.min(currentBitrate, 6_000_000), 0, 0, 0},
                    {dim1280[0], dim1280[1], 30, Math.min(currentBitrate, 5_000_000), 0, 0, 0},
                    {dim960[0], dim960[1], 30, Math.min(currentBitrate, 4_000_000), 0, 0, 0},
                    {dim1280[0], dim1280[1], 30, Math.min(currentBitrate, 3_500_000), 0, 0, 1},
                    {dim960[0], dim960[1], 30, Math.min(currentBitrate, 2_500_000), 0, 0, 1},
                    {dim1280[0], dim1280[1], 30, Math.min(currentBitrate, 3_500_000), 0, 0, 2},
                    {dim960[0], dim960[1], 30, Math.min(currentBitrate, 2_500_000), 0, 0, 2}
            };

            if (startTier >= attempts.length) {
                throw new IllegalStateException("Exhausted all H.264 encoder fallback tiers");
            }

            Exception lastErr = null;
            for (int i = Math.max(0, startTier); i < attempts.length; i++) {
                int candW = attempts[i][0];
                int candH = attempts[i][1];
                int candFps = attempts[i][2];
                int candBitrate = Math.max(1_000_000, attempts[i][3]);
                boolean lowLat = attempts[i][4] != 0;
                boolean baselineProf = attempts[i][5] != 0;
                int swIdx = attempts[i][6];
                String codecName = (swIdx == 1)
                        ? "c2.android.avc.encoder"
                        : ((swIdx == 2) ? "OMX.google.h264.encoder" : null);

                if (i > startTier
                        && candW == attempts[i - 1][0]
                        && candH == attempts[i - 1][1]
                        && candFps == attempts[i - 1][2]
                        && attempts[i][4] == attempts[i - 1][4]
                        && attempts[i][5] == attempts[i - 1][5]
                        && swIdx == attempts[i - 1][6]) {
                    continue;
                }

                try {
                    Surface surf = tryStartSingleEncoderAttempt(
                            writer, i, candW, candH, candFps, candBitrate, lowLat, baselineProf, codecName,
                            attachBeforeStartVd, fallbackSurfaceOnFail);
                    this.width = candW;
                    this.height = candH;
                    this.maxFps = candFps;
                    this.currentBitrate = candBitrate;
                    if (isVirtual && (candW != origW || candH != origH)) {
                        this.srcWidth = candW;
                        this.srcHeight = candH;
                        this.dpi = Math.max(120, Math.round(origDpi * ((float) candW / (float) Math.max(1, origW))));
                        if (this.virtualDisplay != null) {
                            try { this.virtualDisplay.resize(candW, candH, this.dpi); } catch (Throwable ignored) {}
                        }
                    }
                    if (i > 0) {
                        System.err.println("[OpenMeld] Encoder fallback tier " + i + " succeeded: "
                                + candW + "x" + candH + "@" + candFps + "fps ("
                                + (codecName != null ? codecName : "hw-default") + ")");
                    }
                    return surf;
                } catch (Exception e) {
                    lastErr = e;
                }
            }
            releaseEncoderWithoutStoppingCallbackThread();
            throw (lastErr != null) ? lastErr : new IllegalStateException("All H.264 encoder tiers failed");
        }

        private void recordFrameSent(int sizeBytes) {
            boolean shouldDrop = false;
            boolean autoResumeStaleDrop = false;
            long nowNs = SystemClock.elapsedRealtimeNanos();
            synchronized (rateLock) {
                totalSentBytes += sizeBytes;
                inFlightFrames.addLast(new SentFrameEntry(totalSentBytes, sizeBytes, nowNs));
                while (inFlightFrames.size() > 256) {
                    inFlightFrames.removeFirst();
                }
                long unacked = totalSentBytes - totalAckedBytes;
                if (droppingInputFrames && (nowNs - dropStartedElapsedNs >= 500_000_000L)) {
                    // Safety valve: never allow delayed/coalesced FrameAcks to freeze video longer than 500ms
                    droppingInputFrames = false;
                    totalAckedBytes = totalSentBytes;
                    inFlightFrames.clear();
                    autoResumeStaleDrop = true;
                } else if (totalAckedBytes > 0 && unacked > MAX_UNACKED_BYTES && !droppingInputFrames) {
                    droppingInputFrames = true;
                    dropStartedElapsedNs = nowNs;
                    shouldDrop = true;
                }
            }
            if (autoResumeStaleDrop) {
                setCodecIntParameter("drop-input-frames", 0);
                requestSyncFrame();
            } else if (shouldDrop) {
                setCodecIntParameter("drop-input-frames", 1);
            }
        }

        void onFrameAck(long cumulativeBytes) {
            boolean resumeIngestion = false;
            int updatedBitrate = -1;
            long nowNs = SystemClock.elapsedRealtimeNanos();

            synchronized (rateLock) {
                if (cumulativeBytes <= totalAckedBytes) {
                    return;
                }
                totalAckedBytes = Math.min(cumulativeBytes, totalSentBytes);
                long maxRttNs = 0L;
                while (!inFlightFrames.isEmpty() && inFlightFrames.peekFirst().cumulativeEndBytes <= totalAckedBytes) {
                    SentFrameEntry acked = inFlightFrames.removeFirst();
                    maxRttNs = Math.max(maxRttNs, nowNs - acked.sentElapsedNs);
                }
                long unacked = totalSentBytes - totalAckedBytes;
                if (droppingInputFrames && unacked <= (MAX_UNACKED_BYTES / 2)) {
                    droppingInputFrames = false;
                    resumeIngestion = true;
                }

                if (maxRttNs > 120_000_000L) {
                    healthySinceNs = 0L;
                    if (nowNs - lastBitrateAdjustNs >= 250_000_000L) {
                        int next = Math.max(minBitrate, (int) ((currentBitrate * 85L) / 100L));
                        if (next != currentBitrate) {
                            currentBitrate = next;
                            updatedBitrate = next;
                            lastBitrateAdjustNs = nowNs;
                        }
                    }
                } else if (maxRttNs > 0L && maxRttNs < 50_000_000L) {
                    if (healthySinceNs == 0L) {
                        healthySinceNs = nowNs;
                    } else if (nowNs - healthySinceNs >= 5_000_000_000L && currentBitrate < maxBitrate) {
                        int step = Math.max(50_000, (maxBitrate - minBitrate) / 16);
                        int next = Math.min(maxBitrate, currentBitrate + step);
                        if (next != currentBitrate) {
                            currentBitrate = next;
                            updatedBitrate = next;
                            lastBitrateAdjustNs = nowNs;
                        }
                        healthySinceNs = nowNs;
                    }
                }
            }

            if (updatedBitrate > 0) {
                setCodecIntParameter("video-bitrate", updatedBitrate);
            }
            if (resumeIngestion) {
                setCodecIntParameter("drop-input-frames", 0);
                requestSyncFrame();
            }
        }

        void requestSyncFrame() {
            setCodecIntParameter("request-sync", 0);
        }

        private void setCodecIntParameter(String key, int value) {
            MediaCodec mc = encoder;
            if (mc == null || !running.get()) return;
            try {
                Bundle b = new Bundle();
                b.putInt(key, value);
                mc.setParameters(b);
            } catch (Throwable ignored) {
            }
        }

        void startMainMirror(Context ctx, WireProtocol.Writer writer) throws Exception {
            this.displayId = 0;
            Surface surface = configureAndStartAsyncEncoder(writer);
            virtualDisplay = createVirtualDisplayReflect(
                    ctx, "OpenMeld-Mirror", width, height, dpi, surface,
                    VD_FLAG_PUBLIC | VD_FLAG_AUTO_MIRROR, true, null);
            if (virtualDisplay == null) {
                surfaceControlDisplay = createSurfaceControlMirror(surface, srcWidth, srcHeight, width, height);
            }
            if (virtualDisplay == null && surfaceControlDisplay == null) {
                releaseEncoderOnly();
                throw new IllegalStateException("Unable to create main mirror display via DisplayManager or SurfaceControl");
            }
        }

        int startIndependentVirtualDisplay(Context ctx, WireProtocol.Writer writer) throws Exception {
            Surface surface = configureAndStartAsyncEncoder(writer);
            int flags = FUSION_BASE_FLAGS;
            if (ctx != null && ctx.checkSelfPermission("android.permission.CAPTURE_SECURE_VIDEO_OUTPUT") == PackageManager.PERMISSION_GRANTED) {
                flags |= VD_FLAG_SECURE;
                capturesSecureOutput = true;
            }
            String uniqueId = "openmeld-fusion-" + uniqueToken;
            String vdName = "OpenMeld-" + (packageName != null ? packageName : "App");

            // Tier 0 (Android 16+ / SDK >= 36): Companion App-Streaming VirtualDeviceManager (`X0.H3`)
            if (Build.VERSION.SDK_INT >= 36) {
                FusionVirtualDeviceBridge vdm = FusionVirtualDeviceBridge.tryCreate(ctx);
                if (vdm != null) {
                    try {
                        VirtualDisplay vd = vdm.createVirtualDisplay(
                                vdName, uniqueId, width, height, dpi, flags, surface);
                        if (vd != null) {
                            this.virtualDisplay = vd;
                            this.vdmHandle = vdm;
                            this.vdmImeBound = vdm.imeBound;
                        } else {
                            vdm.close();
                        }
                    } catch (Throwable t) {
                        vdm.close();
                        System.err.println("[OpenMeld] VDM createVirtualDisplay fallback: " + t);
                    }
                }
            }

            // Tier 1 (Android 12-15 or VDM fallback): Direct VirtualDisplayConfig (0xFECB & ~0x8000 = 0x7ECB).
            // Android 14+ VirtualDisplayAdapter rejects combining VD_FLAG_OWN_DISPLAY_GROUP (0x0800) with
            // VD_FLAG_DEVICE_DISPLAY_GROUP (0x8000) outside a VirtualDevice; stripping 0x8000 lets Tier 1 succeed
            // immediately with VD_FLAG_OWN_DISPLAY_GROUP + VD_FLAG_SHOULD_SHOW_SYSTEM_DECORATIONS (displayGroupId > 0).
            if (virtualDisplay == null) {
                int directFlags = flags & ~VD_FLAG_DEVICE_DISPLAY_GROUP;
                virtualDisplay = createVirtualDisplayReflect(
                        ctx, vdName, width, height, dpi, surface, directFlags, false, uniqueId);
            }
            if (virtualDisplay == null) {
                int fallbackFlags = VD_FLAG_PUBLIC | VD_FLAG_PRESENTATION | VD_FLAG_OWN_CONTENT_ONLY
                        | VD_FLAG_SUPPORTS_TOUCH | VD_FLAG_ROTATES_WITH_CONTENT
                        | VD_FLAG_DESTROY_CONTENT_ON_REMOVAL | VD_FLAG_TRUSTED
                        | VD_FLAG_OWN_DISPLAY_GROUP | VD_FLAG_ALWAYS_UNLOCKED
                        | VD_FLAG_TOUCH_FEEDBACK_DISABLED | VD_FLAG_OWN_FOCUS;
                virtualDisplay = createVirtualDisplayReflect(
                        ctx, vdName, width, height, dpi, surface, fallbackFlags, false, uniqueId);
            }
            if (virtualDisplay == null) {
                virtualDisplay = createVirtualDisplayReflect(
                        ctx, "OpenMeld-Compat", width, height, dpi, surface,
                        VD_FLAG_PUBLIC | VD_FLAG_OWN_CONTENT_ONLY | VD_FLAG_DESTROY_CONTENT_ON_REMOVAL, false, uniqueId);
            }
            if (virtualDisplay == null) {
                if (vdmHandle != null) {
                    vdmHandle.close();
                    vdmHandle = null;
                }
                releaseEncoderOnly();
                throw new IllegalStateException("DisplayManager rejected independent VirtualDisplay creation");
            }

            long deadline = SystemClock.uptimeMillis() + 1000L;
            int resolvedId = -1;
            while (SystemClock.uptimeMillis() < deadline) {
                Display d = virtualDisplay.getDisplay();
                if (d != null && d.getDisplayId() > 0) {
                    resolvedId = d.getDisplayId();
                    break;
                }
                SystemClock.sleep(25L);
            }
            if (resolvedId <= 0 && virtualDisplay.getDisplay() != null) {
                resolvedId = virtualDisplay.getDisplay().getDisplayId();
            }
            this.displayId = resolvedId;
            if (resolvedId > 0) {
                setDisplayRemoveContentMode(resolvedId, REMOVE_MODE_DESTROY_CONTENT);
            }
            requestSyncFrame();
            return this.displayId;
        }

        void applyNightMode(boolean darkMode) {
            FusionVirtualDeviceBridge vdm = this.vdmHandle;
            if (vdm != null && displayId > 0) {
                vdm.setDisplayNightMode(displayId, darkMode);
            }
        }

        /**
         * Sub-15ms Seamless `VirtualDisplay` Live Resize (`MirrorServerMain.java:3067-3090` parity):
         * 1. Sets `lastResizeUptimeMs` and keeps `callbackThread` / `callbackHandler` ALIVE across resizes.
         * 2. Calls `virtualDisplay.resize(newW, newH, newDpi)` FIRST while `oldSurface` is still attached.
         * 3. Under `codecLock`: stops & releases `oldEncoder`, creates/configures `newEncoder` + `newSurface`,
         *    calls `virtualDisplay.setSurface(newSurface)`, starts `newEncoder`, releases `oldSurface`,
         *    and requests immediate IDR sync frame!
         */
        void resize(int newW, int newH, int newDpi, boolean newPinsDensity, WireProtocol.Writer writer) throws Exception {
            this.lastResizeUptimeMs = SystemClock.uptimeMillis();
            this.pinsDensity = newPinsDensity;
            final VirtualDisplay vd = this.virtualDisplay;
            if (vd == null || (newW == width && newH == height && newDpi == dpi)) {
                requestSyncFrame();
                return;
            }
            // Resize VirtualDisplay FIRST while oldSurface is still attached (`MirrorServerMain.java:3067`)
            vd.resize(newW, newH, newDpi);

            synchronized (codecLock) {
                if (this.virtualDisplay == null) {
                    return;
                }
                final MediaCodec oldEncoder = this.encoder;
                final Surface oldSurface = this.encoderSurface;
                this.running.set(false);
                this.encoder = null;
                this.encoderSurface = null;
                if (oldEncoder != null) {
                    try { oldEncoder.stop(); } catch (Throwable ignored) {}
                    try { oldEncoder.reset(); } catch (Throwable ignored) {}
                    try { oldEncoder.release(); } catch (Throwable ignored) {}
                }

                this.srcWidth = newW;
                this.srcHeight = newH;
                this.width = newW;
                this.height = newH;
                this.dpi = newDpi;
                Surface newSurface = null;
                try {
                    newSurface = configureAndStartAsyncEncoderFromTier(writer, 0, this.virtualDisplay, oldSurface);
                    requestSyncFrame();
                } catch (Exception resizeErr) {
                    releaseEncoderWithoutStoppingCallbackThread();
                    throw resizeErr;
                } finally {
                    if (oldSurface != null && oldSurface != newSurface) {
                        try { oldSurface.release(); } catch (Throwable ignored) {}
                    }
                }
            }
        }

        /**
         * Hardened `WindowContainerTransaction.addInsetsSource` (`X0.W1.c()` 24 x 250ms retry parity):
         * Retries every 250ms up to 24 times while an app's root task is launching onto `displayId`,
         * and keeps `pendingInsetRetry = true` if no foreground task appears within 6s.
         */
        void scheduleForwardedTopInset(final int topPx) {
            this.forwardedTopInsetPx = topPx;
            final int gen = insetRequestGeneration.incrementAndGet();
            if (displayId <= 0 || !running.get()) {
                return;
            }
            if (insetHandler != null) {
                insetHandler.post(() -> attemptApplyInsetWithRetry(gen, topPx, 0));
            } else {
                attemptApplyInsetWithRetry(gen, topPx, MAX_INSET_RETRIES);
            }
        }

        void suspendForwardedTopInsetForPhysicalHandoff() {
            insetRequestGeneration.incrementAndGet();
            pendingInsetRetry = false;
            if (insetHandler != null) {
                insetHandler.post(this::clearInsetSourceOnHandler);
            } else {
                clearInsetSourceOnHandler();
            }
        }

        void clearForwardedTopInsetNow() {
            insetRequestGeneration.incrementAndGet();
            pendingInsetRetry = false;
            forwardedTopInsetPx = 0;
            clearInsetSourceOnHandler();
        }

        private void clearInsetSourceOnHandler() {
            final Object tok;
            synchronized (insetsOwnerBinder) {
                tok = insetTaskToken;
                insetTaskToken = null;
            }
            if (tok != null) {
                removeInsetsSourceReflect(tok, insetsOwnerBinder);
            }
        }

        private void attemptApplyInsetWithRetry(final int gen, final int topPx, final int attempt) {
            if (gen != insetRequestGeneration.get() || displayId <= 0 || closing || (!running.get() && topPx > 0)) {
                return;
            }
            try {
                if (topPx <= 0) {
                    clearInsetSourceOnHandler();
                    pendingInsetRetry = false;
                    return;
                }

                Object taskToken = findTopTaskTokenOnDisplay(displayId);
                if (taskToken == null) {
                    if (attempt + 1 < MAX_INSET_RETRIES && insetHandler != null && running.get() && !closing) {
                        pendingInsetRetry = true;
                        insetHandler.postDelayed(
                                () -> attemptApplyInsetWithRetry(gen, topPx, attempt + 1),
                                INSET_RETRY_INTERVAL_MS);
                    } else {
                        pendingInsetRetry = true;
                    }
                    return;
                }

                clearInsetSourceOnHandler();
                addInsetsSourceReflect(taskToken, insetsOwnerBinder, new Rect(0, 0, width, topPx));
                synchronized (insetsOwnerBinder) {
                    insetTaskToken = taskToken;
                }
                pendingInsetRetry = false;
            } catch (Throwable t) {
                System.err.println("[OpenMeld] set_forwarded_insets(" + displayId + ", " + topPx + ") notice: " + t);
            }
        }

        private static Object findTopTaskTokenOnDisplay(int targetDisplayId) throws Exception {
            Class<?> atmCls = Class.forName("android.app.ActivityTaskManager");
            Object atm = atmCls.getMethod("getInstance").invoke(null);
            Object listObj = atmCls.getMethod("getTasks", int.class).invoke(atm, 50);
            if (!(listObj instanceof List)) return null;
            Field dispField = null;
            Field tokenField = null;
            for (Object task : (List<?>) listObj) {
                if (task == null) continue;
                if (dispField == null) {
                    dispField = findField(task.getClass(), "displayId");
                    tokenField = findField(task.getClass(), "token");
                }
                if (dispField != null && tokenField != null && dispField.getInt(task) == targetDisplayId) {
                    Object tok = tokenField.get(task);
                    if (tok != null) return tok;
                }
            }
            return null;
        }

        private static void addInsetsSourceReflect(Object taskToken, IBinder owner, Rect frame) throws Exception {
            Class<?> wctCls = Class.forName("android.window.WindowContainerTransaction");
            Class<?> tokenCls = Class.forName("android.window.WindowContainerToken");
            Object wct = wctCls.getConstructor().newInstance();
            int statusBarsType = WindowInsets.Type.statusBars();
            try {
                wctCls.getMethod("addInsetsSource", tokenCls, IBinder.class, int.class, int.class, Rect.class, Rect[].class, int.class)
                        .invoke(wct, taskToken, owner, 0, statusBarsType, frame, null, 0);
            } catch (NoSuchMethodException e1) {
                try {
                    wctCls.getMethod("addInsetsSource", tokenCls, IBinder.class, int.class, int.class, Rect.class, Rect[].class)
                            .invoke(wct, taskToken, owner, 0, statusBarsType, frame, null);
                } catch (NoSuchMethodException e2) {
                    wctCls.getMethod("addInsetsSource", tokenCls, IBinder.class, int.class, int.class, Rect.class)
                            .invoke(wct, taskToken, owner, 0, statusBarsType, frame);
                }
            }
            Class<?> orgCls = Class.forName("android.window.WindowOrganizer");
            Object org = orgCls.getConstructor().newInstance();
            orgCls.getMethod("applyTransaction", wctCls).invoke(org, wct);
        }

        private static void removeInsetsSourceReflect(Object taskToken, IBinder owner) {
            try {
                Class<?> wctCls = Class.forName("android.window.WindowContainerTransaction");
                Class<?> tokenCls = Class.forName("android.window.WindowContainerToken");
                Object wct = wctCls.getConstructor().newInstance();
                int statusBarsType = WindowInsets.Type.statusBars();
                wctCls.getMethod("removeInsetsSource", tokenCls, IBinder.class, int.class, int.class)
                        .invoke(wct, taskToken, owner, 0, statusBarsType);
                Class<?> orgCls = Class.forName("android.window.WindowOrganizer");
                Object org = orgCls.getConstructor().newInstance();
                orgCls.getMethod("applyTransaction", wctCls).invoke(org, wct);
            } catch (Throwable ignored) {
            }
        }

        private static VirtualDisplay createVirtualDisplayReflect(
                Context ctx,
                String name,
                int w,
                int h,
                int dpi,
                Surface surface,
                int flags,
                boolean mirrorDefaultDisplay,
                String uniqueId) {
            // Tier 1 (Mirroring Display 0 on Android 14-16): hidden static DisplayManager.createVirtualDisplay
            if (mirrorDefaultDisplay) {
                try {
                    Method hiddenStatic = DisplayManager.class.getDeclaredMethod(
                            "createVirtualDisplay", String.class, int.class, int.class, int.class, Surface.class);
                    hiddenStatic.setAccessible(true);
                    VirtualDisplay vd = (VirtualDisplay) hiddenStatic.invoke(null, name, w, h, 0, surface);
                    if (vd != null) return vd;
                } catch (Throwable ignored) {
                }
            }

            // Check DisplayInfo.flags bit 0 (`FLAG_SUPPORTS_PROTECTED_BUFFERS`) when mirroring Display 0 (`X0.C0188u0`)
            boolean protectedBuffersOnMain = false;
            if (mirrorDefaultDisplay) {
                try {
                    Class<?> dmgCls = Class.forName("android.hardware.display.DisplayManagerGlobal");
                    Object dmg = dmgCls.getMethod("getInstance").invoke(null);
                    Object info = dmgCls.getMethod("getDisplayInfo", int.class).invoke(dmg, 0);
                    if (info != null) {
                        Field flagsField = info.getClass().getDeclaredField("flags");
                        flagsField.setAccessible(true);
                        protectedBuffersOnMain = (flagsField.getInt(info) & 1) != 0;
                    }
                } catch (Throwable ignored) {
                }
            }

            // Tier 2: Android 14-16 VirtualDisplayConfig.Builder with uniqueId & setIgnoreActivitySizeRestrictions(true)
            if (!protectedBuffersOnMain) {
                try {
                    Class<?> builderCls = Class.forName("android.hardware.display.VirtualDisplayConfig$Builder");
                    Constructor<?> ctor = builderCls.getConstructor(String.class, int.class, int.class, int.class);
                    Object builder = ctor.newInstance(name, w, h, dpi);
                    builderCls.getMethod("setFlags", int.class).invoke(builder, flags);
                    builderCls.getMethod("setSurface", Surface.class).invoke(builder, surface);
                    if (uniqueId != null && !uniqueId.isEmpty()) {
                        try {
                            builderCls.getMethod("setUniqueId", String.class).invoke(builder, uniqueId);
                        } catch (NoSuchMethodException ignored) {
                        }
                    }
                    if (!mirrorDefaultDisplay) {
                        try {
                            builderCls.getMethod("setIgnoreActivitySizeRestrictions", boolean.class).invoke(builder, true);
                        } catch (NoSuchMethodException ignored) {
                        }
                    } else {
                        try {
                            builderCls.getMethod("setDisplayIdToMirror", int.class).invoke(builder, 0);
                        } catch (NoSuchMethodException ignored) {
                        }
                    }
                    Object config = builderCls.getMethod("build").invoke(builder);
                    Class<?> vcCls = Class.forName("android.hardware.display.VirtualDisplayConfig");

                    DisplayManager dm = null;
                    if (ctx != null) {
                        try {
                            Constructor<DisplayManager> dmCtor = DisplayManager.class.getDeclaredConstructor(Context.class);
                            dmCtor.setAccessible(true);
                            dm = dmCtor.newInstance(ctx);
                        } catch (Throwable ignored) {
                            dm = (DisplayManager) ctx.getSystemService(Context.DISPLAY_SERVICE);
                        }
                    }
                    if (dm != null) {
                        for (Method m : DisplayManager.class.getMethods()) {
                            if ("createVirtualDisplay".equals(m.getName())
                                    && m.getParameterCount() >= 1
                                    && m.getParameterTypes()[0].equals(vcCls)) {
                                Object[] args = new Object[m.getParameterCount()];
                                args[0] = config;
                                VirtualDisplay vd = (VirtualDisplay) m.invoke(dm, args);
                                if (vd != null) return vd;
                            }
                        }
                    }

                    if (ctx != null) {
                        Class<?> dmgCls = Class.forName("android.hardware.display.DisplayManagerGlobal");
                        Object dmg = dmgCls.getMethod("getInstance").invoke(null);
                        for (Method m : dmgCls.getDeclaredMethods()) {
                            if ("createVirtualDisplay".equals(m.getName()) && m.getParameterCount() == 5) {
                                m.setAccessible(true);
                                VirtualDisplay vd = (VirtualDisplay) m.invoke(dmg, ctx, null, config, null, null);
                                if (vd != null) return vd;
                            }
                        }
                    }
                } catch (Throwable t) {
                    System.err.println("[OpenMeld] VirtualDisplayConfig notice (" + flags + "): " + t);
                }

                // Tier 3: Public DisplayManager.createVirtualDisplay
                try {
                    if (ctx != null) {
                        DisplayManager dm = (DisplayManager) ctx.getSystemService(Context.DISPLAY_SERVICE);
                        if (dm != null) {
                            return dm.createVirtualDisplay(name, w, h, dpi, surface, flags);
                        }
                    }
                } catch (Throwable t) {
                    System.err.println("[OpenMeld] DisplayManager.createVirtualDisplay notice (" + flags + "): " + t);
                }
            }
            return null;
        }

        private static IBinder createSurfaceControlMirror(Surface surface, int srcW, int srcH, int dstW, int dstH) {
            try {
                Class<?> sc = Class.forName("android.view.SurfaceControl");
                Method createDisplay = sc.getMethod("createDisplay", String.class, boolean.class);
                IBinder token = (IBinder) createDisplay.invoke(null, "OpenMeld-SC", false);
                sc.getMethod("openTransaction").invoke(null);
                try {
                    sc.getMethod("setDisplaySurface", IBinder.class, Surface.class).invoke(null, token, surface);
                    sc.getMethod("setDisplayProjection", IBinder.class, int.class, Rect.class, Rect.class)
                            .invoke(null, token, 0, new Rect(0, 0, srcW, srcH), new Rect(0, 0, dstW, dstH));
                    sc.getMethod("setDisplayLayerStack", IBinder.class, int.class).invoke(null, token, 0);
                } finally {
                    sc.getMethod("closeTransaction").invoke(null);
                }
                return token;
            } catch (Throwable t) {
                return null;
            }
        }

        private void stopCallbackThreadQuietly() {
            if (callbackHandler != null) {
                try { callbackHandler.removeCallbacksAndMessages(null); } catch (Throwable ignored) {}
                callbackHandler = null;
            }
            if (callbackThread != null) {
                HandlerThread ht = callbackThread;
                callbackThread = null;
                try {
                    if (!ht.quitSafely()) {
                        ht.quit();
                    }
                } catch (Throwable ignored) {
                    try { ht.quit(); } catch (Throwable ignored2) {}
                }
            }
        }

        private void releaseEncoderWithoutStoppingCallbackThread() {
            running.set(false);
            MediaCodec mc = encoder;
            encoder = null;
            if (mc != null) {
                try { mc.stop(); } catch (Throwable ignored) {}
                try { mc.reset(); } catch (Throwable ignored) {}
                try { mc.release(); } catch (Throwable ignored) {}
            }
            if (encoderSurface != null) {
                try { encoderSurface.release(); } catch (Throwable ignored) {}
                encoderSurface = null;
            }
        }

        private void releaseEncoderOnly() {
            releaseEncoderWithoutStoppingCallbackThread();
            stopCallbackThreadQuietly();
        }

        void stop() {
            synchronized (codecLock) {
                running.set(false);
                insetRequestGeneration.incrementAndGet();
                pendingInsetRetry = false;
                if (insetHandler != null) {
                    insetHandler.post(this::clearInsetSourceOnHandler);
                } else {
                    clearInsetSourceOnHandler();
                }
                if (virtualDisplay != null) {
                    try { virtualDisplay.release(); } catch (Throwable ignored) {}
                    virtualDisplay = null;
                }
                if (vdmHandle != null) {
                    vdmHandle.close();
                    vdmHandle = null;
                }
                if (surfaceControlDisplay != null) {
                    try {
                        Class<?> sc = Class.forName("android.view.SurfaceControl");
                        sc.getMethod("destroyDisplay", IBinder.class).invoke(null, surfaceControlDisplay);
                    } catch (Throwable ignored) {}
                    surfaceControlDisplay = null;
                }
                releaseEncoderOnly();
            }
        }
    }

    /**
     * Per-display wake & interactive DisplayGroup controller:
     * Keeps both `Display 0` and `FLAG_OWN_DISPLAY_GROUP` secondary Fusion VirtualDisplays
     * (`displayGroupId > 0`) interactive so Android's `PowerManagerService` never puts an active
     * VirtualDisplay into `mDisplayState=OFF` with a `ColorFade` touch-blocking layer or `DeviceResetEvent`.
     */
    private static final class DisplayKeepAwakeController {
        // Main Display 0 only: SCREEN_BRIGHT_WAKE_LOCK | ACQUIRE_CAUSES_WAKEUP | ON_AFTER_RELEASE
        private static final int MAIN_DISPLAY_BRIGHT_WAKEUP_FLAGS =
                PowerManager.SCREEN_BRIGHT_WAKE_LOCK | PowerManager.ACQUIRE_CAUSES_WAKEUP | PowerManager.ON_AFTER_RELEASE;
        private static final int MAIN_DISPLAY_BRIGHT_WAKE_FLAGS =
                PowerManager.SCREEN_BRIGHT_WAKE_LOCK | PowerManager.ON_AFTER_RELEASE;
        // Fusion VirtualDisplays (displayId > 0): NEVER pass ON_AFTER_RELEASE (0x20000000), so
        // PowerManagerService.applyWakeLockFlagsOnReleaseLocked NEVER calls userActivityNoUpdateLocked on teardown!
        private static final int VIRTUAL_DISPLAY_BRIGHT_WAKEUP_FLAGS =
                PowerManager.SCREEN_BRIGHT_WAKE_LOCK | PowerManager.ACQUIRE_CAUSES_WAKEUP;
        private static final int VIRTUAL_DISPLAY_BRIGHT_WAKE_FLAGS =
                PowerManager.SCREEN_BRIGHT_WAKE_LOCK;
        private static final int WAKE_REASON_APPLICATION = resolveStaticInt(PowerManager.class, "WAKE_REASON_APPLICATION", 2);
        private static final int GO_TO_SLEEP_REASON_POWER_BUTTON = 4;
        private static final int USER_ACTIVITY_EVENT_OTHER = resolveStaticInt(PowerManager.class, "USER_ACTIVITY_EVENT_OTHER", 0);

        private final Context ctx;
        private final PowerManager powerManager;
        private final DisplayManager displayManager;
        private final HandlerThread keepAwakeThread;
        private final Handler keepAwakeHandler;
        // Pure leaf lock guarding ONLY trackedDisplays, sessionPartialWakeLock, and displayWakeLocks mutations
        private final Object wakeLockMutex = new Object();
        private final Set<Integer> trackedDisplays = ConcurrentHashMap.newKeySet();
        private final Map<Integer, PowerManager.WakeLock> displayWakeLocks = new ConcurrentHashMap<>();
        private final Map<Integer, Long> lastInputGateUptimeMs = new ConcurrentHashMap<>();
        private final Map<Integer, Long> lastInputPokeUptimeMs = new ConcurrentHashMap<>();
        private PowerManager.WakeLock sessionPartialWakeLock;

        private static void releaseWakeLockQuietly(PowerManager.WakeLock wl) {
            if (wl == null) return;
            try {
                if (wl.isHeld()) {
                    wl.release();
                }
            } catch (Throwable ignored) {
            }
        }

        private volatile Object iPowerManager;
        private volatile Object iWindowManager;
        private volatile Method isDisplayInteractiveMethod;
        private volatile Method wakeUpWithDisplayIdMethod;
        private volatile Method wakeUpFiveArgDisplayMethod;
        private volatile Method wakeUpDefaultMethod;
        private volatile Method pmWakeUpDisplayMethod;
        private volatile Method pmWakeUpContextMethod;
        private volatile boolean wakeUpMethodsProbed;
        private volatile Method goToSleepDisplayFirstMethod;
        private volatile Method goToSleepDisplayLastMethod;
        private volatile Method goToSleepGlobalMethod;
        private volatile boolean goToSleepMethodsProbed;
        private volatile Method userActivityDisplayMethod;
        private volatile Method userActivityContextMethod;
        private volatile Method newDisplayWakeLockMethod;
        private volatile Method dismissKeyguardMethod;
        private volatile Method displayGetGroupIdMethod;
        private volatile Field wakeLockDisplayIdField;
        private volatile boolean newDisplayWakeLockProbed;
        private volatile boolean dismissKeyguardProbed;
        private volatile boolean displayGetGroupIdProbed;
        private volatile boolean wakeLockDisplayIdProbed;

        DisplayKeepAwakeController(Context ctx) {
            this.ctx = ctx;
            PowerManager pm = null;
            DisplayManager dm = null;
            if (ctx != null) {
                try { pm = (PowerManager) ctx.getSystemService(Context.POWER_SERVICE); } catch (Throwable ignored) {}
                try { dm = (DisplayManager) ctx.getSystemService(Context.DISPLAY_SERVICE); } catch (Throwable ignored) {}
            }
            this.powerManager = pm;
            this.displayManager = dm;
            this.keepAwakeThread = new HandlerThread("OpenMeld-KeepAwake");
            this.keepAwakeThread.setDaemon(true);
            this.keepAwakeThread.start();
            this.keepAwakeHandler = new Handler(this.keepAwakeThread.getLooper());
        }

        private static int resolveStaticInt(Class<?> cls, String fieldName, int fallback) {
            try {
                return cls.getField(fieldName).getInt(null);
            } catch (Throwable ignored) {
                return fallback;
            }
        }

        private Object getIPowerManager() throws Exception {
            Object cached = iPowerManager;
            if (cached != null) return cached;
            Class<?> smCls = Class.forName("android.os.ServiceManager");
            IBinder binder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "power");
            if (binder == null) return null;
            Object pm = Class.forName("android.os.IPowerManager$Stub")
                    .getMethod("asInterface", IBinder.class)
                    .invoke(null, binder);
            iPowerManager = pm;
            return pm;
        }

        /**
         * Wakes Display 0 and dismisses non-secure keyguard directly in-process (<2ms, ZERO shell/dumpsys forks!).
         */
        void ensureDeviceAwakeInProcess() {
            boolean interactive = true;
            if (powerManager != null) {
                try {
                    interactive = powerManager.isInteractive();
                } catch (Throwable ignored) {
                }
            } else {
                interactive = isDisplayInteractive(0);
            }
            if (!interactive) {
                wakeAndTouchDisplay(0, true);
                dismissKeyguardInProcess();
            }
        }

        void dismissKeyguardInProcess() {
            try {
                if (iWindowManager == null) {
                    Class<?> smCls = Class.forName("android.os.ServiceManager");
                    IBinder wmBinder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "window");
                    if (wmBinder != null) {
                        iWindowManager = Class.forName("android.view.IWindowManager$Stub")
                                .getMethod("asInterface", IBinder.class)
                                .invoke(null, wmBinder);
                    }
                }
                if (iWindowManager != null && !dismissKeyguardProbed) {
                    dismissKeyguardProbed = true;
                    for (Method m : iWindowManager.getClass().getMethods()) {
                        if ("dismissKeyguard".equals(m.getName())) {
                            dismissKeyguardMethod = m;
                            break;
                        }
                    }
                }
                if (iWindowManager != null && dismissKeyguardMethod != null) {
                    Object[] args = new Object[dismissKeyguardMethod.getParameterCount()];
                    dismissKeyguardMethod.invoke(iWindowManager, args);
                }
            } catch (Throwable ignored) {
            }
        }

        /**
         * Returns {@code true} if {@code displayId} belongs to {@code Display.DEFAULT_DISPLAY_GROUP} ({@code 0}):
         * - {@code displayId <= 0}: always {@code true}
         * - {@code displayId > 0}: reflects {@code Display.getDisplayGroupId()} on {@code DisplayManager.getDisplay(displayId)}
         *   and returns {@code true} ONLY when {@code groupId == 0} ({@code false} when {@code groupId > 0}).
         */
        private boolean sharesDefaultDisplayGroup(int displayId) {
            if (displayId <= 0) {
                return true;
            }
            if (displayManager == null) {
                return false;
            }
            try {
                Display d = displayManager.getDisplay(displayId);
                if (d == null) {
                    return false;
                }
                if (!displayGetGroupIdProbed) {
                    displayGetGroupIdProbed = true;
                    try {
                        displayGetGroupIdMethod = Display.class.getMethod("getDisplayGroupId");
                    } catch (NoSuchMethodException nsme) {
                        try {
                            Method m = Display.class.getDeclaredMethod("getDisplayGroupId");
                            m.setAccessible(true);
                            displayGetGroupIdMethod = m;
                        } catch (Throwable ignored) {
                        }
                    }
                }
                Method m = displayGetGroupIdMethod;
                if (m != null) {
                    Object res = m.invoke(d);
                    if (res instanceof Integer) {
                        int groupId = ((Integer) res).intValue();
                        return groupId == 0;
                    }
                }
            } catch (Throwable ignored) {
            }
            return false;
        }

        private boolean verifyWakeLockTargetsDisplay(PowerManager.WakeLock wl, int expectedDisplayId) {
            if (wl == null) return false;
            if (expectedDisplayId <= 0) return true;
            try {
                if (!wakeLockDisplayIdProbed) {
                    wakeLockDisplayIdProbed = true;
                    try {
                        Field f = PowerManager.WakeLock.class.getDeclaredField("mDisplayId");
                        f.setAccessible(true);
                        wakeLockDisplayIdField = f;
                    } catch (Throwable ignored) {
                    }
                }
                Field f = wakeLockDisplayIdField;
                if (f != null) {
                    return f.getInt(wl) == expectedDisplayId;
                }
            } catch (Throwable ignored) {
            }
            return false;
        }

        void wakeDisplayZeroOnce() {
            wakeAndTouchDisplay(0, true);
        }

        boolean isPhysicalDisplayZeroStateOn() {
            if (displayManager == null) {
                return false;
            }
            try {
                Display d0 = displayManager.getDisplay(Display.DEFAULT_DISPLAY);
                return d0 != null && d0.getState() == Display.STATE_ON;
            } catch (Throwable ignored) {
                return false;
            }
        }

        void awaitDisplayZeroStateOff(long maxWaitMs) {
            if (displayManager == null || maxWaitMs <= 0L) {
                return;
            }
            try {
                Display d0 = displayManager.getDisplay(Display.DEFAULT_DISPLAY);
                if (d0 == null || d0.getState() != Display.STATE_ON) {
                    return;
                }
                long deadline = SystemClock.uptimeMillis() + maxWaitMs;
                while (SystemClock.uptimeMillis() < deadline) {
                    SystemClock.sleep(15L);
                    d0 = displayManager.getDisplay(Display.DEFAULT_DISPLAY);
                    if (d0 == null || d0.getState() != Display.STATE_ON) {
                        return;
                    }
                }
            } catch (Throwable ignored) {
            }
        }

        boolean trySleepDisplayZeroInProcess(boolean allowGlobalFallback) {
            try {
                Object ipm = getIPowerManager();
                if (ipm == null) {
                    return false;
                }
                if (!goToSleepMethodsProbed) {
                    goToSleepMethodsProbed = true;
                    for (Method m : ipm.getClass().getMethods()) {
                        String name = m.getName();
                        if ("goToSleepWithDisplayId".equals(name) || "goToSleep".equals(name)) {
                            Class<?>[] pts = m.getParameterTypes();
                            if (pts.length == 4
                                    && pts[0] == int.class
                                    && pts[1] == long.class
                                    && pts[2] == int.class
                                    && pts[3] == int.class) {
                                goToSleepDisplayFirstMethod = m;
                            } else if (pts.length == 4
                                    && pts[0] == long.class
                                    && pts[1] == int.class
                                    && pts[2] == int.class
                                    && pts[3] == int.class) {
                                goToSleepDisplayLastMethod = m;
                            } else if ("goToSleep".equals(name)
                                    && pts.length == 3
                                    && pts[0] == long.class
                                    && pts[1] == int.class
                                    && pts[2] == int.class) {
                                goToSleepGlobalMethod = m;
                            }
                        }
                    }
                }
                long now = SystemClock.uptimeMillis();
                if (goToSleepDisplayFirstMethod != null) {
                    goToSleepDisplayFirstMethod.invoke(
                            ipm, Integer.valueOf(0), Long.valueOf(now), Integer.valueOf(GO_TO_SLEEP_REASON_POWER_BUTTON), Integer.valueOf(0));
                    return true;
                }
                if (goToSleepDisplayLastMethod != null) {
                    goToSleepDisplayLastMethod.invoke(
                            ipm, Long.valueOf(now), Integer.valueOf(GO_TO_SLEEP_REASON_POWER_BUTTON), Integer.valueOf(0), Integer.valueOf(0));
                    return true;
                }
                if (allowGlobalFallback && goToSleepGlobalMethod != null) {
                    goToSleepGlobalMethod.invoke(
                            ipm, Long.valueOf(now), Integer.valueOf(GO_TO_SLEEP_REASON_POWER_BUTTON), Integer.valueOf(0));
                    return true;
                }
            } catch (Throwable ignored) {
            }
            return false;
        }

        void acquireForDisplay(int displayId) {
            if (displayId < 0) return;
            synchronized (wakeLockMutex) {
                trackedDisplays.add(displayId);
                ensureSessionPartialLockLocked();
                ensureDisplayBrightLockLocked(displayId);
            }
            // Wake display synchronously right when created so VirtualDisplays immediately enter STATE_ON
            // before launchAppOnDisplay runs, even when physical Display 0 is OFF / Dozing!
            wakeAndTouchDisplay(displayId, true);
        }

        void awaitDisplayStateOn(int displayId, long maxWaitMs) {
            if (displayId < 0 || displayManager == null || maxWaitMs <= 0L) {
                return;
            }
            if (displayId > 0 && !trackedDisplays.contains(0) && sharesDefaultDisplayGroup(displayId)) {
                return;
            }
            try {
                Display d = displayManager.getDisplay(displayId);
                if (d == null || d.getState() == Display.STATE_ON) {
                    return;
                }
                long deadline = SystemClock.uptimeMillis() + maxWaitMs;
                int step = 0;
                while (SystemClock.uptimeMillis() < deadline) {
                    SystemClock.sleep(15L);
                    step++;
                    d = displayManager.getDisplay(displayId);
                    if (d == null || d.getState() == Display.STATE_ON) {
                        return;
                    }
                    if (step == 2) {
                        wakeAndTouchDisplay(displayId, true);
                    }
                }
            } catch (Throwable ignored) {
            }
        }

        void releaseForDisplay(int displayId, boolean noRemainingStreams) {
            lastInputGateUptimeMs.remove(displayId);
            lastInputPokeUptimeMs.remove(displayId);
            synchronized (wakeLockMutex) {
                trackedDisplays.remove(displayId);
                PowerManager.WakeLock wl = displayWakeLocks.remove(displayId);
                releaseWakeLockQuietly(wl);
                if (displayId == 0 && !displayWakeLocks.isEmpty()) {
                    for (Integer otherId : new ArrayList<>(displayWakeLocks.keySet())) {
                        if (otherId != null && otherId.intValue() > 0 && sharesDefaultDisplayGroup(otherId.intValue())) {
                            PowerManager.WakeLock sharedWl = displayWakeLocks.remove(otherId);
                            releaseWakeLockQuietly(sharedWl);
                        }
                    }
                }
                if (noRemainingStreams || trackedDisplays.isEmpty()) {
                    releaseSessionPartialLockLocked();
                }
            }
        }

        void releaseAll() {
            lastInputGateUptimeMs.clear();
            lastInputPokeUptimeMs.clear();
            synchronized (wakeLockMutex) {
                trackedDisplays.clear();
                for (PowerManager.WakeLock wl : displayWakeLocks.values()) {
                    releaseWakeLockQuietly(wl);
                }
                displayWakeLocks.clear();
                releaseSessionPartialLockLocked();
            }
        }

        void maintainAwakeAsync(final int displayId) {
            if (displayId < 0 || !trackedDisplays.contains(displayId)) return;
            keepAwakeHandler.post(() -> maintainAwake(displayId));
        }

        void maintainAwake(int displayId) {
            if (displayId < 0) return;
            synchronized (wakeLockMutex) {
                if (!trackedDisplays.contains(displayId)) {
                    return;
                }
                ensureDisplayBrightLockLocked(displayId);
            }
            boolean interactive = isDisplayInteractive(displayId);
            wakeAndTouchDisplay(displayId, !interactive);
        }

        /**
         * Zero-Binder-IPC realtime input poke: checks an in-memory timestamp map in <50ns and
         * dispatches `PowerManager` / `IPowerManager` verification & wakeup onto `keepAwakeHandler` off the input thread.
         * For `displayId == 0`, checks `PowerManager.isInteractive() == false -> wakeUp` asynchronously even on short
         * sleep-to-touch intervals so touching a sleeping locked `Display 0` wakes Keyguard immediately.
         */
        void pokeOnInputAsync(final int displayId, final boolean retrackMainIfStreamOpen) {
            if (displayId < 0
                    || (displayId == 0 && !retrackMainIfStreamOpen && !trackedDisplays.contains(0))
                    || (displayId > 0 && !trackedDisplays.contains(displayId))) {
                return;
            }
            long now = SystemClock.uptimeMillis();
            long gateMs = (displayId == 0) ? 200L : 1500L;
            Long prevGate = lastInputGateUptimeMs.get(displayId);
            if (prevGate != null && (now - prevGate.longValue()) < gateMs) {
                return;
            }
            lastInputGateUptimeMs.put(displayId, now);
            keepAwakeHandler.post(() -> {
                if ((displayId > 0 && !trackedDisplays.contains(displayId))
                        || (displayId == 0 && !retrackMainIfStreamOpen && !trackedDisplays.contains(0))) {
                    return;
                }
                if (displayId == 0 && retrackMainIfStreamOpen) {
                    synchronized (wakeLockMutex) {
                        trackedDisplays.add(0);
                        ensureSessionPartialLockLocked();
                        ensureDisplayBrightLockLocked(0);
                    }
                }
                boolean interactive = isDisplayInteractive(displayId);
                long wakeNow = SystemClock.uptimeMillis();
                if (!interactive) {
                    lastInputPokeUptimeMs.put(displayId, wakeNow);
                    wakeAndTouchDisplay(displayId, true);
                    return;
                }
                Long prevUserAct = lastInputPokeUptimeMs.get(displayId);
                if (prevUserAct != null && (wakeNow - prevUserAct.longValue()) < 1500L) {
                    return;
                }
                lastInputPokeUptimeMs.put(displayId, wakeNow);
                wakeAndTouchDisplay(displayId, false);
            });
        }

        private void ensureSessionPartialLockLocked() {
            if (powerManager == null) return;
            try {
                if (sessionPartialWakeLock == null) {
                    sessionPartialWakeLock = powerManager.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "OpenMeld:session");
                    sessionPartialWakeLock.setReferenceCounted(false);
                }
                if (!sessionPartialWakeLock.isHeld()) {
                    sessionPartialWakeLock.acquire();
                }
            } catch (Throwable ignored) {
            }
        }

        private void releaseSessionPartialLockLocked() {
            releaseWakeLockQuietly(sessionPartialWakeLock);
        }

        private PowerManager.WakeLock createBrightWakeLockForDisplayLocked(int displayId, int flags, String tag) throws Exception {
            if (newDisplayWakeLockMethod != null) {
                return (PowerManager.WakeLock) newDisplayWakeLockMethod.invoke(
                        powerManager, flags, tag, Integer.valueOf(displayId));
            }
            if (displayId == 0) {
                return powerManager.newWakeLock(flags, tag);
            }
            if (displayManager != null && ctx != null) {
                Display d = displayManager.getDisplay(displayId);
                if (d != null) {
                    PowerManager dpm = (PowerManager) ctx.createDisplayContext(d).getSystemService(Context.POWER_SERVICE);
                    if (dpm != null) {
                        PowerManager.WakeLock candidate = dpm.newWakeLock(flags, tag);
                        if (candidate != null && verifyWakeLockTargetsDisplay(candidate, displayId)) {
                            return candidate;
                        }
                    }
                }
            }
            return null;
        }

        private void ensureDisplayBrightLockLocked(int displayId) {
            if (powerManager == null || !trackedDisplays.contains(displayId)) return;
            if (displayId > 0 && !trackedDisplays.contains(0) && sharesDefaultDisplayGroup(displayId)) {
                PowerManager.WakeLock stale = displayWakeLocks.remove(displayId);
                releaseWakeLockQuietly(stale);
                return;
            }
            PowerManager.WakeLock existing = displayWakeLocks.get(displayId);
            if (existing != null) {
                if (existing.isHeld()) {
                    return;
                }
                displayWakeLocks.remove(displayId, existing);
                releaseWakeLockQuietly(existing);
            }
            PowerManager.WakeLock wl = null;
            try {
                if (!newDisplayWakeLockProbed) {
                    newDisplayWakeLockProbed = true;
                    try {
                        Method m = PowerManager.class.getDeclaredMethod("newWakeLock", int.class, String.class, int.class);
                        m.setAccessible(true);
                        newDisplayWakeLockMethod = m;
                    } catch (Throwable ignored) {
                    }
                }
                String tag = "OpenMeld:display:" + displayId;
                final int primaryFlags = (displayId > 0)
                        ? VIRTUAL_DISPLAY_BRIGHT_WAKEUP_FLAGS
                        : MAIN_DISPLAY_BRIGHT_WAKEUP_FLAGS;
                final int fallbackFlags = (displayId > 0)
                        ? VIRTUAL_DISPLAY_BRIGHT_WAKE_FLAGS
                        : MAIN_DISPLAY_BRIGHT_WAKE_FLAGS;
                try {
                    wl = createBrightWakeLockForDisplayLocked(displayId, primaryFlags, tag);
                    if (wl != null) {
                        wl.setReferenceCounted(false);
                        wl.acquire();
                    }
                } catch (Throwable wakeupFlagRejected) {
                    releaseWakeLockQuietly(wl);
                    wl = null;
                }
                if (wl == null) {
                    wl = createBrightWakeLockForDisplayLocked(displayId, fallbackFlags, tag);
                    if (wl != null) {
                        wl.setReferenceCounted(false);
                        wl.acquire();
                    }
                }
                if (wl != null) {
                    PowerManager.WakeLock replaced = displayWakeLocks.put(displayId, wl);
                    if (replaced != null && replaced != wl) {
                        releaseWakeLockQuietly(replaced);
                    }
                    wl = null; // Ownership transferred to displayWakeLocks
                }
            } catch (Throwable ignored) {
            } finally {
                // Guarantee any partially-created WakeLock not stored in displayWakeLocks is released before GC!
                releaseWakeLockQuietly(wl);
            }
        }

        boolean isDisplayInteractive(int displayId) {
            if (displayId == 0 && powerManager != null) {
                try {
                    if (!powerManager.isInteractive()) {
                        return false;
                    }
                } catch (Throwable ignored) {
                }
            }
            // Also verify actual Display.getState() == STATE_ON so dozing secondary DisplayGroups wake immediately
            if (displayManager != null) {
                try {
                    Display d = displayManager.getDisplay(displayId);
                    if (d != null && d.getState() != Display.STATE_ON) {
                        return false;
                    }
                } catch (Throwable ignored) {
                }
            }
            try {
                Object ipm = getIPowerManager();
                if (ipm != null) {
                    if (isDisplayInteractiveMethod == null) {
                        isDisplayInteractiveMethod = ipm.getClass().getMethod("isDisplayInteractive", int.class);
                    }
                    Object res = isDisplayInteractiveMethod.invoke(ipm, Integer.valueOf(displayId));
                    if (res instanceof Boolean) {
                        return ((Boolean) res).booleanValue();
                    }
                }
            } catch (Throwable ignored) {
            }
            if (displayId == 0 && powerManager != null) {
                try { return powerManager.isInteractive(); } catch (Throwable ignored) {}
            }
            return true;
        }

        private void probeWakeUpMethodsIfNeeded(Object ipm) {
            if (wakeUpMethodsProbed) return;
            wakeUpMethodsProbed = true;
            if (ipm != null) {
                Class<?> ipmCls = ipm.getClass();
                try {
                    wakeUpWithDisplayIdMethod = ipmCls.getMethod(
                            "wakeUpWithDisplayId", long.class, int.class, String.class, String.class, int.class);
                } catch (NoSuchMethodException ignored) {
                }
                try {
                    wakeUpFiveArgDisplayMethod = ipmCls.getMethod(
                            "wakeUp", long.class, int.class, String.class, String.class, int.class);
                } catch (NoSuchMethodException ignored) {
                }
                try {
                    wakeUpDefaultMethod = ipmCls.getMethod(
                            "wakeUp", long.class, int.class, String.class, String.class);
                } catch (NoSuchMethodException ignored) {
                }
            }
            try {
                pmWakeUpDisplayMethod = PowerManager.class.getMethod(
                        "wakeUp", long.class, int.class, String.class, int.class);
            } catch (NoSuchMethodException ignored) {
            }
            try {
                pmWakeUpContextMethod = PowerManager.class.getMethod(
                        "wakeUp", long.class, int.class, String.class);
            } catch (NoSuchMethodException ignored) {
            }
        }

        private void wakeAndTouchDisplay(int displayId, boolean forceWakeUp) {
            if (displayId < 0) {
                return;
            }
            if (displayId > 0 && !trackedDisplays.contains(0) && sharesDefaultDisplayGroup(displayId)) {
                return;
            }
            long now = SystemClock.uptimeMillis();
            if (forceWakeUp) {
                boolean wokeTargetDisplay = false;
                try {
                    Object ipm = getIPowerManager();
                    probeWakeUpMethodsIfNeeded(ipm);
                    if (ipm != null && wakeUpWithDisplayIdMethod != null) {
                        wakeUpWithDisplayIdMethod.invoke(
                                ipm, now, WAKE_REASON_APPLICATION, "OpenMeld display keep awake", "com.android.shell", displayId);
                        wokeTargetDisplay = true;
                    } else if (ipm != null && wakeUpFiveArgDisplayMethod != null) {
                        wakeUpFiveArgDisplayMethod.invoke(
                                ipm, now, WAKE_REASON_APPLICATION, "OpenMeld display keep awake", "com.android.shell", displayId);
                        wokeTargetDisplay = true;
                    }
                    if (!wokeTargetDisplay && powerManager != null && pmWakeUpDisplayMethod != null) {
                        pmWakeUpDisplayMethod.invoke(
                                powerManager, now, WAKE_REASON_APPLICATION, "OpenMeld display keep awake", displayId);
                        wokeTargetDisplay = true;
                    }
                    // NEVER call displayId-less wakeUp (pmWakeUpContextMethod or wakeUpDefaultMethod) when displayId > 0:
                    // IPowerManager.wakeUpWithDisplayId is asynchronous, so isDisplayInteractive(displayId) is still false
                    // microseconds later, and displayId-less wakeUp unconditionally wakes DEFAULT_DISPLAY_GROUP (Display 0)!
                    if (displayId == 0) {
                        if ((!wokeTargetDisplay || (powerManager != null && !powerManager.isInteractive()))
                                && powerManager != null && pmWakeUpContextMethod != null) {
                            pmWakeUpContextMethod.invoke(
                                    powerManager, now, WAKE_REASON_APPLICATION, "OpenMeld display keep awake");
                            wokeTargetDisplay = true;
                        }
                        if ((!wokeTargetDisplay || !isDisplayInteractive(0))
                                && ipm != null && wakeUpDefaultMethod != null) {
                            wakeUpDefaultMethod.invoke(
                                    ipm, now, WAKE_REASON_APPLICATION, "OpenMeld display keep awake", "com.android.shell");
                        }
                    }
                } catch (Throwable ignored) {
                }
            }
            try {
                Object ipm = getIPowerManager();
                if (ipm != null) {
                    if (userActivityDisplayMethod == null) {
                        userActivityDisplayMethod = ipm.getClass().getMethod(
                                "userActivity", int.class, long.class, int.class, int.class);
                    }
                    userActivityDisplayMethod.invoke(ipm, displayId, now, USER_ACTIVITY_EVENT_OTHER, 0);
                    return;
                }
            } catch (Throwable ignored) {
            }
            if (displayId == 0 && powerManager != null) {
                try {
                    if (userActivityContextMethod == null) {
                        userActivityContextMethod = powerManager.getClass().getMethod(
                                "userActivity", long.class, int.class, int.class);
                    }
                    userActivityContextMethod.invoke(powerManager, now, USER_ACTIVITY_EVENT_OTHER, 0);
                } catch (Throwable ignored) {
                }
            }
        }
    }
}
