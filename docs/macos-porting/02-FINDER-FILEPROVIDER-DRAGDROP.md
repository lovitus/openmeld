# macOS Module 2: Finder Sidebar Mounting (`FileProvider`), Quick Look APK Preview & Bidirectional Drag-and-Drop (`v0.6.1`)

Reference Windows counterpart: [`windows/OpenMeld.Native.Shell/src/explorer_cloud_mount.cpp`](../../windows/OpenMeld.Native.Shell/src/explorer_cloud_mount.cpp) and [`crates/meld-storage/src/lib.rs`](../../crates/meld-storage/src/lib.rs).

---

## 1. Finder Sidebar Integration (`NSFileProviderReplicatedExtension`)

On macOS 15+, `FileProvider.framework` mounts each connected Android phone/tablet directly into the **Finder sidebar** with streaming range hydration and `Spacebar` Quick Look support:

1. **Domain Registration (in Main App when `device_hello` arrives)**:
   ```swift
   let domain = NSFileProviderDomain(
       identifier: NSFileProviderDomainIdentifier(rawValue: serial),
       displayName: "\(manufacturer) \(model)"
   )
   try await NSFileProviderManager.add(domain)
   if let manager = NSFileProviderManager(for: domain),
      let rootURL = try? await manager.getUserVisibleURL(for: .rootContainer) {
       // Register with Rust core so MCP `phone_files` returns the exact Finder path!
       meld_set_mounted_sync_root(engine, serial, rootURL.path)
   }
   ```
2. **IPC Between Sandboxed `OpenMeldFileProvider` Extension & Main App**:
   - Host a UNIX domain socket at `FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: "group.org.openmeld.shared")!.appendingPathComponent("vfs.sock")`.
   - Map `NSFileProviderItemIdentifier`:
     - `.rootContainer` -> `"/storage/emulated/0"`
     - All other items -> relative POSIX path under `/storage/emulated/0/...`
3. **Extension Callbacks & Zero-Redundant-Disk-Write Rule (`v0.6.0+`)**:
   - `enumerateItems(for observer, startingAt page)` -> calls `meld_fs_list_dir_json(engine, serial, path)`.
   - **Metadata Stability (`0` Unnecessary Disk Churn on Reconnect)**: Compute `NSFileProviderItemVersion(contentVersion: data(of: "\(size):\(modifiedMs)"), metadataVersion: data(of: "\(name):\(modifiedMs)"))` deterministically from `(size, modified_ms)` and only signal `signalEnumerator` when remote metadata actually changes—matching `explorer_cloud_mount.cpp`'s `v0.6.0` placeholder dirty-check!
   - `fetchContents(for itemIdentifier, version, request, completionHandler)` -> streams chunks via `meld_fs_read_range` (freeing each buffer with `meld_buffer_free`) into a temporary file URL passed to `completionHandler` (enables instant Finder `Spacebar` Quick Look on photos & videos).
   - `createItem(basedOn itemTemplate, fields, contents, options, request, completionHandler)`:
     - Reject `.DS_Store`, `._*`, `.Spotlight-V100`, `.Trashes` locally before network I/O (also enforced in `meld-storage::should_ignore_os_metadata_file`).
     - Upload contents via `meld_fs_write_file`.
   - `modifyItem` / `deleteItem` -> send `FsMutateRequest` (`rename` / `delete` / `mkdir`).

---

## 2. Bidirectional Drag-and-Drop (`Finder <-> Android App Window`)

### Mac -> Android App Window (Drag In)
1. Register `MeldStreamNSView` with `registerForDraggedTypes([.fileURL, .png, .string])`.
2. In `performDragOperation(_ sender: NSDraggingInfo) -> Bool`:
   - Upload dropped file bytes via `meld_fs_write_file` to `/storage/emulated/0/Download/OpenMeld/<filename>`, then post `{"type":"drag_drop_received_on_android","display_id":displayId,"remote_path":remotePath,"mime":mime,"x":streamX,"y":streamY}`.

### Android App -> Mac Desktop / Finder (Drag Out — Zero Pre-Write!)
1. When `drag_out_offer_from_android` control JSON arrives (`paths: [...]`), start an `NSDraggingSession` using **`NSFilePromiseProvider`** (do **not** pre-download files to `/tmp` before the user actually drops them!):
   ```swift
   let provider = NSFilePromiseProvider(fileType: UTType.data.identifier, delegate: self)
   provider.userInfo = ["serial": serial, "remotePath": remotePath]
   ```
2. In `filePromiseProvider(_:writePromiseTo url: URL, completionHandler:)`:
   - Stream the file directly into `url` using `meld_fs_read_range` so disk writes happen strictly at the user's chosen destination.

---

## 3. Quick Look Preview & Package Installer for `.apk / .apks / .apkm / .xapk`

1. Declare imported/exported `UTType`s in `Info.plist` for `apk`, `apks`, `apkm`, `xapk`.
2. In `OpenMeldQuickLook` (`QLPreviewProvider`), call `meld_inspect_package_json(fileURL.path)` (pure-Rust `crates/meld-apk`):
   - Renders package icon, app label, `packageName`, `versionName` (`versionCode`), `minSdk` / `targetSdk`, ABIs (`arm64-v8a`), SHA-256 V2/V3 signing certificate fingerprint, and color-coded permission risk table right inside Finder's `Spacebar` Quick Look preview.
3. Double-clicking opens `OpenMeld.app`'s native Package Installer sheet and calls `meld_install_package_json(engine, selectedSerial, fileURL.path)` to install single or split bundles + OBBs.
