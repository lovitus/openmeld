package org.openmeld.server;

import android.accessibilityservice.AccessibilityServiceInfo;
import android.app.Notification;
import android.app.UiAutomation;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Rect;
import android.hardware.display.DisplayManager;
import android.os.HandlerThread;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Base64;
import android.util.DisplayMetrics;
import android.util.SparseArray;
import android.view.Display;
import android.view.accessibility.AccessibilityEvent;
import android.view.accessibility.AccessibilityNodeInfo;
import android.view.accessibility.AccessibilityWindowInfo;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.lang.reflect.Constructor;
import java.lang.reflect.Method;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;

/**
 * On-demand Multi-Display Accessibility UI observer for OpenMeld's MCP Server ("Android Use",
 * `McpUiMain` + `X0.R0` + `X0.S0` 1:1 parity):
 * - Connects with `FLAG_DONT_SUPPRESS_ACCESSIBILITY_SERVICES (1)` so user accessibility services stay alive.
 * - Sets `serviceInfo.flags |= 80` (`FLAG_REPORT_VIEW_IDS [16] | FLAG_RETRIEVE_INTERACTIVE_WINDOWS [64]`).
 * - Performs an event-driven UI settle wait (`X0.R0`) so post-tap animations/transitions finish before snapshotting.
 * - Inspects `uiAutomation.getWindowsOnAllDisplays()` across Display 0 AND Fusion VirtualDisplays (`displayId > 0`),
 *   filtering to a specific `display_id` when requested, sorting windows by `getLayer()` descending,
 *   detecting `TYPE_INPUT_METHOD` (`ime_visible`), and serializing up to `2,000` rich UI nodes.
 * - Auto-disconnects after 60s of inactivity.
 */
public final class McpUiObserver {
    private static final long IDLE_DISCONNECT_SECONDS = 60L;
    private static final int MAX_OBSERVED_NODES = 2000;
    private static final int SERVICE_FLAGS_VIEW_IDS_AND_WINDOWS = 16 | 64; // 80
    private static final long SETTLE_QUIET_MS = 120L;
    private static final long SETTLE_CHURN_CAP_MS = 450L;
    private static final long SETTLE_MAX_WAIT_MS = 650L;

    private final Context systemContext;
    private HandlerThread handlerThread;
    private UiAutomation uiAutomation;
    private final List<String> recentToasts = new ArrayList<>();
    private final List<String> recentAppNotifications = new ArrayList<>();
    private String currentForegroundPkg = "";

    // Event-driven UI settle state (`X0.R0`)
    private final Object churnMonitor = new Object();
    private long eventSeq = 0L;
    private long windowEventSeq = 0L;
    private long lastUiChurnUptimeMs = 0L;
    private long lastWindowChangeUptimeMs = 0L;

    private final ScheduledExecutorService idleTimer = Executors.newSingleThreadScheduledExecutor();
    private ScheduledFuture<?> disconnectFuture;

    public McpUiObserver(Context systemContext) {
        this.systemContext = systemContext;
    }

