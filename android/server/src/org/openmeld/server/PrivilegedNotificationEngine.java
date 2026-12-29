package org.openmeld.server;

import android.app.Notification;
import android.app.PendingIntent;
import android.app.Person;
import android.app.RemoteInput;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.Icon;
import android.media.MediaMetadata;
import android.media.session.MediaController;
import android.media.session.MediaSession;
import android.media.session.MediaSessionManager;
import android.media.session.PlaybackState;
import android.os.Binder;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.IBinder;
import android.os.IInterface;
import android.os.Parcel;
import android.os.Parcelable;
import android.service.notification.StatusBarNotification;
import android.util.Base64;
import android.view.KeyEvent;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.util.Collections;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Zero-Setup UID 2000 Direct Notification & MediaSession Listener (`X0.D3` / `X0.U2` parity):
 * - Registers a raw `Binder implements IInterface` ("android.service.notification.INotificationListener")
 *   directly with `ServiceManager.getService("notification")` (`INotificationManager.registerListener`),
 *   requiring ZERO manual Settings -> Notification Access toggle on the phone!
 * - Extracts rich styles (`BigTextStyle`, `InboxStyle`, `MessagingStyle`, `CallStyle`, `MediaStyle`),
 *   OTP verification codes, album art (`MediaMetadata`), `AdaptiveIconDrawable` safe-inset app icons
 *   (`icon_png_b64` cached per package/key), and live `MediaSession` track/artist/playing state.
 * - Executes inline `RemoteInput` replies (`notification_reply`), notification action buttons
 *   (`notification_trigger_action`), dismiss (`notification_dismiss`), snooze (`notification_snooze`),
 *   and `media_control_command` (`play`, `pause`, `next`, `previous`).
 */
public final class PrivilegedNotificationEngine {
    private static final String LISTENER_DESCRIPTOR = "android.service.notification.INotificationListener";
    private static final String HOLDER_DESCRIPTOR = "android.service.notification.IStatusBarNotificationHolder";
    private static final ComponentName LISTENER_COMPONENT =
            new ComponentName("android", "org.openmeld.server.OpenMeldNotificationListener");

    private static final Pattern OTP_DIGITS = Pattern.compile("(?<!\\d)(\\d{4,8})(?!\\d)");
    private static final String[] OTP_KEYWORDS = {
            "验证码", "校验码", "动态码", "确认码", "code", "Code", "CODE", "OTP", "verification", "PIN", "passcode"
    };
    private static final String[] REQUIRED_TX_METHODS = {
            "onNotificationPosted", "onNotificationRemoved"
    };
    private static final String[] OPTIONAL_TX_METHODS = {
            "onListenerConnected",
            "onNotificationRankingUpdate",
            "onNotificationEnqueuedWithChannel",
            "onNotificationPostedFull",
            "onNotificationRemovedFull",
            "onNotificationEnqueuedWithChannelFull"
    };

    public interface NotificationEventSink {
        void onNotificationJson(JSONObject msg);
        void onFallbackMediaKey(int keycode);
    }

    private static final class CachedNotification {
        StatusBarNotification sbn;
        Notification.Action replyAction;
        RemoteInput remoteInput;
        Notification.Action[] allActions;
        MediaController mediaController;
        MediaController.Callback mediaCallback;
    }

    private final Context shellContext;
    private final NotificationEventSink eventSink;
    private HandlerThread workerThread;
    private Handler workerHandler;

    private Object iNotificationManager;
    private ListenerBinderStub listenerStub;
    private Object listenerProxy;
    private volatile boolean registered = false;

    private final Map<String, CachedNotification> activeCache = new LinkedHashMap<String, CachedNotification>(128, 0.75f, true) {
        @Override
        protected boolean removeEldestEntry(Map.Entry<String, CachedNotification> eldest) {
            if (size() > 128) {
                detachMediaCallback(eldest.getValue());
                return true;
            }
            return false;
        }
    };

