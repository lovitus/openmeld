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
    private volatile String lastClipboardSha = "";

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
        this.mcpObserver = new McpUiObserver();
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
                        broadcastToDesktops(new JSONObject(txt));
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
        int[] phys = DisplaySessionManager.queryPhysicalDisplayMetrics();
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
            case "ime_set_composing":
            case "ime_commit_text":
            case "ime_key_action":
                if (helperClient != null) {
                    helperClient.sendJson(msg);
                } else if ("ime_commit_text".equals(type)) {
                    // Fallback when helper IME is not active: inject text via shell input or clipboard paste
                    String text = msg.optString("text", "");
                    if (!text.isEmpty() && text.chars().allMatch(c -> c >= 32 && c < 127)) {
                        String escaped = text.replace(" ", "%s").replace("'", "");
                        WireProtocol.execShellCapture("input text '" + escaped + "'");
                    } else if (!text.isEmpty()) {
                        setDeviceClipboardText(text);
                        WireProtocol.execShellCapture("input keyevent 279"); // KEYCODE_PASTE
                    }
                }
                break;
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

    private void setDeviceClipboardText(String text) {
        try {
            Class<?> smCls = Class.forName("android.os.ServiceManager");
            Object binder = smCls.getMethod("getService", String.class).invoke(null, "clipboard");
            Class<?> stubCls = Class.forName("android.content.IClipboard$Stub");
            Object clipboard = stubCls.getMethod("asInterface", android.os.IBinder.class).invoke(null, binder);
            ClipData clip = ClipData.newPlainText("OpenMeld", text);
            for (Method m : clipboard.getClass().getMethods()) {
                if ("setPrimaryClip".equals(m.getName())) {
                    int n = m.getParameterCount();
                    if (n == 2) m.invoke(clipboard, clip, "com.android.shell");
                    else if (n == 3) m.invoke(clipboard, clip, "com.android.shell", 0);
                    else if (n == 4) m.invoke(clipboard, clip, "com.android.shell", null, 0);
                    else if (n == 5) m.invoke(clipboard, clip, "com.android.shell", null, 0, 0);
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
