package org.openmeld.server;

import android.content.AttributionSource;
import android.content.Context;
import android.content.ContextWrapper;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.os.Build;
import android.os.UserHandle;
import android.os.UserManager;

import java.lang.ref.WeakReference;
import java.lang.reflect.Constructor;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Wraps the UID 2000 system context in a ContextWrapper attributed to ("com.android.shell", uid=2000)
 * so Android 12-16 AppOps checks in DisplayManager, VirtualDeviceManager, AudioRecord, CameraManager,
 * and IClipboard succeed under privileged shell execution.
 */
public final class ShellAttributionContext extends ContextWrapper {
    public static final String SHELL_PACKAGE = "com.android.shell";
    public static final String HELPER_PACKAGE = "org.openmeld.helper";
    public static final int SHELL_UID = 2000;

    private static final Pattern PM_LIST_USER_ID_PATTERN = Pattern.compile("UserInfo\\{(\\d+):");
    private static final Set<Integer> provisionedUsers = ConcurrentHashMap.newKeySet();
    private static final Object PROVISION_LOCK = new Object();

    private final AttributionSource attributionSource;
    private final WeakReference<Context> appContextRef;

    public ShellAttributionContext(Context base) {
        super(base);
        Context appCtx = null;
        try {
            appCtx = base.getApplicationContext();
        } catch (Throwable ignored) {
        }
        this.appContextRef = new WeakReference<>(appCtx != null ? appCtx : base);
        this.attributionSource = buildShellAttributionSource(base);
    }

    public static ShellAttributionContext acquire() {
        try {
            Class<?> atCls = Class.forName("android.app.ActivityThread");
            Method sysMain = atCls.getMethod("systemMain");
            Object at = sysMain.invoke(null);
            Method getSysCtx = atCls.getMethod("getSystemContext");
            Context sysCtx = (Context) getSysCtx.invoke(at);
            if (sysCtx == null) {
                return null;
            }
            Context base = sysCtx;
            try {
                base = sysCtx.createPackageContext(
                        SHELL_PACKAGE,
                        Context.CONTEXT_INCLUDE_CODE | Context.CONTEXT_IGNORE_SECURITY);
            } catch (Throwable t) {
                System.err.println("[OpenMeld] createPackageContext(com.android.shell) fallback: " + t.getMessage());
            }
            return new ShellAttributionContext(base);
        } catch (Throwable t) {
            t.printStackTrace(System.err);
            return null;
        }
    }

    private static AttributionSource buildShellAttributionSource(Context base) {
        // Primary: AttributionSource.Builder(int uid).setPackageName("com.android.shell").build()
        try {
            Constructor<AttributionSource.Builder> ctor =
                    AttributionSource.Builder.class.getConstructor(int.class);
            AttributionSource.Builder builder = ctor.newInstance(SHELL_UID);
            builder.setPackageName(SHELL_PACKAGE);
            return builder.build();
        } catch (Throwable ignored) {
        }
        // Fallback 1: declared constructor AttributionSource(int uid, String packageName, String attributionTag)
        try {
            for (Constructor<?> c : AttributionSource.class.getDeclaredConstructors()) {
                Class<?>[] pts = c.getParameterTypes();
                if (pts.length >= 2 && pts[0] == int.class && pts[1] == String.class) {
                    c.setAccessible(true);
                    Object[] args = new Object[pts.length];
                    args[0] = SHELL_UID;
                    args[1] = SHELL_PACKAGE;
                    return (AttributionSource) c.newInstance(args);
                }
            }
        } catch (Throwable ignored) {
        }
        // Fallback 2: base context's own AttributionSource
        try {
            if (base != null) {
                return base.getAttributionSource();
            }
        } catch (Throwable ignored) {
        }
        return null;
    }

    @Override
    public String getPackageName() {
        return SHELL_PACKAGE;
    }

    // Deliberately omit @Override because ContextWrapper.getOpPackageName() is @hide in android-34/android.jar
    public String getOpPackageName() {
        return SHELL_PACKAGE;
    }

