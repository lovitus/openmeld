package org.openmeld.server;

import android.content.Context;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.graphics.Rect;
import android.util.DisplayMetrics;
import android.view.Display;
import android.view.Surface;

import org.json.JSONObject;

import java.lang.reflect.Constructor;
import java.lang.reflect.Method;
import java.nio.ByteBuffer;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Manages both Display 0 (Main Phone Screen Mirror) and Android 14+ Meld Mode
 * independent per-app VirtualDisplays with dynamic resize and hardware H.264 encoding.
 */
public final class DisplaySessionManager {
    // Public & hidden VirtualDisplay flags (Android 12 - 16)
    private static final int VD_FLAG_PUBLIC                     = 1 << 0;  // 1
    private static final int VD_FLAG_OWN_CONTENT_ONLY           = 1 << 3;  // 8
    private static final int VD_FLAG_AUTO_MIRROR                = 1 << 4;  // 16
    private static final int VD_FLAG_SUPPORTS_TOUCH             = 1 << 6;  // 64
    private static final int VD_FLAG_ROTATES_WITH_CONTENT       = 1 << 7;  // 128
    private static final int VD_FLAG_DESTROY_CONTENT_ON_REMOVAL = 1 << 8;  // 256
    private static final int VD_FLAG_TRUSTED                    = 1 << 10; // 1024
    private static final int VD_FLAG_OWN_DISPLAY_GROUP          = 1 << 11; // 2048
    private static final int VD_FLAG_ALWAYS_UNLOCKED            = 1 << 12; // 4096
    private static final int VD_FLAG_TOUCH_FEEDBACK_DISABLED    = 1 << 13; // 8192
    private static final int VD_FLAG_OWN_FOCUS                  = 1 << 14; // 16384

    private final Context systemContext;
    private final Map<Integer, ActiveStream> activeStreams = new ConcurrentHashMap<>();
    private DisplayManager.DisplayListener rotationListener;
    private int lastMainMaxSize = 1600;
    private int lastMainBitrate = 8_000_000;
    private int lastMainFps = 60;
    private volatile WireProtocol.Writer mainMirrorWriter;
    private int lastPhysicalW = 0;
    private int lastPhysicalH = 0;

    public DisplaySessionManager(Context systemContext) {
        this.systemContext = systemContext;
        registerMainRotationWatcher();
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

    private static int align8(int v) {
        int a = (v / 8) * 8;
        return Math.max(256, a);
    }

    public static int[] queryRotatedDisplayMetrics(Context ctx) {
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
        int w = 1200, h = 1920, dpi = 240;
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
            String wmDensity = WireProtocol.execShellCapture("wm density");
            for (String line : wmDensity.split("\n")) {
                if (line.contains("density:")) {
                    dpi = Integer.parseInt(line.substring(line.indexOf("density:") + 8).trim());
                }
            }
        } catch (Exception ignored) {
        }
        return new int[]{w, h, dpi};
    }

    public synchronized void openMainDisplay(WireProtocol.Writer writer, int maxSize, int bitrate, int maxFps) throws Exception {
        closeDisplay(0, writer, false);
        this.mainMirrorWriter = writer;
        this.lastMainMaxSize = maxSize;
        this.lastMainBitrate = bitrate;
        this.lastMainFps = maxFps;

        int[] phys = queryRotatedDisplayMetrics(systemContext);
        int srcW = phys[0], srcH = phys[1], dpi = phys[2];
        this.lastPhysicalW = srcW;
        this.lastPhysicalH = srcH;
        int outW = srcW, outH = srcH;
        if (maxSize > 0 && Math.max(srcW, srcH) > maxSize) {
            if (srcW >= srcH) {
                outW = maxSize;
                outH = (int) ((long) srcH * maxSize / srcW);
            } else {
                outH = maxSize;
                outW = (int) ((long) srcW * maxSize / srcH);
            }
        }
        outW = align8(outW);
        outH = align8(outH);

        ActiveStream stream = new ActiveStream(0, null, outW, outH, dpi, bitrate > 0 ? bitrate : 8_000_000, maxFps > 0 ? maxFps : 60, false);
        stream.startMainMirror(systemContext, srcW, srcH, writer);
        activeStreams.put(0, stream);

        JSONObject opened = new JSONObject();
        opened.put("type", "display_opened");
        opened.put("display_id", 0);
        opened.put("width", outW);
        opened.put("height", outH);
        opened.put("dpi", dpi);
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
            int bitrate) throws Exception {
        int outW = align8(width > 0 ? width : 960);
        int outH = align8(height > 0 ? height : 1280);
        int outDpi = dpi > 0 ? dpi : 220;

        ActiveStream stream = new ActiveStream(-1, packageName, outW, outH, outDpi, bitrate > 0 ? bitrate : 6_000_000, 60, true);
        int vdId = stream.startIndependentVirtualDisplay(systemContext, writer);
        activeStreams.put(vdId, stream);

        // Launch requested Android application onto this dedicated VirtualDisplay
        launchAppOnDisplay(packageName, activityOpt, vdId);

        JSONObject opened = new JSONObject();
        opened.put("type", "display_opened");
        opened.put("display_id", vdId);
        opened.put("package_name", packageName);
        opened.put("width", outW);
        opened.put("height", outH);
        opened.put("dpi", outDpi);
        opened.put("is_virtual", true);
        writer.sendJson(opened);
        return vdId;
    }

