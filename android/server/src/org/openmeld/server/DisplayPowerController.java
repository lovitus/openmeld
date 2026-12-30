package org.openmeld.server;

import android.os.IBinder;
import android.os.Process;
import android.system.Os;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStreamReader;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;

/**
 * Controls physical OLED phone screen power (`POWER_MODE_OFF = 0`, `POWER_MODE_NORMAL = 2`)
 * while mirroring Display 0 or running Fusion apps:
 * - Android 14-16: loads `com.android.server.display.DisplayControl` from `/system/framework/services.jar`
 *   via `ClassLoaderFactory` + `Runtime.loadLibrary0("android_servers")` to obtain physical display tokens.
 * - Android 12-13: reflects `SurfaceControl.getPhysicalDisplayToken(long)` / `getInternalDisplayToken()`.
 * - Crash-safe PID tracking file ensures a killed server never leaves the physical screen powered off.
 */
public final class DisplayPowerController {
    public static final int POWER_MODE_OFF = 0;
    public static final int POWER_MODE_NORMAL = 2;
    private static final File POWER_OFF_PID_FILE =
            new File(ImeWatchdogMain.LOCK_DIR, "display_power_off_pid.txt");

    private static Method cachedGetPhysicalDisplayToken;
    private static Method cachedGetPhysicalDisplayIds;

    private DisplayPowerController() {}

    public static synchronized boolean setPhysicalDisplayPower(boolean powerOn) {
        int mode = powerOn ? POWER_MODE_NORMAL : POWER_MODE_OFF;
        boolean ok = applyPowerMode(mode);
        if (ok) {
            updatePidMarker(powerOn);
        }
        return ok;
    }

    public static synchronized boolean isPhysicalDisplayPoweredOff() {
        return POWER_OFF_PID_FILE.exists();
    }

    public static synchronized void restoreOnShutdown() {
        if (POWER_OFF_PID_FILE.exists()) {
            applyPowerMode(POWER_MODE_NORMAL);
            POWER_OFF_PID_FILE.delete();
        }
    }

    public static synchronized void recoverStalePowerOffIfNeeded() {
        if (!POWER_OFF_PID_FILE.exists()) {
            return;
        }
        int pid = 0;
        try (BufferedReader br = new BufferedReader(
                new InputStreamReader(new FileInputStream(POWER_OFF_PID_FILE), StandardCharsets.UTF_8))) {
            String line = br.readLine();
            if (line != null) {
                pid = Integer.parseInt(line.trim());
            }
        } catch (Throwable ignored) {
        }
        if (pid <= 0 || (!ImeWatchdogMain.isPidAlive(pid) && pid != Process.myPid())) {
            System.err.println("[OpenMeld] Restoring physical display power left off by dead pid=" + pid);
            if (applyPowerMode(POWER_MODE_NORMAL)) {
                POWER_OFF_PID_FILE.delete();
            }
        }
    }

    private static void updatePidMarker(boolean powerOn) {
        try {
            if (powerOn) {
                POWER_OFF_PID_FILE.delete();
            } else {
                if (!ImeWatchdogMain.LOCK_DIR.exists()) {
                    ImeWatchdogMain.LOCK_DIR.mkdirs();
                }
                try (FileOutputStream fos = new FileOutputStream(POWER_OFF_PID_FILE)) {
                    fos.write((Process.myPid() + "\n").getBytes(StandardCharsets.UTF_8));
                    fos.getFD().sync();
                }
            }
        } catch (Throwable ignored) {
        }
    }

    private static boolean applyPowerMode(int mode) {
        try {
            Class<?> scCls = Class.forName("android.view.SurfaceControl");
            Method setPowerMode = scCls.getMethod("setDisplayPowerMode", IBinder.class, int.class);
            List<IBinder> tokens = resolveInternalDisplayTokens(scCls);
            if (tokens.isEmpty()) {
                return false;
            }
            boolean anySuccess = false;
            for (IBinder token : tokens) {
                if (token != null) {
                    setPowerMode.invoke(null, token, mode);
                    anySuccess = true;
                }
            }
            return anySuccess;
        } catch (Throwable t) {
            System.err.println("[OpenMeld] setDisplayPowerMode(" + mode + ") failed: " + t);
            return false;
        }
    }

