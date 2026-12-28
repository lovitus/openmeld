# macOS Module 2: Finder Sidebar Mounting (`FileProvider`), Quick Look APK Preview & Bidirectional Drag-and-Drop

## 1. Finder Sidebar Integration (`NSFileProviderReplicatedExtension`)

On macOS 15+, `FileProvider.framework` mounts each connected Android phone/tablet directly into the **Finder sidebar** with cloud-free local LAN/USB streaming and Quick Look (`Spacebar`) support:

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
3. **Extension Callbacks**:
   - `enumerateItems(for observer, startingAt page)` -> calls `meld_fs_list_dir_json(engine, serial, path)`
   - `fetchContents(for itemIdentifier, version, request, completionHandler)` -> streams chunks via `meld_fs_read_range` into a temporary file URL and returns it to `completionHandler` (enables instant Finder `Spacebar` Quick Look on photos & videos!)
   - `createItem(basedOn itemTemplate, fields, contents, options, request, completionHandler)`:
     - Filter out `.DS_Store`, `._*`, `.Spotlight-V100`, `.Trashes` (already enforced inside `meld-storage::should_ignore_os_metadata_file`!)
     - Upload contents via `meld_fs_write_file`.
   - `modifyItem` / `deleteItem` -> send `FsMutateRequest` (`rename` / `delete` / `mkdir`).

---

## 2. Bidirectional Drag-and-Drop (`Finder <-> Android App Window`)

### Mac -> Android App Window (Drag In)
1. Register `MeldStreamNSView` with `registerForDraggedTypes([.fileURL])`.
2. In `performDragOperation(_ sender: NSDraggingInfo) -> Bool`:
   - Read dropped `NSURL`s, upload bytes via `meld_fs_write_file` to `/storage/emulated/0/Download/OpenMeld/<filename>`, and send `drag_drop_received_on_android` JSON control message.

### Android App -> Mac Desktop / Finder (Drag Out)
1. When `drag_out_offer_from_android` control JSON arrives (`paths: [...]`), show a compact draggable pill bar or start an `NSDraggingSession` using **`NSFilePromiseProvider`**:
   ```swift
   let provider = NSFilePromiseProvider(fileType: UTType.data.identifier, delegate: self)
   provider.userInfo = ["serial": serial, "remotePath": remotePath]
   ```
2. In `filePromiseProvider(_:writePromiseTo url: URL, completionHandler:)`:
   - Stream the file directly into `url` using `meld_fs_read_range`! Finder writes the file directly where the user dropped it without blocking the UI thread.

---

## 3. Quick Look Preview & Package Installer for `.apk / .apks / .apkm / .xapk`

1. Declare exported/imported `UTType`s in `Info.plist` for extensions `apk`, `apks`, `apkm`, `xapk`.
2. In `OpenMeldQuickLook` (`QLPreviewProvider`), call `meld_inspect_package_json(fileURL.path)`:
   - Renders package icon, app name, `packageName`, `versionName` (`versionCode`), `minSdk` / `targetSdk`, ABIs (`arm64-v8a`), SHA-256 certificate fingerprint, and color-coded permission risk table right inside Finder's `Spacebar` Quick Look window!
3. Double-clicking the package opens `OpenMeld.app`'s native Package Installer sheet and calls `meld_install_package_json(engine, selectedSerial, fileURL.path)` to install single or split bundles + OBBs.
