package org.openmeld.server;

import android.content.ClipData;
import android.content.Context;
import android.content.pm.PackageManager;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.os.Build;
import android.os.Looper;

import org.json.JSONObject;

import java.io.DataInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.lang.reflect.Method;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;

/**
 * Main entry point for `openmeld-server.dex` launched via ADB `app_process` (UID 2000 shell).
 * Bridges USB ADB (`localabstract:openmeld`), LAN/P2P TCP (`0.0.0.0:27185`), and the companion
 * `openmeld-helper.apk` (`localabstract:openmeld_helper`).
 */
public final class OpenMeldServer {
    private final Context systemContext;
    private final DisplaySessionManager displayManager;
    private final InputAndCallBridge inputAndCall;
    private final AudioCaptureEngine audioEngine;
    private final FileAndPackageEngine fileEngine;
    private final McpUiObserver mcpObserver;

    private final List<WireProtocol.Writer> desktopClients = new CopyOnWriteArrayList<>();
    private volatile WireProtocol.Writer helperClient = null;
    private volatile boolean helperImeBound = false;
    private volatile int helperImeDisplayId = 0;
    private volatile String savedUserIme = null;
    private volatile String lastClipboardSha = "";
    private static final String MELD_IME_ID = "org.openmeld.helper/.MeldInputMethodService";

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
        Context sysCtx = acquireSystemContext();
        OpenMeldServer server = new OpenMeldServer(sysCtx);
        server.start(tcpPort);
        Looper.loop();
    }

    private static Context acquireSystemContext() {
        try {
            Class<?> atCls = Class.forName("android.app.ActivityThread");
            Method sysMain = atCls.getMethod("systemMain");
            Object at = sysMain.invoke(null);
            Method getSysCtx = atCls.getMethod("getSystemContext");
            Context sysCtx = (Context) getSysCtx.invoke(at);
            if (sysCtx != null) {
                try {
                    // Crucial under UID 2000: bind opPackageName to "com.android.shell" so DisplayManager/AudioRecord pass AppOps checks!
                    return sysCtx.createPackageContext(
                            "com.android.shell",
                            Context.CONTEXT_INCLUDE_CODE | Context.CONTEXT_IGNORE_SECURITY);
                } catch (Throwable ignored) {
                    return sysCtx;
                }
            }
            return null;
        } catch (Throwable t) {
            t.printStackTrace(System.err);
            return null;
        }
    }

    public OpenMeldServer(Context systemContext) {
        this.systemContext = systemContext;
        this.displayManager = new DisplaySessionManager(systemContext);
        this.inputAndCall = new InputAndCallBridge();
        this.audioEngine = new AudioCaptureEngine();
        this.fileEngine = new FileAndPackageEngine(systemContext);
        this.mcpObserver = new McpUiObserver(systemContext);
    }

    public void start(final int tcpPort) {
        // 1. Companion Helper APK abstract socket listener
        Thread helperAccept = new Thread(() -> {
            try (LocalServerSocket lss = new LocalServerSocket("openmeld_helper")) {
                while (true) {
                    LocalSocket sock = lss.accept();
                    handleHelperConnection(sock);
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

        // 4. Foreground App Handoff Watcher (polls current top resumed package lightweightly every 2.5s when clients connected)
        Thread handoffWatcher = new Thread(() -> {
            String prevTop = "";
            while (true) {
                try {
                    Thread.sleep(2500);
                    if (desktopClients.isEmpty()) continue;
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
        handoffWatcher.setDaemon(true);
        handoffWatcher.start();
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

    private void handleHelperConnection(final LocalSocket sock) {
        Thread t = new Thread(() -> {
            try {
                WireProtocol.Writer writer = new WireProtocol.Writer(sock.getOutputStream());
                helperClient = writer;
                DataInputStream in = new DataInputStream(sock.getInputStream());
                WireProtocol.Frame frame;
                while ((frame = WireProtocol.readFrame(in)) != null) {
                    if (frame.type == WireProtocol.FRAME_CONTROL_JSON) {
                        String txt = new String(frame.payload, StandardCharsets.UTF_8);
                        JSONObject hObj = new JSONObject(txt);
                        String hType = hObj.optString("type");
                        if ("helper_ime_state".equals(hType)) {
                            helperImeBound = hObj.optBoolean("bound", false);
                            helperImeDisplayId = hObj.optInt("display_id", 0);
                            continue;
                        } else if ("ime_fallback_inject".equals(hType)) {
                            int fbDisp = hObj.optInt("display_id", 0);
                            String fbText = hObj.optString("text", "");
                            injectTextDirectFallback(fbDisp, fbText);
                            continue;
                        }
                        broadcastToDesktops(hObj);
                    } else if (frame.type == WireProtocol.FRAME_CAMERA_H264 || frame.type == WireProtocol.FRAME_WIDGET_FRAME) {
                        broadcastBinaryToDesktops(frame.type, frame.payload);
                    }
                }
            } catch (Exception ignored) {
            } finally {
                helperClient = null;
                try { sock.close(); } catch (Exception ignored) {}
            }
        }, "OpenMeld-HelperBridge");
        t.setDaemon(true);
        t.start();
    }

    private JSONObject buildDeviceHello() throws Exception {
        int[] phys = DisplaySessionManager.queryRotatedDisplayMetrics(systemContext);
        String serial = WireProtocol.execShellCapture("getprop ro.serialno");
        if (serial.isEmpty()) serial = Build.MODEL;
        String oneUi = WireProtocol.execShellCapture("getprop ro.build.version.oneui");
        String miui = WireProtocol.execShellCapture("getprop ro.miui.ui.version.name");
        String rom = !oneUi.isEmpty() ? ("OneUI " + oneUi) : (!miui.isEmpty() ? ("HyperOS/MIUI " + miui) : "AOSP");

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
        return hello;
    }

    private void handleDesktopStream(InputStream rawIn, OutputStream rawOut) throws Exception {
        WireProtocol.Writer writer = new WireProtocol.Writer(rawOut);
        DataInputStream in = new DataInputStream(rawIn);
        desktopClients.add(writer);
        activateCollaborativeImeIfAvailable();
        try {
            writer.sendJson(buildDeviceHello());
            WireProtocol.Frame frame;
            while ((frame = WireProtocol.readFrame(in)) != null) {
                switch (frame.type) {
                    case WireProtocol.FRAME_PING:
                        writer.sendFrame(WireProtocol.FRAME_PONG, frame.payload);
                        break;
                    case WireProtocol.FRAME_INPUT_FAST:
                        inputAndCall.handleFastInputPayload(frame.payload);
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
                displayManager.closeAll();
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
                        msg.optInt("bitrate_bps", 6_000_000));
                break;
            case "resize_virtual_display":
                displayManager.resizeVirtualDisplay(
                        msg.getInt("display_id"),
                        msg.getInt("width"),
                        msg.getInt("height"),
                        msg.optInt("dpi", 0),
                        writer);
                break;
            case "close_display":
                displayManager.closeDisplay(msg.getInt("display_id"), writer, true);
                break;
            case "set_audio_enabled":
                audioEngine.setEnabled(msg.optBoolean("enabled", false), writer);
                break;
            case "ime_set_composing": {
                int compDisp = msg.optInt("display_id", 0);
                if (helperClient != null && helperImeBound && (compDisp == 0 || helperImeDisplayId == compDisp)) {
                    helperClient.sendJson(msg);
                }
                break;
            }
            case "ime_commit_text": {
                int targetDisp = msg.optInt("display_id", 0);
                String text = msg.optString("text", "");
                if (text.isEmpty()) break;
                if (helperClient != null && helperImeBound && (targetDisp == 0 || helperImeDisplayId == targetDisp)) {
                    helperClient.sendJson(msg);
                } else {
                    injectTextDirectFallback(targetDisp, text);
                }
                break;
            }
            case "ime_key_action": {
                int keyDisp = msg.optInt("display_id", 0);
                if (helperClient != null && helperImeBound && (keyDisp == 0 || helperImeDisplayId == keyDisp)) {
                    helperClient.sendJson(msg);
                } else {
                    inputAndCall.injectKeyTap(keyDisp, android.view.KeyEvent.KEYCODE_ENTER, 0);
                }
                break;
            }
            case "clipboard_update":
                String sha = msg.optString("sha256", "");
                if (!sha.isEmpty() && !sha.equals(lastClipboardSha)) {
                    lastClipboardSha = sha;
                    if (msg.has("text") && !msg.isNull("text")) {
                        setDeviceClipboardText(msg.getString("text"));
                    }
                    if (helperClient != null) {
                        helperClient.sendJson(msg);
                    }
                }
                break;
            case "notification_reply":
            case "notification_trigger_action":
            case "camera_control":
            case "list_widgets_request":
            case "bind_widget":
            case "unbind_widget":
            case "widget_tap":
                if (helperClient != null) {
                    helperClient.sendJson(msg);
                }
                break;
            case "call_command":
                inputAndCall.executeCallCommand(
                        msg.optString("action", ""),
                        optNullable(msg, "argument"),
                        helperClient);
                break;
            case "list_apps_request":
                fileEngine.handleListApps(msg.optBoolean("include_icons", false), writer);
                break;
            case "launch_app":
                String pkg = msg.getString("package_name");
                if (msg.optBoolean("in_meld_window", false)) {
                    displayManager.openMeldAppDisplay(
                            writer,
                            pkg,
                            null,
                            msg.optInt("width", 960),
                            msg.optInt("height", 1280),
                            msg.optInt("dpi", 220),
                            6_000_000);
                } else {
                    displayManager.launchAppOnDisplay(pkg, null, 0);
                }
                break;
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
            case "mcp_observe_request":
                mcpObserver.handleObserve(
                        msg.getLong("req_id"),
                        msg.optBoolean("include_screenshot", false),
                        writer);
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
                        "cmd window user-rotation lock " + next + " >/dev/null 2>&1 || " +
                        "(settings put system accelerometer_rotation 0; settings put system user_rotation " + next + ") >/dev/null 2>&1");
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
            inputAndCall.injectKeyTap(targetDisp, android.view.KeyEvent.KEYCODE_PASTE, 0);
        }
    }

    private synchronized void activateCollaborativeImeIfAvailable() {
        new Thread(() -> {
            try {
                String current = WireProtocol.execShellCapture("settings get secure default_input_method");
                if (!current.isEmpty() && !MELD_IME_ID.equals(current) && !"null".equals(current)) {
                    savedUserIme = current;
                }
                String checkPkg = WireProtocol.execShellCapture("pm path org.openmeld.helper");
                if (checkPkg.contains("package:")) {
                    WireProtocol.execShellCapture("ime enable " + MELD_IME_ID + " >/dev/null 2>&1; ime set " + MELD_IME_ID + " >/dev/null 2>&1");
                }
            } catch (Throwable ignored) {
            }
        }, "OpenMeld-ImeEnable").start();
    }

    private synchronized void restoreUserIme() {
        final String prev = savedUserIme;
        if (prev != null && !prev.isEmpty() && !MELD_IME_ID.equals(prev)) {
            helperImeBound = false;
            new Thread(() -> {
                try {
                    WireProtocol.execShellCapture("ime set " + prev + " >/dev/null 2>&1");
                } catch (Throwable ignored) {
                }
            }, "OpenMeld-ImeRestore").start();
        }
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
                            args[i] = !assignedPkg ? "com.android.shell" : null;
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

    @SuppressWarnings("unused")
    private static String sha256Hex(byte[] data) throws Exception {
        byte[] d = MessageDigest.getInstance("SHA-256").digest(data);
        StringBuilder sb = new StringBuilder(d.length * 2);
        for (byte b : d) sb.append(String.format("%02x", b));
        return sb.toString();
    }
}
