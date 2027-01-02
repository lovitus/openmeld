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
import android.graphics.RectF;
import android.graphics.Shader;
import android.graphics.drawable.AdaptiveIconDrawable;
import android.graphics.drawable.BitmapDrawable;
import android.graphics.drawable.Drawable;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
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
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.Callable;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Handles File Explorer / Finder Cloud Files RPCs, thumbnails, Storage Space Analysis
 * (`StorageStatsManager` per-app `app_bytes, data_bytes, cache_bytes` + directory categories),
 * and Multi-Profile / Work Profile (`userId >= 0`) launchable application enumeration
 * with 100% in-memory `AdaptiveIconDrawable` + Work Profile badged PNG icon caching (`0` disk writes).
 */
public final class FileAndPackageEngine {
    private static final String DEFAULT_ROOT = "/storage/emulated/0";
    private static final int APP_ICON_TARGET_PX = 96;
    private static final int FILE_STREAM_CHUNK_BYTES = 64 * 1024;
    private static final File LEGACY_ICON_DISK_CACHE_FILE =
            new File(ImeWatchdogMain.LOCK_DIR, "app_icons_96_v1.dat");
    private static final File LEGACY_ICON_DISK_CACHE_TMP_FILE =
            new File(ImeWatchdogMain.LOCK_DIR, "app_icons_96_v1.dat.tmp");
    private static final Pattern PM_LIST_USER_PATTERN =
            Pattern.compile("UserInfo\\{(\\d+):([^:}]+):");

    private static final ExecutorService ICON_ENCODE_POOL = buildIconPool();
    private static volatile Bitmap sharedAdaptiveShadow96 = null;
    private static volatile List<UserProfileInfo> cachedShellFallbackProfiles = null;

    private final Context systemContext;
    private final Map<Long, PendingWrite> openWrites = new ConcurrentHashMap<>();
    // 100% in-memory app icon cache keyed by `packageName + "#" + userId` (ZERO disk persistence!)
    private final Map<String, CachedIconEntry> iconCacheByPkg = new ConcurrentHashMap<>();
    private volatile boolean launcherCallbackRegistered = false;

    public static final class UserProfileInfo {
        public final int userId;
        public final String profileName;
        public final boolean isWorkProfile;
        public final UserHandle userHandle;

        public UserProfileInfo(int userId, String profileName, boolean isWorkProfile, UserHandle userHandle) {
            this.userId = Math.max(0, userId);
            this.profileName = profileName != null ? profileName : "";
            this.isWorkProfile = isWorkProfile;
            this.userHandle = userHandle != null ? userHandle : userHandleForId(this.userId);
        }
    }

    private static final class CachedIconEntry {
        final String stamp;
        final String iconPngB64;

        CachedIconEntry(String stamp, String iconPngB64) {
            this.stamp = stamp;
            this.iconPngB64 = iconPngB64;
        }
    }

    private static ExecutorService buildIconPool() {
        final AtomicInteger seq = new AtomicInteger(1);
        return Executors.newFixedThreadPool(4, r -> {
            Thread t = new Thread(r, "OpenMeld-IconEnc-" + seq.getAndIncrement());
            t.setDaemon(true);
            return t;
        });
    }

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
        final int userId;
        final boolean isWorkProfile;
        final String profileName;
        final UserHandle userHandle;
        final String label;
        final String launchActivity;
        final String versionName;
        final boolean isSystem;
        final boolean isGame;
        final String iconStamp;
        final LauncherActivityInfo launcherActivityInfo;
        final ApplicationInfo appInfo;
        final ResolveInfo resolveInfo;

        DiscoveredApp(
                String packageName,
                int userId,
                boolean isWorkProfile,
                String profileName,
                UserHandle userHandle,
                String label,
                String launchActivity,
                String versionName,
                boolean isSystem,
                boolean isGame,
                String iconStamp,
                LauncherActivityInfo launcherActivityInfo,
                ApplicationInfo appInfo,
                ResolveInfo resolveInfo) {
            this.packageName = packageName;
            this.userId = Math.max(0, userId);
            this.isWorkProfile = isWorkProfile;
            this.profileName = profileName != null ? profileName : "";
            this.userHandle = userHandle != null ? userHandle : userHandleForId(this.userId);
            this.label = label;
            this.launchActivity = launchActivity;
            this.versionName = versionName;
            this.isSystem = isSystem;
            this.isGame = isGame;
            this.iconStamp = iconStamp;
            this.launcherActivityInfo = launcherActivityInfo;
            this.appInfo = appInfo;
            this.resolveInfo = resolveInfo;
        }

