package org.openmeld.server;

import android.content.Context;
import android.media.AudioAttributes;
import android.media.AudioDeviceInfo;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioRecord;
import android.media.AudioTrack;
import android.os.Build;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.IBinder;
import android.os.ParcelFileDescriptor;
import android.telecom.TelecomManager;
import android.telephony.PhoneStateListener;
import android.telephony.TelephonyManager;

import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.lang.reflect.Field;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.nio.charset.StandardCharsets;
import java.util.List;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.TimeUnit;

/**
 * Zero-Bluetooth UID 2000 PSTN Call State & Two-Way 16 kHz Mono PCM16 Voice Engine:
 * - Bootstraps Mainline Telephony (`ActivityThread.initializeMainlineModules()`) inside `app_process`.
 * - Observes precise 5-phase call state (`idle`, `ringing`, `dialing`, `active`, `holding` + `ended`).
 * - Extracts 16 kHz Mono PCM16 cellular downlink via `AudioManager.getCallDownlinkExtractionAudioRecord`
 *   (falling back to `AudioRecord.Builder.setCallRedirectionMode(1)`) -> `FrameType 0x0A` (`direction = 0`).
 * - Injects incoming `FrameType 0x0A` (`direction = 1`) 16 kHz Mono PCM16 desktop mic audio into cellular TX
 *   via `AudioTrack.Builder.setCallRedirectionMode(1)` routed to `AudioDeviceInfo.TYPE_TELEPHONY (18)`
 *   under `AudioManager.MODE_CALL_REDIRECT (5)` (or Samsung `kalama` `l_voice_tx_control_mode=1`).
 * - Strictly enforces OpenMeld's mandatory audio safety rule (never raises Android volume above 1/15).
 */
@SuppressWarnings("deprecation")
public final class PstnCallEngine {
    public static final int CALL_SAMPLE_RATE = 16000;
    public static final int CALL_FRAME_BYTES = 640; // 20ms @ 16kHz Mono PCM16LE
    private static final int MODE_CALL_REDIRECT_FALLBACK = 5;
    private static final int CALL_REDIRECT_PSTN = 1;
    private static final boolean IS_SAMSUNG_KALAMA =
            "samsung".equalsIgnoreCase(Build.MANUFACTURER) && "kalama".equals(Build.BOARD);

    public interface EventCallback {
        void onCallStateJson(JSONObject msg);
        void onDownlinkPcm16(long ptsUs, byte[] pcm640, int byteLen);
    }

    private final Context shellContext;
    private final EventCallback callback;
    private TelephonyManager telephonyManager;
    private TelecomManager telecomManager;
    private AudioManager audioManager;
    private Method isInterceptableMethod;
    private Method getDownlinkRecordMethod;
    private int modeCallRedirect = MODE_CALL_REDIRECT_FALLBACK;

    private HandlerThread callThread;
    private Handler callHandler;
    private PhoneStateListener phoneStateListener;
    private AudioManager.OnModeChangedListener modeChangedListener;

    private volatile boolean wantAudioOnHost = false;
    private volatile boolean audioUnsupportedOrDenied = false;
    private volatile boolean handsetTakeoverActive = false;
    private volatile String currentState = "idle";
    private volatile boolean currentHolding = false;
    private volatile String currentNumber = "";

    private AudioRecord downlinkRecord;
    private AudioTrack uplinkTrack;
    private Thread downlinkThread;
    private Thread uplinkThread;
    private volatile ArrayBlockingQueue<byte[]> uplinkQueue;

    public PstnCallEngine(Context shellContext, EventCallback callback) {
        this.shellContext = shellContext;
        this.callback = callback;
        initServices();
    }

