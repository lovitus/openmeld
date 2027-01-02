# macOS Module 1: Sub-Frame VideoToolbox/Metal Decode, `2400px` Invariant-DPI Sizing, CJK IME, Lockscreen PIN & Window Lifecycle (`v0.7.3`)

Reference Windows counterparts before coding:
- [`windows/OpenMeld.Native.Shell/src/d3d11_mf_renderer.cpp`](../../windows/OpenMeld.Native.Shell/src/d3d11_mf_renderer.cpp) (SPS VUI `max_num_reorder_frames=0` rewriter, zero-copy hardware decode & raw keycode mapper)
- [`windows/OpenMeld.Desktop/Windows/AndroidStreamWindow.cs`](../../windows/OpenMeld.Desktop/Windows/AndroidStreamWindow.cs), [`Windows/StreamHostControl.cs`](../../windows/OpenMeld.Desktop/Windows/StreamHostControl.cs), [`Windows/StreamStageOverlayWindow.cs`](../../windows/OpenMeld.Desktop/Windows/StreamStageOverlayWindow.cs) & [`Services/MirrorViewport.cs`](../../windows/OpenMeld.Desktop/Services/MirrorViewport.cs)

---

## 1. Sub-Frame Zero-Latency H.264 Decoding (`VTDecompressionSession` + `CAMetalLayer`)

When `OnBinaryFrameCallback` fires with `frame_type == 0x02` (`MELD_FRAME_VIDEO_H264`), parse the 17-byte big-endian `VideoFrameHeader`:
- `bytes[0..<4]`: `Int32` `displayId` (`0` = Phone Screen mirror, `> 0` = Fusion VirtualDisplay)
- `bytes[4..<12]`: `Int64` `ptsUs`
- `bytes[12]`: `flags` (`0x01` = IDR keyframe, `0x02` = SPS/PPS Annex-B config)
- `bytes[13..<15]`: `UInt16` `width`, `bytes[15..<17]`: `UInt16` `height`
- `bytes[17...]`: Annex-B H.264 NAL payload (`00 00 00 01 ...`)

### Mandatory Zero-DPB-Lag Pipeline (`v0.5.0` Lesson Learned!)
Without an explicit SPS VUI bitstream restriction, hardware H.264 decoders buffer 4–16 frames (`150–500 ms` click lag) waiting for potential B-frame reordering even when the stream has zero B-frames!
1. **Rewrite SPS NAL (`nal_unit_type == 7`) Before Creating `CMVideoFormatDescription`**:
   - Port the ITU-T H.264 Exp-Golomb SPS VUI rewriter from [`d3d11_mf_renderer.cpp`](../../windows/OpenMeld.Native.Shell/src/d3d11_mf_renderer.cpp): inject/override `vui_parameters_present_flag = 1`, `bitstream_restriction_flag = 1`, **`max_num_reorder_frames = 0`**, and **`max_dec_frame_buffering = 1`**.
2. **Low-Latency `VTDecompressionSession` & Immediate Metal Presentation**:
   - Pass `kVTVideoDecoderSpecification_EnableHardwareAcceleratedVideoDecoder: kCFBooleanTrue` and set `VTSessionSetProperty(session, key: kVTDecompressionPropertyKey_RealTime, value: kCFBooleanTrue)`.
   - Wrap AVCC NALs in `CMSampleBuffer` with `kCMSampleAttachmentKey_DisplayImmediately = kCFBooleanTrue` (and `decodeFlags: [._1xRealTimePlayback]`), rendering `CVPixelBuffer` (`NV12`) directly via `CVMetalTextureCache` onto `CAMetalLayer` (`displaySyncEnabled = false` where supported) or `AVSampleBufferDisplayLayer`.
3. **Demand-Only `FrameAck` Flow Control (`0.0000%` Idle CPU)**:
   - Android enforces a `3 MiB` congestion window per `displayId`. Accumulate `nalBytes.count` on each video frame and arm a **one-shot `35–45 ms` coalescing `DispatchSourceTimer`** that posts `{"type":"frame_ack","display_id":displayId,"cumulative_bytes":cumulativeBytes}` via `meld_post_control_json` and **immediately pauses/cancels itself** when no new bytes arrive (`0` wakeups/sec on static screens!).

