package org.openmeld.helper;

import android.Manifest;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.database.Cursor;
import android.media.AudioDeviceInfo;
import android.media.AudioManager;
import android.net.Uri;
import android.os.Build;
import android.provider.CallLog;
import android.provider.ContactsContract;
import android.telecom.TelecomManager;
import android.telephony.TelephonyCallback;
import android.telephony.TelephonyManager;

import org.json.JSONObject;

import java.util.List;
import java.util.concurrent.Executor;
import java.util.concurrent.Executors;

/**
 * Full Phone Call controller: monitors call ringing / dialing / active / ended transitions,
 * resolves incoming caller number & contact name, answers/declines/dials calls, toggles microphone
 * mute, and switches call voice routing between Phone Earpiece/Speaker and Desktop Bluetooth HFP!
 */
public final class MeldCallController {
    private final Context context;
    private final TelephonyManager telephonyManager;
    private final TelecomManager telecomManager;
    private final AudioManager audioManager;
    private final Executor callExec = Executors.newSingleThreadExecutor();
    private CallCallback callback;
    private String currentNumber = "";
    private String currentState = "idle";

    private final class CallCallback extends TelephonyCallback implements TelephonyCallback.CallStateListener {
        @Override
        public void onCallStateChanged(int state) {
            handleStateTransition(state);
        }
    }

    public MeldCallController(Context context) {
        this.context = context;
        this.telephonyManager = (TelephonyManager) context.getSystemService(Context.TELEPHONY_SERVICE);
        this.telecomManager = (TelecomManager) context.getSystemService(Context.TELECOM_SERVICE);
        this.audioManager = (AudioManager) context.getSystemService(Context.AUDIO_SERVICE);
    }

    public void start() {
        if (telephonyManager == null) return;
        if (context.checkSelfPermission(Manifest.permission.READ_PHONE_STATE) != PackageManager.PERMISSION_GRANTED) {
            return;
        }
        try {
            callback = new CallCallback();
            telephonyManager.registerTelephonyCallback(callExec, callback);
        } catch (Throwable ignored) {
        }
    }

    public void stop() {
        if (telephonyManager != null && callback != null) {
            try {
                telephonyManager.unregisterTelephonyCallback(callback);
            } catch (Throwable ignored) {
            }
            callback = null;
        }
    }

    private void handleStateTransition(int state) {
        String mapped;
        if (state == TelephonyManager.CALL_STATE_RINGING) {
            mapped = "ringing";
            String latest = queryLatestCallNumber();
            if (!latest.isEmpty()) currentNumber = latest;
        } else if (state == TelephonyManager.CALL_STATE_OFFHOOK) {
            mapped = "ringing".equals(currentState) ? "active" : "active";
        } else {
            mapped = "idle".equals(currentState) ? "idle" : "ended";
            if ("ended".equals(mapped)) {
                currentNumber = "";
            }
        }
        currentState = mapped;
        broadcastCallState();
    }

