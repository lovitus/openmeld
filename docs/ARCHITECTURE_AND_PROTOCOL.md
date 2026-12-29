# OpenMeld v0.6.1 Cross-Platform Architecture, Wire Protocol & Reference Guide

This document is the canonical technical reference for **OpenMeld (`v0.6.1`)** across all platforms (**Android**, **Rust Shared Core**, **Windows 10/11 Reference Desktop**, **macOS 15+ Native Target**, and **Web/MCP**).

When starting or maintaining the **macOS 15+ client**, **90% of the stack (`crates/*` + `android/*` + `web/*`) is shared verbatim without modification**. Only the OS UI/shell presentation layer (`windows/` on Windows vs `macos/` on macOS) is platform-specific.

---

## 1. Layered System Topology & Code Reuse Boundary

```text
┌──────────────────────────────────────────────────────────────────────────────┐
│                        Platform Presentation & OS Shell                      │
│  Windows 10/11 (Reference Complete v0.6.1) │  macOS 15+ (Swift 6 Port Target)│
│  • windows/OpenMeld.Desktop (.NET 9 WPF)   │  • AppKit / SwiftUI UI Shell    │
│  • windows/OpenMeld.Native.Shell (C++20):  │  • VTDecompressionSession+Metal │
│    - d3d11_mf_renderer.cpp (D3D11VA)       │  • AVAudioEngine / VoiceProcIO  │
│    - wasapi_audio.cpp (WASAPI + Call 16k)  │  • NSTextInputClient (IME)      │
│    - explorer_cloud_mount.cpp (cldapi.dll) │  • NSFileProviderReplicatedExt  │
│    - virtual_camera.cpp (MF Virtual Cam)   │  • CoreMediaIO CMIOExtension    │
└───────────────────────────────┬────────────┴─────────────────┬───────────────┘
                                │  C99 ABI (openmeld_ffi.h)    │
┌───────────────────────────────▼──────────────────────────────▼───────────────┐
│                     100% Shared Rust Core (`crates/*`)                       │
│  • meld-protocol   : 0x4F4D wire framing, ControlMessage JSON, ConnectCode   │
│  • meld-transport  : ADB/TCP bootstrap, 2-lane RT writer, 1024-slot ctrl bus │
│  • meld-storage    : Streaming VFS cache + OS junk filter (.DS_Store/Thumbs) │
│  • meld-apk        : Pure-Rust AXML/V2-V3 cert parser (.apk/.apks/.xapk/.apkm│
│  • meld-web-host   : Embedded Axum WebSocket multi-window Web Desktop        │
│  • meld-ffi        : Leak-tracked C ABI (`libmeld_ffi.dylib` / `meld_ffi.dll`│
│  • meld-mcp-server : 19-tool Model Context Protocol AI server (`127.0.0.1`)  │
└──────────────────────────────────────────────┬───────────────────────────────┘
                                               │  USB ADB Forward / LAN TCP
┌──────────────────────────────────────────────▼───────────────────────────────┐
│                 100% Shared Android Runtime (`android/*`, v0.6.1)            │
│  • android/server (`openmeld-server.dex`, UID 2000 `app_process`, 0-root):   │
│    - OpenMeldServer.java          : 5-lane non-blocking executors & routing  │
│    - DisplaySessionManager.java   : Main mirror + Fusion VirtualDisplay/VDM, │
│      Work Profile startActivityAsUser, Samsung SecondaryLauncher defeat,     │
│      cycle-free leaf locks, FLAG_SECURE watcher, 24x250ms forwarded insets   │
│    - InputInjector.java           : Per-display MotionEvent/KeyEvent/Pinch/  │
│      PredictiveBack injection with monotonic microsecond velocity timing     │
│    - AudioCaptureEngine.java      : AudioPlaybackCapture + headphone yield   │
│    - PstnCallEngine.java          : Telecom control + 16kHz call uplink/down │
│    - FileAndPackageEngine.java    : Multi-user/Work Profile LauncherApps &   │
│      100% in-RAM icon cache + VFS range streaming + StorageStats analyzer    │
│    - McpUiInspector.java          : On-demand UiAutomation + 60s idle release│
│    - ImeWatchdogMain.java         : @openmeld_ime_watchdog abstract socket + │
│      stdin pipe EOF instant IME restore (0 disk writes, 0 zombie processes)  │
│  • android/helper (`openmeld-helper.apk`, versionCode=10, versionName=0.6.1):│
│    - MeldInputMethodService.java  : Zero-height cursor-following IME bridge  │
│    - MeldNotificationService.java : Notification sync, OTP extract, reply    │
│    - MeldBridgeService.java       : Camera2 H.264, AppWidgetHost, clipboard  │
└──────────────────────────────────────────────────────────────────────────────┘
```

---

## 2. Windows Reference Implementation → macOS 1:1 Counterpart Map

When implementing any feature on macOS, inspect the corresponding battle-tested Windows file first so edge cases (race conditions, Work Profile composite keys, zero-latency flags, zero-idle-CPU gating) are preserved 1:1:

| Subsystem | Windows Reference File (`v0.6.1`) | macOS Swift / Objective-C++ Counterpart | Critical Invariants to Preserve |
| :--- | :--- | :--- | :--- |
| **FFI Session, Auto-Reconnect & In-RAM Icon Cache** | `windows/OpenMeld.Desktop/Services/MeldClientController.cs` | `MeldEngineBridge.swift` | Check `meld_post_control_json(...) < 0` -> serialized per-serial auto-reconnect + immediate command replay; handle `session_disconnected`; keep app icons 100% in RAM (`NSCache` / `Dictionary`), **0 disk cache files**. |
| **App Drawer, Work Profile Filter & Settings** | `windows/OpenMeld.Desktop/Windows/MainWindow.cs`, `Services/ContinuityHelpers.cs` | `MainWindowController.swift`, `WorkProfileIdentity.swift` | Key every app & window by **`(packageName, userId)`** (`WorkProfileAppIdentity`); filter chips `All / Personal / Work (<profile_name>)`; emerald briefcase badge on `is_work_profile == true`; Pinyin search. |
| **Fusion & Phone Screen Window Lifecycle** | `windows/OpenMeld.Desktop/Windows/AndroidStreamWindow.cs`, `Services/MirrorViewport.cs` | `AndroidStreamWindowController.swift`, `MirrorViewport.swift` | Atomic `StreamDisplayClaimRegistry` for concurrent multi-window opens; dismiss `LaunchingVeil` on **first non-config H.264 packet**; demand-only `+3.5s` retry / `+8.0s` `RelaunchVeil` watchdog (`0%` steady-state CPU); in-place `FusionLaunchRecovery` (`launch_app` with `display_id`); leading+trailing physical pixel resize convergence (`alignEven2`). |
| **Zero-Latency Hardware H.264 Decode** | `windows/OpenMeld.Native.Shell/src/d3d11_mf_renderer.cpp` | `MetalVideoRenderer.swift` (`VTDecompressionSession` + `CAMetalLayer` / `AVSampleBufferDisplayLayer`) | Rewrite Annex-B SPS VUI (`max_num_reorder_frames = 0`, `max_dec_frame_buffering = 1`) before `CMVideoFormatDescriptionCreateFromH264ParameterSets`; enable `RealTime` decode & `DisplayImmediately` so DPB latency is **0 frames**. |
| **48 kHz Media Audio & 16 kHz Direct Call Voice** | `windows/OpenMeld.Native.Shell/src/wasapi_audio.cpp`, `Windows/CallIslandWindow.cs` | `CoreAudioEngine.swift`, `CallDynamicIslandPanel.swift` | **Mandatory Audio Safety**: clamp Android `<= 1/15` via `meld_enforce_safe_min_volume` and host player initial gain to `0.02` (`2%`); release audio hardware after `2s` silence for `0%` idle drain; support `0x0A` 16 kHz call downlink + `meld_send_call_audio_uplink`. |
| **Native Cursor-Following IME** | `windows/OpenMeld.Desktop/Controls/StreamHostControl.cs` (`IMM32`) | `MeldStreamNSView.swift` (`NSTextInputClient`) | Toolbar buttons must set `refusesFirstResponder = true`; flip Android top-left `(caret_x, caret_y, caret_height)` to macOS bottom-left screen coordinates in `firstRect(forCharacterRange:)`. |
| **OS File Manager Sidebar Mount** | `windows/OpenMeld.Native.Shell/src/explorer_cloud_mount.cpp` | `OpenMeldFileProvider` (`NSFileProviderReplicatedExtension`) | Compare `(size, modified_ms)` before signaling item updates so reconnects cause **0 redundant metadata disk writes**; filter `.DS_Store` / `._*` (`meld-storage`). |
| **Virtual Webcam** | `windows/OpenMeld.Native.Shell/src/virtual_camera.cpp` | `OpenMeldCameraExt` (`CMIOExtension`) | Demand-only `camera_control` (`enable: true` on first client stream start, `enable: false` on last stop -> `0` idle camera battery drain). |
| **Brand Icon Assets** | `windows/OpenMeld.Desktop/Assets/openmeld.ico`, `openmeld_icon_128.png` | `Assets.xcassets/AppIcon.appiconset` | Reuse the **Green Penguin inside 4-Pane Frosted Glass** artwork across `.app`, Menu Bar `NSStatusItem`, Finder FileProvider domain icon, and Quick Look. |

---

## 3. Binary Wire Protocol (`WIRE_MAGIC = 0x4F4D` / `"OM"`)

Every frame on the transport socket uses a **7-byte Big-Endian outer header** (`MAX_FRAME_SIZE = 32 MiB`):

```text
+---------------+---------------+-------------------------------+-------------------+
| magic: u16_be | frame_type:u8 | payload_len: u32_be           | payload[len]      |
| 0x4F 0x4D     | 0x01 .. 0x0A  | 0 .. 33,554,432               | ...               |
+---------------+---------------+-------------------------------+-------------------+
```

### Binary Payload Headers by `FrameType`

1. **`0x01` `ControlJson`**: UTF-8 JSON object tagged with `"type": "<snake_case>"` (`crates/meld-protocol/src/lib.rs` `ControlMessage`). Routed on a dedicated lossless **1024-slot control channel** (`v0.6.1`) isolated from high-FPS video bursts.
2. **`0x02` `VideoH264` & `0x06` `CameraH264`** (`17-byte` Big-Endian header + Annex-B H.264 NAL units):
   - `[0..4]` `display_id: i32_be` (`0` = main phone screen mirror; `> 0` = Fusion VirtualDisplay ID)
   - `[4..12]` `pts_us: i64_be`
   - `[12]` `flags: u8` (`bit 0 (0x01)` = IDR keyframe; `bit 1 (0x02)` = SPS/PPS codec config)
   - `[13..15]` `width: u16_be`
   - `[15..17]` `height: u16_be`
   - `[17..]` Annex-B H.264 bitstream (`00 00 00 01 ...`)
3. **`0x03` `AudioPcm`** (`14-byte` Big-Endian header + PCM16LE audio):
   - `[0..4]` `sample_rate: u32_be` (`48000`)
   - `[4]` `channels: u8` (`2`)
   - `[5]` `encoding: u8` (`0` = `PCM16LE`, `1` = `Opus`)
   - `[6..14]` `pts_us: i64_be`
   - `[14..]` Interleaved `Int16` little-endian samples
4. **`0x04` `InputFast`** (`43-byte` Big-Endian zero-allocation payload = `50-byte` atomic wire packet):
   - `[0]` `kind: u8` (`0` = Touch, `1` = Scroll, `2` = Key, `3` = Pinch, `4` = SystemEdgeGesture / PredictiveBack, `5` = Hover)
   - `[1..5]` `display_id: i32_be`
   - `[5]` `action: u8` (`0` = Down/Begin, `1` = Up/End, `2` = Move/Change, `3` = Cancel)
   - `[6]` `pointer_count: u8`
   - `[7..23]` `x1, y1, x2, y2: f32_be` (in stream pixel coordinates `0..width`, `0..height`)
   - `[23..31]` `scroll_x, scroll_y: f32_be`
   - `[31..35]` `keycode: i32_be` (Android `KeyEvent.KEYCODE_*`)
   - `[35..39]` `meta_state: i32_be` (Android `KeyEvent.META_*`)
   - `[39..43]` `timing_us: u32_be` (monotonic microsecond timestamp preserving native fling velocity; `Move`/`Hover` packets coalesce in-place while `Down`/`Up`/`Cancel`/`Key`/`Scroll` are never dropped)
5. **`0x07` `WidgetFrame`**: `[0..4] widget_id: i32_be` + PNG image bytes.
6. **`0x0A` `CallAudioPcm`** (`9-byte` Big-Endian header + `16,000 Hz` Mono `PCM16LE`, `640 B` / `20 ms`):
   - `[0]` `direction: u8` (`0` = Downlink Phone->Host, `1` = Uplink Host->Phone)
   - `[1..9]` `pts_us: i64_be`
   - `[9..]` `16 kHz` Mono `PCM16LE` samples

---

## 4. Core `ControlMessage` Lifecycle & `v0.6.1` Engineering Invariants

### A. Display Open, Work Profile & Flow Control
- **Open Fusion App Window**:
  ```json
  {
    "type": "open_meld_app_display",
    "package_name": "com.coolapk.market",
    "user_id": 10,
    "width": 540,
    "height": 1110,
    "dpi": 220,
    "bitrate_bps": 8000000,
    "pins_density": false
  }
  ```
  - `user_id = 0` is Personal profile; `user_id > 0` (e.g. `10`) is an Android **Work Profile** (`ManagedProfile`). Android server automatically unpauses Work Profile Quiet Mode if needed and launches via `startActivityAsUser` with `WINDOWING_MODE_FULLSCREEN` + `+320ms/+750ms` Samsung `SecondaryLauncher` foreground restoration.
  - **Even-2 Geometry Rule**: Always align width/height to even numbers (`w & ~1`, `h & ~1`, min `240`) — **never** align to 8, which distorts aspect ratio and introduces black bars.
- **Server Responses**:
  - Success: `{"type":"display_opened","display_id":194,"package_name":"com.coolapk.market","user_id":10,"width":540,"height":1110,"dpi":220,"is_virtual":true}`
  - Failure: `{"type":"display_open_failed","package_name":"...","user_id":10,"is_virtual":true,"error":"..."}`
  - Session Drop (synthesized by `meld-ffi`): `{"type":"session_disconnected","serial":"...","reason":"..."}`
- **Demand-Only `FrameAck` (`3 MB` Congestion Gate, `0.0000%` Idle CPU)**:
  - Android pauses `MediaCodec` output emission if unacknowledged video bytes exceed `3 MiB`.
  - The desktop client accumulates received video bytes per `display_id` and schedules a **one-shot 35–45 ms coalesced timer** calling `meld_post_control_json` with `{"type":"frame_ack","display_id":id,"cumulative_bytes":total}` **ONLY when new frames arrive**. When the screen is static, the timer stays stopped (`0` wakeups/sec).

### B. Mandatory Zero-Disk-Write & Zero-Idle-CPU Budget (`v0.6.0+`)
Every OpenMeld client (Windows and macOS) MUST uphold verified steady-state metrics:
1. **`0.0000%` Steady-State Idle CPU**: No polling timers when connected at idle or viewing a static Android screen; stop waveform/spinner animations whenever hidden or paused; close audio output device after 2 seconds of silence.
2. **`0` Unnecessary Disk Writes**:
   - App icons (`icon_png_b64` in `list_apps_response`) are decoded into **in-memory bitmaps only** (never write per-app PNG files to disk cache).
   - Clipboard images stay in memory until an explicit file drag-out occurs.
   - Preferences flush to disk only after content dirty-check + `600 ms` debounce.
   - FileProvider / Cloud Files placeholders skip metadata rewrites when `(size, modified_ms)` are unchanged.
3. **Mandatory Audio Volume Safety**: Always enforce `<= 1/15` on Android (`meld_enforce_safe_min_volume`) and `0.02` (`2%`) initial host audio gain when enabling audio or call voice forwarding.
