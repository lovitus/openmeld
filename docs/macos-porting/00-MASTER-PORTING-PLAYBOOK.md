# OpenMeld macOS 15+ Native Porting Master Playbook (`v0.7.3` Specification)

This directory—together with [`../ARCHITECTURE_AND_PROTOCOL.md`](../ARCHITECTURE_AND_PROTOCOL.md)—contains the complete, module-by-module engineering specification for building the native **macOS 15+ (Sequoia & later)** OpenMeld client using **Swift 6 + AppKit/SwiftUI + Metal + VideoToolbox + FileProvider + CoreMediaIO**, reusing **100% of the existing Rust core (`libmeld_ffi.dylib` + `openmeld-mcp-server`) and Android payloads (`openmeld-server.dex` + `openmeld-helper.apk`, `v0.7.3` / `versionCode=17`)**.

> **Read First for AI & Human Engineers Starting macOS**:
> 1. Read [`../ARCHITECTURE_AND_PROTOCOL.md`](../ARCHITECTURE_AND_PROTOCOL.md) for the **Windows (`windows/`) → macOS 1:1 Reference File Map**, `0x4F4D` binary wire protocol, `v0.7.3` `ControlMessage` contracts, Work Profile `(package_name, user_id)` rules, and mandatory **`0.0000%` idle CPU / `0` unnecessary disk write** invariants.
> 2. Do **not** rewrite protocol framing, ADB smart-socket bootstrap, hotplug tracking, WADB handshakes, Work Profile APK self-healing, VFS caching, APK/XAPK parsing, or MCP tools in Swift—link directly against `libmeld_ffi.dylib` using the canonical header [`../../crates/meld-ffi/include/openmeld_ffi.h`](../../crates/meld-ffi/include/openmeld_ffi.h).

---

## 1. Xcode Workspace, Target Topology & Self-Contained `.app` Bundle Layout

Create `macos/OpenMeld.xcodeproj` with **4 targets** sharing Apple Developer App Group `group.org.openmeld.shared`:

| Target Name | Bundle Identifier | Type | Frameworks |
| :--- | :--- | :--- | :--- |
| `OpenMeld` | `org.openmeld.macos` | macOS App (`LSUIElement` toggleable Menu Bar flyout + standalone Dock window) | `AppKit`, `SwiftUI`, `Metal`, `MetalKit`, `VideoToolbox`, `CoreMedia`, `AVFoundation`, `UserNotifications`, `FileProvider`, `SystemExtensions`, `IOBluetooth` |
| `OpenMeldFileProvider` | `org.openmeld.macos.fileprovider` | `NSFileProviderReplicatedExtension` | `FileProvider`, `UniformTypeIdentifiers` |
| `OpenMeldCameraExt` | `org.openmeld.macos.cameraextension` | CoreMediaIO System Extension (`com.apple.system-extension.cmio`) | `CoreMediaIO`, `CoreVideo`, `VideoToolbox` |
| `OpenMeldQuickLook` | `org.openmeld.macos.quicklook` | Quick Look Preview Extension (`QLPreviewProvider`) for `.apk/.apks/.apkm/.xapk` | `QuickLookUI` |

### Self-Contained Bundled macOS `adb` & Android Payloads (`v0.7.0` + `v0.7.3`)

End users on clean Macs must **never** be asked to install Xcode Command Line Tools, Homebrew, or Android Studio `platform-tools`. Bundle the official Google macOS universal/arm64 `adb` binary directly alongside `openmeld-server.dex` and `openmeld-helper.apk` inside `Contents/Resources/Payload/`:

