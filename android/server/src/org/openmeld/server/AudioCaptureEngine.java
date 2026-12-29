package org.openmeld.server;

import android.content.Context;
import android.media.AudioAttributes;
import android.media.AudioDeviceCallback;
import android.media.AudioDeviceInfo;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioPlaybackConfiguration;
import android.media.AudioRecord;
import android.media.MediaRecorder;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.Process;

import org.json.JSONObject;

import java.lang.reflect.Method;
import java.util.List;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * 48 kHz Stereo PCM16 System Audio Capture Engine (`FrameType 0x03`):
 * 1) Tier 1 Dynamic `AudioPolicy` (`ROUTE_FLAG_LOOP_BACK = 2`) -> Tier 2 `AudioRecord.Builder(REMOTE_SUBMIX)`
 *    under `ShellAttributionContext` -> Tier 3 direct `AudioRecord(REMOTE_SUBMIX)`.
 * 2) `AudioPlaybackCallback` Active Playback Silence Gate (`X0.W0`): pauses zero-PCM capture & network traffic
 *    whenever no app on the phone is playing sound, resuming instantaneously on playback start.
 * 3) `AudioDeviceCallback` External Headphone Auto-Yield (`X0.Y0`): detects wired/Bluetooth/USB/BLE headphones,
 *    pauses audio hijacking when `headphoneExceptionEnabled` is true so phone earbuds keep playing sound,
 *    and emits `audio_route_changed { external_headphones, forwarding_paused }`.
 */
public final class AudioCaptureEngine {
    private static final int SAMPLE_RATE = 48000;
    private static final int CHANNELS = 2;
    private static final int FRAME_BYTES = 3840; // 20ms @ 48kHz stereo PCM16
    private static final int[] CAPTURE_USAGES = {
            AudioAttributes.USAGE_UNKNOWN,
            AudioAttributes.USAGE_MEDIA,
            AudioAttributes.USAGE_GAME,
            AudioAttributes.USAGE_VOICE_COMMUNICATION,
            AudioAttributes.USAGE_VOICE_COMMUNICATION_SIGNALLING
    };

    public interface RouteEventSink {
        void onAudioRouteJson(JSONObject msg);
    }

    private final Context shellContext;
    private final AudioManager audioManager;
    private final int myUid = Process.myUid();

    private final Object stateLock = new Object();
    private final AtomicBoolean sessionRunning = new AtomicBoolean(false);
    private volatile RouteEventSink routeSink;
    private volatile WireProtocol.Writer activeWriter;

    private boolean requestedEnabled = false;
    private boolean headphoneExceptionEnabled = true;
    private boolean externalHeadphonesConnected = false;
    private boolean anyAppPlayingAudio = true;

    private HandlerThread monitorThread;
    private Handler monitorHandler;
    private AudioManager.AudioPlaybackCallback playbackCallback;
    private AudioDeviceCallback deviceCallback;

    private Thread captureThread;
    private AudioRecord audioRecord;
    private Object registeredAudioPolicy;
    private Class<?> audioPolicyClass;

    public AudioCaptureEngine(Context shellContext) {
        this.shellContext = shellContext;
        AudioManager am = null;
        if (shellContext != null) {
            try {
                am = (AudioManager) shellContext.getSystemService(Context.AUDIO_SERVICE);
            } catch (Throwable ignored) {
            }
        }
        this.audioManager = am;
    }

    public void setRouteEventSink(RouteEventSink sink) {
        this.routeSink = sink;
    }

    public void setEnabled(boolean enable, final WireProtocol.Writer writer) {
        JSONObject routeEv;
        synchronized (stateLock) {
            this.requestedEnabled = enable;
            if (writer != null) {
                this.activeWriter = writer;
            }
            if (enable) {
                ensureMonitorsStartedLocked();
            }
            routeEv = updateForwardingStateLocked(true);
            if (!enable) {
                stopMonitorsLocked();
            }
        }
        dispatchRouteEventUnlocked(routeEv);
    }

