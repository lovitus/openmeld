package org.openmeld.server;

import android.content.Context;
import android.content.Intent;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.drawable.Drawable;
import android.os.StatFs;
import android.util.Base64;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.RandomAccessFile;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;

/**
 * Handles File Explorer / Finder Cloud Files RPCs, thumbnails, Storage Space Analysis,
 * and launchable application enumeration with PNG icons.
 */
public final class FileAndPackageEngine {
    private static final String DEFAULT_ROOT = "/storage/emulated/0";
    private final Context systemContext;
    private final Map<Long, PendingWrite> openWrites = new ConcurrentHashMap<>();

    private static final class PendingWrite {
        final String path;
        final FileOutputStream fos;
        long written = 0;

        PendingWrite(String path, FileOutputStream fos) {
            this.path = path;
            this.fos = fos;
        }
    }

    public FileAndPackageEngine(Context systemContext) {
        this.systemContext = systemContext;
    }

    private static String normalizePath(String p) {
        if (p == null || p.isEmpty() || p.equals("/") || p.equals("/sdcard")) {
            return DEFAULT_ROOT;
        }
        if (p.startsWith("/sdcard/")) {
            return DEFAULT_ROOT + p.substring(7);
        }
        return p;
    }

    public void handleListDir(long reqId, String rawPath, WireProtocol.Writer writer) throws Exception {
        String path = normalizePath(rawPath);
        File dir = new File(path);
        JSONObject resp = new JSONObject();
        resp.put("type", "fs_list_dir_response");
        resp.put("req_id", reqId);
        resp.put("path", rawPath);
        JSONArray arr = new JSONArray();

        if (!dir.exists() || !dir.isDirectory()) {
            resp.put("entries", arr);
            resp.put("error", "Directory does not exist: " + path);
            writer.sendJson(resp);
            return;
        }

        File[] files = dir.listFiles();
        if (files != null) {
            for (File f : files) {
                JSONObject item = new JSONObject();
                item.put("name", f.getName());
                item.put("path", f.getAbsolutePath());
                item.put("is_dir", f.isDirectory());
                item.put("size", f.isDirectory() ? 0L : f.length());
                item.put("modified_ms", f.lastModified());
                arr.put(item);
            }
        }
        resp.put("entries", arr);
        writer.sendJson(resp);
    }

    public void handleReadRange(long reqId, String rawPath, long offset, int length, WireProtocol.Writer writer) throws Exception {
        String path = normalizePath(rawPath);
        File f = new File(path);
        if (!f.exists() || !f.isFile()) {
            writer.sendFileChunk(reqId, offset, true, new byte[0], 0);
            return;
        }
        try (RandomAccessFile raf = new RandomAccessFile(f, "r")) {
            long fileLen = raf.length();
            if (offset >= fileLen || length <= 0) {
                writer.sendFileChunk(reqId, offset, true, new byte[0], 0);
                return;
            }
            raf.seek(offset);
            int remaining = (int) Math.min((long) length, fileLen - offset);
            byte[] buf = new byte[Math.min(256 * 1024, remaining)];
            long curOff = offset;
            while (remaining > 0) {
                int toRead = Math.min(buf.length, remaining);
                int r = raf.read(buf, 0, toRead);
                if (r <= 0) {
                    writer.sendFileChunk(reqId, curOff, true, new byte[0], 0);
                    break;
                }
                remaining -= r;
                boolean eof = (remaining == 0);
                writer.sendFileChunk(reqId, curOff, eof, buf, r);
                curOff += r;
            }
        }
    }

    public void handleWriteBegin(long reqId, String rawPath, boolean truncate, WireProtocol.Writer writer) {
        String path = normalizePath(rawPath);
        try {
            File f = new File(path);
            File parent = f.getParentFile();
            if (parent != null && !parent.exists()) {
                parent.mkdirs();
            }
            FileOutputStream fos = new FileOutputStream(f, !truncate);
            openWrites.put(reqId, new PendingWrite(path, fos));
        } catch (Exception e) {
            sendWriteAck(reqId, 0, e.getMessage(), writer);
        }
    }

    public void handleIncomingFileChunk(long reqId, boolean eof, byte[] data, int off, int len, WireProtocol.Writer writer) {
        PendingWrite pw = openWrites.get(reqId);
        if (pw == null) return;
        try {
            if (len > 0) {
                pw.fos.write(data, off, len);
                pw.written += len;
            }
            if (eof) {
                openWrites.remove(reqId);
                pw.fos.flush();
                pw.fos.close();
                sendWriteAck(reqId, pw.written, null, writer);
            }
        } catch (Exception e) {
            openWrites.remove(reqId);
            try { pw.fos.close(); } catch (Exception ignored) {}
            sendWriteAck(reqId, pw.written, e.getMessage(), writer);
        }
    }