    private void initServices() {
        if (shellContext == null) return;
        // Bootstrap Mainline TelephonyFrameworkInitializer inside UID 2000 app_process
        try {
            Class<?> tfi = Class.forName("android.telephony.TelephonyFrameworkInitializer");
            Method getTsm = tfi.getDeclaredMethod("getTelephonyServiceManager");
            getTsm.setAccessible(true);
            if (getTsm.invoke(null) == null) {
                Class<?> atCls = Class.forName("android.app.ActivityThread");
                Method initMainline = atCls.getDeclaredMethod("initializeMainlineModules");
                initMainline.setAccessible(true);
                initMainline.invoke(null);
            }
        } catch (Throwable ignored) {
        }

        try {
            telephonyManager = (TelephonyManager) shellContext.getSystemService(Context.TELEPHONY_SERVICE);
        } catch (Throwable ignored) {
        }
        try {
            telecomManager = (TelecomManager) shellContext.getSystemService(Context.TELECOM_SERVICE);
        } catch (Throwable ignored) {
        }
        try {
            audioManager = (AudioManager) shellContext.getSystemService(Context.AUDIO_SERVICE);
            if (audioManager != null) {
                try {
                    Field appCtxField = AudioManager.class.getDeclaredField("mApplicationContext");
                    appCtxField.setAccessible(true);
                    appCtxField.set(audioManager, shellContext);
                } catch (Throwable ignored) {
                }
                try {
                    isInterceptableMethod = AudioManager.class.getMethod("isPstnCallAudioInterceptable");
                } catch (NoSuchMethodException ignored) {
                }
                try {
                    getDownlinkRecordMethod = AudioManager.class.getMethod(
                            "getCallDownlinkExtractionAudioRecord", AudioFormat.class);
                } catch (NoSuchMethodException ignored) {
                }
                try {
                    modeCallRedirect = AudioManager.class.getField("MODE_CALL_REDIRECT").getInt(null);
                } catch (Throwable ignored) {
                    modeCallRedirect = MODE_CALL_REDIRECT_FALLBACK;
                }
            }
        } catch (Throwable ignored) {
        }
    }

    public boolean isPstnCallAudioSupported() {
        if (audioUnsupportedOrDenied || audioManager == null || isInterceptableMethod == null) {
            return false;
        }
        try {
            Object res = isInterceptableMethod.invoke(audioManager);
            return Boolean.TRUE.equals(res);
        } catch (Throwable ignored) {
            return false;
        }
    }

    public void start() {
        if (telephonyManager == null || audioManager == null || callThread != null) {
            return;
        }
        callThread = new HandlerThread("OpenMeld-PstnCall");
        callThread.start();
        callHandler = new Handler(callThread.getLooper());
        callHandler.post(() -> {
            if (IS_SAMSUNG_KALAMA) {
                try {
                    audioManager.setParameters("l_voice_tx_control_mode=0");
                } catch (Throwable ignored) {
                }
            }
            try {
                // Construct PhoneStateListener on callThread's Looper (100% public API in android-34/android.jar)
                phoneStateListener = new PhoneStateListener() {
                    @Override
                    public void onCallStateChanged(int state, String phoneNumber) {
                        if (phoneNumber != null && !phoneNumber.isEmpty()) {
                            currentNumber = phoneNumber;
                        }
                        evaluatePreciseCallState(state);
                    }
                };
                // Try LISTEN_CALL_STATE | LISTEN_PRECISE_CALL_STATE (32 | 2048 = 2080), fallback LISTEN_CALL_STATE (32)
                try {
                    telephonyManager.listen(phoneStateListener, 32 | 2048);
                } catch (Throwable t) {
                    telephonyManager.listen(phoneStateListener, PhoneStateListener.LISTEN_CALL_STATE);
                }
            } catch (Throwable t) {
                System.err.println("[OpenMeld] TelephonyManager.listen notice: " + t);
            }

            if (Build.VERSION.SDK_INT >= 31) {
                try {
                    modeChangedListener = mode -> {
                        evaluatePreciseCallState(safeGetCallState());
                        syncCallAudioBridge();
                        emitCallStateChanged();
                    };
                    audioManager.addOnModeChangedListener(cmd -> callHandler.post(cmd), modeChangedListener);
                } catch (Throwable ignored) {
                }
            }
        });
    }

    public void stop() {
        if (callHandler == null) return;
        callHandler.post(() -> {
            if (telephonyManager != null && phoneStateListener != null) {
                try { telephonyManager.listen(phoneStateListener, PhoneStateListener.LISTEN_NONE); } catch (Throwable ignored) {}
                phoneStateListener = null;
            }
            if (audioManager != null && modeChangedListener != null && Build.VERSION.SDK_INT >= 31) {
                try { audioManager.removeOnModeChangedListener(modeChangedListener); } catch (Throwable ignored) {}
                modeChangedListener = null;
            }
            wantAudioOnHost = false;
            stopCallAudioBridgeInternal();
            if (callThread != null) {
                callThread.quitSafely();
                callThread = null;
                callHandler = null;
            }
        });
    }

