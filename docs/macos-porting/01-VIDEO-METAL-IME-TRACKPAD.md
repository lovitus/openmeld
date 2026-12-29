# macOS Module 1: Sub-Frame VideoToolbox/Metal Decode, Zero-Pillarbox Sizing, IME & Session Recovery (`v0.6.1`)

Reference Windows counterparts before coding:
- [`windows/OpenMeld.Native.Shell/src/d3d11_mf_renderer.cpp`](../../windows/OpenMeld.Native.Shell/src/d3d11_mf_renderer.cpp) (SPS VUI `max_num_reorder_frames=0` rewriter & zero-copy hardware decode)
- [`windows/OpenMeld.Desktop/Windows/AndroidStreamWindow.cs`](../../windows/OpenMeld.Desktop/Windows/AndroidStreamWindow.cs) & [`Services/MirrorViewport.cs`](../../windows/OpenMeld.Desktop/Services/MirrorViewport.cs)

---

## 1. Sub-Frame Zero-Latency H.264 Decoding (`VTDecompressionSession` + `CAMetalLayer`)

When `OnBinaryFrameCallback` fires with `frame_type == 0x02` (`MELD_FRAME_VIDEO_H264`), parse the 17-byte big-endian header:
- `bytes[0..<4]`: `Int32` `displayId` (`0` = Phone Screen mirror, `> 0` = Fusion VirtualDisplay)
- `bytes[4..<12]`: `Int64` `ptsUs`
- `bytes[12]`: `flags` (`0x01` = IDR keyframe, `0x02` = SPS/PPS Annex-B config)
- `bytes[13..<15]`: `UInt16` `width`, `bytes[15..<17]`: `UInt16` `height`
- `bytes[17...]`: Annex-B H.264 NAL payload (`00 00 00 01 ...`)

### Mandatory Zero-DPB-Lag Pipeline (`v0.5.0` Lesson Learned!)
Without an explicit SPS VUI bitstream restriction, hardware H.264 decoders buffer 4–16 frames (`150–500 ms` click lag) waiting for potential B-frame reordering even when the stream has zero B-frames!
1. **Rewrite SPS NAL (`nal_unit_type == 7`) Before Creating `CMVideoFormatDescription`**:
   - Port the exact ITU-T H.264 Exp-Golomb SPS VUI rewriter from [`d3d11_mf_renderer.cpp`](../../windows/OpenMeld.Native.Shell/src/d3d11_mf_renderer.cpp) (`EnsureZeroReorderSpsNal`): inject/override `vui_parameters_present_flag = 1`, `bitstream_restriction_flag = 1`, **`max_num_reorder_frames = 0`**, and **`max_dec_frame_buffering = 1`**.
2. **Low-Latency `VTDecompressionSession` & Immediate Metal Presentation**:
   - Pass `kVTVideoDecoderSpecification_EnableHardwareAcceleratedVideoDecoder: kCFBooleanTrue` and set `VTSessionSetProperty(session, key: kVTDecompressionPropertyKey_RealTime, value: kCFBooleanTrue)`.
   - Wrap AVCC NALs in `CMSampleBuffer` with `kCMSampleAttachmentKey_DisplayImmediately = kCFBooleanTrue` (and `decodeFlags: [._1xRealTimePlayback]`), rendering `CVPixelBuffer` (`NV12`) directly via `CVMetalTextureCache` onto `CAMetalLayer` (`displaySyncEnabled = false` where supported) or `AVSampleBufferDisplayLayer`.
3. **Demand-Only `FrameAck` Flow Control (`0.0000%` Idle CPU)**:
   - Android enforces a `3 MiB` congestion window per `displayId`. Accumulate `payload.count` on each video frame and arm a **one-shot `35 ms` coalescing `DispatchSourceTimer`** that posts `{"type":"frame_ack","display_id":displayId,"cumulative_bytes":cumulativeBytes}` via `meld_post_control_json` and **immediately pauses/cancels itself** until the next video frame arrives (`0` wakeups/sec on static screens!).

---

## 2. Zero-Pillarbox Aspect Ratio, Even-2 Alignment & Multi-Window Claiming (`v0.5.0`–`v0.6.1`)

1. **Phone Screen (`displayId == 0`)**:
   - Lock `window.contentAspectRatio = NSSize(width: vw, height: vh)` whenever SPS/PPS or `display_opened` updates `(vw, vh)`, fitting `80%` of `NSScreen.main?.visibleFrame` with `0px` black bars and automatic portrait/landscape flip on rotation (`{"type":"rotate_main_display"}`).
2. **Fusion VirtualDisplay (`displayId > 0`, Work-Profile-Aware)**:
   - **NEVER align dimensions to 8** (align-8 distorts aspect ratio and causes black pillarbox bars!). Always align physical backing pixel dimensions to **even-2 (`max(240, px) & ~1`)**, matching `MirrorViewport.ComputeFusionGeometry` (`maxCap = 1600` scaled DPI vs `2400` when `pins_density == true`).
   - **Leading + Trailing Resize Convergence**: On live resize or zoom/fullscreen toggle, compute physical backing pixels from `MeldStreamNSView.convertToBacking(bounds.size)`, dispatch a leading-edge `resize_virtual_display` (`110 ms` throttle) plus a trailing-edge check `120 ms` after resize settles so the final Android `VirtualDisplay` matches `CAMetalLayer.drawableSize` to the exact pixel (`0px` black bars).
   - **Immersive Titlebar Forwarded Insets**: Send `{"type":"set_forwarded_insets","display_id":displayId,"top_px":scaledTopBarPx}` so Android apps pad their top app bar below macOS traffic lights / floating toolbar (`DisplaySessionManager` automatically retries `24 × 250ms` until the app window attaches).
