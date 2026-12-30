# OpenMeld (`v0.7.3`)

[![Release](https://img.shields.io/badge/release-v0.7.3-0078D4?style=flat-square)](https://github.com/lovitus/openmeld/releases/tag/v0.7.3)
[![OpenMeld CI](https://github.com/lovitus/openmeld/actions/workflows/ci.yml/badge.svg)](https://github.com/lovitus/openmeld/actions/workflows/ci.yml)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64%20%7C%20Android%20%7C%20macOS%2015%2B-10B981?style=flat-square)](https://github.com/lovitus/openmeld/releases)

**OpenMeld** is a pure-native, zero-bloat Android–Desktop continuity suite for **Windows 10/11**, **macOS 15+**, and **modern Web browsers**, engineered for native-speed sub-frame responsiveness, **`0.0000%` steady-state idle CPU**, and **zero unnecessary disk writes** across both desktop and Android.

## Getting Started / Installation (Windows 10/11 `x64`)

1. Download **`OpenMeld-v0.7.3-win-x64.zip`** from [**GitHub Releases**](https://github.com/lovitus/openmeld/releases), extract it to any folder, and launch **`OpenMeld.exe`**.
2. **100% Self-Contained Out of the Box**: `OpenMeld-v0.7.3-win-x64.zip` bundles the self-contained `.NET 9` runtime, Rust core + 19-tool MCP server (`meld_ffi.dll`, `openmeld-mcp-server.exe`), C++20 `D3D11VA`/`WASAPI`/CloudFiles/VirtualCam native shell (`openmeld_shell.dll`), Android privileged server DEX & companion Helper APK (`Payload/openmeld-server.dex`, `Payload/openmeld-helper.apk`), and official Android `platform-tools` (`Payload/platform-tools/adb.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll`) — **zero Android SDK installation or `PATH` setup is required on clean PCs**.
3. Enable **USB Debugging** in Android **Developer Options** and connect via USB (or pair over **Wireless ADB** directly in the app); OpenMeld automatically cold-starts its bundled `adb.exe`, deploys the Android runtime, silently installs/upgrades `openmeld-helper.apk`, and automatically detects & self-heals **Work Profile** Helper installations (`壶中界` / `Island` / `Shelter` / Android Enterprise via `install-existing`) on connect — **zero manual APK installation is required**.

## Key Capabilities

1. **Dual Display Modes (`Phone Screen` & `Fusion Multi-Window`) + Full Work Profile Support**:
   - Mirror the physical Android screen (`display_id = 0` with live rotation lock) OR run multiple Android apps side-by-side in independent, freely resizable desktop windows (`VirtualDisplay` / Android 16+ `VirtualDeviceManager`, `0px` zero-pillarbox leading+trailing resize convergence).
   - Full **Android Work Profile (`ManagedProfile`, e.g. `user 10` — `壶中界` / `Island` / `Shelter` / Android Enterprise)** discovery, automatic on-connect Helper `install-existing` self-healing, Quiet-Mode auto-wake, `All / Personal / Work` drawer filtering, emerald briefcase badging, Pinyin search, and side-by-side personal + work dual-instance windows.
   - **Isolated `DisplayGroup`s, `REMOVE_MODE_DESTROY_CONTENT` Zero-Reparenting Teardown & Physical OLED Sleep Protection (`v0.7.3`)**: Fusion apps run in isolated `DisplayGroup`s (`VD_FLAG_OWN_DISPLAY_GROUP`, `displayGroupId > 0`) with `WindowManager.REMOVE_MODE_DESTROY_CONTENT` (`removeMode = 2`) zero-reparenting Fusion teardown and pre-release wake-lock teardown (`0` `ON_AFTER_RELEASE` flags on virtual displays) — eliminating dying-task reparenting/resume on `Display 0` and `ON_AFTER_RELEASE` wake-lock leaks when closing Fusion apps while the physical OLED screen (`Display 0`) is off, keeping `Display 0` 100% dark/asleep across Fusion app launch, input, minimize, and close whenever Main Screen Mirror is not open.
   - **Fusion Window Close Modes**: Clicking **`✕`** stops and removes the app task cleanly in place via `REMOVE_MODE_DESTROY_CONTENT` without reparenting onto `Display 0` (like swiping away in Android Recents, preventing closed apps from piling up on the phone's physical screen), while **`⋯ -> 关闭窗口并最小化程序（保留后台现场）`** switches to `REMOVE_MODE_MOVE_CONTENT_TO_PRIMARY` (`removeMode = 0`), closes the PC window, and keeps the app's live state minimized in the background without waking or cluttering the phone screen (resumable on either the phone or PC Fusion mode).
   - **Zero-Polling Homepage Live Device Telemetry & Control Bar (`v0.7.3`)**: Real-time event-driven per-device status and 1-click control bar directly on the desktop Homepage (`屏幕开启 / 屏幕已关`、`已解锁 / 已锁屏`、`实时电量与充电状态`), delivering instant physical OLED screen power toggle, main-screen lock/unlock (with automatic main-screen PIN-input fallback when secure keyguard remains locked), and live battery level + charging telemetry at `0.0000%` steady-state idle CPU.
2. **Sub-Frame Zero-Latency Hardware Decode, Cursor-Following IME & Trackpad Gestures**:
   - Hardware H.264 decode (`D3D11VA` + `DXGI_PRESENT_ALLOW_TEARING` on Windows; `VTDecompressionSession` + `Metal` on macOS) with real-time SPS VUI `max_num_reorder_frames=0` bitstream rewrite eliminating multi-frame DPB reorder lag.
   - Native desktop cursor-following input methods (`IMM32` on Windows, `NSTextInputClient` on macOS) bound per virtual display via `DISPLAY_IME_POLICY_LOCAL`, plus inertia scroll, pinch-to-zoom, and Android 14+ Predictive Back gestures over 50-byte atomic `InputFast` wire packets.
3. **Zero Unnecessary Disk Writes & Ultra-Low Idle Power (`v0.6.0+`)**:
   - Android `@openmeld_ime_watchdog` abstract-socket + kernel pipe `EOF` singleton (`0` heartbeat files, `<1ms` disconnect IME restore, `0` zombie processes), 100% in-RAM app icon caches on both Android and desktop, demand-only `FrameAck` flow control, and cycle-free leaf monitor locks (`v0.6.1`).
4. **Native OS File Manager Mounting & Storage Space Analyzer**:
   - Mounts Android storage directly into **Windows File Explorer** (`cldapi.dll` Cloud Files SyncRoot) and **macOS Finder** (`FileProvider.framework`) with streaming range hydration, OS metadata junk filtering (`desktop.ini`, `Thumbs.db`, `.DS_Store`), bidirectional drag-and-drop, and storage breakdown.
5. **Phone Calls (Zero-Bluetooth 16 kHz Direct Voice + HFP), Notifications & Universal Clipboard**:
   - Answer, decline, dial, mute, record `.m4a` calls, and route two-way `16 kHz` call voice directly over USB/Wi-Fi (`FrameType::CallAudioPcm = 0x0A`) or Bluetooth HFP.
   - Native desktop notifications with 1-click OTP verification code copy, inline `RemoteInput` reply, and bidirectional text/PNG clipboard sync.
6. **Virtual Webcam, Desktop Widgets, APK/XAPK/APKS/APKM Installer & 19-Tool AI MCP Server**:
   - Use Android `Camera2` lenses as a system webcam, pin Android home-screen widgets to the desktop, inspect/install split APK bundles in pure Rust, and automate Android via `openmeld-mcp-server` (19 MCP tools with 60s idle `UiAutomation` auto-release).

## Repository Architecture & Documentation Index

- `crates/` — 100% shared cross-platform Rust core (`meld-protocol`, `meld-transport`, `meld-apk`, `meld-storage`, `meld-web-host`, `meld-ffi`, `meld-mcp-server`) + canonical C header [`crates/meld-ffi/include/openmeld_ffi.h`](crates/meld-ffi/include/openmeld_ffi.h).
- `android/server/` — Zero-root `UID 2000` privileged `app_process` server (`openmeld-server.dex`).
- `android/helper/` — Companion Android APK (`openmeld-helper.apk`, `versionCode=17`, `versionName=0.7.3`).
- `windows/` — Reference production Windows 10/11 client (`OpenMeld.Native.Shell` C++20 D3D11VA/WASAPI/CloudFiles/VirtualCam + `OpenMeld.Desktop` `.NET 9` Fluent Vector UI + `OpenMeld.Tests` xUnit suite) with bundled `Payload/platform-tools/adb.exe`.
- `web/` — Embedded zero-install multi-window Web Desktop client.
- **Technical & macOS 15+ Porting Documentation**:
  - [`docs/ARCHITECTURE_AND_PROTOCOL.md`](docs/ARCHITECTURE_AND_PROTOCOL.md) — **Start Here**: Complete system topology, Windows-to-macOS 1:1 counterpart file map, `0x4F4D` binary wire protocol, `ControlMessage` JSON contracts, Work Profile rules, and `v0.7.3` zero-latency / zero-disk-write invariants.
  - [`docs/macos-porting/00-MASTER-PORTING-PLAYBOOK.md`](docs/macos-porting/00-MASTER-PORTING-PLAYBOOK.md) — Xcode target topology, `openmeld_ffi.h` Swift bridging, brand icon packaging (`AppIcon.icns`), entitlements, universal binary build, and notarization.
  - [`docs/macos-porting/01-VIDEO-METAL-IME-TRACKPAD.md`](docs/macos-porting/01-VIDEO-METAL-IME-TRACKPAD.md) — Zero-latency `VTDecompressionSession`/Metal (with SPS `max_num_reorder_frames=0`), even-2 zero-pillarbox resize convergence, demand-only `FrameAck`, `NSTextInputClient` IME, and session auto-recovery.
  - [`docs/macos-porting/02-FINDER-FILEPROVIDER-DRAGDROP.md`](docs/macos-porting/02-FINDER-FILEPROVIDER-DRAGDROP.md) — Finder `NSFileProviderReplicatedExtension` (zero redundant metadata writes), Quick Look APK inspector, and bidirectional drag-and-drop.
  - [`docs/macos-porting/03-CALLS-CAMERA-NOTIFICATIONS-SPOTLIGHT.md`](docs/macos-porting/03-CALLS-CAMERA-NOTIFICATIONS-SPOTLIGHT.md) — 16 kHz direct call audio, `CoreMediaIO` virtual webcam, notifications, Work-Profile-aware Spotlight `.app` launchers, and desktop widgets.
