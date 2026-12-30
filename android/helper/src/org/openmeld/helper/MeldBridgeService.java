package org.openmeld.helper;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.Service;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.net.Uri;
import android.os.Build;
import android.os.IBinder;
import android.util.Base64;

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
    private final android.os.Handler mainHandler = new android.os.Handler(android.os.Looper.getMainLooper());
    private volatile String lastClipboardSha = "";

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
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        return START_STICKY;
    }

    @Override
    public void onDestroy() {
        HelperWire.removeListener(this);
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

    private void handleDesktopDroppedFile(JSONObject msg) {
        String remotePath = msg.optString("remote_path", "");
        String mime = msg.optString("mime", "*/*");
        if (remotePath.isEmpty()) return;
        File f = new File(remotePath);
        if (!f.exists()) return;
        Uri uri = MeldFileProvider.uriForFile(f);
        Intent share = new Intent(Intent.ACTION_SEND);
        share.setType(mime.isEmpty() ? "*/*" : mime);
        share.putExtra(Intent.EXTRA_STREAM, uri);
        share.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_ACTIVITY_NEW_TASK);
        Intent chooser = Intent.createChooser(share, f.getName());
        chooser.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        startActivity(chooser);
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
