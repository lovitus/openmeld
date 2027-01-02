package org.openmeld.server;

import android.app.ActivityOptions;
import android.content.ClipData;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Typeface;
import android.hardware.display.DisplayManager;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.net.Uri;
import android.os.BatteryManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Looper;
import android.os.PowerManager;
import android.os.SystemClock;
import android.os.UserHandle;
import android.util.Log;
import android.view.Display;
import android.view.KeyEvent;

import org.json.JSONObject;

import java.io.Closeable;
import java.io.DataInputStream;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;

/**
 * Main entry point for `openmeld-server.dex` launched via ADB `app_process` (UID 2000 shell).
 * Bridges OpenMeld Desktop continuity across USB ADB (`localabstract:openmeld`),
 * LAN/P2P TCP (`0.0.0.0:27185`), and the companion `openmeld-helper.apk` (`127.0.0.1:27186`).
 *
 * Realtime Architecture:
 * - `FRAME_INPUT_FAST` and `FRAME_CALL_AUDIO_PCM` execute directly on the high-priority socket reader thread
 *   with ZERO head-of-line blocking behind JSON control, VirtualDisplay creation, or filesystem/icon RPCs.
 * - `FRAME_PING` -> `realtimeOutExecutor` (never stalls input reads even if a large video/file packet is flushing).
 * - `imeControlExecutor` -> strict FIFO ordering for IME composing, commit, editor commands, and fast control.
 * - `displayControlExecutor` -> ordered display lifecycle + latest-wins `resize_virtual_display` coalescing (`MirrorServerMain.a0` parity).
 * - `fileWriteExecutor` -> strict FIFO ordering across `fs_write_begin` and `FRAME_FILE_CHUNK`.
 * - `asyncQueryExecutor` -> parallel background pool for `list_apps_request`, `fs_*`, `storage_analyze_request`, `mcp_observe_request`.
 */
public final class OpenMeldServer {
    public static final String SERVER_VERSION = "0.7.4";
    private static final Object TYPEFACE_INIT_LOCK = new Object();
    private static volatile boolean systemTypefaceInitialized = false;
    private static final String MELD_IME_ID = ImeWatchdogMain.MELD_IME_ID;
    private static final int SOCKET_RECV_BUF_BYTES = 256 * 1024;
    private static final int SOCKET_SEND_BUF_BYTES = 512 * 1024;
    private static final int IPTOS_LOWDELAY = 0x10;

    private final Context systemContext;
    private final PowerManager powerManager;
    private final BatteryManager batteryManager;
    private final DisplayManager systemDisplayManager;
    private final DisplaySessionManager displayManager;
    private final InputAndCallBridge inputAndCall;
    private final AudioCaptureEngine audioEngine;
    private final PstnCallEngine pstnCallEngine;
    private final PrivilegedNotificationEngine notificationEngine;
    private final FileAndPackageEngine fileEngine;
    private final McpUiObserver mcpObserver;

    // Isolated non-blocking executors preventing Head-of-Line input stalls
    private final ExecutorService realtimeOutExecutor = newSingleDaemonExecutor("OpenMeld-RealtimeOut", Thread.MAX_PRIORITY);
    private final ExecutorService helperAsyncExecutor = newSingleDaemonExecutor("OpenMeld-HelperOut", Thread.NORM_PRIORITY + 1);
    private final ExecutorService imeControlExecutor = newSingleDaemonExecutor("OpenMeld-ImeCtrl", Thread.NORM_PRIORITY + 2);
    private final ExecutorService displayControlExecutor = newSingleDaemonExecutor("OpenMeld-DisplayCtrl", Thread.NORM_PRIORITY + 1);
    private final ExecutorService fileWriteExecutor = newSingleDaemonExecutor("OpenMeld-FileWrite", Thread.NORM_PRIORITY);
    private final ExecutorService asyncQueryExecutor = newFixedDaemonPool("OpenMeld-AsyncRpc", 4, Thread.NORM_PRIORITY);

    private static final class PendingResizeRequest {
        final int displayId;
        final int width;
        final int height;
        final int dpi;
        final boolean pinsDensity;
        final WireProtocol.Writer writer;

        PendingResizeRequest(int displayId, int width, int height, int dpi, boolean pinsDensity, WireProtocol.Writer writer) {
            this.displayId = displayId;
            this.width = width;
            this.height = height;
            this.dpi = dpi;
            this.pinsDensity = pinsDensity;
            this.writer = writer;
        }
    }

    private static final class HelperConnection {
        final WireProtocol.Writer writer;
        volatile int userId = 0;
        volatile int uid = -1;
        volatile int pid = -1;
        volatile boolean imeServiceActive = false;
        volatile boolean anyEditorBound = false;
        volatile int lastImeDisplayId = 0;
        final Set<Integer> boundDisplays = ConcurrentHashMap.newKeySet();

        HelperConnection(WireProtocol.Writer writer) {
            this.writer = writer;
        }
    }

    private final Map<Integer, PendingResizeRequest> pendingResizesByDisplay = new ConcurrentHashMap<>();
    private final List<WireProtocol.Writer> desktopClients = new CopyOnWriteArrayList<>();
    private final CopyOnWriteArrayList<HelperConnection> helperConnections = new CopyOnWriteArrayList<>();
    private final Map<Integer, String> savedProfileUserImes = new ConcurrentHashMap<>();
    private final Set<Integer> enabledProfileImeUsers = ConcurrentHashMap.newKeySet();
    private final Object handoffWakeLock = new Object();
    private final Object imeStateLock = new Object();
    private final Object telemetryStateLock = new Object();
    private final Map<Integer, float[]> activeDragCatchersByDisplay = new ConcurrentHashMap<>();
    private volatile boolean imeBridgeEnabled = true;
    private volatile String savedUserIme = null;
    private volatile String lastClipboardSha = "";
    private volatile boolean colorOsGrantBlocked = false;
    private volatile int lastHelperBatteryLevel = -1;
    private volatile Boolean lastHelperBatteryCharging = null;
    private volatile DeviceTelemetrySnapshot lastEmittedTelemetry = null;
    private final AtomicLong lastDragCatcherArmUptimeMs = new AtomicLong(0L);

    private static final class DeviceTelemetrySnapshot {
        final int batteryLevel;
        final boolean batteryCharging;
        final boolean screenOn;
        final boolean keyguardLocked;

        DeviceTelemetrySnapshot(int batteryLevel, boolean batteryCharging, boolean screenOn, boolean keyguardLocked) {
            this.batteryLevel = batteryLevel;
            this.batteryCharging = batteryCharging;
            this.screenOn = screenOn;
            this.keyguardLocked = keyguardLocked;
        }

        boolean sameAs(DeviceTelemetrySnapshot other) {
            return other != null
                    && this.batteryLevel == other.batteryLevel
                    && this.batteryCharging == other.batteryCharging
                    && this.screenOn == other.screenOn
                    && this.keyguardLocked == other.keyguardLocked;
        }
    }

    private void runDelayedTelemetryAndKeyguardCheck() {
        displayManager.emitKeyguardStateIfChanged(false);
        emitDeviceTelemetryIfChanged(false);
    }

    private final Runnable delayedTelemetryCheck180 = () -> runDelayedTelemetryAndKeyguardCheck();
    private final Runnable delayedTelemetryCheck550 = () -> runDelayedTelemetryAndKeyguardCheck();
    private final Runnable delayedUnlockCheck220 = () -> runDelayedTelemetryAndKeyguardCheck();
    private final Runnable delayedUnlockCheck650 = () -> runDelayedTelemetryAndKeyguardCheck();

    private static ExecutorService newSingleDaemonExecutor(final String name, final int priority) {
        return Executors.newSingleThreadExecutor(r -> {
            Thread t = new Thread(r, name);
            t.setDaemon(true);
            t.setPriority(Math.min(Thread.MAX_PRIORITY, Math.max(Thread.MIN_PRIORITY, priority)));
            return t;
        });
    }

    private static ExecutorService newFixedDaemonPool(final String prefix, int threads, final int priority) {
        final AtomicInteger seq = new AtomicInteger(1);
        return Executors.newFixedThreadPool(threads, r -> {
            Thread t = new Thread(r, prefix + "-" + seq.getAndIncrement());
            t.setDaemon(true);
            t.setPriority(Math.min(Thread.MAX_PRIORITY, Math.max(Thread.MIN_PRIORITY, priority)));
            return t;
        });
    }

    private static void tuneTcpSocket(Socket sock) {
        if (sock == null) return;
        try { sock.setTcpNoDelay(true); } catch (Throwable ignored) {}
        try { sock.setReceiveBufferSize(SOCKET_RECV_BUF_BYTES); } catch (Throwable ignored) {}
        try { sock.setSendBufferSize(SOCKET_SEND_BUF_BYTES); } catch (Throwable ignored) {}
        try { sock.setTrafficClass(IPTOS_LOWDELAY); } catch (Throwable ignored) {}
        try { sock.setPerformancePreferences(0, 2, 1); } catch (Throwable ignored) {}
    }

    private static void tuneLocalSocket(LocalSocket sock) {
        if (sock == null) return;
        try { sock.setReceiveBufferSize(SOCKET_RECV_BUF_BYTES); } catch (Throwable ignored) {}
        try { sock.setSendBufferSize(SOCKET_SEND_BUF_BYTES); } catch (Throwable ignored) {}
    }

    private static boolean isUsableTypeface(Typeface tf) {
        if (tf == null) {
            return false;
        }
        try {
            Field nativeField = Typeface.class.getDeclaredField("native_instance");
            nativeField.setAccessible(true);
            return nativeField.getLong(tf) != 0L;
        } catch (Throwable ignored) {
            return true;
        }
    }