    private final Map<String, String> appIconCache = new LinkedHashMap<String, String>(96, 0.75f, true) {
        @Override
        protected boolean removeEldestEntry(Map.Entry<String, String> eldest) {
            return size() > 96;
        }
    };

    private final Map<String, String> appLabelCache = new LinkedHashMap<String, String>(128, 0.75f, true) {
        @Override
        protected boolean removeEldestEntry(Map.Entry<String, String> eldest) {
            return size() > 128;
        }
    };

    public PrivilegedNotificationEngine(Context shellContext, NotificationEventSink eventSink) {
        this.shellContext = shellContext;
        this.eventSink = eventSink;
    }

    public boolean isActive() {
        return registered;
    }

    public synchronized void start() {
        if (registered || shellContext == null) {
            return;
        }
        try {
            Class<?> smCls = Class.forName("android.os.ServiceManager");
            IBinder notifBinder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "notification");
            if (notifBinder == null) {
                return;
            }
            Class<?> inmStubCls = Class.forName("android.app.INotificationManager$Stub");
            iNotificationManager = inmStubCls.getMethod("asInterface", IBinder.class).invoke(null, notifBinder);
            if (iNotificationManager == null) {
                return;
            }

            Class<?> listenerIface = Class.forName(LISTENER_DESCRIPTOR);
            Class<?> listenerStubCls = Class.forName(LISTENER_DESCRIPTOR + "$Stub");
            Map<Integer, Method> txMap = new HashMap<>();

            for (String mName : REQUIRED_TX_METHODS) {
                Method m = findMethodByName(listenerIface, mName);
                if (m == null) {
                    throw new IllegalStateException("Missing " + mName + " on INotificationListener");
                }
                Field f = listenerStubCls.getDeclaredField("TRANSACTION_" + mName);
                f.setAccessible(true);
                txMap.put(f.getInt(null), m);
            }
            for (String mName : OPTIONAL_TX_METHODS) {
                Method m = findMethodByName(listenerIface, mName);
                if (m != null) {
                    try {
                        Field f = listenerStubCls.getDeclaredField("TRANSACTION_" + mName);
                        f.setAccessible(true);
                        txMap.put(f.getInt(null), m);
                    } catch (NoSuchFieldException ignored) {
                    }
                }
            }

            workerThread = new HandlerThread("OpenMeld-NotifListener");
            workerThread.start();
            workerHandler = new Handler(workerThread.getLooper());

            listenerStub = new ListenerBinderStub(txMap);
            listenerProxy = listenerStubCls.getMethod("asInterface", IBinder.class).invoke(null, listenerStub);

            Method regMethod = iNotificationManager.getClass().getMethod(
                    "registerListener", listenerIface, ComponentName.class, int.class);
            try {
                // USER_ALL = -1
                regMethod.invoke(iNotificationManager, listenerProxy, LISTENER_COMPONENT, -1);
            } catch (Throwable t) {
                regMethod.invoke(iNotificationManager, listenerProxy, LISTENER_COMPONENT, 0);
            }
            registered = true;
            System.err.println("[OpenMeld] UID 2000 direct INotificationListener registered (zero manual settings toggle)");

            workerHandler.post(this::refreshExistingActiveNotifications);
        } catch (Throwable t) {
            System.err.println("[OpenMeld] Direct INotificationListener unavailable, using MeldNotificationService fallback: " + t);
            registered = false;
        }
    }

    public synchronized void stop() {
        if (registered && iNotificationManager != null && listenerProxy != null) {
            try {
                Class<?> listenerIface = Class.forName(LISTENER_DESCRIPTOR);
                Method unreg = iNotificationManager.getClass().getMethod(
                        "unregisterListener", listenerIface, int.class);
                unreg.invoke(iNotificationManager, listenerProxy, -1);
            } catch (Throwable ignored) {
            }
        }
        registered = false;
        synchronized (activeCache) {
            for (CachedNotification cn : activeCache.values()) {
                detachMediaCallback(cn);
            }
            activeCache.clear();
        }
        if (workerThread != null) {
            workerThread.quitSafely();
            workerThread = null;
            workerHandler = null;
        }
    }

    private void refreshExistingActiveNotifications() {
        if (!registered || iNotificationManager == null || listenerProxy == null) return;
        try {
            Class<?> listenerIface = Class.forName(LISTENER_DESCRIPTOR);
            Method getActive = iNotificationManager.getClass().getMethod(
                    "getActiveNotificationsFromListener", listenerIface, String[].class, int.class);
            Object slice = getActive.invoke(iNotificationManager, listenerProxy, null, 0);
            if (slice == null) return;
            List<?> list = (List<?>) slice.getClass().getMethod("getList").invoke(slice);
            if (list == null) return;
            for (Object item : list) {
                if (item instanceof StatusBarNotification) {
                    handleNotificationPosted((StatusBarNotification) item);
                }
            }
        } catch (Throwable ignored) {
        }
    }

    private void handleNotificationPosted(final StatusBarNotification sbn) {
        if (sbn == null) return;
        final Notification n = sbn.getNotification();
        if (n == null || n.extras == null) return;
        if ((n.flags & Notification.FLAG_GROUP_SUMMARY) != 0) return;
        String pkg = sbn.getPackageName();
        if (ShellAttributionContext.HELPER_PACKAGE.equals(pkg)) return;

        Parcelable sessionObj = n.extras.getParcelable(Notification.EXTRA_MEDIA_SESSION);
        boolean isMedia = (sessionObj instanceof MediaSession.Token);
        boolean isCall = Notification.CATEGORY_CALL.equals(n.category) || n.extras.containsKey("android.callType");

        // Skip non-media, non-call ongoing foreground service banners unless they carry actionable content
        if (sbn.isOngoing() && !isMedia && !isCall) {
            return;
        }

        String title = extractTitle(n, isCall);
        String body = extractRichBody(n, isCall);

        MediaController mediaCtrl = null;
        boolean mediaPlaying = false;
        String mediaArtist = null;
        Bitmap mediaAlbumArt = null;

        if (isMedia) {
            try {
                mediaCtrl = new MediaController(shellContext, (MediaSession.Token) sessionObj);
                PlaybackState ps = mediaCtrl.getPlaybackState();
                if (ps != null) {
                    mediaPlaying = (ps.getState() == PlaybackState.STATE_PLAYING
                            || ps.getState() == PlaybackState.STATE_BUFFERING);
                }
                MediaMetadata meta = mediaCtrl.getMetadata();
                if (meta != null) {
                    CharSequence metaTitle = meta.getText(MediaMetadata.METADATA_KEY_TITLE);
                    CharSequence metaArtist = meta.getText(MediaMetadata.METADATA_KEY_ARTIST);
                    CharSequence metaAlbum = meta.getText(MediaMetadata.METADATA_KEY_ALBUM);
                    if (metaTitle != null && metaTitle.length() > 0) {
                        title = metaTitle.toString().trim();
                    }
                    if (metaArtist != null && metaArtist.length() > 0) {
                        mediaArtist = metaArtist.toString().trim();
                        if (body.isEmpty()) {
                            body = (metaAlbum != null && metaAlbum.length() > 0)
                                    ? (mediaArtist + " · " + metaAlbum.toString().trim())
                                    : mediaArtist;
                        }
                    }
                    mediaAlbumArt = meta.getBitmap(MediaMetadata.METADATA_KEY_ALBUM_ART);
                    if (mediaAlbumArt == null) {
                        mediaAlbumArt = meta.getBitmap(MediaMetadata.METADATA_KEY_ART);
                    }
                }
            } catch (Throwable ignored) {
            }
        }

        if (title.isEmpty() && body.isEmpty() && !isMedia && !isCall) {
            return;
        }

        final String key = sbn.getKey();
        CachedNotification cached = new CachedNotification();
        cached.sbn = sbn;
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

        if (mediaCtrl != null && workerHandler != null) {
            cached.mediaController = mediaCtrl;
            final StatusBarNotification snapshotSbn = sbn;
            cached.mediaCallback = new MediaController.Callback() {
                @Override
                public void onPlaybackStateChanged(PlaybackState state) {
                    handleNotificationPosted(snapshotSbn);
                }

                @Override
                public void onMetadataChanged(MediaMetadata metadata) {
                    handleNotificationPosted(snapshotSbn);
                }
            };
            try {
                mediaCtrl.registerCallback(cached.mediaCallback, workerHandler);
            } catch (Throwable ignored) {
            }
        }

        synchronized (activeCache) {
            CachedNotification prev = activeCache.put(key, cached);
            detachMediaCallback(prev);
        }

        int notifUserId = resolveNotificationUserId(sbn);
        String category = isMedia ? "media" : (isCall ? "call" : (sbn.isOngoing() ? "silent" : "active"));
        String appName = resolveAppLabel(pkg, notifUserId);
        String iconB64 = resolveIconPngBase64(pkg, notifUserId, n, mediaAlbumArt);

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
            ev.put("category", category);
            if (iconB64 != null) ev.put("icon_png_b64", iconB64);
            ev.put("media_playing", mediaPlaying);
            if (mediaArtist != null) ev.put("media_artist", mediaArtist);
            ev.put("user_id", notifUserId);

            if (eventSink != null) {
                eventSink.onNotificationJson(ev);
            }
        } catch (Exception ignored) {
        }
    }

    private void handleNotificationRemoved(StatusBarNotification sbn) {
        if (sbn == null) return;
        String key = sbn.getKey();
        synchronized (activeCache) {
            CachedNotification removed = activeCache.remove(key);
            detachMediaCallback(removed);
        }
        try {
            JSONObject ev = new JSONObject();
            ev.put("type", "notification_removed");
            ev.put("key", key);
            if (eventSink != null) {
                eventSink.onNotificationJson(ev);
            }
        } catch (Exception ignored) {
        }
    }

    public boolean handleInlineReply(String key, String replyText) {
        if (key == null || replyText == null || replyText.isEmpty()) return false;
        CachedNotification set;
        synchronized (activeCache) {
            set = activeCache.get(key);
        }
        if (set == null || set.replyAction == null || set.remoteInput == null || set.replyAction.actionIntent == null) {
            return false;
        }
        try {
            Intent fill = new Intent();
            Bundle results = new Bundle();
            RemoteInput[] allInputs = set.replyAction.getRemoteInputs();
            if (allInputs != null && allInputs.length > 0) {
                for (RemoteInput ri : allInputs) {
                    results.putCharSequence(ri.getResultKey(), replyText);
                }
                RemoteInput.addResultsToIntent(allInputs, fill, results);
            } else {
                results.putCharSequence(set.remoteInput.getResultKey(), replyText);
                RemoteInput.addResultsToIntent(new RemoteInput[]{set.remoteInput}, fill, results);
            }
            set.replyAction.actionIntent.send(shellContext, 0, fill);
            return true;
        } catch (Throwable ignored) {
            return false;
        }
    }

    public boolean handleTriggerAction(String key, int idx) {
        CachedNotification set;
        synchronized (activeCache) {
            set = activeCache.get(key);
        }
        if (set == null || set.allActions == null || idx < 0 || idx >= set.allActions.length) {
            return false;
        }
        try {
            PendingIntent pi = set.allActions[idx].actionIntent;
            if (pi != null) {
                pi.send();
                return true;
            }
        } catch (Throwable ignored) {
        }
        return false;
    }

    public boolean handleDismiss(String key) {
        if (!registered || iNotificationManager == null || listenerProxy == null || key == null || key.isEmpty()) {
            return false;
        }
        try {
            Class<?> listenerIface = Class.forName(LISTENER_DESCRIPTOR);
            Method cancel = iNotificationManager.getClass().getMethod(
                    "cancelNotificationsFromListener", listenerIface, String[].class);
            cancel.invoke(iNotificationManager, listenerProxy, (Object) new String[]{key});
            return true;
        } catch (Throwable ignored) {
            return false;
        }
    }

    public boolean handleSnooze(String key, long durationMs) {
        if (!registered || iNotificationManager == null || listenerProxy == null || key == null || key.isEmpty()) {
            return false;
        }
        long safeDuration = Math.max(10_000L, durationMs);
        long untilWallClockMs = System.currentTimeMillis() + safeDuration;
        try {
            Class<?> listenerIface = Class.forName(LISTENER_DESCRIPTOR);
            Method snooze = iNotificationManager.getClass().getMethod(
                    "snoozeNotificationUntilFromListener", listenerIface, String.class, long.class);
            snooze.invoke(iNotificationManager, listenerProxy, key, untilWallClockMs);
            return true;
        } catch (Throwable ignored) {
            return false;
        }
    }

    /**
     * Executes `media_control_command` (`"play" | "pause" | "next" | "previous"`)
     * via the active `MediaController`, `MediaSessionManager`, or fallback media keycode.
     */
    public void handleMediaControlCommand(String action) {
        if (action == null || action.isEmpty()) return;
        MediaController target = findBestMediaController();
        if (target != null) {
            try {
                MediaController.TransportControls tc = target.getTransportControls();
                switch (action) {
                    case "play":
                        tc.play();
                        return;
                    case "pause":
                        tc.pause();
                        return;
                    case "next":
                        tc.skipToNext();
                        return;
                    case "previous":
                        tc.skipToPrevious();
                        return;
                    default:
                        break;
                }
            } catch (Throwable ignored) {
            }
        }

        if (eventSink != null) {
            switch (action) {
                case "play":
                    eventSink.onFallbackMediaKey(KeyEvent.KEYCODE_MEDIA_PLAY);
                    break;
                case "pause":
                    eventSink.onFallbackMediaKey(KeyEvent.KEYCODE_MEDIA_PAUSE);
                    break;
                case "next":
                    eventSink.onFallbackMediaKey(KeyEvent.KEYCODE_MEDIA_NEXT);
                    break;
                case "previous":
                    eventSink.onFallbackMediaKey(KeyEvent.KEYCODE_MEDIA_PREVIOUS);
                    break;
                default:
                    break;
            }
        }
    }

    private MediaController findBestMediaController() {
        MediaController candidate = null;
        synchronized (activeCache) {
            for (CachedNotification cn : activeCache.values()) {
                if (cn.mediaController != null) {
                    candidate = cn.mediaController;
                    PlaybackState ps = candidate.getPlaybackState();
                    if (ps != null && ps.getState() == PlaybackState.STATE_PLAYING) {
                        return candidate;
                    }
                }
            }
        }
        if (candidate != null) return candidate;

        if (shellContext != null) {
            try {
                MediaSessionManager msm = (MediaSessionManager) shellContext.getSystemService(Context.MEDIA_SESSION_SERVICE);
                if (msm != null) {
                    List<MediaController> active = msm.getActiveSessions(null);
                    if (active != null && !active.isEmpty()) {
                        return active.get(0);
                    }
                }
            } catch (Throwable ignored) {
            }
        }
        return null;
    }

    private static void detachMediaCallback(CachedNotification cn) {
        if (cn != null && cn.mediaController != null && cn.mediaCallback != null) {
            try {
                cn.mediaController.unregisterCallback(cn.mediaCallback);
            } catch (Throwable ignored) {
            }
            cn.mediaCallback = null;
        }
    }

    private static String extractTitle(Notification n, boolean isCall) {
        if (isCall && Build.VERSION.SDK_INT >= 31) {
            try {
                Parcelable personObj = n.extras.getParcelable("android.callPerson");
                if (personObj instanceof Person) {
                    CharSequence name = ((Person) personObj).getName();
                    if (name != null && name.length() > 0) {
                        return name.toString().trim();
                    }
                }
            } catch (Throwable ignored) {
            }
        }
        CharSequence titleCs = n.extras.getCharSequence(Notification.EXTRA_TITLE_BIG);
        if (titleCs == null || titleCs.length() == 0) {
            titleCs = n.extras.getCharSequence(Notification.EXTRA_CONVERSATION_TITLE);
        }
        if (titleCs == null || titleCs.length() == 0) {
            titleCs = n.extras.getCharSequence(Notification.EXTRA_TITLE);
        }
        return titleCs != null ? titleCs.toString().trim() : "";
    }

    private static String extractRichBody(Notification n, boolean isCall) {
        // 1. MessagingStyle messages (`android.messages` Bundle array)
        Parcelable[] msgParcels = n.extras.getParcelableArray(Notification.EXTRA_MESSAGES);
        if (msgParcels != null && msgParcels.length > 0) {
            StringBuilder sb = new StringBuilder();
            int start = Math.max(0, msgParcels.length - 4);
            for (int i = start; i < msgParcels.length; i++) {
                if (msgParcels[i] instanceof Bundle) {
                    Bundle b = (Bundle) msgParcels[i];
                    CharSequence sender = b.getCharSequence("sender");
                    if ((sender == null || sender.length() == 0) && Build.VERSION.SDK_INT >= 28) {
                        Parcelable sp = b.getParcelable("sender_person");
                        if (sp instanceof Person && ((Person) sp).getName() != null) {
                            sender = ((Person) sp).getName();
                        }
                    }
                    CharSequence text = b.getCharSequence("text");
                    if (text != null && text.length() > 0) {
                        if (sb.length() > 0) sb.append("\n");
                        if (sender != null && sender.length() > 0) {
                            sb.append(sender).append(": ");
                        }
                        sb.append(text);
                    }
                }
            }
            if (sb.length() > 0) return sb.toString().trim();
        }

        // 2. BigTextStyle
        CharSequence bigText = n.extras.getCharSequence(Notification.EXTRA_BIG_TEXT);
        if (bigText != null && bigText.length() > 0) {
            return bigText.toString().trim();
        }

        // 3. InboxStyle (`android.textLines`)
        CharSequence[] lines = n.extras.getCharSequenceArray(Notification.EXTRA_TEXT_LINES);
        if (lines != null && lines.length > 0) {
            StringBuilder sb = new StringBuilder();
            int limit = Math.min(5, lines.length);
            for (int i = 0; i < limit; i++) {
                if (lines[i] != null && lines[i].length() > 0) {
                    if (sb.length() > 0) sb.append("\n");
                    sb.append(lines[i]);
                }
            }
            if (sb.length() > 0) return sb.toString().trim();
        }

        // 4. Standard EXTRA_TEXT / EXTRA_SUB_TEXT / CallStyle fallback
        CharSequence text = n.extras.getCharSequence(Notification.EXTRA_TEXT);
        if (text != null && text.length() > 0) {
            return text.toString().trim();
        }
        CharSequence sub = n.extras.getCharSequence(Notification.EXTRA_SUB_TEXT);
        if (sub != null && sub.length() > 0) {
            return sub.toString().trim();
        }
        if (isCall) {
            int callType = n.extras.getInt("android.callType", 0);
            // CALL_TYPE_INCOMING=1, CALL_TYPE_ONGOING=2, CALL_TYPE_SCREENING=3
            return (callType == 1) ? "Incoming call" : "Active call";
        }
        return "";
    }

    private static int resolveNotificationUserId(StatusBarNotification sbn) {
        if (sbn == null) return 0;
        int fromHandle = FileAndPackageEngine.extractUserId(sbn.getUser());
        if (fromHandle > 0) {
            return fromHandle;
        }
        return Math.max(0, sbn.getUid() / 100000);
    }

    private ApplicationInfo queryAppInfoForUser(PackageManager pm, String pkg, int userId) throws Exception {
        if (userId > 0) {
            try {
                Method asUser = PackageManager.class.getMethod("getApplicationInfoAsUser", String.class, int.class, int.class);
                Object res = asUser.invoke(pm, pkg, 0, userId);
                if (res instanceof ApplicationInfo) {
                    return (ApplicationInfo) res;
                }
            } catch (Throwable ignored) {
            }
        }
        return pm.getApplicationInfo(pkg, 0);
    }

    private String resolveAppLabel(String pkg, int userId) {
        if (shellContext == null || pkg == null) return pkg;
        String cacheKey = FileAndPackageEngine.appCacheKey(pkg, userId);
        synchronized (appLabelCache) {
            String cached = appLabelCache.get(cacheKey);
            if (cached != null) return cached;
        }
        try {
            PackageManager pm = shellContext.getPackageManager();
            ApplicationInfo ai = queryAppInfoForUser(pm, pkg, userId);
            String label = pm.getApplicationLabel(ai).toString();
            synchronized (appLabelCache) {
                appLabelCache.put(cacheKey, label);
            }
            return label;
        } catch (Throwable e) {
            return pkg;
        }
    }

    private String resolveIconPngBase64(String pkg, int userId, Notification n, Bitmap mediaAlbumArt) {
        if (shellContext == null) return null;
        // 1. Prefer MediaMetadata album art for MediaStyle cards when available
        if (mediaAlbumArt != null && !mediaAlbumArt.isRecycled()) {
            String artB64 = encodeScaledBitmapPngBase64(mediaAlbumArt, 96);
            if (artB64 != null) return artB64;
        }
        // 2. Notification LargeIcon (contact avatar / album art)
        try {
            Icon large = n.getLargeIcon();
            if (large != null) {
                Drawable d = large.loadDrawable(shellContext);
                if (d != null) {
                    return renderDrawableToPngBase64(d, 72);
                }
            }
        } catch (Throwable ignored) {
        }
        // 3. Cached normalized app icon (badged when userId > 0)
        String cacheKey = FileAndPackageEngine.appCacheKey(pkg, userId);
        synchronized (appIconCache) {
            String cached = appIconCache.get(cacheKey);
            if (cached != null) return cached;
        }
        try {
            PackageManager pm = shellContext.getPackageManager();
            ApplicationInfo ai = queryAppInfoForUser(pm, pkg, userId);
            Drawable appDrawable = pm.getApplicationIcon(ai);
            if (appDrawable != null) {
                byte[] png = (userId > 0)
                        ? FileAndPackageEngine.renderNormalizedBadgedIconPng(
                                shellContext, pm, appDrawable, FileAndPackageEngine.userHandleForId(userId), 64)
                        : FileAndPackageEngine.renderNormalizedIconPng(appDrawable, 64);
                if (png != null && png.length > 0) {
                    String b64 = Base64.encodeToString(png, Base64.NO_WRAP);
                    synchronized (appIconCache) {
                        appIconCache.put(cacheKey, b64);
                    }
                    return b64;
                }
            }
        } catch (Throwable ignored) {
        }
        return null;
    }

    private static String encodeScaledBitmapPngBase64(Bitmap src, int maxDim) {
        try {
            int w = src.getWidth();
            int h = src.getHeight();
            if (w <= 0 || h <= 0) return null;
            Bitmap target = src;
            if (w > maxDim || h > maxDim) {
                float scale = (float) maxDim / (float) Math.max(w, h);
                int nw = Math.max(1, Math.round(w * scale));
                int nh = Math.max(1, Math.round(h * scale));
                target = Bitmap.createScaledBitmap(src, nw, nh, true);
            }
            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            target.compress(Bitmap.CompressFormat.PNG, 90, bos);
            if (target != src) {
                target.recycle();
            }
            return Base64.encodeToString(bos.toByteArray(), Base64.NO_WRAP);
        } catch (Throwable ignored) {
            return null;
        }
    }

    private static String renderDrawableToPngBase64(Drawable d, int sizePx) {
        try {
            Bitmap bmp = Bitmap.createBitmap(sizePx, sizePx, Bitmap.Config.ARGB_8888);
            Canvas canvas = new Canvas(bmp);
            d.setBounds(0, 0, sizePx, sizePx);
            d.draw(canvas);
            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            bmp.compress(Bitmap.CompressFormat.PNG, 88, bos);
            bmp.recycle();
            return Base64.encodeToString(bos.toByteArray(), Base64.NO_WRAP);
        } catch (Throwable ignored) {
            return null;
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
                    if (val >= 1990 && val <= 2039) score -= 60; // De-prioritize 4-digit calendar years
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

    private static Method findMethodByName(Class<?> cls, String name) {
        for (Method m : cls.getDeclaredMethods()) {
            if (m.getName().equals(name)) {
                return m;
            }
        }
        return null;
    }

    /**
     * Pure-reflection AIDL Binder Stub for `INotificationListener`:
     * Zero compile-time dependency on hidden `INotificationListener`, `NotificationRankingUpdate`, or `NotificationStats`.
     */
    private final class ListenerBinderStub extends Binder implements IInterface {
        private final Map<Integer, Method> txMethods;

        ListenerBinderStub(Map<Integer, Method> txMethods) {
            this.txMethods = txMethods != null ? txMethods : Collections.emptyMap();
            attachInterface(this, LISTENER_DESCRIPTOR);
        }

        @Override
        public IBinder asBinder() {
            return this;
        }

        @Override
        protected boolean onTransact(int code, Parcel data, Parcel reply, int flags) {
            if (code == INTERFACE_TRANSACTION) {
                if (reply != null) {
                    reply.writeString(LISTENER_DESCRIPTOR);
                }
                return true;
            }
            Method method = txMethods.get(code);
            if (method == null) {
                return true;
            }
            try {
                data.enforceInterface(LISTENER_DESCRIPTOR);
                String name = method.getName();
                if (name.endsWith("Full")) {
                    name = name.substring(0, name.length() - 4);
                }

                StatusBarNotification sbn = null;
                for (Class<?> paramType : method.getParameterTypes()) {
                    if (paramType == StatusBarNotification.class) {
                        sbn = (data.readInt() == 0) ? null : StatusBarNotification.CREATOR.createFromParcel(data);
                    } else if (IInterface.class.isAssignableFrom(paramType)) {
                        IBinder holder = data.readStrongBinder();
                        if (holder != null) {
                            sbn = fetchSbnFromHolder(holder);
                        }
                    } else if (Parcelable.class.isAssignableFrom(paramType)) {
                        if (data.readInt() != 0) {
                            Field creatorField = paramType.getField("CREATOR");
                            Parcelable.Creator<?> creator = (Parcelable.Creator<?>) creatorField.get(null);
                            creator.createFromParcel(data);
                        }
                    } else if (paramType == int.class) {
                        data.readInt();
                    } else if (paramType == long.class) {
                        data.readLong();
                    } else if (paramType == boolean.class) {
                        data.readInt();
                    } else if (paramType == String.class) {
                        data.readString();
                    }
                }

                final StatusBarNotification finalSbn = sbn;
                final String finalName = name;
                if (workerHandler != null) {
                    workerHandler.post(() -> dispatchCallback(finalName, finalSbn));
                }
            } catch (Throwable ignored) {
            }
            return true;
        }

        private void dispatchCallback(String name, StatusBarNotification sbn) {
            if ("onNotificationPosted".equals(name) && sbn != null) {
                handleNotificationPosted(sbn);
            } else if ("onNotificationRemoved".equals(name) && sbn != null) {
                handleNotificationRemoved(sbn);
            } else if ("onListenerConnected".equals(name)) {
                refreshExistingActiveNotifications();
            }
        }

        private StatusBarNotification fetchSbnFromHolder(IBinder holderBinder) {
            Parcel req = Parcel.obtain();
            Parcel rep = Parcel.obtain();
            try {
                req.writeInterfaceToken(HOLDER_DESCRIPTOR);
                holderBinder.transact(1, req, rep, 0);
                rep.readException();
                return rep.readTypedObject(StatusBarNotification.CREATOR);
            } catch (Throwable ignored) {
                return null;
            } finally {
                rep.recycle();
                req.recycle();
            }
        }
    }
}