---

## 2. `2400px` Fusion Cap, `1.5x` HiDPI Supersampling & Invariant Session DPI (`v0.6.2`–`v0.7.3`)

### A. Phone Screen (`displayId == 0`)
- Open with `{"type":"open_main_display","max_size":1600,"bitrate_bps":10000000,"max_fps":60}`.
- Lock `window.contentAspectRatio` to `(vw, vh)` (plus adaptive rail chrome) with `0px` black bars, physical rounded-corner bezel clipping (`corner_radius_px` from `device_hello` when windowed, `0` when fullscreen/zoomed), and a `520 ms` `RotationFrost` presentation hold + smooth center-preserving window morph when `rotate_main_display` flips portrait <-> landscape.

### B. Fusion VirtualDisplay (`displayId > 0`): `2400px` Max Cap, `1.5x` Supersampling & Locked DPI
Port `MirrorViewport.cs` and `AndroidStreamWindow.ComputeCurrentFusionViewport` / `RefreshLockedFusionSessionDpi` **verbatim**:

1. **`FusionSessionMaxSize = 2400` & Even-2 Alignment**:
   - **Both** `DefaultSessionMaxSize` (`pins_density == false`) and `PinnedDensityMaxSize` (`pins_density == true`, `CompatibleShortSideDp = 392.0`) use **`2400`** as the maximum pixel side cap (`MinimumSide = 240`, `TypographyMultiplier = 0.8`, zoom `0.5 ... 1.5`).
   - **NEVER align dimensions to 8** (align-8 distorts aspect ratio and causes black pillarbox bars!). Always align physical backing pixel dimensions to **even-2 (`max(240, px) & ~1`)**.
2. **`1.5x` HiDPI Supersampling on Non-Retina External Monitors (`v0.6.2`)**:
   - Compute `let superSample = backingScaleFactor < 1.5 ? min(1.5, max(1.0, 1.5 / max(0.1, backingScaleFactor))) : 1.0`.
   - On `1.0x` external monitors (`backingScaleFactor == 1.0`), `superSample` is **`1.5`**: `MirrorViewport.forWindow` renders at `1.5×` supersampled pixel dimensions (capped to `2400`) with `effectiveScale = backingScaleFactor * superSample = 1.5` (`baseDpi = round(160 * 1.5 * 0.8 * zoom) = 192 dpi` at `100%` zoom). Apps bundling only `hdpi`/`xhdpi` assets (such as WeChat) render with crisp desktop proportions instead of `1.5×` oversized UI!
   - On `2.0x` Retina displays (`backingScaleFactor >= 2.0`), `superSample` is **`1.0`** (`baseDpi = round(160 * 2.0 * 0.8 * zoom) = 256 dpi`), rendering 1:1 native Retina pixels up to `2400px`.
3. **Invariant `lockedFusionSessionDpi` Across Window Width/Height Resizes (`v0.6.2` Critical Trap!)**:
   - Compute `lockedFusionSessionDpi` once when opening the Fusion session, and **pass `dpi: lockedFusionSessionDpi` unchanged on every `resize_virtual_display` caused by dragging window width/height**!
   - Recompute `lockedFusionSessionDpi` **ONLY** when:
     1. `NSWindowDelegate.windowDidChangeBackingProperties` fires (`backingScaleFactor` changed across monitors),
     2. The user changes the Fusion Zoom stepper (`50% .. 150%`), or
     3. The user toggles Compatibility Resolution (`pins_density`: `Off` / `CurrentApp` / `AllApps`).
   - *Why*: Changing `dpi` during live width/height resize triggers Android `ActivityInfo.CONFIG_DENSITY (0x1000)`, forcing Android to destroy and recreate the foreground Activity mid-drag (causing white flashes, lost scroll/input state, or app crashes).