3. **Atomic Multi-Window Claiming, Veil Dismissal & Auto-Recovery (`v0.6.1`)**:
   - Port `StreamDisplayClaimRegistry` + `StreamWindowEventMatcher` (`MirrorViewport.cs`): claim `display_id` atomically by `(packageName, userId)` so opening `CoolApk (Work, user 10)` + `Calendar (Personal, user 0)` + duplicate multi-slot windows simultaneously never steals another window's `display_id`.
   - **Instant Launching Veil Dismissal**: Hide `LaunchingVeil` on the **first non-config H.264 video packet** (`flags & 0x02 == 0`).
   - **Zero-Idle-CPU Launch Watchdog & `FusionLaunchRecovery`**:
     - Arm a demand-only one-shot timer on open: retry `open_meld_app_display` / `request_sync_frame` once at `+3.5s` if no frame arrived; transition to interactive `RelaunchVeil` at `+8.0s` (or immediately on `display_open_failed`), then stop the timer permanently.
     - If `display_task_changed` reports `"home"` / `"empty"` after `"app"` within `4s` of launch, auto-relaunch **at most once per `(packageName, userId)` in-place on the existing `display_id`**:
       `{"type":"launch_app","package_name":pkg,"user_id":userId,"display_id":displayId,"in_meld_window":false}`.

---

## 3. CoreAudio `48 kHz` Media Playback with Mandatory 2% Safe Volume & Idle Release

1. On `frame_type == 0x03` (`MELD_FRAME_AUDIO_PCM`), strip the 14-byte header (`48000 Hz`, `2` channels, `Int16` LE interleaved) and enqueue into `AVAudioEngine` -> `AVAudioPlayerNode`.
2. **Mandatory Safety Guard**: Before sending `{"type":"set_audio_enabled","enabled":true}`, ALWAYS call `meld_enforce_safe_min_volume(engine, serial)` and initialize `playerNode.volume = 0.02` (`2%`).
3. **Idle Power Release (`v0.6.0`)**: When no audio frames arrive for `2.0s` (or audio forwarding is toggled off), pause/stop `AVAudioEngine` so macOS `coreaudiod` releases hardware sleep assertions (`0%` idle CPU/battery).

---

## 4. Native macOS Cursor-Following Input Method (`NSTextInputClient`)

1. Conform `MeldStreamNSView` to `NSTextInputClient` (`acceptsFirstResponder -> true`), and set `refusesFirstResponder = true` on all toolbar `NSButton` / `NSSlider` controls so toolbar clicks never break active IME composition.
2. Route `keyDown(with:)` through `inputContext?.handleEvent(event)`. Intercept `Cmd+V` first (`meld_set_clipboard` + `KEYCODE_PASTE = 279` or `ClipboardUpdate { paste_now: true, target_display_id }`), and map `doCommand(by:)` (`deleteBackward:` -> `67`, `deleteForward:` -> `112`, `insertNewline:` -> `66`, `insertTab:` -> `61`, `cancelOperation:` -> `4`, arrows `19..22`) via `meld_send_fast_input_timed(kind: 2, ...)`.
3. `setMarkedText` -> `meld_post_control_json` `{"type":"ime_set_composing","display_id":displayId,"text":markedStr}`.
4. `insertText` -> `meld_post_control_json` `{"type":"ime_commit_text","display_id":displayId,"text":committedStr}`.
5. `firstRect(forCharacterRange:actualRange:)` — **Flip Top-Left Android Coordinates to Bottom-Left macOS Screen Coordinates**:
   ```swift
   let normX = CGFloat(androidCaretX) / CGFloat(max(1, remoteWidth))
   let normY = CGFloat(androidCaretY) / CGFloat(max(1, remoteHeight))
   let normH = CGFloat(androidCaretHeight) / CGFloat(max(1, remoteHeight))
   let viewX = videoRect.minX + normX * videoRect.width
   let viewY = videoRect.maxY - (normY + normH) * videoRect.height
   let localRect = NSRect(x: viewX, y: viewY, width: 2, height: max(18, normH * videoRect.height))
   return window?.convertToScreen(convert(localRect, to: nil)) ?? .zero
   ```

---

## 5. Magic Trackpad Gestures & Android 14+ Predictive Back

Always pass monotonic `timing_us` to `meld_send_fast_input_timed`:
- **Two-finger inertia scroll** (`scrollWheel`): `kind: 1, scroll_x: Float(event.scrollingDeltaX / 24.0), scroll_y: Float(event.scrollingDeltaY / 24.0)`.
- **Two-finger pinch-to-zoom** (`magnify`): `kind: 3, pointer_count: 2`, `.began` (`action: 0`) -> `.changed` (`action: 2`) -> `.ended` (`action: 1`).
- **Predictive Back edge swipe**: `kind: 4` (`SystemEdgeGesture`) from left/right edge across `.began` -> `.changed` -> `.ended`.
