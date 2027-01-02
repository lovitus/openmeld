# OpenMeld v0.7.4 Cross-Platform Architecture, Wire Protocol & Reference Guide

This document is the canonical technical reference for **OpenMeld (`v0.7.4`, Android Helper `versionCode=18` / `versionName=0.7.4`)** across all platforms (**Android**, **Rust Shared Core**, **Windows 10/11 Reference Desktop**, **macOS 15+ Native Target**, and **Web/MCP**).

When building or maintaining the **macOS 15+ client**, **90% of the stack (`crates/*` + `android/*` + `web/*`) is shared verbatim without modification**. Only the OS UI/shell presentation layer (`windows/` on Windows vs `macos/` on macOS) is platform-specific.

---

## 1. Layered System Topology & Code Reuse Boundary

```text
┌──────────────────────────────────────────────────────────────────────────────────┐
│                         Platform Presentation & OS Shell                         │
│  Windows 10/11 (Reference Complete v0.7.4)   │  macOS 15+ (Swift 6 Port Target)  │
│  • windows/OpenMeld.Desktop (.NET 9 WPF)     │  • AppKit / SwiftUI UI Shell      │
│  • windows/OpenMeld.Native.Shell (C++20):    │  • VTDecompressionSession + Metal │
│    - d3d11_mf_renderer.cpp (D3D11VA 0-lag)   │  • AVAudioEngine / VoiceProcIO    │
│    - wasapi_audio.cpp (WASAPI 48k + Call 16k)│  • NSTextInputClient (CJK IME)    │
│    - explorer_cloud_mount.cpp (cldapi.dll)   │  • NSFileProviderReplicatedExt    │
│    - ime_dwm_vcam.cpp (IMM32 / DWM / VCam)   │  • CoreMediaIO CMIOExtension      │
└─────────────────────────────────┬────────────┴─────────────────┬─────────────────┘
                                  │  C99 ABI (openmeld_ffi.h)    │
┌─────────────────────────────────▼──────────────────────────────▼─────────────────┐
│                       100% Shared Rust Core (`crates/*`)                         │
│  • meld-protocol   : 0x4F4D wire framing, ControlMessage JSON, ConnectCode       │
│  • meld-transport  : Bundled ADB discovery, zero-poll host:track-devices-l,      │
│                      smart_shell_v1 0-subprocess shell: fallback (QtScrcpy safe),│
│                      WADB zombie purge & 6s/22s handshake, Work Profile APK      │
│                      self-healing, 2-lane RT writer, 1024-slot lossless ctrl bus │
│  • meld-storage    : Streaming VFS cache + OS junk filter (.DS_Store/Thumbs.db)  │
│  • meld-apk        : Pure-Rust AXML/V2-V3 cert parser (.apk/.apks/.xapk/.apkm)   │
│  • meld-web-host   : Embedded Axum WebSocket multi-window Web Desktop            │
│  • meld-ffi        : Leak-tracked C ABI (`libmeld_ffi.dylib` / `meld_ffi.dll`)   │
│  • meld-mcp-server : 19-tool Model Context Protocol AI server (`127.0.0.1`)      │
└────────────────────────────────────────────────┬─────────────────────────────────┘
                                                 │  USB ADB Forward / WADB / LAN TCP
┌────────────────────────────────────────────────▼─────────────────────────────────┐
│                  100% Shared Android Runtime (`android/*`, v0.7.4)               │
│  • android/server (`openmeld-server.dex`, UID 2000 `app_process`, 0-root):       │
│    - OpenMeldServer.java               : ensureSystemTypefaceInitialized()       │
│      (`libhwui.so` `gDefaultTypeface` guard), MAX_PRIORITY fast-input reader + 6 │
│      isolated non-blocking executors, multi-user Helper loopback (127.0.0.1:     │
│      27186), & <0.1ms zero-polling device telemetry reconciliation               │
│    - DisplaySessionManager.java        : Main mirror + Fusion VirtualDisplay &   │
│      Android 16+ VDM (2400px invariant-DPI), DESTROY_CONTENT_ON_REMOVAL (1<<8),  │
│      close_mode (remove_task / minimize + same-taskId resume / keep_handoff),    │
│      Work Profile 4-tier startActivityAsUser, keyguard_state_changed + bouncer   │
│      FLAG_SECURE detector, physical handoff/reclaim, 24×250ms forwarded insets   │
│    - InputAndCallBridge.java           : Per-display MotionEvent/KeyEvent/Pinch/ │
│      PredictiveBack/Hover injection with monotonic microsecond timing + Telecom  │
│    - DisplayPowerController.java       : Android 12–16 physical OLED blackout    │
│      (POWER_MODE_OFF=0 / NORMAL=2 via services.jar DisplayControl + PID guard)   │
│    - PrivilegedNotificationEngine.java : UID 2000 notification listener, inline  │
│      reply, action trigger, dismiss, snooze, & media session control             │
│    - AudioCaptureEngine.java           : AudioPlaybackCapture + headphone yield  │
│    - PstnCallEngine.java               : Telecom state + 16kHz call uplink/down  │
│    - FileAndPackageEngine.java         : Multi-user/Work Profile LauncherApps,   │
│      safe ActivityInfo.loadLabel(pm) catalog & 100% in-RAM prewarmed icons,      │
│      VFS range streaming, StorageStats                                           │
│    - McpUiObserver.java                : On-demand UiAutomation + screenshot     │
│    - ShellAttributionContext.java      : com.android.shell UID 2000 Attribution, │
│      per-user runtime/AppOps grant, Work Profile install-existing self-healing   │
│    - ImeWatchdogMain.java              : @openmeld_ime_watchdog abstract socket  │
│      + stdin pipe EOF instant IME restore (0 periodic disk writes, 0 zombies)    │
│  • android/helper (`openmeld-helper.apk`, versionCode=18, versionName=0.7.4):    │
│    - MeldInputMethodService.java       : Zero-height cursor-following IME bridge │
│    - MeldNotificationService.java      : Notification sync, OTP extract, reply   │
│    - MeldBridgeService.java            : Zero-polling battery/screen/unlock push,│
│      clipboard bridge, URI grants, & HelperWire (127.0.0.1:27186)                │
│    - MeldCameraController.java         : On-demand Camera2 H.264 webcam encoder  │
│    - MeldWidgetController.java         : Offscreen Presentation hardware widgets │
│    - FusionSecondaryHomeActivity.java  : Defeats DeX / SecondaryLauncherhijack   │
│    - MeldFileSaveActivity / MeldLinkBrowserActivity : Leased Save-to-PC & URL    │
└──────────────────────────────────────────────────────────────────────────────────┘
```

---

## 2. Windows Reference Implementation → macOS 1:1 Counterpart Map

Before implementing any subsystem on macOS, inspect the corresponding `v0.7.4` Windows reference file so every solved trap (multi-device `SelectedSerial` gating, `"历史设备"` offline wireless reconnect with 5-minute zero-disk-churn history guard, Work Profile `(packageName, userId)` composite keys, invariant Fusion DPI, `500ms` post-IME `Esc` suppression, lockscreen raw PIN input, and `0.0000%` idle CPU) is preserved 1:1:

| Subsystem | Windows Reference File (`v0.7.4`) | macOS Swift / Objective-C++ Counterpart | Critical `v0.7.4` Invariants to Preserve |
| :--- | :--- | :--- | :--- |
| **FFI Session, Hotplug Tracker, Auto-Reconnect & In-RAM Icon Cache** | `windows/OpenMeld.Desktop/Services/MeldClientController.cs` | `MeldEngineBridge.swift` | Handle `serial_utf8 == ""` -> `adb_devices_changed` zero-polling hotplug push; auto-record connected devices into `DeviceHistory`; check `meld_post_control_json(...) < 0` -> serialized per-serial auto-reconnect + immediate command replay; handle `session_disconnected`; keep app icons 100% in RAM (`Dictionary` keyed by `"\(serial):\(pkg)#\(userId)"`), **0 disk cache files**. |
| **Main Panel, Multi-Device Gating, `"历史设备"` History Reconnect, 3-Pill Telemetry & WADB Connect** | `windows/OpenMeld.Desktop/Windows/MainWindow.cs`, `Services/MeldPreferences.cs`, `Services/ContinuityHelpers.cs` | `MainWindowController.swift`, `MeldPreferencesStore.swift`, `WorkProfileIdentity.swift` | Strict `SelectedSerial` gating across all per-device caches (apps, 3-pill telemetry, handoff card, storage view); **`[历史设备]` button directly left of `[↻ 扫描]`** (`MeldPreferences.DeviceHistory`, max 32 entries, 5-minute `300,000 ms` zero-disk-churn guard) for 1-click reconnection of offline/unlisted Wireless ADB (`IP:Port`) endpoints + `"从历史设备重连"` on the disconnected guide card; 3-pill `☀️/🌙 Screen` · `🔓/🔒 Lock` (`+260ms` PhoneScreen PIN fallback) · `🔋/⚡ Battery` strip; manual WADB `IP:Port` card; Work Profile `(packageName, userId)` keys & filter chips. |
| **Fusion & Phone Screen Window Lifecycle** | `windows/OpenMeld.Desktop/Windows/AndroidStreamWindow.cs`, `Windows/StreamStageOverlayWindow.cs`, `Services/MirrorViewport.cs` | `AndroidStreamWindowController.swift`, `MirrorViewport.swift` | **`2400px` max cap** (`FusionSessionMaxSize = 2400`) + `1.5x` supersampling on `< 1.5x` monitors + **invariant `lockedFusionSessionDpi`** across width/height resize; `close_mode` (`"remove_task"` default vs `"minimize"` in `⋯` menu vs `"keep_handoff"`); `☀️/🌙` physical OLED blackout (auto-restore on close) + `🔒` lock main screen; `FLAG_SECURE` physical handoff/reclaim; clean header (`WxH` pill inside `⋯` menu). |
| **Zero-Latency Hardware H.264 Decode** | `windows/OpenMeld.Native.Shell/src/d3d11_mf_renderer.cpp` | `MetalVideoRenderer.swift` (`VTDecompressionSession` + `CAMetalLayer`) | Rewrite Annex-B SPS VUI (`max_num_reorder_frames = 0`, `max_dec_frame_buffering = 1`) before `CMVideoFormatDescriptionCreateFromH264ParameterSets`; enable `RealTime` decode & `DisplayImmediately` (`0`-frame DPB latency). |
| **Native Cursor-Following IME & Lockscreen Raw PIN Bypass** | `windows/OpenMeld.Desktop/Windows/StreamHostControl.cs`, `Windows/AndroidStreamWindow.cs` | `MeldStreamNSView.swift` (`NSTextInputClient`) | Toolbar buttons must set `refusesFirstResponder = true`; **`500ms` post-IME `Esc` suppression**; when `displayId == 0 && deviceKeyguardLocked`, bypass IME for `0..9` / `Return` and send hardware `KEYCODE_0..9` (`7..16`) / `KEYCODE_ENTER` (`66`) directly + show non-blocking HUD on `bouncer_secure == true`. |
| **48 kHz Media Audio & 16 kHz Direct Call Voice** | `windows/OpenMeld.Native.Shell/src/wasapi_audio.cpp`, `Windows/CallOverlayWindow.cs`, `Services/DirectPhoneCallService.cs` | `CoreAudioEngine.swift`, `CallDynamicIslandPanel.swift` | **Mandatory Audio Safety**: silently clamp Android `<= 1/15` via `meld_enforce_safe_min_volume` (`flags = 0`, no Android volume OSD) and host player initial gain to `0.02` (`2%`); release audio hardware after `2s` silence; support `0x0A` 16 kHz call downlink + `meld_send_call_audio_uplink`. |
| **OS File Manager Sidebar Mount** | `windows/OpenMeld.Native.Shell/src/explorer_cloud_mount.cpp` | `OpenMeldFileProvider` (`NSFileProviderReplicatedExtension`) | Deterministic `NSFileProviderItemVersion` from `(size, modified_ms)` (`0` redundant disk writes on reconnect); filter `.DS_Store` / `._*`; pass `user_id` on `drag_drop_received_on_android`. |
| **Virtual Webcam** | `windows/OpenMeld.Native.Shell/src/ime_dwm_vcam.cpp` | `OpenMeldCameraExt` (`CMIOExtension`) | Demand-only `camera_control` (`enable: true` on first client stream start, `enable: false` on last stop -> `0` idle camera battery drain); parse **13-byte** `0x06` `CameraH264` header. |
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

1. **`0x01` `ControlJson`**: UTF-8 JSON object tagged with `"type": "<snake_case>"` (`crates/meld-protocol/src/lib.rs` `ControlMessage` + raw `"type"` pass-through). Routed on a dedicated lossless **1024-slot control channel** isolated from high-FPS video bursts.
2. **`0x02` `VideoH264`** (`17-byte` Big-Endian `VideoFrameHeader` + Annex-B H.264 NAL units):
   - `[0..4]` `display_id: i32_be` (`0` = main phone screen mirror; `> 0` = Fusion VirtualDisplay ID)
   - `[4..12]` `pts_us: i64_be`
   - `[12]` `flags: u8` (`bit 0 (0x01)` = IDR keyframe; `bit 1 (0x02)` = SPS/PPS codec config)
   - `[13..15]` `width: u16_be`
   - `[15..17]` `height: u16_be`
   - `[17..]` Annex-B H.264 bitstream (`00 00 00 01 ...`)
3. **`0x03` `AudioPcm`** (`14-byte` Big-Endian `AudioFrameHeader` + PCM16LE audio):
   - `[0..4]` `sample_rate: u32_be` (`48000`)
   - `[4]` `channels: u8` (`2`)
   - `[5]` `encoding: u8` (`0` = `PCM16LE`, `1` = `Opus`)
   - `[6..14]` `pts_us: i64_be`
   - `[14..]` Interleaved `Int16` little-endian samples
4. **`0x04` `InputFast`** (`43-byte` Big-Endian zero-allocation `FastInputEvent` = `50-byte` atomic stack-encoded wire packet):
   - `[0]` `kind: u8` (`0` = Touch, `1` = Scroll, `2` = Key, `3` = Pinch, `4` = SystemEdgeGesture / PredictiveBack, `5` = Hover)
   - `[1..5]` `display_id: i32_be`
   - `[5]` `action: u8` (`0` = Down/Begin, `1` = Up/End, `2` = Move/Change, `3` = Cancel)
   - `[6]` `pointer_count: u8` (`1..2` normal touch/pinch; `3` WASD virtual stick; `4..10` game tap slots)
   - `[7..23]` `x1, y1, x2, y2: f32_be` (in stream pixel coordinates `0..width`, `0..height`)
   - `[23..31]` `scroll_x, scroll_y: f32_be`
   - `[31..35]` `keycode: i32_be` (Android `KeyEvent.KEYCODE_*`)
   - `[35..39]` `meta_state: i32_be` (Android `KeyEvent.META_*`)
   - `[39..43]` `timing_us: u32_be` (monotonic microsecond timestamp preserving native fling velocity; only pointer/gesture `Move` (`kind` in `0, 3, 4` with `action == 2`) and `Hover` (`kind == 5`) coalesce in-place, while `Down`/`Up`/`Cancel`/`Key`/`Scroll` are **never** coalesced or dropped)
5. **`0x05` `FileChunk`** (`17-byte` Big-Endian header + file slice bytes, capped at `32 KiB` per wire chunk so `InputFast` preempts bulk transfers in `< 0.5 ms`):
   - `[0..8]` `req_id: u64_be`
   - `[8..16]` `offset: u64_be`
   - `[16]` `eof: u8` (`0` = more chunks follow, `1` = final chunk)
   - `[17..]` Raw file bytes
6. **`0x06` `CameraH264`** (`13-byte` Big-Endian header emitted by `HelperWire.sendCameraH264` + Annex-B H.264 NAL units — **note: 13 bytes, NOT 17 bytes!**):
   - `[0]` `front: u8` (`0` = rear camera, `1` = front camera)
   - `[1..3]` `width: u16_be`
   - `[3..5]` `height: u16_be`
   - `[5..13]` `pts_us: i64_be`
   - `[13..]` Camera2 Annex-B H.264 bitstream (`00 00 00 01 ...`)
7. **`0x07` `WidgetFrame`** (`8-byte` Big-Endian header emitted by `HelperWire.sendWidgetPng` + PNG image bytes — **note: 8 bytes, NOT 4 bytes!**):
   - `[0..4]` `widget_id: i32_be`
   - `[4..6]` `width: u16_be`
   - `[6..8]` `height: u16_be`
   - `[8..]` PNG image bytes
8. **`0x08` `Ping` / `0x09` `Pong`**: Transport latency & keepalive echo frames (`OpenMeldServer` replies on dedicated `MAX_PRIORITY` `realtimeOutExecutor`).
9. **`0x0A` `CallAudioPcm`** (`9-byte` Big-Endian `CallAudioFrameHeader` + `16,000 Hz` Mono `PCM16LE`, `640 B` / `20 ms`):
   - `[0]` `direction: u8` (`0` = Downlink Phone->Host, `1` = Uplink Host->Phone)
   - `[1..9]` `pts_us: i64_be`
   - `[9..]` `16,000 Hz` Mono `PCM16LE` samples

---

## 4. Complete `v0.7.4` `ControlMessage` & FFI Control JSON Specification

`crates/meld-protocol/src/lib.rs` defines the typed `ControlMessage` enum (`#[serde(tag = "type", rename_all = "snake_case")]`), and `crates/meld-ffi/src/lib.rs` (`meld_post_control_json` / `SessionEvent::RawControlJson`) additionally forwards any valid JSON object carrying `"type"` losslessly in both directions while synthesizing local FFI lifecycle notifications (`adb_devices_changed`, `session_disconnected`).

### A. FFI-Synthesized Hotplug & Session Lifecycle Events

1. **`adb_devices_changed` (`serial_utf8 == ""`!)**:
   - Synthesized automatically by `meld-ffi` (`meld_engine_create` spawns an event-driven `AdbBridge::track_devices()` task over ADB smart-socket `127.0.0.1:5037` `host:track-devices-l` with **zero periodic polling**).
   - Delivered to `OnControlJsonCallback` with **`serial_utf8` pointing to an empty C string `""`** whenever the `(serial, state, model, transport_type)` snapshot changes (USB plug/unplug, WADB connect/disconnect, or `unauthorized -> device` transition):
     ```json
     {
       "type": "adb_devices_changed",
       "devices": [
         {
           "serial": "R9TX405TZDP",
           "state": "device",
           "model": "SM X210",
           "product": "gta9pwifi",
           "transport_type": "usb"
         }
       ]
     }
     ```
   - **Client Trap to Avoid**: Never ignore `OnControlJsonCallback` when `serial_utf8` is `""`! Check `type == "adb_devices_changed"` before scoping events by `serial`.
2. **`session_disconnected`**:
   - Synthesized by `meld-ffi` (`serial_utf8 == "<serial>"`) when a device transport socket drops, after evicting that specific `MeldSession` (without evicting any newer reconnected session):
     ```json
     { "type": "session_disconnected", "serial": "R9TX405TZDP", "reason": "early eof" }
     ```

### B. Handshake & Zero-Polling Device Telemetry (`v0.7.4`)

1. **`desktop_hello`** (Host -> Android):
   `{"type":"desktop_hello","client_name":"OpenMeld","platform":"macos","protocol_version":1,"auth_token":null}`
2. **`device_hello`** (Android -> Host, built 100% in-process in `< 3 ms` with zero shell forks):
   ```json
   {
     "type": "device_hello",
     "serial": "R9TX405TZDP",
     "manufacturer": "samsung",
     "model": "SM-X210",
     "android_release": "14",
     "sdk_int": 34,
     "rom_flavor": "OneUI 60101",
     "physical_width": 1920,
     "physical_height": 1200,
     "physical_dpi": 240,
     "supports_multi_display": true,
     "supports_telephony": false,
     "bluetooth_mac": null,
     "phone_density_dpi": 240,
     "corner_radius_px": 32,
     "supports_pstn_call_audio": true,
     "battery_level": 86,
     "battery_charging": true,
     "screen_on": false,
     "keyguard_locked": true
   }
   ```
   - `battery_level: Option<i32>` (`0..100`, or `-1` / omitted if unavailable), `battery_charging: Option<bool>`, `screen_on: Option<bool>`, and `keyguard_locked: Option<bool>` seed the desktop's 3-pill telemetry strip immediately on connect.
3. **`device_telemetry_changed`** (Android -> Host, zero-polling push):
   ```json
   {
     "type": "device_telemetry_changed",
     "battery_level": 86,
     "battery_charging": true,
     "screen_on": false,
     "keyguard_locked": true
   }
   ```
   - **Cross-ROM Zero-Polling Architecture**: `MeldBridgeService` registers event-driven `BroadcastReceiver` listeners (`ACTION_BATTERY_CHANGED`, `ACTION_SCREEN_ON`, `ACTION_SCREEN_OFF`, `ACTION_USER_PRESENT`) plus `DisplayManager.DisplayListener` (`Display.DEFAULT_DISPLAY`) and pushes `helper_telemetry_event` over `127.0.0.1:27186` to `OpenMeldServer`, which reconciles `BatteryManager`, `Display.getState() == STATE_ON && !DisplayPowerController.isPhysicalDisplayPoweredOff()`, and `DisplaySessionManager.isDeviceKeyguardLocked()` in `< 0.1 ms` in-process and broadcasts `device_telemetry_changed` strictly on state transitions (`0%` idle CPU).
4. **Homepage Quick Physical Screen & Lock Controls** (Host -> Android, realtime priority):
   - **`set_physical_screen_awake`**: `{"type":"set_physical_screen_awake","awake":true|false}`
     - `awake: true`: restores `DisplayPowerController.setPhysicalDisplayPower(true)` and wakes `Display 0` once (`wakePhysicalDisplayZeroOnce()`) **without** holding a persistent `WakeLock` unless `Display 0` mirror is open.
     - `awake: false`: if `Display 0` mirror is currently open (`hasActiveStream(0)`), applies OLED privacy blackout (`DisplayPowerController.setPhysicalDisplayPower(false)`) so desktop mirroring continues; otherwise puts physical `Display 0` to sleep (`sleepPhysicalDisplayZero`) while keeping all `OWN_DISPLAY_GROUP` Fusion VirtualDisplays `100%` awake!
   - **`unlock_main_display`**: `{"type":"unlock_main_display"}`
     - Restores physical OLED power (`power_on: true`), wakes `Display 0`, dismisses Keyguard in-process + `wm dismiss-keyguard` / `KEYCODE_MENU (82)` (instantly unlocking non-secure or Smart-Lock devices and revealing the PIN/password bouncer on secure devices), and schedules `+220ms` / `+650ms` telemetry + keyguard follow-ups.
   - **`lock_main_display`**: `{"type":"lock_main_display"}` (raw control JSON routed on `displayControlExecutor`)
     - Releases only `Display 0`'s keep-awake lock, invokes `IWindowManager.lockNow(null)` + `KEYCODE_SLEEP (223)` on `Display 0`, and keeps all active Fusion VirtualDisplays (`display_id > 0`) awake and unlocked.

### C. Multi-Window Display Lifecycle, `2400px` Invariant DPI & `close_mode` (`v0.6.2`–`v0.7.4`)

1. **Main Phone Screen Mirror (`display_id == 0`)**:
   - **`open_main_display`**: `{"type":"open_main_display","max_size":1600,"bitrate_bps":10000000,"max_fps":60}`
   - **`rotate_main_display`**: `{"type":"rotate_main_display"}`
   - **`set_display_power` / `display_power_changed`**:
     - Host -> Android: `{"type":"set_display_power","display_id":0,"power_on":false}` (`power_on: true` = `☀️` physical screen lit `POWER_MODE_NORMAL`; `power_on: false` = `🌙` physical OLED blackout `POWER_MODE_OFF` via `DisplayPowerController` while `Display 0` H.264 stream & touch injection continue uninterrupted).
     - Android -> Host: `{"type":"display_power_changed","display_id":0,"power_on":false}`
     - **Mandatory Safety Rule**: Whenever the desktop closes the `PhoneScreen` mirror window while `power_on == false`, the client **MUST** send `{"type":"set_display_power","display_id":0,"power_on":true}` before `close_display` (`DisplaySessionManager` and `DisplayPowerController` also auto-restore on `closeDisplay(0)`, disconnect, and server startup PID crash recovery).
2. **Fusion Independent App VirtualDisplays (`display_id > 0`)**:
   - **`open_meld_app_display`**:
     ```json
     {
       "type": "open_meld_app_display",
       "package_name": "com.tencent.mm",
       "activity": null,
       "width": 960,
       "height": 1280,
       "dpi": 192,
       "bitrate_bps": 8000000,
       "pins_density": false,
       "user_id": 10
     }
     ```
     - **Even-2 & `2400px` Cap**: Both `SCALED_MAX_CAP` (`pins_density: false`) and `PINNED_COMPAT_MAX_CAP` (`pins_density: true`) are **`2400`** (`min = 240`, `alignEven2(px) = max(240, px) & ~1`; **never** align to 8!).
     - **`user_id`**: `0` = Personal profile; `> 0` (e.g. `10`, `999`) = Work Profile / Dual App (`壶中界` / `Island` / `Shelter`). Automatically unpauses Work Profile Quiet Mode and enables per-profile collaborative IME.
   - **`resize_virtual_display`** (latest-wins coalesced on `OpenMeldServer`):
     `{"type":"resize_virtual_display","display_id":194,"width":1080,"height":1440,"dpi":192,"pins_density":false}`
     - Keep `dpi` invariant (`lockedFusionSessionDpi`) during width/height resizes so Android never triggers `CONFIG_DENSITY (0x1000)` Activity relaunches.
   - **`close_display` & the Three `close_mode` Semantics (`v0.7.1`–`v0.7.4`)**:
     ```json
     { "type": "close_display", "display_id": 194, "close_mode": "remove_task" }
     ```
     - **`"remove_task"`** (default when `close_mode` is omitted/`""` or user clicks the window close button / `Cmd+W`):
       Fusion VirtualDisplays are created with `FUSION_BASE_FLAGS = 0xFFCB` (which includes `VIRTUAL_DISPLAY_FLAG_DESTROY_CONTENT_ON_REMOVAL = 1 << 8`) and `IWindowManager.setDisplayRemoveContentMode(displayId, REMOVE_MODE_DESTROY_CONTENT = 2)`. On `"remove_task"`, `DisplaySessionManager` clears forwarded insets, calls `IActivityTaskManager.removeTask(taskId)` in-process, and releases the VirtualDisplay so pausing activities are destroyed **in place** on `displayId` and **never** reparent onto, clutter, or wake physical OLED `Display 0`.
     - **`"minimize"`** (selected from `⋯` menu *"关闭窗口并最小化程序（保留后台现场）"*):
       Temporarily switches `displayId` to `REMOVE_MODE_MOVE_CONTENT_TO_PRIMARY (1)`, reorders the app task to the bottom of the task stack via `WindowContainerTransaction.reorder(token, false)` before and after moving it to `Display 0` (restoring `Display 0`'s prior top task or Home quietly if `Display 0` was interactive, and **never** waking `Display 0` if it was off). When the user later sends `open_meld_app_display` for the same `(package_name, user_id)`, `DisplaySessionManager` automatically locates that live background `taskId` and migrates it back onto the new VirtualDisplay (`moveTaskToDisplayIfExists` + `moveTaskToFrontInProcess`) with its exact UI state intact!
     - **`"keep_handoff"`** (automatic when closing a Fusion window currently handed off to physical `Display 0`):
       Uses `REMOVE_MODE_MOVE_CONTENT_TO_PRIMARY (1)` without removing or reordering the task so the user can continue using the app on the phone screen seamlessly.
3. **Display Status, Flow Control & Styling Events**:
   - **`display_opened`**: `{"type":"display_opened","display_id":194,"package_name":"com.tencent.mm","width":960,"height":1280,"dpi":192,"is_virtual":true,"user_id":10}`
   - **`display_open_failed`**: `{"type":"display_open_failed","package_name":"...","user_id":10,"is_virtual":true,"error":"..."}`
   - **`display_closed`**: `{"type":"display_closed","display_id":194}`
   - **`display_task_changed`**: `{"type":"display_task_changed","display_id":194,"state":"app"|"home"|"empty","package_name":"...","task_id":42,"user_id":10}`
   - **`foreground_app_changed`**: `{"type":"foreground_app_changed","display_id":0,"package_name":"...","label":"...","user_id":0}`
   - **`frame_ack`** (`3 MiB` congestion window, demand-only `35–45 ms` coalesced timer, `0` wakeups/sec on static screens): `{"type":"frame_ack","display_id":194,"cumulative_bytes":1048576}`
   - **`request_sync_frame`**: `{"type":"request_sync_frame","display_id":194}`
   - **`set_forwarded_insets`**: `{"type":"set_forwarded_insets","display_id":194,"top_px":0}` (`24 × 250ms` automatic attachment retry)
   - **`set_display_night_mode`**: `{"type":"set_display_night_mode","display_id":194,"dark_mode":true}`
   - **`compatibility_issue`**: `{"type":"compatibility_issue","code":1|2,"message":"..."}` (`1` = Xiaomi MIUI/HyperOS `"USB 调试（安全设置）"` blocked input injection; `2` = OPPO/OnePlus/realme ColorOS `"禁止权限监控"` blocked `WRITE_SECURE_SETTINGS`)
   - **`open_url_on_host` / `open_url_result`**: `{"type":"open_url_on_host","request_id":7,"url":"https://..."}` -> `{"type":"open_url_result","request_id":7,"opened":true}`

### D. Lockscreen Keyguard PIN Unlock & `FLAG_SECURE` Physical Screen Handoff (`v0.6.3`)

1. **`keyguard_state_changed`** (Android -> Host, raw control JSON on `display_id == 0`):
   ```json
   { "type": "keyguard_state_changed", "display_id": 0, "locked": true, "bouncer_secure": true }
   ```
   - `bouncer_secure` is probed via a streaming `wmBinder.dump("windows")` parser **only** while `Display 0` is mirrored and `locked == true` (`0%` overhead during unlocked or Fusion-only usage), detecting `NotificationShade` / `Keyguard` / `Bouncer` windows carrying `FLAG_SECURE (0x2000)` or `userActivityTimeout=10000` (e.g. Samsung One UI PIN pad).
   - While `locked == true` on `display_id == 0`, the desktop bypasses CJK IME so `0..9` (`KEYCODE_0..9` = `7..16`) and `Return` (`KEYCODE_ENTER` = `66`) inject raw hardware key taps directly into the lockscreen bouncer, and presents a non-blocking prompt when `bouncer_secure == true`.
2. **`secure_window_changed` & Physical Display Handoff / Reclaim**:
   - **`secure_window_changed`** (Android -> Host): `{"type":"secure_window_changed","display_id":194,"is_secure":true}`
   - **`handoff_to_physical_display`** (Host -> Android): `{"type":"handoff_to_physical_display","display_id":194}` — migrates the Fusion VirtualDisplay's task onto physical `Display 0` (waking the phone screen and suppressing `"empty"`/`"home"` relaunch veils) so the user can complete `FLAG_SECURE` banking/payment/biometric steps on the phone.
   - **`reclaim_from_physical_display`** (Host -> Android): `{"type":"reclaim_from_physical_display","display_id":194}` — migrates the task from `Display 0` back onto `display_id` in `WINDOWING_MODE_FULLSCREEN`, restores forwarded insets, and emits an IDR sync frame.
   - **`physical_handoff_state_changed`** (Android -> Host): `{"type":"physical_handoff_state_changed","display_id":194,"active":true|false}`

### E. Remaining `ControlMessage` Domains (`crates/meld-protocol/src/lib.rs`)

| Domain | Wire `"type"` & Payload Fields |
| :--- | :--- |
| **Audio Forwarding & Headphone Yield** | `set_audio_enabled { enabled }`, `audio_route_changed { external_headphones, forwarding_paused }`, `set_audio_headphone_exception { enabled }` |
| **Cursor-Following IME & Editor** | `ime_caret_updated { display_id, active, caret_x, caret_y, caret_height, dark_appearance, editor_left, editor_top, editor_right, editor_bottom }`, `ime_set_composing { display_id, text }`, `ime_commit_text { display_id, text }`, `ime_key_action { display_id, editor_action }`, `ime_editor_command { display_id, command: 1..10 }`, `set_ime_bridge_enabled { enabled }`, `input_test_echo { text }` |
| **Universal Clipboard** | `clipboard_update { mime, text?, image_png_b64?, sha256, paste_now, target_display_id }` |
| **Notifications & Media** | `notification_posted { key, package_name, app_name, title, body, otp_code?, can_reply, actions, timestamp_ms, category, icon_png_b64?, media_playing, media_artist?, user_id }`, `notification_removed { key }`, `notification_dismiss { key }`, `notification_snooze { key, duration_ms }`, `notification_reply { key, reply_text }`, `notification_trigger_action { key, action_index }`, `media_control_command { action }` |
| **Calls & 16 kHz Voice** | `call_state_changed { state: "idle"\|"ringing"\|"dialing"\|"active"\|"holding"\|"ended", phone_number, contact_name?, is_muted, is_speaker, audio_route, is_audio_on_host, is_audio_supported, holding }`, `call_command { action: "answer"\|"decline"\|"hangup"\|"dial"\|"open_dialer"\|"send_dtmf"\|"set_mute"\|"set_speaker"\|"route_to_bluetooth"\|"route_to_phone", argument? }`, `set_call_audio_on_host { enabled }` |
| **Apps & Package Actions** | `list_apps_request { include_icons }`, `list_apps_response { apps: [{ package_name, label, launch_activity, version_name, is_system, is_game, icon_png_b64?, user_id, is_work_profile, profile_name }] }`, `launch_app { package_name, in_meld_window, display_id, width, height, dpi, user_id }`, plus raw `uninstall_app { package_name, user_id, display_id? }` & `app_info { package_name, user_id, display_id?, manager_package? }` |
| **Streaming VFS & Storage Analyzer** | `fs_list_dir_request { req_id, path }` / `fs_list_dir_response { req_id, path, entries: [{ name, path, is_dir, size, modified_ms }], error? }`, `fs_read_range_request { req_id, path, offset, length }`, `fs_write_begin { req_id, path, truncate }` / `fs_write_ack { req_id, bytes_written, error? }`, `fs_mutate_request { req_id, op: "mkdir"\|"delete"\|"rename", path, target_path? }` / `fs_mutate_response { req_id, ok, error? }`, `fs_thumbnail_request { req_id, path, max_dim }` / `fs_thumbnail_response { req_id, jpeg_b64? }`, `storage_analyze_request { req_id, root_path }` / `storage_analyze_response { req_id, total_bytes, free_bytes, categories, largest_files, app_stats }` |
| **Drag & Drop Bridge** | `drag_drop_received_on_android { display_id, remote_path, mime, x, y, user_id? }`, `drag_out_offer_from_android { transfer_id, paths, total_bytes }`, plus raw `drag_out_drop_at_catcher { display_id }` |
| **Webcam & Desktop Widgets** | `camera_control { enable, front_facing, width, height, fps }`, `list_widgets_request`, `list_widgets_response { providers: [{ provider, label, min_width_dp, min_height_dp }] }`, `bind_widget { provider, width_dp, height_dp, user_id? }`, `unbind_widget { widget_id, user_id? }`, `widget_tap { widget_id, x, y, user_id? }` |
| **Android Use (MCP AI)** | `mcp_observe_request { req_id, include_screenshot, display_id? }`, `mcp_observe_response { req_id, display_id, display_width, display_height, foreground_package, elements, flashed_toasts, app_notifications, screenshot_png_b64? }`, `mcp_activity_step { id, step_id, task_id, task_name, command, tool, kind, state, summary, package_name, display_id, ref?, bounds?, bounds_left?, bounds_top?, bounds_right?, bounds_bottom?, x?, y?, end_x?, end_y?, timestamp_ms, paused }`, `set_mcp_paused { paused }` (alias `mcp_set_paused`) |

---

## 5. ADB Transport Bootstrap, `app_process` Typeface Safety, Work Profile Self-Healing & WADB Handshake Rules

All ADB operations execute natively inside `crates/meld-transport` over TCP smart-sockets (`127.0.0.1:5037`, `TCP_NODELAY`) with zero temp-file extraction:

### A. Automatic On-Connect Helper APK Streaming Install & Work Profile Self-Healing (`v0.7.1`–`v0.7.4`)
1. **Single-Round-Trip 4-Flag Warm Probe (`< 50 ms`, `10s` High-RTT Overlay Safe)**:
   `AdbBridge::ensure_device_server_ready` runs one `shell,v2,raw:` probe (with a `10s` timeout—and `8s` on `post_apk_cmd`—so high-RTT mesh/VPN overlay Wireless ADB links such as `Bettbox` / EasyTier / Tailscale never time out prematurely) returning `DEX_OK SOCK_OK APK_OK PROFILE_APK_OK`:
   - `DEX_OK`: `/data/local/tmp/openmeld-server.dex` exists and its `.sha256` matches the local `openmeld-server.dex`.
   - `SOCK_OK`: `@openmeld` abstract Unix domain socket is bound in `/proc/net/unix`.
   - `APK_OK`: `/data/local/tmp/openmeld-helper.apk.sha256` matches, `dumpsys package org.openmeld.helper` reports `versionName=0.7.4`, and `pm path --user 0 org.openmeld.helper` succeeds.
   - `PROFILE_APK_OK`: every secondary Android user (`uid > 0` in `pm list users` — e.g. `壶中界`, `Island`, `Shelter`, Enterprise Work Profiles) also has `org.openmeld.helper` installed (`pm path --user <uid>`).
2. **Zero-Temp-File Streaming APK Install & Work Profile Provisioning**:
   - When `APK_OK == 0`, `meld-transport` streams `openmeld-helper.apk` (`versionCode=18`, `versionName=0.7.4`) directly over `exec:cmd package install -r -t -g -S <length>` (automatically handling signing-key rotation via `pm uninstall org.openmeld.helper` + retry if needed) and starts `org.openmeld.helper/.MeldBridgeService`.
   - When `PROFILE_APK_OK == 0` (or after updating `User 0`), `meld-transport` executes `WORK_PROFILE_HELPER_PROVISION_SHELL_CMD` (`cmd package install-existing --user <uid> org.openmeld.helper` / `pm install-existing --user <uid>`). For any ROM that blocks `install-existing` (`MISSING_UID:<uid>`), `meld-transport` automatically falls back to direct streaming APK installation (`exec:cmd package install -r -t -g --user <uid> -S <length>`).
   - Inside `OpenMeldServer`, `ShellAttributionContext.ensureHelperProvisionedAcrossProfiles()` auto-grants runtime permissions, `MANAGE_EXTERNAL_STORAGE` / `SYSTEM_ALERT_WINDOW` AppOps, and `appwidget grantbind` for each `userId >= 0`, kicks `--user <uid> .MeldBridgeService`, and enables `MeldInputMethodService` per Work Profile without mutating `User 0`'s IME lease.

### B. LineageOS / Android 15 `userdebug` `app_process` `libhwui.so` `gDefaultTypeface` Invariant & Zero-Subprocess Smart-Socket `shell:` Fallback (`v0.7.4`)
1. **Why Standalone `app_process` Must Explicitly Initialize `Typeface` (`OpenMeldServer.ensureSystemTypefaceInitialized()`)**:
   - Normal Android apps fork from Zygote, where `ZygoteInit.preload()` initializes `android.graphics.Typeface` and populates `libhwui.so`'s global C++ `gDefaultTypeface`.
   - `OpenMeldServer` runs inside standalone CLI `app_process` (`UID 2000`), where `Typeface.<clinit>` has **never** run (`gDefaultTypeface == nullptr`). On Android 14/15 (`API 34/35`), AOSP `LauncherActivityInfo.getLabel()` calls `LauncherActivityInfo.isVisible()` -> `new Paint().hasGlyph(...)` (`new Paint()` passes `src == nullptr` into JNI without loading `Typeface.class`). On LineageOS / AOSP `userdebug` builds (e.g. LineageOS 22.2 Android 15), `libhwui.so` (`MinikinUtils::doLayout`) enforces `LOG_ALWAYS_FATAL_IF(src == nullptr && gDefaultTypeface == nullptr)`, terminating `app_process` immediately with an uncatchable native `SIGABRT` (manifesting on the desktop as a repeating 2-second `I/O error: early eof` disconnect loop).
   - **Mandatory Server Bootstrap & Label Resolution Invariant**:
     - `OpenMeldServer.ensureSystemTypefaceInitialized()` executes idempotently at the very start of `OpenMeldServer.main(String[] args)` (immediately after `Looper.prepareMainLooper()`, **before** `ShellAttributionContext.acquire()` or `new OpenMeldServer(...)`) and at the entry of `FileAndPackageEngine` / `collectAndCacheLaunchableApps()`: it reflectively invokes `Typeface.loadPreinstalledSystemFontMap()`, touches `Typeface.DEFAULT` and `Typeface.SANS_SERIF`, and verifies `Typeface.sDefaultTypeface` (falling back to reflective `loadSystemFonts()` / `initSystemDefaultTypefaces()` / `Typeface.createFromFile("/system/fonts/Roboto-Regular.ttf")` + `Typeface.setDefault(...)`), guaranteeing `libhwui.so` `gDefaultTypeface != nullptr` across all server threads.
     - `FileAndPackageEngine` resolves app labels via `lai.getActivityInfo().loadLabel(pm)` -> `ai.loadLabel(pm)` first (falling back to `lai.getLabel()` only if empty), bypassing per-package `Paint.hasGlyph()` JNI text-layout work during catalog prewarm.
2. **Pure Smart-Socket `shell:` Fallback (`AdbBridge::smart_shell_v1`) for Third-Party ADB (`QtScrcpy`) Coexistence**:
   - Whenever `smart_shell_v2` (`shell,v2,raw:`) fails on an older `adbd` or custom transport in `enforce_minimum_safe_volume` or `ensure_device_server_ready`, `AdbBridge` attempts **`AdbBridge::smart_shell_v1`** (`smart_open_transport(serial, "shell:<command>")` directly over TCP `127.0.0.1:5037`) **before** ever falling back to a CLI `adb` subprocess (`self.run_adb(...)`).
   - Keeping shell fallbacks 100% on the `127.0.0.1:5037` smart-socket ensures OpenMeld never spawns a mismatched CLI `adb` binary that would trigger `adb server version doesn't match this client; killing...` while coexisting with `QtScrcpy` or other third-party ADB tools.

### C. WADB Zombie `offline` Transport Purge & `CNXN / RSA AUTH` (`6s` / `22s`) Handshake (`v0.6.4`)
Wireless ADB (`IP:Port`) connections frequently leave half-closed `"offline"` or `"unauthorized"` entries inside `adb server`, causing naive `adb connect` calls to return `"already connected to ..."` while subsequent transport opens fail immediately. `AdbBridge::connect_wireless` enforces a 3-stage state machine:
1. **Pre-Connect Stale Purge**: Queries `host:devices-l`; if `host:port` is present in any non-`"device"` state (`offline`, `unauthorized`, etc.), issues `host:disconnect:<host:port>` + `100 ms` settle **before** `host:connect:<host:port>`.
2. **False `"already connected"` Recovery**: If `adb server` replies `"already connected"` while `host:devices-l` still does not show `"device"`, forces `host:disconnect:<host:port>` + `120 ms` settle + fresh `host:connect:<host:port>`.
3. **`CNXN` + RSA `AUTH` Readiness Gate (`6s` / `22s`)**: Polls `host:devices-l` every `150 ms` until the transport reaches `"device"`:
   - Waits up to **`6 seconds`** for `offline -> device` handshake completion (performing one automatic `+2.2 s` disconnect/reconnect retry if stuck in `offline`).
   - Automatically extends the deadline to **`22 seconds`** as soon as `"unauthorized"` is observed, giving the user time to check *"Always allow from this computer"* and tap *"Allow"* on the phone screen during a single click.

### D. Mandatory Zero-Disk-Write, Zero-Idle-CPU & Silent Audio Safety Budget (`v0.6.0`–`v0.7.4`)
1. **`0.0000%` Steady-State Idle CPU**: Zero periodic polling timers for ADB device discovery (`host:track-devices-l`), Android telemetry (`device_telemetry_changed`), video flow control (demand-only `frame_ack`), or launch watchdogs; stop animations when hidden; release audio output after `2.0 s` of silence.
2. **`0` Unnecessary Disk Writes**:
   - `OpenMeldServer` launches with `>/dev/null 2>&1` (deleting legacy `/data/local/tmp/openmeld-server.log` and `app_icons_96_v1.dat`).
   - Desktop clients decode `icon_png_b64` strictly into RAM bitmaps (never writing per-app PNG caches to disk) and hold clipboard images in RAM until an explicit file drag-out occurs.
   - Preferences flush only after content dirty-check + `600 ms` debounce, and `MeldPreferences.DeviceHistory` enforces a **5-minute (`300,000 ms`) top-entry churn guard** (skipping dirty-mark/disk writes when `(Serial, Model, TransportType)` is already at index `0` within 5 minutes); FileProvider / Cloud Files skip metadata updates when `(size, modified_ms)` match.
3. **Silent Mandatory Audio Safety (`meld_enforce_safe_min_volume`)**:
   - Before enabling media audio or 16 kHz call voice, clamp Android `STREAM_MUSIC (3)` and `STREAM_VOICE_CALL (0)` to `1/15` via `meld_enforce_safe_min_volume` (which executes `cmd audio set-stream-volume <stream> 1 0` with `flags = 0` so **zero** `FLAG_SHOW_UI` volume popup appears on `Display 0`) and initialize host audio gain to `0.02` (`2%`).
