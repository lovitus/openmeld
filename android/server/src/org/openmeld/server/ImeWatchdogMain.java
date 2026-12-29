package org.openmeld.server;

import android.net.LocalServerSocket;
import android.os.Process;
import android.os.SystemClock;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;

/**
 * Zero-disk-churn, zero-idle-CPU crash-safe session lease manager and standalone stdin-pipe
 * watchdog process (`org.openmeld.server.ImeWatchdogMain`).
 *
 * Architecture (v0.6.0):
 * - ZERO `FileObserver` (eliminates non-daemon Android framework threads that caused zombie `app_process` instances).
 * - ZERO periodic `ime_lease.txt` heartbeat disk writes (`0 bytes/hour` steady-state flash I/O).
 * - Singleton abstract Unix socket `new LocalServerSocket("openmeld_ime_watchdog")` (`0` bytes on disk)
 *   ensures any duplicate watchdog instance immediately exits via `Runtime.getRuntime().exit(0)`.
 * - Parent `OpenMeldServer` keeps the `ProcessBuilder` stdin pipe write-end open in memory while alive;
 *   the watchdog blocks inside kernel `System.in.read()` (`0.00%` CPU, `0` wakeups/hour, `0` disk writes).
 * - If `OpenMeldServer` crashes, is `SIGKILL`'d, or USB unplugs, the kernel closes the pipe write-end in `<1ms`,
 *   waking `System.in.read()` (`EOF == -1`) to restore `default_input_method`, display power, and leased activities,
 *   delete `LEASE_FILE`, and unconditionally terminate via `Runtime.getRuntime().exit(0)`.
 */
public final class ImeWatchdogMain {
    public static final File LOCK_DIR = new File("/data/local/tmp/OpenMeldLock");
    public static final File LEASE_FILE = new File(LOCK_DIR, "ime_lease.txt");
    private static final File LEGACY_WATCHDOG_LOCK_FILE = new File(LOCK_DIR, "watchdog.lock");
    public static final String MELD_IME_ID = "org.openmeld.helper/.MeldInputMethodService";
    private static final String SINGLETON_ABSTRACT_SOCKET = "openmeld_ime_watchdog";

    // Held open in parent OpenMeldServer memory so GC never closes the stdin pipe while the server is alive.
    private static java.lang.Process watchdogProcess = null;
    private static OutputStream watchdogStdin = null;
    private static String activeLeasedIme = null;

    public static final class LeaseInfo {
        public final int pid;
        public final String prevIme;

        public LeaseInfo(int pid, String prevIme) {
            this.pid = pid;
            this.prevIme = prevIme;
        }
    }

    /**
     * Called once on `OpenMeldServer` startup BEFORE touching `default_input_method`:
     * Removes any legacy v0.5.0 lock artifacts and, if a previous server PID crashed or rebooted
     * while holding an IME lease, immediately restores the user's keyboard and disables leased components.
     */
    public static synchronized String recoverStaleLeaseOnStartup() {
        cleanupLegacyLockArtifacts();
        LeaseInfo info = readLeaseFile();
        if (info == null) {
            return null;
        }
        if (info.pid <= 0 || (info.pid != Process.myPid() && !isPidAlive(info.pid))) {
            System.err.println("[OpenMeld-Watchdog] Recovering stale session lease from dead pid=" + info.pid
                    + " prevIme=" + info.prevIme);
            restoreImeWithRetry(info.prevIme);
            disableLeasedHelperActivitiesAndBrowserRole();
            LEASE_FILE.delete();
            activeLeasedIme = null;
            return info.prevIme;
        }
        return info.prevIme;
    }

    private static void cleanupLegacyLockArtifacts() {
        try {
            if (LEGACY_WATCHDOG_LOCK_FILE.exists()) {
                LEGACY_WATCHDOG_LOCK_FILE.delete();
            }
            File legacyTmp = new File(LOCK_DIR, "ime_lease.txt.tmp");
            if (legacyTmp.exists()) {
                legacyTmp.delete();
            }
        } catch (Throwable ignored) {
        }
    }

    /**
     * Writes `LEASE_FILE` (`PID` + `PREV_IME`, no heartbeat timestamp) **ONLY ONCE** when `OpenMeldServer`
     * switches `default_input_method` to `MELD_IME_ID`, and ensures the stdin-pipe watchdog is running.
     * Performs ZERO disk writes if the lease for `prevIme` is already recorded for this server session.
     */
    public static synchronized void acquireLeaseOnImeSwitch(String prevIme) {
        if (prevIme == null || prevIme.isEmpty() || MELD_IME_ID.equals(prevIme) || "null".equalsIgnoreCase(prevIme)) {
            return;
        }
        String trimmed = prevIme.trim();
        ensureWatchdogProcessRunning(trimmed);
        if (trimmed.equals(activeLeasedIme)) {
            return;
        }
        try {
            if (!LOCK_DIR.exists()) {
                LOCK_DIR.mkdirs();
            }
            String content = "PID=" + Process.myPid() + "\n"
                    + "PREV_IME=" + trimmed + "\n";
            File tmp = new File(LOCK_DIR, "ime_lease.txt.tmp");
            try (FileOutputStream fos = new FileOutputStream(tmp)) {
                fos.write(content.getBytes(StandardCharsets.UTF_8));
            }
            if (!tmp.renameTo(LEASE_FILE)) {
                try (FileOutputStream fos = new FileOutputStream(LEASE_FILE)) {
                    fos.write(content.getBytes(StandardCharsets.UTF_8));
                }
                tmp.delete();
            }
            activeLeasedIme = trimmed;
        } catch (Throwable t) {
            System.err.println("[OpenMeld-Watchdog] Failed to write one-shot IME lease: " + t.getMessage());
        }
    }

