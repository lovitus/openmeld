package org.openmeld.server;

import android.content.ClipData;
import android.content.ComponentName;
import android.content.Context;
import android.content.pm.PackageManager;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.os.Build;
import android.os.Looper;
import android.os.SystemClock;
import android.view.KeyEvent;

import org.json.JSONObject;

import java.io.Closeable;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.lang.reflect.Method;
import java.net.InetAddress;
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

/**
 * Main entry point for `openmeld-server.dex` launched via ADB `app_process` (UID 2000 shell).
 * Bridges OpenMeld Desktop continuity across USB ADB (`localabstract:openmeld`),
 * LAN/P2P TCP (`0.0.0.0:27185`), and the companion `openmeld-helper.apk` (`127.0.0.1:27186`).
 */
public final class OpenMeldServer {
    private static final String MELD_IME_ID = ImeWatchdogMain.MELD_IME_ID;

    private final Context systemContext;
    private final DisplaySessionManager displayManager;
    private final InputAndCallBridge inputAndCall;
    private final AudioCaptureEngine audioEngine;
    private final PstnCallEngine pstnCallEngine;
    private final PrivilegedNotificationEngine notificationEngine;
    private final FileAndPackageEngine fileEngine;
    private final McpUiObserver mcpObserver;

    private final List<WireProtocol.Writer> desktopClients = new CopyOnWriteArrayList<>();
    private final Set<Integer> helperBoundImeDisplays = ConcurrentHashMap.newKeySet();
    private final Map<Integer, float[]> activeDragCatchersByDisplay = new ConcurrentHashMap<>();
    private volatile WireProtocol.Writer helperClient = null;
    private volatile boolean helperImeAnyBound = false;
    private volatile int helperLastImeDisplayId = 0;
    private volatile boolean imeBridgeEnabled = true;
    private volatile String savedUserIme = null;
    private volatile String lastClipboardSha = "";
    private volatile boolean colorOsGrantBlocked = false;
    private volatile long lastDragCatcherArmUptimeMs = 0L;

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
        // Crash recovery BEFORE mutating any settings!
        String recoveredIme = ImeWatchdogMain.recoverStaleLeaseOnStartup();
        DisplayPowerController.recoverStalePowerOffIfNeeded();