    private synchronized UiAutomation ensureConnected() {
        resetIdleShutdownTimer();
        if (uiAutomation != null) {
            return uiAutomation;
        }
        try {
            if (handlerThread == null) {
                handlerThread = new HandlerThread("OpenMeld-UiAuto");
                handlerThread.start();
            }
            Class<?> connCls = Class.forName("android.app.UiAutomationConnection");
            Class<?> iConnCls = Class.forName("android.app.IUiAutomationConnection");
            Object conn = connCls.getDeclaredConstructor().newInstance();
            Constructor<UiAutomation> ctor = UiAutomation.class.getDeclaredConstructor(Looper.class, iConnCls);
            ctor.setAccessible(true);
            uiAutomation = ctor.newInstance(handlerThread.getLooper(), conn);

            // Connect without suppressing existing accessibility services (FLAG_DONT_SUPPRESS_ACCESSIBILITY_SERVICES = 1)
            try {
                Method connectWithFlags = UiAutomation.class.getMethod("connect", int.class);
                connectWithFlags.invoke(uiAutomation, 1);
            } catch (NoSuchMethodException e) {
                Method connectPlain = UiAutomation.class.getMethod("connect");
                connectPlain.invoke(uiAutomation);
            }

            // Enable view resource IDs + multi-window/multi-display interactive windows (flags |= 80)
            try {
                AccessibilityServiceInfo info = uiAutomation.getServiceInfo();
                if (info != null) {
                    info.flags |= SERVICE_FLAGS_VIEW_IDS_AND_WINDOWS;
                    uiAutomation.setServiceInfo(info);
                }
            } catch (Throwable ignored) {
            }

            uiAutomation.setOnAccessibilityEventListener(event -> {
                if (event == null) return;
                int evType = event.getEventType();
                CharSequence pkgCs = event.getPackageName();
                String pkg = pkgCs != null ? pkgCs.toString() : "";

                if (evType == AccessibilityEvent.TYPE_NOTIFICATION_STATE_CHANGED) {
                    String text = event.getText() != null ? event.getText().toString() : "";
                    if (!text.isEmpty() && !"[]".equals(text)) {
                        boolean isToast = !(event.getParcelableData() instanceof Notification);
                        synchronized (McpUiObserver.this) {
                            if (isToast) {
                                if (recentToasts.size() < 16) recentToasts.add(text);
                            } else if (pkg.equals(currentForegroundPkg)) {
                                if (recentAppNotifications.size() < 16) recentAppNotifications.add(text);
                            }
                        }
                    }
                    return;
                }

                if (evType == AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED && !pkg.isEmpty()) {
                    synchronized (McpUiObserver.this) {
                        currentForegroundPkg = pkg;
                    }
                }
                boolean isWindowTransition = (evType == AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED
                        || evType == AccessibilityEvent.TYPE_WINDOWS_CHANGED);
                if (isWindowTransition
                        || (evType & (AccessibilityEvent.TYPE_WINDOW_CONTENT_CHANGED
                                | AccessibilityEvent.TYPE_VIEW_SCROLLED
                                | AccessibilityEvent.TYPE_VIEW_FOCUSED)) != 0) {
                    long now = SystemClock.uptimeMillis();
                    synchronized (churnMonitor) {
                        eventSeq++;
                        lastUiChurnUptimeMs = now;
                        if (isWindowTransition) {
                            windowEventSeq++;
                            lastWindowChangeUptimeMs = now;
                        }
                        churnMonitor.notifyAll();
                    }
                }
            });
            return uiAutomation;
        } catch (Throwable t) {
            uiAutomation = null;
            return null;
        }
    }

    /**
     * Event-driven UI settle wait (`X0.R0.a()` parity):
     * Waits until layout/scroll churn has been quiet for `SETTLE_QUIET_MS`, bounded by
     * `SETTLE_CHURN_CAP_MS` for continuous animations and `SETTLE_MAX_WAIT_MS` hard deadline.
     */
    private String awaitEventDrivenUiSettle() {
        long start = SystemClock.uptimeMillis();
        long deadline = start + SETTLE_MAX_WAIT_MS;
        synchronized (churnMonitor) {
            while (true) {
                long now = SystemClock.uptimeMillis();
                long quietTarget = (lastUiChurnUptimeMs == 0L) ? now : (lastUiChurnUptimeMs + SETTLE_QUIET_MS);
                long churnCap = Math.max(
                        (lastWindowChangeUptimeMs == 0L) ? start : (lastWindowChangeUptimeMs + SETTLE_QUIET_MS),
                        start + SETTLE_CHURN_CAP_MS);
                if (now >= quietTarget) {
                    return "settled";
                }
                if (now >= churnCap) {
                    return "animating";
                }
                if (now >= deadline) {
                    return "timeout";
                }
                long waitMs = Math.min(Math.min(quietTarget, churnCap), deadline) - now;
                if (waitMs <= 0L) {
                    return "settled";
                }
                try {
                    churnMonitor.wait(waitMs);
                } catch (InterruptedException e) {
                    Thread.currentThread().interrupt();
                    return "interrupted";
                }
            }
        }
    }

