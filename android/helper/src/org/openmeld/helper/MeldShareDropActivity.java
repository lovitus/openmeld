package org.openmeld.helper;

import android.app.Activity;
import android.content.Intent;
import android.database.Cursor;
import android.net.Uri;
import android.os.Bundle;
import android.provider.OpenableColumns;
import android.widget.Toast;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.util.ArrayList;
import java.util.UUID;

/**
 * Receives Android "Send to OpenMeld Desktop" shares & drag-out URIs, stages them cleanly,
 * and pushes `drag_out_offer_from_android` to the connected Windows / macOS desktop.
 */
public final class MeldShareDropActivity extends Activity {
    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        HelperWire.ensureStarted();
        Intent intent = getIntent();
        if (intent != null) {
            ArrayList<Uri> uris = new ArrayList<>();
            if (Intent.ACTION_SEND.equals(intent.getAction())) {
                Uri u = intent.getParcelableExtra(Intent.EXTRA_STREAM);
                if (u != null) uris.add(u);
            } else if (Intent.ACTION_SEND_MULTIPLE.equals(intent.getAction())) {
                ArrayList<Uri> list = intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM);
                if (list != null) uris.addAll(list);
            }
            if (!uris.isEmpty()) {
                stageAndOfferUris(uris);
                Toast.makeText(this, "Sent to OpenMeld Desktop", Toast.LENGTH_SHORT).show();
            }
        }
        finish();
    }

    private void stageAndOfferUris(final ArrayList<Uri> uris) {
        new Thread(() -> {
            try {
                File dropDir = new File("/sdcard/Download/OpenMeldDrop");
                dropDir.mkdirs();
                JSONArray paths = new JSONArray();
                long total = 0;
                for (Uri u : uris) {
                    String name = queryDisplayName(u);
                    File dst = new File(dropDir, name);
                    try (InputStream is = getContentResolver().openInputStream(u);
                         FileOutputStream fos = new FileOutputStream(dst)) {
                        if (is == null) continue;
                        byte[] buf = new byte[65536];
                        int r;
                        while ((r = is.read(buf)) != -1) {
                            fos.write(buf, 0, r);
                            total += r;
                        }
                    }
                    paths.put(dst.getAbsolutePath());
                }
                if (paths.length() > 0) {
                    JSONObject ev = new JSONObject();
                    ev.put("type", "drag_out_offer_from_android");
                    ev.put("transfer_id", UUID.randomUUID().toString());
                    ev.put("paths", paths);
                    ev.put("total_bytes", total);
                    HelperWire.sendJson(ev);
                }
            } catch (Exception ignored) {
            }
        }).start();
    }

    private String queryDisplayName(Uri uri) {
        try (Cursor c = getContentResolver().query(uri, new String[]{OpenableColumns.DISPLAY_NAME}, null, null, null)) {
            if (c != null && c.moveToFirst()) {
                String n = c.getString(0);
                if (n != null && !n.isEmpty()) return n;
            }
        } catch (Exception ignored) {
        }
        return "shared_" + System.currentTimeMillis() + ".bin";
    }
}
