package org.openmeld.server;

import android.accessibilityservice.AccessibilityServiceInfo;
import android.app.Notification;
import android.app.UiAutomation;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Rect;
import android.os.HandlerThread;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Base64;
import android.util.SparseArray;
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
 * On-demand Multi-Display Accessibility UI observer for OpenMeld's MCP Server ("Android Use").
 * Multi-display UI inspection features:
 * - Connects with `FLAG_DONT_SUPPRESS_ACCESSIBILITY_SERVICES (1)` so user accessibility services stay alive.
 * - Sets `serviceInfo.flags |= 80` (`FLAG_REPORT_VIEW_IDS [16] | FLAG_RETRIEVE_INTERACTIVE_WINDOWS [64]`).
 * - Performs an event-driven UI settle wait so post-tap animations/transitions finish before snapshotting.
 * - Inspects `uiAutomation.getWindowsOnAllDisplays()` across BOTH Display 0 AND Fusion VirtualDisplays (`displayId > 0`).
 * - Collects up to 600 interactive/semantic UI nodes.
 * - Auto-disconnects after 60s of inactivity.
 */
public final class McpUiObserver {
    private static final long IDLE_DISCONNECT_SECONDS = 60L;
    private static final int MAX_OBSERVED_NODES = 600;
    private static final int SERVICE_FLAGS_VIEW_IDS_AND_WINDOWS = 16 | 64; // 80
    private static final long SETTLE_QUIET_MS = 120L;
    private static final long SETTLE_MAX_WAIT_MS = 550L;

    private final Context systemContext;
    private HandlerThread handlerThread;
    private UiAutomation uiAutomation;
    private final List<String> recentToasts = new ArrayList<>();
    private final List<String> recentAppNotifications = new ArrayList<>();
    private String currentForegroundPkg = "";
    private long lastUiChurnUptimeMs = 0L;
    private final Object churnMonitor = new Object();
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
                if ((evType & (AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED
                        | AccessibilityEvent.TYPE_WINDOW_CONTENT_CHANGED
                        | AccessibilityEvent.TYPE_WINDOWS_CHANGED
                        | AccessibilityEvent.TYPE_VIEW_SCROLLED)) != 0) {
                    synchronized (churnMonitor) {
                        lastUiChurnUptimeMs = SystemClock.uptimeMillis();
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

    private void awaitBriefUiSettle() {
        long deadline = SystemClock.uptimeMillis() + SETTLE_MAX_WAIT_MS;
        synchronized (churnMonitor) {
            while (true) {
                long now = SystemClock.uptimeMillis();
                if (now >= deadline) {
                    return;
                }
                long sinceChurn = (lastUiChurnUptimeMs == 0L) ? SETTLE_QUIET_MS : (now - lastUiChurnUptimeMs);
                if (sinceChurn >= SETTLE_QUIET_MS) {
                    return;
                }
                long waitMs = Math.min(SETTLE_QUIET_MS - sinceChurn, deadline - now);
                if (waitMs <= 0) {
                    return;
                }
                try {
                    churnMonitor.wait(waitMs);
                } catch (InterruptedException e) {
                    Thread.currentThread().interrupt();
                    return;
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
        int[] phys = DisplaySessionManager.queryRotatedDisplayMetrics(systemContext);
        UiAutomation ua = ensureConnected();
        JSONArray elements = new JSONArray();
        String fgPkg = "";
        String shotB64 = null;

        if (ua != null) {
            awaitBriefUiSettle();

            int[] counter = new int[]{0};
            boolean collectedFromWindows = false;

            // Multi-Display Traversal: Display 0 + all secondary Fusion VirtualDisplays!
            try {
                SparseArray<List<AccessibilityWindowInfo>> allDisplays = ua.getWindowsOnAllDisplays();
                if (allDisplays != null && allDisplays.size() > 0) {
                    for (int d = 0; d < allDisplays.size(); d++) {
                        int dispId = allDisplays.keyAt(d);
                        List<AccessibilityWindowInfo> windows = allDisplays.valueAt(d);
                        if (windows == null) continue;
                        for (AccessibilityWindowInfo win : windows) {
                            if (win == null) continue;
                            int type = win.getType();
                            if (type != AccessibilityWindowInfo.TYPE_APPLICATION
                                    && type != AccessibilityWindowInfo.TYPE_SYSTEM
                                    && type != AccessibilityWindowInfo.TYPE_SPLIT_SCREEN_DIVIDER) {
                                continue;
                            }
                            AccessibilityNodeInfo root = win.getRoot();
                            if (root != null) {
                                collectedFromWindows = true;
                                if ((win.isActive() || win.isFocused() || fgPkg.isEmpty())
                                        && type == AccessibilityWindowInfo.TYPE_APPLICATION
                                        && root.getPackageName() != null) {
                                    fgPkg = root.getPackageName().toString();
                                }
                                collectNodes(root, dispId, elements, counter);
                                root.recycle();
                            }
                        }
                    }
                }
            } catch (Throwable ignored) {
            }

            // Fallback to single active window if getWindowsOnAllDisplays returned no roots
            if (!collectedFromWindows) {
                AccessibilityNodeInfo root = ua.getRootInActiveWindow();
                if (root != null) {
                    if (root.getPackageName() != null) {
                        fgPkg = root.getPackageName().toString();
                    }
                    collectNodes(root, 0, elements, counter);
                    root.recycle();
                }
            }

            if (!fgPkg.isEmpty()) {
                synchronized (this) {
                    currentForegroundPkg = fgPkg;
                }
            }

            if (includeScreenshot) {
                try {
                    Bitmap bmp = ua.takeScreenshot();
                    if (bmp != null) {
                        ByteArrayOutputStream bos = new ByteArrayOutputStream();
                        bmp.compress(Bitmap.CompressFormat.PNG, 85, bos);
                        bmp.recycle();
                        shotB64 = Base64.encodeToString(bos.toByteArray(), Base64.NO_WRAP);
                    }
                } catch (Throwable ignored) {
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
        resp.put("display_width", phys[0]);
        resp.put("display_height", phys[1]);
        resp.put("foreground_package", fgPkg);
        resp.put("elements", elements);
        resp.put("flashed_toasts", toastsArr);
        resp.put("app_notifications", notifsArr);
        if (shotB64 != null) {
            resp.put("screenshot_png_b64", shotB64);
        }
        writer.sendJson(resp);
    }

    private static void collectNodes(AccessibilityNodeInfo node, int displayId, JSONArray out, int[] idx) {
        if (node == null || !node.isVisibleToUser() || idx[0] >= MAX_OBSERVED_NODES) {
            return;
        }
        String text = node.getText() != null ? node.getText().toString().trim() : "";
        if (text.isEmpty() && node.getHintText() != null) {
            text = node.getHintText().toString().trim();
        }
        String desc = node.getContentDescription() != null ? node.getContentDescription().toString().trim() : "";
        boolean clickable = node.isClickable() || node.isLongClickable() || node.isCheckable();
        boolean editable = node.isEditable();
        boolean scrollable = node.isScrollable();

        if (clickable || editable || scrollable || !text.isEmpty() || !desc.isEmpty()) {
            Rect b = new Rect();
            node.getBoundsInScreen(b);
            if (b.width() > 0 && b.height() > 0) {
                try {
                    String resId = node.getViewIdResourceName() != null ? node.getViewIdResourceName() : "";
                    if (displayId > 0 && !resId.startsWith("[d")) {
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
                collectNodes(child, displayId, out, idx);
                child.recycle();
            }
        }
    }
}