    /**
     * Thread-safe, idempotent bootstrap for {@link Typeface} and {@code libhwui.so}'s native
     * {@code gDefaultTypeface} in standalone {@code app_process} (where {@code ZygoteInit.preload()}
     * never ran). Prevents {@code Assertion failed: src == nullptr && gDefaultTypeface == nullptr}
     * ({@code SIGABRT}) on LineageOS / AOSP {@code userdebug} builds whenever {@code Paint} /
     * {@code MinikinUtils::doLayout} runs without an explicit typeface.
     */
    public static void ensureSystemTypefaceInitialized() {
        if (systemTypefaceInitialized) {
            return;
        }
        synchronized (TYPEFACE_INIT_LOCK) {
            if (systemTypefaceInitialized) {
                return;
            }
            try {
                // 1. Replicate ZygoteInit.preloadTextResources() on Android 12-16
                try {
                    Method m = Typeface.class.getDeclaredMethod("loadPreinstalledSystemFontMap");
                    m.setAccessible(true);
                    m.invoke(null);
                } catch (Throwable ignored) {
                }

                // 2. Force Typeface.<clinit> and touch standard default Typeface singletons
                try {
                    Class.forName("android.graphics.Typeface", true, Typeface.class.getClassLoader());
                } catch (Throwable ignored) {
                }
                Typeface def = null;
                Typeface sans = null;
                try {
                    def = Typeface.DEFAULT;
                    sans = Typeface.SANS_SERIF;
                } catch (Throwable ignored) {
                }

                // 3. Verify sDefaultTypeface and fall back to loadSystemFonts / initSystemDefaultTypefaces / setDefault
                Field sDef = null;
                Typeface currentSDef = null;
                boolean hasSDefField = false;
                try {
                    sDef = Typeface.class.getDeclaredField("sDefaultTypeface");
                    sDef.setAccessible(true);
                    hasSDefField = true;
                    Object val = sDef.get(null);
                    if (val instanceof Typeface) {
                        currentSDef = (Typeface) val;
                    }
                } catch (Throwable ignored) {
                }

                if (!hasSDefField || !isUsableTypeface(currentSDef) || !isUsableTypeface(def)) {
                    try {
                        Method loadSys = Typeface.class.getDeclaredMethod("loadSystemFonts");
                        loadSys.setAccessible(true);
                        loadSys.invoke(null);
                    } catch (Throwable ignored) {
                    }
                    try {
                        Method initDefs = Typeface.class.getDeclaredMethod("initSystemDefaultTypefaces");
                        initDefs.setAccessible(true);
                        initDefs.invoke(null);
                    } catch (Throwable ignored) {
                    }
                    try {
                        def = Typeface.DEFAULT;
                        sans = Typeface.SANS_SERIF;
                    } catch (Throwable ignored) {
                    }
                    if (sDef != null) {
                        try {
                            Object val = sDef.get(null);
                            if (val instanceof Typeface) {
                                currentSDef = (Typeface) val;
                            }
                        } catch (Throwable ignored) {
                        }
                    }

                    if (!hasSDefField || !isUsableTypeface(currentSDef)) {
                        Typeface emptyTf = null;
                        try {
                            Field emptyField = Typeface.class.getDeclaredField("EMPTY");
                            emptyField.setAccessible(true);
                            Object rawEmpty = emptyField.get(null);
                            if (rawEmpty instanceof Typeface) {
                                emptyTf = (Typeface) rawEmpty;
                            }
                        } catch (Throwable ignored) {
                        }

                        Typeface candidate = null;
                        try {
                            Field mapField = Typeface.class.getDeclaredField("sSystemFontMap");
                            mapField.setAccessible(true);
                            Object rawMap = mapField.get(null);
                            if (rawMap instanceof Map) {
                                Object mapped = ((Map<?, ?>) rawMap).get("sans-serif");
                                if (mapped instanceof Typeface && isUsableTypeface((Typeface) mapped)) {
                                    candidate = (Typeface) mapped;
                                }
                            }
                        } catch (Throwable ignored) {
                        }
                        if (!isUsableTypeface(candidate) && isUsableTypeface(def) && def != emptyTf) {
                            candidate = def;
                        }
                        if (!isUsableTypeface(candidate) && isUsableTypeface(sans) && sans != emptyTf) {
                            candidate = sans;
                        }
                        if (!isUsableTypeface(candidate)) {
                            String[] fontPaths = new String[] {
                                    "/system/fonts/Roboto-Regular.ttf",
                                    "/system/fonts/RobotoStatic-Regular.ttf",
                                    "/system/fonts/DroidSans.ttf"
                            };
                            for (String path : fontPaths) {
                                try {
                                    File fontFile = new File(path);
                                    if (fontFile.isFile()) {
                                        Typeface fromFile = Typeface.createFromFile(fontFile);
                                        if (isUsableTypeface(fromFile)) {
                                            candidate = fromFile;
                                            break;
                                        }
                                    }
                                } catch (Throwable ignored) {
                                }
                            }
                        }
                        if (!isUsableTypeface(candidate) && isUsableTypeface(def)) {
                            candidate = def;
                        }
                        if (isUsableTypeface(candidate)) {
                            boolean setOk = false;
                            try {
                                Method setDef = Typeface.class.getDeclaredMethod("setDefault", Typeface.class);
                                setDef.setAccessible(true);
                                setDef.invoke(null, candidate);
                                setOk = true;
                            } catch (Throwable ignored) {
                            }
                            if (!setOk) {
                                try {
                                    Field nativeField = Typeface.class.getDeclaredField("native_instance");
                                    nativeField.setAccessible(true);
                                    long ptr = nativeField.getLong(candidate);
                                    if (ptr != 0L) {
                                        Method nativeSetDef = Typeface.class.getDeclaredMethod("nativeSetDefault", long.class);
                                        nativeSetDef.setAccessible(true);
                                        nativeSetDef.invoke(null, ptr);
                                    }
                                } catch (Throwable ignored) {
                                }
                            }
                        }
                    }
                }
            } catch (Throwable t) {
                System.err.println("[OpenMeld] Typeface bootstrap warning: " + t);
            } finally {
                systemTypefaceInitialized = true;
            }
        }
    }

    public static void main(String[] args) throws Exception {
        int tcpPort = 27185;
        for (int i = 0; i < args.length - 1; i++) {
            if ("--port".equals(args[i])) {
                tcpPort = Integer.parseInt(args[i + 1]);
            }
        }
        if (Looper.getMainLooper() == null) {
            Looper.prepareMainLooper();
        }
        ensureSystemTypefaceInitialized();
        // Crash recovery BEFORE mutating any settings!
        String recoveredIme = ImeWatchdogMain.recoverStaleLeaseOnStartup();
        DisplayPowerController.recoverStalePowerOffIfNeeded();

        ShellAttributionContext sysCtx = ShellAttributionContext.acquire();
        OpenMeldServer server = new OpenMeldServer(sysCtx, recoveredIme);
        server.start(tcpPort);
        Looper.loop();
    }

    public OpenMeldServer(Context systemContext, String preRecoveredUserIme) {
        ensureSystemTypefaceInitialized();
        this.systemContext = systemContext;
        PowerManager pm = null;
        BatteryManager bm = null;
        DisplayManager dm = null;
        if (systemContext != null) {
            try { pm = (PowerManager) systemContext.getSystemService(Context.POWER_SERVICE); } catch (Throwable ignored) {}
            try { bm = (BatteryManager) systemContext.getSystemService(Context.BATTERY_SERVICE); } catch (Throwable ignored) {}
            try { dm = (DisplayManager) systemContext.getSystemService(Context.DISPLAY_SERVICE); } catch (Throwable ignored) {}
        }
        this.powerManager = pm;
        this.batteryManager = bm;
        this.systemDisplayManager = dm;
        if (preRecoveredUserIme != null && !preRecoveredUserIme.isEmpty() && !MELD_IME_ID.equals(preRecoveredUserIme)) {
            this.savedUserIme = preRecoveredUserIme;
        }
        this.displayManager = new DisplaySessionManager(systemContext);
        this.displayManager.setTelemetryStateWakeListener(() -> emitDeviceTelemetryIfChanged(false));
        this.displayManager.setTaskStackWakeListener(() -> {
            synchronized (handoffWakeLock) {
                handoffWakeLock.notifyAll();
            }
        });
        this.inputAndCall = new InputAndCallBridge(systemContext, displayManager);
        this.audioEngine = new AudioCaptureEngine(systemContext);
        this.fileEngine = new FileAndPackageEngine(systemContext);
        this.mcpObserver = new McpUiObserver(systemContext);

        this.displayManager.setEventSink(new DisplaySessionManager.EventSink() {
            @Override
            public void onControlEvent(JSONObject event) {
                broadcastToDesktops(event);
            }

            @Override
            public void onDisplayResetInput(int displayId) {
                inputAndCall.cancelDisplayPointers(displayId);
                activeDragCatchersByDisplay.remove(displayId);
            }
        });

        this.inputAndCall.setCompatibilityListener((code, message) ->
                helperAsyncExecutor.execute(() -> emitCompatibilityIssue(code, message)));

        // Non-blocking async drag-catcher arming: NEVER blocks ACTION_DOWN on JSON allocation or helper socket locks!
        this.inputAndCall.setTouchDownListener(displayId -> {
            if (!imeBridgeEnabled) return;
            final int safeDisp = Math.max(0, displayId);
            final HelperConnection hc = selectImeHelperConnection(safeDisp);
            if (hc == null) return;
            long now = SystemClock.uptimeMillis();
            long prev = lastDragCatcherArmUptimeMs.get();
            if (now - prev < 600L || !lastDragCatcherArmUptimeMs.compareAndSet(prev, now)) {
                return;
            }
            helperAsyncExecutor.execute(() -> {
                try {
                    if (safeDisp == 0 && displayManager.isDeviceKeyguardLocked()) {
                        return;
                    }
                    JSONObject arm = new JSONObject();
                    arm.put("type", "ime_arm_drag_catcher");
                    arm.put("display_id", safeDisp);
                    hc.writer.sendJson(arm);
                } catch (Exception ignored) {
                }
            });
        });

        this.audioEngine.setRouteEventSink(msg -> broadcastToDesktops(msg));

        this.pstnCallEngine = new PstnCallEngine(systemContext, new PstnCallEngine.EventCallback() {
            @Override
            public void onCallStateJson(JSONObject msg) {
                broadcastToDesktops(msg);
            }

            @Override
            public void onDownlinkPcm16(long ptsUs, byte[] pcm640, int byteLen) {
                for (WireProtocol.Writer w : desktopClients) {
                    try {
                        w.sendCallAudioFrame((byte) 0, ptsUs, pcm640, byteLen);
                    } catch (Exception ignored) {
                    }
                }
            }
        });

        this.notificationEngine = new PrivilegedNotificationEngine(
                systemContext,
                new PrivilegedNotificationEngine.NotificationEventSink() {
                    @Override
                    public void onNotificationJson(JSONObject msg) {
                        broadcastToDesktops(msg);
                    }

                    @Override
                    public void onFallbackMediaKey(int keycode) {
                        inputAndCall.injectKeyTap(0, keycode, 0);
                    }
                });
    }