```text
OpenMeld.app/
└── Contents/
    ├── MacOS/
    │   ├── OpenMeld                         # Swift 6 main executable
    │   └── openmeld-mcp-server              # Universal Rust MCP stdio binary
    ├── Frameworks/
    │   └── libmeld_ffi.dylib                # Universal Rust FFI library
    └── Resources/
        ├── Payload/
        │   ├── openmeld-server.dex          # v0.7.3 UID 2000 Android server
        │   ├── openmeld-helper.apk          # v0.7.3 (versionCode=17) companion APK
        │   └── platform-tools/
        │       └── adb                      # Official macOS adb (chmod +x, codesigned)
        └── web/                             # Static assets for meld_start_web_host
```

- **Zero-Config Rust Discovery (`AdbBridge::discover`)**: When `meld_engine_create(27183)` runs inside `OpenMeld.app/Contents/MacOS/OpenMeld`, `AdbBridge::discover(None)` automatically inspects `Contents/MacOS/../Resources/Payload/platform-tools/adb` **first**, falling back to `$ANDROID_HOME/platform-tools/adb`, `$HOME/Library/Android/sdk/platform-tools/adb`, `/opt/homebrew/bin/adb`, `/usr/local/bin/adb`, and `$PATH` only during bare CLI development.
- **Payload Verification on Launch**: Resolve `Bundle.main.resourceURL!.appendingPathComponent("Payload")` in `MeldEngineBridge.swift`, log whether bundled `Payload/platform-tools/adb` is active, verify `openmeld-server.dex` and `openmeld-helper.apk` exist before calling `meld_connect_usb_device`, and surface a clear UI banner if either payload file is missing.

---

## 2. Canonical C Bridging Header & `MeldEngineBridge.swift` (`v0.7.3`)

Include the repository's canonical header directly in `macos/OpenMeld/OpenMeld-Bridging-Header.h`:

```c
#pragma once
#include "../../crates/meld-ffi/include/openmeld_ffi.h"
```

### Critical `v0.7.3` FFI, Hotplug & Session Recovery Contracts

1. **Handling `serial_utf8 == ""` -> `"adb_devices_changed"` Zero-Polling Hotplug Callback (`v0.7.0` + `v0.7.3`)**:
   - On `meld_engine_create(27183)`, `meld-ffi` spawns an event-driven ADB smart-socket watcher (`host:track-devices-l` on `127.0.0.1:5037`, `0.00%` idle CPU).
   - Whenever a USB cable is plugged/unplugged, a WADB endpoint connects, or a phone transitions from `"unauthorized"` to `"device"`, `meld-ffi` invokes `OnControlJsonCallback` with **`serial_utf8 == ""` (empty string!)** and `control_json_utf8 == "{\"type\":\"adb_devices_changed\",\"devices\":[...]}"`.
   - **`MeldEngineBridge.swift` MUST check `type == "adb_devices_changed"` BEFORE filtering on `!serial.isEmpty`**:
     ```swift
     private let onControlCallback: OnControlJsonCallback = { userData, serialPtr, jsonPtr in
         guard let userData, let jsonPtr else { return }
         let bridge = Unmanaged<MeldEngineBridge>.fromOpaque(userData).takeUnretainedValue()
         let serial = serialPtr.map { String(cString: $0) } ?? ""
         let jsonString = String(cString: jsonPtr)
         bridge.handleControlJson(serial: serial, jsonString: jsonString)
     }

     func handleControlJson(serial: String, jsonString: String) {
         guard let data = jsonString.data(using: .utf8),
               let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
               let type = obj["type"] as? String else { return }

         if type == "adb_devices_changed" {
             // serial is "" here! Update cached ADB list, refresh picker & auto-connect ready selectedSerial.
             let devices = (obj["devices"] as? [[String: Any]]) ?? []
             DispatchQueue.main.async {
                 self.applyAdbDevicesSnapshot(devices)
             }
             return
         }
         guard !serial.isEmpty else { return }
         // Route device-scoped events (device_hello, device_telemetry_changed, session_disconnected, ...)
     }
     ```
   - When `applyAdbDevicesSnapshot` runs on `@MainActor`: repopulate the device picker & Devices tab cards, refresh the header status dot, and if `selectedSerial` is now in `"device"` state while not yet session-active (and not currently connecting), clear any prior card error for `selectedSerial` and **auto-trigger `connectSelectedDevice(fetchApps: true)`** so plugging in a phone or tapping *"Allow USB debugging"* connects immediately with zero manual clicks!