        ShellAttributionContext sysCtx = ShellAttributionContext.acquire();
        OpenMeldServer server = new OpenMeldServer(sysCtx, recoveredIme);
        server.start(tcpPort);
        Looper.loop();
    }

    public OpenMeldServer(Context systemContext, String preRecoveredUserIme) {
        this.systemContext = systemContext;
        if (preRecoveredUserIme != null && !preRecoveredUserIme.isEmpty() && !MELD_IME_ID.equals(preRecoveredUserIme)) {
            this.savedUserIme = preRecoveredUserIme;
        }
        this.displayManager = new DisplaySessionManager(systemContext);
        this.inputAndCall = new InputAndCallBridge(displayManager);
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

        this.inputAndCall.setCompatibilityListener((code, message) -> emitCompatibilityIssue(code, message));

        // Arm MeldInputMethodService's zero-inset drag catcher when a touch press begins so global drags can be caught
        this.inputAndCall.setTouchDownListener(displayId -> {
            WireProtocol.Writer hc = helperClient;
            if (!imeBridgeEnabled || hc == null) return;
            long now = SystemClock.uptimeMillis();
            if (now - lastDragCatcherArmUptimeMs < 600L) return;
            lastDragCatcherArmUptimeMs = now;
            try {
                JSONObject arm = new JSONObject();
                arm.put("type", "ime_arm_drag_catcher");
                arm.put("display_id", Math.max(0, displayId));
                hc.sendJson(arm);
            } catch (Exception ignored) {
            }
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
            try {
                notificationEngine.start();
            } catch (Throwable ignored) {
            }
            try {
                pstnCallEngine.start();
            } catch (Throwable ignored) {
            }
        }, "OpenMeld-Bootstrap");
        bootstrapThread.setDaemon(true);
        bootstrapThread.start();

        // 1. Companion Helper APK localhost-only TCP loopback listener (127.0.0.1:27186)
        Thread helperTcpAccept = new Thread(() -> {
            try (ServerSocket hss = new ServerSocket(27186, 8, InetAddress.getByName("127.0.0.1"))) {
                hss.setReuseAddress(true);
                while (true) {
                    final Socket sock = hss.accept();
                    sock.setTcpNoDelay(true);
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
                    handleHelperStream(sock.getInputStream(), sock.getOutputStream(), sock);
                }
            } catch (IOException ignored) {
            }
        }, "OpenMeld-HelperAccept");
        helperAccept.setDaemon(true);
        helperAccept.start();

        // 2. USB ADB forward abstract socket listener
        Thread usbAccept = new Thread(() -> {
            try (LocalServerSocket lss = new LocalServerSocket("openmeld")) {
                while (true) {
                    final LocalSocket sock = lss.accept();
                    Thread t = new Thread(() -> {
                        try {
                            handleDesktopStream(sock.getInputStream(), sock.getOutputStream());
                        } catch (Exception ignored) {
                        } finally {
                            try { sock.close(); } catch (Exception ignored) {}
                        }
                    }, "OpenMeld-UsbClient");
                    t.setDaemon(true);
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
                    sock.setTcpNoDelay(true);
                    Thread t = new Thread(() -> {
                        try {
                            handleDesktopStream(sock.getInputStream(), sock.getOutputStream());
                        } catch (Exception ignored) {
                        } finally {
                            try { sock.close(); } catch (Exception ignored) {}
                        }
                    }, "OpenMeld-TcpClient");
                    t.setDaemon(true);
                    t.start();
                }
            } catch (IOException ignored) {
            }
        }, "OpenMeld-TcpAccept");
        tcpAccept.setDaemon(true);
        tcpAccept.start();

        // 4. Foreground App Handoff + IME Lease Heartbeat Watcher
        Thread handoffAndLeaseWatcher = new Thread(() -> {
            String prevTop = "";
            while (true) {
                try {
                    Thread.sleep(2500L);
                    if (desktopClients.isEmpty()) continue;

                    if (imeBridgeEnabled && savedUserIme != null && !savedUserIme.isEmpty()) {
                        ImeWatchdogMain.acquireOrRefreshLease(savedUserIme);
                    }

                    String top = queryTopPackage();
                    if (!top.isEmpty() && !top.equals(prevTop)) {
                        prevTop = top;
                        JSONObject ev = new JSONObject();
                        ev.put("type", "foreground_app_changed");
                        ev.put("display_id", 0);
                        ev.put("package_name", top);
                        ev.put("label", top);
                        broadcastToDesktops(ev);
                    }
                } catch (Exception ignored) {
                }
            }
        }, "OpenMeld-Handoff");
        handoffAndLeaseWatcher.setDaemon(true);
        handoffAndLeaseWatcher.start();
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

    private static String queryTopPackage() {
        String out = WireProtocol.execShellCapture("dumpsys activity activities | grep -E 'topResumedActivity|mResumedActivity' | head -n 1");
        int slash = out.indexOf('/');
        if (slash > 0) {
            int space = out.lastIndexOf(' ', slash);
            if (space >= 0) {
                return out.substring(space + 1, slash).trim();
            }
        }
        return "";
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
            WireProtocol.Writer writer = null;
            try {
                writer = new WireProtocol.Writer(rawOut);
                helperClient = writer;
                DataInputStream in = new DataInputStream(rawIn);
                WireProtocol.Frame frame;
                while ((frame = WireProtocol.readFrame(in)) != null) {
                    if (frame.type == WireProtocol.FRAME_CONTROL_JSON) {
                        String txt = new String(frame.payload, StandardCharsets.UTF_8);
                        JSONObject hObj = new JSONObject(txt);
                        String hType = hObj.optString("type");
                        if ("helper_ime_state".equals(hType)) {
                            boolean bound = hObj.optBoolean("bound", false);
                            int dId = Math.max(0, hObj.optInt("display_id", 0));
                            helperLastImeDisplayId = dId;
                            if (bound) {
                                helperBoundImeDisplays.add(dId);
                                helperImeAnyBound = true;
                            } else {
                                helperBoundImeDisplays.remove(dId);
                                helperImeAnyBound = !helperBoundImeDisplays.isEmpty();
                            }
                            continue;
                        } else if ("helper_drag_started".equals(hType)) {
                            int dId = Math.max(0, hObj.optInt("display_id", 0));
                            float cx = (float) hObj.optDouble("catcher_x", 0.0);
                            float cy = (float) hObj.optDouble("catcher_y", 0.0);
                            activeDragCatchersByDisplay.put(dId, new float[]{cx, cy});
                            continue;
                        } else if ("ime_fallback_inject".equals(hType)) {
                            int fbDisp = hObj.optInt("display_id", 0);
                            String fbText = hObj.optString("text", "");
                            injectTextDirectFallback(fbDisp, fbText);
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
                if (writer != null && helperClient == writer) {
                    helperClient = null;
                    helperBoundImeDisplays.clear();
                    helperImeAnyBound = false;
                }
                try { closeable.close(); } catch (Exception ignored) {}
            }
        }, "OpenMeld-HelperBridge");
        t.setDaemon(true);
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

    private JSONObject buildDeviceHello() throws Exception {
        int[] phys = DisplaySessionManager.queryRotatedDisplayMetrics(systemContext);
        int phoneDensityDpi = DisplaySessionManager.queryPhoneDensityDpi(phys[2]);
        int cornerRadiusPx = DisplaySessionManager.queryDisplayCornerRadiusPx(systemContext);
        boolean supportsPstnAudio = pstnCallEngine.isPstnCallAudioSupported();

        String serial = WireProtocol.execShellCapture("getprop ro.serialno");
        if (serial.isEmpty()) serial = Build.MODEL;
        String oneUi = WireProtocol.execShellCapture("getprop ro.build.version.oneui");
        String miui = WireProtocol.execShellCapture("getprop ro.miui.ui.version.name");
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
        return hello;
    }

    private void handleDesktopStream(InputStream rawIn, OutputStream rawOut) throws Exception {
        WireProtocol.Writer writer = new WireProtocol.Writer(rawOut);
        DataInputStream in = new DataInputStream(rawIn);
        desktopClients.add(writer);
        if (imeBridgeEnabled) {
            activateCollaborativeImeIfAvailable();
        }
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
                    case WireProtocol.FRAME_PING:
                        writer.sendFrame(WireProtocol.FRAME_PONG, frame.payload);
                        break;
                    case WireProtocol.FRAME_INPUT_FAST:
                        inputAndCall.handleFastInputPayload(frame.payload);
                        break;
                    case WireProtocol.FRAME_CALL_AUDIO_PCM:
                        // [direction: u8 (1 = Uplink PC->Phone)][pts_us: i64_be][pcm16le_16khz_mono...]
                        if (frame.payload.length > 9 && frame.payload[0] == 1) {
                            pstnCallEngine.enqueueUplinkPcm(frame.payload, 9, frame.payload.length - 9);
                        }
                        break;
                    case WireProtocol.FRAME_FILE_CHUNK:
                        if (frame.payload.length >= 17) {
                            ByteBuffer bb = ByteBuffer.wrap(frame.payload);
                            long reqId = bb.getLong();
                            bb.getLong(); // offset
                            boolean eof = bb.get() != 0;
                            fileEngine.handleIncomingFileChunk(reqId, eof, frame.payload, 17, frame.payload.length - 17, writer);
                        }
                        break;
                    case WireProtocol.FRAME_CONTROL_JSON:
                        JSONObject msg = new JSONObject(new String(frame.payload, StandardCharsets.UTF_8));
                        try {
                            dispatchControlMessage(msg, writer);
                        } catch (Throwable cmdErr) {
                            System.err.println("Error handling control msg " + msg.optString("type") + ": " + cmdErr);
                            cmdErr.printStackTrace(System.err);
                        }
                        break;
                    default:
                        break;
                }
            }
        } finally {
            desktopClients.remove(writer);
            if (desktopClients.isEmpty()) {
                audioEngine.stop();
                pstnCallEngine.setCallAudioOnHost(false);
                displayManager.closeAll();
                activeDragCatchersByDisplay.clear();
                DisplayPowerController.restoreOnShutdown();
                setLeasedHelperActivitiesEnabled(false);
                restoreUserIme();
            }
        }
    }

    private static String optNullable(JSONObject msg, String key) {
        if (msg == null || !msg.has(key) || msg.isNull(key)) {
            return null;
        }
        String v = msg.optString(key, null);
        return ("null".equals(v) || (v != null && v.isEmpty())) ? null : v;
    }

    private boolean canRouteToHelperIme(int targetDisplayId) {
        if (!imeBridgeEnabled || helperClient == null || !helperImeAnyBound) {
            return false;
        }
        return helperBoundImeDisplays.contains(targetDisplayId)
                || helperLastImeDisplayId == targetDisplayId
                || helperBoundImeDisplays.contains(0)
                || targetDisplayId == 0;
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
                break;
            case "rotate_main_display":
                rotateMainDisplay();
                break;
            case "open_meld_app_display":
                displayManager.openMeldAppDisplay(
                        writer,
                        msg.getString("package_name"),
                        optNullable(msg, "activity"),
                        msg.optInt("width", 960),
                        msg.optInt("height", 1280),
                        msg.optInt("dpi", 220),
                        msg.optInt("bitrate_bps", 6_000_000),
                        msg.optBoolean("pins_density", false));
                break;
            case "resize_virtual_display":
                displayManager.resizeVirtualDisplay(
                        msg.getInt("display_id"),
                        msg.getInt("width"),
                        msg.getInt("height"),
                        msg.optInt("dpi", 0),
                        msg.optBoolean("pins_density", false),
                        writer);
                break;
            case "close_display":
                displayManager.closeDisplay(msg.getInt("display_id"), writer, true);
                break;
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
                if (helperClient != null) {
                    helperClient.sendJson(msg);
                }
                break;
            }
            case "ime_set_composing": {
                int compDisp = msg.optInt("display_id", 0);
                if (canRouteToHelperIme(compDisp)) {
                    helperClient.sendJson(msg);
                }
                break;
            }
            case "ime_commit_text": {
                int targetDisp = msg.optInt("display_id", 0);
                String text = msg.optString("text", "");
                if (text.isEmpty()) break;
                if (canRouteToHelperIme(targetDisp)) {
                    helperClient.sendJson(msg);
                } else {
                    injectTextDirectFallback(targetDisp, text);
                }
                break;
            }
            case "ime_key_action": {
                int keyDisp = msg.optInt("display_id", 0);
                if (canRouteToHelperIme(keyDisp)) {
                    helperClient.sendJson(msg);
                } else {
                    inputAndCall.injectKeyTap(keyDisp, KeyEvent.KEYCODE_ENTER, 0);
                }
                break;
            }
            case "ime_editor_command": {
                int cmdDisp = msg.optInt("display_id", 0);
                int command = msg.optInt("command", 0);
                if (canRouteToHelperIme(cmdDisp)) {
                    helperClient.sendJson(msg);
                } else {
                    executeFallbackEditorKeyCommand(cmdDisp, command);
                }
                break;
            }
            case "clipboard_update": {
                String sha = msg.optString("sha256", "");
                boolean pasteNow = msg.optBoolean("paste_now", false);
                int targetDisp = msg.optInt("target_display_id", 0);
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
                    if (helperClient != null) {
                        helperClient.sendJson(msg);
                    }
                    if (pasteNow && hasText && !canRouteToHelperIme(targetDisp)) {
                        inputAndCall.injectKeyTap(targetDisp, KeyEvent.KEYCODE_PASTE, 0);
                    } else if (pasteNow && hasImg && helperClient == null) {
                        inputAndCall.injectKeyTap(targetDisp, KeyEvent.KEYCODE_PASTE, 0);
                    }
                }
                break;
            }
            case "notification_reply": {
                String key = msg.optString("key", "");
                String replyText = msg.optString("reply_text", "");
                if (!notificationEngine.handleInlineReply(key, replyText) && helperClient != null) {
                    helperClient.sendJson(msg);
                }
                break;
            }
            case "notification_trigger_action": {
                String key = msg.optString("key", "");
                int idx = msg.optInt("action_index", -1);
                if (!notificationEngine.handleTriggerAction(key, idx) && helperClient != null) {
                    helperClient.sendJson(msg);
                }
                break;
            }
            case "notification_dismiss": {
                String key = msg.optString("key", "");
                if (!notificationEngine.handleDismiss(key) && helperClient != null) {
                    helperClient.sendJson(msg);
                }
                break;
            }
            case "notification_snooze": {
                String key = msg.optString("key", "");
                long durationMs = msg.optLong("duration_ms", 900_000L);
                if (!notificationEngine.handleSnooze(key, durationMs) && helperClient != null) {
                    helperClient.sendJson(msg);
                }
                break;
            }
            case "bind_widget":
                WireProtocol.execShellCapture(
                        "cmd appwidget grantbind --package " + ShellAttributionContext.HELPER_PACKAGE + " --user 0 >/dev/null 2>&1 || true");
                if (helperClient != null) {
                    helperClient.sendJson(msg);
                }
                break;
            case "camera_control":
            case "list_widgets_request":
            case "unbind_widget":
            case "widget_tap":
            case "open_url_result":
                if (helperClient != null) {
                    helperClient.sendJson(msg);
                }
                break;
            case "call_command":
                inputAndCall.executeCallCommand(
                        msg.optString("action", ""),
                        optNullable(msg, "argument"),
                        pstnCallEngine,
                        helperClient);
                break;
            case "list_apps_request":
                fileEngine.handleListApps(msg.optBoolean("include_icons", false), writer);
                break;
            case "launch_app": {
                String pkg = msg.getString("package_name");
                if (msg.optBoolean("in_meld_window", false)) {
                    displayManager.openMeldAppDisplay(
                            writer,
                            pkg,
                            null,
                            msg.optInt("width", 960),
                            msg.optInt("height", 1280),
                            msg.optInt("dpi", 220),
                            6_000_000,
                            false);
                } else {
                    displayManager.launchAppOnDisplay(pkg, null, 0);
                }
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
            case "drag_drop_received_on_android":
                if (helperClient != null) {
                    helperClient.sendJson(msg);
                }
                break;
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
        switch (command) {
            case 1: // Copy
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_COPY, 0);
                break;
            case 2: // Paste
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_PASTE, 0);
                break;
            case 3: // SelectAll
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_A, KeyEvent.META_CTRL_ON);
                break;
            case 4: // SelectLeft
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.META_SHIFT_ON);
                break;
            case 5: // SelectRight
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_DPAD_RIGHT, KeyEvent.META_SHIFT_ON);
                break;
            case 6: // SelectUp
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_DPAD_UP, KeyEvent.META_SHIFT_ON);
                break;
            case 7: // SelectDown
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_DPAD_DOWN, KeyEvent.META_SHIFT_ON);
                break;
            case 8: // Cut
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_CUT, 0);
                break;
            case 9: // Undo
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_Z, KeyEvent.META_CTRL_ON);
                break;
            case 10: // Redo
                inputAndCall.injectKeyTap(displayId, KeyEvent.KEYCODE_Z, KeyEvent.META_CTRL_ON | KeyEvent.META_SHIFT_ON);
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
        if (!inputAndCall.tryInjectAsciiKeyEvents(targetDisp, text)) {
            try {
                String sha = sha256Hex(text.getBytes(StandardCharsets.UTF_8));
                lastClipboardSha = sha;
                setDeviceClipboardText(text);
                if (helperClient != null) {
                    JSONObject cMsg = new JSONObject();
                    cMsg.put("type", "clipboard_update");
                    cMsg.put("mime", "text/plain");
                    cMsg.put("text", text);
                    cMsg.put("sha256", sha);
                    helperClient.sendJson(cMsg);
                }
            } catch (Exception ignored) {
                setDeviceClipboardText(text);
            }
            try { Thread.sleep(35); } catch (InterruptedException ignored) {}
            inputAndCall.injectKeyTap(targetDisp, KeyEvent.KEYCODE_PASTE, 0);
        }
    }

    private synchronized void activateCollaborativeImeIfAvailable() {
        new Thread(() -> {
            try {
                String current = WireProtocol.execShellCapture("settings get secure default_input_method").trim();
                if (!current.isEmpty() && !MELD_IME_ID.equals(current) && !"null".equalsIgnoreCase(current)) {
                    savedUserIme = current;
                }
                if (savedUserIme != null && !savedUserIme.isEmpty()) {
                    ImeWatchdogMain.acquireOrRefreshLease(savedUserIme);
                }
                String checkPkg = WireProtocol.execShellCapture("pm path " + ShellAttributionContext.HELPER_PACKAGE);
                if (checkPkg.contains("package:")) {
                    WireProtocol.execShellCapture(
                            "ime enable " + MELD_IME_ID + " >/dev/null 2>&1; ime set " + MELD_IME_ID + " >/dev/null 2>&1");
                }
            } catch (Throwable ignored) {
            }
        }, "OpenMeld-ImeEnable").start();
    }

    private synchronized void restoreUserIme() {
        final String prev = savedUserIme;
        helperBoundImeDisplays.clear();
        helperImeAnyBound = false;
        new Thread(() -> {
            try {
                ImeWatchdogMain.releaseLeaseAndRestore(prev);
            } catch (Throwable ignored) {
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
