package org.openmeld.server;

import android.app.UiAutomation;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Rect;
import android.os.HandlerThread;
import android.os.Looper;
import android.util.Base64;
import android.view.accessibility.AccessibilityEvent;
import android.view.accessibility.AccessibilityNodeInfo;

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
 * On-demand Accessibility UI observer for OpenMeld's 9-tool MCP Server ("Android Use").
 * Enables UiAutomation ONLY while an AI request is active and automatically disconnects
 * 60 seconds after the last request so sensitive apps do not see persistent accessibility.
 */
public final class McpUiObserver {
    private static final long IDLE_DISCONNECT_SECONDS = 60L;

    private final Context systemContext;
    private HandlerThread handlerThread;
    private UiAutomation uiAutomation;
    private final List<String> recentToasts = new ArrayList<>();
    private final List<String> recentAppNotifications = new ArrayList<>();
    private String currentForegroundPkg = "";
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

            uiAutomation.setOnAccessibilityEventListener(event -> {
                if (event == null) return;
                CharSequence pkgCs = event.getPackageName();
                String pkg = pkgCs != null ? pkgCs.toString() : "";
                if (event.getEventType() == AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED && !pkg.isEmpty()) {
                    synchronized (McpUiObserver.this) {
                        currentForegroundPkg = pkg;
                    }
                } else if (event.getEventType() == AccessibilityEvent.TYPE_NOTIFICATION_STATE_CHANGED) {
                    String text = event.getText() != null ? event.getText().toString() : "";
                    if (!text.isEmpty() && !"[]".equals(text)) {
                        String cls = event.getClassName() != null ? event.getClassName().toString() : "";
                        synchronized (McpUiObserver.this) {
                            if (cls.contains("Toast")) {
                                if (recentToasts.size() < 12) recentToasts.add(text);
                            } else if (pkg.equals(currentForegroundPkg)) {
                                if (recentAppNotifications.size() < 12) recentAppNotifications.add(text);
                            }
                        }
                    }
                }
            });
            return uiAutomation;
        } catch (Throwable t) {
            uiAutomation = null;
            return null;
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
            AccessibilityNodeInfo root = ua.getRootInActiveWindow();
            if (root != null) {
                if (root.getPackageName() != null) {
                    fgPkg = root.getPackageName().toString();
                    synchronized (this) {
                        currentForegroundPkg = fgPkg;
                    }
                }
                int[] counter = new int[]{0};
                collectNodes(root, elements, counter);
                root.recycle();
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

    private static void collectNodes(AccessibilityNodeInfo node, JSONArray out, int[] idx) {
        if (node == null || !node.isVisibleToUser() || idx[0] >= 180) {
            return;
        }
        String text = node.getText() != null ? node.getText().toString().trim() : "";
        String desc = node.getContentDescription() != null ? node.getContentDescription().toString().trim() : "";
        boolean clickable = node.isClickable();
        boolean editable = node.isEditable();
        boolean scrollable = node.isScrollable();

        if (clickable || editable || scrollable || !text.isEmpty() || !desc.isEmpty()) {
            Rect b = new Rect();
            node.getBoundsInScreen(b);
            if (b.width() > 0 && b.height() > 0) {
                try {
                    JSONObject item = new JSONObject();
                    item.put("index", idx[0]++);
                    item.put("class_name", node.getClassName() != null ? node.getClassName().toString() : "");
                    item.put("resource_id", node.getViewIdResourceName() != null ? node.getViewIdResourceName() : "");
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
            AccessibilityNodeInfo child = node.getChild(i);
            if (child != null) {
                collectNodes(child, out, idx);
                child.recycle();
            }
        }
    }
}