    public void launchAppOnDisplay(String packageName, String activityOpt, int displayId) {
        String resolvedComponent = activityOpt;
        if (resolvedComponent == null || resolvedComponent.isEmpty()) {
            String resolved = WireProtocol.execShellCapture(
                    "cmd package resolve-activity --brief -c android.intent.category.LAUNCHER " + packageName + " | tail -n 1");
            if (resolved.contains("/")) {
                resolvedComponent = resolved.trim();
            }
        }
        if (resolvedComponent != null && resolvedComponent.contains("/")) {
            WireProtocol.execShellCapture(
                    "am start --display " + displayId + " -W -n " + resolvedComponent + " >/dev/null 2>&1 &");
        } else {
            WireProtocol.execShellCapture(
                    "monkey --pct-syskeys 0 -p " + packageName + " -c android.intent.category.LAUNCHER 1 >/dev/null 2>&1 &");
        }
    }

    public synchronized void resizeVirtualDisplay(int displayId, int width, int height, int dpi, WireProtocol.Writer writer) {
        ActiveStream stream = activeStreams.get(displayId);
        if (stream == null || !stream.isVirtual) {
            return;
        }
        try {
            int newW = align8(width);
            int newH = align8(height);
            int newDpi = dpi > 0 ? dpi : stream.dpi;
            stream.resize(newW, newH, newDpi, writer);
            if (writer != null) {
                JSONObject resized = new JSONObject();
                resized.put("type", "display_opened");
                resized.put("display_id", displayId);
                if (stream.packageName != null) resized.put("package_name", stream.packageName);
                resized.put("width", newW);
                resized.put("height", newH);
                resized.put("dpi", newDpi);
                resized.put("is_virtual", true);
                writer.sendJson(resized);
            }
        } catch (Exception ignored) {
        }
    }