4. **Leading + Trailing Resize Convergence & Immersive Insets**:
   - Throttle live `resize_virtual_display` (`85 ms` programmatic / `160 ms` interactive drag) and fire an `exactSettle` trailing check on `windowDidEndLiveResize` so `VirtualDisplay` dimensions converge 1:1 to `CAMetalLayer.drawableSize` (`0px` black bars).
   - Send `{"type":"set_forwarded_insets","display_id":displayId,"top_px":0}` (or scaled immersive overlay height) + `{"type":"set_display_night_mode","display_id":displayId,"dark_mode":darkModeSyncEnabled}` upon `display_opened`.

### C. Clean Header Chrome, Corner Resize Hit Zones & Multi-Window Claiming (`v0.6.0`–`v0.7.3`)
1. **Clean `36pt` Fusion Header Chrome (`v0.6.4`)**:
   - Left: macOS traffic lights + `[← 返回]` capsule (right-click opens Back / Home / Recents + custom shortcuts menu) + `18×18` rounded app icon + `"AppName (ProfileName) — DeviceNickname"` title (with `0.45 / 0.55` luma hysteresis tinting).
   - Right: `[⌨️ PC IME toggle]` + `[⋯ More Options]`.
   - **Keep the `WxH` resolution pill OUT of the top titlebar**—place `"当前分辨率：\(w)×\(h)（点击刷新画面）"` as the top item inside the `⋯` menu (clicking sends `request_sync_frame`), keeping narrow `360pt` portrait windows uncluttered.
   - Ensure generous **`16–18pt` bottom-right / `14pt` corner and `7pt` edge resize hit zones** so custom-chrome windows resize effortlessly without colliding with child views.
2. **Atomic Multi-Window Claiming, Veil Dismissal & `FusionLaunchRecovery`**:
   - Port `StreamDisplayClaimRegistry` + `StreamWindowEventMatcher` (`MirrorViewport.cs`) keyed by `(serial, displayId)` and matching `(packageName, userId)`.
   - Dismiss `LaunchingVeil` on the **first non-config H.264 packet** (`flags & 0x02 == 0`).
   - Arm a demand-only launch watchdog (`+3.5s` retry `open_*` or `request_sync_frame`; `+8.0s` stop timer & show interactive `RelaunchVeil` -> `0%` steady-state CPU), plus `FusionLaunchRecovery` (auto-relaunching once in-place via `{"type":"launch_app","package_name":pkg,"user_id":userId,"display_id":displayId,"in_meld_window":false}` if `display_task_changed` drops to `"home"`/`"empty"` within `4s` of initial confirmation).

---

## 3. Window Close Modes (`remove_task` vs `minimize` vs `keep_handoff`), `☀️/🌙` OLED Blackout, `🔒` Lock & `FLAG_SECURE` Handoff (`v0.6.3`–`v0.7.3`)

### A. Fusion Window Close Modes (`v0.7.1` / `v0.7.3`)
Implement `resolveCloseDisplayMode` (`AndroidStreamWindow.cs`) when a Fusion window (`isMeldVirtualApp && displayId > 0`) closes:
1. **Default Close (Red Traffic-Light Close Button / `Cmd+W`) -> `close_mode: "remove_task"`**:
   - Posts `{"type":"close_display","display_id":displayId,"close_mode":"remove_task"}`.
   - Android enforces `REMOVE_MODE_DESTROY_CONTENT (2)` (`VIRTUAL_DISPLAY_FLAG_DESTROY_CONTENT_ON_REMOVAL = 1 << 8`) and removes the task in-process via `IActivityTaskManager.removeTask(taskId)` so closed apps are destroyed in place and **never** leak onto, pile up on, or wake physical OLED `Display 0`.