    public void start(final int tcpPort) {
        // Bind @openmeld synchronously FIRST as the singleton server lock so racing duplicate app_process spawns exit immediately
        final LocalServerSocket primaryUsbSocket;
        try {
            primaryUsbSocket = new LocalServerSocket("openmeld");
        } catch (IOException bindErr) {
            System.err.println("[OpenMeld] Primary abstract socket @openmeld already bound (" + bindErr + "); exiting duplicate server.");
            System.exit(0);
            return;
        }

        // Bind companion Helper APK loopback listener (127.0.0.1:27186) synchronously with SO_REUSEADDR & 15 x 40ms retry
        ServerSocket boundHelperSocket = null;
        IOException lastHelperBindErr = null;
        for (int attempt = 0; attempt < 15; attempt++) {
            ServerSocket candidate = null;
            try {
                candidate = new ServerSocket();
                candidate.setReuseAddress(true);
                candidate.bind(new InetSocketAddress(InetAddress.getByName("127.0.0.1"), 27186), 8);
                boundHelperSocket = candidate;
                break;
            } catch (IOException e) {
                lastHelperBindErr = e;
                if (candidate != null) {
                    try { candidate.close(); } catch (Throwable ignored) {}
                }
                if (attempt + 1 < 15) {
                    SystemClock.sleep(40L);
                }
            }
        }
        if (boundHelperSocket == null) {
            System.err.println("[OpenMeld] Failed to bind helper loopback 127.0.0.1:27186: " + lastHelperBindErr);
            try { primaryUsbSocket.close(); } catch (Throwable ignored) {}
            System.exit(1);
            return;
        }
        final ServerSocket primaryHelperTcpSocket = boundHelperSocket;

        Thread bootstrapThread = new Thread(() -> {
            try {
                colorOsGrantBlocked = ShellAttributionContext.autoGrantHelperPermissions();
                if (colorOsGrantBlocked) {
                    emitCompatibilityIssue(
                            2,
                            "OPPO/OnePlus/realme ColorOS blocked WRITE_SECURE_SETTINGS. "
                                    + "Enable 'Disable permission monitoring' in Developer Options.");
                }
            } catch (Throwable ignored) {
            }
            ensureHelperBridgeStartedBestEffort();
            try {
                ShellAttributionContext.ensureHelperProvisionedAcrossProfiles(systemContext);
            } catch (Throwable ignored) {
            }
            try {
                notificationEngine.start();
            } catch (Throwable ignored) {
            }
            try {
                pstnCallEngine.start();
            } catch (Throwable ignored) {
            }
            // Pre-warm app icon cache in background so first list_apps_request returns instantaneously (<20ms)
            asyncQueryExecutor.execute(() -> {
                try {
                    fileEngine.prewarmAppCatalogCache();
                } catch (Throwable ignored) {
                }
            });
        }, "OpenMeld-Bootstrap");
        bootstrapThread.setDaemon(true);
        bootstrapThread.start();

        // 1. Companion Helper APK localhost-only TCP loopback listener (127.0.0.1:27186)
        Thread helperTcpAccept = new Thread(() -> {
            try (ServerSocket hss = primaryHelperTcpSocket) {
                while (true) {
                    final Socket sock = hss.accept();
                    tuneTcpSocket(sock);
                    handleHelperStream(sock.getInputStream(), sock.getOutputStream(), sock);
                }
            } catch (IOException e) {
                System.err.println("[OpenMeld] Helper loopback listener error: " + e);
            }
        }, "OpenMeld-HelperTcpAccept");
        helperTcpAccept.setDaemon(true);
        helperTcpAccept.start();

        // 1b. Legacy abstract socket listener kept for shell/debug tools
        Thread helperAccept = new Thread(() -> {
            try (LocalServerSocket lss = new LocalServerSocket("openmeld_helper")) {
                while (true) {
                    final LocalSocket sock = lss.accept();
                    tuneLocalSocket(sock);
                    handleHelperStream(sock.getInputStream(), sock.getOutputStream(), sock);
                }
            } catch (IOException ignored) {
            }
        }, "OpenMeld-HelperAccept");
        helperAccept.setDaemon(true);
        helperAccept.start();

        // 2. USB ADB forward abstract socket listener
        Thread usbAccept = new Thread(() -> {
            try (LocalServerSocket lss = primaryUsbSocket) {
                while (true) {
                    final LocalSocket sock = lss.accept();
                    tuneLocalSocket(sock);
                    Thread t = new Thread(() -> {
                        try {
                            handleDesktopStream(sock.getInputStream(), sock.getOutputStream());
                        } catch (Exception ignored) {
                        } finally {
                            try { sock.close(); } catch (Exception ignored) {}
                        }
                    }, "OpenMeld-UsbClient");
                    t.setDaemon(true);
                    t.setPriority(Thread.MAX_PRIORITY);
                    t.start();
                }
            } catch (IOException ignored) {
            }
        }, "OpenMeld-UsbAccept");
        usbAccept.setDaemon(true);
        usbAccept.start();

        // 3. Direct LAN Wi-Fi / Tailscale P2P TCP socket listener
        Thread tcpAccept = new Thread(() -> {
            try (ServerSocket ss = new ServerSocket(tcpPort)) {
                ss.setReuseAddress(true);
                while (true) {
                    final Socket sock = ss.accept();
                    tuneTcpSocket(sock);
                    Thread t = new Thread(() -> {
                        try {
                            handleDesktopStream(sock.getInputStream(), sock.getOutputStream());
                        } catch (Exception ignored) {
                        } finally {
                            try { sock.close(); } catch (Exception ignored) {}
                        }
                    }, "OpenMeld-TcpClient");
                    t.setDaemon(true);
                    t.setPriority(Thread.MAX_PRIORITY);
                    t.start();
                }
            } catch (IOException ignored) {
            }
        }, "OpenMeld-TcpAccept");
        tcpAccept.setDaemon(true);
        tcpAccept.start();

        // 4. Event-Driven / Calm Foreground App Handoff Watcher:
        //    ZERO periodic lease disk writes (0 bytes/hour), parked at 0.00% CPU when disconnected,
        //    and skips top-task queries completely whenever screen is off & Display 0 has no active stream!
        Thread handoffAndLeaseWatcher = new Thread(() -> {
            String prevTopSig = "";
            while (true) {
                try {
                    synchronized (handoffWakeLock) {
                        while (desktopClients.isEmpty()) {
                            handoffWakeLock.wait();
                        }
                    }

                    boolean mainScreenOn = isPhysicalDisplayZeroScreenOn();
                    if (!desktopClients.isEmpty() && (mainScreenOn || displayManager.hasActiveStream(0))) {
                        TopTaskInfo top = queryTopTaskInProcess();
                        if (top != null && !top.packageName.isEmpty()) {
                            String sig = top.packageName + "#" + top.userId;
                            if (!sig.equals(prevTopSig)) {
                                prevTopSig = sig;
                                displayManager.notifyForegroundPackageChanged();
                                JSONObject ev = new JSONObject();
                                ev.put("type", "foreground_app_changed");
                                ev.put("display_id", 0);
                                ev.put("package_name", top.packageName);
                                ev.put("label", top.packageName);
                                ev.put("user_id", top.userId);
                                broadcastToDesktops(ev);
                            }
                        }
                    }

                    synchronized (handoffWakeLock) {
                        if (!desktopClients.isEmpty()) {
                            handoffWakeLock.wait(5000L);
                        }
                    }
                } catch (Exception ignored) {
                }
            }
        }, "OpenMeld-Handoff");
        handoffAndLeaseWatcher.setDaemon(true);
        handoffAndLeaseWatcher.start();
    }

    private void ensureHelperBridgeStartedBestEffort() {
        for (HelperConnection c : helperConnections) {
            if (c != null && c.userId == 0) {
                return;
            }
        }
        try {
            if (systemContext != null) {
                Intent svc = new Intent();
                svc.setComponent(new ComponentName(
                        ShellAttributionContext.HELPER_PACKAGE,
                        ShellAttributionContext.HELPER_PACKAGE + ".MeldBridgeService"));
                systemContext.startService(svc);
                return;
            }
        } catch (Throwable ignored) {
        }
        try {
            WireProtocol.execShellCapture(
                    "am startservice -n " + ShellAttributionContext.HELPER_PACKAGE
                            + "/.MeldBridgeService >/dev/null 2>&1 || true");
        } catch (Throwable ignored) {
        }
    }

    private void emitCompatibilityIssue(int code, String message) {
        try {
            JSONObject ev = new JSONObject();
            ev.put("type", "compatibility_issue");
            ev.put("code", code);
            ev.put("message", message);
            broadcastToDesktops(ev);
        } catch (Exception ignored) {
        }
    }

    private static final class TopTaskInfo {
        final String packageName;
        final int userId;

        TopTaskInfo(String packageName, int userId) {
            this.packageName = packageName;
            this.userId = Math.max(0, userId);
        }
    }

    private static volatile Method cachedAtmGetInstance;
    private static volatile Method cachedAtmGetTasks;
    private static volatile Field cachedTaskDisplayIdField;
    private static volatile Field cachedTaskTopActivityField;
    private static volatile Field cachedTaskVisibleField;
    private static volatile Field cachedTaskUserIdField;
    private static volatile Field cachedTaskEffectiveUidField;

    /**
     * Queries Display 0's foreground `(packageName, userId)` directly via `ActivityTaskManager.getInstance().getTasks(8)`
     * in <0.2ms with ZERO `/system/bin/sh` or `dumpsys activity` global lock stalls!
     */
    private static TopTaskInfo queryTopTaskInProcess() {
        try {
            if (cachedAtmGetInstance == null || cachedAtmGetTasks == null) {
                Class<?> atmCls = Class.forName("android.app.ActivityTaskManager");
                cachedAtmGetInstance = atmCls.getMethod("getInstance");
                cachedAtmGetTasks = atmCls.getMethod("getTasks", int.class);
            }
            Object atm = cachedAtmGetInstance.invoke(null);
            Object listObj = cachedAtmGetTasks.invoke(atm, 8);
            if (listObj instanceof List) {
                for (Object task : (List<?>) listObj) {
                    if (task == null) continue;
                    if (cachedTaskTopActivityField == null) {
                        Class<?> tc = task.getClass();
                        cachedTaskDisplayIdField = findFieldHierarchy(tc, "displayId");
                        cachedTaskTopActivityField = findFieldHierarchy(tc, "topActivity");
                        cachedTaskVisibleField = findFieldHierarchy(tc, "isVisible");
                        cachedTaskUserIdField = findFieldHierarchy(tc, "userId");
                        cachedTaskEffectiveUidField = findFieldHierarchy(tc, "effectiveUid");
                    }
                    if (cachedTaskTopActivityField == null) break;
                    int dId = cachedTaskDisplayIdField != null ? cachedTaskDisplayIdField.getInt(task) : 0;
                    if (dId != 0) continue;
                    boolean vis = cachedTaskVisibleField == null || cachedTaskVisibleField.getBoolean(task);
                    if (!vis) continue;
                    Object cn = cachedTaskTopActivityField.get(task);
                    if (cn instanceof ComponentName) {
                        String pkg = ((ComponentName) cn).getPackageName();
                        if (pkg != null && !pkg.isEmpty()) {
                            int taskUserId = 0;
                            if (cachedTaskUserIdField != null) {
                                taskUserId = Math.max(0, cachedTaskUserIdField.getInt(task));
                            } else if (cachedTaskEffectiveUidField != null) {
                                taskUserId = Math.max(0, cachedTaskEffectiveUidField.getInt(task) / 100000);
                            }
                            return new TopTaskInfo(pkg, taskUserId);
                        }
                    }
                }
            }
            return null;
        } catch (Throwable ignored) {
            return null;
        }
    }