2. **Hot-Path vs Request/Response FFI Calls & Auto-Reconnect Replay**:
   - Use **`meld_post_control_json(engine, serial, json)`** (`0` on success, `-1` when session is absent; **zero heap `CString` return allocation**) on a dedicated serial FIFO dispatch queue for all control messages (`frame_ack`, `ime_set_composing`, `ime_commit_text`, `resize_virtual_display`, `request_sync_frame`, `open_meld_app_display`, `open_main_display`, `close_display`, `set_display_power`, `set_physical_screen_awake`, `unlock_main_display`, `lock_main_display`, `handoff_to_physical_display`, `reclaim_from_physical_display`, `launch_app`).
   - Use **`meld_send_fast_input_timed(..., timing_us)`** passing monotonic microseconds `UInt32(DispatchTime.now().uptimeNanoseconds / 1000 & 0xFFFF_FFFF)` so Android `VelocityTracker` reproduces native Magic Trackpad / mouse fling momentum.
   - When `meld_post_control_json` returns `< 0` for a known `serial`, acquire a per-serial async lock (`800 ms` recent-success coalescing, `2000 ms` failure cooldown), reconnect (`meld_connect_tcp_endpoint` for direct TCP P2P; `meld_connect_wireless_adb` + `meld_connect_usb_device` for WADB `ip:port`; `meld_connect_usb_device` for USB), and **immediately replay `meld_post_control_json`** upon success (mirroring `MeldClientController.cs`).

3. **Lossless Control Channel, `session_disconnected` & 24/7 Memory Ownership**:
   - `OnControlJsonCallback` runs on a dedicated 1024-slot lossless channel isolated from 60fps video bursts.
   - On `{"type":"session_disconnected","serial":"...","reason":"..."}`: mark `deviceInfo.isSessionActive = false`, set `telemetryBySerial[serial]?.hasData = false`, release all virtual `StreamDisplayClaimRegistry` claims for `serial`, mark open stream windows for reopen on next `device_hello`, and kick background auto-reconnect if any stream window is open for `serial`.
   - Free every `char*` from `meld_*_json` / `meld_connect_*` / `meld_send_control_json` via `defer { meld_string_free(ptr) }`, free every `meld_fs_read_range` buffer via `defer { meld_buffer_free(outPtr, outLen) }`, and assert `meld_debug_live_allocations() == 1` (singleton `MeldEngine`) in `XCTest`.

---

## 3. Main Utility Panel UX: Multi-Device Gating, First-Page Scan/WADB & 3-Pill Telemetry (`v0.7.2`–`v0.7.3`)

Mirror `windows/OpenMeld.Desktop/Windows/MainWindow.cs` (`352 × 664 pt` popover anchored to the Menu Bar `NSStatusItem` OR detachable standalone window):

### A. Strict Multi-Device `SelectedSerial` Gating (`Zero Cross-Device Bleed`)
Maintain all live state in per-serial dictionaries inside `MeldEngineBridge`:
- `cachedAppsBySerial: [String: [AppEntry]]` (strip `icon_png_b64` from JSON caches after decoding `72×72` in-memory `NSImage` into `iconCache["\(serial):\(pkg)#\(userId)"]`)
- `telemetryBySerial: [String: DeviceTelemetryState]`
- `foregroundHandoffBySerial: [String: (packageName: String, label: String, userId: Int32)]`
- `storageAnalysisBySerial: [String: StorageAnalyzeResponse]`
- `latestClipboardsBySerial` & `mcpStepsBySerial`