2. **`⋯` Menu *"关闭窗口并最小化程序（保留后台现场）"* -> `close_mode: "minimize"`**:
   - Add menu item `"关闭窗口并最小化程序（保留后台现场）"` at the bottom of the Fusion `⋯` menu (enabled when `displayId > 0 && !handedOffToPhysicalDisplay`).
   - Sets `fusionCloseDisposition = .minimizeKeepState` and closes the window, posting `{"type":"close_display","display_id":displayId,"close_mode":"minimize"}`.
   - Android moves the live task quietly to the bottom of the background stack without showing it on or waking `Display 0`; re-opening `(packageName, userId)` in Fusion automatically migrates and resumes that exact `taskId` with zero state loss!
3. **Handed Off to Physical Display -> `close_mode: "keep_handoff"`**:
   - If `handedOffToPhysicalDisplay == true` when the window closes, post `{"type":"close_display","display_id":displayId,"close_mode":"keep_handoff"}` so the user's active session on physical `Display 0` continues uninterrupted.

### B. PhoneScreen `☀️ / 🌙` Physical OLED Blackout & `🔒` Lock Main Screen (`v0.6.4`)
On the `PhoneScreen` adaptive tool rail (`52pt` right vertical rail in portrait; `48pt` bottom horizontal rail in landscape):
1. **`☀️ / 🌙` Physical OLED Power Button**:
   - `phoneDisplayPowerOff == false` (`☀️` `Sun`, unhighlighted): `"当前：手机物理屏幕保持亮屏（点击关闭物理屏幕省电防窥）"`.
   - `phoneDisplayPowerOff == true` (`🌙` `Moon`, accent-highlighted): `"当前：物理屏幕已黑屏防窥（点击重新点亮手机屏幕，关窗自动恢复）"`.
   - Clicking toggles `phoneDisplayPowerOff` and posts `{"type":"set_display_power","display_id":0,"power_on":!phoneDisplayPowerOff}`; sync state on incoming `display_power_changed` (`display_id == 0`).
   - **Mandatory Restore on Window Close**: In `windowWillClose`, if `!isMeldVirtualApp && phoneDisplayPowerOff`, **always** post `{"type":"set_display_power","display_id":0,"power_on":true}` before `{"type":"close_display","display_id":0}`!
2. **`🔒` Lock Main Screen Button**:
   - Posts `{"type":"lock_main_display"}` (highlighted when `deviceKeyguardLocked == true`). Locks physical `Display 0` immediately while keeping any open Fusion VirtualDisplays `100%` awake and unlocked.

### C. `FLAG_SECURE` Physical Screen Handoff & Reclaim (`v0.6.3`)
1. When `{"type":"secure_window_changed","display_id":id,"is_secure":true}` arrives for a Fusion window (`id == displayId > 0`), display a non-blocking top-right/center shield badge: `"隐私保护界面 (FLAG_SECURE) · 可在顶部菜单切换至物理屏幕"`.
2. In the Fusion `⋯` menu, include **"切换至物理屏幕操作"** (toggles to **"从物理屏幕接回此窗口"** when `handedOffToPhysicalDisplay == true`):
   - **Handoff**: Set `handedOffToPhysicalDisplay = true`, show overlay caption `"已切换至设备物理屏幕操作 · 完成后可在顶部菜单接回此窗口"`, ignore `display_task_changed` `"home"`/`"empty"` while handed off, and post `{"type":"handoff_to_physical_display","display_id":displayId}`.
   - **Reclaim**: Set `handedOffToPhysicalDisplay = false`, clear the secure shield, and post `{"type":"reclaim_from_physical_display","display_id":displayId}` + `{"type":"request_sync_frame","display_id":displayId}`.
   - Keep `handedOffToPhysicalDisplay` synchronized with incoming `{"type":"physical_handoff_state_changed","display_id":id,"active":bool}`.

---

## 4. CoreAudio `48 kHz` Media Playback with Silent `1/15` Clamp, `2%` Initial Gain & Idle Release

