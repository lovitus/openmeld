# OpenMeld

**OpenMeld** is a pure-native, leak-free Android–Desktop continuity suite for **Windows 10/11**, **macOS 15+**, and **modern Web browsers**, designed for 24/7 background operation without WebView/Electron bloat.

## Key Capabilities

1. **Dual Display Modes (`Phone Screen` & `Meld Mode`)**:
   - Mirror the main phone display OR open individual Android apps in dedicated, dynamically resizable desktop windows (`Android 14+ VirtualDisplay` with dynamic DPI/orientation adaptation and App Handoff).
2. **Native Desktop Cursor-Following IME & Trackpad Gestures**:
   - Type directly with native Windows (`IMM32 / TSF`) or macOS (`NSTextInputClient`) input methods with candidate boxes tracking the Android input caret in real time.
   - Smooth two-finger scrolling, pinch-to-zoom, and Android 14+ Predictive Back edge swipe animations.
3. **Native OS File Manager Mounting & Storage Analyzer**:
   - Mounts Android storage directly into the **Windows File Explorer sidebar** (`cldapi.dll` Cloud Files API) and **macOS Finder sidebar** (`FileProvider.framework`) with on-demand streaming hydration, thumbnails, metadata junk filtering (`desktop.ini`, `Thumbs.db`, `.DS_Store`), bidirectional drag-and-drop, and folder/app storage space breakdown.
4. **Phone Calls, Notifications & Universal Clipboard**:
   - Answer, decline, dial, mute, record calls, and route two-way voice audio over native **Bluetooth Hands-Free Profile (HFP)** (`AudioPlaybackConnection` on Windows).
   - Native desktop notifications with 1-click OTP verification code copy and inline `RemoteInput` reply.
   - Bidirectional text & image clipboard sync.
5. **Hardware & Desktop Ecosystem Integration**:
   - Use Android front/rear `Camera2` lenses as a desktop webcam, pin Android home-screen widgets (`AppWidgetHost`) to the desktop, search & launch Android apps from Windows Start Menu / macOS Spotlight, and inspect/install `APK`, `APKS`, `APKM`, and `XAPK` bundles.
6. **Flexible Local, Browser & Remote P2P Connectivity**:
   - USB ADB tunnel, zero-config LAN mDNS / Wireless Debugging pairing, zero-install browser Web Desktop, and WireGuard / Tailscale P2P remote relay compatibility.
7. **Built-in AI Control (`openmeld-mcp-server`)**:
   - Exposes 9 structured MCP tools (`phone_connect`, `phone_observe`, `phone_tap`, `phone_swipe`, `phone_type`, `phone_key`, `phone_launch`, `phone_apps`, `phone_files`) with automatic 60-second idle accessibility auto-shutdown.

## Repository Architecture

- `crates/` — Cross-platform leak-free Rust core (`meld-protocol`, `meld-transport`, `meld-apk`, `meld-storage`, `meld-web-host`, `meld-ffi`, `meld-mcp-server`).
- `android/server/` — Zero-root `UID 2000` privileged `app_process` server (`openmeld-server.dex`).
- `android/helper/` — Companion Android APK (`openmeld-helper.apk`) for notifications, cursor-following IME, phone calls, widgets, Camera2, and cross-app drag-and-drop.
- `windows/` — Pure-native Windows 10/11 client (`OpenMeld.Native.Shell` C++ `cldapi.dll` & Virtual Camera + `OpenMeld.Desktop` `.NET 9` Fluent Native UI & Win32 D3D11/MediaFoundation zero-copy stream renderer).
- `web/` — Zero-install multi-window Web Desktop client.
- `docs/macos-porting/` — Module-by-module AI-executable macOS 15+ native Swift/AppKit/Metal/FileProvider/CMIOExtension porting specifications.
