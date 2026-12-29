package org.openmeld.helper;

import android.app.Presentation;
import android.appwidget.AppWidgetHost;
import android.appwidget.AppWidgetHostView;
import android.appwidget.AppWidgetManager;
import android.appwidget.AppWidgetProviderInfo;
import android.content.ComponentName;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Picture;
import android.graphics.PixelFormat;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.Image;
import android.media.ImageReader;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewGroup;
import android.view.ViewTreeObserver;
import android.widget.FrameLayout;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * Hardware-Accelerated Desktop Widget Renderer:
 * - Creates an offscreen private `VirtualDisplay` (`"openmeld-widgets"`, `flags = 10` =
 *   `VIRTUAL_DISPLAY_FLAG_PRESENTATION [2] | VIRTUAL_DISPLAY_FLAG_OWN_CONTENT_ONLY [8]`) backed by `ImageReader`.
 * - Attaches an `android.app.Presentation` window hosting a 2D shelf-packed `FrameLayout` atlas (`maxWidth <= 4096`)
 *   so every `AppWidgetHostView` is genuinely attached to a live hardware-accelerated `Window`
 *   (fixing modern Android 12-16 Glance, RenderNode, ListView/StackView, and rounded-outline widgets!).
 * - Observes live widget invalidations via `ViewTreeObserver.OnPreDrawListener` + `onDescendantInvalidated`,
 *   records dirty slots via `Picture`, and streams snapshots over `HelperWire.sendWidgetPng` (`FrameType 0x07`).
 */
public final class MeldWidgetController {
    private static final int HOST_ID = 0x4D4C;
    private static final int PRIVATE_WIDGET_VD_FLAGS =
            DisplayManager.VIRTUAL_DISPLAY_FLAG_PRESENTATION | DisplayManager.VIRTUAL_DISPLAY_FLAG_OWN_CONTENT_ONLY; // 10
    private static final int ATLAS_MAX_WIDTH = 4096;

    private static final class WidgetSlot {
        final int widgetId;
        int widthPx;
        int heightPx;
        int widthDp;
        int heightDp;
        int leftPx;
        int topPx;
        WidgetSlotLayout container;
        AppWidgetHostView hostView;
        volatile boolean dirty = true;
        long lastCaptureUptimeMs = 0L;

        WidgetSlot(int widgetId, int widthPx, int heightPx, int widthDp, int heightDp) {
            this.widgetId = widgetId;
            this.widthPx = widthPx;
            this.heightPx = heightPx;
            this.widthDp = widthDp;
            this.heightDp = heightDp;
        }
    }

    private static final class WidgetSlotLayout extends FrameLayout {
        private final WidgetSlot slot;

        WidgetSlotLayout(Context context, WidgetSlot slot) {
            super(context);
            this.slot = slot;
        }

        @Override
        public void onDescendantInvalidated(View child, View target) {
            super.onDescendantInvalidated(child, target);
            slot.dirty = true;
        }

        @Override
        protected void onLayout(boolean changed, int left, int top, int right, int bottom) {
            super.onLayout(changed, left, top, right, bottom);
            slot.dirty = true;
        }
    }

    private final Context context;
    private final AppWidgetManager widgetManager;
    private final AppWidgetHost widgetHost;
    private final Handler mainHandler = new Handler(Looper.getMainLooper());
    private final ExecutorService encodeExecutor = Executors.newSingleThreadExecutor();
    private final Map<Integer, WidgetSlot> slots = new LinkedHashMap<>();

    private VirtualDisplay privateDisplay;
    private ImageReader imageReader;
    private Presentation presentation;
    private FrameLayout atlasRoot;
    private int currentAtlasW = 0;
    private int currentAtlasH = 0;