    public void setHeadphoneExceptionEnabled(boolean enabled) {
        JSONObject routeEv;
        synchronized (stateLock) {
            this.headphoneExceptionEnabled = enabled;
            routeEv = updateForwardingStateLocked(true);
        }
        dispatchRouteEventUnlocked(routeEv);
    }

    public void stop() {
        synchronized (stateLock) {
            requestedEnabled = false;
            updateForwardingStateLocked(false);
            stopMonitorsLocked();
            activeWriter = null;
        }
    }

    private void ensureMonitorsStartedLocked() {
        if (audioManager == null || monitorThread != null) {
            return;
        }
        monitorThread = new HandlerThread("OpenMeld-AudioGate");
        monitorThread.start();
        monitorHandler = new Handler(monitorThread.getLooper());

        // 1. Active Playback Silence Gate
        try {
            playbackCallback = new AudioManager.AudioPlaybackCallback() {
                @Override
                public void onPlaybackConfigChanged(List<AudioPlaybackConfiguration> configs) {
                    boolean active = hasActiveExternalPlayback(configs);
                    synchronized (stateLock) {
                        if (anyAppPlayingAudio != active) {
                            anyAppPlayingAudio = active;
                            stateLock.notifyAll();
                        }
                    }
                }
            };
            audioManager.registerAudioPlaybackCallback(playbackCallback, monitorHandler);
            anyAppPlayingAudio = hasActiveExternalPlayback(audioManager.getActivePlaybackConfigurations());
        } catch (Throwable t) {
            // If playback callback is restricted on an OEM ROM, leave gate open (true)
            anyAppPlayingAudio = true;
        }

        // 2. External Headphone Route Monitor
        try {
            deviceCallback = new AudioDeviceCallback() {
                @Override
                public void onAudioDevicesAdded(AudioDeviceInfo[] addedDevices) {
                    refreshHeadphoneState();
                }

                @Override
                public void onAudioDevicesRemoved(AudioDeviceInfo[] removedDevices) {
                    refreshHeadphoneState();
                }
            };
            audioManager.registerAudioDeviceCallback(deviceCallback, monitorHandler);
            externalHeadphonesConnected = detectExternalHeadphones();
        } catch (Throwable ignored) {
            externalHeadphonesConnected = false;
        }
    }

    private void refreshHeadphoneState() {
        boolean detected = detectExternalHeadphones();
        JSONObject routeEv = null;
        synchronized (stateLock) {
            if (externalHeadphonesConnected != detected) {
                externalHeadphonesConnected = detected;
                routeEv = updateForwardingStateLocked(true);
            }
        }
        dispatchRouteEventUnlocked(routeEv);
    }

    private void stopMonitorsLocked() {
        if (audioManager != null) {
            if (playbackCallback != null) {
                try { audioManager.unregisterAudioPlaybackCallback(playbackCallback); } catch (Throwable ignored) {}
                playbackCallback = null;
            }
            if (deviceCallback != null) {
                try { audioManager.unregisterAudioDeviceCallback(deviceCallback); } catch (Throwable ignored) {}
                deviceCallback = null;
            }
        }
        if (monitorHandler != null) {
            monitorHandler.removeCallbacksAndMessages(null);
            monitorHandler = null;
        }
        if (monitorThread != null) {
            monitorThread.quitSafely();
            monitorThread = null;
        }
    }

    private boolean hasActiveExternalPlayback(List<AudioPlaybackConfiguration> configs) {
        if (configs == null) return true;
        for (AudioPlaybackConfiguration cfg : configs) {
            if (cfg == null) continue;
            try {
                boolean active;
                try {
                    Method isActiveMethod = AudioPlaybackConfiguration.class.getMethod("isActive");
                    active = Boolean.TRUE.equals(isActiveMethod.invoke(cfg));
                } catch (NoSuchMethodException e) {
                    Method getState = AudioPlaybackConfiguration.class.getMethod("getPlayerState");
                    int st = ((Integer) getState.invoke(cfg)).intValue();
                    active = (st == 2); // PLAYER_STATE_STARTED = 2
                }
                if (active) {
                    int clientUid = -1;
                    try {
                        Method getUid = AudioPlaybackConfiguration.class.getMethod("getClientUid");
                        clientUid = ((Integer) getUid.invoke(cfg)).intValue();
                    } catch (Throwable ignored) {
                    }
                    if (clientUid != myUid) {
                        return true;
                    }
                }
            } catch (Throwable ignored) {
                return true;
            }
        }
        return false;
    }

