package org.openmeld.server;

import org.json.JSONObject;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.TimeUnit;

public final class WireProtocol {
    public static final short WIRE_MAGIC = 0x4F4D; // "OM"
    public static final int MAX_FRAME_SIZE = 32 * 1024 * 1024;

    public static final byte FRAME_CONTROL_JSON   = 0x01;
    public static final byte FRAME_VIDEO_H264     = 0x02;
    public static final byte FRAME_AUDIO_PCM      = 0x03;
    public static final byte FRAME_INPUT_FAST     = 0x04;
    public static final byte FRAME_FILE_CHUNK     = 0x05;
    public static final byte FRAME_CAMERA_H264    = 0x06;
    public static final byte FRAME_WIDGET_FRAME   = 0x07;
    public static final byte FRAME_PING           = 0x08;
    public static final byte FRAME_PONG           = 0x09;
    public static final byte FRAME_CALL_AUDIO_PCM = 0x0A;

    public static final class Frame {
        public final byte type;
        public final byte[] payload;

        public Frame(byte type, byte[] payload) {
            this.type = type;
            this.payload = payload;
        }
    }

    public static final class Writer {
        private final DataOutputStream out;

        public Writer(OutputStream os) {
            this.out = new DataOutputStream(os);
        }

        public synchronized void sendFrame(byte type, byte[] payload) throws IOException {
            int len = (payload == null) ? 0 : payload.length;
            out.writeShort(WIRE_MAGIC);
            out.writeByte(type);
            out.writeInt(len);
            if (len > 0) {
                out.write(payload);
            }
            out.flush();
        }

        public void sendJson(JSONObject obj) throws IOException {
            byte[] utf8 = obj.toString().getBytes(StandardCharsets.UTF_8);
            sendFrame(FRAME_CONTROL_JSON, utf8);
        }

        public void sendVideoFrame(int displayId, long ptsUs, byte flags, int width, int height, byte[] nal, int off, int len) throws IOException {
            ByteBuffer bb = ByteBuffer.allocate(17 + len);
            bb.putInt(displayId);
            bb.putLong(ptsUs);
            bb.put(flags);
            bb.putShort((short) width);
            bb.putShort((short) height);
            bb.put(nal, off, len);
            sendFrame(FRAME_VIDEO_H264, bb.array());
        }

        public void sendAudioFrame(int sampleRate, int channels, long ptsUs, byte[] pcm, int len) throws IOException {
            ByteBuffer bb = ByteBuffer.allocate(14 + len);
            bb.putInt(sampleRate);
            bb.put((byte) channels);
            bb.put((byte) 0); // PCM16LE
            bb.putLong(ptsUs);
            bb.put(pcm, 0, len);
            sendFrame(FRAME_AUDIO_PCM, bb.array());
        }

        /**
         * Sends FrameType 0x0A (`CallAudioPcm`): 9-byte Big-Endian header
         * `[direction: u8 (0=Downlink Phone->PC, 1=Uplink PC->Phone)][pts_us: i64_be][pcm16le_16khz_mono...]`
         */
        public void sendCallAudioFrame(byte direction, long ptsUs, byte[] pcm, int len) throws IOException {
            ByteBuffer bb = ByteBuffer.allocate(9 + len);
            bb.put(direction);
            bb.putLong(ptsUs);
            if (len > 0) {
                bb.put(pcm, 0, len);
            }
            sendFrame(FRAME_CALL_AUDIO_PCM, bb.array());
        }

        public void sendFileChunk(long reqId, long offset, boolean eof, byte[] data, int len) throws IOException {
            ByteBuffer bb = ByteBuffer.allocate(17 + len);
            bb.putLong(reqId);
            bb.putLong(offset);
            bb.put((byte) (eof ? 1 : 0));
            if (len > 0) {
                bb.put(data, 0, len);
            }
            sendFrame(FRAME_FILE_CHUNK, bb.array());
        }
    }

    public static Frame readFrame(DataInputStream in) throws IOException {
        short magic;
        try {
            magic = in.readShort();
        } catch (EOFException eof) {
            return null;
        }
        if (magic != WIRE_MAGIC) {
            throw new IOException("Invalid wire magic: 0x" + Integer.toHexString(magic & 0xFFFF));
        }
        byte type = in.readByte();
        int len = in.readInt();
        if (len < 0 || len > MAX_FRAME_SIZE) {
            throw new IOException("Frame size out of bounds: " + len);
        }
        byte[] payload = new byte[len];
        if (len > 0) {
            in.readFully(payload);
        }
        return new Frame(type, payload);
    }

    public static String execShellCapture(String cmd) {
        try {
            Process p = Runtime.getRuntime().exec(new String[]{"/system/bin/sh", "-c", cmd});
            InputStream is = p.getInputStream();
            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            byte[] buf = new byte[4096];
            int r;
            while ((r = is.read(buf)) != -1) {
                bos.write(buf, 0, r);
            }
            p.waitFor(15, TimeUnit.SECONDS);
            return bos.toString("UTF-8").trim();
        } catch (Exception e) {
            return "";
        }
    }

    public static int execShellExitCode(String cmd) {
        try {
            Process p = Runtime.getRuntime().exec(new String[]{"/system/bin/sh", "-c", cmd});
            if (!p.waitFor(15, TimeUnit.SECONDS)) {
                p.destroyForcibly();
                return -1;
            }
            return p.exitValue();
        } catch (Exception e) {
            return -1;
        }
    }
}
