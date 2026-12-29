package org.openmeld.helper;

import android.app.Activity;
import android.content.ClipData;
import android.content.Context;
import android.content.Intent;
import android.database.Cursor;
import android.graphics.drawable.ColorDrawable;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.Parcelable;
import android.provider.OpenableColumns;
import android.view.Display;
import android.view.MotionEvent;
import android.view.Window;
import android.webkit.MimeTypeMap;
import android.widget.Toast;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;

/**
 * Leased "Save to PC" (`MeldFileSaveActivity`) & shared outbound staging engine:
 * - Enabled while an OpenMeld Desktop session is connected (`COMPONENT_ENABLED_STATE_ENABLED`, `DONT_KILL_APP`).
 * - Handles `ACTION_SEND`, `ACTION_SEND_MULTIPLE`, and `ACTION_VIEW` for wildcard MIME types, extracting up to 64
 *   deduplicated URIs across `ClipData`, `EXTRA_STREAM`, and `intent.getData()`.
 * - Also serves `MeldInputMethodService`'s global `OnDragListener` (`DRAG_FLAG_GLOBAL | DRAG_FLAG_GLOBAL_URI_READ`)
 *   and `MeldShareDropActivity` to stream/stage outbound files and emit `drag_out_offer_from_android` to PC.
 */