1. On `frame_type == 0x03` (`MELD_FRAME_AUDIO_PCM`), strip the 14-byte header (`48000 Hz`, `2` channels, `Int16` LE interleaved) and enqueue into `AVAudioEngine` -> `AVAudioPlayerNode`.
2. **Mandatory Silent Safety Guard**: Before sending `{"type":"set_audio_enabled","enabled":true}`, ALWAYS invoke `meld_enforce_safe_min_volume(engine, serial)` on a background task (which runs `cmd audio set-stream-volume 3 1 0` & `0 1 0` with `flags = 0`, silently clamping Android volume to `1/15` without popping up the system volume UI on `Display 0`) and initialize `playerNode.volume = 0.02` (`2%`).
3. **Idle Power Release (`v0.6.0`)**: When no audio frames arrive for `2.0s` (or audio forwarding is disabled), pause/stop `AVAudioEngine` so macOS `coreaudiod` releases hardware sleep assertions (`0%` idle CPU/battery).

---

## 5. Native macOS Cursor-Following IME (`NSTextInputClient`), `500ms` Post-IME `Esc` Guard & Lockscreen Raw PIN Unlock (`v0.6.2`–`v0.6.3`)

### A. `NSTextInputClient` Multi-User CJK Bridge & Coordinate Flip
1. Conform `MeldStreamNSView` to `NSTextInputClient` (`acceptsFirstResponder -> true`), and set `refusesFirstResponder = true` on all toolbar/rail `NSButton` controls so button clicks never break active IME composition.
2. Compute effective PC keyboard IME mode:
   ```swift
   var isEffectivePcKeyboardImeActive: Bool {
       userImeBridgeEnabled && (isMeldVirtualApp || !deviceKeyguardLocked) && !gameProfile.enabled
   }
   ```
   - Android `OpenMeldServer` automatically routes `ime_set_composing` / `ime_commit_text` / `ime_editor_command` to the connected `MeldInputMethodService` helper matching `displayId`'s `userId` (`0` Personal or `> 0` Work Profile) without disturbing `User 0`'s saved IME lease.
3. When `isEffectivePcKeyboardImeActive == true`, route `keyDown(with:)` through `inputContext?.handleEvent(event)` (intercepting `Cmd+V` first to push Mac pasteboard via `clipboard_update { paste_now: true, target_display_id: displayId }`, plus `Cmd+C/A/X/Z` via `ime_editor_command` `1/3/8/9/10`).
4. `setMarkedText` -> set `isLocalImeComposing = !markedStr.isEmpty`, `lastLocalImeActivityAt = ContinuousClock.now`, render local floating glass composition pill, and post `{"type":"ime_set_composing","display_id":displayId,"text":markedStr}`.
5. `insertText` -> set `isLocalImeComposing = false`, `lastLocalImeActivityAt = ContinuousClock.now`, hide local composition pill, and post `{"type":"ime_commit_text","display_id":displayId,"text":committedStr}`.
6. `firstRect(forCharacterRange:actualRange:)` — **Flip Top-Left Android Stream Coordinates to Bottom-Left macOS Screen Coordinates**:
   ```swift
   let normX = CGFloat(androidCaretX) / CGFloat(max(1, remoteWidth))
   let normY = CGFloat(androidCaretY) / CGFloat(max(1, remoteHeight))
   let normH = CGFloat(androidCaretHeight) / CGFloat(max(1, remoteHeight))
   let viewX = videoRect.minX + normX * videoRect.width
   let viewY = videoRect.maxY - (normY + normH) * videoRect.height
   let localRect = NSRect(x: viewX, y: viewY, width: 2, height: max(18, normH * videoRect.height))
   return window?.convertToScreen(convert(localRect, to: nil)) ?? .zero
   ```

### B. Mandatory `500ms` Post-IME `Esc` Suppression (`v0.6.2` WeChat Chat-Exit Fix!)
When a user types Chinese in macOS Pinyin IME and presses **`Esc`** to cancel/clear the candidate bar, macOS commits/clears marked text and immediately dispatches `cancelOperation(_:)` or a trailing `Esc` `keyDown` (`keyCode == 53`) within a few milliseconds. If forwarded as `KEYCODE_BACK (4)`, WeChat and messaging apps immediately exit the current chat screen!
- **Rule (`shouldSuppressEscapeAfterIme`)**:
  ```swift
  func shouldSuppressEscapeAfterIme() -> Bool {
      isLocalImeComposing || (ContinuousClock.now - lastLocalImeActivityAt) < .milliseconds(500)
  }
  ```
