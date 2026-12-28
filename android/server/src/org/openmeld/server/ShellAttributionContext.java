package org.openmeld.server;

import android.content.AttributionSource;
import android.content.Context;
import android.content.ContextWrapper;
import android.os.Build;

import java.lang.ref.WeakReference;
import java.lang.reflect.Constructor;
import java.lang.reflect.Method;
import java.util.ArrayList;
import java.util.List;

/**
 * Wraps the UID 2000 system context in a ContextWrapper attributed to ("com.android.shell", uid=2000)
 * so Android 12-16 AppOps checks in DisplayManager, VirtualDeviceManager, AudioRecord, CameraManager,
 * and IClipboard succeed under privileged shell execution.
 */
public final class ShellAttributionContext extends ContextWrapper {
    public static final String SHELL_PACKAGE = "com.android.shell";
    public static final String HELPER_PACKAGE = "org.openmeld.helper";
    public static final int SHELL_UID = 2000;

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
     * and privileged permissions (WRITE_SECURE_SETTINGS, DUMP) for org.openmeld.helper.
     *
     * @return true if ColorOS / RealmeUI / OxygenOS blocked WRITE_SECURE_SETTINGS ("Permission Monitoring" active).
     */
    public static boolean autoGrantHelperPermissions() {
        String checkPkg = WireProtocol.execShellCapture("pm path " + HELPER_PACKAGE);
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
            cmds.add("pm grant --user 0 " + HELPER_PACKAGE + " " + perm + " >/dev/null 2>&1 || true");
        }
        cmds.add("appops set --user 0 " + HELPER_PACKAGE + " MANAGE_EXTERNAL_STORAGE allow >/dev/null 2>&1 || true");
        cmds.add("appops set --user 0 " + HELPER_PACKAGE + " SYSTEM_ALERT_WINDOW allow >/dev/null 2>&1 || true");
        cmds.add("cmd appwidget grantbind --package " + HELPER_PACKAGE + " --user 0 >/dev/null 2>&1 || true");
        cmds.add("dumpsys deviceidle whitelist +" + HELPER_PACKAGE + " >/dev/null 2>&1 || true");
        WireProtocol.execShellCapture(String.join("; ", cmds));

        // Probe WRITE_SECURE_SETTINGS specifically to detect OPPO/OnePlus/realme ColorOS Permission Monitoring block
        int exitCode = WireProtocol.execShellExitCode(
                "pm grant --user 0 " + HELPER_PACKAGE + " android.permission.WRITE_SECURE_SETTINGS >/dev/null 2>&1");
        if (exitCode != 0 && isColorOsFamily()) {
            return true;
        }
        return false;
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
