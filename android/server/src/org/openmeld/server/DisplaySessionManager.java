package org.openmeld.server;

import android.app.ActivityOptions;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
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
import android.os.Looper;
import android.os.ParcelFileDescriptor;
import android.os.PowerManager;
import android.os.Process;
import android.os.SystemClock;
import android.os.UserHandle;
import android.os.UserManager;
import android.util.DisplayMetrics;
import android.view.Display;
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
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.Executor;
import java.util.concurrent.atomic.AtomicBoolean;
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
    private static final int VD_FLAG_SHOULD_SHOW_SYSTEM_DECORATIONS = 1 << 9;  // 512
    private static final int VD_FLAG_TRUSTED                        = 1 << 10; // 1024
    private static final int VD_FLAG_OWN_DISPLAY_GROUP              = 1 << 11; // 2048
    private static final int VD_FLAG_ALWAYS_UNLOCKED                = 1 << 12; // 4096
    private static final int VD_FLAG_TOUCH_FEEDBACK_DISABLED        = 1 << 13; // 8192
    private static final int VD_FLAG_OWN_FOCUS                      = 1 << 14; // 16384
    private static final int VD_FLAG_DEVICE_DISPLAY_GROUP           = 1 << 15; // 32768
    private static final int FUSION_BASE_FLAGS                      = 0xFECB;  // 65227
    // Flags managed directly by Android 16+ VirtualDeviceManager (`X0.C0188u0`: 512 | 2048 | 4096 | 32768 = 0x9A00 = 39424)
    private static final int VDM_STRIPPED_FLAGS_MASK                = 0x9A00;

    private static final int DISPLAY_IME_POLICY_LOCAL = 0;
    private static final int SCALED_MAX_CAP = 1600;
    private static final int PINNED_COMPAT_MAX_CAP = 2400;
    private static final int MIN_DIMENSION = 240;
    private static final long MAX_UNACKED_BYTES = 3L * 1024L * 1024L; // 3 MB congestion gate
    private static final int MAX_INSET_RETRIES = 24; // 24 x 250ms = 6s (`X0.W1.c()`)
    private static final long INSET_RETRY_INTERVAL_MS = 250L;

    public interface EventSink {
        void onControlEvent(JSONObject event);
        void onDisplayResetInput(int displayId);
    }

    private final Context systemContext;
    private final DisplayKeepAwakeController keepAwakeController;
    private final HandlerThread insetThread;
    private final Handler insetHandler;
    private final Map<Integer, ActiveStream> activeStreams = new ConcurrentHashMap<>();
    private volatile EventSink eventSink;
    private volatile Boolean defaultFusionDarkMode = null;
    private DisplayManager.DisplayListener rotationListener;
    private int lastMainMaxSize = 1920;
    private int lastMainBitrate = 12_000_000;
    private int lastMainFps = 60;
    private volatile WireProtocol.Writer mainMirrorWriter;
    private int lastPhysicalW = 0;
    private int lastPhysicalH = 0;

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
     * Called right before injecting touch/key/scroll events on a display so a dozing
     * OWN_DISPLAY_GROUP VirtualDisplay or main screen wakes up synchronously without
     * ColorFade / InputDispatcher DeviceResetEvent swallowing the click.
     */
    public void pokeDisplayInteractiveOnInput(int displayId) {
        keepAwakeController.pokeOnInput(Math.max(0, displayId));
    }

    public void setEventSink(EventSink sink) {
        this.eventSink = sink;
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
     * Fusion VirtualDisplay geometry calculation:
     * - `pinsDensity == false`: caps max side to 1600 and scales DPI proportionally so layout size stays constant.
     * - `pinsDensity == true`: Compatibility Resolution mode — caps max side to 2400 and preserves requested DPI verbatim.
     */
    public static int[] computeFusionGeometry(int reqW, int reqH, int reqDpi, boolean pinsDensity) {
        int w = reqW > 0 ? reqW : 960;
        int h = reqH > 0 ? reqH : 1280;
        int dpi = reqDpi > 0 ? reqDpi : 220;
        int maxCap = pinsDensity ? PINNED_COMPAT_MAX_CAP : SCALED_MAX_CAP;
        int maxSide = Math.max(w, h);
        float scale = maxSide > maxCap ? ((float) maxCap / (float) maxSide) : 1.0f;
        int outW = alignEven2(Math.round(w * scale));
        int outH = alignEven2(Math.round(h * scale));
        int outDpi = pinsDensity ? dpi : Math.max(72, Math.round(dpi * scale));
        return new int[]{outW, outH, outDpi};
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
                    if (!activeStreams.containsKey(0) || mainMirrorWriter == null) return;
                    int[] cur = queryRotatedDisplayMetrics(systemContext);
                    if (cur[0] != lastPhysicalW || cur[1] != lastPhysicalH) {
                        try {
                            openMainDisplay(mainMirrorWriter, lastMainMaxSize, lastMainBitrate, lastMainFps);
                        } catch (Exception ignored) {
                        }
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
        int physical = fallbackDpi;
        int override = -1;
        try {
            String wmDensity = WireProtocol.execShellCapture("wm density");
            for (String raw : wmDensity.split("\n")) {
                String line = raw.trim();
                if (line.startsWith("Override density:")) {
                    override = Integer.parseInt(line.substring("Override density:".length()).trim());
                } else if (line.startsWith("Physical density:")) {
                    physical = Integer.parseInt(line.substring("Physical density:".length()).trim());
                } else if (line.contains("density:")) {
                    physical = Integer.parseInt(line.substring(line.indexOf("density:") + 8).trim());
                }
            }
        } catch (Throwable ignored) {
        }
        return override > 0 ? override : (physical > 0 ? physical : fallbackDpi);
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

    private static void ensureDeviceAwakeForInteractiveSession() {
        try {
            String wake = WireProtocol.execShellCapture("dumpsys power | grep mWakefulness=");
            if (!wake.contains("Awake")) {
                WireProtocol.execShellCapture("input keyevent 224 >/dev/null 2>&1; wm dismiss-keyguard >/dev/null 2>&1 || true");
            }
        } catch (Throwable ignored) {
        }
    }

    public synchronized void openMainDisplay(WireProtocol.Writer writer, int maxSize, int bitrate, int maxFps) throws Exception {
        ensureDeviceAwakeForInteractiveSession();
        closeDisplay(0, writer, false);
        this.mainMirrorWriter = writer;
        this.lastMainMaxSize = maxSize > 0 ? maxSize : SCALED_MAX_CAP;
        this.lastMainBitrate = bitrate > 0 ? bitrate : 8_000_000;
        this.lastMainFps = maxFps > 0 ? maxFps : 60;

        int[] phys = queryRotatedDisplayMetrics(systemContext);
        int srcW = phys[0], srcH = phys[1], dpi = phys[2];
        this.lastPhysicalW = srcW;
        this.lastPhysicalH = srcH;

        int cap = this.lastMainMaxSize;
        int outW = srcW, outH = srcH;
        if (cap > 0 && Math.max(srcW, srcH) > cap) {
            float scale = (float) cap / (float) Math.max(srcW, srcH);
            outW = Math.round(srcW * scale);
            outH = Math.round(srcH * scale);
        }
        outW = alignEven2(outW);
        outH = alignEven2(outH);

        ActiveStream stream = new ActiveStream(
                0, null, srcW, srcH, outW, outH, dpi, this.lastMainBitrate, this.lastMainFps, false, false, insetHandler);
        stream.startMainMirror(systemContext, writer);
        activeStreams.put(0, stream);
        keepAwakeController.acquireForDisplay(0);

        JSONObject opened = new JSONObject();
        opened.put("type", "display_opened");
        opened.put("display_id", 0);
        opened.put("width", stream.width);
        opened.put("height", stream.height);
        opened.put("dpi", stream.dpi);
        opened.put("is_virtual", false);
        writer.sendJson(opened);
    }

    public synchronized int openMeldAppDisplay(
            WireProtocol.Writer writer,
            String packageName,
            String activityOpt,
            int width,
            int height,
            int dpi,
            int bitrate,
            boolean pinsDensity) throws Exception {
        ensureDeviceAwakeForInteractiveSession();
        int[] geom = computeFusionGeometry(width, height, dpi, pinsDensity);
        int outW = geom[0], outH = geom[1], outDpi = geom[2];

        ActiveStream stream = new ActiveStream(
                -1,
                packageName,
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
        int vdId = stream.startIndependentVirtualDisplay(systemContext, writer);
        activeStreams.put(vdId, stream);
        keepAwakeController.acquireForDisplay(vdId);

        // Enforce local IME policy on this secondary VirtualDisplay!
        enforceLocalDisplayImePolicy(vdId);

        if (defaultFusionDarkMode != null) {
            stream.applyNightMode(defaultFusionDarkMode.booleanValue());
        }

        // Launch requested Android application onto this dedicated VirtualDisplay
        launchAppOnDisplay(packageName, activityOpt, vdId);

        JSONObject opened = new JSONObject();
        opened.put("type", "display_opened");
        opened.put("display_id", vdId);
        opened.put("package_name", packageName);
        opened.put("width", stream.width);
        opened.put("height", stream.height);
        opened.put("dpi", stream.dpi);
        opened.put("is_virtual", true);
        opened.put("vdm_backed", stream.vdmHandle != null);
        writer.sendJson(opened);
        return vdId;
    }

    /**
     * Launches a target package/activity onto `displayId` with Xiaomi Dual Apps (`auth_to_call_xspace`)
     * and Motorola multi-display (`Intent.addMotoFlags(1)`) compatibility (`S0.a.d()` parity).
     */
    public void launchAppOnDisplay(String packageName, String activityOpt, int displayId) {
        String resolvedComponent = activityOpt;
        if (resolvedComponent == null || resolvedComponent.isEmpty()) {
            String resolved = WireProtocol.execShellCapture(
                    "cmd package resolve-activity --brief -c android.intent.category.LAUNCHER " + packageName + " | tail -n 1");
            if (resolved.contains("/")) {
                resolvedComponent = resolved.trim();
            }
        }
        if (resolvedComponent != null && resolvedComponent.contains("/") && systemContext != null) {
            ComponentName cn = ComponentName.unflattenFromString(resolvedComponent);
            if (cn != null) {
                try {
                    Intent launchIntent = new Intent(Intent.ACTION_MAIN)
                            .addCategory(Intent.CATEGORY_LAUNCHER)
                            .setComponent(cn)
                            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED);
                    launchIntent.putExtra("android.intent.extra.auth_to_call_xspace", true);
                    // Motorola ReadyFor/SmartConnect secondary-display compatibility flag
                    try {
                        Method addMotoFlags = Intent.class.getMethod("addMotoFlags", int.class);
                        addMotoFlags.invoke(launchIntent, 1);
                    } catch (NoSuchMethodException ignored) {
                    }
                    Bundle opts = null;
                    if (displayId > 0) {
                        ActivityOptions ao = ActivityOptions.makeBasic();
                        ao.setLaunchDisplayId(displayId);
                        opts = ao.toBundle();
                    }
                    systemContext.startActivity(launchIntent, opts);
                    return;
                } catch (Throwable ignored) {
                }
            }
        }
        if (resolvedComponent != null && resolvedComponent.contains("/")) {
            WireProtocol.execShellCapture(
                    "am start --display " + displayId
                            + " --ez android.intent.extra.auth_to_call_xspace true"
                            + " -W -n " + resolvedComponent + " >/dev/null 2>&1 &");
        } else {
            WireProtocol.execShellCapture(
                    "monkey --pct-syskeys 0 -p " + packageName + " -c android.intent.category.LAUNCHER 1 >/dev/null 2>&1 &");
        }
    }

    public synchronized void resizeVirtualDisplay(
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
            stream.resize(newW, newH, newDpi, pinsDensity, writer);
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
                writer.sendJson(resized);
            }
        } catch (Exception ignored) {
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

    public synchronized void closeDisplay(int displayId, WireProtocol.Writer writer, boolean notify) {
        ActiveStream old = activeStreams.remove(displayId);
        keepAwakeController.releaseForDisplay(displayId, activeStreams.isEmpty());
        if (old != null) {
            EventSink sink = this.eventSink;
            if (sink != null) {
                sink.onDisplayResetInput(displayId);
            }
            old.stop();
            if (notify && writer != null) {
                try {
                    JSONObject closed = new JSONObject();
                    closed.put("type", "display_closed");
                    closed.put("display_id", displayId);
                    writer.sendJson(closed);
                } catch (Exception ignored) {
                }
            }
        }
    }

    public synchronized void closeAll() {
        for (Map.Entry<Integer, ActiveStream> e : activeStreams.entrySet()) {
            EventSink sink = this.eventSink;
            if (sink != null) {
                sink.onDisplayResetInput(e.getKey());
            }
            e.getValue().stop();
        }
        activeStreams.clear();
        keepAwakeController.releaseAll();
    }

    private void startTaskAndSecureMonitor() {
        Thread monitor = new Thread(() -> {
            int tick = 0;
            while (true) {
                try {
                    Thread.sleep(1200L);
                    if (activeStreams.isEmpty()) {
                        continue;
                    }
                    if ((tick++ & 1) == 0) {
                        for (Integer dispId : activeStreams.keySet()) {
                            if (dispId != null && dispId >= 0) {
                                keepAwakeController.maintainAwake(dispId);
                            }
                        }
                    }
                    pollFusionDisplayTasks();
                    pollSecureWindowCoverage();
                } catch (Throwable ignored) {
                }
            }
        }, "OpenMeld-DisplayMonitor");
        monitor.setDaemon(true);
        monitor.start();
    }

    private void pollFusionDisplayTasks() {
        EventSink sink = this.eventSink;
        if (sink == null) return;
        boolean hasVirtual = false;
        for (ActiveStream s : activeStreams.values()) {
            if (s.isVirtual && s.displayId > 0) {
                hasVirtual = true;
                break;
            }
        }
        if (!hasVirtual) return;

        Map<Integer, TaskSnapshot> topByDisplay = new HashMap<>();
        try {
            Class<?> atmCls = Class.forName("android.app.ActivityTaskManager");
            Object atm = atmCls.getMethod("getInstance").invoke(null);
            Object listObj = atmCls.getMethod("getTasks", int.class).invoke(atm, 50);
            if (listObj instanceof List) {
                Field dispField = null;
                Field taskIdField = null;
                Field topActField = null;
                Field actTypeField = null;
                Field visibleField = null;
                for (Object task : (List<?>) listObj) {
                    if (task == null) continue;
                    if (dispField == null) {
                        Class<?> tc = task.getClass();
                        dispField = findField(tc, "displayId");
                        taskIdField = findField(tc, "taskId");
                        topActField = findField(tc, "topActivity");
                        actTypeField = findField(tc, "topActivityType");
                        visibleField = findField(tc, "isVisible");
                    }
                    if (dispField == null) break;
                    int dId = dispField.getInt(task);
                    if (dId <= 0 || topByDisplay.containsKey(dId)) continue;
                    boolean vis = visibleField == null || visibleField.getBoolean(task);
                    if (!vis) continue;
                    int tId = taskIdField != null ? taskIdField.getInt(task) : -1;
                    int actType = actTypeField != null ? actTypeField.getInt(task) : 1;
                    String pkg = "";
                    String clsName = "";
                    if (topActField != null) {
                        Object cn = topActField.get(task);
                        if (cn instanceof ComponentName) {
                            pkg = ((ComponentName) cn).getPackageName();
                            clsName = ((ComponentName) cn).getClassName();
                        }
                    }
                    boolean isSecondaryHome = (actType == 2 || actType == 3)
                            || (ShellAttributionContext.HELPER_PACKAGE.equals(pkg)
                                    && clsName.endsWith("FusionSecondaryHomeActivity"));
                    String state = isSecondaryHome ? "home" : (pkg.isEmpty() ? "empty" : "app");
                    topByDisplay.put(dId, new TaskSnapshot(state, pkg, tId));
                }
            }
        } catch (Throwable ignored) {
            return;
        }

        for (ActiveStream s : activeStreams.values()) {
            if (!s.isVirtual || s.displayId <= 0) continue;
            TaskSnapshot snap = topByDisplay.get(s.displayId);
            if (snap == null) {
                if (SystemClock.uptimeMillis() - s.createdAtUptimeMs < 2500L) {
                    continue;
                }
                snap = new TaskSnapshot("empty", "", -1);
            } else if (s.pendingInsetRetry && s.forwardedTopInsetPx > 0 && "app".equals(snap.state)) {
                s.scheduleForwardedTopInset(s.forwardedTopInsetPx);
            }
            String sig = snap.state + "|" + snap.packageName + "|" + snap.taskId;
            if (!sig.equals(s.lastTaskSignature)) {
                s.lastTaskSignature = sig;
                try {
                    JSONObject ev = new JSONObject();
                    ev.put("type", "display_task_changed");
                    ev.put("display_id", s.displayId);
                    ev.put("state", snap.state);
                    ev.put("package_name", snap.packageName);
                    ev.put("task_id", snap.taskId);
                    sink.onControlEvent(ev);
                } catch (Exception ignored) {
                }
            }
        }
    }

    private void pollSecureWindowCoverage() {
        EventSink sink = this.eventSink;
        if (sink == null) return;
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

        TaskSnapshot(String state, String packageName, int taskId) {
            this.state = state;
            this.packageName = packageName;
            this.taskId = taskId;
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

        @Override
        public synchronized void close() {
            try {
                closeMethod.invoke(virtualDevice);
            } catch (Throwable ignored) {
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
                UserManager um = shellCtx.getSystemService(UserManager.class);
                if (um != null) {
                    List<UserHandle> profiles = um.getUserProfiles();
                    if (profiles != null && !profiles.isEmpty()) {
                        Set<UserHandle> set = new HashSet<>(profiles);
                        Object bu = builderCls.getMethod("setUsersWithMatchingAccounts", Set.class).invoke(builder, set);
                        if (bu != null) builder = bu;
                    }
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
        int displayId;
        final String packageName;
        int srcWidth;
        int srcHeight;
        int width;
        int height;
        int dpi;
        final int maxBitrate;
        final int minBitrate;
        int currentBitrate;
        int maxFps;
        final boolean isVirtual;
        boolean pinsDensity;
        final Handler insetHandler;
        final String uniqueToken = UUID.randomUUID().toString().substring(0, 8);
        final long createdAtUptimeMs = SystemClock.uptimeMillis();

        boolean capturesSecureOutput = false;
        boolean vdmImeBound = false;
        FusionVirtualDeviceBridge vdmHandle = null;
        String lastTaskSignature = "";
        Boolean lastSecureCovered = null;

        // Forwarded top titlebar inset state (`X0.W1` 24 x 250ms retry)
        final Binder insetsOwnerBinder = new Binder();
        Object insetTaskToken = null;
        int forwardedTopInsetPx = 0;
        boolean pendingInsetRetry = false;
        int insetRequestGeneration = 0;

        // Async MediaCodec & FrameAck congestion control state
        private final AtomicBoolean running = new AtomicBoolean(false);
        private MediaCodec encoder;
        private Surface encoderSurface;
        private HandlerThread callbackThread;
        private Handler callbackHandler;
        private VirtualDisplay virtualDisplay;
        private IBinder surfaceControlDisplay;

        private final Object rateLock = new Object();
        private final ArrayDeque<SentFrameEntry> inFlightFrames = new ArrayDeque<>();
        private long totalSentBytes = 0L;
        private long totalAckedBytes = 0L;
        private boolean droppingInputFrames = false;
        private long lastBitrateAdjustNs = 0L;
        private long healthySinceNs = 0L;

        ActiveStream(
                int displayId,
                String packageName,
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

        private Surface tryStartSingleEncoderAttempt(
                final WireProtocol.Writer writer,
                final int encW,
                final int encH,
                final int encFps,
                final int encBitrate,
                final boolean enableLowLatencyKey,
                final String explicitCodecName) throws Exception {
            MediaFormat fmt = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, encW, encH);
            fmt.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
            fmt.setInteger(MediaFormat.KEY_BIT_RATE, encBitrate);
            fmt.setInteger(MediaFormat.KEY_FRAME_RATE, encFps);
            fmt.setFloat("max-fps-to-encoder", (float) encFps);
            fmt.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 30);
            fmt.setInteger(MediaFormat.KEY_PRIORITY, 0);
            fmt.setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 150_000L);
            if (enableLowLatencyKey && Build.VERSION.SDK_INT >= 30) {
                fmt.setInteger("low-latency", 1);
            }

            final MediaCodec codec = (explicitCodecName != null && !explicitCodecName.isEmpty())
                    ? MediaCodec.createByCodecName(explicitCodecName)
                    : MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC);
            Surface surf = null;
            try {
                codec.setCallback(new MediaCodec.Callback() {
                    private byte[] scratch = new byte[512 * 1024];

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
                                    if (isConfig) flags |= 0x02;
                                    writer.sendVideoFrame(displayId, info.presentationTimeUs, flags, encW, encH, scratch, 0, info.size);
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
                    public void onError(MediaCodec mc, MediaCodec.CodecException e) {}

                    @Override
                    public void onOutputFormatChanged(MediaCodec mc, MediaFormat format) {}
                }, callbackHandler);

                codec.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
                surf = codec.createInputSurface();
                encoder = codec;
                encoderSurface = surf;
                running.set(true);
                codec.start();
                return surf;
            } catch (Throwable err) {
                running.set(false);
                if (encoder == codec) encoder = null;
                if (encoderSurface == surf) encoderSurface = null;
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

        /**
         * 5-Tier Hardware/Software MediaCodec H.264 Fallback Ladder:
         * Gracefully degrades FPS (`60 -> 30`) and resolution (`-> 1600 -> 1280`) or falls back to
         * `c2.android.avc.encoder` / `OMX.google.h264.encoder` whenever mid-range SoCs (e.g. Snapdragon 695
         * `c2.qti.avc.encoder`) hit concurrent multi-display macroblock/s `NO_MEMORY` (`0xfffffff4`) limits!
         */
        private Surface configureAndStartAsyncEncoder(final WireProtocol.Writer writer) throws Exception {
            if (callbackThread == null) {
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
                    // {w, h, fps, maxBitrateCap, lowLatencyKey(1/0), swCodecIdx(0=hw, 1=c2.android, 2=OMX.google)}
                    {origW, origH, maxFps, currentBitrate, 1, 0},
                    {origW, origH, 30, Math.min(currentBitrate, 8_000_000), 0, 0},
                    {dim1600[0], dim1600[1], 30, Math.min(currentBitrate, 6_000_000), 0, 0},
                    {dim1280[0], dim1280[1], 30, Math.min(currentBitrate, 5_000_000), 0, 0},
                    {dim960[0], dim960[1], 30, Math.min(currentBitrate, 4_000_000), 0, 0},
                    {dim1280[0], dim1280[1], 30, Math.min(currentBitrate, 4_000_000), 0, 1},
                    {dim1280[0], dim1280[1], 30, Math.min(currentBitrate, 4_000_000), 0, 2}
            };

            Exception lastErr = null;
            for (int i = 0; i < attempts.length; i++) {
                int candW = attempts[i][0];
                int candH = attempts[i][1];
                int candFps = attempts[i][2];
                int candBitrate = Math.max(1_000_000, attempts[i][3]);
                boolean lowLat = attempts[i][4] != 0;
                int swIdx = attempts[i][5];
                String codecName = (swIdx == 1)
                        ? "c2.android.avc.encoder"
                        : ((swIdx == 2) ? "OMX.google.h264.encoder" : null);

                // Skip duplicate (w, h, fps, lowLat, swIdx) attempts
                if (i > 0
                        && candW == attempts[i - 1][0]
                        && candH == attempts[i - 1][1]
                        && candFps == attempts[i - 1][2]
                        && attempts[i][4] == attempts[i - 1][4]
                        && swIdx == attempts[i - 1][5]) {
                    continue;
                }

                try {
                    Surface surf = tryStartSingleEncoderAttempt(
                            writer, candW, candH, candFps, candBitrate, lowLat, codecName);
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
            throw (lastErr != null) ? lastErr : new IllegalStateException("All H.264 encoder tiers failed");
        }

        private void recordFrameSent(int sizeBytes) {
            boolean shouldDrop = false;
            synchronized (rateLock) {
                totalSentBytes += sizeBytes;
                inFlightFrames.addLast(new SentFrameEntry(totalSentBytes, sizeBytes, SystemClock.elapsedRealtimeNanos()));
                long unacked = totalSentBytes - totalAckedBytes;
                if (totalAckedBytes > 0 && unacked > MAX_UNACKED_BYTES && !droppingInputFrames) {
                    droppingInputFrames = true;
                    shouldDrop = true;
                }
            }
            if (shouldDrop) {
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

            // Tier 1 (Android 12-15 or VDM fallback): Direct VirtualDisplayConfig (0xFECB)
            if (virtualDisplay == null) {
                virtualDisplay = createVirtualDisplayReflect(
                        ctx, vdName, width, height, dpi, surface, flags, false, uniqueId);
            }
            if (virtualDisplay == null) {
                int fallbackFlags = VD_FLAG_PUBLIC | VD_FLAG_PRESENTATION | VD_FLAG_OWN_CONTENT_ONLY
                        | VD_FLAG_SUPPORTS_TOUCH | VD_FLAG_ROTATES_WITH_CONTENT | VD_FLAG_TRUSTED
                        | VD_FLAG_OWN_DISPLAY_GROUP | VD_FLAG_ALWAYS_UNLOCKED
                        | VD_FLAG_TOUCH_FEEDBACK_DISABLED | VD_FLAG_OWN_FOCUS;
                virtualDisplay = createVirtualDisplayReflect(
                        ctx, vdName, width, height, dpi, surface, fallbackFlags, false, uniqueId);
            }
            if (virtualDisplay == null) {
                virtualDisplay = createVirtualDisplayReflect(
                        ctx, "OpenMeld-Compat", width, height, dpi, surface,
                        VD_FLAG_PUBLIC | VD_FLAG_OWN_CONTENT_ONLY, false, uniqueId);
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
            requestSyncFrame();
            return this.displayId;
        }

        void applyNightMode(boolean darkMode) {
            FusionVirtualDeviceBridge vdm = this.vdmHandle;
            if (vdm != null && displayId > 0) {
                vdm.setDisplayNightMode(displayId, darkMode);
            }
        }

        synchronized void resize(int newW, int newH, int newDpi, boolean newPinsDensity, WireProtocol.Writer writer) throws Exception {
            this.pinsDensity = newPinsDensity;
            if (virtualDisplay == null || (newW == width && newH == height && newDpi == dpi)) {
                return;
            }
            virtualDisplay.resize(newW, newH, newDpi);
            releaseEncoderOnly();

            this.srcWidth = newW;
            this.srcHeight = newH;
            this.width = newW;
            this.height = newH;
            this.dpi = newDpi;
            Surface newSurface = configureAndStartAsyncEncoder(writer);
            virtualDisplay.setSurface(newSurface);
        }

        /**
         * Hardened `WindowContainerTransaction.addInsetsSource` (`X0.W1.c()` 24 x 250ms retry parity):
         * Retries every 250ms up to 24 times while an app's root task is launching onto `displayId`,
         * and keeps `pendingInsetRetry = true` if no foreground task appears within 6s.
         */
        synchronized void scheduleForwardedTopInset(final int topPx) {
            this.forwardedTopInsetPx = topPx;
            final int gen = ++insetRequestGeneration;
            if (displayId <= 0 || !running.get()) {
                return;
            }
            if (insetHandler != null) {
                insetHandler.post(() -> attemptApplyInsetWithRetry(gen, topPx, 0));
            } else {
                attemptApplyInsetWithRetry(gen, topPx, MAX_INSET_RETRIES);
            }
        }

        private synchronized void attemptApplyInsetWithRetry(final int gen, final int topPx, final int attempt) {
            if (gen != insetRequestGeneration || displayId <= 0 || (!running.get() && topPx > 0)) {
                return;
            }
            try {
                if (topPx <= 0) {
                    if (insetTaskToken != null) {
                        removeInsetsSourceReflect(insetTaskToken, insetsOwnerBinder);
                        insetTaskToken = null;
                    }
                    pendingInsetRetry = false;
                    return;
                }

                Object taskToken = findTopTaskTokenOnDisplay(displayId);
                if (taskToken == null) {
                    if (attempt + 1 < MAX_INSET_RETRIES && insetHandler != null && running.get()) {
                        pendingInsetRetry = true;
                        insetHandler.postDelayed(
                                () -> attemptApplyInsetWithRetry(gen, topPx, attempt + 1),
                                INSET_RETRY_INTERVAL_MS);
                    } else {
                        pendingInsetRetry = true;
                    }
                    return;
                }

                if (insetTaskToken != null) {
                    removeInsetsSourceReflect(insetTaskToken, insetsOwnerBinder);
                    insetTaskToken = null;
                }
                addInsetsSourceReflect(taskToken, insetsOwnerBinder, new Rect(0, 0, width, topPx));
                insetTaskToken = taskToken;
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

        private void releaseEncoderOnly() {
            running.set(false);
            if (encoder != null) {
                try { encoder.stop(); } catch (Throwable ignored) {}
                try { encoder.release(); } catch (Throwable ignored) {}
                encoder = null;
            }
            if (encoderSurface != null) {
                try { encoderSurface.release(); } catch (Throwable ignored) {}
                encoderSurface = null;
            }
        }

        synchronized void stop() {
            running.set(false);
            insetRequestGeneration++;
            pendingInsetRetry = false;
            if (insetTaskToken != null) {
                removeInsetsSourceReflect(insetTaskToken, insetsOwnerBinder);
                insetTaskToken = null;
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
            if (callbackThread != null) {
                callbackThread.quitSafely();
                callbackThread = null;
                callbackHandler = null;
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
        // SCREEN_BRIGHT_WAKE_LOCK (10) | ON_AFTER_RELEASE (0x20000000) == 536870922
        private static final int DISPLAY_BRIGHT_WAKE_FLAGS = 536870922;
        private static final int WAKE_REASON_APPLICATION = resolveStaticInt(PowerManager.class, "WAKE_REASON_APPLICATION", 2);
        private static final int USER_ACTIVITY_EVENT_OTHER = resolveStaticInt(PowerManager.class, "USER_ACTIVITY_EVENT_OTHER", 0);

        private final Context ctx;
        private final PowerManager powerManager;
        private final DisplayManager displayManager;
        private final Map<Integer, PowerManager.WakeLock> displayWakeLocks = new ConcurrentHashMap<>();
        private final Map<Integer, Long> lastInputPokeUptimeMs = new ConcurrentHashMap<>();
        private PowerManager.WakeLock sessionPartialWakeLock;

        private volatile Object iPowerManager;
        private volatile Method isDisplayInteractiveMethod;
        private volatile Method wakeUpWithDisplayIdMethod;
        private volatile Method wakeUpDefaultMethod;
        private volatile Method userActivityDisplayMethod;
        private volatile Method userActivityContextMethod;
        private volatile Method newDisplayWakeLockMethod;
        private volatile boolean newDisplayWakeLockProbed;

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

        synchronized void acquireForDisplay(int displayId) {
            if (displayId < 0) return;
            ensureSessionPartialLock();
            ensureDisplayBrightLock(displayId);
            wakeAndTouchDisplay(displayId, true);
        }

        synchronized void releaseForDisplay(int displayId, boolean noRemainingStreams) {
            lastInputPokeUptimeMs.remove(displayId);
            PowerManager.WakeLock wl = displayWakeLocks.remove(displayId);
            if (wl != null) {
                try {
                    if (wl.isHeld()) wl.release();
                } catch (Throwable ignored) {
                }
            }
            if (noRemainingStreams) {
                releaseSessionPartialLock();
            }
        }

        synchronized void releaseAll() {
            lastInputPokeUptimeMs.clear();
            for (PowerManager.WakeLock wl : displayWakeLocks.values()) {
                try {
                    if (wl != null && wl.isHeld()) wl.release();
                } catch (Throwable ignored) {
                }
            }
            displayWakeLocks.clear();
            releaseSessionPartialLock();
        }

        void maintainAwake(int displayId) {
            if (displayId < 0) return;
            ensureDisplayBrightLock(displayId);
            boolean interactive = isDisplayInteractive(displayId);
            wakeAndTouchDisplay(displayId, !interactive);
        }

        void pokeOnInput(int displayId) {
            if (displayId < 0) return;
            long now = SystemClock.uptimeMillis();
            boolean interactive = isDisplayInteractive(displayId);
            Long prev = lastInputPokeUptimeMs.get(displayId);
            if (interactive && prev != null && (now - prev.longValue()) < 1500L) {
                return;
            }
            lastInputPokeUptimeMs.put(displayId, now);
            wakeAndTouchDisplay(displayId, !interactive);
        }

        private synchronized void ensureSessionPartialLock() {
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

        private synchronized void releaseSessionPartialLock() {
            if (sessionPartialWakeLock != null) {
                try {
                    if (sessionPartialWakeLock.isHeld()) sessionPartialWakeLock.release();
                } catch (Throwable ignored) {
                }
            }
        }

        private synchronized void ensureDisplayBrightLock(int displayId) {
            if (powerManager == null) return;
            PowerManager.WakeLock existing = displayWakeLocks.get(displayId);
            if (existing != null && existing.isHeld()) {
                return;
            }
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
                PowerManager.WakeLock wl = null;
                String tag = "OpenMeld:display:" + displayId;
                if (newDisplayWakeLockMethod != null) {
                    wl = (PowerManager.WakeLock) newDisplayWakeLockMethod.invoke(
                            powerManager, DISPLAY_BRIGHT_WAKE_FLAGS, tag, Integer.valueOf(displayId));
                } else if (displayId == 0) {
                    wl = powerManager.newWakeLock(DISPLAY_BRIGHT_WAKE_FLAGS, tag);
                } else if (displayManager != null && ctx != null) {
                    Display d = displayManager.getDisplay(displayId);
                    if (d != null) {
                        PowerManager dpm = (PowerManager) ctx.createDisplayContext(d).getSystemService(Context.POWER_SERVICE);
                        if (dpm != null) {
                            wl = dpm.newWakeLock(DISPLAY_BRIGHT_WAKE_FLAGS, tag);
                        }
                    }
                }
                if (wl != null) {
                    wl.setReferenceCounted(false);
                    wl.acquire();
                    displayWakeLocks.put(displayId, wl);
                }
            } catch (Throwable ignored) {
            }
        }

        boolean isDisplayInteractive(int displayId) {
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

        private void wakeAndTouchDisplay(int displayId, boolean forceWakeUp) {
            long now = SystemClock.uptimeMillis();
            if (forceWakeUp) {
                try {
                    Object ipm = getIPowerManager();
                    if (ipm != null) {
                        if (wakeUpWithDisplayIdMethod == null && wakeUpDefaultMethod == null) {
                            try {
                                wakeUpWithDisplayIdMethod = ipm.getClass().getMethod(
                                        "wakeUpWithDisplayId", long.class, int.class, String.class, String.class, int.class);
                            } catch (NoSuchMethodException e) {
                                wakeUpDefaultMethod = ipm.getClass().getMethod(
                                        "wakeUp", long.class, int.class, String.class, String.class);
                            }
                        }
                        if (wakeUpWithDisplayIdMethod != null) {
                            wakeUpWithDisplayIdMethod.invoke(
                                    ipm, now, WAKE_REASON_APPLICATION, "OpenMeld display keep awake", "com.android.shell", displayId);
                        } else if (wakeUpDefaultMethod != null && displayId == 0) {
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
            if (displayManager != null && ctx != null) {
                try {
                    Display d = displayManager.getDisplay(displayId);
                    if (d != null) {
                        PowerManager dpm = (PowerManager) ctx.createDisplayContext(d).getSystemService(Context.POWER_SERVICE);
                        if (dpm != null) {
                            if (userActivityContextMethod == null) {
                                userActivityContextMethod = dpm.getClass().getMethod("userActivity", long.class, int.class, int.class);
                            }
                            userActivityContextMethod.invoke(dpm, now, USER_ACTIVITY_EVENT_OTHER, 0);
                        }
                    }
                } catch (Throwable ignored) {
                }
            }
        }
    }
}