    private boolean detectExternalHeadphones() {
        if (audioManager == null) return false;
        try {
            for (AudioDeviceInfo dev : audioManager.getDevices(AudioManager.GET_DEVICES_OUTPUTS)) {
                int type = dev.getType();
                // Wired, Bluetooth, USB, hearing-aid, and BLE headphone output types
                if (type == AudioDeviceInfo.TYPE_WIRED_HEADSET        // 3
                        || type == AudioDeviceInfo.TYPE_WIRED_HEADPHONES // 4
                        || type == AudioDeviceInfo.TYPE_BLUETOOTH_SCO    // 7
                        || type == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP   // 8
                        || type == AudioDeviceInfo.TYPE_USB_DEVICE       // 11
                        || type == AudioDeviceInfo.TYPE_USB_HEADSET      // 22
                        || type == AudioDeviceInfo.TYPE_HEARING_AID      // 23
                        || type == AudioDeviceInfo.TYPE_BLE_HEADSET      // 26
                        || type == AudioDeviceInfo.TYPE_BLE_SPEAKER) {   // 27
                    return true;
                }
            }
        } catch (Throwable ignored) {
        }
        return false;
    }

    private JSONObject updateForwardingStateLocked(boolean emitRouteEvent) {
        boolean pausedByHeadphone = requestedEnabled && headphoneExceptionEnabled && externalHeadphonesConnected;
        boolean shouldCapture = requestedEnabled && !pausedByHeadphone && activeWriter != null;

        if (shouldCapture && !sessionRunning.get()) {
            startCaptureLocked(activeWriter);
        } else if (!shouldCapture && sessionRunning.get()) {
            stopCaptureLocked();
        }

        if (emitRouteEvent) {
            try {
                JSONObject ev = new JSONObject();
                ev.put("type", "audio_route_changed");
                ev.put("external_headphones", externalHeadphonesConnected);
                ev.put("forwarding_paused", pausedByHeadphone);
                return ev;
            } catch (Exception ignored) {
            }
        }
        return null;
    }

    private void dispatchRouteEventUnlocked(JSONObject ev) {
        if (ev == null) return;
        RouteEventSink sink = this.routeSink;
        if (sink != null) {
            try {
                sink.onAudioRouteJson(ev);
            } catch (Exception ignored) {
            }
        }
    }

    private void startCaptureLocked(final WireProtocol.Writer writer) {
        clampSafeMediaVolume();
        try {
            AudioFormat format = new AudioFormat.Builder()
                    .setSampleRate(SAMPLE_RATE)
                    .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .build();
            int minBuf = AudioRecord.getMinBufferSize(
                    SAMPLE_RATE, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT);
            int bufSize = Math.max(minBuf * 2, FRAME_BYTES * 4);

            audioRecord = openAudioRecordThreeTier(format, bufSize);
            if (audioRecord == null || audioRecord.getState() != AudioRecord.STATE_INITIALIZED) {
                releaseAudioRecordLocked();
                return;
            }
            audioRecord.startRecording();
            sessionRunning.set(true);

            final AudioRecord activeRec = audioRecord;
            captureThread = new Thread(() -> {
                byte[] pcm = new byte[FRAME_BYTES];
                boolean recordingPaused = false;
                while (sessionRunning.get()) {
                    boolean shouldRead;
                    synchronized (stateLock) {
                        while (sessionRunning.get() && !anyAppPlayingAudio) {
                            if (!recordingPaused) {
                                recordingPaused = true;
                                try { activeRec.stop(); } catch (Throwable ignored) {}
                            }
                            try {
                                stateLock.wait(1000L);
                            } catch (InterruptedException ie) {
                                Thread.currentThread().interrupt();
                                return;
                            }
                        }
                        shouldRead = sessionRunning.get();
                    }
                    if (!shouldRead) break;
                    if (recordingPaused) {
                        recordingPaused = false;
                        try { activeRec.startRecording(); } catch (Throwable ignored) {}
                    }
                    try {
                        int read = activeRec.read(pcm, 0, pcm.length);
                        if (read > 0) {
                            long ptsUs = System.nanoTime() / 1000L;
                            writer.sendAudioFrame(SAMPLE_RATE, CHANNELS, ptsUs, pcm, read);
                        }
                    } catch (Throwable e) {
                        break;
                    }
                }
            }, "OpenMeld-AudioCap");
            captureThread.setDaemon(true);
            captureThread.start();
        } catch (Throwable t) {
            releaseAudioRecordLocked();
        }
    }