    public synchronized void closeDisplay(int displayId, WireProtocol.Writer writer, boolean notify) {
        ActiveStream old = activeStreams.remove(displayId);
        if (old != null) {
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
        for (ActiveStream s : activeStreams.values()) {
            s.stop();
        }
        activeStreams.clear();
    }

    private static final class ActiveStream {
        int displayId;
        final String packageName;
        int width;
        int height;
        int dpi;
        final int bitrate;
        final int maxFps;
        final boolean isVirtual;

        private final AtomicBoolean running = new AtomicBoolean(false);
        private MediaCodec encoder;
        private Surface encoderSurface;
        private VirtualDisplay virtualDisplay;
        private IBinder surfaceControlDisplay;
        private Thread encodeThread;

        ActiveStream(int displayId, String packageName, int width, int height, int dpi, int bitrate, int maxFps, boolean isVirtual) {
            this.displayId = displayId;
            this.packageName = packageName;
            this.width = width;
            this.height = height;
            this.dpi = dpi;
            this.bitrate = bitrate;
            this.maxFps = maxFps;
            this.isVirtual = isVirtual;
        }

        private Surface configureEncoder() throws Exception {
            MediaFormat fmt = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height);
            fmt.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
            fmt.setInteger(MediaFormat.KEY_BIT_RATE, bitrate);
            fmt.setInteger(MediaFormat.KEY_FRAME_RATE, maxFps);
            fmt.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2);
            fmt.setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000L);
            if (Build.VERSION.SDK_INT >= 30) {
                fmt.setInteger("low-latency", 1);
            }
            encoder = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC);
            encoder.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            encoderSurface = encoder.createInputSurface();
            encoder.start();
            return encoderSurface;
        }

        void startMainMirror(Context ctx, int physW, int physH, WireProtocol.Writer writer) throws Exception {
            Surface surface = configureEncoder();
            // Tier 1: DisplayManager mirror VirtualDisplay (Android 14+ / One UI 6.0 compatible)
            virtualDisplay = createVirtualDisplayReflect(ctx, "OpenMeld-Mirror", width, height, dpi, surface,
                    VD_FLAG_PUBLIC | VD_FLAG_AUTO_MIRROR, true);
            if (virtualDisplay == null) {
                // Tier 2: SurfaceControl display mirror fallback (Android 12/13)
                surfaceControlDisplay = createSurfaceControlMirror(surface, physW, physH, width, height);
            }
            if (virtualDisplay == null && surfaceControlDisplay == null) {
                throw new IllegalStateException("Unable to create main mirror display via DisplayManager or SurfaceControl");
            }
            running.set(true);
            startEncodeLoop(writer);
        }

        int startIndependentVirtualDisplay(Context ctx, WireProtocol.Writer writer) throws Exception {
            Surface surface = configureEncoder();
            // Note: Deliberately exclude SYSTEM_DECORATIONS (512) so Samsung One UI 6.0 opens a clean single-app window rather than DeX desktop.
            int flags = VD_FLAG_PUBLIC
                    | VD_FLAG_OWN_CONTENT_ONLY
                    | VD_FLAG_SUPPORTS_TOUCH
                    | VD_FLAG_ROTATES_WITH_CONTENT
                    | VD_FLAG_DESTROY_CONTENT_ON_REMOVAL
                    | VD_FLAG_TRUSTED;
            if (Build.VERSION.SDK_INT >= 34) {
                flags |= VD_FLAG_OWN_DISPLAY_GROUP
                        | VD_FLAG_ALWAYS_UNLOCKED
                        | VD_FLAG_TOUCH_FEEDBACK_DISABLED
                        | VD_FLAG_OWN_FOCUS;
            }
            virtualDisplay = createVirtualDisplayReflect(
                    ctx,
                    "OpenMeld-" + (packageName != null ? packageName : "App"),
                    width,
                    height,
                    dpi,
                    surface,
                    flags,
                    false);
            if (virtualDisplay == null) {
                // Fallback with baseline public flags if OEM blocks TRUSTED/OWN_FOCUS
                virtualDisplay = createVirtualDisplayReflect(
                        ctx,
                        "OpenMeld-Compat",
                        width,
                        height,
                        dpi,
                        surface,
                        VD_FLAG_PUBLIC | VD_FLAG_OWN_CONTENT_ONLY | VD_FLAG_DESTROY_CONTENT_ON_REMOVAL,
                        false);
            }
            if (virtualDisplay == null) {
                throw new IllegalStateException("DisplayManager rejected independent VirtualDisplay creation");
            }
            Display d = virtualDisplay.getDisplay();
            this.displayId = d.getDisplayId();
            running.set(true);
            startEncodeLoop(writer);
            return this.displayId;
        }

        synchronized void resize(int newW, int newH, int newDpi, WireProtocol.Writer writer) throws Exception {
            if (virtualDisplay == null || (newW == width && newH == height && newDpi == dpi)) {
                return;
            }
            running.set(false);
            if (encodeThread != null) {
                encodeThread.join(400);
            }
            releaseEncoderOnly();

            this.width = newW;
            this.height = newH;
            this.dpi = newDpi;
            Surface newSurface = configureEncoder();
            virtualDisplay.resize(newW, newH, newDpi);
            virtualDisplay.setSurface(newSurface);

            running.set(true);
            startEncodeLoop(writer);
        }

        private void startEncodeLoop(final WireProtocol.Writer writer) {
            encodeThread = new Thread(() -> {
                MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
                byte[] scratch = new byte[512 * 1024];
                while (running.get()) {
                    try {
                        int outIdx = encoder.dequeueOutputBuffer(info, 25_000);
                        if (outIdx >= 0) {
                            if (info.size > 0) {
                                ByteBuffer ob = encoder.getOutputBuffer(outIdx);
                                if (ob != null) {
                                    ob.position(info.offset);
                                    ob.limit(info.offset + info.size);
                                    if (info.size > scratch.length) {
                                        scratch = new byte[info.size];
                                    }
                                    ob.get(scratch, 0, info.size);
                                    byte flags = 0;
                                    if ((info.flags & MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0) flags |= 0x01;
                                    if ((info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0) flags |= 0x02;
                                    writer.sendVideoFrame(displayId, info.presentationTimeUs, flags, width, height, scratch, 0, info.size);
                                }
                            }
                            encoder.releaseOutputBuffer(outIdx, false);
                        }
                    } catch (Exception e) {
                        break;
                    }
                }
            }, "OpenMeld-Enc-" + displayId);
            encodeThread.setDaemon(true);
            encodeThread.start();
        }

        private static VirtualDisplay createVirtualDisplayReflect(
                Context ctx,
                String name,
                int w,
                int h,
                int dpi,
                Surface surface,
                int flags,
                boolean mirrorDefaultDisplay) {
            // Strategy A (Mirroring Main Screen on Android 14+): AOSP hidden static DisplayManager.createVirtualDisplay(name, w, h, displayIdToMirror=0, surface)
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

            // Strategy B: Android 14+ VirtualDisplayConfig.Builder via DisplayManager (using com.android.shell context)
            try {
                Class<?> builderCls = Class.forName("android.hardware.display.VirtualDisplayConfig$Builder");
                Constructor<?> ctor = builderCls.getConstructor(String.class, int.class, int.class, int.class);
                Object builder = ctor.newInstance(name, w, h, dpi);
                builderCls.getMethod("setFlags", int.class).invoke(builder, flags);
                builderCls.getMethod("setSurface", Surface.class).invoke(builder, surface);
                if (mirrorDefaultDisplay) {
                    try {
                        builderCls.getMethod("setDisplayIdToMirror", int.class).invoke(builder, 0);
                    } catch (NoSuchMethodException ignored) {
                    }
                }
                Object config = builderCls.getMethod("build").invoke(builder);

                Class<?> vcCls = Class.forName("android.hardware.display.VirtualDisplayConfig");
                if (ctx != null) {
                    DisplayManager dm = (DisplayManager) ctx.getSystemService(Context.DISPLAY_SERVICE);
                    if (dm != null) {
                        for (Method m : DisplayManager.class.getMethods()) {
                            if (m.getName().equals("createVirtualDisplay")
                                    && m.getParameterCount() >= 1
                                    && m.getParameterTypes()[0].equals(vcCls)) {
                                Object[] args = new Object[m.getParameterCount()];
                                args[0] = config;
                                VirtualDisplay vd = (VirtualDisplay) m.invoke(dm, args);
                                if (vd != null) return vd;
                            }
                        }
                    }
                }
            } catch (Throwable t) {
                System.err.println("VirtualDisplayConfig strategy notice (" + flags + "): " + t);
            }

            // Strategy C: Standard DisplayManager.createVirtualDisplay (works cleanly once Context package is com.android.shell)
            try {
                if (ctx != null) {
                    DisplayManager dm = (DisplayManager) ctx.getSystemService(Context.DISPLAY_SERVICE);
                    if (dm != null) {
                        return dm.createVirtualDisplay(name, w, h, dpi, surface, flags);
                    }
                }
            } catch (Throwable t) {
                System.err.println("DisplayManager.createVirtualDisplay notice (" + flags + "): " + t);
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
            if (encoder != null) {
                try { encoder.stop(); } catch (Exception ignored) {}
                try { encoder.release(); } catch (Exception ignored) {}
                encoder = null;
            }
            if (encoderSurface != null) {
                try { encoderSurface.release(); } catch (Exception ignored) {}
                encoderSurface = null;
            }
        }

        void stop() {
            running.set(false);
            if (encodeThread != null) {
                encodeThread.interrupt();
            }
            if (virtualDisplay != null) {
                try { virtualDisplay.release(); } catch (Exception ignored) {}
                virtualDisplay = null;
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