- Whenever `cancelOperation(_:)` or `keyCode == 53` (`Esc`) arrives while `shouldSuppressEscapeAfterIme()` is `true`, **consume the event locally and do NOT send `KEYCODE_BACK` to Android**.

### C. `scrcpy`-Style Lockscreen Swipe-Up + Raw Keyboard PIN Unlock (`v0.6.3`)
When `PhoneScreen` (`displayId == 0`) receives `{"type":"keyguard_state_changed","display_id":0,"locked":true,"bouncer_secure":...}` (or initializes from `device_hello` / telemetry with `keyguardLocked == true`):
1. **Swipe-Up to Reveal Bouncer**: Standard upward mouse/trackpad drag on `MeldStreamNSView` sends timed `InputFast` touch events (`kind: 0`, `timing_us`) that smoothly slide open the lockscreen PIN/password pad.
2. **Direct Raw Hardware Keycodes Bypassing CJK IME**:
   - Because `isEffectivePcKeyboardImeActive` evaluates to **`false`** when `!isMeldVirtualApp && deviceKeyguardLocked`, `keyDown(with:)` bypasses `inputContext?.handleEvent(event)`!
   - Map top-row and keypad digits **`0..9` -> `KEYCODE_0..9` (`7..16`)**, **`A..Z` -> `KEYCODE_A..Z` (`29..54`)**, **`Space` -> `62`**, **`Delete/Backspace` -> `KEYCODE_DEL` (`67`)**, and **`Return` / `Keypad Enter` -> `KEYCODE_ENTER` (`66`)**, dispatching `action: 0` (Down) and `action: 1` (Up) directly via `meld_send_fast_input_timed(engine, serial, 2, 0, ...)`.
3. **Handling `bouncer_secure == true` (`FLAG_SECURE` Black PIN Pad)**:
   - On ROMs such as Samsung One UI where SystemUI marks the lockscreen PIN pad `FLAG_SECURE`, `SurfaceFlinger` blanks the mirrored video stream while the bouncer is visible.
   - When `locked && bouncerSecure` becomes `true`: **stop the launch watchdog**, hide `LaunchingVeil` / `RelaunchVeil`, show the centered non-blocking shield caption **`"已唤起锁屏密码盘（系统防截屏）· 请直接键盘输入密码并按回车"`** (plus transient HUD `"密码盘已就绪：请直接用键盘输入锁屏密码并按回车"`). Never mistake a `bouncer_secure` black screen for a stream timeout!
   - When `keyguard_state_changed` transitions to `locked: false`: clear the shield, show HUD `"手机主屏已解锁"`, re-enable `isEffectivePcKeyboardImeActive`, and post `{"type":"request_sync_frame","display_id":0}` so the unlocked home/app frame renders immediately.

---

## 6. Magic Trackpad Gestures & Android 14+ Predictive Back

Always pass monotonic `timing_us` to `meld_send_fast_input_timed`:
- **Two-finger inertia scroll** (`scrollWheel`): `kind: 1, scroll_x: Float(event.scrollingDeltaX / 24.0), scroll_y: Float(event.scrollingDeltaY / 24.0)`.
- **Two-finger pinch-to-zoom** (`magnify`): `kind: 3, pointer_count: 2`, `.began` (`action: 0`) -> `.changed` (`action: 2`) -> `.ended` (`action: 1`).
- **Predictive Back edge swipe**: `kind: 4` (`SystemEdgeGesture`) from left/right edge across `.began` -> `.changed` -> `.ended`.
- **Pointer hover** (`mouseMoved`): `kind: 5, action: 2` (coalesced in-place on the Rust real-time writer lane).