    public static synchronized void releaseLeaseAndRestore(String prevIme) {
        String targetIme = (prevIme != null && !prevIme.isEmpty() && !MELD_IME_ID.equals(prevIme))
                ? prevIme.trim()
                : activeLeasedIme;
        if (targetIme == null || targetIme.isEmpty()) {
            LeaseInfo existing = readLeaseFile();
            if (existing != null) {
                targetIme = existing.prevIme;
            }
        }
        activeLeasedIme = null;
        if (LEASE_FILE.exists()) {
            LEASE_FILE.delete();
        }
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
        try (BufferedReader br = new BufferedReader(
                new InputStreamReader(new FileInputStream(LEASE_FILE), StandardCharsets.UTF_8))) {
            String line;
            while ((line = br.readLine()) != null) {
                line = line.trim();
                if (line.startsWith("PID=")) {
                    pid = Integer.parseInt(line.substring(4).trim());
                } else if (line.startsWith("PREV_IME=")) {
                    prevIme = line.substring(9).trim();
                }
            }
        } catch (Throwable ignored) {
            return null;
        }
        if (prevIme == null || prevIme.isEmpty()) {
            return null;
        }
        return new LeaseInfo(pid, prevIme);
    }

    private static synchronized void ensureWatchdogProcessRunning(String fallbackPrevIme) {
        if (watchdogProcess != null && watchdogProcess.isAlive() && watchdogStdin != null) {
            return;
        }
        closeWatchdogPipeQuietly();
        String classPath = System.getProperty("java.class.path", "");
        if (classPath.isEmpty()) {
            return;
        }
        try {
            ProcessBuilder pb = (fallbackPrevIme != null && !fallbackPrevIme.isEmpty())
                    ? new ProcessBuilder(
                            "/system/bin/app_process",
                            "/",
                            "--nice-name=openmeld_ime_watchdog",
                            ImeWatchdogMain.class.getName(),
                            fallbackPrevIme)
                    : new ProcessBuilder(
                            "/system/bin/app_process",
                            "/",
                            "--nice-name=openmeld_ime_watchdog",
                            ImeWatchdogMain.class.getName());
            pb.environment().put("CLASSPATH", classPath);
            // Keep stdin as an inherited anonymous pipe (ProcessBuilder.Redirect.PIPE default) so
            // kernel EOF wakes the watchdog in <1ms if OpenMeldServer dies; silence stdout/stderr to /dev/null.
            pb.redirectInput(ProcessBuilder.Redirect.PIPE);
            pb.redirectOutput(new File("/dev/null"));
            pb.redirectError(new File("/dev/null"));
            java.lang.Process proc = pb.start();
            watchdogProcess = proc;
            watchdogStdin = proc.getOutputStream();
        } catch (Throwable ignored) {
            closeWatchdogPipeQuietly();
        }
    }

    private static void closeWatchdogPipeQuietly() {
        if (watchdogStdin != null) {
            try {
                watchdogStdin.close();
            } catch (Throwable ignored) {
            }
            watchdogStdin = null;
        }
        watchdogProcess = null;
    }

    public static void main(String[] args) {
        LocalServerSocket singletonSocket = null;
        try {
            // 1. Singleton guard in abstract Linux socket namespace (0 bytes on disk!)
            try {
                singletonSocket = new LocalServerSocket(SINGLETON_ABSTRACT_SOCKET);
            } catch (Throwable alreadyBound) {
                Runtime.getRuntime().exit(0);
                return;
            }

            cleanupLegacyLockArtifacts();

            // 2. Block in kernel pipe read (0.00% CPU, 0 wakeups/hour, 0 disk I/O) while parent OpenMeldServer lives
            byte[] drain = new byte[16];
            try {
                while (System.in.read(drain) != -1) {
                    // Wait purely for pipe write-end closure (EOF == -1)
                }
            } catch (Throwable pipeClosed) {
                // Treat IOException on stdin pipe identically to EOF
            }

            // 3. Parent OpenMeldServer terminated / crashed / SIGKILL'd -> execute crash-safe restoration
            LeaseInfo lease = readLeaseFile();
            String fallbackPrevIme = (args != null && args.length > 0 && args[0] != null) ? args[0].trim() : null;
            String targetIme = (lease != null && lease.prevIme != null && !lease.prevIme.isEmpty())
                    ? lease.prevIme
                    : fallbackPrevIme;

            if (lease != null && targetIme != null && !targetIme.isEmpty() && !MELD_IME_ID.equals(targetIme)) {
                restoreImeWithRetry(targetIme);
            } else if (targetIme != null && !targetIme.isEmpty() && !MELD_IME_ID.equals(targetIme)) {
                String cur = WireProtocol.execShellCapture("settings get secure default_input_method").trim();
                if (MELD_IME_ID.equals(cur)) {
                    restoreImeWithRetry(targetIme);
                }
            }

            DisplayPowerController.recoverStalePowerOffIfNeeded();
            disableLeasedHelperActivitiesAndBrowserRole();
            if (LEASE_FILE.exists()) {
                LEASE_FILE.delete();
            }
        } catch (Throwable ignored) {
        } finally {
            if (singletonSocket != null) {
                try {
                    singletonSocket.close();
                } catch (Throwable ignored) {
                }
            }
            // ALWAYS force JVM exit so non-daemon Android framework/Binder threads can NEVER leave zombie processes!
            Runtime.getRuntime().exit(0);
        }
    }
}
