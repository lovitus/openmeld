package org.openmeld.helper;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Environment;
import android.provider.Settings;
import android.text.Editable;
import android.text.TextWatcher;
import android.view.Gravity;
import android.view.inputmethod.InputMethodManager;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import org.json.JSONObject;

import java.util.ArrayList;
import java.util.List;

/**
 * Clean native setup & OEM permission guide Activity (Samsung One UI, Xiaomi HyperOS,
 * OPPO ColorOS, vivo OriginOS, Huawei HarmonyOS) with 1-tap system settings shortcuts
 * and live `input_test_echo` verification box.
 */
public final class MainActivity extends Activity {
    private TextView statusLabel;
    private EditText testInputBox;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        try {
            startService(new Intent(this, MeldBridgeService.class));
        } catch (Throwable ignored) {
        }
        HelperWire.ensureStarted();

        ScrollView scroll = new ScrollView(this);
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        int pad = (int) (20 * getResources().getDisplayMetrics().density);
        root.setPadding(pad, pad, pad, pad);

        String verName = "0.7.1";
        try {
            String pkgVer = getPackageManager().getPackageInfo(getPackageName(), 0).versionName;
            if (pkgVer != null && !pkgVer.isEmpty()) {
                verName = pkgVer;
            }
        } catch (Throwable ignored) {
        }
        TextView title = new TextView(this);
        title.setText("OpenMeld Continuity Helper v" + verName);
        title.setTextSize(22f);
        root.addView(title);

        testInputBox = new EditText(this);
        testInputBox.setHint("Desktop Keyboard & Chinese IME Live Test Box...");
        testInputBox.setSingleLine(true);
        LinearLayout.LayoutParams editLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        editLp.topMargin = pad / 3;
        editLp.bottomMargin = pad / 2;
        root.addView(testInputBox, editLp);
        testInputBox.addTextChangedListener(new TextWatcher() {
            @Override
            public void beforeTextChanged(CharSequence s, int start, int count, int after) {}

            @Override
            public void onTextChanged(CharSequence s, int start, int before, int count) {}

            @Override
            public void afterTextChanged(Editable s) {
                try {
                    JSONObject echo = new JSONObject();
                    echo.put("type", "input_test_echo");
                    echo.put("text", s != null ? s.toString() : "");
                    HelperWire.sendJson(echo);
                } catch (Exception ignored) {
                }
            }
        });

        statusLabel = new TextView(this);
        statusLabel.setPadding(0, 0, 0, pad / 2);
        root.addView(statusLabel);

        addActionButton(root, "1. Grant Call, Contacts, Camera & Bluetooth Permissions", () -> requestRuntimePermissions());
        addActionButton(root, "2. Notification Sync (Auto-Enabled via UID 2000 / Fallback Settings)", () -> {
            startActivity(new Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS));
        });
        addActionButton(root, "3. Enable Desktop Cursor-Following IME", () -> {
            startActivity(new Intent(Settings.ACTION_INPUT_METHOD_SETTINGS));
        });
        addActionButton(root, "4. Switch Input Method Picker", () -> {
            InputMethodManager imm = (InputMethodManager) getSystemService(INPUT_METHOD_SERVICE);
            if (imm != null) imm.showInputMethodPicker();
        });
        addActionButton(root, "5. Grant Full File Explorer Storage Access", () -> {
            if (!Environment.isExternalStorageManager()) {
                Intent i = new Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION);
                i.setData(Uri.parse("package:" + getPackageName()));
                startActivity(i);
            }
        });
        addActionButton(root, "6. Disable Battery Throttling (24/7 Background)", () -> {
            Intent i = new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS);
            i.setData(Uri.parse("package:" + getPackageName()));
            startActivity(i);
        });

        TextView oemGuide = new TextView(this);
        oemGuide.setPadding(0, pad, 0, 0);
        oemGuide.setText(buildOemSpecificGuide());
        root.addView(oemGuide);

        scroll.addView(root);
        setContentView(scroll);
    }

    @Override
    protected void onResume() {
        super.onResume();
        refreshStatus();
        if (testInputBox != null) {
            testInputBox.post(() -> testInputBox.requestFocus());
        }
    }

    private void refreshStatus() {
        boolean ipc = HelperWire.isConnected();
        boolean storage = Environment.isExternalStorageManager();
        statusLabel.setText(
                "Device: " + Build.MANUFACTURER + " " + Build.MODEL + " (Android " + Build.VERSION.RELEASE + ")\n" +
                "Privileged Server Link: " + (ipc ? "CONNECTED" : "Waiting for USB/Wireless ADB bootstrap") + "\n" +
                "File Explorer Storage Access: " + (storage ? "GRANTED" : "Pending"));
    }

    private void addActionButton(LinearLayout parent, String label, final Runnable action) {
        Button b = new Button(this);
        b.setAllCaps(false);
        b.setGravity(Gravity.START | Gravity.CENTER_VERTICAL);
        b.setText(label);
        b.setOnClickListener(v -> action.run());
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        lp.bottomMargin = (int) (10 * getResources().getDisplayMetrics().density);
        parent.addView(b, lp);
    }

    private void requestRuntimePermissions() {
        List<String> perms = new ArrayList<>();
        perms.add(Manifest.permission.READ_PHONE_STATE);
        perms.add(Manifest.permission.ANSWER_PHONE_CALLS);
        perms.add(Manifest.permission.CALL_PHONE);
        perms.add(Manifest.permission.READ_CALL_LOG);
        perms.add(Manifest.permission.READ_CONTACTS);
        perms.add(Manifest.permission.CAMERA);
        perms.add(Manifest.permission.BLUETOOTH_CONNECT);
        perms.add(Manifest.permission.BLUETOOTH_SCAN);
        if (Build.VERSION.SDK_INT >= 33) {
            perms.add(Manifest.permission.POST_NOTIFICATIONS);
            perms.add(Manifest.permission.READ_MEDIA_IMAGES);
            perms.add(Manifest.permission.READ_MEDIA_VIDEO);
            perms.add(Manifest.permission.READ_MEDIA_AUDIO);
        }
        requestPermissions(perms.toArray(new String[0]), 101);
    }

    private static String buildOemSpecificGuide() {
        String m = Build.MANUFACTURER.toLowerCase();
        if (m.contains("xiaomi") || m.contains("redmi") || m.contains("poco")) {
            return "Xiaomi HyperOS / MIUI Note:\n" +
                   "• Enable 'USB debugging (Security settings)' in Developer Options so touch & keyboard injection work.\n" +
                   "• Enable 'Install via USB' for 1-click APK/XAPK installation.";
        }
        if (m.contains("samsung")) {
            return "Samsung One UI Note:\n" +
                   "• Multi-window Meld Mode automatically suppresses DeX desktop takeover and routes cursor-following IME per window.\n" +
                   "• Zero-Bluetooth two-way 16 kHz PSTN call audio is supported directly over USB / Wi-Fi.";
        }
        if (m.contains("oppo") || m.contains("oneplus") || m.contains("realme") || m.contains("vivo")) {
            return "ColorOS / OriginOS Note:\n" +
                   "• Turn off 'Disable permission monitoring' at the bottom of Developer Options so automatic IME & settings setup succeeds.";
        }
        return "Tip: Two-way 16 kHz PSTN Phone Call audio, live Notifications, and Multi-Window Cursor-Following IME run directly over USB / Wi-Fi with zero Bluetooth pairing required.";
    }
}
