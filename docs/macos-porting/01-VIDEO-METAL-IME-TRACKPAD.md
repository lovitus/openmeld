# macOS Module 1: Zero-Copy VideoToolbox/Metal Rendering, Cursor-Following IME & Trackpad Gestures

## 1. Zero-Copy Hardware H.264 Decoding (`VTDecompressionSession` + `AVSampleBufferDisplayLayer` / `CAMetalLayer`)

When `OnBinaryFrameCallback` fires with `frame_type == 0x02` (`VideoH264`), parse the 17-byte big-endian header (matching `Windows/MeldClientController.cs`):
- `bytes[0..<4]`: `Int32` `displayId`
- `bytes[4..<12]`: `Int64` `ptsUs`
- `bytes[12]`: `flags` (`0x01` = keyframe, `0x02` = SPS/PPS Annex-B codec config)
- `bytes[13..<15]`: `UInt16` `width`
- `bytes[15..<17]`: `UInt16` `height`
- `bytes[17...]`: Annex-B H.264 NAL payload (`00 00 00 01 ...`)

### Implementation Steps
1. When `flags & 0x02 != 0`, extract SPS (`nalType == 7`) and PPS (`nalType == 8`) from the Annex-B start codes and create/update `CMVideoFormatDescriptionCreateFromH264ParameterSets`.
2. Convert Annex-B start codes (`00 00 00 01` or `00 00 01`) to 4-byte AVCC big-endian NAL lengths in-place inside a `CMBlockBuffer`, wrap in `CMSampleBuffer`, set `kCMSampleAttachmentKey_DisplayImmediately = kCFBooleanTrue`, and enqueue directly onto `AVSampleBufferDisplayLayer` (with `videoGravity = .resizeAspect` so frames are never stretched) or `CAMetalLayer` aspect-fitted viewport.
3. **Auto-Adapting Aspect Ratio (`Phone Screen` vs `Meld Mode`)**:
   - **Phone Screen (`displayId == 0`)**: Whenever SPS/PPS or `display_opened` updates `(vw, vh)`, set `window.contentAspectRatio = NSSize(width: vw, height: vh)` and resize the window content frame to fit `80%` of `NSScreen.main?.visibleFrame` at exact `vw:vh` aspect ratio (zero black bars, automatic landscape/portrait flip on tablet rotation or foldable unfold). Wire the toolbar Rotate button to `{"type":"rotate_main_display"}`.
   - **Meld Mode (`displayId > 0`)**: Leave `contentAspectRatio` unlocked for freeform resizing; debounce `windowDidResize` (160ms) and send `{"type":"resize_virtual_display","display_id":displayId,"width":aligned8W,"height":aligned8H,"dpi":minSide >= 820 ? 210 : 260}` so Android apps switch smoothly between compact phone UI and two-pane tablet layout.
   - Map mouse/touch coordinates against the aspect-fitted video sub-rect inside `MeldStreamNSView` rather than raw view bounds.

---

## 2. CoreAudio Low-Latency Audio with Mandatory 2% Safe Volume Guard

1. On `frame_type == 0x03` (`AudioPcm`), strip the 14-byte header (`48000 Hz`, `2` channels, `Int16` little-endian interleaved).
2. Feed into an `AVAudioEngine` -> `AVAudioPlayerNode` (or `AudioQueueNewOutput` with 3×20ms buffers).
3. **Mandatory Safety Guard**: Before sending `{"type":"set_audio_enabled","enabled":true}`, ALWAYS call `meld_enforce_safe_min_volume(engine, serial)` and initialize `playerNode.volume = 0.02` (2%) so sudden verification playback never blasts the user's Mac speakers.

---

## 3. Native macOS Cursor-Following Input Method (`NSTextInputClient`)

This is essential for native macOS Pinyin / Shuangpin / Wubi / Japanese / Voice Dictation integration:

1. Have `MeldStreamNSView` conform to `NSTextInputClient` and override `acceptsFirstResponder -> true`. Set `refusesFirstResponder = true` on all `NSWindow` toolbar / navigation bar `NSButton` and `NSSlider` controls so clicking toolbar actions never steals keyboard focus away from `MeldStreamNSView`.
2. Route `keyDown(with event: NSEvent)` through `self.inputContext?.handleEvent(event)`. Handle `Cmd+V` before `inputContext` by pushing `NSPasteboard.general` via `meld_set_clipboard` and injecting Android `KEYCODE_PASTE` (`279`); implement `doCommand(by selector: Selector)` to map `deleteBackward:` (`67`), `deleteForward:` (`112`), `insertNewline:` (`66`), `insertTab:` (`61`), `cancelOperation:` (`4`), and arrow keys (`19..22`) via `meld_send_fast_input(kind: 2, ...)`.
3. Implement `setMarkedText(_ string: Any, selectedRange: NSRange, replacementRange: NSRange)`:
   - Extract plain string and send `{"type":"ime_set_composing","display_id":displayId,"text":markedStr}`.
4. Implement `insertText(_ string: Any, replacementRange: NSRange)`:
   - Clear marked state and send `{"type":"ime_commit_text","display_id":displayId,"text":committedStr}`.
5. Implement `firstRect(forCharacterRange range: NSRange, actualRange: NSRangePointer?) -> NSRect`:
   - Store the latest `(caret_x, caret_y, caret_height)` from Android's `ime_caret_updated` control message.
   - **Coordinate Flip**: Android origin `(0, 0)` is **top-left**, whereas macOS `NSWindow` / screen coordinates have `(0, 0)` at **bottom-left**!
   - Compute:
     ```swift
     let normX = CGFloat(androidCaretX) / CGFloat(max(1, remoteWidth))
     let normY = CGFloat(androidCaretY) / CGFloat(max(1, remoteHeight))
     let normH = CGFloat(androidCaretHeight) / CGFloat(max(1, remoteHeight))
     let viewX = normX * bounds.width
     let viewY = bounds.height - (normY * bounds.height) - (normH * bounds.height)
     let localRect = NSRect(x: viewX, y: viewY, width: 2, height: max(18, normH * bounds.height))
     let winRect = convert(localRect, to: nil)
     return window?.convertToScreen(winRect) ?? .zero
     ```
   - macOS immediately positions the native Chinese candidate bar right underneath the Android input caret!

---

## 4. Magic Trackpad Gestures & Android 14+ Predictive Back

- **Two-finger inertia scroll**: Override `scrollWheel(with event: NSEvent)` (`event.hasPreciseScrollingDeltas == true`), send `meld_send_fast_input(..., kind: 1, scroll_x: Float(event.scrollingDeltaX / 24.0), scroll_y: Float(event.scrollingDeltaY / 24.0))`.
- **Two-finger pinch-to-zoom**: Override `magnify(with event: NSEvent)`:
  - `.began` -> `kind: 3, action: 0, pointer_count: 2`
  - `.changed` -> adjust span around cursor by `Float(event.magnification * 220)`, `kind: 3, action: 2`
  - `.ended` / `.cancelled` -> `kind: 3, action: 1`
- **Two-finger left-edge swipe (Predictive Back preview)**:
  - When `scrollWheel` begins with horizontal swipe right (`scrollingDeltaX > 0`) or cursor near left edge, synthesize `kind: 4` (`PredictiveBack`) from `x = 2.0` across `deltaX * 2.5` through `event.phase` `.began` -> `.changed` -> `.ended`, triggering Android 14+'s live predictive back animation!
