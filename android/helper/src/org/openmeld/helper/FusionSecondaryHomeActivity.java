package org.openmeld.helper;

import android.app.Activity;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.ColorDrawable;
import android.os.Build;
import android.os.Bundle;
import android.view.Gravity;
import android.view.Window;
import android.widget.FrameLayout;
import android.widget.TextView;
import android.window.OnBackInvokedCallback;
import android.window.OnBackInvokedDispatcher;

/**
 * Lightweight dark secondary-display home container (`SECONDARY_HOME`, `singleTask`, `excludeFromRecents`)
 * bound to Android 16+ `VirtualDevice` Fusion displays (`VirtualDeviceParams.Builder.setHomeComponent`)
 * and secondary VirtualDisplays so closing an app on a Fusion display never hijacks Samsung DeX
 * or falls back to OEM desktop shells.
 */
public final class FusionSecondaryHomeActivity extends Activity {
    private static final int DARK_SURFACE_COLOR = Color.parseColor("#101216");
    private static final int WORDMARK_COLOR = Color.parseColor("#38FFFFFF");

    private Object backCallbackObj;
    private TextView wordmarkView;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        Window w = getWindow();
        if (w != null) {
            w.setBackgroundDrawable(new ColorDrawable(DARK_SURFACE_COLOR));
            w.setStatusBarColor(DARK_SURFACE_COLOR);
            w.setNavigationBarColor(DARK_SURFACE_COLOR);
        }

        FrameLayout root = new FrameLayout(this);
        root.setBackgroundColor(DARK_SURFACE_COLOR);

        TextView wordmark = new TextView(this);
        wordmark.setText("OpenMeld");
        wordmark.setTextColor(WORDMARK_COLOR);
        wordmark.setTextSize(20f);
        wordmark.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        wordmark.setLetterSpacing(0.06f);

        FrameLayout.LayoutParams lp = new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.WRAP_CONTENT,
                FrameLayout.LayoutParams.WRAP_CONTENT,
                Gravity.CENTER);
        root.addView(wordmark, lp);
        this.wordmarkView = wordmark;
        setContentView(root);

        if (Build.VERSION.SDK_INT >= 33) {
            try {
                OnBackInvokedCallback cb = () -> {
                    // Absorb Back on secondary home with subtle pulse so container stays alive
                    if (wordmarkView != null) {
                        wordmarkView.animate().cancel();
                        wordmarkView.setScaleX(0.96f);
                        wordmarkView.setScaleY(0.96f);
                        wordmarkView.animate().scaleX(1.0f).scaleY(1.0f).setDuration(140L).start();
                    }
                };
                getOnBackInvokedDispatcher().registerOnBackInvokedCallback(
                        OnBackInvokedDispatcher.PRIORITY_DEFAULT, cb);
                backCallbackObj = cb;
            } catch (Throwable ignored) {
            }
        }
    }

    @Override
    protected void onStop() {
        if (wordmarkView != null) {
            wordmarkView.animate().cancel();
            wordmarkView.setScaleX(1.0f);
            wordmarkView.setScaleY(1.0f);
        }
        super.onStop();
    }

    @Override
    protected void onDestroy() {
        if (Build.VERSION.SDK_INT >= 33 && backCallbackObj instanceof OnBackInvokedCallback) {
            try {
                getOnBackInvokedDispatcher().unregisterOnBackInvokedCallback((OnBackInvokedCallback) backCallbackObj);
            } catch (Throwable ignored) {
            }
            backCallbackObj = null;
        }
        super.onDestroy();
    }

    @Override
    @SuppressWarnings("deprecation")
    public void onBackPressed() {
        // Intentional no-op on secondary home
    }
}