    public void setCallAudioOnHost(final boolean enabled) {
        if (callHandler == null) {
            wantAudioOnHost = enabled;
            return;
        }
        callHandler.post(() -> {
            wantAudioOnHost = enabled;
            syncCallAudioBridge();
            emitCallStateChanged();
        });
    }

    public void enqueueUplinkPcm(byte[] payload, int offset, int length) {
        ArrayBlockingQueue<byte[]> q = uplinkQueue;
        if (q == null || length <= 0) return;
        byte[] copy = new byte[length];
        System.arraycopy(payload, offset, copy, 0, length);
        if (!q.offer(copy)) {
            q.poll(); // drop oldest 20ms frame to prevent uplink latency buildup
            q.offer(copy);
        }
    }

    public boolean answerCall() {
        if (telecomManager == null) return false;
        try {
            telecomManager.acceptRingingCall();
            return true;
        } catch (Throwable ignored) {
            return false;
        }
    }

    public boolean endCall() {
        if (telecomManager == null) return false;
        try {
            return telecomManager.endCall();
        } catch (Throwable ignored) {
            return false;
        }
    }

    public void setMicrophoneMute(boolean mute) {
        if (audioManager != null) {
            try {
                audioManager.setMicrophoneMute(mute);
                emitCallStateChanged();
            } catch (Throwable ignored) {
            }
        }
    }

    public void setSpeakerphone(boolean speaker) {
        if (audioManager != null && Build.VERSION.SDK_INT >= 31) {
            try {
                int targetType = speaker ? AudioDeviceInfo.TYPE_BUILTIN_SPEAKER : AudioDeviceInfo.TYPE_BUILTIN_EARPIECE;
                List<AudioDeviceInfo> devs = audioManager.getAvailableCommunicationDevices();
                for (AudioDeviceInfo d : devs) {
                    if (d.getType() == targetType) {
                        audioManager.setCommunicationDevice(d);
                        break;
                    }
                }
                clampSafeVoiceVolume();
                emitCallStateChanged();
            } catch (Throwable ignored) {
            }
        }
    }

    /**
     * Mandatory OpenMeld Audio Safety Rule:
     * If stream volume is ever inspected/adjusted during call routing, clamp strictly to <= 1/15 of max.
     */
    private void clampSafeVoiceVolume() {
        if (audioManager == null) return;
        try {
            int max = audioManager.getStreamMaxVolume(AudioManager.STREAM_VOICE_CALL);
            int safeCap = Math.max(1, max / 15);
            int cur = audioManager.getStreamVolume(AudioManager.STREAM_VOICE_CALL);
            if (cur > safeCap) {
                audioManager.setStreamVolume(AudioManager.STREAM_VOICE_CALL, safeCap, 0);
            }
        } catch (Throwable ignored) {
        }
    }

    private int safeGetCallState() {
        if (telephonyManager == null) return TelephonyManager.CALL_STATE_IDLE;
        try {
            return telephonyManager.getCallState();
        } catch (Throwable ignored) {
            return TelephonyManager.CALL_STATE_IDLE;
        }
    }