    /**
     * 3-Tier Internal Audio Capture Ladder:
     * Tier 1: Dynamic `AudioPolicy` (`ROUTE_FLAG_LOOP_BACK = 2`)
     * Tier 2: `AudioRecord.Builder` with `ShellAttributionContext` and `REMOTE_SUBMIX (8)`
     * Tier 3: Legacy `new AudioRecord(REMOTE_SUBMIX, ...)`
     */
    private AudioRecord openAudioRecordThreeTier(AudioFormat format, int bufSize) {
        // Tier 1: Dynamic AudioPolicy Loopback
        if (shellContext != null) {
            try {
                Class<?> ruleCls = Class.forName("android.media.audiopolicy.AudioMixingRule");
                Class<?> ruleBuilderCls = Class.forName("android.media.audiopolicy.AudioMixingRule$Builder");
                Class<?> mixCls = Class.forName("android.media.audiopolicy.AudioMix");
                Class<?> mixBuilderCls = Class.forName("android.media.audiopolicy.AudioMix$Builder");
                Class<?> policyCls = Class.forName("android.media.audiopolicy.AudioPolicy");
                Class<?> policyBuilderCls = Class.forName("android.media.audiopolicy.AudioPolicy$Builder");

                Object ruleBuilder = ruleBuilderCls.getConstructor().newInstance();
                try {
                    Method allowVoice = ruleBuilderCls.getDeclaredMethod("setVoiceCommunicationCaptureAllowed", boolean.class);
                    allowVoice.setAccessible(true);
                    allowVoice.invoke(ruleBuilder, Boolean.TRUE);
                } catch (Throwable ignored) {
                }
                try {
                    ruleBuilderCls.getMethod("setTargetMixRole", int.class).invoke(ruleBuilder, 0);
                } catch (Throwable ignored) {
                }
                Method addMixRule = ruleBuilderCls.getMethod("addMixRule", int.class, Object.class);
                for (int usage : CAPTURE_USAGES) {
                    // RULE_MATCH_ATTRIBUTE_USAGE = 1
                    addMixRule.invoke(ruleBuilder, 1, new AudioAttributes.Builder().setUsage(usage).build());
                }
                try {
                    // RULE_MATCH_UID = 4 -> excludeMixRule(4, myUid)
                    ruleBuilderCls.getMethod("excludeMixRule", int.class, Object.class)
                            .invoke(ruleBuilder, 4, Integer.valueOf(myUid));
                } catch (Throwable ignored) {
                }
                Object rule = ruleBuilderCls.getMethod("build").invoke(ruleBuilder);

                Object mixBuilder = mixBuilderCls.getConstructor(ruleCls).newInstance(rule);
                mixBuilderCls.getMethod("setFormat", AudioFormat.class).invoke(mixBuilder, format);
                mixBuilderCls.getMethod("setRouteFlags", int.class).invoke(mixBuilder, 2); // ROUTE_FLAG_LOOP_BACK = 2
                Object mix = mixBuilderCls.getMethod("build").invoke(mixBuilder);

                Object policyBuilder = policyBuilderCls.getConstructor(Context.class).newInstance(shellContext);
                policyBuilderCls.getMethod("addMix", mixCls).invoke(policyBuilder, mix);
                Object policy = policyBuilderCls.getMethod("build").invoke(policyBuilder);

                Method regStatic = AudioManager.class.getDeclaredMethod("registerAudioPolicyStatic", policyCls);
                regStatic.setAccessible(true);
                int rc = ((Integer) regStatic.invoke(null, policy)).intValue();
                if (rc == 0) {
                    AudioRecord sink = (AudioRecord) policyCls.getMethod("createAudioRecordSink", mixCls)
                            .invoke(policy, mix);
                    if (sink != null && sink.getState() == AudioRecord.STATE_INITIALIZED) {
                        this.registeredAudioPolicy = policy;
                        this.audioPolicyClass = policyCls;
                        return sink;
                    }
                    unregisterPolicyQuietly(policyCls, policy);
                }
            } catch (Throwable ignored) {
            }
        }

        // Tier 2: AudioRecord.Builder with ShellAttributionContext
        if (shellContext != null) {
            try {
                AudioRecord.Builder b = new AudioRecord.Builder()
                        .setAudioSource(MediaRecorder.AudioSource.REMOTE_SUBMIX)
                        .setAudioFormat(format)
                        .setBufferSizeInBytes(bufSize);
                try {
                    AudioRecord.Builder.class.getMethod("setContext", Context.class).invoke(b, shellContext);
                } catch (Throwable ignored) {
                }
                AudioRecord rec = b.build();
                if (rec != null && rec.getState() == AudioRecord.STATE_INITIALIZED) {
                    return rec;
                }
                if (rec != null) rec.release();
            } catch (Throwable ignored) {
            }
        }

        // Tier 3: Direct AudioRecord(REMOTE_SUBMIX)
        try {
            return new AudioRecord(
                    MediaRecorder.AudioSource.REMOTE_SUBMIX,
                    SAMPLE_RATE,
                    AudioFormat.CHANNEL_IN_STEREO,
                    AudioFormat.ENCODING_PCM_16BIT,
                    bufSize);
        } catch (Throwable ignored) {
            return null;
        }
    }

