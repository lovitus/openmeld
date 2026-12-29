package org.openmeld.server;

import android.os.FileObserver;
import android.os.Process;
import android.os.SystemClock;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStreamReader;
import java.io.RandomAccessFile;
import java.nio.channels.FileLock;
import java.nio.charset.StandardCharsets;

/**
 * Crash-safe session lease manager and standalone watchdog process (`org.openmeld.server.ImeWatchdogMain` /
 * `MirrorCleanupWatchdogMain` parity).
 * Guarantees `default_input_method`, physical OLED display power, leased `.MeldLinkBrowserActivity` /
 * `.MeldFileSaveActivity` components, and `android.app.role.BROWSER` are ALWAYS restored even if
 * `OpenMeldServer` is abruptly terminated (`SIGKILL`, ADB disconnect, or USB unplug).
 */
public final class ImeWatchdogMain {
    public static final File LOCK_DIR = new File("/data/local/tmp/OpenMeldLock");
    public static final File LEASE_FILE = new File(LOCK_DIR, "ime_lease.txt");
    public static final File WATCHDOG_LOCK_FILE = new File(LOCK_DIR, "watchdog.lock");
    public static final String MELD_IME_ID = "org.openmeld.helper/.MeldInputMethodService";
    private static final long HEARTBEAT_TIMEOUT_MS = 20_000L;
    private static volatile boolean watchdogSpawnedInThisProcess = false;

    public static final class LeaseInfo {
        public final int pid;
        public final String prevIme;
        public final long heartbeatUptimeMs;

        public LeaseInfo(int pid, String prevIme, long heartbeatUptimeMs) {
            this.pid = pid;
            this.prevIme = prevIme;
            this.heartbeatUptimeMs = heartbeatUptimeMs;
        }
    }

    /**
     * Called on OpenMeldServer startup BEFORE touching `default_input_method`:
     * If a previous server PID crashed while holding leases, immediately restores the user's keyboard
     * and disables transient leased helper activities (`--dont-kill`) so we never mistake
     * `MeldInputMethodService` for the user's IME.
     */
    public static synchronized String recoverStaleLeaseOnStartup() {
        LeaseInfo info = readLeaseFile();
        if (info == null) {
            return null;
        }
        if (info.pid > 0 && info.pid != Process.myPid() && !isPidAlive(info.pid)) {
            System.err.println("[OpenMeld-Watchdog] Recovering stale session lease from dead pid=" + info.pid
                    + " prevIme=" + info.prevIme);
            restoreImeWithRetry(info.prevIme);
            disableLeasedHelperActivitiesAndBrowserRole();
            LEASE_FILE.delete();
            return info.prevIme;
        }
        return info.prevIme;
    }

    public static synchronized void acquireOrRefreshLease(String prevIme) {
        acquireOrRefreshLease(prevIme, !LEASE_FILE.exists());
    }

    public static synchronized void acquireOrRefreshLease(String prevIme, boolean syncDisk) {
        if (prevIme == null || prevIme.isEmpty() || MELD_IME_ID.equals(prevIme) || "null".equalsIgnoreCase(prevIme)) {
            return;
        }
        try {
            if (!LOCK_DIR.exists()) {
                LOCK_DIR.mkdirs();
            }
            String content = "PID=" + Process.myPid() + "\n"
                    + "PREV_IME=" + prevIme.trim() + "\n"
                    + "HEARTBEAT_MS=" + SystemClock.uptimeMillis() + "\n";
            File tmp = new File(LOCK_DIR, "ime_lease.txt.tmp");
            try (FileOutputStream fos = new FileOutputStream(tmp)) {
                fos.write(content.getBytes(StandardCharsets.UTF_8));
                if (syncDisk) {
                    fos.getFD().sync();
                }
            }
            tmp.renameTo(LEASE_FILE);
            ensureWatchdogProcessRunning();
        } catch (Throwable t) {
            System.err.println("[OpenMeld-Watchdog] Failed to write IME lease: " + t.getMessage());
        }
    }

    public static synchronized void releaseLeaseAndRestore(String prevIme) {
        LeaseInfo existing = readLeaseFile();
        String targetIme = (prevIme != null && !prevIme.isEmpty() && !MELD_IME_ID.equals(prevIme))
                ? prevIme
                : (existing != null ? existing.prevIme : null);
        LEASE_FILE.delete();
        watchdogSpawnedInThisProcess = false;
        if (targetIme != null && !targetIme.isEmpty() && !MELD_IME_ID.equals(targetIme)) {
            restoreImeWithRetry(targetIme);
        }
        disableLeasedHelperActivitiesAndBrowserRole();
    }

    public static void restoreImeWithRetry(String prevIme) {
        if (prevIme == null || prevIme.isEmpty() || MELD_IME_ID.equals(prevIme) || "null".equalsIgnoreCase(prevIme)) {
            return;
        }
        String quoted = "'" + prevIme.replace("'", "'\"'\"'") + "'";
        for (int attempt = 0; attempt < 3; attempt++) {
            WireProtocol.execShellCapture(
                    "ime set " + quoted + " >/dev/null 2>&1; "
                            + "settings put secure default_input_method " + quoted + " >/dev/null 2>&1");
            String cur = WireProtocol.execShellCapture("settings get secure default_input_method");
            if (prevIme.equals(cur.trim())) {
                return;
            }
            SystemClock.sleep(350L);
        }
    }

