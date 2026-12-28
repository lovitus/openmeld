# OpenMeld macOS 15+ Native Porting Master Playbook (AI-Executable Specification)

This directory contains the complete, module-by-module engineering specification for building the native **macOS 15+ (Sequoia & later)** OpenMeld client using **Swift 6 + AppKit/SwiftUI + Metal + VideoToolbox + FileProvider + CoreMediaIO**, reusing **100% of the existing Rust core (`libmeld_ffi.dylib` + `openmeld-mcp-server`) and Android payloads (`openmeld-server.dex` + `openmeld-helper.apk`)**.

> **Note for AI Coding Agents on macOS**: The Rust core (`crates/*`) is already verified on `macos-15` in `.github/workflows/ci.yml` and produces `libmeld_ffi.dylib` and `openmeld-mcp-server`. Do **not** rewrite the protocol, ADB bootstrap, VFS cache, APK parser, or MCP server in Swift—link directly against `libmeld_ffi.dylib` via the C header below.

---

## 1. Xcode Workspace & Target Topology

Create `macos/OpenMeld.xcodeproj` with **4 targets** sharing Apple Developer App Group `group.org.openmeld.shared`:

| Target Name | Bundle Identifier | Type | Frameworks |
| :--- | :--- | :--- | :--- |
| `OpenMeld` | `org.openmeld.macos` | macOS App (`LSUIElement` toggleable Menu Bar + Dock resident daemon) | `AppKit`, `SwiftUI`, `Metal`, `MetalKit`, `VideoToolbox`, `CoreMedia`, `AVFoundation`, `UserNotifications`, `FileProvider`, `SystemExtensions`, `IOBluetooth` |
| `OpenMeldFileProvider` | `org.openmeld.macos.fileprovider` | `NSFileProviderReplicatedExtension` | `FileProvider`, `UniformTypeIdentifiers` |
| `OpenMeldCameraExt` | `org.openmeld.macos.cameraextension` | CoreMediaIO System Extension (`com.apple.system-extension.cmio`) | `CoreMediaIO`, `CoreVideo`, `VideoToolbox` |
| `OpenMeldQuickLook` | `org.openmeld.macos.quicklook` | Quick Look Preview Extension (`QLPreviewProvider`) for `.apk/.apks/.apkm/.xapk` | `QuickLookUI` |

---

## 2. Exact C Bridging Header (`OpenMeld-Bridging-Header.h`)

Bind directly to `crates/meld-ffi/src/lib.rs`:

```c
#pragma once
#include <stdint.h>
#include <stddef.h>

typedef struct MeldEngine MeldEngine;

typedef void (*OnControlJsonCallback)(void* user_data, const char* serial_utf8, const char* control_json_utf8);
typedef void (*OnBinaryFrameCallback)(void* user_data, const char* serial_utf8, uint8_t frame_type, const uint8_t* data_ptr, size_t data_len);

MeldEngine* meld_engine_create(uint16_t ipc_port);
void        meld_engine_destroy(MeldEngine* handle);
void        meld_string_free(char* ptr);
void        meld_buffer_free(uint8_t* ptr, size_t len);
int64_t     meld_debug_live_allocations(void);

void  meld_register_callbacks(MeldEngine* handle, void* user_data, OnControlJsonCallback on_control, OnBinaryFrameCallback on_binary);
char* meld_list_adb_devices_json(MeldEngine* handle);
char* meld_pair_wireless_adb(MeldEngine* handle, const char* host_port, const char* code);
char* meld_enforce_safe_min_volume(MeldEngine* handle, const char* serial);
char* meld_connect_usb_device(MeldEngine* handle, const char* serial, const char* dex_path, const char* apk_path);
char* meld_connect_tcp_endpoint(MeldEngine* handle, const char* serial_label, const char* host_port);
int   meld_set_mounted_sync_root(MeldEngine* handle, const char* serial, const char* mount_path);
char* meld_send_control_json(MeldEngine* handle, const char* serial, const char* control_json);

int   meld_send_fast_input(
    MeldEngine* handle, const char* serial, uint8_t kind, int32_t display_id,
    uint8_t action, uint8_t pointer_count, float x1, float y1, float x2, float y2,
    float scroll_x, float scroll_y, int32_t keycode, int32_t meta_state);

int   meld_set_clipboard(MeldEngine* handle, const char* serial, const char* mime, const char* text_utf8, const char* image_png_b64);
char* meld_fs_list_dir_json(MeldEngine* handle, const char* serial, const char* remote_path);
int   meld_fs_read_range(MeldEngine* handle, const char* serial, const char* remote_path, uint64_t offset, uint32_t length, uint8_t** out_ptr, size_t* out_len);
int   meld_fs_write_file(MeldEngine* handle, const char* serial, const char* remote_path, const uint8_t* data_ptr, size_t data_len);
char* meld_inspect_package_json(const char* package_path);
char* meld_install_package_json(MeldEngine* handle, const char* serial, const char* package_path);
char* meld_start_web_host(MeldEngine* handle, uint16_t port, const char* web_root_dir);
int   meld_stop_web_host(MeldEngine* handle);
```

