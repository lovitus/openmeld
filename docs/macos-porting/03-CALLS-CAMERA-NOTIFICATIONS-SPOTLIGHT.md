# macOS Module 3: Phone Calls, CoreMediaIO Virtual Webcam, Notifications, Spotlight & Widgets

## 1. Desktop Phone Calls & Bluetooth HFP Voice Routing

1. **Call Signaling (`call_state_changed` & `call_command`)**:
   - When `OnControlJsonCallback` delivers `{"type":"call_state_changed","state":"ringing"|"dialing"|"active"|"ended", ...}`, present a floating non-activating `NSPanel` (`.nonactivatingPanel`, `.floating` level) in the top-right corner of the main screen (matching macOS FaceTime call banners).
   - Wire buttons directly to `meld_send_control_json`:
     - **Answer**: `{"type":"call_command","action":"answer"}`
     - **Decline / Hang Up**: `{"type":"call_command","action":"hangup"}`
     - **Dial Number**: `{"type":"call_command","action":"dial","argument":"+86138..."}`
     - **DTMF Keypad**: `{"type":"call_command","action":"send_dtmf","argument":"1"}`
     - **Mute**: `{"type":"call_command","action":"set_mute","argument":"true"}`
     - **Switch Audio Route**: `{"type":"call_command","action":"route_to_bluetooth"}` vs `{"type":"call_command","action":"route_to_phone"}`
2. **Two-Way Call Voice Audio & Call Recording on macOS**:
   - Use `IOBluetoothDevice` (`IOBluetooth.framework`) to verify Bluetooth pairing with the phone and open Hands-Free audio when `route_to_bluetooth` is selected (or prompt user once to pair Bluetooth in System Settings -> Bluetooth).
   - Local Call Recording: Mix input + output audio tap into `AVAudioFile` (`~/Documents/OpenMeld/CallRecordings/Call_<number>_<timestamp>.m4a`).

---

## 2. Android Camera as a Mac Webcam (`CoreMediaIO` `CMIOExtension`)

Allows Zoom, FaceTime, Google Meet, Teams, and OBS on macOS to select **"OpenMeld Android Camera"** as a native system webcam:

1. **System Extension Activation**:
   - From `OpenMeld` Settings, submit `OSSystemExtensionRequest.activationRequest(forExtensionWithIdentifier: "org.openmeld.macos.cameraextension", queue: .main)`.
   - User approves once in **System Settings -> General -> Login Items & Extensions -> Camera Extensions**.
2. **On-Demand Camera Lifecycle (Zero Battery Drain When Idle)**:
   - Implement `CMIOExtensionStreamSource.startStream()` and `stopStream()`:
     - When `authorizedToStartStream(for client:)` is triggered by Zoom/FaceTime, notify `OpenMeld.app` over the App Group Mach/UNIX socket to send:
       `{"type":"camera_control","enable":true,"front_facing":false,"width":1280,"height":720,"fps":30}`.
     - Show a menu-bar camera status item (`NSStatusItem`) while active allowing instant live toggle between **Back Camera** and **Front Camera**!
     - When the last client calls `stopStream()`, immediately send `{"type":"camera_control","enable":false,...}` so the phone closes `Camera2` and turns off its green camera privacy indicator.
3. **Feeding Frames (`frame_type == 0x06` `CameraH264`)**:
   - Decode `CameraH264` NALs via `VTDecompressionSession` into `CVPixelBuffer`, wrap into `CMSampleBuffer`, and call `cmioStream.send(sampleBuffer, discontinuity: [], hostTimeInNanoseconds: ...)`.

---

## 3. Native macOS Notification Center (`UNUserNotificationCenter`)

1. Register notification category `"OPENMELD_MSG"` with:
   - `UNTextInputNotificationAction(identifier: "REPLY_ACTION", title: "回复", options: [], textInputButtonTitle: "发送", textInputPlaceholder: "直接回复消息...")`
   - `UNNotificationAction(identifier: "COPY_OTP_ACTION", title: "复制验证码", options: [])`
2. On `notification_posted`:
   - Post `UNMutableNotificationContent` storing `key` and `otp_code` in `userInfo`.
3. In `userNotificationCenter(_:didReceive response:)`:
   - `"COPY_OTP_ACTION"` -> write `otp_code` to `NSPasteboard.general`.
   - `"REPLY_ACTION"` -> cast to `UNTextInputNotificationResponse` and send `{"type":"notification_reply","key":key,"reply_text":response.userText}`.
   - Default click -> open the notification's `package_name` in its own Meld window!

---

## 4. Spotlight / Raycast App Launcher & Desktop Pinned Widgets

1. **Spotlight & Raycast Native Launch**:
   - Register custom URL scheme `openmeld://launch/<package_name>` in `OpenMeld.app`'s `Info.plist`.
   - For each non-system app returned by `list_apps_response`, generate a tiny 8 KB `.app` wrapper bundle under `~/Applications/OpenMeld Apps/<App Label>.app` (containing `Contents/Info.plist`, `Contents/Resources/AppIcon.icns` converted from `icon_png_b64`, and a 3-line shell executable `open "openmeld://launch/<package_name>"`).
   - Spotlight (`Cmd + Space`) and Raycast automatically index `~/Applications/OpenMeld Apps/`, enabling instant 1-keystroke launching of any Android app in its own desktop window!
2. **Desktop Pinned Widgets**:
   - Host borderless `NSWindow`s (`level = .desktopIcon + 1`, `collectionBehavior = [.canJoinAllSpaces, .stationary]`) rendering `frame_type == 0x07` (`WidgetFrame` PNG) and forwarding mouse clicks via `{"type":"widget_tap","widget_id":id,"x":ax,"y":ay}`.
