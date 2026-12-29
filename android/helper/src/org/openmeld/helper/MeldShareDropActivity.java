package org.openmeld.helper;

import android.app.Activity;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import android.widget.Toast;

import java.util.List;

/**
 * Permanent Android "Send to OpenMeld Desktop" share target delegating to `MeldFileSaveActivity`'s
 * safe chunked staging & `drag_out_offer_from_android` pipeline.
 */
public final class MeldShareDropActivity extends Activity {
    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        HelperWire.ensureStarted();
        Intent intent = getIntent();
        if (intent != null) {
            List<Uri> uris = MeldFileSaveActivity.extractUrisFromIntent(intent);
            if (!uris.isEmpty()) {
                MeldFileSaveActivity.stageAndOfferUrisAsync(getApplicationContext(), uris, 0, null);
                Toast.makeText(this, "Sent to OpenMeld Desktop", Toast.LENGTH_SHORT).show();
            } else {
                String sharedText = intent.getStringExtra(Intent.EXTRA_TEXT);
                if (sharedText != null && !sharedText.isEmpty()) {
                    MeldFileSaveActivity.stageAndOfferTextAsync(sharedText, 0);
                    Toast.makeText(this, "Sent to OpenMeld Desktop", Toast.LENGTH_SHORT).show();
                }
            }
        }
        finish();
    }
}
