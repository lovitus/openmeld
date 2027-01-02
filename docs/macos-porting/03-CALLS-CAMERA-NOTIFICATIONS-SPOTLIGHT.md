# macOS Module 3: Phone Calls, CoreMediaIO Webcam, Work-Profile Notifications, Spotlight & Widgets (`v0.7.3`)

Reference Windows counterparts:
- [`windows/OpenMeld.Desktop/Windows/CallOverlayWindow.cs`](../../windows/OpenMeld.Desktop/Windows/CallOverlayWindow.cs), [`Windows/IncomingCallBannerWindow.cs`](../../windows/OpenMeld.Desktop/Windows/IncomingCallBannerWindow.cs), [`Services/DirectPhoneCallService.cs`](../../windows/OpenMeld.Desktop/Services/DirectPhoneCallService.cs) & [`OpenMeld.Native.Shell/src/wasapi_audio.cpp`](../../windows/OpenMeld.Native.Shell/src/wasapi_audio.cpp)
- [`windows/OpenMeld.Desktop/Services/ContinuityHelpers.cs`](../../windows/OpenMeld.Desktop/Services/ContinuityHelpers.cs) (`WorkProfileAppIdentity`, OTP extraction, Spotlight/Start Menu shortcut args)
- [`windows/OpenMeld.Desktop/Windows/DesktopWidgetWindow.cs`](../../windows/OpenMeld.Desktop/Windows/DesktopWidgetWindow.cs) & [`android/helper/src/org/openmeld/helper/HelperWire.java`](../../android/helper/src/org/openmeld/helper/HelperWire.java)

---

## 1. Desktop Phone Calls & Zero-Bluetooth 16 kHz Direct Call Voice (`FrameType 0x0A`)

1. **Call Signaling (`call_state_changed`, `call_command`, & `set_call_audio_on_host`)**:
   - On `{"type":"call_state_changed","state":"ringing"|"dialing"|"active"|"holding"|"ended","phone_number":"...","contact_name":...,"is_muted":...,"is_speaker":...,"audio_route":"...","is_audio_on_host":...,"is_audio_supported":...,"holding":...}`, present a centered top-screen Dynamic Island `NSPanel` (`.nonactivatingPanel`, `.floating`, `#171717` capsule), scoping call control commands to the `serial` that emitted `call_state_changed`.
   - Wire actions via `meld_post_control_json`:
     - **Answer on Mac**: `{"type":"set_call_audio_on_host","enabled":true}` + `{"type":"call_command","action":"answer"}`
     - **Decline / Hang Up**: `{"type":"call_command","action":"decline"}` (when ringing) or `{"type":"call_command","action":"hangup"}`
     - **Dial / DTMF**: `{"type":"call_command","action":"dial","argument":"+86138..."}` / `{"type":"call_command","action":"send_dtmf","argument":"1"}`
     - **Switch Audio Mac <-> Phone**: `{"type":"set_call_audio_on_host","enabled":true|false}` (falling back to optional Bluetooth HFP `route_to_bluetooth` / `route_to_phone` only when `device_hello.supports_pstn_call_audio == false`).