    private void evaluatePreciseCallState(int basicState) {
        String nextState = currentState;
        boolean nextHolding = false;

        int[] precise = queryPreciseRegistryStatesInProcess();
        if (precise != null) {
            int ring = precise[0];
            int fg = precise[1];
            int bg = precise[2];
            // PreciseCallState phase mapping:
            // INCOMING=5, WAITING=6, INCOMING_SETUP=9; DIALING=3, ALERTING=4; ACTIVE=1; HOLDING=2
            if (ring == 5 || ring == 6 || ring == 9) {
                nextState = "ringing";
            } else if (fg == 3 || fg == 4) {
                nextState = "dialing";
            } else if (fg == 1) {
                nextState = "active";
                nextHolding = (bg == 2);
            } else if (fg == 2 || bg == 2) {
                // Keep CallState enum wire-compatible ("active") with holding=true!
                nextState = "active";
                nextHolding = true;
            } else {
                nextState = ("idle".equals(currentState) || "ended".equals(currentState)) ? "idle" : "ended";
            }
        } else {
            if (basicState == TelephonyManager.CALL_STATE_RINGING) {
                nextState = "ringing";
            } else if (basicState == TelephonyManager.CALL_STATE_OFFHOOK) {
                nextState = "active";
            } else {
                nextState = ("idle".equals(currentState) || "ended".equals(currentState)) ? "idle" : "ended";
            }
        }

        if ("idle".equals(nextState) || "ended".equals(nextState)) {
            currentNumber = "";
            wantAudioOnHost = false;
        }

        boolean changed = !nextState.equals(currentState) || (nextHolding != currentHolding);
        currentState = nextState;
        currentHolding = nextHolding;
        syncCallAudioBridge();
        if (changed) {
            emitCallStateChanged();
            // After emitting "ended", settle back to "idle" cleanly
            if ("ended".equals(nextState) && callHandler != null) {
                callHandler.postDelayed(() -> {
                    if ("ended".equals(currentState)) {
                        currentState = "idle";
                    }
                }, 800L);
            }
        }
    }

