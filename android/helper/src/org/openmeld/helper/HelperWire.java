package org.openmeld.helper;

import org.json.JSONObject;

import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;

public final class HelperWire {
    public static final short WIRE_MAGIC = 0x4F4D;
    public static final byte FRAME_CONTROL_JSON = 0x01;
    public static final byte FRAME_CAMERA_H264  = 0x06;
    public static final byte FRAME_WIDGET_FRAME = 0x07;

    public interface MessageListener {
        void onServerJson(JSONObject msg);
    }

    private static final List<MessageListener> LISTENERS = new CopyOnWriteArrayList<>();
    private static volatile DataOutputStream activeOut = null;
    private static final Object WRITE_LOCK = new Object();
    private static volatile boolean loopStarted = false;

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
            while (true) {
                Socket sock = new Socket();
                try {
                    sock.connect(new InetSocketAddress("127.0.0.1", HELPER_LOOPBACK_PORT), 1500);
                    sock.setTcpNoDelay(true);
                    activeOut = new DataOutputStream(sock.getOutputStream());
                    JSONObject connectedEv = new JSONObject();
                    connectedEv.put("type", "_helper_wire_connected");
                    for (MessageListener l : LISTENERS) {
                        try { l.onServerJson(connectedEv); } catch (Exception ignored) {}
                    }
                    DataInputStream in = new DataInputStream(sock.getInputStream());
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
                        if (len < 0 || len > 16 * 1024 * 1024) break;
                        byte[] buf = new byte[len];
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
                try { Thread.sleep(250); } catch (InterruptedException ignored) {}
            }
        }, "OpenMeld-HelperIPC");
        t.setDaemon(true);
        t.start();
    }

    public static void sendJson(JSONObject obj) {
        byte[] bytes = obj.toString().getBytes(StandardCharsets.UTF_8);
        sendRaw(FRAME_CONTROL_JSON, bytes);
    }

    public static void sendCameraH264(boolean front, int width, int height, long ptsUs, byte[] nal, int off, int len) {
        ByteBuffer bb = ByteBuffer.allocate(13 + len);
        bb.put((byte) (front ? 1 : 0));
        bb.putShort((short) width);
        bb.putShort((short) height);
        bb.putLong(ptsUs);
        bb.put(nal, off, len);
        sendRaw(FRAME_CAMERA_H264, bb.array());
    }

    public static void sendWidgetPng(int widgetId, int width, int height, byte[] png) {
        ByteBuffer bb = ByteBuffer.allocate(8 + png.length);
        bb.putInt(widgetId);
        bb.putShort((short) width);
        bb.putShort((short) height);
        bb.put(png);
        sendRaw(FRAME_WIDGET_FRAME, bb.array());
    }

    public static void sendRaw(byte type, byte[] payload) {
        DataOutputStream out = activeOut;
        if (out == null) return;
        Thread ioThread = new Thread(() -> {
            synchronized (WRITE_LOCK) {
                try {
                    out.writeShort(WIRE_MAGIC);
                    out.writeByte(type);
                    out.writeInt(payload.length);
                    if (payload.length > 0) out.write(payload);
                    out.flush();
                } catch (IOException e) {
                    activeOut = null;
                }
            }
        });
        ioThread.start();
    }
}
