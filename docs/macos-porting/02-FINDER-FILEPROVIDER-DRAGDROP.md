# macOS Module 2: Finder Sidebar Mounting (`FileProvider`), Quick Look APK Preview & Work-Profile-Aware Drag-and-Drop (`v0.7.3`)

Reference Windows counterparts:
- [`windows/OpenMeld.Native.Shell/src/explorer_cloud_mount.cpp`](../../windows/OpenMeld.Native.Shell/src/explorer_cloud_mount.cpp)
- [`windows/OpenMeld.Desktop/Services/MeldClientController.cs`](../../windows/OpenMeld.Desktop/Services/MeldClientController.cs) (`MountDeviceInExplorerAsync`, `WriteLocalFileStreamingToAndroid`, `UploadDroppedFileToAndroid`, `DownloadAndroidFileToTemp`)
- [`crates/meld-storage/src/lib.rs`](../../crates/meld-storage/src/lib.rs) & [`crates/meld-ffi/include/openmeld_ffi.h`](../../crates/meld-ffi/include/openmeld_ffi.h)

---

## 1. Finder Sidebar Integration (`NSFileProviderReplicatedExtension`)

On macOS 15+, `FileProvider.framework` mounts each connected Android phone/tablet directly into the **Finder sidebar** with streaming range hydration, multi-device domain isolation, and `Spacebar` Quick Look support:

1. **Per-Device Domain Registration (in Main App when `device_hello` arrives)**:
   ```swift
   let nickname = preferences.deviceDisplayName(serial: serial, fallbackModel: "\(manufacturer) \(model)")
   let domain = NSFileProviderDomain(
       identifier: NSFileProviderDomainIdentifier(rawValue: serial),
       displayName: "OpenMeld - \(nickname)"
   )
   try await NSFileProviderManager.add(domain)
   if let manager = NSFileProviderManager(for: domain),
      let rootURL = try? await manager.getUserVisibleURL(for: .rootContainer) {
       // Register with Rust core (`int meld_set_mounted_sync_root(...)`) so MCP `phone_files` returns the exact Finder path!
       _ = meld_set_mounted_sync_root(engine, serial, rootURL.path)
   }
   ```
2. **IPC Between Sandboxed `OpenMeldFileProvider` Extension & Main App**:
   - Host a UNIX domain socket at `FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: "group.org.openmeld.shared")!.appendingPathComponent("vfs.sock")` multiplexing requests by `serial` so two simultaneously connected Android devices mount side-by-side in Finder with zero cross-device path collisions.
   - Map `NSFileProviderItemIdentifier`:
     - `.rootContainer` -> `"/storage/emulated/0"`
     - All other items -> relative POSIX path under `"/storage/emulated/0/..."`
3. **Extension Callbacks, Exact `v0.7.3` FFI Signatures & Zero-Redundant-Disk-Write Rule (`v0.6.0+`)**:
   - `enumerateItems(for observer, startingAt page)` -> calls `meld_fs_list_dir_json(engine, serial, remotePath)` and frees the returned C string with `defer { meld_string_free(ptr) }`.
   - **Metadata Stability (`0` Unnecessary Disk Churn on Reconnect)**: Compute `NSFileProviderItemVersion(contentVersion: Data("\(size):\(modifiedMs)".utf8), metadataVersion: Data("\(name):\(modifiedMs)".utf8))` deterministically from `(size, modified_ms)` and only signal `signalEnumerator` when remote metadata actually changes—matching `explorer_cloud_mount.cpp`'s placeholder dirty-check!
   - `fetchContents(for itemIdentifier, version, request, completionHandler)` -> streams `1 MiB` chunks via:
     ```swift
     var outPtr: UnsafeMutablePointer<UInt8>?
     var outLen: Int = 0
     let rc = meld_fs_read_range(engine, serial, remotePath, offset, chunkSize, &outPtr, &outLen)
     defer { if let outPtr { meld_buffer_free(outPtr, outLen) } }
     ```
     into a temporary destination file URL passed to `completionHandler` (enabling instant Finder `Spacebar` Quick Look on photos & videos without `32 MiB` single-allocation spikes).
   - **Local Cache Eviction ("释放本地缓存" Parity)**: Wire the Storage tab's *"释放本地缓存"* button for `selectedSerial` to `try await NSFileProviderManager(for: domain)?.evictItem(identifier: .rootContainer)` (evicting unpinned hydrated local copies while preserving cloud placeholders).
   - `createItem(basedOn itemTemplate, fields, contents, options, request, completionHandler)`:
     - Reject `.DS_Store`, `._*`, `.Spotlight-V100`, `.Trashes`, `desktop.ini`, `Thumbs.db` locally before network I/O (also enforced in `meld-storage::should_ignore_os_metadata_file`).
     - Memory-map (`Data(contentsOf: url, options: .mappedIfSafe)`) and stream upload via `meld_fs_write_file(engine, serial, remotePath, basePtr, count)` (which slices `0x05` `FileChunk` frames to `32 KiB` so real-time touch/key input is never delayed).
   - `modifyItem` / `deleteItem` -> post `{"type":"fs_mutate_request","req_id":reqId,"op":"rename"|"delete"|"mkdir","path":path,"target_path":targetPath}` via `meld_post_control_json`.