public final class MeldFileSaveActivity extends Activity {
    private static final int MAX_SHARED_ITEMS = 64;
    private static final int STREAM_CHUNK_SIZE = 256 * 1024;
    private static final String[] DOS_RESERVED = {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static final ExecutorService SAVE_EXECUTOR = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "OpenMeld-FileSave");
        t.setDaemon(true);
        return t;
    });

    private final Handler mainHandler = new Handler(Looper.getMainLooper());
    private final Runnable timeoutFinishRunnable = this::cancelAndFinish;
    private boolean startedHandling = false;
    private Future<?> activeFuture;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        overridePendingTransition(0, 0);
        Window w = getWindow();
        if (w != null) {
            w.setBackgroundDrawable(new ColorDrawable(0));
        }
        HelperWire.ensureStarted();
        handleSaveIntent(getIntent());
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        handleSaveIntent(intent);
    }

    @Override
    public boolean dispatchTouchEvent(MotionEvent ev) {
        cancelAndFinish();
        return true;
    }

    @Override
    protected void onDestroy() {
        mainHandler.removeCallbacks(timeoutFinishRunnable);
        super.onDestroy();
    }

    private void cancelAndFinish() {
        mainHandler.removeCallbacks(timeoutFinishRunnable);
        Future<?> f = activeFuture;
        if (f != null && !f.isDone()) {
            f.cancel(true);
        }
        if (!isFinishing()) {
            finish();
            overridePendingTransition(0, 0);
        }
    }

    private void handleSaveIntent(Intent intent) {
        if (startedHandling) return;
        List<Uri> uris = extractUrisFromIntent(intent);
        String sharedText = (intent != null && uris.isEmpty())
                ? intent.getStringExtra(Intent.EXTRA_TEXT)
                : null;

        if (uris.isEmpty() && (sharedText == null || sharedText.isEmpty())) {
            cancelAndFinish();
            return;
        }

        startedHandling = true;
        int dispId = resolveActivityDisplayId();
        long timeoutMs = Math.min(Math.max(1, uris.size()) * 10_000L, 60_000L);
        mainHandler.postDelayed(timeoutFinishRunnable, timeoutMs);

        final Context appCtx = getApplicationContext();
        final String textPayload = sharedText;
        Toast.makeText(this, "Saving to PC...", Toast.LENGTH_SHORT).show();

        activeFuture = SAVE_EXECUTOR.submit(() -> {
            try {
                if (!uris.isEmpty()) {
                    stageAndOfferUrisBlocking(appCtx, uris, dispId, null);
                } else if (textPayload != null && !textPayload.isEmpty()) {
                    stageAndOfferTextBlocking(textPayload, dispId);
                }
            } finally {
                mainHandler.post(this::cancelAndFinish);
            }
        });
    }

    private int resolveActivityDisplayId() {
        if (Build.VERSION.SDK_INT >= 30) {
            try {
                Display d = getDisplay();
                if (d != null) {
                    return Math.max(0, d.getDisplayId());
                }
            } catch (Throwable ignored) {
            }
        }
        return 0;
    }

    public static List<Uri> extractUrisFromIntent(Intent intent) {
        if (intent == null) return new ArrayList<>();
        List<Uri> candidates = new ArrayList<>();
        try {
            ClipData cd = intent.getClipData();
            if (cd != null) {
                for (int i = 0; i < cd.getItemCount(); i++) {
                    ClipData.Item item = cd.getItemAt(i);
                    if (item != null && item.getUri() != null) {
                        candidates.add(item.getUri());
                    }
                }
            }
        } catch (Throwable ignored) {
        }
        try {
            Parcelable single = intent.getParcelableExtra(Intent.EXTRA_STREAM);
            if (single instanceof Uri) {
                candidates.add((Uri) single);
            }
        } catch (Throwable ignored) {
        }
        try {
            ArrayList<?> multi = intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM);
            if (multi != null) {
                for (Object obj : multi) {
                    if (obj instanceof Uri) {
                        candidates.add((Uri) obj);
                    }
                }
            }
        } catch (Throwable ignored) {
        }
        if (intent.getData() != null) {
            candidates.add(intent.getData());
        }

        LinkedHashSet<Uri> unique = new LinkedHashSet<>();
        for (Uri u : candidates) {
            if (u == null || u.getScheme() == null) continue;
            String scheme = u.getScheme().toLowerCase(Locale.US);
            if ("content".equals(scheme) || "file".equals(scheme)) {
                unique.add(u);
                if (unique.size() >= MAX_SHARED_ITEMS) {
                    break;
                }
            }
        }
        return new ArrayList<>(unique);
    }

    public static void stageAndOfferUrisAsync(
            final Context ctx,
            final List<Uri> uris,
            final int displayId,
            final Runnable onComplete) {
        if (ctx == null || uris == null || uris.isEmpty()) {
            if (onComplete != null) onComplete.run();
            return;
        }
        final Context appCtx = ctx.getApplicationContext() != null ? ctx.getApplicationContext() : ctx;
        SAVE_EXECUTOR.execute(() -> {
            try {
                stageAndOfferUrisBlocking(appCtx, uris, displayId, null);
            } finally {
                if (onComplete != null) {
                    try { onComplete.run(); } catch (Throwable ignored) {}
                }
            }
        });
    }

    public static void stageAndOfferTextAsync(final String text, final int displayId) {
        if (text == null || text.isEmpty()) return;
        SAVE_EXECUTOR.execute(() -> stageAndOfferTextBlocking(text, displayId));
    }

    private static void stageAndOfferTextBlocking(String text, int displayId) {
        try {
            String transferId = UUID.randomUUID().toString();
            File batchDir = prepareBatchDirectory(transferId);
            File dst = new File(batchDir, "SharedText_" + (System.currentTimeMillis() % 100000) + ".txt");
            byte[] bytes = text.getBytes(StandardCharsets.UTF_8);
            try (FileOutputStream fos = new FileOutputStream(dst)) {
                fos.write(bytes);
                fos.flush();
            }
            JSONArray paths = new JSONArray();
            paths.put(dst.getAbsolutePath());
            emitDragOutOffer(transferId, paths, bytes.length, displayId);
        } catch (Throwable ignored) {
        }
    }

    public static void stageAndOfferUrisBlocking(
            Context ctx,
            List<Uri> uris,
            int displayId,
            String customTransferId) {
        try {
            String transferId = (customTransferId != null && !customTransferId.isEmpty())
                    ? customTransferId
                    : UUID.randomUUID().toString();
            File batchDir = prepareBatchDirectory(transferId);
            JSONArray paths = new JSONArray();
            long totalBytes = 0L;
            byte[] buf = new byte[STREAM_CHUNK_SIZE];
            int index = 0;

            for (Uri u : uris) {
                if (Thread.currentThread().isInterrupted()) {
                    return;
                }
                if (u == null) continue;

                // Zero-copy fast path for already-readable external storage file:// URIs
                if ("file".equalsIgnoreCase(u.getScheme()) && u.getPath() != null) {
                    File direct = new File(u.getPath());
                    if (direct.isFile() && direct.canRead() && direct.length() > 0) {
                        paths.put(direct.getAbsolutePath());
                        totalBytes += direct.length();
                        index++;
                        continue;
                    }
                }

                String rawName = queryDisplayName(ctx, u, index);
                String safeName = sanitizeWindowsFileName(rawName, index);
                File dst = resolveUniqueDestFile(batchDir, safeName);

                long copied = 0L;
                boolean ok = false;
                try (InputStream is = ctx.getContentResolver().openInputStream(u);
                     FileOutputStream fos = new FileOutputStream(dst)) {
                    if (is != null) {
                        int r;
                        while ((r = is.read(buf)) != -1) {
                            if (Thread.currentThread().isInterrupted()) {
                                fos.close();
                                dst.delete();
                                return;
                            }
                            fos.write(buf, 0, r);
                            copied += r;
                        }
                        fos.flush();
                        ok = true;
                    }
                } catch (Throwable ignored) {
                    dst.delete();
                }

                if (ok) {
                    paths.put(dst.getAbsolutePath());
                    totalBytes += copied;
                    index++;
                }
            }

            if (paths.length() > 0) {
                emitDragOutOffer(transferId, paths, totalBytes, displayId);
            }
        } catch (Throwable ignored) {
        }
    }

    private static void emitDragOutOffer(String transferId, JSONArray paths, long totalBytes, int displayId) {
        try {
            HelperWire.ensureStarted();
            JSONObject ev = new JSONObject();
            ev.put("type", "drag_out_offer_from_android");
            ev.put("transfer_id", transferId);
            ev.put("paths", paths);
            ev.put("total_bytes", totalBytes);
            ev.put("display_id", Math.max(0, displayId));
            HelperWire.sendJson(ev);
        } catch (Throwable ignored) {
        }
    }

    private static File prepareBatchDirectory(String transferId) {
        File baseDir = new File("/storage/emulated/0/Download/OpenMeldDrop");
        pruneOldBatches(baseDir);
        String shortId = transferId.length() > 8 ? transferId.substring(0, 8) : transferId;
        File batchDir = new File(baseDir, shortId);
        if (!batchDir.exists()) {
            batchDir.mkdirs();
        }
        return batchDir.exists() ? batchDir : baseDir;
    }

    private static void pruneOldBatches(File baseDir) {
        try {
            if (!baseDir.exists()) {
                baseDir.mkdirs();
                return;
            }
            File[] children = baseDir.listFiles();
            if (children == null) return;
            long cutoff = System.currentTimeMillis() - (6L * 3600L * 1000L); // 6 hours
            for (File c : children) {
                if (c.lastModified() < cutoff) {
                    deleteQuietly(c);
                }
            }
        } catch (Throwable ignored) {
        }
    }

    private static void deleteQuietly(File f) {
        if (f == null) return;
        if (f.isDirectory()) {
            File[] list = f.listFiles();
            if (list != null) {
                for (File child : list) deleteQuietly(child);
            }
        }
        try { f.delete(); } catch (Throwable ignored) {}
    }

    public static String queryDisplayName(Context ctx, Uri uri, int fallbackIndex) {
        String name = null;
        if ("content".equalsIgnoreCase(uri.getScheme())) {
            try (Cursor c = ctx.getContentResolver().query(
                    uri, new String[]{OpenableColumns.DISPLAY_NAME}, null, null, null)) {
                if (c != null && c.moveToFirst()) {
                    int idx = c.getColumnIndex(OpenableColumns.DISPLAY_NAME);
                    if (idx >= 0) {
                        name = c.getString(idx);
                    }
                }
            } catch (Throwable ignored) {
            }
        }
        if (name == null || name.trim().isEmpty()) {
            String lastSeg = uri.getLastPathSegment();
            if (lastSeg != null && !lastSeg.trim().isEmpty()) {
                int slash = lastSeg.lastIndexOf('/');
                name = (slash >= 0) ? lastSeg.substring(slash + 1) : lastSeg;
            }
        }
        if (name == null || name.trim().isEmpty()) {
            name = "android_file_" + (fallbackIndex + 1);
        }
        if (!name.contains(".")) {
            try {
                String mime = ctx.getContentResolver().getType(uri);
                if (mime != null) {
                    String ext = MimeTypeMap.getSingleton().getExtensionFromMimeType(mime);
                    if (ext != null && !ext.isEmpty()) {
                        name = name + "." + ext;
                    }
                }
            } catch (Throwable ignored) {
            }
        }
        return name;
    }

    public static String sanitizeWindowsFileName(String raw, int fallbackIndex) {
        String s = (raw == null) ? "" : raw.trim();
        StringBuilder sb = new StringBuilder(s.length());
        for (int i = 0; i < s.length(); i++) {
            char ch = s.charAt(i);
            if (ch < 0x20 || ch == '<' || ch == '>' || ch == ':' || ch == '"'
                    || ch == '/' || ch == '\\' || ch == '|' || ch == '?' || ch == '*') {
                sb.append('_');
            } else {
                sb.append(ch);
            }
        }
        while (sb.length() > 0 && (sb.charAt(sb.length() - 1) == '.' || sb.charAt(sb.length() - 1) == ' ')) {
            sb.setLength(sb.length() - 1);
        }
        String cleaned = sb.toString().trim();
        if (cleaned.isEmpty()) {
            cleaned = "android_file_" + (fallbackIndex + 1) + ".bin";
        }
        int dot = cleaned.indexOf('.');
        String stem = (dot >= 0) ? cleaned.substring(0, dot) : cleaned;
        for (String reserved : DOS_RESERVED) {
            if (reserved.equalsIgnoreCase(stem)) {
                cleaned = "_" + cleaned;
                break;
            }
        }
        if (cleaned.length() > 180) {
            int lastDot = cleaned.lastIndexOf('.');
            if (lastDot > 0 && cleaned.length() - lastDot <= 16) {
                String ext = cleaned.substring(lastDot);
                cleaned = cleaned.substring(0, 180 - ext.length()) + ext;
            } else {
                cleaned = cleaned.substring(0, 180);
            }
        }
        return cleaned;
    }

    private static File resolveUniqueDestFile(File dir, String fileName) {
        File candidate = new File(dir, fileName);
        if (!candidate.exists()) {
            return candidate;
        }
        int dot = fileName.lastIndexOf('.');
        String base = (dot > 0) ? fileName.substring(0, dot) : fileName;
        String ext = (dot > 0) ? fileName.substring(dot) : "";
        for (int n = 1; n <= 999; n++) {
            File alt = new File(dir, base + " (" + n + ")" + ext);
            if (!alt.exists()) {
                return alt;
            }
        }
        return new File(dir, System.currentTimeMillis() + "_" + fileName);
    }
}
