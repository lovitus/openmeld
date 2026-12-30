package org.openmeld.helper;

import android.app.ActivityOptions;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.Service;
import android.content.BroadcastReceiver;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.content.pm.ServiceInfo;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.hardware.display.DisplayManager;
import android.net.Uri;
import android.os.BatteryManager;
import android.os.Build;
import android.os.Bundle;
import android.os.IBinder;
import android.util.Base64;
import android.view.Display;

import org.json.JSONObject;

import java.io.File;
import java.io.FileOutputStream;
import java.security.MessageDigest;

/**
 * Lightweight background bridge coordinating Phone Calls, Camera2 Webcam streaming,
 * Desktop Widgets, Image Clipboard, and incoming Drag-and-Drop files.
 */
public final class MeldBridgeService extends Service implements HelperWire.MessageListener {
    private static final String CHANNEL_ID = "openmeld_bridge";
    private MeldCallController callController;
    private MeldCameraController cameraController;
    private MeldWidgetController widgetController;
    private ClipboardManager clipboardManager;
    private DisplayManager displayManager;
    private boolean telemetryReceiverRegistered = false;
    private boolean displayListenerRegistered = false;
    private final android.os.Handler mainHandler = new android.os.Handler(android.os.Looper.getMainLooper());
    private volatile String lastClipboardSha = "";
    private volatile int cachedBatteryPct = -1;
    private volatile boolean cachedBatteryCharging = false;
    private volatile int lastDefaultDisplayState = Display.STATE_UNKNOWN;
    private volatile String pendingTelemetryReason = "init";

    private final Runnable coalescedTelemetryPushRunnable = () -> sendHelperTelemetryNow(pendingTelemetryReason);

    private final BroadcastReceiver telemetryReceiver = new BroadcastReceiver() {
        @Override
        public void onReceive(Context context, Intent intent) {
            if (intent == null) return;
            String action = intent.getAction();
            if (action == null) return;
            if (Intent.ACTION_BATTERY_CHANGED.equals(action)) {
                if (updateCachedBatteryFromIntent(intent)) {
                    scheduleHelperTelemetryPush("battery_changed");
                }
            } else if (Intent.ACTION_SCREEN_ON.equals(action)
                    || Intent.ACTION_SCREEN_OFF.equals(action)
                    || Intent.ACTION_USER_PRESENT.equals(action)) {
                scheduleHelperTelemetryPush(action);
            }
        }
    };

    private final DisplayManager.DisplayListener defaultDisplayListener = new DisplayManager.DisplayListener() {
        @Override
        public void onDisplayAdded(int displayId) {}

        @Override
        public void onDisplayRemoved(int displayId) {}

        @Override
        public void onDisplayChanged(int displayId) {
            if (displayId != Display.DEFAULT_DISPLAY) return;
            int curState = queryDefaultDisplayState();
            if (curState != lastDefaultDisplayState) {
                lastDefaultDisplayState = curState;
                scheduleHelperTelemetryPush("display_0_state");
            }
        }
    };

    private final ClipboardManager.OnPrimaryClipChangedListener clipListener = () -> {
        if (clipboardManager == null || !clipboardManager.hasPrimaryClip()) return;
        ClipData clip = clipboardManager.getPrimaryClip();
        if (clip == null || clip.getItemCount() == 0) return;
        CharSequence txt = clip.getItemAt(0).getText();
        if (txt != null && txt.length() > 0) {
            MeldInputMethodService.setLatestClipboardImageUri(null);
            String s = txt.toString();
            String sha = sha256(s.getBytes());
            if (!sha.equals(lastClipboardSha)) {
                lastClipboardSha = sha;
                try {
                    JSONObject ev = new JSONObject();
                    ev.put("type", "clipboard_update");
                    ev.put("mime", "text/plain");
                    ev.put("text", s);
                    ev.put("sha256", sha);
                    HelperWire.sendJson(ev);
                } catch (Exception ignored) {}
            }
        }
    };