    private static void sendWriteAck(long reqId, long bytesWritten, String error, WireProtocol.Writer writer) {
        try {
            JSONObject ack = new JSONObject();
            ack.put("type", "fs_write_ack");
            ack.put("req_id", reqId);
            ack.put("bytes_written", bytesWritten);
            if (error != null) ack.put("error", error);
            writer.sendJson(ack);
        } catch (Exception ignored) {
        }
    }

    public void handleMutate(long reqId, String op, String rawPath, String rawTarget, WireProtocol.Writer writer) throws Exception {
        String path = normalizePath(rawPath);
        File f = new File(path);
        boolean ok = false;
        String err = null;
        try {
            if ("mkdir".equals(op)) {
                ok = f.exists() || f.mkdirs();
            } else if ("delete".equals(op)) {
                ok = deleteRecursive(f);
            } else if ("rename".equals(op) && rawTarget != null) {
                File dst = new File(normalizePath(rawTarget));
                ok = f.renameTo(dst);
            }
        } catch (Exception e) {
            err = e.getMessage();
        }
        JSONObject resp = new JSONObject();
        resp.put("type", "fs_mutate_response");
        resp.put("req_id", reqId);
        resp.put("ok", ok);
        if (!ok && err == null) err = "Filesystem operation failed";
        if (err != null) resp.put("error", err);
        writer.sendJson(resp);
    }

    private static boolean deleteRecursive(File f) {
        if (f.isDirectory()) {
            File[] children = f.listFiles();
            if (children != null) {
                for (File c : children) deleteRecursive(c);
            }
        }
        return f.delete();
    }

    public void handleThumbnail(long reqId, String rawPath, int maxDim, WireProtocol.Writer writer) throws Exception {
        String path = normalizePath(rawPath);
        JSONObject resp = new JSONObject();
        resp.put("type", "fs_thumbnail_response");
        resp.put("req_id", reqId);
        try {
            BitmapFactory.Options bounds = new BitmapFactory.Options();
            bounds.inJustDecodeBounds = true;
            BitmapFactory.decodeFile(path, bounds);
            if (bounds.outWidth > 0 && bounds.outHeight > 0) {
                int dim = Math.max(64, maxDim);
                int sample = 1;
                while ((bounds.outWidth / sample) > dim * 2 || (bounds.outHeight / sample) > dim * 2) {
                    sample *= 2;
                }
                BitmapFactory.Options decodeOpts = new BitmapFactory.Options();
                decodeOpts.inSampleSize = sample;
                Bitmap bmp = BitmapFactory.decodeFile(path, decodeOpts);
                if (bmp != null) {
                    ByteArrayOutputStream bos = new ByteArrayOutputStream();
                    bmp.compress(Bitmap.CompressFormat.JPEG, 78, bos);
                    bmp.recycle();
                    resp.put("jpeg_b64", Base64.encodeToString(bos.toByteArray(), Base64.NO_WRAP));
                }
            }
        } catch (Throwable ignored) {
        }
        writer.sendJson(resp);
    }

    public void handleStorageAnalyze(long reqId, String rawRoot, WireProtocol.Writer writer) throws Exception {
        String rootPath = normalizePath(rawRoot);
        File root = new File(rootPath);
        StatFs stat = new StatFs(root.exists() ? root.getAbsolutePath() : DEFAULT_ROOT);
        long totalBytes = stat.getTotalBytes();
        long freeBytes = stat.getAvailableBytes();

        Map<String, Long> categories = new HashMap<>();
        categories.put("Photos & Images", 0L);
        categories.put("Videos", 0L);
        categories.put("Audio & Music", 0L);
        categories.put("Documents & Archives", 0L);
        categories.put("APK Packages", 0L);
        categories.put("Other Files", 0L);

        List<File> largeFiles = new ArrayList<>();
        scanStorageTree(root, 0, categories, largeFiles);

        Collections.sort(largeFiles, Comparator.comparingLong(File::length).reversed());
        JSONArray catArr = new JSONArray();
        for (Map.Entry<String, Long> e : categories.entrySet()) {
            JSONObject c = new JSONObject();
            c.put("category", e.getKey());
            c.put("bytes", e.getValue());
            catArr.put(c);
        }

        JSONArray topArr = new JSONArray();
        int limit = Math.min(30, largeFiles.size());
        for (int i = 0; i < limit; i++) {
            File f = largeFiles.get(i);
            JSONObject item = new JSONObject();
            item.put("path", f.getAbsolutePath());
            item.put("bytes", f.length());
            item.put("modified_ms", f.lastModified());
            topArr.put(item);
        }

        JSONObject resp = new JSONObject();
        resp.put("type", "storage_analyze_response");
        resp.put("req_id", reqId);
        resp.put("total_bytes", totalBytes);
        resp.put("free_bytes", freeBytes);
        resp.put("categories", catArr);
        resp.put("largest_files", topArr);
        writer.sendJson(resp);
    }