    private static Field findFieldHierarchy(Class<?> cls, String name) {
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

    private void broadcastToDesktops(JSONObject msg) {
        for (WireProtocol.Writer w : desktopClients) {
            try {
                w.sendJson(msg);
            } catch (Exception ignored) {
            }
        }
    }

    private void broadcastBinaryToDesktops(byte type, byte[] payload) {
        for (WireProtocol.Writer w : desktopClients) {
            try {
                w.sendFrame(type, payload);
            } catch (Exception ignored) {
            }
        }
    }

    private void handleHelperStream(final InputStream rawIn, final OutputStream rawOut, final Closeable closeable) {
        Thread t = new Thread(() -> {
            HelperConnection conn = null;
            try {
                WireProtocol.Writer writer = new WireProtocol.Writer(rawOut);
                conn = new HelperConnection(writer);
                helperConnections.add(conn);
                DataInputStream in = WireProtocol.wrapBufferedInput(rawIn);
                WireProtocol.Frame frame;
                while ((frame = WireProtocol.readFrame(in)) != null) {
                    if (frame.type == WireProtocol.FRAME_CONTROL_JSON) {
                        String txt = new String(frame.payload, StandardCharsets.UTF_8);
                        JSONObject hObj = new JSONObject(txt);
                        String hType = hObj.optString("type");
                        if ("helper_hello".equals(hType)) {
                            conn.userId = Math.max(0, hObj.optInt("user_id", conn.userId));
                            conn.uid = hObj.optInt("uid", conn.uid);
                            conn.pid = hObj.optInt("pid", conn.pid);
                            boolean imeActive = hObj.optBoolean("ime_service_active", false);
                            conn.imeServiceActive = imeActive;
                            if (!imeActive) {
                                conn.boundDisplays.clear();
                                conn.anyEditorBound = false;
                            }
                            if (hObj.has("battery_level")) {
                                int lvl = hObj.optInt("battery_level", -1);
                                if (lvl >= 0) {
                                    lastHelperBatteryLevel = Math.max(0, Math.min(100, lvl));
                                }
                            }
                            if (hObj.has("battery_charging")) {
                                lastHelperBatteryCharging = Boolean.valueOf(hObj.optBoolean("battery_charging", false));
                            }
                            emitDeviceTelemetryIfChanged(false);
                            continue;
                        } else if ("helper_telemetry_event".equals(hType)) {
                            if (hObj.has("battery_level")) {
                                int lvl = hObj.optInt("battery_level", -1);
                                if (lvl >= 0) {
                                    lastHelperBatteryLevel = Math.max(0, Math.min(100, lvl));
                                }
                            }
                            if (hObj.has("battery_charging")) {
                                lastHelperBatteryCharging = Boolean.valueOf(hObj.optBoolean("battery_charging", false));
                            }
                            displayManager.emitKeyguardStateIfChanged(false);
                            emitDeviceTelemetryIfChanged(false);
                            displayManager.rescheduleOnBackgroundHandler(delayedTelemetryCheck180, 180L);
                            continue;
                        } else if ("helper_ime_state".equals(hType)) {
                            if (hObj.has("user_id")) {
                                conn.userId = Math.max(0, hObj.optInt("user_id", conn.userId));
                            }
                            conn.imeServiceActive = true;
                            boolean bound = hObj.optBoolean("bound", false);
                            int dId = Math.max(0, hObj.optInt("display_id", 0));
                            conn.lastImeDisplayId = dId;
                            if (bound) {
                                conn.boundDisplays.add(dId);
                                conn.anyEditorBound = true;
                            } else {
                                conn.boundDisplays.remove(dId);
                                conn.anyEditorBound = !conn.boundDisplays.isEmpty();
                            }
                            continue;
                        } else if ("helper_drag_started".equals(hType)) {
                            int dId = Math.max(0, hObj.optInt("display_id", 0));
                            float cx = (float) hObj.optDouble("catcher_x", 0.0);
                            float cy = (float) hObj.optDouble("catcher_y", 0.0);
                            activeDragCatchersByDisplay.put(dId, new float[]{cx, cy});
                            continue;
                        } else if ("ime_fallback_inject".equals(hType)) {
                            final int fbDisp = hObj.optInt("display_id", 0);
                            final String fbText = hObj.optString("text", "");
                            imeControlExecutor.execute(() -> injectTextDirectFallback(fbDisp, fbText));
                            continue;
                        } else if ("ime_caret_updated".equals(hType)) {
                            scaleImeCaretForStreamInPlace(hObj);
                            broadcastToDesktops(hObj);
                            continue;
                        } else if (("notification_posted".equals(hType) || "notification_removed".equals(hType))
                                && notificationEngine.isActive()) {
                            continue;
                        } else if ("call_state_changed".equals(hType)) {
                            String num = hObj.optString("phone_number", "");
                            String cname = optNullable(hObj, "contact_name");
                            if (!num.isEmpty() || cname != null) {
                                pstnCallEngine.enrichCallerIdentity(num, cname);
                            }
                            if (!hObj.has("is_audio_supported")) {
                                hObj.put("is_audio_supported", pstnCallEngine.isPstnCallAudioSupported());
                            }
                        }
                        broadcastToDesktops(hObj);
                    } else if (frame.type == WireProtocol.FRAME_CAMERA_H264 || frame.type == WireProtocol.FRAME_WIDGET_FRAME) {
                        broadcastBinaryToDesktops(frame.type, frame.payload);
                    }
                }
            } catch (Exception ignored) {
            } finally {
                if (conn != null) {
                    helperConnections.remove(conn);
                }
                try { closeable.close(); } catch (Exception ignored) {}
            }
        }, "OpenMeld-HelperBridge");
        t.setDaemon(true);
        t.setPriority(Thread.NORM_PRIORITY + 2);
        t.start();
    }

    /**
     * Scales `ime_caret_updated` coordinates from raw physical display pixels to encoded stream pixels,
     * so desktop IME popups align 1:1 even when Display 0 is scaled!
     */
    private void scaleImeCaretForStreamInPlace(JSONObject caretMsg) {
        try {
            int dispId = caretMsg.optInt("display_id", 0);
            float cx = (float) caretMsg.optDouble("caret_x", 0.0);
            float cy = (float) caretMsg.optDouble("caret_y", 0.0);
            float ch = (float) caretMsg.optDouble("caret_height", 0.0);
            caretMsg.put("caret_x", displayManager.mapDisplayToStreamX(dispId, cx));
            caretMsg.put("caret_y", displayManager.mapDisplayToStreamY(dispId, cy));
            float topMapped = displayManager.mapDisplayToStreamY(dispId, Math.max(0f, cy - ch));
            float bottomMapped = displayManager.mapDisplayToStreamY(dispId, cy);
            caretMsg.put("caret_height", Math.max(12f, Math.abs(bottomMapped - topMapped)));

            if (caretMsg.has("editor_left")) {
                caretMsg.put("editor_left", displayManager.mapDisplayToStreamX(dispId, (float) caretMsg.optDouble("editor_left", 0.0)));
                caretMsg.put("editor_top", displayManager.mapDisplayToStreamY(dispId, (float) caretMsg.optDouble("editor_top", 0.0)));
                caretMsg.put("editor_right", displayManager.mapDisplayToStreamX(dispId, (float) caretMsg.optDouble("editor_right", 0.0)));
                caretMsg.put("editor_bottom", displayManager.mapDisplayToStreamY(dispId, (float) caretMsg.optDouble("editor_bottom", 0.0)));
            }
        } catch (Throwable ignored) {
        }
    }

    private boolean isPhysicalDisplayZeroScreenOn() {
        DisplayManager dm = this.systemDisplayManager;
        if (dm == null) {
            return !DisplayPowerController.isPhysicalDisplayPoweredOff();
        }
        try {
            Display d0 = dm.getDisplay(Display.DEFAULT_DISPLAY);
            return d0 != null
                    && d0.getState() == Display.STATE_ON
                    && !DisplayPowerController.isPhysicalDisplayPoweredOff();
        } catch (Throwable ignored) {
            return false;
        }
    }

    /**
     * Sub-0.1ms in-process telemetry snapshot (Battery %, Charging, Physical Display 0 Screen On, Keyguard Locked)
     * with zero shell forks and zero periodic polling (`#138` Section 4 cross-ROM verified).
     */
    private DeviceTelemetrySnapshot readDeviceTelemetrySnapshot() {
        int pct = -1;
        int status = BatteryManager.BATTERY_STATUS_UNKNOWN;
        boolean bmIsCharging = false;
        BatteryManager bm = this.batteryManager;
        if (bm != null) {
            try {
                int rawPct = bm.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY);
                if (rawPct > 0) {
                    pct = Math.min(100, rawPct);
                } else if (lastHelperBatteryLevel >= 0) {
                    pct = Math.max(0, Math.min(100, lastHelperBatteryLevel));
                } else if (rawPct == 0) {
                    pct = 0;
                }
            } catch (Throwable ignored) {
            }
            try {
                status = bm.getIntProperty(BatteryManager.BATTERY_PROPERTY_STATUS);
            } catch (Throwable ignored) {
            }
            try {
                bmIsCharging = bm.isCharging();
            } catch (Throwable ignored) {
            }
        }
        if (pct < 0 && lastHelperBatteryLevel >= 0) {
            pct = Math.max(0, Math.min(100, lastHelperBatteryLevel));
        }

        boolean charging;
        if (status == BatteryManager.BATTERY_STATUS_CHARGING
                || status == BatteryManager.BATTERY_STATUS_FULL
                || bmIsCharging) {
            charging = true;
        } else if (status == BatteryManager.BATTERY_STATUS_DISCHARGING) {
            charging = false;
        } else if (lastHelperBatteryCharging != null) {
            charging = lastHelperBatteryCharging.booleanValue();
        } else {
            charging = false;
        }

        boolean screenOn = isPhysicalDisplayZeroScreenOn();
        boolean keyguardLocked = displayManager.isDeviceKeyguardLocked();
        return new DeviceTelemetrySnapshot(pct, charging, screenOn, keyguardLocked);
    }

    private void emitDeviceTelemetryIfChanged(boolean force) {
        if (desktopClients.isEmpty()) {
            return;
        }
        DeviceTelemetrySnapshot snap = readDeviceTelemetrySnapshot();
        boolean shouldEmit;
        synchronized (telemetryStateLock) {
            boolean changed = !snap.sameAs(lastEmittedTelemetry);
            if (changed || force) {
                lastEmittedTelemetry = snap;
            }
            shouldEmit = force || changed;
        }
        if (!shouldEmit) {
            return;
        }
        try {
            JSONObject ev = new JSONObject();
            ev.put("type", "device_telemetry_changed");
            ev.put("battery_level", snap.batteryLevel);
            ev.put("battery_charging", snap.batteryCharging);
            ev.put("screen_on", snap.screenOn);
            ev.put("keyguard_locked", snap.keyguardLocked);
            broadcastToDesktops(ev);
        } catch (Exception ignored) {
        }
    }

    private void scheduleTelemetryFollowUps() {
        displayManager.rescheduleOnBackgroundHandler(delayedTelemetryCheck180, 180L);
        displayManager.rescheduleOnBackgroundHandler(delayedTelemetryCheck550, 550L);
    }