**Mandatory Rule (`shouldApplyDeviceScopedUiEvent`)**:
- Every UI event handler (`list_apps_response`, `foreground_app_changed`, `device_telemetry_changed`, `storage_analyze_response`, `file_transfer_progress`, `list_widgets_response`) MUST check `eventSerial == selectedSerial` after updating the background per-serial dictionary.
- When the user switches the device picker (`handleSelectedDeviceSwitched()`):
  1. Update the header status dot (`● <Nickname>` emerald when active, `● 连接中...` / `● 正在扫描...` blue, `● 等待手机授权` / `● 设备离线` / `● 连接失败` warning coral, `● 未连接` / `● 未检测到设备` muted) and the **3-pill telemetry bar** strictly for `newSerial`.
  2. Immediately swap the rendered app grid to `cachedAppsBySerial[newSerial] ?? []` (never leave the previous phone's apps on screen!).
  3. Swap the foreground handoff banner (`"手机正在使用：<App>"`) and storage donut/drill-down view strictly to `newSerial`'s cached state (hiding transfer/cache banners from the previous device).
  4. If `newSerial` is already session-active, refresh `list_apps_request`; if `newSerial` is in ADB `"device"` state (or a WADB `ip:port` without an active failure), auto-connect it.

### B. Device Switcher Bar, First-Page `↻ 扫描`, 3-State Guidance Card & Manual WADB Card
1. **Device Switcher Row**: `[Device NSPopUpButton]` + **`[↻ 扫描]`** (`scanAndConnectDevicesFromUiAsync()`) + **`[⚡]`** (connect/refresh `selectedSerial`) + tab-contextual accessory (`[融合窗 / 主屏开]` toggle on Apps tab; `[清空通知]` double-tap confirm on Notifications tab).
2. **Apps Tab 3-State Empty/Loading Card (`AppsEmptyStateKind`)**:
   - `.hidden`: rendered app tile count `> 0`.
   - `.loadingApps`: `selectedSerial` is connecting or awaiting `list_apps_response` -> show calm `"正在同步应用列表与高清图标..."` card.
   - `.disconnectedGuide`: no active session -> show onboarding card explaining USB debugging (including Xiaomi `"USB 调试(安全设置)"`) with **`[扫描设备]`** and **`[前往「设备」页无线连接]`** buttons.
   - `.noSearchMatch`: active session with non-empty search query matching `0` apps -> show `"未找到匹配的应用（可使用下方快捷指令直接发送到手机）"` above smart URL / phone-dial / send-to-clipboard action rows.
3. **Devices Tab Manual WADB `IP:Port` Connect Card**:
   - Provide a direct input field (`"例如 192.168.234.135:5555 或 192.168.234.135"`, auto-appending `:5555` when no port is typed, supporting `Return` to submit) above the scannable Wi-Fi ADB QR / 6-digit pairing card and 12-char `ConnectCode` P2P card.
   - While `meld_connect_wireless_adb` + `meld_connect_usb_device` runs (which purges zombie `offline` transports and waits `6s` / `22s` for `CNXN` + RSA `AUTH`), show `"正在连接并完成 ADB 握手（首次连接请留意手机屏幕弹出的「允许调试」授权框）..."`, and format `unauthorized` / `offline` errors into actionable guidance with a `[重连设备]` button on the device card.

### C. Homepage 3-Pill Live Device Telemetry & Quick Control Strip (`v0.7.3`)
Render a compact 3-column strip directly beneath the Device Switcher whenever `!selectedSerial.isEmpty && isSessionActive`, driven with **zero polling** by `device_hello`, `device_telemetry_changed`, `display_power_changed` (`display_id == 0`), and `keyguard_state_changed` (`display_id == 0`):

| Pill | States & Visual Tone | Click Action |
| :--- | :--- | :--- |
| **1. Screen Pill** | • `screenOn == true`: **`☀️ 屏幕开启`** (amber icon/subtle border)<br>• `screenOn == false`: **`🌙 屏幕已关`** (sky-blue icon/tint) | Sends `{"type":"set_physical_screen_awake","awake":!screenOn}` via `meld_post_control_json` (wakes physical screen once, or turns physical OLED off for power-saving/privacy while Fusion windows keep running). |
| **2. Lock Pill** | • `keyguardLocked == false`: **`🔓 已解锁`** (emerald icon/subtle border)<br>• `keyguardLocked == true`: **`🔒 已锁屏`** (amber icon/tint) | • If **unlocked**: sends `{"type":"lock_main_display"}` (locks physical `Display 0` immediately; Fusion windows continue unaffected).<br>• If **locked**: sends `{"type":"unlock_main_display"}`, awaits **`260 ms`** (`Task.sleep(for: .milliseconds(260))`), and if `selectedSerial` is unchanged, session is active, and `telemetry.keyguardLocked` is **still `true`** (secure PIN/password lockscreen), **automatically opens/focuses the `PhoneScreen` mirror window (`displayId = 0`)** so the user can type their PIN directly on the Mac keyboard and press `Return`! |
| **3. Battery Pill** | • `charging == true`: **`⚡ <pct>% 充电`** (emerald tint)<br>• `charging == false && pct <= 20`: **`🔋 <pct>% 电量`** (coral-red low-battery tint)<br>• `charging == false && pct > 20`: **`🔋 <pct>% 电量`** (neutral)<br>• `!hasData \|\| pct < 0`: **`🔋 电量 --%`** (muted) | Informational status badge with tooltip (`"电池电量 <pct>%（正在充电 / 未充电）"`). |

---

## 4. Brand Icon Assets & Zero-Disk-Write / Zero-Idle-CPU Checklist

1. **Brand Icon (`Green Penguin inside 4-Pane Frosted Glass`)**:
   - Reuse [`windows/OpenMeld.Desktop/Assets/openmeld_icon_128.png`](../../windows/OpenMeld.Desktop/Assets/openmeld_icon_128.png), [`windows/OpenMeld.Desktop/Assets/openmeld.ico`](../../windows/OpenMeld.Desktop/Assets/openmeld.ico), and [`crates/meld-web-host/assets/favicon.png`](../../crates/meld-web-host/assets/favicon.png) to generate `AppIcon.icns` (`iconutil -c icns`) and the `18×18 pt` (`@2x` `36×36 px`) Menu Bar `NSStatusItem` icon.
2. **Zero Unnecessary Disk Writes & `0.0000%` Steady-State Idle CPU (`v0.6.0+` Mandatory Gate)**:
   - **App Icons**: Decode `icon_png_b64` from `list_apps_response` directly into in-memory `NSImage` instances keyed by `"\(serial):\(packageName)#\(userId)"`. **Never** write per-app `.png` files into `~/Library/Caches` (and delete any legacy disk icon/clipboard temp folders once on startup).
   - **Clipboard**: Keep incoming PNG clipboard payloads in memory (`Data`); materialize a temp file **only** on explicit `NSFilePromiseProvider` drag-out to Finder.
   - **Preferences**: Dirty-check serialized JSON/plist state and debounce writes (`600 ms`).
   - **Timers & Animations**: Zero periodic timers when idle or viewing a static Android frame; pause media waveform / loading animations whenever hidden or paused.

---

## 5. Apple Developer Entitlements, Bundled `adb` Packaging, Universal Build & Notarization

1. **Main App (`OpenMeld.entitlements`)**:
   - `com.apple.security.app-sandbox` = `false` (Developer ID distribution for bundled `adb`, USB tunnels, `~/Applications/OpenMeld Apps` Spotlight wrappers, and `openmeld-mcp-server` IPC).
   - `com.apple.security.application-groups` = `["group.org.openmeld.shared"]`
   - `com.apple.developer.system-extension.install` = `true`
   - `com.apple.security.device.bluetooth` = `true`
   - `com.apple.security.network.client` & `com.apple.security.network.server` = `true`
2. **Extensions (`OpenMeldFileProvider`, `OpenMeldCameraExt`, `OpenMeldQuickLook`)**:
   - `com.apple.security.app-sandbox` = `true`
   - `com.apple.security.application-groups` = `["group.org.openmeld.shared"]`
3. **Universal Binary (`arm64` + `x86_64`), Official macOS `adb` Bundling & Hardened-Runtime Notarization**:
   ```bash
   # 1. Build Universal Rust FFI + MCP binaries
   rustup target add aarch64-apple-darwin x86_64-apple-darwin
   cargo build --release --target aarch64-apple-darwin -p meld-ffi -p meld-mcp-server
   cargo build --release --target x86_64-apple-darwin -p meld-ffi -p meld-mcp-server
   mkdir -p macos/Libraries macos/Payload/platform-tools
   lipo -create \
     target/aarch64-apple-darwin/release/libmeld_ffi.dylib \
     target/x86_64-apple-darwin/release/libmeld_ffi.dylib \
     -output macos/Libraries/libmeld_ffi.dylib
   lipo -create \
     target/aarch64-apple-darwin/release/openmeld-mcp-server \
     target/x86_64-apple-darwin/release/openmeld-mcp-server \
     -output macos/Libraries/openmeld-mcp-server

   # 2. Fetch & stage official Google macOS platform-tools/adb + v0.7.3 Android payloads
   curl -fsSL https://dl.google.com/android/repository/platform-tools-latest-darwin.zip -o /tmp/pt-darwin.zip
   unzip -q -o /tmp/pt-darwin.zip "platform-tools/adb" -d /tmp/pt-extract
   cp /tmp/pt-extract/platform-tools/adb macos/Payload/platform-tools/adb
   chmod +x macos/Payload/platform-tools/adb
   cp android/dist/openmeld-server.dex macos/Payload/openmeld-server.dex
   cp android/dist/openmeld-helper.apk macos/Payload/openmeld-helper.apk

   # 3. Archive OpenMeld.app (copying macos/Payload -> Contents/Resources/Payload/)
   xcodebuild -project macos/OpenMeld.xcodeproj -scheme OpenMeld -configuration Release \
     archive -archivePath build/OpenMeld.xcarchive

   # 4. Re-sign nested Mach-O executables (bundled adb, libmeld_ffi.dylib, openmeld-mcp-server)
   #    with Hardened Runtime (--options runtime --timestamp) before Apple notarization!
   APP="build/OpenMeld.xcarchive/Products/Applications/OpenMeld.app"
   codesign --force --options runtime --timestamp --sign "$DEVELOPER_ID_APP" \
     "$APP/Contents/Resources/Payload/platform-tools/adb" \
     "$APP/Contents/Frameworks/libmeld_ffi.dylib" \
     "$APP/Contents/MacOS/openmeld-mcp-server"
   codesign --force --options runtime --timestamp --entitlements macos/OpenMeld/OpenMeld.entitlements \
     --sign "$DEVELOPER_ID_APP" "$APP"

   ditto -c -k --keepParent "$APP" build/OpenMeld.zip
   xcrun notarytool submit build/OpenMeld.zip --apple-id "$APPLE_ID" --team-id "$TEAM_ID" --password "$APP_SPECIFIC_PW" --wait
   xcrun stapler staple "$APP"
   ```

Companion module specifications:
- [`01-VIDEO-METAL-IME-TRACKPAD.md`](01-VIDEO-METAL-IME-TRACKPAD.md)
- [`02-FINDER-FILEPROVIDER-DRAGDROP.md`](02-FINDER-FILEPROVIDER-DRAGDROP.md)
- [`03-CALLS-CAMERA-NOTIFICATIONS-SPOTLIGHT.md`](03-CALLS-CAMERA-NOTIFICATIONS-SPOTLIGHT.md)
