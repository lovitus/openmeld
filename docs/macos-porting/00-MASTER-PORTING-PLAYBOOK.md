# OpenMeld macOS 15+ Native Porting Master Playbook (`v0.6.1` Specification)

This directory—together with [`../ARCHITECTURE_AND_PROTOCOL.md`](../ARCHITECTURE_AND_PROTOCOL.md)—contains the complete, module-by-module engineering specification for building the native **macOS 15+ (Sequoia & later)** OpenMeld client using **Swift 6 + AppKit/SwiftUI + Metal + VideoToolbox + FileProvider + CoreMediaIO**, reusing **100% of the existing Rust core (`libmeld_ffi.dylib` + `openmeld-mcp-server`) and Android payloads (`openmeld-server.dex` + `openmeld-helper.apk`, `v0.6.1` / `versionCode=10`)**.

> **Read First for AI & Human Engineers Starting macOS**:
> 1. Read [`../ARCHITECTURE_AND_PROTOCOL.md`](../ARCHITECTURE_AND_PROTOCOL.md) for the **Windows (`windows/`) → macOS 1:1 Reference File Map**, `0x4F4D` binary wire protocol, Work Profile `(package_name, user_id)` rules, and mandatory **`0.0000%` idle CPU / `0` unnecessary disk write** invariants.
> 2. Do **not** rewrite protocol framing, ADB bootstrap, VFS caching, APK/XAPK parsing, or MCP tools in Swift—link directly against `libmeld_ffi.dylib` using the canonical header [`../../crates/meld-ffi/include/openmeld_ffi.h`](../../crates/meld-ffi/include/openmeld_ffi.h).

---

## 1. Xcode Workspace & Target Topology

Create `macos/OpenMeld.xcodeproj` with **4 targets** sharing Apple Developer App Group `group.org.openmeld.shared`:

| Target Name | Bundle Identifier | Type | Frameworks |
| :--- | :--- | :--- | :--- |
| `OpenMeld` | `org.openmeld.macos` | macOS App (`LSUIElement` toggleable Menu Bar + Dock resident app) | `AppKit`, `SwiftUI`, `Metal`, `MetalKit`, `VideoToolbox`, `CoreMedia`, `AVFoundation`, `UserNotifications`, `FileProvider`, `SystemExtensions`, `IOBluetooth` |
| `OpenMeldFileProvider` | `org.openmeld.macos.fileprovider` | `NSFileProviderReplicatedExtension` | `FileProvider`, `UniformTypeIdentifiers` |
| `OpenMeldCameraExt` | `org.openmeld.macos.cameraextension` | CoreMediaIO System Extension (`com.apple.system-extension.cmio`) | `CoreMediaIO`, `CoreVideo`, `VideoToolbox` |
| `OpenMeldQuickLook` | `org.openmeld.macos.quicklook` | Quick Look Preview Extension (`QLPreviewProvider`) for `.apk/.apks/.apkm/.xapk` | `QuickLookUI` |

---

## 2. Canonical C Bridging Header (`OpenMeld-Bridging-Header.h`)

Do not duplicate C declarations by hand; include the repository's canonical header directly in `macos/OpenMeld/OpenMeld-Bridging-Header.h`:

```c
#pragma once
#include "../../crates/meld-ffi/include/openmeld_ffi.h"
```

### Critical `v0.6.1` FFI Usage & Session Recovery Rules
1. **Hot-Path vs Request/Response Calls**:
   - Use **`meld_post_control_json(engine, serial, json)`** (returns `0` or `-1`, **zero heap `CString` allocation**) for high-frequency / interactive commands: `frame_ack`, `ime_set_composing`, `ime_commit_text`, `resize_virtual_display`, `request_sync_frame`, `open_meld_app_display`, `open_main_display`, `close_display`, and `launch_app`.
   - Use **`meld_send_fast_input_timed(..., timing_us)`** (passing monotonic microseconds `UInt32(DispatchTime.now().uptimeNanoseconds / 1000 & 0xFFFF_FFFF)`) so Android `VelocityTracker` reproduces native trackpad/mouse fling momentum.
   - When `meld_post_control_json` returns `< 0` for a known device `serial`, run a per-serial serialized auto-reconnect (`meld_connect_tcp_endpoint` for Wi-Fi `host:port`, `meld_connect_usb_device` for USB serial, with `800ms` caller coalescing and `2s` failure cooldown) and **immediately replay `meld_post_control_json`** upon reconnect success (mirroring `windows/OpenMeld.Desktop/Services/MeldClientController.cs`).
2. **Lossless Control Channel & `session_disconnected` (`v0.6.1`)**:
   - `OnControlJsonCallback` runs on a dedicated 1024-slot lossless channel isolated from 60fps video bursts.
   - Handle `{"type":"session_disconnected","serial":"...","reason":"..."}`: release virtual display claims for `serial`, mark open `AndroidStreamWindow`s as needing re-open on next `device_hello`, and trigger background auto-reconnect if any stream window is open.