    /**
     * 100% in-process `device_hello` builder (<3ms, ZERO shell process forks on connect!).
     */
    private JSONObject buildDeviceHello() throws Exception {
        int[] phys = DisplaySessionManager.queryRotatedDisplayMetrics(systemContext);
        int phoneDensityDpi = DisplaySessionManager.queryPhoneDensityDpi(phys[2]);
        int cornerRadiusPx = DisplaySessionManager.queryDisplayCornerRadiusPx(systemContext);
        boolean supportsPstnAudio = pstnCallEngine.isPstnCallAudioSupported();

        String serial = ShellAttributionContext.getSystemProperty("ro.serialno");
        if (serial.isEmpty()) {
            serial = ShellAttributionContext.getSystemProperty("ro.boot.serialno");
        }
        if (serial.isEmpty()) serial = Build.MODEL;
        String oneUi = ShellAttributionContext.getSystemProperty("ro.build.version.oneui");
        String miui = ShellAttributionContext.getSystemProperty("ro.miui.ui.version.name");
        String oplus = ShellAttributionContext.getSystemProperty("ro.build.version.oplusrom");
        String rom = !oneUi.isEmpty()
                ? ("OneUI " + oneUi)
                : (!miui.isEmpty() ? ("HyperOS/MIUI " + miui) : (!oplus.isEmpty() ? ("ColorOS " + oplus) : "AOSP"));

        boolean hasTelephony = false;
        boolean hasMultiDisplay = Build.VERSION.SDK_INT >= 34;
        if (systemContext != null) {
            PackageManager pm = systemContext.getPackageManager();
            hasTelephony = pm.hasSystemFeature(PackageManager.FEATURE_TELEPHONY);
            hasMultiDisplay = hasMultiDisplay || pm.hasSystemFeature("android.software.activities_on_secondary_displays");
        }

        DeviceTelemetrySnapshot snap = readDeviceTelemetrySnapshot();
        synchronized (telemetryStateLock) {
            lastEmittedTelemetry = snap;
        }

        JSONObject hello = new JSONObject();
        hello.put("type", "device_hello");
        hello.put("serial", serial);
        hello.put("manufacturer", Build.MANUFACTURER);
        hello.put("model", Build.MODEL);
        hello.put("android_release", Build.VERSION.RELEASE);
        hello.put("sdk_int", Build.VERSION.SDK_INT);
        hello.put("rom_flavor", rom);
        hello.put("physical_width", phys[0]);
        hello.put("physical_height", phys[1]);
        hello.put("physical_dpi", phys[2]);
        hello.put("supports_multi_display", hasMultiDisplay);
        hello.put("supports_telephony", hasTelephony);
        hello.put("phone_density_dpi", phoneDensityDpi);
        hello.put("corner_radius_px", cornerRadiusPx);
        hello.put("supports_pstn_call_audio", supportsPstnAudio);
        hello.put("battery_level", snap.batteryLevel);
        hello.put("battery_charging", snap.batteryCharging);
        hello.put("screen_on", snap.screenOn);
        hello.put("keyguard_locked", snap.keyguardLocked);
        return hello;
    }

    private void handleDesktopStream(InputStream rawIn, OutputStream rawOut) throws Exception {
        final WireProtocol.Writer writer = new WireProtocol.Writer(rawOut);
        final DataInputStream in = WireProtocol.wrapBufferedInput(rawIn);
        desktopClients.add(writer);
        synchronized (handoffWakeLock) {
            handoffWakeLock.notifyAll();
        }
        if (imeBridgeEnabled) {
            activateCollaborativeImeIfAvailable();
        }
        ensureHelperBridgeStartedBestEffort();
        asyncQueryExecutor.execute(() -> {
            try {
                ShellAttributionContext.ensureHelperProvisionedAcrossProfiles(systemContext);
            } catch (Throwable ignored) {
            }
        });
        setLeasedHelperActivitiesEnabled(true);
        try {
            writer.sendJson(buildDeviceHello());
            if (colorOsGrantBlocked) {
                JSONObject compat = new JSONObject();
                compat.put("type", "compatibility_issue");
                compat.put("code", 2);
                compat.put("message", "OPPO/OnePlus/realme ColorOS blocked WRITE_SECURE_SETTINGS. "
                        + "Enable 'Disable permission monitoring' in Developer Options.");
                writer.sendJson(compat);
            }
            WireProtocol.Frame frame;
            while ((frame = WireProtocol.readFrame(in)) != null) {
                switch (frame.type) {
                    case WireProtocol.FRAME_INPUT_FAST:
                        // Ultra-low-latency direct execution on MAX_PRIORITY reader thread (<20us, zero blocking)
                        inputAndCall.handleFastInputPayload(frame.payload);
                        break;
                    case WireProtocol.FRAME_PING: {
                        final byte[] pingPayload = frame.payload;
                        realtimeOutExecutor.execute(() -> {
                            try {
                                writer.sendFrame(WireProtocol.FRAME_PONG, pingPayload);
                            } catch (IOException ignored) {
                            }
                        });
                        break;
                    }
                    case WireProtocol.FRAME_CALL_AUDIO_PCM:
                        // [direction: u8 (1 = Uplink PC->Phone)][pts_us: i64_be][pcm16le_16khz_mono...]
                        if (frame.payload.length > 9 && frame.payload[0] == 1) {
                            pstnCallEngine.enqueueUplinkPcm(frame.payload, 9, frame.payload.length - 9);
                        }
                        break;
                    case WireProtocol.FRAME_FILE_CHUNK: {
                        final byte[] chunkPayload = frame.payload;
                        if (chunkPayload.length >= 17) {
                            fileWriteExecutor.execute(() -> {
                                ByteBuffer bb = ByteBuffer.wrap(chunkPayload);
                                long reqId = bb.getLong();
                                bb.getLong(); // offset
                                boolean eof = bb.get() != 0;
                                fileEngine.handleIncomingFileChunk(
                                        reqId, eof, chunkPayload, 17, chunkPayload.length - 17, writer);
                            });
                        }
                        break;
                    }
                    case WireProtocol.FRAME_CONTROL_JSON:
                        routeControlFrameNonBlocking(frame.payload, writer);
                        break;
                    default:
                        break;
                }
            }
        } finally {
            desktopClients.remove(writer);
            if (desktopClients.isEmpty()) {
                synchronized (handoffWakeLock) {
                    handoffWakeLock.notifyAll();
                }
                synchronized (telemetryStateLock) {
                    lastEmittedTelemetry = null;
                }
                pendingResizesByDisplay.clear();
                displayControlExecutor.execute(() -> {
                    audioEngine.stop();
                    pstnCallEngine.setCallAudioOnHost(false);
                    displayManager.closeAll();
                    activeDragCatchersByDisplay.clear();
                    DisplayPowerController.restoreOnShutdown();
                    setLeasedHelperActivitiesEnabled(false);
                    restoreUserIme();
                });
            }
        }
    }

    /**
     * Routes incoming JSON control packets onto isolated executors so `FRAME_INPUT_FAST`
     * NEVER waits even 0.1ms behind app-icon listing, filesystem I/O, or VirtualDisplay setup.
     */
    private void routeControlFrameNonBlocking(final byte[] jsonBytes, final WireProtocol.Writer writer) {
        if (jsonBytes == null || jsonBytes.length == 0) return;
        final JSONObject msg;
        final String type;
        try {
            msg = new JSONObject(new String(jsonBytes, StandardCharsets.UTF_8));
            type = msg.optString("type", "");
        } catch (Throwable parseErr) {
            return;
        }

        switch (type) {
            case "desktop_hello":
                break;

            // Lock-free realtime video flow-control & IDR sync requests
            case "frame_ack":
                displayManager.handleFrameAck(
                        msg.optInt("display_id", 0),
                        msg.optLong("cumulative_bytes", 0L));
                break;
            case "request_sync_frame":
                displayManager.requestSyncFrame(msg.optInt("display_id", 0));
                break;

            // Latest-wins coalesced VirtualDisplay live resize (`MirrorServerMain.a0()` parity)
            case "resize_virtual_display": {
                final int dispId = msg.optInt("display_id", -1);
                if (dispId <= 0) break;
                PendingResizeRequest req = new PendingResizeRequest(
                        dispId,
                        msg.optInt("width", 0),
                        msg.optInt("height", 0),
                        msg.optInt("dpi", 0),
                        msg.optBoolean("pins_density", false),
                        writer);
                boolean shouldSchedule = (pendingResizesByDisplay.put(dispId, req) == null);
                if (shouldSchedule) {
                    displayControlExecutor.execute(() -> drainCoalescedResize(dispId));
                }
                break;
            }

            // Ordered display lifecycle lane
            case "open_main_display":
            case "rotate_main_display":
            case "open_meld_app_display":
            case "close_display":
            case "lock_main_display":
            case "unlock_main_display":
            case "set_display_power":
            case "set_physical_screen_awake":
            case "set_display_night_mode":
            case "set_forwarded_insets":
            case "handoff_to_physical_display":
            case "reclaim_from_physical_display":
            case "launch_app":
            case "app_info":
            case "open_app_info":
            case "show_app_info":
                displayControlExecutor.execute(() -> invokeControlSafely(msg, writer));
                break;

            // Strict FIFO file-write lane shared with FRAME_FILE_CHUNK
            case "fs_write_begin":
                fileWriteExecutor.execute(() -> invokeControlSafely(msg, writer));
                break;

            // Strict FIFO low-latency IME, clipboard, audio, notification & call command lane
            case "set_ime_bridge_enabled":
            case "ime_set_composing":
            case "ime_commit_text":
            case "ime_key_action":
            case "ime_editor_command":
            case "clipboard_update":
            case "drag_out_drop_at_catcher":
            case "set_audio_enabled":
            case "set_audio_headphone_exception":
            case "set_call_audio_on_host":
            case "media_control_command":
            case "notification_reply":
            case "notification_trigger_action":
            case "notification_dismiss":
            case "notification_snooze":
            case "call_command":
            case "open_url_result":
                imeControlExecutor.execute(() -> invokeControlSafely(msg, writer));
                break;

            // Concurrent heavy query / RPC lane (`list_apps_request`, `fs_*`, `storage_analyze_request`, `mcp_*`, widgets, camera)
            default:
                asyncQueryExecutor.execute(() -> invokeControlSafely(msg, writer));
                break;
        }
    }

    private void drainCoalescedResize(int displayId) {
        PendingResizeRequest req = pendingResizesByDisplay.remove(displayId);
        if (req == null) return;
        displayManager.resizeVirtualDisplay(
                req.displayId,
                req.width,
                req.height,
                req.dpi,
                req.pinsDensity,
                req.writer);
    }

    private void invokeControlSafely(JSONObject msg, WireProtocol.Writer writer) {
        final String type = (msg != null) ? msg.optString("type", "") : "";
        try {
            dispatchControlMessage(msg, writer);
        } catch (Throwable cmdErr) {
            boolean isVirtualDisplayOpen = "open_meld_app_display".equals(type)
                    || ("launch_app".equals(type) && msg != null && msg.optBoolean("in_meld_window", false));
            boolean isMainDisplayOpen = "open_main_display".equals(type);
            if (isVirtualDisplayOpen || isMainDisplayOpen) {
                Log.e("OpenMeld", "Display open failed (" + type + ")", cmdErr);
                if (writer != null) {
                    try {
                        String pkg = (isVirtualDisplayOpen && msg != null) ? msg.optString("package_name", "") : "";
                        int userId = (isVirtualDisplayOpen && msg != null) ? Math.max(0, msg.optInt("user_id", 0)) : 0;
                        String rawMsg = cmdErr.getMessage();
                        String errText = (rawMsg == null || rawMsg.trim().isEmpty())
                                ? cmdErr.getClass().getSimpleName()
                                : (cmdErr.getClass().getSimpleName() + ": " + rawMsg.trim());
                        JSONObject failed = new JSONObject();
                        failed.put("type", "display_open_failed");
                        failed.put("package_name", pkg != null ? pkg : "");
                        failed.put("user_id", userId);
                        failed.put("is_virtual", isVirtualDisplayOpen);
                        failed.put("error", errText);
                        writer.sendJson(failed);
                    } catch (Throwable ignored) {
                    }
                }
            } else {
                Log.e("OpenMeld", "Error handling control msg " + type, cmdErr);
            }
            System.err.println("Error handling control msg " + type + ": " + cmdErr);
            cmdErr.printStackTrace(System.err);
        }
    }

