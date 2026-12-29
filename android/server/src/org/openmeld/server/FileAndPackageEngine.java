package org.openmeld.server;

import android.app.usage.StorageStats;
import android.app.usage.StorageStatsManager;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ActivityInfo;
import android.content.pm.ApplicationInfo;
import android.content.pm.LauncherActivityInfo;
import android.content.pm.LauncherApps;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.BitmapShader;
import android.graphics.BlurMaskFilter;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.Rect;
import android.graphics.Shader;
import android.graphics.drawable.AdaptiveIconDrawable;
import android.graphics.drawable.BitmapDrawable;
import android.graphics.drawable.Drawable;
import android.os.Process;
import android.os.StatFs;
import android.os.UserHandle;
import android.os.UserManager;
import android.os.storage.StorageManager;
import android.util.Base64;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.RandomAccessFile;
import java.lang.reflect.Method;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;

/**
 * Handles File Explorer / Finder Cloud Files RPCs, thumbnails, Storage Space Analysis
 * (`StorageStatsManager` per-app `app_bytes, data_bytes, cache_bytes` + directory categories),
 * and launchable application enumeration (`AdaptiveIconDrawable` safe-inset PNG icons + `is_game`).
 */
public final class FileAndPackageEngine {
    private static final String DEFAULT_ROOT = "/storage/emulated/0";
    private static final int APP_ICON_TARGET_PX = 96;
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

    private static final class AppStatRow {
        final String packageName;
        final String label;
        final long appBytes;
        final long dataBytes;
        final long cacheBytes;

        AppStatRow(String packageName, String label, long appBytes, long dataBytes, long cacheBytes) {
            this.packageName = packageName;
            this.label = label;
            this.appBytes = appBytes;
            this.dataBytes = dataBytes;
            this.cacheBytes = cacheBytes;
        }

        long totalBytes() {
            return appBytes + dataBytes + cacheBytes;
        }
    }

    private static final class DiscoveredApp {
        final String packageName;
        final String label;
        final String launchActivity;
        final String versionName;
        final boolean isSystem;
        final boolean isGame;
        final Drawable iconDrawable;