    private synchronized void resetIdleShutdownTimer() {
        if (disconnectFuture != null) {
            disconnectFuture.cancel(false);
        }
        disconnectFuture = idleTimer.schedule(this::disconnectNow, IDLE_DISCONNECT_SECONDS, TimeUnit.SECONDS);
    }

    public synchronized void disconnectNow() {
        if (uiAutomation != null) {
            try {
                Method disc = UiAutomation.class.getMethod("disconnect");
                disc.invoke(uiAutomation);
            } catch (Throwable ignored) {
            }
            uiAutomation = null;
        }
    }

    public void handleObserve(long reqId, boolean includeScreenshot, WireProtocol.Writer writer) throws Exception {
        handleObserve(reqId, includeScreenshot, -1, writer);
    }

    public void handleObserve(
            long reqId,
            boolean includeScreenshot,
            int requestedDisplayId,
            WireProtocol.Writer writer) throws Exception {
        int[] dispMetrics = resolveDisplayDimensions(requestedDisplayId);
        UiAutomation ua = ensureConnected();
        JSONArray elements = new JSONArray();
        String fgPkg = "";
        String shotB64 = null;
        boolean imeVisible = false;
        String settleState = "idle";

        if (ua != null) {
            settleState = awaitEventDrivenUiSettle();

            int[] counter = new int[]{0};
            boolean collectedFromWindows = false;
            AccessibilityWindowInfo screenshotWindowCandidate = null;

            // Multi-Display Traversal: Display 0 + all secondary Fusion VirtualDisplays (`getWindowsOnAllDisplays()`)
            try {
                SparseArray<List<AccessibilityWindowInfo>> allDisplays = ua.getWindowsOnAllDisplays();
                if (allDisplays != null && allDisplays.size() > 0) {
                    for (int d = 0; d < allDisplays.size(); d++) {
                        int dispId = allDisplays.keyAt(d);
                        if (requestedDisplayId >= 0 && dispId != requestedDisplayId) {
                            continue;
                        }
                        List<AccessibilityWindowInfo> rawWindows = allDisplays.valueAt(d);
                        if (rawWindows == null || rawWindows.isEmpty()) continue;

                        List<AccessibilityWindowInfo> windows = new ArrayList<>(rawWindows);
                        // Sort top-to-bottom by layer (`X0.S0` / `K0(4)` parity)
                        windows.sort((a, b) -> Integer.compare(
                                b != null ? b.getLayer() : -1,
                                a != null ? a.getLayer() : -1));

                        for (AccessibilityWindowInfo win : windows) {
                            if (win == null) continue;
                            int type = win.getType();
                            if (type == AccessibilityWindowInfo.TYPE_INPUT_METHOD) {
                                imeVisible = true;
                                continue;
                            }
                            if (type != AccessibilityWindowInfo.TYPE_APPLICATION
                                    && type != AccessibilityWindowInfo.TYPE_SYSTEM
                                    && type != AccessibilityWindowInfo.TYPE_SPLIT_SCREEN_DIVIDER) {
                                continue;
                            }
                            boolean activeOrFocused = win.isActive() || win.isFocused();
                            boolean unfocusedSystemBar = (type == AccessibilityWindowInfo.TYPE_SYSTEM && !activeOrFocused);

                            AccessibilityNodeInfo root = win.getRoot();
                            if (root != null) {
                                collectedFromWindows = true;
                                if (screenshotWindowCandidate == null && type == AccessibilityWindowInfo.TYPE_APPLICATION) {
                                    screenshotWindowCandidate = win;
                                }
                                if ((activeOrFocused || fgPkg.isEmpty())
                                        && type == AccessibilityWindowInfo.TYPE_APPLICATION
                                        && root.getPackageName() != null) {
                                    fgPkg = root.getPackageName().toString();
                                }
                                Rect winBounds = new Rect();
                                win.getBoundsInScreen(winBounds);
                                int beforeLen = elements.length();
                                collectNodes(root, dispId, requestedDisplayId < 0, winBounds, elements, counter);

                                // Matches `X0.S0.a()`: drop unfocused system status-bar clutter if none of its nodes are clickable
                                if (unfocusedSystemBar && elements.length() > beforeLen) {
                                    boolean anyClickable = false;
                                    for (int k = beforeLen; k < elements.length(); k++) {
                                        JSONObject obj = elements.optJSONObject(k);
                                        if (obj != null && obj.optBoolean("clickable", false)) {
                                            anyClickable = true;
                                            break;
                                        }
                                    }
                                    if (!anyClickable) {
                                        while (elements.length() > beforeLen) {
                                            elements.remove(elements.length() - 1);
                                            counter[0] = Math.max(0, counter[0] - 1);
                                        }
                                    }
                                }
                                root.recycle();
                            }
                        }
                    }
                }
            } catch (Throwable ignored) {
            }

            // Fallback to single active window on Display 0 if getWindowsOnAllDisplays returned no roots
            if (!collectedFromWindows && requestedDisplayId <= 0) {
                AccessibilityNodeInfo root = ua.getRootInActiveWindow();
                if (root != null) {
                    if (root.getPackageName() != null) {
                        fgPkg = root.getPackageName().toString();
                    }
                    collectNodes(root, 0, false, null, elements, counter);
                    root.recycle();
                }
            }

            if (!fgPkg.isEmpty()) {
                synchronized (this) {
                    currentForegroundPkg = fgPkg;
                }
            }

            if (includeScreenshot) {
                Bitmap bmp = captureDisplayOrWindowScreenshot(ua, requestedDisplayId, screenshotWindowCandidate);
                if (bmp != null) {
                    try {
                        ByteArrayOutputStream bos = new ByteArrayOutputStream();
                        bmp.compress(Bitmap.CompressFormat.PNG, 85, bos);
                        shotB64 = Base64.encodeToString(bos.toByteArray(), Base64.NO_WRAP);
                    } catch (Throwable ignored) {
                    } finally {
                        try { bmp.recycle(); } catch (Throwable ignored) {}
                    }
                }
            }
        }

        JSONArray toastsArr = new JSONArray();
        JSONArray notifsArr = new JSONArray();
        synchronized (this) {
            for (String t : recentToasts) toastsArr.put(t);
            for (String n : recentAppNotifications) notifsArr.put(n);
            recentToasts.clear();
            recentAppNotifications.clear();
            if (fgPkg.isEmpty()) fgPkg = currentForegroundPkg;
        }

        JSONObject resp = new JSONObject();
        resp.put("type", "mcp_observe_response");
        resp.put("req_id", reqId);
        if (requestedDisplayId >= 0) {
            resp.put("display_id", requestedDisplayId);
        }
        resp.put("display_width", dispMetrics[0]);
        resp.put("display_height", dispMetrics[1]);
        resp.put("foreground_package", fgPkg);
        resp.put("ime_visible", imeVisible);
        resp.put("settle", settleState);
        resp.put("elements", elements);
        resp.put("flashed_toasts", toastsArr);
        resp.put("app_notifications", notifsArr);
        if (shotB64 != null) {
            resp.put("screenshot_png_b64", shotB64);
        }
        writer.sendJson(resp);
    }