    private static String optNullable(JSONObject msg, String key) {
        if (msg == null || !msg.has(key) || msg.isNull(key)) {
            return null;
        }
        String v = msg.optString(key, null);
        return ("null".equals(v) || (v != null && v.isEmpty())) ? null : v;
    }

    /**
     * Selects the best connected helper hosting a live `MeldInputMethodService` (`imeServiceActive == true`)
     * for `targetDisplayId`. NEVER selects a `MeldBridgeService`-only socket (`imeServiceActive == false`),
     * and ALWAYS routes to an active IME socket even when Android 14 VirtualDisplay `mVisibleBound == false`
     * causes `currentImeDisplayId()` to report `0` while `InputConnection` is live!
     */
    private HelperConnection selectImeHelperConnection(int targetDisplayId) {
        if (!imeBridgeEnabled) {
            return null;
        }
        int streamUserId = displayManager.getStreamUserId(targetDisplayId);
        HelperConnection best = null;
        int bestScore = -1;
        for (HelperConnection c : helperConnections) {
            if (c == null || !c.imeServiceActive) {
                continue;
            }
            int score = 1;
            if (c.anyEditorBound) {
                score += 2;
            }
            if (c.userId == streamUserId) {
                score += 10;
            }
            if (c.boundDisplays.contains(targetDisplayId)) {
                score += 100;
            } else if (targetDisplayId > 0 && c.lastImeDisplayId == targetDisplayId) {
                score += 40;
            }
            if (score >= bestScore) {
                bestScore = score;
                best = c;
            }
        }
        return best;
    }

    private boolean sendToImeHelper(int targetDisplayId, JSONObject msg) {
        for (int attempt = 0; attempt < 2; attempt++) {
            HelperConnection conn = selectImeHelperConnection(targetDisplayId);
            if (conn == null) {
                return false;
            }
            try {
                conn.writer.sendJson(msg);
                return true;
            } catch (Exception sendErr) {
                helperConnections.remove(conn);
            }
        }
        return false;
    }

    /**
     * Selects the `HelperConnection` for non-IME bridge commands (`resolve_uri`, clipboard, widgets, camera, calls),
     * preferring `preferredUserId` (defaulting to `userId == 0`, fallback to any active connection).
     */
    private HelperConnection selectBridgeHelperConnection(int preferredUserId) {
        int targetUser = Math.max(0, preferredUserId);
        HelperConnection userMatch = null;
        HelperConnection userZeroMatch = null;
        HelperConnection anyMatch = null;
        for (HelperConnection c : helperConnections) {
            if (c == null) continue;
            anyMatch = c;
            if (c.userId == 0) {
                userZeroMatch = c;
            }
            if (c.userId == targetUser) {
                userMatch = c;
            }
        }
        if (userMatch != null) return userMatch;
        if (userZeroMatch != null) return userZeroMatch;
        return anyMatch;
    }

    private boolean sendToBridgeHelper(int preferredUserId, JSONObject msg) {
        for (int attempt = 0; attempt < 2; attempt++) {
            HelperConnection conn = selectBridgeHelperConnection(preferredUserId);
            if (conn == null) {
                return false;
            }
            try {
                conn.writer.sendJson(msg);
                return true;
            } catch (Exception sendErr) {
                helperConnections.remove(conn);
            }
        }
        return false;
    }

    private void broadcastToAllHelpers(JSONObject msg) {
        for (HelperConnection c : helperConnections) {
            if (c == null) continue;
            try {
                c.writer.sendJson(msg);
            } catch (Exception sendErr) {
                helperConnections.remove(c);
            }
        }
    }