    private static List<IBinder> resolveInternalDisplayTokens(Class<?> scCls) {
        List<IBinder> tokens = new ArrayList<>();

        // Strategy 1: DisplayManagerGlobal internal displays -> physicalDisplayId -> getPhysicalDisplayToken(long)
        try {
            Method tokenGetter = resolvePhysicalDisplayTokenGetter(scCls);
            if (tokenGetter != null) {
                Class<?> dmgCls = Class.forName("android.hardware.display.DisplayManagerGlobal");
                Object dmg = dmgCls.getMethod("getInstance").invoke(null);
                Method getDisplayIds = dmgCls.getMethod("getDisplayIds");
                Method getDisplayInfo = dmgCls.getMethod("getDisplayInfo", int.class);
                int[] ids = (int[]) getDisplayIds.invoke(dmg);
                if (ids != null) {
                    for (int id : ids) {
                        Object info = getDisplayInfo.invoke(dmg, id);
                        if (info == null) continue;
                        Class<?> infoCls = info.getClass();
                        int type = infoCls.getField("type").getInt(info);
                        if (type == 1) { // Display.TYPE_INTERNAL
                            Field addrField = infoCls.getField("address");
                            Object addr = addrField.get(info);
                            if (addr != null) {
                                Object physId = addr.getClass().getMethod("getPhysicalDisplayId").invoke(addr);
                                IBinder tok = (IBinder) tokenGetter.invoke(null, physId);
                                if (tok != null && !tokens.contains(tok)) {
                                    tokens.add(tok);
                                }
                            }
                        }
                    }
                }
                // Fallback 1b: DisplayControl.getPhysicalDisplayIds()
                if (tokens.isEmpty() && cachedGetPhysicalDisplayIds != null) {
                    long[] physIds = (long[]) cachedGetPhysicalDisplayIds.invoke(null);
                    if (physIds != null && physIds.length > 0) {
                        IBinder tok = (IBinder) tokenGetter.invoke(null, physIds[0]);
                        if (tok != null) {
                            tokens.add(tok);
                        }
                    }
                }
            }
        } catch (Throwable ignored) {
        }

        // Strategy 2: Legacy SurfaceControl.getInternalDisplayToken() (Android 12/13)
        if (tokens.isEmpty()) {
            try {
                Method getInternal = scCls.getMethod("getInternalDisplayToken");
                IBinder tok = (IBinder) getInternal.invoke(null);
                if (tok != null) {
                    tokens.add(tok);
                }
            } catch (Throwable ignored) {
            }
        }
        return tokens;
    }

    private static synchronized Method resolvePhysicalDisplayTokenGetter(Class<?> scCls) {
        if (cachedGetPhysicalDisplayToken != null) {
            return cachedGetPhysicalDisplayToken;
        }
        // Android 12-13: SurfaceControl.getPhysicalDisplayToken(long)
        try {
            cachedGetPhysicalDisplayToken = scCls.getMethod("getPhysicalDisplayToken", long.class);
            try {
                cachedGetPhysicalDisplayIds = scCls.getMethod("getPhysicalDisplayIds");
            } catch (NoSuchMethodException ignored) {
            }
            return cachedGetPhysicalDisplayToken;
        } catch (NoSuchMethodException ignored) {
        }

        // Android 14-16: com.android.server.display.DisplayControl inside services.jar + libandroid_servers.so
        try {
            String cp = null;
            try {
                cp = Os.getenv("SYSTEMSERVERCLASSPATH");
            } catch (Throwable ignored) {
            }
            if (cp == null || cp.isEmpty()) {
                cp = "/system/framework/services.jar";
            }
            Class<?> factoryCls = Class.forName("com.android.internal.os.ClassLoaderFactory");
            Method createCl = factoryCls.getDeclaredMethod(
                    "createClassLoader",
                    String.class,
                    String.class,
                    String.class,
                    ClassLoader.class,
                    int.class,
                    boolean.class,
                    String.class);
            createCl.setAccessible(true);
            ClassLoader serverCl = (ClassLoader) createCl.invoke(
                    null, cp, null, null, ClassLoader.getSystemClassLoader(), 0, Boolean.TRUE, null);
            Class<?> dcCls = serverCl.loadClass("com.android.server.display.DisplayControl");
            Method loadLib0 = Runtime.class.getDeclaredMethod("loadLibrary0", Class.class, String.class);
            loadLib0.setAccessible(true);
            loadLib0.invoke(Runtime.getRuntime(), dcCls, "android_servers");
            cachedGetPhysicalDisplayToken = dcCls.getMethod("getPhysicalDisplayToken", long.class);
            try {
                cachedGetPhysicalDisplayIds = dcCls.getMethod("getPhysicalDisplayIds");
            } catch (NoSuchMethodException ignored) {
            }
            return cachedGetPhysicalDisplayToken;
        } catch (Throwable t) {
            System.err.println("[OpenMeld] DisplayControl loader notice: " + t);
            return null;
        }
    }
}
