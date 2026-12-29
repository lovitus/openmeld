package org.openmeld.helper;

import android.app.Activity;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;

import org.json.JSONObject;

import java.util.concurrent.atomic.AtomicLong;

/**
 * Leased Fusion URL handoff trampoline (`open_url_on_host`):
 * Enabled only while an OpenMeld Desktop session is active so tapping web links inside mirrored
 * or Fusion apps forwards them cleanly to the Windows/macOS desktop browser.
 */
public final class MeldLinkBrowserActivity extends Activity {
    private static final AtomicLong REQ_SEQ = new AtomicLong(1L);

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        overridePendingTransition(0, 0);
        HelperWire.ensureStarted();
        Intent intent = getIntent();
        Uri data = (intent != null) ? intent.getData() : null;
        if (data != null) {
            String scheme = data.getScheme();
            if ("http".equalsIgnoreCase(scheme) || "https".equalsIgnoreCase(scheme)) {
                try {
                    JSONObject ev = new JSONObject();
                    ev.put("type", "open_url_on_host");
                    ev.put("request_id", REQ_SEQ.getAndIncrement());
                    ev.put("url", data.toString());
                    HelperWire.sendJson(ev);
                } catch (Exception ignored) {
                }
            }
        }
        finish();
        overridePendingTransition(0, 0);
    }
}