    private final ViewTreeObserver.OnPreDrawListener preDrawListener = () -> {
        long now = SystemClock.uptimeMillis();
        for (WidgetSlot slot : slots.values()) {
            if (slot.dirty
                    && slot.container != null
                    && slot.container.getWidth() > 0
                    && slot.container.getHeight() > 0
                    && (now - slot.lastCaptureUptimeMs >= 100L)) {
                slot.lastCaptureUptimeMs = now;
                captureDirtySlot(slot);
            }
        }
        return true;
    };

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
            slots.clear();
            teardownPresentationLocked();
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
                try { widgetHost.deleteAppWidgetId(appWidgetId); } catch (Throwable ignored) {}
                return;
            }
            int safeWdp = Math.max(120, widthDp);
            int safeHdp = Math.max(80, heightDp);
            float density = context.getResources().getDisplayMetrics().density;
            int pxW = Math.max(200, Math.min(2048, Math.round(safeWdp * density)));
            int pxH = Math.max(120, Math.min(2048, Math.round(safeHdp * density)));

            WidgetSlot slot = new WidgetSlot(appWidgetId, pxW, pxH, safeWdp, safeHdp);
            slots.put(appWidgetId, slot);
            rebuildAtlasAndPresentation(appWidgetId, matched);
        });
    }

    public void unbindWidget(final int widgetId) {
        mainHandler.post(() -> {
            WidgetSlot removed = slots.remove(widgetId);
            if (removed != null && atlasRoot != null && removed.container != null) {
                atlasRoot.removeView(removed.container);
            }
            try { widgetHost.deleteAppWidgetId(widgetId); } catch (Exception ignored) {}
            if (slots.isEmpty()) {
                teardownPresentationLocked();
            } else {
                rebuildAtlasAndPresentation(-1, null);
            }
        });
    }

    public void tapWidget(final int widgetId, final float x, final float y) {
        mainHandler.post(() -> {
            final WidgetSlot slot = slots.get(widgetId);
            if (slot == null || slot.hostView == null) return;
            long now = SystemClock.uptimeMillis();
            MotionEvent down = MotionEvent.obtain(now, now, MotionEvent.ACTION_DOWN, x, y, 0);
            MotionEvent up = MotionEvent.obtain(now, now + 35, MotionEvent.ACTION_UP, x, y, 0);
            slot.hostView.dispatchTouchEvent(down);
            slot.hostView.dispatchTouchEvent(up);
            down.recycle();
            up.recycle();
            slot.dirty = true;
            if (slot.container != null) {
                slot.container.invalidate();
            }
            mainHandler.postDelayed(() -> captureDirtySlot(slot), 150L);
        });
    }

    private void rebuildAtlasAndPresentation(int newlyAddedId, AppWidgetProviderInfo newlyAddedInfo) {
        if (slots.isEmpty()) {
            teardownPresentationLocked();
            return;
        }
        // 2D shelf packing across the private Presentation surface
        int curX = 0;
        int curY = 0;
        int rowH = 0;
        int atlasW = 0;
        for (WidgetSlot slot : slots.values()) {
            if (curX > 0 && curX + slot.widthPx > ATLAS_MAX_WIDTH) {
                curY += rowH;
                curX = 0;
                rowH = 0;
            }
            slot.leftPx = curX;
            slot.topPx = curY;
            curX += slot.widthPx;
            rowH = Math.max(rowH, slot.heightPx);
            atlasW = Math.max(atlasW, curX);
        }
        int atlasH = Math.max(1, curY + rowH);
        atlasW = Math.max(1, atlasW);
        int densityDpi = context.getResources().getDisplayMetrics().densityDpi;

        try {
            DisplayManager dm = (DisplayManager) context.getSystemService(Context.DISPLAY_SERVICE);
            if (dm != null) {
                if (privateDisplay == null) {
                    ImageReader ir = ImageReader.newInstance(atlasW, atlasH, PixelFormat.RGBA_8888, 2);
                    ir.setOnImageAvailableListener(reader -> {
                        try (Image img = reader.acquireLatestImage()) {
                            // Drain buffer queue so Presentation VSync continues smoothly
                        } catch (Throwable ignored) {
                        }
                    }, mainHandler);
                    imageReader = ir;
                    privateDisplay = dm.createVirtualDisplay(
                            "openmeld-widgets",
                            atlasW,
                            atlasH,
                            densityDpi,
                            ir.getSurface(),
                            PRIVATE_WIDGET_VD_FLAGS);
                    if (privateDisplay != null) {
                        presentation = new Presentation(context, privateDisplay.getDisplay());
                        atlasRoot = new FrameLayout(presentation.getContext());
                        presentation.setContentView(atlasRoot, new ViewGroup.LayoutParams(
                                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
                        presentation.show();
                        atlasRoot.getViewTreeObserver().addOnPreDrawListener(preDrawListener);
                    }
                } else if (atlasW != currentAtlasW || atlasH != currentAtlasH) {
                    ImageReader ir = ImageReader.newInstance(atlasW, atlasH, PixelFormat.RGBA_8888, 2);
                    ir.setOnImageAvailableListener(reader -> {
                        try (Image img = reader.acquireLatestImage()) {
                        } catch (Throwable ignored) {
                        }
                    }, mainHandler);
                    privateDisplay.resize(atlasW, atlasH, densityDpi);
                    privateDisplay.setSurface(ir.getSurface());
                    if (imageReader != null) {
                        try { imageReader.close(); } catch (Throwable ignored) {}
                    }
                    imageReader = ir;
                }
                currentAtlasW = atlasW;
                currentAtlasH = atlasH;
            }
        } catch (Throwable ignored) {
        }

        Context viewCtx = (presentation != null) ? presentation.getContext() : context;
        for (WidgetSlot slot : slots.values()) {
            if (slot.container == null) {
                AppWidgetProviderInfo info = (slot.widgetId == newlyAddedId && newlyAddedInfo != null)
                        ? newlyAddedInfo
                        : widgetManager.getAppWidgetInfo(slot.widgetId);
                WidgetSlotLayout wrap = new WidgetSlotLayout(viewCtx, slot);
                AppWidgetHostView hv = widgetHost.createView(viewCtx, slot.widgetId, info);
                hv.setAppWidget(slot.widgetId, info);
                wrap.addView(hv, new FrameLayout.LayoutParams(
                        ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
                slot.container = wrap;
                slot.hostView = hv;
                if (atlasRoot != null) {
                    atlasRoot.addView(wrap);
                }
            }
            FrameLayout.LayoutParams lp = new FrameLayout.LayoutParams(slot.widthPx, slot.heightPx);
            lp.leftMargin = slot.leftPx;
            lp.topMargin = slot.topPx;
            slot.container.setLayoutParams(lp);
            if (Build.VERSION.SDK_INT >= 31 && slot.hostView != null) {
                try {
                    slot.hostView.updateAppWidgetSize(
                            new Bundle(), slot.widthDp, slot.heightDp, slot.widthDp, slot.heightDp);
                } catch (Throwable ignored) {
                }
            }
            slot.dirty = true;
        }

        // Fallback immediate render if Presentation creation was blocked on a non-standard device
        if (presentation == null && newlyAddedId >= 0) {
            WidgetSlot slot = slots.get(newlyAddedId);
            if (slot != null) {
                renderDetachedFallback(slot);
            }
        } else if (newlyAddedId >= 0) {
            final WidgetSlot added = slots.get(newlyAddedId);
            if (added != null) {
                mainHandler.postDelayed(() -> captureDirtySlot(added), 120L);
            }
        }
    }

    private void captureDirtySlot(final WidgetSlot slot) {
        if (slot == null || slot.container == null) return;
        final int w = slot.container.getWidth() > 0 ? slot.container.getWidth() : slot.widthPx;
        final int h = slot.container.getHeight() > 0 ? slot.container.getHeight() : slot.heightPx;
        if (w <= 0 || h <= 0) return;
        slot.dirty = false;

        try {
            final Picture picture = new Picture();
            Canvas recCanvas = picture.beginRecording(w, h);
            slot.container.draw(recCanvas);
            picture.endRecording();
            final int id = slot.widgetId;

            encodeExecutor.execute(() -> {
                Bitmap hwOrSw = null;
                Bitmap sw = null;
                try {
                    if (Build.VERSION.SDK_INT >= 28) {
                        hwOrSw = Bitmap.createBitmap(picture, w, h, Bitmap.Config.ARGB_8888);
                        sw = (hwOrSw.getConfig() == Bitmap.Config.HARDWARE)
                                ? hwOrSw.copy(Bitmap.Config.ARGB_8888, false)
                                : hwOrSw;
                    } else {
                        sw = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888);
                        Canvas c = new Canvas(sw);
                        c.drawPicture(picture);
                    }
                    if (sw != null) {
                        ByteArrayOutputStream bos = new ByteArrayOutputStream();
                        sw.compress(Bitmap.CompressFormat.PNG, 90, bos);
                        HelperWire.sendWidgetPng(id, w, h, bos.toByteArray());
                    }
                } catch (Throwable ignored) {
                } finally {
                    if (sw != null && sw != hwOrSw) sw.recycle();
                    if (hwOrSw != null) hwOrSw.recycle();
                }
            });
        } catch (Throwable t) {
            renderDetachedFallback(slot);
        }
    }

    private void renderDetachedFallback(WidgetSlot slot) {
        if (slot == null || slot.hostView == null) return;
        try {
            int w = slot.widthPx;
            int h = slot.heightPx;
            slot.hostView.measure(
                    View.MeasureSpec.makeMeasureSpec(w, View.MeasureSpec.EXACTLY),
                    View.MeasureSpec.makeMeasureSpec(h, View.MeasureSpec.EXACTLY));
            slot.hostView.layout(0, 0, w, h);
            Bitmap bmp = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888);
            Canvas canvas = new Canvas(bmp);
            slot.hostView.draw(canvas);
            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            bmp.compress(Bitmap.CompressFormat.PNG, 90, bos);
            bmp.recycle();
            HelperWire.sendWidgetPng(slot.widgetId, w, h, bos.toByteArray());
        } catch (Throwable ignored) {
        }
    }

    private void teardownPresentationLocked() {
        if (atlasRoot != null) {
            try { atlasRoot.getViewTreeObserver().removeOnPreDrawListener(preDrawListener); } catch (Throwable ignored) {}
            atlasRoot = null;
        }
        if (presentation != null) {
            try { presentation.dismiss(); } catch (Throwable ignored) {}
            presentation = null;
        }
        if (privateDisplay != null) {
            try { privateDisplay.release(); } catch (Throwable ignored) {}
            privateDisplay = null;
        }
        if (imageReader != null) {
            try { imageReader.close(); } catch (Throwable ignored) {}
            imageReader = null;
        }
        currentAtlasW = 0;
        currentAtlasH = 0;
    }
}