    @Override
    public AttributionSource getAttributionSource() {
        if (attributionSource != null) {
            return attributionSource;
        }
        return super.getAttributionSource();
    }

    @Override
    public Context getApplicationContext() {
        Context ctx = appContextRef.get();
        return ctx != null ? ctx : this;
    }

    @Override
    public Context createPackageContext(String packageName, int flags) {
        if (SHELL_PACKAGE.equals(packageName)) {
            return this;
        }
        try {
            return super.createPackageContext(packageName, flags);
        } catch (Throwable ignored) {
            return this;
        }
    }

    /**
     * Best-effort auto-grant of runtime, AppOps, appwidget bind, battery optimization whitelist,
     * and privileged permissions (WRITE_SECURE_SETTINGS, DUMP) for org.openmeld.helper on User 0.
     *
     * @return true if ColorOS / RealmeUI / OxygenOS blocked WRITE_SECURE_SETTINGS ("Permission Monitoring" active).
     */
    public static boolean autoGrantHelperPermissions() {
        return autoGrantHelperPermissionsForUser(0);
    }

    /**
     * Best-effort per-user auto-grant of runtime permissions, AppOps, and appwidget bind for org.openmeld.helper,
     * plus battery optimization whitelist and ColorOS WRITE_SECURE_SETTINGS probe on {@code userId == 0}.
     *
     * @return true if {@code userId == 0} and ColorOS / RealmeUI / OxygenOS blocked WRITE_SECURE_SETTINGS.
     */
    public static boolean autoGrantHelperPermissionsForUser(int userId) {
        int safeUserId = Math.max(0, userId);
        String checkPkg = WireProtocol.execShellCapture("pm path --user " + safeUserId + " " + HELPER_PACKAGE);
        if (!checkPkg.contains("package:")) {
            return false;
        }

        List<String> cmds = new ArrayList<>();
        String[] perms = new String[]{
                "android.permission.POST_NOTIFICATIONS",
                "android.permission.READ_EXTERNAL_STORAGE",
                "android.permission.WRITE_EXTERNAL_STORAGE",
                "android.permission.READ_MEDIA_IMAGES",
                "android.permission.READ_MEDIA_VIDEO",
                "android.permission.READ_MEDIA_AUDIO",
                "android.permission.READ_PHONE_STATE",
                "android.permission.ANSWER_PHONE_CALLS",
                "android.permission.CALL_PHONE",
                "android.permission.READ_CALL_LOG",
                "android.permission.READ_CONTACTS",
                "android.permission.CAMERA",
                "android.permission.BLUETOOTH_CONNECT",
                "android.permission.BLUETOOTH_SCAN",
                "android.permission.DUMP",
                "android.permission.PACKAGE_USAGE_STATS"
        };
        for (String perm : perms) {
            cmds.add("pm grant --user " + safeUserId + " " + HELPER_PACKAGE + " " + perm + " >/dev/null 2>&1 || true");
        }
        cmds.add("appops set --user " + safeUserId + " " + HELPER_PACKAGE + " MANAGE_EXTERNAL_STORAGE allow >/dev/null 2>&1 || true");
        cmds.add("appops set --user " + safeUserId + " " + HELPER_PACKAGE + " SYSTEM_ALERT_WINDOW allow >/dev/null 2>&1 || true");
        cmds.add("cmd appwidget grantbind --package " + HELPER_PACKAGE + " --user " + safeUserId + " >/dev/null 2>&1 || true");
        if (safeUserId == 0) {
            cmds.add("dumpsys deviceidle whitelist +" + HELPER_PACKAGE + " >/dev/null 2>&1 || true");
        } else {
            cmds.add("pm grant --user " + safeUserId + " " + HELPER_PACKAGE
                    + " android.permission.WRITE_SECURE_SETTINGS >/dev/null 2>&1 || true");
        }
        WireProtocol.execShellCapture(String.join("; ", cmds));
        provisionedUsers.add(safeUserId);

        if (safeUserId == 0) {
            // Probe WRITE_SECURE_SETTINGS specifically to detect OPPO/OnePlus/realme ColorOS Permission Monitoring block
            int exitCode = WireProtocol.execShellExitCode(
                    "pm grant --user 0 " + HELPER_PACKAGE + " android.permission.WRITE_SECURE_SETTINGS >/dev/null 2>&1");
            if (exitCode != 0 && isColorOsFamily()) {
                return true;
            }
        }
        return false;
    }

