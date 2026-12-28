package org.openmeld.server;

import android.media.AudioFormat;
import android.media.AudioRecord;
import android.media.MediaRecorder;

import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Captures internal system audio (REMOTE_SUBMIX = 8 under UID 2000) in low-latency 20ms PCM frames.
 */
public final class AudioCaptureEngine {
    private static final int SAMPLE_RATE = 48000;
    private static final int CHANNELS = 2;
    private static final int FRAME_BYTES = 3840; // 20ms @ 48kHz stereo PCM16

    private final AtomicBoolean running = new AtomicBoolean(false);
    private Thread captureThread;
    private AudioRecord audioRecord;

    public synchronized void setEnabled(boolean enable, final WireProtocol.Writer writer) {
        if (enable) {
            if (running.get()) return;
            start(writer);
        } else {
            stop();
        }
    }

    private void start(final WireProtocol.Writer writer) {
        try {
            int minBuf = AudioRecord.getMinBufferSize(
                    SAMPLE_RATE, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT);
            int bufSize = Math.max(minBuf * 2, FRAME_BYTES * 4);
            // REMOTE_SUBMIX (8) captures device playback cleanly under UID 2000 shell privileges
            audioRecord = new AudioRecord(
                    MediaRecorder.AudioSource.REMOTE_SUBMIX,
                    SAMPLE_RATE,
                    AudioFormat.CHANNEL_IN_STEREO,
                    AudioFormat.ENCODING_PCM_16BIT,
                    bufSize);
            if (audioRecord.getState() != AudioRecord.STATE_INITIALIZED) {
                audioRecord.release();
                audioRecord = null;
                return;
            }
            audioRecord.startRecording();
            running.set(true);
            captureThread = new Thread(() -> {
                byte[] pcm = new byte[FRAME_BYTES];
                while (running.get()) {
                    try {
                        int read = audioRecord.read(pcm, 0, pcm.length);
                        if (read > 0) {
                            long ptsUs = System.nanoTime() / 1000L;
                            writer.sendAudioFrame(SAMPLE_RATE, CHANNELS, ptsUs, pcm, read);
                        }
                    } catch (Exception e) {
                        break;
                    }
                }
            }, "OpenMeld-AudioCap");
            captureThread.setDaemon(true);
            captureThread.start();
        } catch (Throwable ignored) {
        }
    }

    public synchronized void stop() {
        running.set(false);
        if (captureThread != null) {
            captureThread.interrupt();
            captureThread = null;
        }
        if (audioRecord != null) {
            try { audioRecord.stop(); } catch (Exception ignored) {}
            try { audioRecord.release(); } catch (Exception ignored) {}
            audioRecord = null;
        }
    }
}
