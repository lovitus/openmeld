package org.openmeld.server;

import org.json.JSONObject;
import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.TimeUnit;

public final class WireProtocol {
    public static final short WIRE_MAGIC = 0x4F4D; // "OM"
    public static final int MAX_FRAME_SIZE = 32 * 1024 * 1024;
    private static final int IO_BUFFER_BYTES = 64 * 1024;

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

    /**
     * Wraps a raw socket InputStream in a 64 KB BufferedInputStream so 50-byte InputFast frames
     * parse from user-space memory in a single recv() syscall instead of 4 separate JNI reads.
     */
    public static DataInputStream wrapBufferedInput(InputStream rawIn) {
        if (rawIn instanceof DataInputStream) {
            return (DataInputStream) rawIn;
        }
        InputStream buffered = (rawIn instanceof BufferedInputStream)
                ? rawIn
                : new BufferedInputStream(rawIn, IO_BUFFER_BYTES);
        return new DataInputStream(buffered);
    }

    public static final class Writer {
        private final DataOutputStream out;

        public Writer(OutputStream os) {
            OutputStream buffered = (os instanceof BufferedOutputStream)
                    ? os
                    : new BufferedOutputStream(os, IO_BUFFER_BYTES);
            this.out = new DataOutputStream(buffered);
        }

        public synchronized void sendFrame(byte type, byte[] payload) throws IOException {
            int len = (payload == null) ? 0 : payload.length;
            out.writeShort(WIRE_MAGIC);
            out.writeByte(type);
            out.writeInt(len);
            if (len > 0) {
                out.write(payload, 0, len);
            }
            out.flush();
        }

        public void sendJson(JSONObject obj) throws IOException {
            byte[] utf8 = obj.toString().getBytes(StandardCharsets.UTF_8);
            sendFrame(FRAME_CONTROL_JSON, utf8);
        }

        /**
         * Zero-extra-copy combined H.264 frame writer: writes the 7-byte outer wire header,
         * 17-byte video header, and Annex-B NAL payload directly into the 64 KB BufferedOutputStream
         * and flushes once (1 syscall, 0 intermediate ByteBuffer heap allocations).
         */
        public synchronized void sendVideoFrame(
                int displayId,
                long ptsUs,
                byte flags,
                int width,
                int height,
                byte[] nal,
                int off,
                int len) throws IOException {
            int safeLen = Math.max(0, len);
            out.writeShort(WIRE_MAGIC);
            out.writeByte(FRAME_VIDEO_H264);
            out.writeInt(17 + safeLen);
            out.writeInt(displayId);
            out.writeLong(ptsUs);
            out.writeByte(flags);
            out.writeShort((short) width);
            out.writeShort((short) height);
            if (safeLen > 0 && nal != null) {
                out.write(nal, off, safeLen);
            }
            out.flush();
        }

        public synchronized void sendAudioFrame(
                int sampleRate,
                int channels,
                long ptsUs,
                byte[] pcm,
                int len) throws IOException {
            int safeLen = Math.max(0, len);
            out.writeShort(WIRE_MAGIC);
            out.writeByte(FRAME_AUDIO_PCM);
            out.writeInt(14 + safeLen);
            out.writeInt(sampleRate);
            out.writeByte(channels);
            out.writeByte(0); // PCM16LE
            out.writeLong(ptsUs);
            if (safeLen > 0 && pcm != null) {
                out.write(pcm, 0, safeLen);
            }
            out.flush();
        }

        /**
         * Sends FrameType 0x0A (`CallAudioPcm`): 9-byte Big-Endian header
         * `[direction: u8 (0=Downlink Phone->PC, 1=Uplink PC->Phone)][pts_us: i64_be][pcm16le_16khz_mono...]`
         */
        public synchronized void sendCallAudioFrame(
                byte direction,
                long ptsUs,
                byte[] pcm,
                int len) throws IOException {
            int safeLen = Math.max(0, len);
            out.writeShort(WIRE_MAGIC);
            out.writeByte(FRAME_CALL_AUDIO_PCM);
            out.writeInt(9 + safeLen);
            out.writeByte(direction);
            out.writeLong(ptsUs);
            if (safeLen > 0 && pcm != null) {
                out.write(pcm, 0, safeLen);
            }
            out.flush();
        }

        public synchronized void sendFileChunk(
                long reqId,
                long offset,
                boolean eof,
                byte[] data,
                int len) throws IOException {
            int safeLen = Math.max(0, len);
            out.writeShort(WIRE_MAGIC);
            out.writeByte(FRAME_FILE_CHUNK);
            out.writeInt(17 + safeLen);
            out.writeLong(reqId);
            out.writeLong(offset);
            out.writeByte(eof ? 1 : 0);
            if (safeLen > 0 && data != null) {
                out.write(data, 0, safeLen);
            }
            out.flush();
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
        byte[] payload = (len > 0) ? new byte[len] : new byte[0];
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
