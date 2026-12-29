# macOS Module 3: Phone Calls, CoreMediaIO Webcam, Notifications, Work-Profile Spotlight & Widgets (`v0.6.1`)

Reference Windows counterparts:
- [`windows/OpenMeld.Desktop/Windows/CallIslandWindow.cs`](../../windows/OpenMeld.Desktop/Windows/CallIslandWindow.cs) & [`OpenMeld.Native.Shell/src/wasapi_audio.cpp`](../../windows/OpenMeld.Native.Shell/src/wasapi_audio.cpp)
- [`windows/OpenMeld.Desktop/Services/ContinuityHelpers.cs`](../../windows/OpenMeld.Desktop/Services/ContinuityHelpers.cs) (`WorkProfileAppIdentity`, OTP extraction, Spotlight/Start Menu shortcut args)

---

## 1. Desktop Phone Calls & Zero-Bluetooth 16 kHz Direct Call Voice (`FrameType 0x0A`)

1. **Call Signaling (`call_state_changed`, `call_command`, & `set_call_audio_on_host`)**:
   - On `{"type":"call_state_changed","state":"ringing"|"dialing"|"active"|"holding"|"ended","is_audio_on_host":...,"is_audio_supported":...}`, present a centered top-screen Dynamic Island `NSPanel` (`.nonactivatingPanel`, `.floating`, `#171717` capsule).
   - Wire actions via `meld_post_control_json`:
     - **Answer on Mac**: `{"type":"set_call_audio_on_host","enabled":true}` + `{"type":"call_command","action":"answer"}`
     - **Decline / Hang Up**: `{"type":"call_command","action":"hangup"}`
     - **Switch Audio Mac <-> Phone**: `{"type":"set_call_audio_on_host","enabled":true|false}` (plus Bluetooth HFP route fallback when `supports_pstn_call_audio == false`).
2. **Zero-Bluetooth Two-Way 16 kHz PCM16 Call Voice & `.m4a` Call Recording**:
   - Android UID 2000 `PstnCallEngine` extracts cellular downlink and injects Mac mic uplink directly over USB/Wi-Fi without Bluetooth pairing.
   - **Downlink (`frame_type == 0x0A`, `bytes[0] == 0`)**: Strip the 9-byte header (`[direction:u8][pts_us:i64_be]`) and enqueue `16,000 Hz` Mono `Int16` LE PCM into `AVAudioPlayerNode` / `kAudioUnitSubType_VoiceProcessingIO` (**initialized at mandatory `0.02` 2% safe volume clamp + `meld_enforce_safe_min_volume`!**) with 64-sample linear crossfade drift trimming (`targetDepth = 960` samples / `60 ms`).
   - **Uplink (`meld_send_call_audio_uplink`)**: Capture `16,000 Hz` Mono `Int16` LE mic frames (`640 B` / `20 ms`, zero-filled when muted) and call `meld_send_call_audio_uplink(engine, serial, ptr, 640)`. Stop audio capture immediately when call ends (`0%` idle CPU).
   - **Call Recording**: On user click only, mix 16 kHz downlink + uplink and write 96 kbps AAC `.m4a` via `AVAssetWriter` (`~/Documents/OpenMeld/CallRecordings/Call_<number>_<timestamp>.m4a`).

---

## 2. Android Camera as a Mac Webcam (`CoreMediaIO` `CMIOExtension`)

1. **System Extension Activation**:
   - Submit `OSSystemExtensionRequest.activationRequest(forExtensionWithIdentifier: "org.openmeld.macos.cameraextension", queue: .main)` from Settings.
2. **Demand-Only Camera Lifecycle (Zero Idle Battery Drain)**:
   - When Zoom/FaceTime/Meet triggers `CMIOExtensionStreamSource.startStream()`, notify `OpenMeld.app` over App Group IPC to send `{"type":"camera_control","enable":true,"front_facing":false,"width":1280,"height":720,"fps":30}` and show a Menu Bar lens switcher (`Front / Back`).
   - When the last client calls `stopStream()`, immediately send `{"type":"camera_control","enable":false,"front_facing":false,"width":0,"height":0,"fps":0}` so Android closes `Camera2` and extinguishes the green privacy dot.
3. **Frame Delivery (`frame_type == 0x06` `MELD_FRAME_CAMERA_H264`)**:
   - Decode via low-latency `VTDecompressionSession` into `CVPixelBuffer` -> `CMSampleBuffer` -> `cmioStream.send(...)`.

---

## 3. Work-Profile-Aware Notifications (`UNUserNotificationCenter`)

1. Register category `"OPENMELD_MSG"` with `UNTextInputNotificationAction` (`"REPLY_ACTION"`) and `UNNotificationAction` (`"COPY_OTP_ACTION"`).
2. `notification_posted` includes **`user_id: Int32`** (`0` = Personal, `> 0` = Work Profile):
   - Store `["key": key, "package_name": pkg, "user_id": userId, "otp_code": otp]` in `UNMutableNotificationContent.userInfo`, prefixing or badging Work Profile app titles (`"\(appName) (工作)"`) when `user_id > 0`.
   - Clicking the notification opens `(package_name, user_id)` in its dedicated Fusion window (`{"type":"open_meld_app_display","package_name":pkg,"user_id":userId,...}`).

---

## 4. Work-Profile-Aware Spotlight / Raycast App Launchers & Desktop Widgets (`v0.6.0+`)

1. **On-Demand / Dirty-Checked Spotlight Launchers (`openmeld://launch`)**:
   - Register custom URL scheme `openmeld://launch/<serial>/<package_name>?user=<user_id>` (matching `WorkProfileAppIdentity.FormatDisplayLabel` in `ContinuityHelpers.cs`, e.g. `CoolApk (壶中界).app` for `user_id = 10` vs `CoolApk.app` for `user_id = 0` so personal and work instances never overwrite each other!).
   - **Zero-Disk-Churn Rule**: Generate `.app` stubs under `~/Applications/OpenMeld Apps/` **only** when the user explicitly clicks *"Create Desktop / Spotlight Shortcut"* (or skip rewriting existing bundles whose `CFBundleShortVersionString` matches), preventing 70+ bundle writes on every device connection.
2. **Desktop Pinned Widgets**:
   - Host borderless `NSWindow`s (`level = .WindowLevel(Int(CGWindowLevelForKey(.desktopIconWindow)) + 1)`, `collectionBehavior = [.canJoinAllSpaces, .stationary]`) rendering `frame_type == 0x07` (`MELD_FRAME_WIDGET_FRAME` PNG bytes in memory) and forwarding clicks via `{"type":"widget_tap","widget_id":id,"x":ax,"y":ay}`.