    private void dispatchControlMessage(JSONObject msg, WireProtocol.Writer writer) throws Exception {
        String type = msg.optString("type", "");
        switch (type) {
            case "desktop_hello":
                break;
            case "open_main_display":
                displayManager.openMainDisplay(
                        writer,
                        msg.optInt("max_size", 1600),
                        msg.optInt("bitrate_bps", 8_000_000),
                        msg.optInt("max_fps", 60));
                emitDeviceTelemetryIfChanged(true);
                scheduleTelemetryFollowUps();
                break;
            case "rotate_main_display":
                rotateMainDisplay();
                break;
            case "open_meld_app_display": {
                int fusionUserId = Math.max(0, msg.optInt("user_id", 0));
                if (fusionUserId > 0 && imeBridgeEnabled && !desktopClients.isEmpty()) {
                    ensureCollaborativeImeForProfileUserAsync(fusionUserId);
                }
                displayManager.openMeldAppDisplay(
                        writer,
                        msg.getString("package_name"),
                        optNullable(msg, "activity"),
                        msg.optInt("width", 960),
                        msg.optInt("height", 1280),
                        msg.optInt("dpi", 220),
                        msg.optInt("bitrate_bps", 6_000_000),
                        msg.optBoolean("pins_density", false),
                        fusionUserId);
                break;
            }
            case "resize_virtual_display":
                displayManager.resizeVirtualDisplay(
                        msg.getInt("display_id"),
                        msg.getInt("width"),
                        msg.getInt("height"),
                        msg.optInt("dpi", 0),
                        msg.optBoolean("pins_density", false),
                        writer);
                break;
            case "close_display": {
                int closeDispId = msg.getInt("display_id");
                String closeMode = msg.optString("close_mode", "");
                displayManager.closeDisplay(closeDispId, closeMode, writer, true);
                if (closeDispId == 0) {
                    emitDeviceTelemetryIfChanged(true);
                    scheduleTelemetryFollowUps();
                }
                break;
            }
            case "lock_main_display":
                displayManager.lockMainDisplay(inputAndCall);
                emitDeviceTelemetryIfChanged(false);
                scheduleTelemetryFollowUps();
                break;
            case "unlock_main_display": {
                DisplayPowerController.setPhysicalDisplayPower(true);
                displayManager.unlockPhysicalDisplayZero(inputAndCall);
                JSONObject pwr = new JSONObject();
                pwr.put("type", "display_power_changed");
                pwr.put("display_id", 0);
                pwr.put("power_on", true);
                broadcastToDesktops(pwr);
                displayManager.emitKeyguardStateIfChanged(true);
                emitDeviceTelemetryIfChanged(true);
                displayManager.rescheduleOnBackgroundHandler(delayedUnlockCheck220, 220L);
                displayManager.rescheduleOnBackgroundHandler(delayedUnlockCheck650, 650L);
                break;
            }
            case "frame_ack":
                displayManager.handleFrameAck(
                        msg.optInt("display_id", 0),
                        msg.optLong("cumulative_bytes", 0L));
                break;
            case "request_sync_frame":
                displayManager.requestSyncFrame(msg.optInt("display_id", 0));
                break;
            case "set_display_power": {
                int dispId = msg.optInt("display_id", 0);
                boolean powerOn = msg.optBoolean("power_on", true);
                boolean applied = DisplayPowerController.setPhysicalDisplayPower(powerOn);
                JSONObject resp = new JSONObject();
                resp.put("type", "display_power_changed");
                resp.put("display_id", dispId);
                resp.put("power_on", applied ? powerOn : true);
                writer.sendJson(resp);
                if (dispId == 0) {
                    emitDeviceTelemetryIfChanged(true);
                    scheduleTelemetryFollowUps();
                }
                break;
            }
            case "set_physical_screen_awake": {
                boolean awake = msg.optBoolean("awake", true);
                if (awake) {
                    DisplayPowerController.setPhysicalDisplayPower(true);
                    displayManager.wakePhysicalDisplayZeroOnce();
                    JSONObject resp = new JSONObject();
                    resp.put("type", "display_power_changed");
                    resp.put("display_id", 0);
                    resp.put("power_on", true);
                    broadcastToDesktops(resp);
                    emitDeviceTelemetryIfChanged(true);
                    scheduleTelemetryFollowUps();
                } else if (displayManager.hasActiveStream(0)) {
                    boolean applied = DisplayPowerController.setPhysicalDisplayPower(false);
                    JSONObject resp = new JSONObject();
                    resp.put("type", "display_power_changed");
                    resp.put("display_id", 0);
                    resp.put("power_on", !applied);
                    broadcastToDesktops(resp);
                    emitDeviceTelemetryIfChanged(true);
                    scheduleTelemetryFollowUps();
                } else {
                    if (DisplayPowerController.isPhysicalDisplayPoweredOff()) {
                        DisplayPowerController.setPhysicalDisplayPower(true);
                    }
                    displayManager.sleepPhysicalDisplayZero(inputAndCall);
                    emitDeviceTelemetryIfChanged(false);
                    scheduleTelemetryFollowUps();
                }
                break;
            }
            case "set_display_night_mode": {
                int dispId = msg.optInt("display_id", 0);
                boolean dark = msg.has("dark_mode")
                        ? msg.optBoolean("dark_mode", false)
                        : msg.optBoolean("night_mode", msg.optBoolean("enabled", false));
                displayManager.setDisplayNightMode(dispId, dark);
                break;
            }
            case "set_forwarded_insets":
                displayManager.setForwardedInsets(
                        msg.optInt("display_id", 0),
                        msg.optInt("top_px", 0));
                break;
            case "handoff_to_physical_display":
                displayManager.handoffToPhysicalDisplay(msg.optInt("display_id", -1));
                break;
            case "reclaim_from_physical_display":
                displayManager.reclaimFromPhysicalDisplay(msg.optInt("display_id", -1));
                break;
            case "set_audio_enabled":
                audioEngine.setEnabled(msg.optBoolean("enabled", false), writer);
                break;
            case "set_audio_headphone_exception":
                audioEngine.setHeadphoneExceptionEnabled(msg.optBoolean("enabled", true));
                break;
            case "set_call_audio_on_host":
                pstnCallEngine.setCallAudioOnHost(msg.optBoolean("enabled", false));
                break;
            case "media_control_command":
                notificationEngine.handleMediaControlCommand(msg.optString("action", ""));
                break;
            case "set_ime_bridge_enabled": {
                boolean enabled = msg.optBoolean("enabled", true);
                imeBridgeEnabled = enabled;
                if (enabled) {
                    activateCollaborativeImeIfAvailable();
                } else {
                    restoreUserIme();
                }
                broadcastToAllHelpers(msg);
                break;
            }
            case "ime_set_composing": {
                int compDisp = msg.optInt("display_id", 0);
                if (compDisp == 0 && displayManager.isDeviceKeyguardLocked()) {
                    break;
                }
                sendToImeHelper(compDisp, msg);
                break;
            }
            case "ime_commit_text": {
                int targetDisp = msg.optInt("display_id", 0);
                String text = msg.optString("text", "");
                if (text.isEmpty()) break;
                if (targetDisp == 0 && displayManager.isDeviceKeyguardLocked()) {
                    inputAndCall.tryInjectAsciiKeyEvents(0, text);
                    break;
                }
                if (!sendToImeHelper(targetDisp, msg)) {
                    injectTextDirectFallback(targetDisp, text);
                }
                break;
            }
            case "ime_key_action": {
                int keyDisp = msg.optInt("display_id", 0);
                if (keyDisp == 0 && displayManager.isDeviceKeyguardLocked()) {
                    inputAndCall.injectKeyTap(0, KeyEvent.KEYCODE_ENTER, 0);
                    break;
                }
                if (!sendToImeHelper(keyDisp, msg)) {
                    inputAndCall.injectKeyTap(keyDisp, KeyEvent.KEYCODE_ENTER, 0);
                }
                break;
            }
            case "ime_editor_command": {
                int cmdDisp = msg.optInt("display_id", 0);
                int command = msg.optInt("command", 0);
                if (cmdDisp == 0 && displayManager.isDeviceKeyguardLocked()) {
                    executeFallbackEditorKeyCommand(0, command);
                    break;
                }
                if (!sendToImeHelper(cmdDisp, msg)) {
                    executeFallbackEditorKeyCommand(cmdDisp, command);
                }
                break;
            }
            case "clipboard_update": {
                String sha = msg.optString("sha256", "");
                boolean pasteNow = msg.optBoolean("paste_now", false);
                int targetDisp = msg.optInt("target_display_id", 0);
                int clipUserId = msg.has("user_id")
                        ? Math.max(0, msg.optInt("user_id", 0))
                        : displayManager.getStreamUserId(targetDisp);
                boolean isNewClip = !sha.isEmpty() && !sha.equals(lastClipboardSha);
                if (isNewClip || pasteNow) {
                    if (!sha.isEmpty()) {
                        lastClipboardSha = sha;
                    }
                    boolean hasText = msg.has("text") && !msg.isNull("text");
                    boolean hasImg = msg.has("image_png_b64") && !msg.isNull("image_png_b64");
                    if (hasText && isNewClip) {
                        setDeviceClipboardText(msg.getString("text"));
                    }
                    HelperConnection bridgeConn = selectBridgeHelperConnection(clipUserId);
                    HelperConnection imeConn = selectImeHelperConnection(targetDisp);
                    boolean sentToBridge = false;
                    boolean sentToIme = false;
                    if (bridgeConn != null) {
                        try {
                            bridgeConn.writer.sendJson(msg);
                            sentToBridge = true;
                            if (bridgeConn == imeConn) {
                                sentToIme = true;
                            }
                        } catch (Exception sendErr) {
                            helperConnections.remove(bridgeConn);
                        }
                    }
                    if (imeConn != null && !sentToIme) {
                        try {
                            imeConn.writer.sendJson(msg);
                            sentToIme = true;
                        } catch (Exception sendErr) {
                            helperConnections.remove(imeConn);
                        }
                    }
                    if (pasteNow && hasText && !sentToIme) {
                        inputAndCall.injectKeyTap(targetDisp, KeyEvent.KEYCODE_PASTE, 0);
                    } else if (pasteNow && hasImg && !sentToBridge && !sentToIme) {
                        inputAndCall.injectKeyTap(targetDisp, KeyEvent.KEYCODE_PASTE, 0);
                    }
                }
                break;
            }
            case "notification_reply": {
                String key = msg.optString("key", "");
                String replyText = msg.optString("reply_text", "");
                int reqUserId = Math.max(0, msg.optInt("user_id", 0));
                if (!notificationEngine.handleInlineReply(key, replyText)) {
                    sendToBridgeHelper(reqUserId, msg);
                }
                break;
            }
            case "notification_trigger_action": {
                String key = msg.optString("key", "");
                int idx = msg.optInt("action_index", -1);
                int reqUserId = Math.max(0, msg.optInt("user_id", 0));
                if (!notificationEngine.handleTriggerAction(key, idx)) {
                    sendToBridgeHelper(reqUserId, msg);
                }
                break;
            }
            case "notification_dismiss": {
                String key = msg.optString("key", "");
                int reqUserId = Math.max(0, msg.optInt("user_id", 0));
                if (!notificationEngine.handleDismiss(key)) {
                    sendToBridgeHelper(reqUserId, msg);
                }
                break;
            }
            case "notification_snooze": {
                String key = msg.optString("key", "");
                long durationMs = msg.optLong("duration_ms", 900_000L);
                int reqUserId = Math.max(0, msg.optInt("user_id", 0));
                if (!notificationEngine.handleSnooze(key, durationMs)) {
                    sendToBridgeHelper(reqUserId, msg);
                }
                break;
            }
            case "bind_widget": {
                int reqUserId = Math.max(0, msg.optInt("user_id", 0));
                WireProtocol.execShellCapture(
                        "cmd appwidget grantbind --package " + ShellAttributionContext.HELPER_PACKAGE
                                + " --user " + reqUserId + " >/dev/null 2>&1 || true");
                sendToBridgeHelper(reqUserId, msg);
                break;
            }
            case "camera_control":
            case "list_widgets_request":
            case "unbind_widget":
            case "widget_tap":
            case "open_url_result":
            case "resolve_uri": {
                int reqUserId = Math.max(0, msg.optInt("user_id", 0));
                sendToBridgeHelper(reqUserId, msg);
                break;
            }
            case "call_command": {
                HelperConnection callHelper = selectBridgeHelperConnection(msg.optInt("user_id", 0));
                inputAndCall.executeCallCommand(
                        msg.optString("action", ""),
                        optNullable(msg, "argument"),
                        pstnCallEngine,
                        callHelper != null ? callHelper.writer : null);
                break;
            }
            case "list_apps_request":
                fileEngine.handleListApps(msg.optBoolean("include_icons", false), writer);
                break;
            case "launch_app": {
                String pkg = msg.getString("package_name");
                String activityOpt = optNullable(msg, "activity");
                int userId = Math.max(0, msg.optInt("user_id", 0));
                if (msg.optBoolean("in_meld_window", false)) {
                    if (userId > 0 && imeBridgeEnabled && !desktopClients.isEmpty()) {
                        ensureCollaborativeImeForProfileUserAsync(userId);
                    }
                    displayManager.openMeldAppDisplay(
                            writer,
                            pkg,
                            activityOpt,
                            msg.optInt("width", 960),
                            msg.optInt("height", 1280),
                            msg.optInt("dpi", 220),
                            msg.optInt("bitrate_bps", 6_000_000),
                            msg.optBoolean("pins_density", false),
                            userId);
                } else {
                    int targetDisplayId = Math.max(0, msg.optInt("display_id", 0));
                    displayManager.launchAppOnDisplay(pkg, activityOpt, targetDisplayId, userId);
                }
                break;
            }
            case "uninstall_app":
            case "uninstall_package_request": {
                String pkg = msg.optString("package_name", "");
                int userId = Math.max(0, msg.optInt("user_id", 0));
                int dispId = Math.max(0, msg.optInt("display_id", 0));
                handleUninstallPackage(pkg, userId, dispId);
                break;
            }
            case "app_info":
            case "open_app_info":
            case "show_app_info": {
                String pkg = msg.optString("package_name", "");
                String managerPkg = optNullable(msg, "manager_package");
                int dispId = Math.max(0, msg.optInt("display_id", 0));
                int userId = Math.max(0, msg.optInt("user_id", 0));
                displayManager.openAppInfoOnDisplay(pkg, managerPkg, dispId, userId);
                break;
            }
            case "fs_list_dir_request":
                fileEngine.handleListDir(msg.getLong("req_id"), msg.getString("path"), writer);
                break;
            case "fs_read_range_request":
                fileEngine.handleReadRange(
                        msg.getLong("req_id"),
                        msg.getString("path"),
                        msg.getLong("offset"),
                        msg.getInt("length"),
                        writer);
                break;
            case "fs_write_begin":
                fileEngine.handleWriteBegin(
                        msg.getLong("req_id"),
                        msg.getString("path"),
                        msg.optBoolean("truncate", true),
                        writer);
                break;
            case "fs_mutate_request":
                fileEngine.handleMutate(
                        msg.getLong("req_id"),
                        msg.getString("op"),
                        msg.getString("path"),
                        optNullable(msg, "target_path"),
                        writer);
                break;
            case "fs_thumbnail_request":
                fileEngine.handleThumbnail(
                        msg.getLong("req_id"),
                        msg.getString("path"),
                        msg.optInt("max_dim", 192),
                        writer);
                break;
            case "storage_analyze_request":
                fileEngine.handleStorageAnalyze(
                        msg.getLong("req_id"),
                        msg.optString("root_path", "/storage/emulated/0"),
                        writer);
                break;
            case "drag_drop_received_on_android": {
                int dropDisp = Math.max(0, msg.optInt("display_id", 0));
                int reqUserId = msg.has("user_id")
                        ? Math.max(0, msg.optInt("user_id", 0))
                        : displayManager.getStreamUserId(dropDisp);
                sendToBridgeHelper(reqUserId, msg);
                break;
            }
            case "drag_out_drop_at_catcher": {
                int dispId = Math.max(0, msg.optInt("display_id", 0));
                float[] coords = activeDragCatchersByDisplay.remove(dispId);
                if (coords == null && dispId != 0) {
                    coords = activeDragCatchersByDisplay.remove(0);
                }
                if (coords != null) {
                    inputAndCall.synthesizeDropAtDisplayPoint(dispId, coords[0], coords[1]);
                }
                break;
            }
            case "mcp_observe_request": {
                int reqDisplayId = (msg.has("display_id") && !msg.isNull("display_id"))
                        ? msg.optInt("display_id", -1)
                        : -1;
                mcpObserver.handleObserve(
                        msg.getLong("req_id"),
                        msg.optBoolean("include_screenshot", false),
                        reqDisplayId,
                        writer);
                break;
            }
            default:
                break;
        }
    }

