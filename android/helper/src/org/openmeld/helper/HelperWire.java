package org.openmeld.helper;

import android.os.Process;

import org.json.JSONObject;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class HelperWire {
    public static final short WIRE_MAGIC = 0x4F4D;
    public static final byte FRAME_CONTROL_JSON = 0x01;
    public static final byte FRAME_CAMERA_H264  = 0x06;
    public static final byte FRAME_WIDGET_FRAME = 0x07;
    private static final int LOOPBACK_IO_BUF_BYTES = 32 * 1024;
    private static final int LOOPBACK_SOCK_BUF_BYTES = 256 * 1024;

    public interface MessageListener {
        void onServerJson(JSONObject msg);
    }

    private static final List<MessageListener> LISTENERS = new CopyOnWriteArrayList<>();
    private static volatile DataOutputStream activeOut = null;
    private static final Object WRITE_LOCK = new Object();

    // Dedicated high-priority FIFO lane for IME / caret / control JSON so bulk widget/camera frames never delay keystrokes!
    private static final ExecutorService CONTROL_WRITE_EXECUTOR = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "OpenMeld-HelperCtrlOut");
        t.setDaemon(true);
        t.setPriority(Thread.NORM_PRIORITY + 2);
        return t;
    });
    private static final ExecutorService BULK_WRITE_EXECUTOR = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "OpenMeld-HelperBulkOut");
        t.setDaemon(true);
        return t;
    });
    private static volatile boolean loopStarted = false;
    private static volatile boolean imeServiceActive = false;

    public static void setImeServiceActive(boolean active) {
        boolean changed = (imeServiceActive != active);
        imeServiceActive = active;
        if (changed && activeOut != null) {
            JSONObject hello = buildHelperHello();
            if (hello != null) {
                sendJson(hello);
            }
        }
    }

    public static boolean isImeServiceActive() {
        return imeServiceActive;
    }

    private static JSONObject buildHelperHello() {
        try {
            int uid = Process.myUid();
            JSONObject hello = new JSONObject();
            hello.put("type", "helper_hello");
            hello.put("user_id", uid / 100000);
            hello.put("uid", uid);
            hello.put("pid", Process.myPid());
            hello.put("ime_service_active", imeServiceActive);
            return hello;
        } catch (Exception e) {
            return null;
        }
    }

    public static void addListener(MessageListener l) {
        if (!LISTENERS.contains(l)) {
            LISTENERS.add(l);
        }
    }

    public static void removeListener(MessageListener l) {
        LISTENERS.remove(l);
    }

    public static boolean isConnected() {
        return activeOut != null;
    }

    public static final int HELPER_LOOPBACK_PORT = 27186;

    public static synchronized void ensureStarted() {
        if (loopStarted) return;
        loopStarted = true;
        Thread t = new Thread(() -> {
            long retryDelayMs = 250L;
            while (true) {
                Socket sock = new Socket();
                try {
                    try { sock.setTcpNoDelay(true); } catch (Throwable ignored) {}
                    try { sock.setSendBufferSize(LOOPBACK_SOCK_BUF_BYTES); } catch (Throwable ignored) {}
                    try { sock.setReceiveBufferSize(LOOPBACK_SOCK_BUF_BYTES); } catch (Throwable ignored) {}
                    try { sock.setTrafficClass(0x10); } catch (Throwable ignored) {}
                    sock.connect(new InetSocketAddress("127.0.0.1", HELPER_LOOPBACK_PORT), 1500);
                    sock.setTcpNoDelay(true);
                    retryDelayMs = 250L;
                    DataOutputStream newOut = new DataOutputStream(
                            new BufferedOutputStream(sock.getOutputStream(), LOOPBACK_IO_BUF_BYTES));
                    synchronized (WRITE_LOCK) {
                        activeOut = newOut;
                        JSONObject hello = buildHelperHello();
                        if (hello != null) {
                            byte[] helloBytes = hello.toString().getBytes(StandardCharsets.UTF_8);
                            newOut.writeShort(WIRE_MAGIC);
                            newOut.writeByte(FRAME_CONTROL_JSON);
                            newOut.writeInt(helloBytes.length);
                            newOut.write(helloBytes);
                            newOut.flush();
                        }
                    }
                    JSONObject connectedEv = new JSONObject();
                    connectedEv.put("type", "_helper_wire_connected");
                    for (MessageListener l : LISTENERS) {
                        try { l.onServerJson(connectedEv); } catch (Exception ignored) {}
                    }
                    DataInputStream in = new DataInputStream(
                            new BufferedInputStream(sock.getInputStream(), LOOPBACK_IO_BUF_BYTES));
                    while (true) {
                        short magic;
                        try {
                            magic = in.readShort();
                        } catch (EOFException eof) {
                            break;
                        }
                        if (magic != WIRE_MAGIC) break;
                        byte ftype = in.readByte();
                        int len = in.readInt();
                        if (len < 0 || len > 32 * 1024 * 1024) break;
                        byte[] buf = (len > 0) ? new byte[len] : new byte[0];
                        if (len > 0) in.readFully(buf);
                        if (ftype == FRAME_CONTROL_JSON) {
                            JSONObject obj = new JSONObject(new String(buf, StandardCharsets.UTF_8));
                            for (MessageListener l : LISTENERS) {
                                try { l.onServerJson(obj); } catch (Exception ignored) {}
                            }
                        }
                    }
                } catch (Exception ignored) {
                } finally {
                    activeOut = null;
                    try { sock.close(); } catch (IOException ignored) {}
                }
                try { Thread.sleep(retryDelayMs); } catch (InterruptedException ignored) {}
                retryDelayMs = Math.min(5000L, retryDelayMs * 2L);
            }
        }, "OpenMeld-HelperIPC");
        t.setDaemon(true);
        t.setPriority(Thread.NORM_PRIORITY + 2);
        t.start();
    }

    public static void sendJson(JSONObject obj) {
        if (obj == null) return;
        final byte[] bytes = obj.toString().getBytes(StandardCharsets.UTF_8);
        CONTROL_WRITE_EXECUTOR.execute(() -> writeFrameBlocking(FRAME_CONTROL_JSON, bytes));
    }

    public static void sendCameraH264(
            final boolean front,
            final int width,
            final int height,
            final long ptsUs,
            byte[] nal,
            int off,
            int len) {
        final int safeLen = Math.max(0, len);
        final byte[] copy = new byte[safeLen];
        if (safeLen > 0 && nal != null) {
            System.arraycopy(nal, off, copy, 0, safeLen);
        }
        BULK_WRITE_EXECUTOR.execute(() -> {
            DataOutputStream out = activeOut;
            if (out == null) return;
            synchronized (WRITE_LOCK) {
                try {
                    out.writeShort(WIRE_MAGIC);
                    out.writeByte(FRAME_CAMERA_H264);
                    out.writeInt(13 + safeLen);
                    out.writeByte(front ? 1 : 0);
                    out.writeShort((short) width);
                    out.writeShort((short) height);
                    out.writeLong(ptsUs);
                    if (safeLen > 0) {
                        out.write(copy, 0, safeLen);
                    }
                    out.flush();
                } catch (IOException e) {
                    if (activeOut == out) activeOut = null;
                }
            }
        });
    }

    public static void sendWidgetPng(final int widgetId, final int width, final int height, final byte[] png) {
        final byte[] safePng = (png != null) ? png : new byte[0];
        BULK_WRITE_EXECUTOR.execute(() -> {
            DataOutputStream out = activeOut;
            if (out == null) return;
            synchronized (WRITE_LOCK) {
                try {
                    out.writeShort(WIRE_MAGIC);
                    out.writeByte(FRAME_WIDGET_FRAME);
                    out.writeInt(8 + safePng.length);
                    out.writeInt(widgetId);
                    out.writeShort((short) width);
                    out.writeShort((short) height);
                    if (safePng.length > 0) {
                        out.write(safePng);
                    }
                    out.flush();
                } catch (IOException e) {
                    if (activeOut == out) activeOut = null;
                }
            }
        });
    }

    public static void sendRaw(final byte type, final byte[] payload) {
        final byte[] data = (payload != null) ? payload : new byte[0];
        ExecutorService exec = (type == FRAME_CONTROL_JSON) ? CONTROL_WRITE_EXECUTOR : BULK_WRITE_EXECUTOR;
        exec.execute(() -> writeFrameBlocking(type, data));
    }

    private static void writeFrameBlocking(byte type, byte[] payload) {
        DataOutputStream out = activeOut;
        if (out == null) return;
        synchronized (WRITE_LOCK) {
            try {
                out.writeShort(WIRE_MAGIC);
                out.writeByte(type);
                out.writeInt(payload.length);
                if (payload.length > 0) {
                    out.write(payload);
                }
                out.flush();
            } catch (IOException e) {
                if (activeOut == out) {
                    activeOut = null;
                }
            }
        }
    }
}