    private int[] resolveDisplayDimensions(int requestedDisplayId) {
        if (requestedDisplayId > 0 && systemContext != null) {
            try {
                DisplayManager dm = (DisplayManager) systemContext.getSystemService(Context.DISPLAY_SERVICE);
                if (dm != null) {
                    Display d = dm.getDisplay(requestedDisplayId);
                    if (d != null) {
                        DisplayMetrics m = new DisplayMetrics();
                        d.getRealMetrics(m);
                        if (m.widthPixels > 0 && m.heightPixels > 0) {
                            return new int[]{m.widthPixels, m.heightPixels};
                        }
                    }
                }
            } catch (Throwable ignored) {
            }
        }
        int[] phys = DisplaySessionManager.queryRotatedDisplayMetrics(systemContext);
        return new int[]{phys[0], phys[1]};
    }

    private static Bitmap captureDisplayOrWindowScreenshot(
            UiAutomation ua,
            int requestedDisplayId,
            AccessibilityWindowInfo candidateWindow) {
        // API 34+ UiAutomation.takeScreenshot(Window) captures secondary VirtualDisplay windows directly!
        if (requestedDisplayId > 0 && candidateWindow != null) {
            try {
                Method takeWin = UiAutomation.class.getMethod("takeScreenshot", android.view.Window.class);
                // Not an android.view.Window; probe hidden takeScreenshot(int windowId) if available
            } catch (Throwable ignored) {
            }
            try {
                for (Method m : UiAutomation.class.getMethods()) {
                    if ("takeScreenshot".equals(m.getName())
                            && m.getParameterCount() == 1
                            && m.getParameterTypes()[0] == AccessibilityWindowInfo.class) {
                        Object res = m.invoke(ua, candidateWindow);
                        if (res instanceof Bitmap) return (Bitmap) res;
                    }
                }
            } catch (Throwable ignored) {
            }
        }
        try {
            return ua.takeScreenshot();
        } catch (Throwable ignored) {
            return null;
        }
    }