    private static void scanStorageTree(File dir, int depth, Map<String, Long> cats, List<File> large) {
        if (depth > 6 || dir == null) return;
        File[] list = dir.listFiles();
        if (list == null) return;
        for (File f : list) {
            String name = f.getName();
            if ("Android".equals(name) && depth == 0) continue; // skip restricted /sdcard/Android/data tree
            if (f.isDirectory()) {
                scanStorageTree(f, depth + 1, cats, large);
            } else {
                long len = f.length();
                String cat = classifyExt(name.toLowerCase(Locale.ROOT));
                cats.put(cat, cats.get(cat) + len);
                if (len >= 5L * 1024 * 1024) {
                    large.add(f);
                }
            }
        }
    }

    private static String classifyExt(String lower) {
        if (lower.endsWith(".jpg") || lower.endsWith(".jpeg") || lower.endsWith(".png")
                || lower.endsWith(".webp") || lower.endsWith(".heic") || lower.endsWith(".gif") || lower.endsWith(".dng")) {
            return "Photos & Images";
        }
        if (lower.endsWith(".mp4") || lower.endsWith(".mkv") || lower.endsWith(".mov")
                || lower.endsWith(".avi") || lower.endsWith(".webm")) {
            return "Videos";
        }
        if (lower.endsWith(".mp3") || lower.endsWith(".flac") || lower.endsWith(".wav")
                || lower.endsWith(".m4a") || lower.endsWith(".ogg") || lower.endsWith(".opus")) {
            return "Audio & Music";
        }
        if (lower.endsWith(".apk") || lower.endsWith(".apks") || lower.endsWith(".xapk") || lower.endsWith(".apkm")) {
            return "APK Packages";
        }
        if (lower.endsWith(".pdf") || lower.endsWith(".zip") || lower.endsWith(".7z")
                || lower.endsWith(".docx") || lower.endsWith(".xlsx") || lower.endsWith(".pptx") || lower.endsWith(".txt")) {
            return "Documents & Archives";
        }
        return "Other Files";
    }

    public void handleListApps(boolean includeIcons, WireProtocol.Writer writer) throws Exception {
        JSONArray appsArr = new JSONArray();
        if (systemContext != null) {
            PackageManager pm = systemContext.getPackageManager();
            Intent mainIntent = new Intent(Intent.ACTION_MAIN, null);
            mainIntent.addCategory(Intent.CATEGORY_LAUNCHER);
            List<ResolveInfo> resolved = pm.queryIntentActivities(mainIntent, 0);
            for (ResolveInfo ri : resolved) {
                if (ri.activityInfo == null) continue;
                String pkg = ri.activityInfo.packageName;
                String cls = ri.activityInfo.name;
                String label = ri.loadLabel(pm).toString();
                boolean isSys = (ri.activityInfo.applicationInfo.flags & ApplicationInfo.FLAG_SYSTEM) != 0;
                String ver = "";
                try {
                    PackageInfo pi = pm.getPackageInfo(pkg, 0);
                    ver = pi.versionName != null ? pi.versionName : "";
                } catch (Exception ignored) {}

                JSONObject app = new JSONObject();
                app.put("package_name", pkg);
                app.put("label", label);
                app.put("launch_activity", pkg + "/" + cls);
                app.put("version_name", ver);
                app.put("is_system", isSys);
                if (includeIcons) {
                    try {
                        Drawable d = ri.loadIcon(pm);
                        Bitmap bmp = Bitmap.createBitmap(72, 72, Bitmap.Config.ARGB_8888);
                        Canvas canvas = new Canvas(bmp);
                        d.setBounds(0, 0, 72, 72);
                        d.draw(canvas);
                        ByteArrayOutputStream bos = new ByteArrayOutputStream();
                        bmp.compress(Bitmap.CompressFormat.PNG, 90, bos);
                        bmp.recycle();
                        app.put("icon_png_b64", Base64.encodeToString(bos.toByteArray(), Base64.NO_WRAP));
                    } catch (Throwable ignored) {}
                }
                appsArr.put(app);
            }
        }
        JSONObject resp = new JSONObject();
        resp.put("type", "list_apps_response");
        resp.put("apps", appsArr);
        writer.sendJson(resp);
    }
}