---

## 2. Work-Profile-Aware Bidirectional Drag-and-Drop (`Finder <-> Android App Window`)

### Mac -> Android App Window (Drag In — Work-Profile-Aware!)
1. Register `MeldStreamNSView` with `registerForDraggedTypes([.fileURL, .png, .string])`.
2. In `performDragOperation(_ sender: NSDraggingInfo) -> Bool`:
   - If any dropped URL has extension `.apk`, `.apks`, `.apkm`, or `.xapk`:
     - **Single package (`count == 1`)**: open the **Package Inspector Sheet** (`PackageWindow` parity) targeted at the window's `serial`.
     - **Multiple packages (`count > 1`)**: open the **Sequential Batch Package Installer Queue** (`PackageBatchWindow` parity) targeted at `serial`.
   - For regular files (`1..10` files; guide directories or `> 10` bulk drops to the Finder FileProvider mount):
     - Stream upload bytes via `meld_fs_write_file` to `"/storage/emulated/0/Download/OpenMeld/\(safeFileName)"`.
     - Post `drag_drop_received_on_android` **including the target window's `user_id` (`0` for Personal, `> 0` for Work Profile / `壶中界` / `Island` / `Shelter`)**:
       ```json
       {
         "type": "drag_drop_received_on_android",
         "display_id": 194,
         "user_id": 10,
         "remote_path": "/storage/emulated/0/Download/OpenMeld/report.pdf",
         "mime": "*/*",
         "x": 320.0,
         "y": 480.0
       }
       ```
     - Passing `user_id` (or matching `display_id` of the Work Profile VirtualDisplay) allows `OpenMeldServer` to route the drop delivery and `MeldFileProvider` URI permission grant directly to that Work Profile's `MeldBridgeService` helper (`sendToBridgeHelper(reqUserId, msg)`).

### Android App -> Mac Desktop / Finder (Drag Out — Zero Pre-Write!)
1. When `{"type":"drag_out_offer_from_android","transfer_id":"...","paths":[...],"total_bytes":...}` arrives (triggered by Android drag-catcher or the leased *"Save to PC"* `MeldFileSaveActivity` share target), present the drag-out chip or begin an `NSDraggingSession` using **`NSFilePromiseProvider`** (do **not** eagerly write large payloads to disk before the user drops them):
   ```swift
   let provider = NSFilePromiseProvider(fileType: UTType.data.identifier, delegate: self)
   provider.userInfo = ["serial": serial, "remotePath": remotePath]
   ```
2. In `filePromiseProvider(_:writePromiseTo url: URL, completionHandler:)`:
   - Stream the file in `1 MiB` chunks directly into `url` using `meld_fs_read_range` + `meld_buffer_free` so disk writes occur strictly at the user's chosen Finder destination.

---

## 3. Quick Look Preview & Zero-Temp-File Package Installer for `.apk / .apks / .apkm / .xapk`

1. Declare imported/exported `UTType`s in `Info.plist` for `apk`, `apks`, `apkm`, `xapk`.
2. In `OpenMeldQuickLook` (`QLPreviewProvider`), call `meld_inspect_package_json(fileURL.path)` (pure-Rust `crates/meld-apk`, freeing the result with `meld_string_free`):
   - Renders package icon, app label, `packageName`, `versionName` (`versionCode`), container format (`APK / APKS / XAPK / APKM`), `minSdk` / `targetSdk`, native ABIs (`arm64-v8a`), SHA-256 V2/V3 signing certificate fingerprint, and color-coded permission risk table right inside Finder's `Spacebar` Quick Look preview.
3. Double-clicking (or dropping onto `MainWindowController`) opens `OpenMeld.app`'s Package Inspector / Batch Installer sheet and calls `meld_install_package_json(engine, selectedSerial, fileURL.path)`—which streams single APKs (`exec:cmd package install -r -t -S <len>`) and split `.apks/.xapk/.apkm` bundles + `.obb` expansion files directly over ADB smart-sockets with **zero temporary ZIP extraction on Mac or Android** and automatic `pm install-abandon` rollback on failure.