3. **24/7 Leak-Free Memory Ownership**:
   - Every `char*` returned by `meld_*_json` / `meld_connect_*` / `meld_send_control_json` MUST be freed via `defer { meld_string_free(ptr) }`.
   - Every `out_ptr` buffer returned by `meld_fs_read_range` MUST be freed via `defer { meld_buffer_free(outPtr, outLen) }`.
   - Assert `meld_debug_live_allocations() == 1` (singleton `MeldEngine`) in `XCTest`.

---

## 3. Brand Icon Assets & Zero-Disk-Write / Zero-Idle-CPU Checklist

1. **Brand Icon (`Green Penguin inside 4-Pane Frosted Glass`)**:
   - Reuse the master transparent PNG/ICO artwork in [`windows/OpenMeld.Desktop/Assets/openmeld_icon_128.png`](../../windows/OpenMeld.Desktop/Assets/openmeld_icon_128.png), [`windows/OpenMeld.Desktop/Assets/openmeld.ico`](../../windows/OpenMeld.Desktop/Assets/openmeld.ico), and [`crates/meld-web-host/assets/favicon.png`](../../crates/meld-web-host/assets/favicon.png) to generate `AppIcon.icns` (`iconutil -c icns`) and the `18×18 pt` (`@2x` `36×36 px`) Menu Bar `NSStatusItem` icon.
2. **Zero Unnecessary Disk Writes & `0.0000%` Steady-State Idle CPU (`v0.6.0+` Mandatory Gate)**:
   - **App Icons**: Decode `icon_png_b64` from `list_apps_response` directly into in-memory `NSImage` instances keyed by `"\(packageName)#\(userId)"`. **Never** write per-app `.png` files into `~/Library/Caches`.
   - **Clipboard**: Hold incoming PNG clipboard data in memory (`Data`); write a temporary file **only** if the user drags a file promise out to Finder.
   - **Preferences**: Dirty-check serialized JSON/plist state and debounce writes (`600ms`) so repeated UI toggles do not churn SSD blocks.
   - **Timers & Animations**: Zero periodic timers when idle or viewing a static Android frame; pause media waveform / loading animations whenever hidden or paused.

---

## 4. Apple Developer Entitlements, Universal Build & Notarization

1. **Main App (`OpenMeld.entitlements`)**:
   - `com.apple.security.app-sandbox` = `false` (Developer ID distribution for `adb`, USB tunnels, `~/Applications/OpenMeld Apps` Spotlight wrappers, and `openmeld-mcp-server` IPC).
   - `com.apple.security.application-groups` = `["group.org.openmeld.shared"]`
   - `com.apple.developer.system-extension.install` = `true`
   - `com.apple.security.device.bluetooth` = `true`
   - `com.apple.security.network.client` & `com.apple.security.network.server` = `true`
2. **Extensions (`OpenMeldFileProvider` & `OpenMeldCameraExt`)**:
   - `com.apple.security.app-sandbox` = `true`
   - `com.apple.security.application-groups` = `["group.org.openmeld.shared"]`
3. **Universal Binary (`arm64` + `x86_64`) & Notarization**:
   ```bash
   rustup target add aarch64-apple-darwin x86_64-apple-darwin
   cargo build --release --target aarch64-apple-darwin -p meld-ffi -p meld-mcp-server
   cargo build --release --target x86_64-apple-darwin -p meld-ffi -p meld-mcp-server
   lipo -create \
     target/aarch64-apple-darwin/release/libmeld_ffi.dylib \
     target/x86_64-apple-darwin/release/libmeld_ffi.dylib \
     -output macos/Libraries/libmeld_ffi.dylib

   # Bundle android/dist/openmeld-server.dex and android/dist/openmeld-helper.apk (v0.6.1)
   # into OpenMeld.app/Contents/Resources/Payload/
   xcodebuild -project macos/OpenMeld.xcodeproj -scheme OpenMeld -configuration Release archive -archivePath build/OpenMeld.xcarchive
   xcrun notarytool submit build/OpenMeld.zip --apple-id "$APPLE_ID" --team-id "$TEAM_ID" --password "$APP_SPECIFIC_PW" --wait
   xcrun stapler staple build/OpenMeld.app
   ```

Companion module specifications:
- [`01-VIDEO-METAL-IME-TRACKPAD.md`](01-VIDEO-METAL-IME-TRACKPAD.md)
- [`02-FINDER-FILEPROVIDER-DRAGDROP.md`](02-FINDER-FILEPROVIDER-DRAGDROP.md)
- [`03-CALLS-CAMERA-NOTIFICATIONS-SPOTLIGHT.md`](03-CALLS-CAMERA-NOTIFICATIONS-SPOTLIGHT.md)
