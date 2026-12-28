package org.openmeld.helper;

import android.appwidget.AppWidgetHost;
import android.appwidget.AppWidgetHostView;
import android.appwidget.AppWidgetManager;
import android.appwidget.AppWidgetProviderInfo;
import android.content.ComponentName;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.view.MotionEvent;
import android.view.View;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * Hosts real Android home-screen widgets via AppWidgetHost and renders live PNG snapshots
 * for pinned desktop widget windows on Windows & macOS.
 */
public final class MeldWidgetController {
    private static final int HOST_ID = 0x4D4C;
    private final Context context;
    private final AppWidgetManager widgetManager;
    private final AppWidgetHost widgetHost;
    private final Handler mainHandler = new Handler(Looper.getMainLooper());
    private final Map<Integer, AppWidgetHostView> boundViews = new HashMap<>();

    public MeldWidgetController(Context context) {
        this.context = context;
        this.widgetManager = AppWidgetManager.getInstance(context);
        this.widgetHost = new AppWidgetHost(context, HOST_ID);
    }

    public void start() {
        mainHandler.post(() -> {
            try { widgetHost.startListening(); } catch (Throwable ignored) {}
        });
    }

    public void stop() {
        mainHandler.post(() -> {
            try { widgetHost.stopListening(); } catch (Throwable ignored) {}
            boundViews.clear();
        });
    }

    public void sendInstalledProviders() {
        try {
            JSONArray arr = new JSONArray();
            if (widgetManager != null) {
                List<AppWidgetProviderInfo> providers = widgetManager.getInstalledProviders();
                for (AppWidgetProviderInfo info : providers) {
                    JSONObject item = new JSONObject();
                    item.put("provider", info.provider.flattenToShortString());
                    item.put("label", info.loadLabel(context.getPackageManager()));
                    item.put("min_width_dp", info.minWidth);
                    item.put("min_height_dp", info.minHeight);
                    arr.put(item);
                }
            }
            JSONObject resp = new JSONObject();
            resp.put("type", "list_widgets_response");
            resp.put("providers", arr);
            HelperWire.sendJson(resp);
        } catch (Exception ignored) {
        }
    }

    public void bindWidget(final String providerFlat, final int widthDp, final int heightDp) {
        mainHandler.post(() -> {
            if (widgetManager == null) return;
            ComponentName cn = ComponentName.unflattenFromString(providerFlat);
            if (cn == null) return;
            AppWidgetProviderInfo matched = null;
            for (AppWidgetProviderInfo info : widgetManager.getInstalledProviders()) {
                if (cn.equals(info.provider)) {
                    matched = info;
                    break;
                }
            }
            if (matched == null) return;

            int appWidgetId = widgetHost.allocateAppWidgetId();
            boolean bound = widgetManager.bindAppWidgetIdIfAllowed(appWidgetId, cn);
            if (!bound) {
                // Grant bind permission via privileged shell if running alongside UID 2000 server
                return;
            }
            float density = context.getResources().getDisplayMetrics().density;
            int pxW = Math.max(200, (int) (widthDp * density));
            int pxH = Math.max(120, (int) (heightDp * density));

            AppWidgetHostView view = widgetHost.createView(context, appWidgetId, matched);
            view.setAppWidget(appWidgetId, matched);
            boundViews.put(appWidgetId, view);
            renderAndSend(appWidgetId, view, pxW, pxH);
        });
    }

    public void unbindWidget(final int widgetId) {
        mainHandler.post(() -> {
            boundViews.remove(widgetId);
            try { widgetHost.deleteAppWidgetId(widgetId); } catch (Exception ignored) {}
        });
    }

    public void tapWidget(final int widgetId, final float x, final float y) {
        mainHandler.post(() -> {
            AppWidgetHostView v = boundViews.get(widgetId);
            if (v == null) return;
            long now = SystemClock.uptimeMillis();
            MotionEvent down = MotionEvent.obtain(now, now, MotionEvent.ACTION_DOWN, x, y, 0);
            MotionEvent up = MotionEvent.obtain(now, now + 35, MotionEvent.ACTION_UP, x, y, 0);
            v.dispatchTouchEvent(down);
            v.dispatchTouchEvent(up);
            down.recycle();
            up.recycle();
            mainHandler.postDelayed(() -> renderAndSend(widgetId, v, v.getWidth(), v.getHeight()), 180);
        });
    }

    private void renderAndSend(int widgetId, AppWidgetHostView view, int w, int h) {
        try {
            int widthSpec = View.MeasureSpec.makeMeasureSpec(w, View.MeasureSpec.EXACTLY);
            int heightSpec = View.MeasureSpec.makeMeasureSpec(h, View.MeasureSpec.EXACTLY);
            view.measure(widthSpec, heightSpec);
            view.layout(0, 0, w, h);

            Bitmap bmp = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888);
            Canvas canvas = new Canvas(bmp);
            view.draw(canvas);
            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            bmp.compress(Bitmap.CompressFormat.PNG, 90, bos);
            bmp.recycle();
            HelperWire.sendWidgetPng(widgetId, w, h, bos.toByteArray());
        } catch (Throwable ignored) {
        }
    }
}
