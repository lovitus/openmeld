package org.openmeld.helper;

import android.app.Notification;
import android.app.PendingIntent;
import android.app.RemoteInput;
import android.content.Intent;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.os.Bundle;
import android.service.notification.NotificationListenerService;
import android.service.notification.StatusBarNotification;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.LinkedHashMap;
import java.util.Map;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

public final class MeldNotificationService extends NotificationListenerService implements HelperWire.MessageListener {
    private static final Pattern OTP_DIGITS = Pattern.compile("(?<!\\d)(\\d{4,8})(?!\\d)");
    private static final String[] OTP_KEYWORDS = {
            "验证码", "校验码", "动态码", "确认码", "code", "Code", "CODE", "OTP", "verification", "PIN"
    };

    private static final class CachedActionSet {
        Notification.Action replyAction;
        RemoteInput remoteInput;
        Notification.Action[] allActions;
    }

    // Bounded LRU map (max 128 items) to guarantee zero memory growth during 24/7 operation
    private final Map<String, CachedActionSet> actionCache = new LinkedHashMap<String, CachedActionSet>(128, 0.75f, true) {
        @Override
        protected boolean removeEldestEntry(Map.Entry<String, CachedActionSet> eldest) {
            return size() > 128;
        }
    };

    @Override
    public void onCreate() {
        super.onCreate();
        HelperWire.ensureStarted();
        HelperWire.addListener(this);
    }

    @Override
    public void onDestroy() {
        HelperWire.removeListener(this);
        synchronized (actionCache) {
            actionCache.clear();
        }
        super.onDestroy();
    }

    @Override
    public void onNotificationPosted(StatusBarNotification sbn) {
        if (sbn == null || sbn.isOngoing()) return;
        Notification n = sbn.getNotification();
        if (n == null || n.extras == null) return;
        if ((n.flags & Notification.FLAG_GROUP_SUMMARY) != 0) return;

        CharSequence titleCs = n.extras.getCharSequence(Notification.EXTRA_TITLE);
        CharSequence textCs = n.extras.getCharSequence(Notification.EXTRA_TEXT);
        CharSequence bigTextCs = n.extras.getCharSequence(Notification.EXTRA_BIG_TEXT);
        String title = titleCs != null ? titleCs.toString().trim() : "";
        String body = bigTextCs != null ? bigTextCs.toString().trim() : (textCs != null ? textCs.toString().trim() : "");
        if (title.isEmpty() && body.isEmpty()) return;

        String pkg = sbn.getPackageName();
        String appName = resolveAppLabel(pkg);
        String key = sbn.getKey();

        CachedActionSet cached = new CachedActionSet();
        cached.allActions = n.actions;
        JSONArray actionLabels = new JSONArray();
        if (n.actions != null) {
            for (Notification.Action act : n.actions) {
                actionLabels.put(act.title != null ? act.title.toString() : "");
                RemoteInput[] inputs = act.getRemoteInputs();
                if (inputs != null && cached.replyAction == null) {
                    for (RemoteInput ri : inputs) {
                        if (ri.getAllowFreeFormInput()) {
                            cached.replyAction = act;
                            cached.remoteInput = ri;
                            break;
                        }
                    }
                }
            }
        }
        synchronized (actionCache) {
            actionCache.put(key, cached);
        }

        try {
            JSONObject ev = new JSONObject();
            ev.put("type", "notification_posted");
            ev.put("key", key);
            ev.put("package_name", pkg);
            ev.put("app_name", appName);
            ev.put("title", title);
            ev.put("body", body);
            String otp = extractOtp(title + " " + body);
            if (otp != null) ev.put("otp_code", otp);
            ev.put("can_reply", cached.replyAction != null);
            ev.put("actions", actionLabels);
            ev.put("timestamp_ms", sbn.getPostTime());
            ev.put("user_id", Math.max(0, sbn.getUid() / 100000));
            HelperWire.sendJson(ev);
        } catch (Exception ignored) {
        }
    }

    @Override
    public void onNotificationRemoved(StatusBarNotification sbn) {
        if (sbn == null) return;
        String key = sbn.getKey();
        synchronized (actionCache) {
            actionCache.remove(key);
        }
        try {
            JSONObject ev = new JSONObject();
            ev.put("type", "notification_removed");
            ev.put("key", key);
            HelperWire.sendJson(ev);
        } catch (Exception ignored) {
        }
    }

    @Override
    public void onServerJson(JSONObject msg) {
        String type = msg.optString("type", "");
        if ("notification_reply".equals(type)) {
            String key = msg.optString("key", "");
            String replyText = msg.optString("reply_text", "");
            sendInlineReply(key, replyText);
        } else if ("notification_trigger_action".equals(type)) {
            String key = msg.optString("key", "");
            int idx = msg.optInt("action_index", -1);
            triggerAction(key, idx);
        } else if ("notification_dismiss".equals(type)) {
            String key = msg.optString("key", "");
            if (!key.isEmpty()) {
                try { cancelNotification(key); } catch (Throwable ignored) {}
            }
        } else if ("notification_snooze".equals(type)) {
            String key = msg.optString("key", "");
            long dur = msg.optLong("duration_ms", 900_000L);
            if (!key.isEmpty() && dur > 0) {
                try { snoozeNotification(key, dur); } catch (Throwable ignored) {}
            }
        }
    }

    private void sendInlineReply(String key, String replyText) {
        if (replyText.isEmpty()) return;
        CachedActionSet set;
        synchronized (actionCache) {
            set = actionCache.get(key);
        }
        if (set == null || set.replyAction == null || set.remoteInput == null) return;
        try {
            Intent fill = new Intent();
            Bundle results = new Bundle();
            results.putCharSequence(set.remoteInput.getResultKey(), replyText);
            RemoteInput.addResultsToIntent(new RemoteInput[]{set.remoteInput}, fill, results);
            set.replyAction.actionIntent.send(this, 0, fill);
        } catch (PendingIntent.CanceledException ignored) {
        }
    }

    private void triggerAction(String key, int idx) {
        CachedActionSet set;
        synchronized (actionCache) {
            set = actionCache.get(key);
        }
        if (set == null || set.allActions == null || idx < 0 || idx >= set.allActions.length) return;
        try {
            PendingIntent pi = set.allActions[idx].actionIntent;
            if (pi != null) pi.send();
        } catch (PendingIntent.CanceledException ignored) {
        }
    }

    private String resolveAppLabel(String pkg) {
        try {
            PackageManager pm = getPackageManager();
            ApplicationInfo ai = pm.getApplicationInfo(pkg, 0);
            return pm.getApplicationLabel(ai).toString();
        } catch (Exception e) {
            return pkg;
        }
    }

    private static String extractOtp(String text) {
        int kwPos = -1;
        for (String kw : OTP_KEYWORDS) {
            int idx = text.indexOf(kw);
            if (idx >= 0 && (kwPos < 0 || idx < kwPos)) {
                kwPos = idx;
            }
        }
        if (kwPos < 0) return null;
        Matcher m = OTP_DIGITS.matcher(text);
        String best = null;
        int bestScore = Integer.MIN_VALUE;
        while (m.find()) {
            String cand = m.group(1);
            int score = 100 - Math.min(90, Math.abs(m.start() - kwPos));
            if (cand.length() == 6) score += 25;
            if (cand.length() == 4) {
                try {
                    int val = Integer.parseInt(cand);
                    if (val >= 1990 && val <= 2039) score -= 60;
                } catch (NumberFormatException ignored) {
                }
            }
            if (score > bestScore) {
                bestScore = score;
                best = cand;
            }
        }
        return best;
    }
}