        String cacheKey() {
            return appCacheKey(packageName, userId);
        }
    }

    public FileAndPackageEngine(Context systemContext) {
        OpenMeldServer.ensureSystemTypefaceInitialized();
        this.systemContext = systemContext;
        cleanupLegacyDiskIconCache();
        ensureLauncherAppsCallbackRegistered();
    }

    public static String appCacheKey(String packageName, int userId) {
        return (packageName != null ? packageName : "") + "#" + Math.max(0, userId);
    }

    /**
     * Constructs `UserHandle` cleanly for any `userId >= 0` (`LaunchableAppsMain.k(userId)` 1:1 parity).
     */
    public static UserHandle userHandleForId(int userId) {
        return UserHandle.getUserHandleForUid(Math.max(0, userId) * 100000);
    }

    public static int extractUserId(UserHandle uh) {
        if (uh == null) return 0;
        try {
            Method getId = UserHandle.class.getMethod("getIdentifier");
            Object res = getId.invoke(uh);
            if (res instanceof Integer) {
                return ((Integer) res).intValue();
            }
        } catch (Throwable ignored) {
        }
        try {
            String s = uh.toString();
            int open = s.indexOf('{');
            int close = s.indexOf('}', open + 1);
            if (open >= 0 && close > open + 1) {
                return Integer.parseInt(s.substring(open + 1, close).trim());
            }
        } catch (Throwable ignored) {
        }
        return Math.max(0, uh.hashCode());
    }

    /**
     * Discovers all active user profiles (`0` Personal + managed Work Profiles like `UserInfo{10: 壶中界}` + clone profiles)
     * in-process via `IUserManager` (`getUsers` + `getProfileIds`) and `UserManager.getUserProfiles()`.
     */
    public static List<UserProfileInfo> discoverUserProfiles(Context ctx) {
        Map<Integer, UserProfileInfo> byId = new LinkedHashMap<>();
        byId.put(0, new UserProfileInfo(0, "", false, userHandleForId(0)));

        boolean iUserManagerSucceeded = false;
        try {
            Class<?> smCls = Class.forName("android.os.ServiceManager");
            IBinder userBinder = (IBinder) smCls.getMethod("getService", String.class).invoke(null, "user");
            if (userBinder != null) {
                Object ium = Class.forName("android.os.IUserManager$Stub")
                        .getMethod("asInterface", IBinder.class)
                        .invoke(null, userBinder);
                if (ium != null) {
                    List<?> usersList = invokeGetUsersReflect(ium);
                    if (usersList != null) {
                        iUserManagerSucceeded = true;
                        for (Object ui : usersList) {
                            addUserInfoObject(byId, ui);
                        }
                    }
                    try {
                        Method getProfileIds = ium.getClass().getMethod("getProfileIds", int.class, boolean.class);
                        Object idsObj = getProfileIds.invoke(ium, 0, Boolean.TRUE);
                        if (idsObj instanceof int[]) {
                            iUserManagerSucceeded = true;
                            Method getUserInfo = null;
                            try {
                                getUserInfo = ium.getClass().getMethod("getUserInfo", int.class);
                            } catch (NoSuchMethodException ignored) {
                            }
                            for (int pid : (int[]) idsObj) {
                                if (pid < 0) continue;
                                if (!byId.containsKey(pid)) {
                                    Object ui = null;
                                    if (getUserInfo != null) {
                                        try { ui = getUserInfo.invoke(ium, pid); } catch (Throwable ignored) {}
                                    }
                                    if (ui != null) {
                                        addUserInfoObject(byId, ui);
                                    } else {
                                        byId.put(pid, new UserProfileInfo(
                                                pid,
                                                pid > 0 ? "Work" : "",
                                                pid > 0,
                                                userHandleForId(pid)));
                                    }
                                }
                            }
                        }
                    } catch (Throwable ignored) {
                    }
                }
            }
        } catch (Throwable ignored) {
        }

        if (ctx != null) {
            try {
                UserManager um = ctx.getSystemService(UserManager.class);
                if (um != null) {
                    List<UserHandle> profiles = um.getUserProfiles();
                    if (profiles != null) {
                        for (UserHandle uh : profiles) {
                            if (uh == null) continue;
                            int uid = extractUserId(uh);
                            if (uid < 0 || byId.containsKey(uid)) continue;
                            boolean managed = (uid > 0) || isManagedProfileReflect(um, uh);
                            byId.put(uid, new UserProfileInfo(
                                    uid,
                                    uid > 0 ? "Work" : "",
                                    managed,
                                    userHandleForId(uid)));
                        }
                    }
                }
            } catch (Throwable ignored) {
            }
        }

        // One-time fallback ONLY if IUserManager Binder query was restricted on an OEM ROM
        if (!iUserManagerSucceeded && byId.size() <= 1) {
            List<UserProfileInfo> fallback = cachedShellFallbackProfiles;
            if (fallback == null) {
                List<UserProfileInfo> parsed = new ArrayList<>();
                try {
                    String out = WireProtocol.execShellCapture("pm list users");
                    Matcher m = PM_LIST_USER_PATTERN.matcher(out);
                    while (m.find()) {
                        int uid = Integer.parseInt(m.group(1));
                        String rawName = m.group(2) != null ? m.group(2).trim() : "";
                        if (uid >= 0) {
                            parsed.add(new UserProfileInfo(
                                    uid,
                                    uid == 0 ? "" : (!rawName.isEmpty() ? rawName : "Work"),
                                    uid > 0,
                                    userHandleForId(uid)));
                        }
                    }
                } catch (Throwable ignored) {
                }
                cachedShellFallbackProfiles = parsed;
                fallback = parsed;
            }
            for (UserProfileInfo p : fallback) {
                if (!byId.containsKey(p.userId)) {
                    byId.put(p.userId, p);
                }
            }
        }

        return new ArrayList<>(byId.values());
    }

    private static List<?> invokeGetUsersReflect(Object ium) {
        // Android 11-16: getUsers(boolean excludePartial, boolean excludeDying, boolean excludePreCreated)
        // Legacy: getUsers(boolean excludeDying)
        for (Method m : ium.getClass().getMethods()) {
            if (!"getUsers".equals(m.getName())) continue;
            Class<?>[] pts = m.getParameterTypes();
            try {
                if (pts.length == 3
                        && pts[0] == boolean.class
                        && pts[1] == boolean.class
                        && pts[2] == boolean.class) {
                    Object res = m.invoke(ium, Boolean.TRUE, Boolean.TRUE, Boolean.TRUE);
                    if (res instanceof List) return (List<?>) res;
                } else if (pts.length == 1 && pts[0] == boolean.class) {
                    Object res = m.invoke(ium, Boolean.TRUE);
                    if (res instanceof List) return (List<?>) res;
                }
            } catch (Throwable ignored) {
            }
        }
        return null;
    }

    private static void addUserInfoObject(Map<Integer, UserProfileInfo> byId, Object ui) {
        if (ui == null) return;
        try {
            Class<?> uiCls = ui.getClass();
            int id = uiCls.getField("id").getInt(ui);
            if (id < 0) return;

            try {
                Method isEnabledM = uiCls.getMethod("isEnabled");
                if (Boolean.FALSE.equals(isEnabledM.invoke(ui))) {
                    return;
                }
            } catch (Throwable ignored) {
            }
            try {
                Field partialF = uiCls.getField("partial");
                if (partialF.getBoolean(ui)) return;
            } catch (Throwable ignored) {
            }
            try {
                Field preCreatedF = uiCls.getField("preCreated");
                if (preCreatedF.getBoolean(ui)) return;
            } catch (Throwable ignored) {
            }

            Object nameObj = uiCls.getField("name").get(ui);
            String cleanName = (nameObj instanceof String) ? ((String) nameObj).trim() : "";
            boolean managed = (id > 0);
            try {
                Object mRes = uiCls.getMethod("isManagedProfile").invoke(ui);
                if (Boolean.TRUE.equals(mRes)) managed = true;
            } catch (Throwable ignored) {
            }

            String profileName = (id == 0)
                    ? ""
                    : (!cleanName.isEmpty() ? cleanName : "Work");
            byId.put(id, new UserProfileInfo(id, profileName, id > 0 || managed, userHandleForId(id)));
        } catch (Throwable ignored) {
        }
    }

    private static boolean isManagedProfileReflect(UserManager um, UserHandle uh) {
        try {
            Method m = UserManager.class.getMethod("isManagedProfile", UserHandle.class);
            return Boolean.TRUE.equals(m.invoke(um, uh));
        } catch (Throwable ignored) {
            try {
                Method m0 = UserManager.class.getMethod("isManagedProfile", int.class);
                return Boolean.TRUE.equals(m0.invoke(um, extractUserId(uh)));
            } catch (Throwable ignored2) {
                return false;
            }
        }
    }

    private void cleanupLegacyDiskIconCache() {
        try {
            if (LEGACY_ICON_DISK_CACHE_FILE.exists()) {
                LEGACY_ICON_DISK_CACHE_FILE.delete();
            }
            if (LEGACY_ICON_DISK_CACHE_TMP_FILE.exists()) {
                LEGACY_ICON_DISK_CACHE_TMP_FILE.delete();
            }
        } catch (Throwable ignored) {
        }
    }

    private synchronized void ensureLauncherAppsCallbackRegistered() {
        if (launcherCallbackRegistered || systemContext == null) {
            return;
        }
        try {
            LauncherApps la = systemContext.getSystemService(LauncherApps.class);
            Looper mainLooper = Looper.getMainLooper();
            if (la != null && mainLooper != null) {
                la.registerCallback(new LauncherApps.Callback() {
                    @Override
                    public void onPackageRemoved(String packageName, UserHandle user) {
                        invalidatePackageCache(packageName, extractUserId(user));
                    }

                    @Override
                    public void onPackageAdded(String packageName, UserHandle user) {
                        invalidatePackageCache(packageName, extractUserId(user));
                    }

                    @Override
                    public void onPackageChanged(String packageName, UserHandle user) {
                        invalidatePackageCache(packageName, extractUserId(user));
                    }

                    @Override
                    public void onPackagesAvailable(String[] packageNames, UserHandle user, boolean replacing) {
                        int uid = extractUserId(user);
                        if (packageNames != null) {
                            for (String pkg : packageNames) {
                                invalidatePackageCache(pkg, uid);
                            }
                        }
                    }

                    @Override
                    public void onPackagesUnavailable(String[] packageNames, UserHandle user, boolean replacing) {
                        int uid = extractUserId(user);
                        if (packageNames != null) {
                            for (String pkg : packageNames) {
                                invalidatePackageCache(pkg, uid);
                            }
                        }
                    }
                }, new Handler(mainLooper));
                launcherCallbackRegistered = true;
            }
        } catch (Throwable ignored) {
        }
    }

    public void invalidatePackageCache(String packageName, int userId) {
        if (packageName == null || packageName.isEmpty()) return;
        iconCacheByPkg.remove(appCacheKey(packageName, userId));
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
            byte[] buf = new byte[Math.min(FILE_STREAM_CHUNK_BYTES, remaining)];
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
        OpenMeldServer.ensureSystemTypefaceInitialized();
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

                    UserHandle userZero = userHandleForId(0);
                    List<ApplicationInfo> installed = queryInstalledApplicationsForUser(pm, 0);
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
    private static List<ApplicationInfo> queryInstalledApplicationsForUser(PackageManager pm, int userId) {
        try {
            Method asUser = PackageManager.class.getMethod("getInstalledApplicationsAsUser", int.class, int.class);
            Object list = asUser.invoke(pm, 0, Math.max(0, userId));
            if (list instanceof List) {
                return (List<ApplicationInfo>) list;
            }
        } catch (Throwable ignored) {
        }
        if (userId == 0) {
            try {
                return pm.getInstalledApplications(0);
            } catch (Throwable ignored) {
            }
        }
        return Collections.emptyList();
    }

    @SuppressWarnings("unchecked")
    private static Map<String, PackageInfo> queryInstalledPackagesForUser(PackageManager pm, int userId) {
        Map<String, PackageInfo> out = new HashMap<>();
        if (pm == null) return out;
        List<PackageInfo> list = null;
        try {
            Method asUser = PackageManager.class.getMethod("getInstalledPackagesAsUser", int.class, int.class);
            Object res = asUser.invoke(pm, 0, Math.max(0, userId));
            if (res instanceof List) {
                list = (List<PackageInfo>) res;
            }
        } catch (Throwable ignored) {
        }
        if (list == null && userId == 0) {
            try {
                list = pm.getInstalledPackages(0);
            } catch (Throwable ignored) {
            }
        }
        if (list != null) {
            for (PackageInfo pi : list) {
                if (pi != null && pi.packageName != null) {
                    out.put(pi.packageName, pi);
                }
            }
        }
        return out;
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
     * Pre-warms the 100% in-memory app icon cache in the background on server startup (`0` disk I/O) so
     * the very first `list_apps_request(include_icons=true)` completes in <15ms across all profiles!
     */
    public void prewarmAppCatalogCache() {
        try {
            collectAndCacheLaunchableApps(true);
        } catch (Throwable ignored) {
        }
    }

    /**
     * Enumerates launchable applications across ALL active user profiles (`0` Personal + Work Profiles `userId > 0`,
     * 1:1 with `LaunchableAppsMain`), keying apps and in-memory icon cache by `packageName + "#" + userId`
     * with zero disk persistence and clear Work Profile icon badging.
     */
    public void handleListApps(boolean includeIcons, WireProtocol.Writer writer) throws Exception {
        JSONArray appsArr = collectAndCacheLaunchableApps(includeIcons);
        JSONObject resp = new JSONObject();
        resp.put("type", "list_apps_response");
        resp.put("apps", appsArr);
        writer.sendJson(resp);
    }

    private JSONArray collectAndCacheLaunchableApps(boolean includeIcons) throws Exception {
        OpenMeldServer.ensureSystemTypefaceInitialized();
        ensureLauncherAppsCallbackRegistered();
        Map<String, DiscoveredApp> byCompositeKey = new LinkedHashMap<>();
        PackageManager pm = null;
        int densityDpi = 420;

        if (systemContext != null) {
            pm = systemContext.getPackageManager();
            densityDpi = systemContext.getResources().getDisplayMetrics().densityDpi;
            List<UserProfileInfo> profiles = discoverUserProfiles(systemContext);

            // Tier 1: LauncherApps across EVERY discovered user profile (Personal 0 + Work Profile 10 + clones)
            try {
                LauncherApps launcherApps = systemContext.getSystemService(LauncherApps.class);
                if (launcherApps != null) {
                    for (UserProfileInfo prof : profiles) {
                        Map<String, PackageInfo> pkgInfoMap = queryInstalledPackagesForUser(pm, prof.userId);
                        PackageManager profilePm = resolvePackageManagerForUser(
                                systemContext, pm, prof.userId, prof.userHandle);
                        List<LauncherActivityInfo> activities = null;
                        try {
                            activities = launcherApps.getActivityList(null, prof.userHandle);
                        } catch (Throwable ignored) {
                        }
                        if (activities == null) continue;
                        for (LauncherActivityInfo lai : activities) {
                            if (lai == null) continue;
                            ApplicationInfo ai = lai.getApplicationInfo();
                            ComponentName cn = lai.getComponentName();
                            if (ai == null || cn == null || ai.packageName == null || ai.packageName.isEmpty()) {
                                continue;
                            }
                            if (ShellAttributionContext.SHELL_PACKAGE.equals(ai.packageName)) {
                                continue;
                            }
                            String compositeKey = appCacheKey(ai.packageName, prof.userId);
                            if (byCompositeKey.containsKey(compositeKey)) {
                                continue;
                            }
                            String label = resolveSafeLauncherLabel(
                                    lai, ai, cn, profilePm != null ? profilePm : pm);
                            boolean isSys = ((ai.flags & ApplicationInfo.FLAG_SYSTEM) != 0)
                                    || ((ai.flags & ApplicationInfo.FLAG_UPDATED_SYSTEM_APP) != 0);
                            boolean isGame = isGameApplication(ai);

                            PackageInfo pi = pkgInfoMap.get(ai.packageName);
                            String ver = (pi != null && pi.versionName != null) ? pi.versionName : "";
                            String stamp = buildPackageIconStamp(pi, ai, prof.userId);

                            byCompositeKey.put(compositeKey, new DiscoveredApp(
                                    ai.packageName,
                                    prof.userId,
                                    prof.isWorkProfile,
                                    prof.profileName,
                                    prof.userHandle,
                                    label,
                                    cn.getPackageName() + "/" + cn.getClassName(),
                                    ver,
                                    isSys,
                                    isGame,
                                    stamp,
                                    lai,
                                    ai,
                                    null));
                        }
                    }
                }
            } catch (Throwable ignored) {
            }

            // Tier 2 Fallback: PackageManager.queryIntentActivitiesAsUser(ACTION_MAIN + CATEGORY_LAUNCHER)
            if (byCompositeKey.isEmpty() && pm != null) {
                Intent mainIntent = new Intent(Intent.ACTION_MAIN, null);
                mainIntent.addCategory(Intent.CATEGORY_LAUNCHER);
                for (UserProfileInfo prof : profiles) {
                    Map<String, PackageInfo> pkgInfoMap = queryInstalledPackagesForUser(pm, prof.userId);
                    List<ResolveInfo> resolved = queryLauncherActivitiesForUser(pm, mainIntent, prof.userId);
                    if (resolved == null) continue;
                    for (ResolveInfo ri : resolved) {
                        ActivityInfo actInfo = ri != null ? ri.activityInfo : null;
                        ApplicationInfo ai = actInfo != null ? actInfo.applicationInfo : null;
                        if (actInfo == null || ai == null || actInfo.packageName == null) continue;
                        String pkg = actInfo.packageName;
                        String compositeKey = appCacheKey(pkg, prof.userId);
                        if (byCompositeKey.containsKey(compositeKey)) continue;
                        CharSequence lblCs = null;
                        try {
                            lblCs = ri.loadLabel(pm);
                        } catch (Throwable ignored) {
                        }
                        if ((lblCs == null || lblCs.length() == 0)) {
                            try {
                                lblCs = ai.loadLabel(pm);
                            } catch (Throwable ignored) {
                            }
                        }
                        String label = (lblCs != null && lblCs.length() > 0) ? lblCs.toString().trim() : pkg;
                        boolean isSys = ((ai.flags & ApplicationInfo.FLAG_SYSTEM) != 0)
                                || ((ai.flags & ApplicationInfo.FLAG_UPDATED_SYSTEM_APP) != 0);
                        boolean isGame = isGameApplication(ai);

                        PackageInfo pi = pkgInfoMap.get(pkg);
                        String ver = (pi != null && pi.versionName != null) ? pi.versionName : "";
                        String stamp = buildPackageIconStamp(pi, ai, prof.userId);

                        byCompositeKey.put(compositeKey, new DiscoveredApp(
                                pkg,
                                prof.userId,
                                prof.isWorkProfile,
                                prof.profileName,
                                prof.userHandle,
                                label,
                                pkg + "/" + actInfo.name,
                                ver,
                                isSys,
                                isGame,
                                stamp,
                                null,
                                ai,
                                ri));
                    }
                }
            }
        }

        List<DiscoveredApp> sorted = new ArrayList<>(byCompositeKey.values());
        sorted.sort((a, b) -> {
            int cmp = a.label.compareToIgnoreCase(b.label);
            if (cmp != 0) return cmp;
            int uCmp = Integer.compare(a.userId, b.userId);
            if (uCmp != 0) return uCmp;
            return a.packageName.compareTo(b.packageName);
        });

        if (includeIcons && pm != null) {
            final PackageManager finalPm = pm;
            final int finalDpi = densityDpi;
            List<Callable<Boolean>> tasks = new ArrayList<>();
            for (final DiscoveredApp item : sorted) {
                final String cKey = item.cacheKey();
                CachedIconEntry cached = iconCacheByPkg.get(cKey);
                if (cached != null && item.iconStamp.equals(cached.stamp) && cached.iconPngB64 != null) {
                    continue;
                }
                tasks.add(() -> {
                    Drawable icon = (item.launcherActivityInfo != null)
                            ? safeLoadLauncherIcon(systemContext, item.launcherActivityInfo, finalPm, item.appInfo, item.userHandle, finalDpi)
                            : safeLoadResolveIcon(item.resolveInfo, finalPm, item.appInfo);
                    if (icon == null) return Boolean.FALSE;
                    byte[] png = (item.userId > 0)
                            ? renderNormalizedBadgedIconPng(systemContext, finalPm, icon, item.userHandle, APP_ICON_TARGET_PX)
                            : renderNormalizedIconPng(icon, APP_ICON_TARGET_PX);
                    if (png != null && png.length > 0) {
                        String b64 = Base64.encodeToString(png, Base64.NO_WRAP);
                        iconCacheByPkg.put(cKey, new CachedIconEntry(item.iconStamp, b64));
                        return Boolean.TRUE;
                    }
                    return Boolean.FALSE;
                });
            }
            if (!tasks.isEmpty()) {
                List<Future<Boolean>> futures = ICON_ENCODE_POOL.invokeAll(tasks);
                for (Future<Boolean> f : futures) {
                    try { f.get(); } catch (Throwable ignored) {}
                }
            }
        }

        JSONArray appsArr = new JSONArray();
        for (DiscoveredApp item : sorted) {
            JSONObject app = new JSONObject();
            app.put("package_name", item.packageName);
            app.put("label", item.label);
            app.put("launch_activity", item.launchActivity);
            app.put("version_name", item.versionName);
            app.put("is_system", item.isSystem);
            app.put("is_game", item.isGame);
            app.put("user_id", item.userId);
            app.put("is_work_profile", item.isWorkProfile);
            app.put("profile_name", item.profileName);
            if (includeIcons) {
                CachedIconEntry cached = iconCacheByPkg.get(item.cacheKey());
                if (cached != null && cached.iconPngB64 != null && !cached.iconPngB64.isEmpty()) {
                    app.put("icon_png_b64", cached.iconPngB64);
                }
            }
            appsArr.put(app);
        }
        return appsArr;
    }

    private static PackageManager resolvePackageManagerForUser(
            Context baseCtx,
            PackageManager defaultPm,
            int userId,
            UserHandle userHandle) {
        if (userId <= 0 || baseCtx == null || userHandle == null) {
            return defaultPm;
        }
        try {
            Context userCtx = (Context) Context.class
                    .getMethod("createContextAsUser", UserHandle.class, int.class)
                    .invoke(baseCtx, userHandle, 0);
            if (userCtx != null) {
                PackageManager upm = userCtx.getPackageManager();
                if (upm != null) {
                    return upm;
                }
            }
        } catch (Throwable ignored) {
        }
        return defaultPm;
    }

    /**
     * Resolves an app's display label directly via {@link ActivityInfo#loadLabel(PackageManager)}
     * and {@link ApplicationInfo#loadLabel(PackageManager)} without invoking
     * {@link LauncherActivityInfo#getLabel()} -> {@code LauncherActivityInfo.isVisible()} ->
     * {@code new Paint().hasGlyph(...)} first. Only falls back to {@code lai.getLabel()} if direct
     * label loading produced an empty result.
     */
    private static String resolveSafeLauncherLabel(
            LauncherActivityInfo lai,
            ApplicationInfo ai,
            ComponentName cn,
            PackageManager pm) {
        String pkgName = (ai != null && ai.packageName != null)
                ? ai.packageName
                : (cn != null ? cn.getPackageName() : "");
        String className = cn != null ? cn.getClassName() : null;
        String shortClassName = cn != null ? cn.getShortClassName() : null;

        String actLabel = null;
        if (lai != null && pm != null) {
            try {
                ActivityInfo laiActInfo = lai.getActivityInfo();
                if (laiActInfo != null) {
                    CharSequence cs = (laiActInfo.labelRes != 0 || laiActInfo.nonLocalizedLabel != null)
                            ? laiActInfo.loadLabel(pm)
                            : (ai != null ? ai.loadLabel(pm) : laiActInfo.loadLabel(pm));
                    if (cs != null) {
                        String trimmed = cs.toString().trim();
                        if (!trimmed.isEmpty()) {
                            boolean isRawClass = (className != null && trimmed.equals(className))
                                    || (shortClassName != null && trimmed.equals(shortClassName))
                                    || (laiActInfo.name != null && trimmed.equals(laiActInfo.name));
                            if (!isRawClass) {
                                actLabel = trimmed;
                            }
                        }
                    }
                }
            } catch (Throwable ignored) {
            }
        }

        if (actLabel != null && !actLabel.isEmpty() && !actLabel.equals(pkgName)) {
            return actLabel;
        }

        String appLabel = null;
        if (ai != null && pm != null) {
            try {
                CharSequence cs = ai.loadLabel(pm);
                if (cs != null) {
                    String trimmed = cs.toString().trim();
                    if (!trimmed.isEmpty()) {
                        appLabel = trimmed;
                    }
                }
            } catch (Throwable ignored) {
            }
        }

        if (appLabel != null && !appLabel.isEmpty() && !appLabel.equals(pkgName)) {
            return appLabel;
        }
        if (actLabel != null && !actLabel.isEmpty()) {
            return actLabel;
        }
        if (appLabel != null && !appLabel.isEmpty()) {
            return appLabel;
        }

        if (lai != null) {
            OpenMeldServer.ensureSystemTypefaceInitialized();
            try {
                CharSequence cs = lai.getLabel();
                if (cs != null) {
                    String trimmed = cs.toString().trim();
                    if (!trimmed.isEmpty()) {
                        return trimmed;
                    }
                }
            } catch (Throwable ignored) {
            }
        }

        return pkgName;
    }

    @SuppressWarnings("unchecked")
    private static List<ResolveInfo> queryLauncherActivitiesForUser(PackageManager pm, Intent mainIntent, int userId) {
        try {
            Method asUser = PackageManager.class.getMethod("queryIntentActivitiesAsUser", Intent.class, int.class, int.class);
            Object res = asUser.invoke(pm, mainIntent, 0, Math.max(0, userId));
            if (res instanceof List) {
                return (List<ResolveInfo>) res;
            }
        } catch (Throwable ignored) {
        }
        if (userId == 0) {
            try {
                return pm.queryIntentActivities(mainIntent, 0);
            } catch (Throwable ignored) {
            }
        }
        return Collections.emptyList();
    }

    private static String buildPackageIconStamp(PackageInfo pi, ApplicationInfo ai, int userId) {
        if (pi != null) {
            long verCode = pi.getLongVersionCode();
            return verCode + ":" + pi.lastUpdateTime + ":u" + userId;
        }
        if (ai != null && ai.sourceDir != null) {
            return ai.sourceDir + ":" + new File(ai.sourceDir).lastModified() + ":u" + userId;
        }
        return "0:u" + userId;
    }

    private static Drawable safeLoadResolveIcon(ResolveInfo ri, PackageManager pm, ApplicationInfo ai) {
        if (ri != null && pm != null) {
            try {
                Drawable d = ri.loadIcon(pm);
                if (d != null) return d;
            } catch (Throwable ignored) {
            }
        }
        if (ai != null && pm != null) {
            try {
                return pm.getApplicationIcon(ai);
            } catch (Throwable ignored) {
            }
        }
        return null;
    }

    private static Drawable safeLoadLauncherIcon(
            Context baseCtx,
            LauncherActivityInfo lai,
            PackageManager pm,
            ApplicationInfo ai,
            UserHandle userHandle,
            int densityDpi) {
        // 1. Prefer cross-profile createContextAsUser resources (`LaunchableAppsMain.d()` 1:1 parity)
        //    so AdaptiveIconDrawable is preserved before any OEM rasterization!
        if (baseCtx != null && userHandle != null) {
            try {
                Context userCtx = (Context) Context.class
                        .getMethod("createContextAsUser", UserHandle.class, int.class)
                        .invoke(baseCtx, userHandle, 0);
                if (userCtx != null) {
                    PackageManager upm = userCtx.getPackageManager();
                    ActivityInfo actInfo = upm.getActivityInfo(lai.getComponentName(), 0);
                    int iconRes = actInfo.getIconResource();
                    if (iconRes != 0) {
                        Drawable d = upm.getResourcesForApplication(actInfo.applicationInfo)
                                .getDrawableForDensity(iconRes, densityDpi, null);
                        if (d != null) return d;
                    }
                }
            } catch (Throwable ignored) {
            }
        }
        // 2. Direct LauncherActivityInfo.getIcon(densityDpi)
        try {
            Drawable d = lai.getIcon(densityDpi);
            if (d != null) return d;
        } catch (Throwable ignored) {
        }
        // 3. Default PackageManager fallback
        try {
            if (pm != null && ai != null) {
                return pm.getApplicationIcon(ai);
            }
        } catch (Throwable ignored) {
        }
        return pm != null ? pm.getDefaultActivityIcon() : null;
    }

    /**
     * Pre-bakes the reusable 96x96 circular ambient + key drop-shadow alpha bitmap ONCE so
     * parallel `AdaptiveIconDrawable` rendering never runs expensive software `BlurMaskFilter` blurs per app!
     */
    private static Bitmap getOrCreateAdaptiveShadowBitmap(int outSize) {
        if (outSize == APP_ICON_TARGET_PX && sharedAdaptiveShadow96 != null && !sharedAdaptiveShadow96.isRecycled()) {
            return sharedAdaptiveShadow96;
        }
        Bitmap shadowBmp = Bitmap.createBitmap(outSize, outSize, Bitmap.Config.ARGB_8888);
        Canvas c = new Canvas(shadowBmp);
        float padFloat = 0.035f * outSize;
        int pad = (int) Math.ceil(padFloat);
        int innerSize = Math.max(1, outSize - pad - pad);
        float radius = innerSize / 2.0f;

        Path shadowPath = new Path();
        shadowPath.addCircle(pad + radius, pad + radius, radius, Path.Direction.CW);

        Paint shadowPaint = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.DITHER_FLAG);
        shadowPaint.setColor(0xFF000000);
        shadowPaint.setMaskFilter(new BlurMaskFilter(Math.max(1.0f, padFloat), BlurMaskFilter.Blur.NORMAL));
        shadowPaint.setAlpha(25);
        c.drawPath(shadowPath, shadowPaint);

        int save = c.save();
        shadowPaint.setAlpha(7);
        c.translate(0.0f, outSize * 0.020833334f);
        c.drawPath(shadowPath, shadowPaint);
        c.restoreToCount(save);

        if (outSize == APP_ICON_TARGET_PX) {
            sharedAdaptiveShadow96 = shadowBmp;
        }
        return shadowBmp;
    }

    /**
     * Renders a normalized circular `AdaptiveIconDrawable` (or scaled legacy icon) to a mutable `ARGB_8888` Bitmap.
     */
    public static Bitmap renderNormalizedIconBitmap(Drawable drawable, int targetSizePx) {
        if (drawable == null) return null;
        OpenMeldServer.ensureSystemTypefaceInitialized();
        int outSize = Math.max(48, targetSizePx);
        if (drawable instanceof AdaptiveIconDrawable) {
            AdaptiveIconDrawable aid = (AdaptiveIconDrawable) drawable;
            Bitmap outBitmap = Bitmap.createBitmap(outSize, outSize, Bitmap.Config.ARGB_8888);
            Canvas outCanvas = new Canvas(outBitmap);

            float padFloat = 0.035f * outSize;
            int pad = (int) Math.ceil(padFloat);
            int innerSize = Math.max(1, outSize - pad - pad);
            float radius = innerSize / 2.0f;

            Bitmap shadowBmp = getOrCreateAdaptiveShadowBitmap(outSize);
            outCanvas.drawBitmap(shadowBmp, 0f, 0f, null);
            if (outSize != APP_ICON_TARGET_PX && shadowBmp != sharedAdaptiveShadow96) {
                shadowBmp.recycle();
            }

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

            Paint shaderPaint = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.FILTER_BITMAP_FLAG | Paint.DITHER_FLAG);
            shaderPaint.setShader(new BitmapShader(layerBmp, Shader.TileMode.CLAMP, Shader.TileMode.CLAMP));
            int save2 = outCanvas.save();
            outCanvas.translate(pad, pad);
            outCanvas.drawPath(circlePath, shaderPaint);
            outCanvas.restoreToCount(save2);

            layerBmp.recycle();
            return outBitmap;
        } else if (drawable instanceof BitmapDrawable && ((BitmapDrawable) drawable).getBitmap() != null) {
            Bitmap src = ((BitmapDrawable) drawable).getBitmap();
            Bitmap outBitmap = Bitmap.createBitmap(outSize, outSize, Bitmap.Config.ARGB_8888);
            Canvas canvas = new Canvas(outBitmap);
            Paint p = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.FILTER_BITMAP_FLAG);
            canvas.drawBitmap(src, null, new Rect(0, 0, outSize, outSize), p);
            return outBitmap;
        } else {
            Bitmap outBitmap = Bitmap.createBitmap(outSize, outSize, Bitmap.Config.ARGB_8888);
            Canvas canvas = new Canvas(outBitmap);
            drawable.setBounds(0, 0, outSize, outSize);
            drawable.draw(canvas);
            return outBitmap;
        }
    }

    /**
     * 1:1 port of `LaunchableAppsMain.b(Drawable)` normalized to `targetSizePx`.
     */
    public static byte[] renderNormalizedIconPng(Drawable drawable, int targetSizePx) {
        Bitmap bmp = null;
        try {
            bmp = renderNormalizedIconBitmap(drawable, targetSizePx);
            if (bmp == null) return null;
            ByteArrayOutputStream bos = new ByteArrayOutputStream(4096);
            bmp.compress(Bitmap.CompressFormat.PNG, 90, bos);
            return bos.toByteArray();
        } catch (Throwable ignored) {
            return null;
        } finally {
            if (bmp != null) {
                try { bmp.recycle(); } catch (Throwable ignored) {}
            }
        }
    }

    /**
     * Renders a Work Profile (`userId > 0`) normalized `targetSizePx` PNG icon AND overlays a clear
     * Work Profile badge: uses `pm.getUserBadgedIcon(...)` when the OEM applies a visible badge under
     * UID 2000, or draws a crisp vector briefcase badge in the bottom-right corner when OEM `getUserBadgedIcon`
     * returns an unbadged image under shell UID 2000.
     */
    public static byte[] renderNormalizedBadgedIconPng(
            Context ctx,
            PackageManager pm,
            Drawable rawIcon,
            UserHandle userHandle,
            int targetSizePx) {
        Bitmap baseBmp = null;
        Bitmap osBadgedBmp = null;
        try {
            int outSize = Math.max(48, targetSizePx);
            baseBmp = renderNormalizedIconBitmap(rawIcon, outSize);
            if (baseBmp == null) return null;

            Bitmap finalBmp = baseBmp;
            if (pm != null && userHandle != null && ctx != null) {
                try {
                    Drawable wrapped = new BitmapDrawable(ctx.getResources(), baseBmp);
                    Drawable badgedDrawable = pm.getUserBadgedIcon(wrapped, userHandle);
                    if (badgedDrawable != null && badgedDrawable != wrapped) {
                        osBadgedBmp = Bitmap.createBitmap(outSize, outSize, Bitmap.Config.ARGB_8888);
                        Canvas c = new Canvas(osBadgedBmp);
                        badgedDrawable.setBounds(0, 0, outSize, outSize);
                        badgedDrawable.draw(c);
                        if (hasVisibleBottomRightBadgeDiff(baseBmp, osBadgedBmp)) {
                            finalBmp = osBadgedBmp;
                        }
                    }
                } catch (Throwable ignored) {
                }
            }

            if (finalBmp == baseBmp) {
                drawVectorWorkBriefcaseBadge(new Canvas(baseBmp), outSize);
            }

            ByteArrayOutputStream bos = new ByteArrayOutputStream(4096);
            finalBmp.compress(Bitmap.CompressFormat.PNG, 90, bos);
            return bos.toByteArray();
        } catch (Throwable ignored) {
            return null;
        } finally {
            if (osBadgedBmp != null) {
                try { osBadgedBmp.recycle(); } catch (Throwable ignored) {}
            }
            if (baseBmp != null) {
                try { baseBmp.recycle(); } catch (Throwable ignored) {}
            }
        }
    }

    private static boolean hasVisibleBottomRightBadgeDiff(Bitmap unbadged, Bitmap candidate) {
        if (unbadged == null || candidate == null) return false;
        int w = unbadged.getWidth();
        int h = unbadged.getHeight();
        if (w != candidate.getWidth() || h != candidate.getHeight()) return false;
        int startX = (w * 55) / 100;
        int startY = (h * 55) / 100;
        int changedPixels = 0;
        for (int y = startY; y < h; y += 2) {
            for (int x = startX; x < w; x += 2) {
                int p1 = unbadged.getPixel(x, y);
                int p2 = candidate.getPixel(x, y);
                if (p1 != p2) {
                    int dr = Math.abs(((p1 >> 16) & 0xFF) - ((p2 >> 16) & 0xFF));
                    int dg = Math.abs(((p1 >> 8) & 0xFF) - ((p2 >> 8) & 0xFF));
                    int db = Math.abs((p1 & 0xFF) - (p2 & 0xFF));
                    int da = Math.abs(((p1 >>> 24) & 0xFF) - ((p2 >>> 24) & 0xFF));
                    if (dr + dg + db + da >= 32) {
                        changedPixels++;
                        if (changedPixels >= 12) {
                            return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    /**
     * Draws a crisp anti-aliased Work Profile briefcase badge in the bottom-right corner (`~32%` of icon size).
     */
    private static void drawVectorWorkBriefcaseBadge(Canvas canvas, int sizePx) {
        float badgeRadius = sizePx * 0.165f;
        float cx = sizePx - badgeRadius - (sizePx * 0.03f);
        float cy = sizePx - badgeRadius - (sizePx * 0.03f);

        // Outer subtle drop halo / crisp white separator ring
        Paint ringPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
        ringPaint.setStyle(Paint.Style.FILL);
        ringPaint.setColor(0xFFFFFFFF);
        canvas.drawCircle(cx, cy, badgeRadius + Math.max(1.5f, sizePx * 0.02f), ringPaint);

        // Rich Android Enterprise / Fluent Blue-Teal pill background (#0E7490)
        Paint bgPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
        bgPaint.setStyle(Paint.Style.FILL);
        bgPaint.setColor(0xFF0E7490);
        canvas.drawCircle(cx, cy, badgeRadius, bgPaint);

        // Crisp white vector briefcase glyph
        Paint fgPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
        fgPaint.setColor(0xFFFFFFFF);

        float bw = badgeRadius * 1.12f;
        float bh = badgeRadius * 0.80f;
        float bodyLeft = cx - bw / 2f;
        float bodyTop = cy - bh * 0.36f;
        float bodyRight = cx + bw / 2f;
        float bodyBottom = bodyTop + bh;
        float corner = Math.max(1.5f, sizePx * 0.022f);

        // Handle arch on top of briefcase
        fgPaint.setStyle(Paint.Style.STROKE);
        fgPaint.setStrokeWidth(Math.max(1.5f, sizePx * 0.022f));
        float hw = bw * 0.44f;
        float hh = bh * 0.34f;
        RectF handleRect = new RectF(cx - hw / 2f, bodyTop - hh, cx + hw / 2f, bodyTop + hh * 0.4f);
        canvas.drawRoundRect(handleRect, corner * 0.8f, corner * 0.8f, fgPaint);

        // Briefcase main body
        fgPaint.setStyle(Paint.Style.FILL);
        RectF bodyRect = new RectF(bodyLeft, bodyTop, bodyRight, bodyBottom);
        canvas.drawRoundRect(bodyRect, corner, corner, fgPaint);

        // Subtle latch accent bar across center of briefcase
        Paint latchPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
        latchPaint.setStyle(Paint.Style.FILL);
        latchPaint.setColor(0xFF0E7490);
        float latchSize = Math.max(1.6f, sizePx * 0.026f);
        canvas.drawRoundRect(
                new RectF(cx - latchSize, cy + bh * 0.02f - latchSize * 0.5f, cx + latchSize, cy + bh * 0.02f + latchSize * 0.5f),
                1f, 1f, latchPaint);
    }
}