    public void handleCommand(JSONObject msg) {
        String action = msg.optString("action", "");
        String arg = (msg.isNull("argument") ? "" : msg.optString("argument", ""));
        if ("null".equals(arg)) arg = "";
        try {
            switch (action) {
                case "answer":
                    if (telecomManager != null && context.checkSelfPermission(Manifest.permission.ANSWER_PHONE_CALLS) == PackageManager.PERMISSION_GRANTED) {
                        telecomManager.acceptRingingCall();
                    }
                    break;
                case "decline":
                case "hangup":
                    if (telecomManager != null && context.checkSelfPermission(Manifest.permission.ANSWER_PHONE_CALLS) == PackageManager.PERMISSION_GRANTED) {
                        telecomManager.endCall();
                    }
                    break;
                case "dial":
                    if (!arg.isEmpty()) {
                        currentNumber = arg;
                        currentState = "dialing";
                        if (context.checkSelfPermission(Manifest.permission.CALL_PHONE) == PackageManager.PERMISSION_GRANTED) {
                            Intent dial = new Intent(Intent.ACTION_CALL, Uri.parse("tel:" + Uri.encode(arg)));
                            dial.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                            context.startActivity(dial);
                        }
                    }
                    break;
                case "set_mute":
                    if (audioManager != null) {
                        boolean mute = "true".equalsIgnoreCase(arg) || "1".equals(arg);
                        audioManager.setMicrophoneMute(mute);
                    }
                    break;
                case "set_speaker":
                    if (audioManager != null) {
                        boolean spk = "true".equalsIgnoreCase(arg) || "1".equals(arg);
                        routeCommunicationDevice(spk ? AudioDeviceInfo.TYPE_BUILTIN_SPEAKER : AudioDeviceInfo.TYPE_BUILTIN_EARPIECE);
                    }
                    break;
                case "route_to_bluetooth":
                    if (audioManager != null) {
                        if (!routeCommunicationDevice(AudioDeviceInfo.TYPE_BLUETOOTH_SCO)) {
                            routeCommunicationDevice(AudioDeviceInfo.TYPE_BLE_HEADSET);
                        }
                    }
                    break;
                case "route_to_phone":
                    if (audioManager != null) {
                        if (Build.VERSION.SDK_INT >= 31) {
                            audioManager.clearCommunicationDevice();
                        }
                        routeCommunicationDevice(AudioDeviceInfo.TYPE_BUILTIN_EARPIECE);
                    }
                    break;
                default:
                    break;
            }
        } catch (Throwable ignored) {
        }
        broadcastCallState();
    }

    private boolean routeCommunicationDevice(int desiredType) {
        if (audioManager == null || Build.VERSION.SDK_INT < 31) return false;
        clampSafeCallAndMediaVolumes();
        List<AudioDeviceInfo> devices = audioManager.getAvailableCommunicationDevices();
        for (AudioDeviceInfo d : devices) {
            if (d.getType() == desiredType) {
                boolean ok = audioManager.setCommunicationDevice(d);
                clampSafeCallAndMediaVolumes();
                return ok;
            }
        }
        return false;
    }

    private void clampSafeCallAndMediaVolumes() {
        if (audioManager == null) return;
        int[] streams = new int[]{AudioManager.STREAM_VOICE_CALL, AudioManager.STREAM_MUSIC};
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

    public void broadcastCallState() {
        try {
            boolean muted = audioManager != null && audioManager.isMicrophoneMute();
            String route = "phone";
            boolean speaker = false;
            if (audioManager != null && Build.VERSION.SDK_INT >= 31) {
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
            ev.put("phone_number", currentNumber);
            String name = lookupContactName(currentNumber);
            if (name != null) ev.put("contact_name", name);
            ev.put("is_muted", muted);
            ev.put("is_speaker", speaker);
            ev.put("audio_route", route);
            HelperWire.sendJson(ev);
        } catch (Exception ignored) {
        }
    }

    private String queryLatestCallNumber() {
        if (context.checkSelfPermission(Manifest.permission.READ_CALL_LOG) != PackageManager.PERMISSION_GRANTED) {
            return "";
        }
        try (Cursor c = context.getContentResolver().query(
                CallLog.Calls.CONTENT_URI,
                new String[]{CallLog.Calls.NUMBER},
                null, null,
                CallLog.Calls.DATE + " DESC")) {
            if (c != null && c.moveToFirst()) {
                String n = c.getString(0);
                return n != null ? n : "";
            }
        } catch (Throwable ignored) {
        }
        return "";
    }

    private String lookupContactName(String number) {
        if (number == null || number.isEmpty()) return null;
        if (context.checkSelfPermission(Manifest.permission.READ_CONTACTS) != PackageManager.PERMISSION_GRANTED) {
            return null;
        }
        Uri uri = Uri.withAppendedPath(ContactsContract.PhoneLookup.CONTENT_FILTER_URI, Uri.encode(number));
        try (Cursor c = context.getContentResolver().query(
                uri, new String[]{ContactsContract.PhoneLookup.DISPLAY_NAME}, null, null, null)) {
            if (c != null && c.moveToFirst()) {
                return c.getString(0);
            }
        } catch (Throwable ignored) {
        }
        return null;
    }
}