    private static boolean isHelperInstalledWithExpectedVersion(Context sysCtx, int userId) {
        int safeUserId = Math.max(0, userId);
        if (sysCtx != null) {
            try {
                PackageManager pm = sysCtx.getPackageManager();
                if (pm != null) {
                    Method getPkgAsUser = null;
                    try {
                        getPkgAsUser = pm.getClass().getMethod(
                                "getPackageInfoAsUser", String.class, int.class, int.class);
                    } catch (NoSuchMethodException nsme) {
                        getPkgAsUser = PackageManager.class.getMethod(
                                "getPackageInfoAsUser", String.class, int.class, int.class);
                    }
                    PackageInfo pi = (PackageInfo) getPkgAsUser.invoke(pm, HELPER_PACKAGE, 0, safeUserId);
                    if (pi == null) {
                        return false;
                    }
                    if (pi.applicationInfo != null
                            && (pi.applicationInfo.flags & ApplicationInfo.FLAG_INSTALLED) == 0) {
                        return false;
                    }
                    String ver = pi.versionName != null ? pi.versionName.trim() : "";
                    return OpenMeldServer.SERVER_VERSION.equals(ver);
                }
            } catch (InvocationTargetException ite) {
                Throwable cause = ite.getCause();
                if (cause instanceof PackageManager.NameNotFoundException) {
                    return false;
                }
            } catch (Throwable ignored) {
            }
        }
        String pathOut = WireProtocol.execShellCapture("pm path --user " + safeUserId + " " + HELPER_PACKAGE);
        return pathOut.contains("package:");
    }

    /**
     * Ensures {@code org.openmeld.helper} is installed in {@code userId} (auto-repairing Work Profiles via
     * {@code install-existing} when installed on User 0) and auto-granted once per provisioned profile user.
     */
    public static boolean ensureHelperInstalledAndGrantedForUser(Context sysCtx, int userId) {
        int safeUserId = Math.max(0, userId);
        if (isHelperInstalledWithExpectedVersion(sysCtx, safeUserId) && provisionedUsers.contains(safeUserId)) {
            return true;
        }
        synchronized (PROVISION_LOCK) {
            boolean installed = isHelperInstalledWithExpectedVersion(sysCtx, safeUserId);
            if (installed && provisionedUsers.contains(safeUserId)) {
                return true;
            }
            if (!installed) {
                provisionedUsers.remove(safeUserId);
                if (safeUserId <= 0) {
                    String path0 = WireProtocol.execShellCapture("pm path --user 0 " + HELPER_PACKAGE);
                    if (!path0.contains("package:")) {
                        return false;
                    }
                } else {
                    boolean user0Installed = isHelperInstalledWithExpectedVersion(sysCtx, 0)
                            || WireProtocol.execShellCapture("pm path --user 0 " + HELPER_PACKAGE).contains("package:");
                    if (!user0Installed) {
                        return false;
                    }
                    WireProtocol.execShellCapture(
                            "cmd package install-existing --user " + safeUserId + " " + HELPER_PACKAGE + " >/dev/null 2>&1 || "
                                    + "pm install-existing --user " + safeUserId + " " + HELPER_PACKAGE + " >/dev/null 2>&1 || true");
                    String reverify = WireProtocol.execShellCapture("pm path --user " + safeUserId + " " + HELPER_PACKAGE);
                    if (!reverify.contains("package:")) {
                        return false;
                    }
                }
            }
            if (!provisionedUsers.contains(safeUserId)) {
                autoGrantHelperPermissionsForUser(safeUserId);
                provisionedUsers.add(safeUserId);
            }
            return true;
        }
    }