    /**
     * Fast in-process `telephony.registry` pipe dump reading `[mRingingCallState, mForegroundCallState, mBackgroundCallState]`
     * without compile-time dependency on `@SystemApi` `android.telephony.PreciseCallState`.
     */
    private static int[] queryPreciseRegistryStatesInProcess() {
        try {
            Class<?> smCls = Class.forName("android.os.ServiceManager");
            final IBinder regBinder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "telephony.registry");
            if (regBinder == null) return null;

            ParcelFileDescriptor[] pipe = ParcelFileDescriptor.createPipe();
            final ParcelFileDescriptor readSide = pipe[0];
            final ParcelFileDescriptor writeSide = pipe[1];
            Thread t = new Thread(() -> {
                try {
                    regBinder.dump(writeSide.getFileDescriptor(), new String[0]);
                } catch (Throwable ignored) {
                } finally {
                    try { writeSide.close(); } catch (Throwable ignored) {}
                }
            }, "OpenMeld-TelRegDump");
            t.setDaemon(true);
            t.start();

            int ring = -1, fg = -1, bg = -1;
            try (BufferedReader br = new BufferedReader(
                    new InputStreamReader(new ParcelFileDescriptor.AutoCloseInputStream(readSide), StandardCharsets.UTF_8))) {
                String line;
                while ((line = br.readLine()) != null) {
                    int rIdx = line.indexOf("mRingingCallState=");
                    if (rIdx >= 0) ring = parseIntAt(line, rIdx + 18);
                    int fIdx = line.indexOf("mForegroundCallState=");
                    if (fIdx >= 0) fg = parseIntAt(line, fIdx + 21);
                    int bIdx = line.indexOf("mBackgroundCallState=");
                    if (bIdx >= 0) bg = parseIntAt(line, bIdx + 21);
                    if (ring >= 0 && fg >= 0 && bg >= 0) {
                        break;
                    }
                }
            }
            if (ring >= 0 && fg >= 0 && bg >= 0) {
                return new int[]{ring, fg, bg};
            }
        } catch (Throwable ignored) {
        }
        return null;
    }

    private static int parseIntAt(String s, int idx) {
        int end = idx;
        while (end < s.length() && (Character.isDigit(s.charAt(end)) || (end == idx && s.charAt(end) == '-'))) {
            end++;
        }
        if (end == idx) return -1;
        try {
            return Integer.parseInt(s.substring(idx, end));
        } catch (NumberFormatException e) {
            return -1;
        }
    }

    private Object configureCallRedirectionBuilder(Object builder, AudioFormat format) throws Exception {
        Class<?> cls = builder.getClass();
        cls.getMethod("setContext", Context.class).invoke(builder, shellContext);
        cls.getMethod("setAudioFormat", AudioFormat.class).invoke(builder, format);
        cls.getMethod("setCallRedirectionMode", int.class).invoke(builder, CALL_REDIRECT_PSTN);
        return cls.getMethod("build").invoke(builder);
    }

    private void syncCallAudioBridge() {
        if (audioManager == null) return;
        int mode = audioManager.getMode();
        boolean inCallAudioMode = (mode == AudioManager.MODE_IN_CALL || mode == modeCallRedirect);
        if (!wantAudioOnHost || audioUnsupportedOrDenied || !inCallAudioMode) {
            stopCallAudioBridgeInternal();
            return;
        }
        if (downlinkRecord != null) {
            return;
        }

        AudioRecord dlRec = null;
        AudioTrack ulTrk = null;
        try {
            AudioFormat dlFmt = new AudioFormat.Builder()
                    .setSampleRate(CALL_SAMPLE_RATE)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .setChannelMask(AudioFormat.CHANNEL_IN_MONO)
                    .build();
            if (getDownlinkRecordMethod != null) {
                try {
                    dlRec = (AudioRecord) getDownlinkRecordMethod.invoke(audioManager, dlFmt);
                } catch (InvocationTargetException ite) {
                    if (ite.getCause() instanceof NullPointerException) {
                        dlRec = (AudioRecord) configureCallRedirectionBuilder(new AudioRecord.Builder(), dlFmt);
                    } else {
                        throw ite;
                    }
                }
            } else {
                dlRec = (AudioRecord) configureCallRedirectionBuilder(new AudioRecord.Builder(), dlFmt);
            }

            AudioFormat ulFmt = new AudioFormat.Builder()
                    .setSampleRate(CALL_SAMPLE_RATE)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .setChannelMask(AudioFormat.CHANNEL_OUT_MONO)
                    .build();
            AudioAttributes ulAttr = new AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_VOICE_COMMUNICATION)
                    .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH)
                    .build();
            ulTrk = (AudioTrack) configureCallRedirectionBuilder(
                    new AudioTrack.Builder().setAudioAttributes(ulAttr), ulFmt);

            AudioDeviceInfo telephonyOut = null;
            for (AudioDeviceInfo dev : audioManager.getDevices(AudioManager.GET_DEVICES_OUTPUTS)) {
                if (dev.getType() == AudioDeviceInfo.TYPE_TELEPHONY) { // 18
                    telephonyOut = dev;
                    break;
                }
            }
            if (telephonyOut == null || !ulTrk.setPreferredDevice(telephonyOut)) {
                throw new IllegalStateException("TYPE_TELEPHONY (18) uplink output device unavailable");
            }

            clampSafeVoiceVolume();
            dlRec.startRecording();
            if (dlRec.getRecordingState() != AudioRecord.RECORDSTATE_RECORDING) {
                throw new IllegalStateException("PSTN downlink AudioRecord did not enter RECORDSTATE_RECORDING");
            }
            ulTrk.play();

            final AudioRecord activeRec = dlRec;
            final AudioTrack activeTrk = ulTrk;
            final ArrayBlockingQueue<byte[]> queue = new ArrayBlockingQueue<>(16);
            this.downlinkRecord = activeRec;
            this.uplinkTrack = activeTrk;
            this.uplinkQueue = queue;

            downlinkThread = new Thread(() -> {
                byte[] buf = new byte[CALL_FRAME_BYTES];
                long startNs = System.nanoTime();
                try {
                    while (downlinkRecord == activeRec) {
                        int read = activeRec.read(buf, 0, CALL_FRAME_BYTES, AudioRecord.READ_BLOCKING);
                        if (read > 0) {
                            long ptsUs = (System.nanoTime() - startNs) / 1000L;
                            if (callback != null) {
                                callback.onDownlinkPcm16(ptsUs, buf, read);
                            }
                        } else if (read < 0) {
                            break;
                        }
                    }
                } catch (Throwable ignored) {
                }
            }, "OpenMeld-CallDownlink");
            downlinkThread.setDaemon(true);
            downlinkThread.start();

            uplinkThread = new Thread(() -> {
                try {
                    while (uplinkTrack == activeTrk && !Thread.currentThread().isInterrupted()) {
                        byte[] pcm = queue.poll(250, TimeUnit.MILLISECONDS);
                        if (pcm != null && pcm.length > 0) {
                            activeTrk.write(pcm, 0, pcm.length, AudioTrack.WRITE_BLOCKING);
                        }
                    }
                } catch (InterruptedException ignored) {
                    Thread.currentThread().interrupt();
                } catch (Throwable ignored) {
                }
            }, "OpenMeld-CallUplink");
            uplinkThread.setDaemon(true);
            uplinkThread.start();

            if (!handsetTakeoverActive) {
                try {
                    if (IS_SAMSUNG_KALAMA) {
                        audioManager.setParameters("l_voice_tx_control_mode=1");
                    } else {
                        audioManager.setMode(modeCallRedirect);
                    }
                    handsetTakeoverActive = true;
                } catch (Throwable t) {
                    System.err.println("[OpenMeld] Call handset takeover notice: " + t);
                }
            }
            System.err.println("[OpenMeld] Two-way 16kHz PSTN call audio bridge started");
        } catch (Throwable t) {
            if (dlRec != null) {
                try { dlRec.stop(); } catch (Throwable ignored) {}
                try { dlRec.release(); } catch (Throwable ignored) {}
            }
            if (ulTrk != null) {
                try { ulTrk.stop(); } catch (Throwable ignored) {}
                try { ulTrk.release(); } catch (Throwable ignored) {}
            }
            Throwable cause = (t instanceof InvocationTargetException && t.getCause() != null) ? t.getCause() : t;
            if (cause instanceof SecurityException || cause instanceof UnsupportedOperationException) {
                audioUnsupportedOrDenied = true;
                wantAudioOnHost = false;
            } else if (!(cause instanceof IllegalStateException)) {
                wantAudioOnHost = false;
            }
            System.err.println("[OpenMeld] PSTN call audio bridge unavailable: " + cause);
        }
    }

    private void stopCallAudioBridgeInternal() {
        if (handsetTakeoverActive && audioManager != null) {
            handsetTakeoverActive = false;
            try {
                if (IS_SAMSUNG_KALAMA) {
                    audioManager.setParameters("l_voice_tx_control_mode=0");
                } else {
                    audioManager.setMode(AudioManager.MODE_NORMAL);
                }
            } catch (Throwable ignored) {
            }
        }
        AudioRecord rec = downlinkRecord;
        AudioTrack trk = uplinkTrack;
        downlinkRecord = null;
        uplinkTrack = null;
        uplinkQueue = null;
        if (uplinkThread != null) {
            uplinkThread.interrupt();
        }
        if (rec != null) {
            try { rec.stop(); } catch (Throwable ignored) {}
            try { rec.release(); } catch (Throwable ignored) {}
        }
        if (trk != null) {
            try { trk.stop(); } catch (Throwable ignored) {}
            try { trk.release(); } catch (Throwable ignored) {}
        }
        downlinkThread = null;
        uplinkThread = null;
    }

    public void emitCallStateChanged() {
        if (callback == null) return;
        try {
            boolean muted = audioManager != null && audioManager.isMicrophoneMute();
            boolean onHost = (downlinkRecord != null);
            boolean speaker = false;
            String route = onHost ? "host" : "phone";
            if (!onHost && audioManager != null && Build.VERSION.SDK_INT >= 31) {
                AudioDeviceInfo comm = audioManager.getCommunicationDevice();
                if (comm != null) {
                    int t = comm.getType();
                    if (t == AudioDeviceInfo.TYPE_BLUETOOTH_SCO || t == AudioDeviceInfo.TYPE_BLE_HEADSET) {
                        route = "bluetooth";
                    } else if (t == AudioDeviceInfo.TYPE_BUILTIN_SPEAKER) {
                        route = "speaker";
                        speaker = true;
                    }
                }
            }

            JSONObject ev = new JSONObject();
            ev.put("type", "call_state_changed");
            ev.put("state", currentState);
            ev.put("phone_number", currentNumber != null ? currentNumber : "");
            ev.put("is_muted", muted);
            ev.put("is_speaker", speaker);
            ev.put("audio_route", route);
            ev.put("is_audio_on_host", onHost);
            ev.put("is_audio_supported", isPstnCallAudioSupported());
            ev.put("holding", currentHolding);
            callback.onCallStateJson(ev);
        } catch (Throwable ignored) {
        }
    }
}