    /**
     * Disables leased `.MeldLinkBrowserActivity` & `.MeldFileSaveActivity` (`--dont-kill`) and
     * releases any orphaned `android.app.role.BROWSER` grant on `org.openmeld.helper`.
     */
    public static void disableLeasedHelperActivitiesAndBrowserRole() {
        try {
            String pkg = ShellAttributionContext.HELPER_PACKAGE;
            WireProtocol.execShellCapture(
                    "pm disable --user 0 --dont-kill " + pkg + "/.MeldLinkBrowserActivity >/dev/null 2>&1 || true; "
                            + "pm disable --user 0 --dont-kill " + pkg + "/.MeldFileSaveActivity >/dev/null 2>&1 || true; "
                            + "cmd role remove-role-holder --user 0 android.app.role.BROWSER " + pkg + " >/dev/null 2>&1 || true");
        } catch (Throwable ignored) {
        }
    }

    public static boolean isPidAlive(int pid) {
        return pid > 0 && new File("/proc/" + pid).exists();
    }

    public static LeaseInfo readLeaseFile() {
        if (!LEASE_FILE.exists()) {
            return null;
        }
        int pid = 0;
        String prevIme = null;
        long heartbeat = 0L;
        try (BufferedReader br = new BufferedReader(
                new InputStreamReader(new FileInputStream(LEASE_FILE), StandardCharsets.UTF_8))) {
            String line;
            while ((line = br.readLine()) != null) {
                line = line.trim();
                if (line.startsWith("PID=")) {
                    pid = Integer.parseInt(line.substring(4).trim());
                } else if (line.startsWith("PREV_IME=")) {
                    prevIme = line.substring(9).trim();
                } else if (line.startsWith("HEARTBEAT_MS=")) {
                    heartbeat = Long.parseLong(line.substring(13).trim());
                }
            }
        } catch (Throwable ignored) {
            return null;
        }
        if (prevIme == null || prevIme.isEmpty()) {
            return null;
        }
        return new LeaseInfo(pid, prevIme, heartbeat);
    }

    private static void ensureWatchdogProcessRunning() {
        if (watchdogSpawnedInThisProcess) {
            return;
        }
        String classPath = System.getProperty("java.class.path", "");
        if (classPath.isEmpty()) {
            return;
        }
        try {
            ProcessBuilder pb = new ProcessBuilder(
                    "/system/bin/app_process",
                    "/",
                    "--nice-name=openmeld_ime_watchdog",
                    ImeWatchdogMain.class.getName());
            pb.environment().put("CLASSPATH", classPath);
            pb.redirectInput(new File("/dev/null"));
            pb.redirectOutput(new File("/dev/null"));
            pb.redirectError(new File("/dev/null"));
            pb.start();
            watchdogSpawnedInThisProcess = true;
        } catch (Throwable ignored) {
        }
    }

    public static void main(String[] args) {
        if (!LOCK_DIR.exists()) {
            LOCK_DIR.mkdirs();
        }
        try (RandomAccessFile raf = new RandomAccessFile(WATCHDOG_LOCK_FILE, "rw");
             FileLock lock = raf.getChannel().tryLock()) {
            if (lock == null) {
                // Singleton watchdog already running
                return;
            }
            final Object wakeMonitor = new Object();
            FileObserver observer = new FileObserver(LOCK_DIR.getAbsolutePath(),
                    FileObserver.CLOSE_WRITE | FileObserver.DELETE | FileObserver.MOVED_TO) {
                @Override
                public void onEvent(int event, String path) {
                    synchronized (wakeMonitor) {
                        wakeMonitor.notifyAll();
                    }
                }
            };
            observer.startWatching();
            try {
                int emptyChecks = 0;
                while (true) {
                    DisplayPowerController.recoverStalePowerOffIfNeeded();
                    LeaseInfo lease = readLeaseFile();
                    if (lease == null) {
                        emptyChecks++;
                        if (emptyChecks >= 3) {
                            // Lease cleanly deleted; exit watchdog so zero background processes linger
                            return;
                        }
                    } else {
                        emptyChecks = 0;
                        long ageMs = SystemClock.uptimeMillis() - lease.heartbeatUptimeMs;
                        boolean dead = !isPidAlive(lease.pid) || (lease.heartbeatUptimeMs > 0 && ageMs > HEARTBEAT_TIMEOUT_MS);
                        if (dead) {
                            System.err.println("[OpenMeld-Watchdog] Owner pid=" + lease.pid
                                    + " dead/stale (ageMs=" + ageMs + "), restoring IME=" + lease.prevIme);
                            restoreImeWithRetry(lease.prevIme);
                            disableLeasedHelperActivitiesAndBrowserRole();
                            DisplayPowerController.recoverStalePowerOffIfNeeded();
                            LEASE_FILE.delete();
                            return;
                        }
                    }
                    synchronized (wakeMonitor) {
                        wakeMonitor.wait(2000L);
                    }
                }
            } finally {
                observer.stopWatching();
            }
        } catch (Throwable ignored) {
        }
    }
}