        DiscoveredApp(
                String packageName,
                String label,
                String launchActivity,
                String versionName,
                boolean isSystem,
                boolean isGame,
                Drawable iconDrawable) {
            this.packageName = packageName;
            this.label = label;
            this.launchActivity = launchActivity;
            this.versionName = versionName;
            this.isSystem = isSystem;
            this.isGame = isGame;
            this.iconDrawable = iconDrawable;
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

    /**
     * Storage Space Analyzer (`StorageMain.java` parity):
     * Combines `StorageStatsManager` volume & per-app (`app_bytes, data_bytes, cache_bytes`) statistics
     * with Media/Download directory categorization and top largest files.
     */
    public void handleStorageAnalyze(long reqId, String rawRoot, WireProtocol.Writer writer) throws Exception {
        String rootPath = normalizePath(rawRoot);
        File root = new File(rootPath);
        StatFs stat = new StatFs(root.exists() ? root.getAbsolutePath() : DEFAULT_ROOT);
        long totalBytes = stat.getTotalBytes();
        long freeBytes = stat.getAvailableBytes();

        List<AppStatRow> appRows = new ArrayList<>();
        long sumAllAppBytes = 0L;

        if (systemContext != null && DEFAULT_ROOT.equals(rootPath)) {
            try {
                StorageStatsManager ssm = systemContext.getSystemService(StorageStatsManager.class);
                PackageManager pm = systemContext.getPackageManager();
                if (ssm != null && pm != null) {
                    UUID defaultUuid = StorageManager.UUID_DEFAULT;
                    try {
                        long ssmTotal = ssm.getTotalBytes(defaultUuid);
                        long ssmFree = ssm.getFreeBytes(defaultUuid);
                        if (ssmTotal > 0L) {
                            totalBytes = ssmTotal;
                            freeBytes = ssmFree;
                        }
                    } catch (Throwable ignored) {
                    }

                    UserHandle userZero = resolveUserHandleZero();
                    List<ApplicationInfo> installed = queryInstalledApplicationsForUserZero(pm);
                    if (installed != null) {
                        for (ApplicationInfo ai : installed) {
                            if (ai == null || ai.packageName == null) continue;
                            if (ai.storageUuid != null && !defaultUuid.equals(ai.storageUuid)) {
                                continue;
                            }
                            try {
                                StorageStats st = ssm.queryStatsForPackage(defaultUuid, ai.packageName, userZero);
                                if (st == null) continue;
                                long pkgApp = Math.max(0L, st.getAppBytes());
                                long pkgCache = Math.max(0L, st.getCacheBytes());
                                // AOSP StorageStats.getDataBytes() includes cacheBytes; subtract to avoid double-counting!
                                long pkgData = Math.max(0L, st.getDataBytes() - pkgCache);
                                long pkgTotal = pkgApp + pkgData + pkgCache;
                                if (pkgTotal <= 0L) continue;
                                sumAllAppBytes += pkgTotal;

                                CharSequence lblCs = ai.loadLabel(pm);
                                String label = (lblCs != null && lblCs.length() > 0)
                                        ? lblCs.toString().trim()
                                        : ai.packageName;
                                appRows.add(new AppStatRow(ai.packageName, label, pkgApp, pkgData, pkgCache));
                            } catch (Throwable ignored) {
                            }
                        }
                    }
                }
            } catch (Throwable ignored) {
            }
        }

        appRows.sort((a, b) -> Long.compare(b.totalBytes(), a.totalBytes()));

        Map<String, Long> categories = new LinkedHashMap<>();
        if (sumAllAppBytes > 0L) {
            categories.put("Apps & App Data", sumAllAppBytes);
        }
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
        int fileLimit = Math.min(50, largeFiles.size());
        for (int i = 0; i < fileLimit; i++) {
            File f = largeFiles.get(i);
            JSONObject item = new JSONObject();
            item.put("path", f.getAbsolutePath());
            item.put("bytes", f.length());
            item.put("modified_ms", f.lastModified());
            topArr.put(item);
        }

        JSONArray appStatsArr = new JSONArray();
        int appLimit = Math.min(120, appRows.size());
        for (int i = 0; i < appLimit; i++) {
            AppStatRow row = appRows.get(i);
            JSONObject item = new JSONObject();
            item.put("package_name", row.packageName);
            item.put("label", row.label);
            item.put("app_bytes", row.appBytes);
            item.put("data_bytes", row.dataBytes);
            item.put("cache_bytes", row.cacheBytes);
            appStatsArr.put(item);
        }

        JSONObject resp = new JSONObject();
        resp.put("type", "storage_analyze_response");
        resp.put("req_id", reqId);
        resp.put("total_bytes", totalBytes);
        resp.put("free_bytes", freeBytes);
        resp.put("categories", catArr);
        resp.put("largest_files", topArr);
        resp.put("app_stats", appStatsArr);
        writer.sendJson(resp);
    }

    @SuppressWarnings("unchecked")
    private static List<ApplicationInfo> queryInstalledApplicationsForUserZero(PackageManager pm) {
        try {
            Method asUser = PackageManager.class.getMethod("getInstalledApplicationsAsUser", int.class, int.class);
            Object list = asUser.invoke(pm, 0, 0);
            if (list instanceof List) {
                return (List<ApplicationInfo>) list;
            }
        } catch (Throwable ignored) {
        }
        try {
            return pm.getInstalledApplications(0);
        } catch (Throwable ignored) {
            return Collections.emptyList();
        }
    }

    private static UserHandle resolveUserHandleZero() {
        try {
            Method ofMethod = UserHandle.class.getMethod("of", int.class);
            Object uh = ofMethod.invoke(null, 0);
            if (uh instanceof UserHandle) {
                return (UserHandle) uh;
            }
        } catch (Throwable ignored) {
        }
        return UserHandle.getUserHandleForUid(0);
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
                if (len >= 1024L * 1024L) { // >= 1 MB candidate for top-50 largest files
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

    @SuppressWarnings("deprecation")
    private static boolean isGameApplication(ApplicationInfo ai) {
        if (ai == null) return false;
        if (ai.category == ApplicationInfo.CATEGORY_GAME) {
            return true;
        }
        return (ai.flags & ApplicationInfo.FLAG_IS_GAME) != 0;
    }

    /**
     * Enumerates launchable applications across active user profiles (`LaunchableAppsMain` parity),
     * tagging `is_game` (`CATEGORY_GAME` / `FLAG_IS_GAME`) and rendering `AdaptiveIconDrawable`
     * safe-inset normalized PNG icons when `includeIcons` is true.
     */
    public void handleListApps(boolean includeIcons, WireProtocol.Writer writer) throws Exception {
        Map<String, DiscoveredApp> byPkg = new LinkedHashMap<>();
        if (systemContext != null) {
            PackageManager pm = systemContext.getPackageManager();
            int densityDpi = systemContext.getResources().getDisplayMetrics().densityDpi;

            // Tier 1: LauncherApps across user profiles (matches LaunchableAppsMain.n())
            try {
                LauncherApps launcherApps = systemContext.getSystemService(LauncherApps.class);
                if (launcherApps != null) {
                    List<UserHandle> profiles = new ArrayList<>();
                    try {
                        UserManager um = systemContext.getSystemService(UserManager.class);
                        if (um != null && um.getUserProfiles() != null && !um.getUserProfiles().isEmpty()) {
                            profiles.addAll(um.getUserProfiles());
                        }
                    } catch (Throwable ignored) {
                    }
                    if (profiles.isEmpty()) {
                        profiles.add(resolveUserHandleZero());
                        if (!profiles.contains(Process.myUserHandle())) {
                            profiles.add(Process.myUserHandle());
                        }
                    }
                    for (UserHandle uh : profiles) {
                        List<LauncherActivityInfo> activities = launcherApps.getActivityList(null, uh);
                        if (activities == null) continue;
                        for (LauncherActivityInfo lai : activities) {
                            if (lai == null) continue;
                            ApplicationInfo ai = lai.getApplicationInfo();
                            ComponentName cn = lai.getComponentName();
                            if (ai == null || cn == null || ai.packageName == null || ai.packageName.isEmpty()) {
                                continue;
                            }
                            if (byPkg.containsKey(ai.packageName)) {
                                continue;
                            }
                            CharSequence lblCs = lai.getLabel();
                            String label = (lblCs != null && lblCs.length() > 0)
                                    ? lblCs.toString().trim()
                                    : ai.packageName;
                            boolean isSys = ((ai.flags & ApplicationInfo.FLAG_SYSTEM) != 0)
                                    || ((ai.flags & ApplicationInfo.FLAG_UPDATED_SYSTEM_APP) != 0);
                            boolean isGame = isGameApplication(ai);
                            String ver = "";
                            try {
                                PackageInfo pi = pm.getPackageInfo(ai.packageName, 0);
                                if (pi != null && pi.versionName != null) ver = pi.versionName;
                            } catch (Throwable ignored) {
                            }
                            Drawable icon = includeIcons ? safeLoadLauncherIcon(lai, pm, ai, densityDpi) : null;
                            byPkg.put(ai.packageName, new DiscoveredApp(
                                    ai.packageName,
                                    label,
                                    cn.getPackageName() + "/" + cn.getClassName(),
                                    ver,
                                    isSys,
                                    isGame,
                                    icon));
                        }
                    }
                }
            } catch (Throwable ignored) {
            }

            // Tier 2 Fallback: PackageManager.queryIntentActivities(ACTION_MAIN + CATEGORY_LAUNCHER)
            if (byPkg.isEmpty() && pm != null) {
                Intent mainIntent = new Intent(Intent.ACTION_MAIN, null);
                mainIntent.addCategory(Intent.CATEGORY_LAUNCHER);
                List<ResolveInfo> resolved = pm.queryIntentActivities(mainIntent, 0);
                if (resolved != null) {
                    for (ResolveInfo ri : resolved) {
                        ActivityInfo actInfo = ri != null ? ri.activityInfo : null;
                        ApplicationInfo ai = actInfo != null ? actInfo.applicationInfo : null;
                        if (actInfo == null || ai == null || actInfo.packageName == null) continue;
                        String pkg = actInfo.packageName;
                        if (byPkg.containsKey(pkg)) continue;
                        CharSequence lblCs = ri.loadLabel(pm);
                        String label = (lblCs != null && lblCs.length() > 0) ? lblCs.toString().trim() : pkg;
                        boolean isSys = ((ai.flags & ApplicationInfo.FLAG_SYSTEM) != 0)
                                || ((ai.flags & ApplicationInfo.FLAG_UPDATED_SYSTEM_APP) != 0);
                        boolean isGame = isGameApplication(ai);
                        String ver = "";
                        try {
                            PackageInfo pi = pm.getPackageInfo(pkg, 0);
                            if (pi != null && pi.versionName != null) ver = pi.versionName;
                        } catch (Throwable ignored) {
                        }
                        Drawable icon = null;
                        if (includeIcons) {
                            try { icon = ri.loadIcon(pm); } catch (Throwable ignored) {}
                        }
                        byPkg.put(pkg, new DiscoveredApp(
                                pkg,
                                label,
                                pkg + "/" + actInfo.name,
                                ver,
                                isSys,
                                isGame,
                                icon));
                    }
                }
            }
        }

        List<DiscoveredApp> sorted = new ArrayList<>(byPkg.values());
        sorted.sort((a, b) -> a.label.compareToIgnoreCase(b.label));

        JSONArray appsArr = new JSONArray();
        for (DiscoveredApp item : sorted) {
            JSONObject app = new JSONObject();
            app.put("package_name", item.packageName);
            app.put("label", item.label);
            app.put("launch_activity", item.launchActivity);
            app.put("version_name", item.versionName);
            app.put("is_system", item.isSystem);
            app.put("is_game", item.isGame);
            if (includeIcons && item.iconDrawable != null) {
                byte[] png = renderNormalizedIconPng(item.iconDrawable, APP_ICON_TARGET_PX);
                if (png != null && png.length > 0) {
                    app.put("icon_png_b64", Base64.encodeToString(png, Base64.NO_WRAP));
                }
            }
            appsArr.put(app);
        }

        JSONObject resp = new JSONObject();
        resp.put("type", "list_apps_response");
        resp.put("apps", appsArr);
        writer.sendJson(resp);
    }

    private static Drawable safeLoadLauncherIcon(
            LauncherActivityInfo lai,
            PackageManager pm,
            ApplicationInfo ai,
            int densityDpi) {
        try {
            ActivityInfo actInfo = pm.getActivityInfo(lai.getComponentName(), 0);
            int iconRes = actInfo.getIconResource();
            if (iconRes != 0) {
                Drawable d = pm.getResourcesForApplication(actInfo.applicationInfo)
                        .getDrawableForDensity(iconRes, densityDpi, null);
                if (d != null) return d;
            }
        } catch (Throwable ignored) {
        }
        try {
            Drawable d = lai.getIcon(densityDpi);
            if (d != null) return d;
        } catch (Throwable ignored) {
        }
        try {
            return pm.getApplicationIcon(ai);
        } catch (Throwable ignored) {
            return null;
        }
    }

    /**
     * 1:1 port of `LaunchableAppsMain.b(Drawable)` normalized to `targetSizePx`:
     * Renders `AdaptiveIconDrawable` using `AdaptiveIconDrawable.getExtraInsetFraction()` safe-inset bounds
     * inside a clean anti-aliased circular mask with subtle ambient/key shadow, or scales legacy
     * `BitmapDrawable` / `Drawable` icons without clipping.
     */
    public static byte[] renderNormalizedIconPng(Drawable drawable, int targetSizePx) {
        if (drawable == null) return null;
        int outSize = Math.max(48, targetSizePx);
        Bitmap outBitmap = null;
        try {
            if (drawable instanceof AdaptiveIconDrawable) {
                AdaptiveIconDrawable aid = (AdaptiveIconDrawable) drawable;
                outBitmap = Bitmap.createBitmap(outSize, outSize, Bitmap.Config.ARGB_8888);
                Canvas outCanvas = new Canvas(outBitmap);

                float padFloat = 0.035f * outSize;
                int pad = (int) Math.ceil(padFloat);
                int innerSize = Math.max(1, outSize - pad - pad);
                float radius = innerSize / 2.0f;

                Path circlePath = new Path();
                circlePath.addCircle(radius, radius, radius, Path.Direction.CW);

                Bitmap layerBmp = Bitmap.createBitmap(innerSize, innerSize, Bitmap.Config.ARGB_8888);
                Canvas layerCanvas = new Canvas(layerBmp);
                layerCanvas.drawColor(0xFF000000);

                int extraInset = Math.round(AdaptiveIconDrawable.getExtraInsetFraction() * innerSize);
                Rect layerBounds = new Rect(-extraInset, -extraInset, innerSize + extraInset, innerSize + extraInset);

                Drawable bg = aid.getBackground();
                if (bg != null) {
                    Rect saved = bg.copyBounds();
                    bg.setBounds(layerBounds);
                    bg.draw(layerCanvas);
                    bg.setBounds(saved);
                }
                Drawable fg = aid.getForeground();
                if (fg != null) {
                    Rect saved = fg.copyBounds();
                    fg.setBounds(layerBounds);
                    fg.draw(layerCanvas);
                    fg.setBounds(saved);
                }

                Path shadowPath = new Path(circlePath);
                shadowPath.offset(pad, pad);
                Paint shadowPaint = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.DITHER_FLAG);
                shadowPaint.setColor(0xFF000000);
                shadowPaint.setMaskFilter(new BlurMaskFilter(Math.max(1.0f, padFloat), BlurMaskFilter.Blur.NORMAL));
                shadowPaint.setAlpha(25);
                outCanvas.drawPath(shadowPath, shadowPaint);

                int save1 = outCanvas.save();
                shadowPaint.setAlpha(7);
                outCanvas.translate(0.0f, outSize * 0.020833334f);
                outCanvas.drawPath(shadowPath, shadowPaint);
                outCanvas.restoreToCount(save1);

                Paint shaderPaint = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.FILTER_BITMAP_FLAG | Paint.DITHER_FLAG);
                shaderPaint.setShader(new BitmapShader(layerBmp, Shader.TileMode.CLAMP, Shader.TileMode.CLAMP));
                int save2 = outCanvas.save();
                outCanvas.translate(pad, pad);
                outCanvas.drawPath(circlePath, shaderPaint);
                outCanvas.restoreToCount(save2);

                layerBmp.recycle();
            } else if (drawable instanceof BitmapDrawable && ((BitmapDrawable) drawable).getBitmap() != null) {
                Bitmap src = ((BitmapDrawable) drawable).getBitmap();
                if (src.getWidth() == outSize && src.getHeight() == outSize) {
                    ByteArrayOutputStream bos = new ByteArrayOutputStream();
                    src.compress(Bitmap.CompressFormat.PNG, 92, bos);
                    return bos.toByteArray();
                }
                outBitmap = Bitmap.createScaledBitmap(src, outSize, outSize, true);
            } else {
                outBitmap = Bitmap.createBitmap(outSize, outSize, Bitmap.Config.ARGB_8888);
                Canvas canvas = new Canvas(outBitmap);
                drawable.setBounds(0, 0, outSize, outSize);
                drawable.draw(canvas);
            }

            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            outBitmap.compress(Bitmap.CompressFormat.PNG, 92, bos);
            return bos.toByteArray();
        } catch (Throwable ignored) {
            return null;
        } finally {
            if (outBitmap != null) {
                try { outBitmap.recycle(); } catch (Throwable ignored) {}
            }
        }
    }
}