### Memory Safety Rule for 24/7 Uptime on macOS
Every `char*` returned by `meld_*` MUST be copied into a Swift `String(cString: ptr)` inside a `defer { meld_string_free(ptr) }` block. Every `out_ptr` buffer returned by `meld_fs_read_range` MUST be freed with `defer { meld_buffer_free(outPtr, outLen) }`. Verify `meld_debug_live_allocations() == 1` (only the singleton `MeldEngine`) in XCTest!

---

## 3. Apple Developer Account Entitlements & Signing Checklist

Since an Apple Developer Program account is available:

1. **Main App (`OpenMeld.entitlements`)**:
   - `com.apple.security.app-sandbox` = `false` (for Developer ID distribution so `adb`, USB devices, `~/Applications` Spotlight app stub generation, and `openmeld-mcp-server` IPC work without sandbox blocks; if building a Mac App Store variant, enable `com.apple.security.device.usb`).
   - `com.apple.security.application-groups` = `["group.org.openmeld.shared"]`
   - `com.apple.developer.system-extension.install` = `true` (required to activate `OpenMeldCameraExt`)
   - `com.apple.security.device.bluetooth` = `true`
   - `com.apple.security.network.client` & `com.apple.security.network.server` = `true`

2. **Finder FileProvider Extension (`OpenMeldFileProvider.entitlements`)**:
   - `com.apple.security.app-sandbox` = `true`
   - `com.apple.security.application-groups` = `["group.org.openmeld.shared"]`
   - `com.apple.security.network.client` = `true` (connects to main app's local loopback VFS bridge in `group.org.openmeld.shared` UNIX domain socket `ipc.sock`).

3. **CoreMediaIO Camera Extension (`OpenMeldCameraExt.entitlements`)**:
   - `com.apple.security.app-sandbox` = `true`
   - `com.apple.security.application-groups` = `["group.org.openmeld.shared"]`
   - `Info.plist`: `CMIOExtension` dictionary with `CMIOExtensionMachServiceName` = `$(TeamIdentifierPrefix)org.openmeld.macos.cameraextension`.

4. **Universal Binary & Notarization Commands**:
   ```bash
   # 1. Build universal Rust core (arm64 + x86_64)
   rustup target add aarch64-apple-darwin x86_64-apple-darwin
   cargo build --release --target aarch64-apple-darwin -p meld-ffi -p meld-mcp-server
   cargo build --release --target x86_64-apple-darwin -p meld-ffi -p meld-mcp-server
   lipo -create \
     target/aarch64-apple-darwin/release/libmeld_ffi.dylib \
     target/x86_64-apple-darwin/release/libmeld_ffi.dylib \
     -output macos/Libraries/libmeld_ffi.dylib

   # 2. Archive, sign with Developer ID Application, and notarize
   xcodebuild -project macos/OpenMeld.xcodeproj -scheme OpenMeld -configuration Release archive -archivePath build/OpenMeld.xcarchive
   xcrun notarytool submit build/OpenMeld.zip --apple-id "$APPLE_ID" --team-id "$TEAM_ID" --password "$APP_SPECIFIC_PW" --wait
   xcrun stapler staple build/OpenMeld.app
   ```

See the companion documents in this folder for detailed implementation specs:
- `01-VIDEO-METAL-IME-TRACKPAD.md`
- `02-FINDER-FILEPROVIDER-DRAGDROP.md`
- `03-CALLS-CAMERA-NOTIFICATIONS-SPOTLIGHT.md`