    private static void collectNodes(
            AccessibilityNodeInfo node,
            int displayId,
            boolean prefixDisplayTag,
            Rect windowBounds,
            JSONArray out,
            int[] idx) {
        if (node == null || !node.isVisibleToUser() || idx[0] >= MAX_OBSERVED_NODES) {
            return;
        }
        String text = node.getText() != null ? node.getText().toString().trim() : "";
        if (text.isEmpty() && node.getHintText() != null) {
            text = node.getHintText().toString().trim();
        }
        String desc = node.getContentDescription() != null ? node.getContentDescription().toString().trim() : "";
        boolean rawClickable = node.isClickable();
        boolean longClickable = node.isLongClickable();
        boolean checkable = node.isCheckable();
        boolean checked = node.isChecked();
        boolean clickable = rawClickable || longClickable || checkable;
        boolean editable = node.isEditable();
        boolean scrollable = node.isScrollable();
        boolean focused = node.isFocused();
        boolean selected = node.isSelected();
        boolean enabled = node.isEnabled();
        boolean password = node.isPassword();

        if (clickable || editable || scrollable || focused || !text.isEmpty() || !desc.isEmpty()) {
            Rect b = new Rect();
            node.getBoundsInScreen(b);
            boolean inWindow = (windowBounds == null || windowBounds.isEmpty() || Rect.intersects(windowBounds, b));
            if (inWindow && b.width() > 0 && b.height() > 0) {
                try {
                    String resId = node.getViewIdResourceName() != null ? node.getViewIdResourceName() : "";
                    if (prefixDisplayTag && displayId > 0 && !resId.startsWith("[d")) {
                        resId = "[d" + displayId + "]" + resId;
                    }
                    JSONObject item = new JSONObject();
                    item.put("index", idx[0]++);
                    item.put("class_name", node.getClassName() != null ? node.getClassName().toString() : "");
                    item.put("resource_id", resId);
                    item.put("text", text);
                    item.put("content_desc", desc);
                    item.put("clickable", clickable);
                    item.put("editable", editable);
                    item.put("scrollable", scrollable);
                    item.put("long_clickable", longClickable);
                    item.put("checkable", checkable);
                    item.put("checked", checked);
                    item.put("focused", focused);
                    item.put("selected", selected);
                    item.put("enabled", enabled);
                    item.put("password", password);
                    if (displayId > 0) {
                        item.put("display_id", displayId);
                    }
                    JSONArray bounds = new JSONArray();
                    bounds.put(b.left).put(b.top).put(b.right).put(b.bottom);
                    item.put("bounds", bounds);
                    out.put(item);
                } catch (Exception ignored) {
                }
            }
        }

        int count = node.getChildCount();
        for (int i = 0; i < count; i++) {
            if (idx[0] >= MAX_OBSERVED_NODES) break;
            AccessibilityNodeInfo child = node.getChild(i);
            if (child != null) {
                collectNodes(child, displayId, prefixDisplayTag, windowBounds, out, idx);
                child.recycle();
            }
        }
    }
}