    /**
     * Discovers all active secondary/Work Profile users ({@code userId > 0}) via {@link UserManager} / {@code IUserManager}
     * reflection ({@code getUsers()} / {@code getUserProfiles()}) with {@code pm list users} regex fallback, ensures
     * {@code org.openmeld.helper} is installed & granted in each profile, and best-effort starts {@code .MeldBridgeService}.
     */
    public static void ensureHelperProvisionedAcrossProfiles(Context sysCtx) {
        Set<Integer> profileUserIds = new LinkedHashSet<>();
        boolean discoveredInProcess = false;

        try {
            List<FileAndPackageEngine.UserProfileInfo> profiles = FileAndPackageEngine.discoverUserProfiles(sysCtx);
            if (profiles != null && !profiles.isEmpty()) {
                discoveredInProcess = true;
                for (FileAndPackageEngine.UserProfileInfo p : profiles) {
                    if (p != null && p.userId > 0) {
                        profileUserIds.add(p.userId);
                    }
                }
            }
        } catch (Throwable ignored) {
        }

        if (sysCtx != null) {
            try {
                UserManager um = sysCtx.getSystemService(UserManager.class);
                if (um != null) {
                    try {
                        for (Method m : um.getClass().getMethods()) {
                            if ("getUsers".equals(m.getName()) && m.getParameterCount() == 0) {
                                Object listObj = m.invoke(um);
                                if (listObj instanceof List) {
                                    discoveredInProcess = true;
                                    for (Object ui : (List<?>) listObj) {
                                        if (ui == null) continue;
                                        int uid = ui.getClass().getField("id").getInt(ui);
                                        if (uid > 0) {
                                            profileUserIds.add(uid);
                                        }
                                    }
                                }
                                break;
                            }
                        }
                    } catch (Throwable ignored) {
                    }
                    try {
                        List<UserHandle> handles = um.getUserProfiles();
                        if (handles != null) {
                            discoveredInProcess = true;
                            for (UserHandle uh : handles) {
                                int uid = FileAndPackageEngine.extractUserId(uh);
                                if (uid > 0) {
                                    profileUserIds.add(uid);
                                }
                            }
                        }
                    } catch (Throwable ignored) {
                    }
                }
            } catch (Throwable ignored) {
            }
        }

        if (!discoveredInProcess) {
            try {
                String out = WireProtocol.execShellCapture("pm list users");
                Matcher matcher = PM_LIST_USER_ID_PATTERN.matcher(out);
                while (matcher.find()) {
                    int uid = Integer.parseInt(matcher.group(1));
                    if (uid > 0) {
                        profileUserIds.add(uid);
                    }
                }
            } catch (Throwable ignored) {
            }
        }

        for (Integer uidObj : profileUserIds) {
            if (uidObj == null || uidObj.intValue() <= 0) continue;
            int uid = uidObj.intValue();
            try {
                if (ensureHelperInstalledAndGrantedForUser(sysCtx, uid)) {
                    WireProtocol.execShellCapture(
                            "am startservice --user " + uid + " -n " + HELPER_PACKAGE
                                    + "/.MeldBridgeService >/dev/null 2>&1 || true");
                }
            } catch (Throwable ignored) {
            }
        }
    }

    public static boolean isColorOsFamily() {
        String m = Build.MANUFACTURER != null ? Build.MANUFACTURER : "";
        if ("OPPO".equalsIgnoreCase(m) || "OnePlus".equalsIgnoreCase(m) || "realme".equalsIgnoreCase(m)) {
            return true;
        }
        String oplusVer = getSystemProperty("ro.build.version.oplusrom");
        String oppoVer = getSystemProperty("ro.oppo.version");
        return !oplusVer.isEmpty() || !oppoVer.isEmpty();
    }

    public static String getSystemProperty(String key) {
        try {
            Class<?> sp = Class.forName("android.os.SystemProperties");
            Object val = sp.getMethod("get", String.class, String.class).invoke(null, key, "");
            return val instanceof String ? ((String) val).trim() : "";
        } catch (Throwable ignored) {
            return "";
        }
    }
}