    private void executeFallbackEditorKeyCommand(int displayId, int command) {
        final int ctrlMeta = KeyEvent.META_CTRL_ON | KeyEvent.META_CTRL_LEFT_ON;
        final int shiftMeta = KeyEvent.META_SHIFT_ON | KeyEvent.META_SHIFT_LEFT_ON;
        switch (command) {
            case 1: // Copy
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_COPY, 0);
                break;
            case 2: // Paste
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_PASTE, 0);
                break;
            case 3: // SelectAll
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_A, ctrlMeta);
                break;
            case 4: // SelectLeft
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_DPAD_LEFT, shiftMeta);
                break;
            case 5: // SelectRight
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_DPAD_RIGHT, shiftMeta);
                break;
            case 6: // SelectUp
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_DPAD_UP, shiftMeta);
                break;
            case 7: // SelectDown
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_DPAD_DOWN, shiftMeta);
                break;
            case 8: // Cut
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_CUT, 0);
                break;
            case 9: // Undo
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_Z, ctrlMeta);
                break;
            case 10: // Redo
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_Z, ctrlMeta | shiftMeta);
                break;
            default:
                break;
        }
    }

    private void rotateMainDisplay() {
        new Thread(() -> {
            try {
                String curStr = WireProtocol.execShellCapture("settings get system user_rotation");
                int cur = 0;
                try { cur = Integer.parseInt(curStr.trim()); } catch (Exception ignored) {}
                int next = (cur + 1) % 4;
                WireProtocol.execShellCapture(
                        "cmd window user-rotation lock " + next + " >/dev/null 2>&1 || "
                                + "(settings put system accelerometer_rotation 0; settings put system user_rotation " + next + ") >/dev/null 2>&1");
            } catch (Throwable ignored) {
            }
        }, "OpenMeld-RotateMain").start();
    }

    private void injectTextDirectFallback(int targetDisp, String text) {
        if (text == null || text.isEmpty()) return;
        if (targetDisp <= 0 && !displayManager.hasActiveStream(0)) {
            return;
        }
        if (targetDisp == 0 && displayManager.isDeviceKeyguardLocked()) {
            inputAndCall.tryInjectAsciiKeyEvents(0, text);
            return;
        }
        if (!inputAndCall.tryInjectAsciiKeyEvents(targetDisp, text)) {
            try {
                String sha = sha256Hex(text.getBytes(StandardCharsets.UTF_8));
                lastClipboardSha = sha;
                setDeviceClipboardText(text);
                JSONObject cMsg = new JSONObject();
                cMsg.put("type", "clipboard_update");
                cMsg.put("mime", "text/plain");
                cMsg.put("text", text);
                cMsg.put("sha256", sha);
                sendToBridgeHelper(displayManager.getStreamUserId(targetDisp), cMsg);
            } catch (Exception ignored) {
                setDeviceClipboardText(text);
            }
            try { Thread.sleep(35); } catch (InterruptedException ignored) {}
            inputAndCall.injectKeyTap(targetDisp, KeyEvent.KEYCODE_PASTE, 0);
        }
    }

    private void handleUninstallPackage(String rawPkg, int userId, int displayId) {
        if (rawPkg == null || rawPkg.isEmpty()) return;
        StringBuilder sb = new StringBuilder(rawPkg.length());
        for (int i = 0; i < rawPkg.length(); i++) {
            char c = rawPkg.charAt(i);
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                    || (c >= '0' && c <= '9') || c == '.' || c == '_') {
                sb.append(c);
            }
        }
        String pkg = sb.toString();
        if (pkg.isEmpty()) return;
        int safeUserId = Math.max(0, userId);

        String out = WireProtocol.execShellCapture(
                "pm uninstall --user " + safeUserId + " " + pkg + " 2>&1");
        if (out.contains("Success")) {
            fileEngine.invalidatePackageCache(pkg, safeUserId);
            for (WireProtocol.Writer w : desktopClients) {
                try {
                    fileEngine.handleListApps(true, w);
                } catch (Exception ignored) {
                }
            }
            return;
        }

        // Fallback to native Android interactive uninstall prompt for userHandle if silent shell uninstall was blocked
        try {
            UserHandle uh = FileAndPackageEngine.userHandleForId(safeUserId);
            Intent del = new Intent(Intent.ACTION_DELETE, Uri.fromParts("package", pkg, null))
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                    .putExtra(Intent.EXTRA_USER, uh);
            if (systemContext != null) {
                if (displayId > 0) {
                    Bundle opts = ActivityOptions.makeBasic().setLaunchDisplayId(displayId).toBundle();
                    systemContext.startActivity(del, opts);
                } else {
                    systemContext.startActivity(del);
                }
                return;
            }
        } catch (Throwable ignored) {
        }
        WireProtocol.execShellCapture(
                "cmd activity start-activity --user 0 -a android.intent.action.DELETE -d package:" + pkg
                        + " >/dev/null 2>&1 || true");
    }

    private void activateCollaborativeImeIfAvailable() {
        synchronized (imeStateLock) {
            new Thread(() -> {
                try {
                    String current = WireProtocol.execShellCapture("settings get secure default_input_method").trim();
                    if (!current.isEmpty() && !MELD_IME_ID.equals(current) && !"null".equalsIgnoreCase(current)) {
                        savedUserIme = current;
                    }
                    String checkPkg = WireProtocol.execShellCapture("pm path " + ShellAttributionContext.HELPER_PACKAGE);
                    if (checkPkg.contains("package:")) {
                        if (savedUserIme != null && !savedUserIme.isEmpty()) {
                            ImeWatchdogMain.acquireLeaseOnImeSwitch(savedUserIme);
                        }
                        if (!MELD_IME_ID.equals(current)) {
                            WireProtocol.execShellCapture(
                                    "ime enable " + MELD_IME_ID + " >/dev/null 2>&1; ime set " + MELD_IME_ID + " >/dev/null 2>&1");
                        }
                    }
                } catch (Throwable ignored) {
                }
            }, "OpenMeld-ImeEnable").start();
        }
    }

    private void ensureCollaborativeImeForProfileUserAsync(final int profileUserId) {
        if (profileUserId <= 0 || !imeBridgeEnabled) {
            return;
        }
        asyncQueryExecutor.execute(() -> {
            if (!imeBridgeEnabled || desktopClients.isEmpty()) {
                return;
            }
            try {
                if (!ShellAttributionContext.ensureHelperInstalledAndGrantedForUser(systemContext, profileUserId)) {
                    return;
                }
                String cur = WireProtocol.execShellCapture(
                        "settings --user " + profileUserId + " get secure default_input_method").trim();
                if (!cur.isEmpty() && !MELD_IME_ID.equals(cur) && !"null".equalsIgnoreCase(cur)) {
                    savedProfileUserImes.putIfAbsent(profileUserId, cur);
                }
                enabledProfileImeUsers.add(profileUserId);
                // Enable MELD_IME_ID for the profile user without touching User 0's lease file or savedUserIme,
                // and kick MeldBridgeService for the profile user best-effort
                WireProtocol.execShellCapture(
                        "ime enable --user " + profileUserId + " " + MELD_IME_ID + " >/dev/null 2>&1 || true; "
                                + "am startservice --user " + profileUserId + " -n "
                                + ShellAttributionContext.HELPER_PACKAGE + "/.MeldBridgeService >/dev/null 2>&1 || true");
            } catch (Throwable ignored) {
            }
        });
    }

    private void restoreUserIme() {
        final String prev;
        final Map<Integer, String> profilePrevCopy;
        final Set<Integer> profileUsersCopy;
        synchronized (imeStateLock) {
            prev = savedUserIme;
            profilePrevCopy = new java.util.HashMap<>(savedProfileUserImes);
            profileUsersCopy = new java.util.HashSet<>(enabledProfileImeUsers);
            savedProfileUserImes.clear();
            enabledProfileImeUsers.clear();
        }
        new Thread(() -> {
            try {
                ImeWatchdogMain.releaseLeaseAndRestore(prev);
            } catch (Throwable ignored) {
            }
            for (Integer uidObj : profileUsersCopy) {
                if (uidObj == null || uidObj.intValue() <= 0) continue;
                int uid = uidObj.intValue();
                try {
                    String profPrev = profilePrevCopy.get(uid);
                    if (profPrev != null && !profPrev.isEmpty() && !MELD_IME_ID.equals(profPrev)) {
                        String quoted = "'" + profPrev.replace("'", "'\"'\"'") + "'";
                        WireProtocol.execShellCapture(
                                "ime set --user " + uid + " " + quoted + " >/dev/null 2>&1 || true; "
                                        + "settings --user " + uid + " put secure default_input_method " + quoted
                                        + " >/dev/null 2>&1 || true");
                    }
                } catch (Throwable ignored) {
                }
            }
        }, "OpenMeld-ImeRestore").start();
    }

    /**
     * Enables/disables leased `.MeldLinkBrowserActivity` and `.MeldFileSaveActivity` ("Save to PC")
     * using `PackageManager.DONT_KILL_APP` (`--dont-kill`) so toggling components NEVER kills
     * `org.openmeld.helper` (`MeldInputMethodService` + `HelperWire`).
     */
    private void setLeasedHelperActivitiesEnabled(final boolean enabled) {
        new Thread(() -> {
            String[] classes = new String[]{
                    ShellAttributionContext.HELPER_PACKAGE + ".MeldLinkBrowserActivity",
                    ShellAttributionContext.HELPER_PACKAGE + ".MeldFileSaveActivity"
            };
            int newState = enabled
                    ? PackageManager.COMPONENT_ENABLED_STATE_ENABLED
                    : PackageManager.COMPONENT_ENABLED_STATE_DISABLED;
            boolean allSucceededInProcess = false;
            try {
                if (systemContext != null) {
                    PackageManager pm = systemContext.getPackageManager();
                    if (pm != null) {
                        for (String cls : classes) {
                            ComponentName cn = new ComponentName(ShellAttributionContext.HELPER_PACKAGE, cls);
                            pm.setComponentEnabledSetting(cn, newState, PackageManager.DONT_KILL_APP);
                        }
                        allSucceededInProcess = true;
                    }
                }
            } catch (Throwable ignored) {
            }
            if (!allSucceededInProcess) {
                try {
                    String state = enabled ? "enable" : "disable";
                    String pkg = ShellAttributionContext.HELPER_PACKAGE;
                    WireProtocol.execShellCapture(
                            "pm " + state + " --user 0 --dont-kill " + pkg + "/.MeldLinkBrowserActivity >/dev/null 2>&1 || true; "
                                    + "pm " + state + " --user 0 --dont-kill " + pkg + "/.MeldFileSaveActivity >/dev/null 2>&1 || true");
                } catch (Throwable ignored) {
                }
            }
        }, "OpenMeld-ComponentLease").start();
    }

    private void setDeviceClipboardText(String text) {
        try {
            Class<?> smCls = Class.forName("android.os.ServiceManager");
            Object binder = smCls.getMethod("getService", String.class).invoke(null, "clipboard");
            Class<?> stubCls = Class.forName("android.content.IClipboard$Stub");
            Object clipboard = stubCls.getMethod("asInterface", android.os.IBinder.class).invoke(null, binder);
            ClipData clip = ClipData.newPlainText("OpenMeld", text);
            for (Method m : clipboard.getClass().getMethods()) {
                if ("setPrimaryClip".equals(m.getName())) {
                    Class<?>[] pts = m.getParameterTypes();
                    if (pts.length == 0 || !ClipData.class.isAssignableFrom(pts[0])) continue;
                    Object[] args = new Object[pts.length];
                    args[0] = clip;
                    boolean assignedPkg = false;
                    for (int i = 1; i < pts.length; i++) {
                        if (pts[i] == String.class) {
                            args[i] = !assignedPkg ? ShellAttributionContext.SHELL_PACKAGE : null;
                            assignedPkg = true;
                        } else if (pts[i] == int.class || pts[i] == Integer.class) {
                            args[i] = 0;
                        } else if (pts[i] == long.class || pts[i] == Long.class) {
                            args[i] = 0L;
                        } else if (pts[i] == boolean.class || pts[i] == Boolean.class) {
                            args[i] = true;
                        } else {
                            args[i] = null;
                        }
                    }
                    m.invoke(clipboard, args);
                    break;
                }
            }
        } catch (Throwable ignored) {
        }
    }

    private static String sha256Hex(byte[] data) throws Exception {
        byte[] d = MessageDigest.getInstance("SHA-256").digest(data);
        StringBuilder sb = new StringBuilder(d.length * 2);
        for (byte b : d) sb.append(String.format("%02x", b));
        return sb.toString();
    }
}