    @Override
    public void onCreate() {
        super.onCreate();
        startMinimalForeground();
        HelperWire.ensureStarted();
        HelperWire.addListener(this);

        callController = new MeldCallController(this);
        callController.start();

        cameraController = new MeldCameraController(this);

        widgetController = new MeldWidgetController(this);
        widgetController.start();

        clipboardManager = (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
        if (clipboardManager != null) {
            clipboardManager.addPrimaryClipChangedListener(clipListener);
        }

        registerZeroPollingTelemetryListeners();
        if (HelperWire.isConnected()) {
            sendHelperTelemetryNow("service_created");
        }
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        return START_STICKY;
    }

    @Override
    public void onDestroy() {
        HelperWire.removeListener(this);
        mainHandler.removeCallbacks(coalescedTelemetryPushRunnable);
        if (telemetryReceiverRegistered) {
            try {
                unregisterReceiver(telemetryReceiver);
            } catch (Throwable ignored) {
            }
            telemetryReceiverRegistered = false;
        }
        if (displayListenerRegistered && displayManager != null) {
            try {
                displayManager.unregisterDisplayListener(defaultDisplayListener);
            } catch (Throwable ignored) {
            }
            displayListenerRegistered = false;
        }
        if (clipboardManager != null) {
            clipboardManager.removePrimaryClipChangedListener(clipListener);
        }
        if (callController != null) callController.stop();
        if (cameraController != null) cameraController.stop();
        if (widgetController != null) widgetController.stop();
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    @Override
    public void onServerJson(JSONObject msg) {
        String type = msg.optString("type", "");
        switch (type) {
            case "_helper_wire_connected":
                sendHelperTelemetryNow("helper_connected");
                break;
            case "call_command":
                if (callController != null) callController.handleCommand(msg);
                break;
            case "camera_control":
                if (cameraController != null) {
                    cameraController.configure(
                            msg.optBoolean("enable", false),
                            msg.optBoolean("front_facing", false),
                            msg.optInt("width", 1280),
                            msg.optInt("height", 720),
                            msg.optInt("fps", 30));
                }
                break;
            case "list_widgets_request":
                if (widgetController != null) widgetController.sendInstalledProviders();
                break;
            case "bind_widget":
                if (widgetController != null) {
                    widgetController.bindWidget(
                            msg.optString("provider", ""),
                            msg.optInt("width_dp", 240),
                            msg.optInt("height_dp", 140));
                }
                break;
            case "unbind_widget":
                if (widgetController != null) widgetController.unbindWidget(msg.optInt("widget_id", -1));
                break;
            case "widget_tap":
                if (widgetController != null) {
                    widgetController.tapWidget(
                            msg.optInt("widget_id", -1),
                            (float) msg.optDouble("x", 0.0),
                            (float) msg.optDouble("y", 0.0));
                }
                break;
            case "clipboard_update":
                handleIncomingImageClipboard(msg);
                break;
            case "drag_drop_received_on_android":
                handleDesktopDroppedFile(msg);
                break;
            default:
                break;
        }
    }

    private void handleIncomingImageClipboard(final JSONObject msg) {
        final String sha = msg.optString("sha256", "");
        if (!sha.isEmpty()) lastClipboardSha = sha;

        if (msg.has("text") && !msg.isNull("text")) {
            final String txt = msg.optString("text", "");
            MeldInputMethodService.setLatestClipboardImageUri(null);
            if (!txt.isEmpty()) {
                mainHandler.post(() -> {
                    try {
                        if (clipboardManager != null) {
                            clipboardManager.setPrimaryClip(ClipData.newPlainText("OpenMeld", txt));
                        }
                    } catch (Throwable ignored) {
                    }
                });
            }
            return;
        }

        if (!msg.has("image_png_b64") || msg.isNull("image_png_b64")) return;
        try {
            byte[] png = Base64.decode(msg.getString("image_png_b64"), Base64.DEFAULT);
            Bitmap bmp = BitmapFactory.decodeByteArray(png, 0, png.length);
            if (bmp == null) return;
            File sharedDir = new File(getCacheDir(), "shared");
            sharedDir.mkdirs();
            File imgFile = new File(sharedDir, "clipboard.png");
            try (FileOutputStream fos = new FileOutputStream(imgFile)) {
                bmp.compress(Bitmap.CompressFormat.PNG, 100, fos);
            }
            bmp.recycle();
            final Uri uri = MeldFileProvider.uriForFile(imgFile);
            MeldInputMethodService.setLatestClipboardImageUri(uri);
            mainHandler.post(() -> {
                try {
                    if (clipboardManager != null) {
                        ClipData clip = ClipData.newUri(getContentResolver(), "OpenMeld Image", uri);
                        clipboardManager.setPrimaryClip(clip);
                    }
                } catch (Throwable ignored) {
                }
            });
        } catch (Throwable ignored) {
        }
    }

    private void registerZeroPollingTelemetryListeners() {
        try {
            displayManager = (DisplayManager) getSystemService(DISPLAY_SERVICE);
            if (displayManager != null) {
                lastDefaultDisplayState = queryDefaultDisplayState();
                displayManager.registerDisplayListener(defaultDisplayListener, mainHandler);
                displayListenerRegistered = true;
            }
        } catch (Throwable ignored) {
        }

        try {
            IntentFilter filter = new IntentFilter();
            filter.addAction(Intent.ACTION_BATTERY_CHANGED);
            filter.addAction(Intent.ACTION_SCREEN_ON);
            filter.addAction(Intent.ACTION_SCREEN_OFF);
            filter.addAction(Intent.ACTION_USER_PRESENT);
            Intent sticky;
            if (Build.VERSION.SDK_INT >= 33) {
                try {
                    sticky = registerReceiver(telemetryReceiver, filter, Context.RECEIVER_EXPORTED);
                } catch (Throwable fallback) {
                    sticky = registerReceiver(telemetryReceiver, filter);
                }
            } else {
                sticky = registerReceiver(telemetryReceiver, filter);
            }
            telemetryReceiverRegistered = true;
            if (sticky != null) {
                updateCachedBatteryFromIntent(sticky);
            }
        } catch (Throwable ignored) {
        }
    }

    private int queryDefaultDisplayState() {
        if (displayManager == null) return Display.STATE_UNKNOWN;
        try {
            Display d0 = displayManager.getDisplay(Display.DEFAULT_DISPLAY);
            if (d0 != null) {
                return d0.getState();
            }
        } catch (Throwable ignored) {
        }
        return Display.STATE_UNKNOWN;
    }

    private boolean updateCachedBatteryFromIntent(Intent intent) {
        if (intent == null) return false;
        int level = intent.getIntExtra(BatteryManager.EXTRA_LEVEL, -1);
        int scale = intent.getIntExtra(BatteryManager.EXTRA_SCALE, 100);
        int status = intent.getIntExtra(BatteryManager.EXTRA_STATUS, BatteryManager.BATTERY_STATUS_UNKNOWN);
        int plugged = intent.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0);
        int pct = (level >= 0 && scale > 0)
                ? Math.max(0, Math.min(100, (level * 100) / scale))
                : cachedBatteryPct;
        boolean charging = (status == BatteryManager.BATTERY_STATUS_CHARGING)
                || (status == BatteryManager.BATTERY_STATUS_FULL)
                || (plugged != 0);
        boolean changed = (pct != cachedBatteryPct) || (charging != cachedBatteryCharging);
        if (pct >= 0) {
            cachedBatteryPct = pct;
        }
        cachedBatteryCharging = charging;
        return changed;
    }

    private void scheduleHelperTelemetryPush(String reason) {
        pendingTelemetryReason = (reason != null && !reason.isEmpty()) ? reason : "event";
        mainHandler.removeCallbacks(coalescedTelemetryPushRunnable);
        mainHandler.postDelayed(coalescedTelemetryPushRunnable, 25L);
    }

    private void sendHelperTelemetryNow(String reason) {
        mainHandler.removeCallbacks(coalescedTelemetryPushRunnable);
        try {
            JSONObject ev = new JSONObject();
            ev.put("type", "helper_telemetry_event");
            ev.put("battery_level", cachedBatteryPct);
            ev.put("battery_charging", cachedBatteryCharging);
            if (reason != null && !reason.isEmpty()) {
                ev.put("reason", reason);
            }
            HelperWire.sendJson(ev);
        } catch (Exception ignored) {
        }
    }

    private void handleDesktopDroppedFile(JSONObject msg) {
        String remotePath = msg.optString("remote_path", "");
        String mime = msg.optString("mime", "*/*");
        if (remotePath.isEmpty()) return;
        File f = new File(remotePath);
        if (!f.exists()) return;
        int dispId = Math.max(0, msg.optInt("display_id", 0));
        Uri uri = MeldFileProvider.uriForFile(f);
        Intent share = new Intent(Intent.ACTION_SEND);
        share.setType(mime.isEmpty() ? "*/*" : mime);
        share.putExtra(Intent.EXTRA_STREAM, uri);
        share.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_ACTIVITY_NEW_TASK);
        Intent chooser = Intent.createChooser(share, f.getName());
        chooser.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        if (dispId > 0) {
            try {
                Bundle opts = ActivityOptions.makeBasic().setLaunchDisplayId(dispId).toBundle();
                startActivity(chooser, opts);
            } catch (Throwable ignored) {
            }
        } else {
            startActivity(chooser);
        }
    }

    private void startMinimalForeground() {
        NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
        if (nm != null) {
            NotificationChannel ch = new NotificationChannel(
                    CHANNEL_ID, "OpenMeld Desktop Continuity", NotificationManager.IMPORTANCE_MIN);
            nm.createNotificationChannel(ch);
        }
        Notification notif = new Notification.Builder(this, CHANNEL_ID)
                .setContentTitle("OpenMeld Connected")
                .setContentText("Desktop continuity active (LAN / USB local encrypted)")
                .setSmallIcon(android.R.drawable.stat_sys_data_bluetooth)
                .setOngoing(true)
                .build();
        try {
            if (Build.VERSION.SDK_INT >= 29) {
                startForeground(1001, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC);
            } else {
                startForeground(1001, notif);
            }
        } catch (Throwable ignored) {
        }
    }

    private static String sha256(byte[] b) {
        try {
            byte[] d = MessageDigest.getInstance("SHA-256").digest(b);
            StringBuilder sb = new StringBuilder();
            for (byte x : d) sb.append(String.format("%02x", x));
            return sb.toString();
        } catch (Exception e) {
            return "";
        }
    }
}