    private void stopCaptureLocked() {
        sessionRunning.set(false);
        stateLock.notifyAll();
        if (captureThread != null) {
            captureThread.interrupt();
            captureThread = null;
        }
        releaseAudioRecordLocked();
    }

    private void releaseAudioRecordLocked() {
        if (audioRecord != null) {
            try { audioRecord.stop(); } catch (Throwable ignored) {}
            try { audioRecord.release(); } catch (Throwable ignored) {}
            audioRecord = null;
        }
        if (registeredAudioPolicy != null && audioPolicyClass != null) {
            unregisterPolicyQuietly(audioPolicyClass, registeredAudioPolicy);
            registeredAudioPolicy = null;
            audioPolicyClass = null;
        }
    }

    /**
     * Mandatory OpenMeld Audio Safety Rule:
     * Keep Android `STREAM_MUSIC` (3) and `STREAM_VOICE_CALL` (0) clamped `<= 1/15` of max volume.
     */
    private void clampSafeMediaVolume() {
        if (audioManager == null) return;
        int[] streams = new int[]{AudioManager.STREAM_MUSIC, AudioManager.STREAM_VOICE_CALL};
        for (int stream : streams) {
            try {
                int max = audioManager.getStreamMaxVolume(stream);
                int safeCap = Math.max(1, max / 15);
                int cur = audioManager.getStreamVolume(stream);
                if (cur > safeCap) {
                    audioManager.setStreamVolume(stream, safeCap, 0);
                }
            } catch (Throwable ignored) {
            }
        }
    }

    private static void unregisterPolicyQuietly(Class<?> policyCls, Object policy) {
        try {
            Method unreg = AudioManager.class.getDeclaredMethod("unregisterAudioPolicyAsyncStatic", policyCls);
            unreg.setAccessible(true);
            unreg.invoke(null, policy);
        } catch (Throwable ignored) {
            try {
                Method unregSync = AudioManager.class.getDeclaredMethod("unregisterAudioPolicyStatic", policyCls);
                unregSync.setAccessible(true);
                unregSync.invoke(null, policy);
            } catch (Throwable ignored2) {
            }
        }
    }
}