2. **Zero-Bluetooth Two-Way 16 kHz PCM16 Call Voice, Silent Volume Safety & `.m4a` Call Recording**:
   - Android UID 2000 `PstnCallEngine` extracts cellular downlink and injects Mac mic uplink directly over USB/Wi-Fi without Bluetooth pairing.
   - **Mandatory Silent Audio Safety (`v0.7.1`+)**: Before activating host call audio, invoke `meld_enforce_safe_min_volume(engine, serial)` asynchronously (which runs `cmd audio set-stream-volume 3 1 0` and `cmd audio set-stream-volume 0 1 0` with `flags = 0`, silently clamping both music and voice-call streams to `1/15` **without** showing Android's volume popup on `Display 0`) and initialize Mac playback gain to **`0.02` (`2%`)**.
   - **Downlink (`frame_type == 0x0A`, `bytes[0] == 0`, 9-byte header)**: Strip `[direction: u8][pts_us: i64_be]` (`bytes[0..<9]`) and enqueue `bytes[9...]` (`16,000 Hz` Mono `Int16` LE PCM) into `AVAudioPlayerNode` / `kAudioUnitSubType_VoiceProcessingIO` with 64-sample linear crossfade drift trimming (`targetDepth = 960` samples / `60 ms`).
   - **Uplink (`meld_send_call_audio_uplink`)**: Capture `16,000 Hz` Mono `Int16` LE mic frames (`640 B` / `20 ms`, zero-filled when muted) and call `meld_send_call_audio_uplink(engine, serial, ptr, 640)`. Stop mic & speaker units immediately when the call ends (`0%` idle CPU).
   - **Call Recording**: Strictly on explicit user click, mix 16 kHz downlink + uplink and write 96 kbps AAC `.m4a` via `AVAssetWriter` (`~/Documents/OpenMeld/CallRecordings/Call_<number>_<timestamp>.m4a`).

---

## 2. Android Camera as a Mac Webcam (`CoreMediaIO` `CMIOExtension`)

1. **System Extension Activation**:
   - Submit `OSSystemExtensionRequest.activationRequest(forExtensionWithIdentifier: "org.openmeld.macos.cameraextension", queue: .main)` from Settings.
2. **Demand-Only Camera Lifecycle (Zero Idle Battery Drain)**:
   - When Zoom/FaceTime/Meet triggers `CMIOExtensionStreamSource.startStream()`, notify `OpenMeld.app` over App Group IPC to send `{"type":"camera_control","enable":true,"front_facing":false,"width":1280,"height":720,"fps":30}` to `selectedSerial` and show a Menu Bar lens switcher (`Front / Back`).
   - When the last client calls `stopStream()`, immediately send `{"type":"camera_control","enable":false,"front_facing":false,"width":1280,"height":720,"fps":30}` so Android closes `Camera2` and extinguishes the green privacy indicator dot.
3. **Exact `0x06` `MELD_FRAME_CAMERA_H264` Binary Header (`13 Bytes` — Verify Offset!)**:
   - `HelperWire.sendCameraH264` prepends a **13-byte Big-Endian header** (NOT 17 bytes!):
     - `bytes[0]`: `UInt8` `frontFacing` (`0` = rear, `1` = front)
     - `bytes[1..<3]`: `UInt16` `width` (big-endian)
     - `bytes[3..<5]`: `UInt16` `height` (big-endian)
     - `bytes[5..<13]`: `Int64` `ptsUs` (big-endian)
     - `bytes[13...]`: Annex-B H.264 NAL units (`00 00 00 01 ...`)
   - Decode `bytes[13...]` via low-latency `VTDecompressionSession` (with SPS VUI `max_num_reorder_frames = 0`) into `CVPixelBuffer` -> `CMSampleBuffer` -> `cmioStream.send(...)`.

---

## 3. Work-Profile-Aware Notifications & Media Control (`UNUserNotificationCenter`)

1. Register category `"OPENMELD_MSG"` with `UNTextInputNotificationAction` (`"REPLY_ACTION"`) and `UNNotificationAction` (`"COPY_OTP_ACTION"`).
2. **`notification_posted` Carries `user_id: Int32` (`0` = Personal, `> 0` = Work Profile / `壶中界` / `Island` / `Shelter`)**:
   - Media notifications (`category == "media"` or `media_artist != nil` or `media_playing == true`) drive the interactive `MediaCardView` (`{"type":"media_control_command","action":"previous"|"play_pause"|"next"}`), pausing waveform animations whenever `!media_playing` or the panel is hidden (`0%` idle CPU).
   - Standard notifications store `["serial": serial, "key": key, "package_name": pkg, "user_id": userId, "otp_code": otp]` in `UNMutableNotificationContent.userInfo`, badging Work Profile titles (`"\(appName) (\(resolvedProfileName))"`) when `userId > 0`.
   - Inline reply, action buttons, dismiss, and snooze (`15m / 1h / 3h`) route through `PrivilegedNotificationEngine` (with `user_id` fallback to the matching profile's `MeldBridgeService`):
     - `{"type":"notification_reply","key":key,"reply_text":text,"user_id":userId}`
     - `{"type":"notification_trigger_action","key":key,"action_index":idx,"user_id":userId}`
     - `{"type":"notification_dismiss","key":key,"user_id":userId}`
     - `{"type":"notification_snooze","key":key,"duration_ms":ms,"user_id":userId}`
   - Clicking a notification banner or *"融合窗打开"* opens `(package_name, user_id)` on `serial` in its dedicated Fusion window (`open_meld_app_display` with `user_id: userId`).

---

## 4. Work-Profile-Aware Spotlight / Raycast App Launchers & Desktop Widgets (`v0.6.0`–`v0.7.3`)

1. **On-Demand / Dirty-Checked Spotlight Launchers (`openmeld://launch`)**:
   - Register custom URL scheme `openmeld://launch/<serial>/<package_name>?user=<user_id>` (matching `WorkProfileAppIdentity` in `ContinuityHelpers.cs`, e.g. `CoolApk (壶中界).app` for `user_id = 10` vs `CoolApk.app` for `user_id = 0` so personal and work instances never overwrite each other!).
   - When invoked, auto-select/connect `<serial>` if needed and open `(package_name, user_id)` in a Fusion window (`AutoConnectAndOpenMeldAppAsync` parity).
   - **Zero-Disk-Churn Rule**: Generate `.app` wrapper stubs under `~/Applications/OpenMeld Apps/` **only** when the user explicitly clicks *"Create Desktop / Spotlight Shortcut"* or *"Sync Shortcuts"*, and skip rewriting existing bundles whose `CFBundleShortVersionString` & target URL already match.
2. **Hardware-Accelerated Desktop Pinned Widgets (`FrameType 0x07`)**:
   - Request providers for `selectedSerial` via `{"type":"list_widgets_request"}` (optional `"user_id": userId`) and bind via `{"type":"bind_widget","provider":provider,"width_dp":wDp,"height_dp":hDp,"user_id":userId}` (`OpenMeldServer` automatically runs `cmd appwidget grantbind --package org.openmeld.helper --user <user_id>`).
   - **Exact `0x07` `MELD_FRAME_WIDGET_FRAME` Binary Header (`8 Bytes` — Verify Offset!)**:
     - `HelperWire.sendWidgetPng` prepends an **8-byte Big-Endian header** (NOT 4 bytes!):
       - `bytes[0..<4]`: `Int32` `widgetId` (big-endian)
       - `bytes[4..<6]`: `UInt16` `widthPx` (big-endian)
       - `bytes[6..<8]`: `UInt16` `heightPx` (big-endian)
       - `bytes[8...]`: PNG image bytes (`NSImage(data: Data(bytes[8...]))` in memory, `0` disk writes)
   - Host borderless `NSWindow`s (`level = NSWindow.Level(Int(CGWindowLevelForKey(.desktopIconWindow)) + 1)`, `collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle]` — macOS Mission Control *"Show Desktop"* / `F11` equivalent of Windows `Win+D`-immune desktop widgets), forwarding clicks via `{"type":"widget_tap","widget_id":widgetId,"x":ax,"y":ay,"user_id":userId}` and unbinding on close via `{"type":"unbind_widget","widget_id":widgetId,"user_id":userId}`.
