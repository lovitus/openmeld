use anyhow::{anyhow, Context, Result};
use bytes::{BufMut, Bytes, BytesMut};
use meld_apk::{inspect_package_file, PackageMetadata};
use meld_protocol::{
    ControlMessage, FastInputEvent, FrameType, FsEntry, UiNodeSummary, WireFrame,
};
use meld_storage::BoundedVfsCache;
use parking_lot::{Mutex, RwLock};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::process::Command;
use tokio::sync::{broadcast, mpsc, oneshot};

pub const DEFAULT_DAEMON_IPC_PORT: u16 = 27183;
pub const REMOTE_DEX_PATH: &str = "/data/local/tmp/openmeld-server.dex";
pub const SERVER_MAIN_CLASS: &str = "org.openmeld.server.OpenMeldServer";

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AdbDeviceInfo {
    pub serial: String,
    pub state: String, // "device" | "offline" | "unauthorized"
    pub model: String,
    pub product: String,
    pub transport_type: String, // "usb" | "wifi"
}

#[derive(Clone)]
pub struct AdbBridge {
    adb_path: PathBuf,
}

impl AdbBridge {
    pub fn discover(explicit_path: Option<PathBuf>) -> Self {
        if let Some(p) = explicit_path {
            if p.exists() {
                return Self { adb_path: p };
            }
        }
        if let Ok(exe) = std::env::current_exe() {
            if let Some(dir) = exe.parent() {
                let bundled = dir.join("Payload").join("platform-tools").join(if cfg!(windows) {
                    "adb.exe"
                } else {
                    "adb"
                });
                if bundled.exists() {
                    return Self { adb_path: bundled };
                }
            }
        }
        if let Ok(sdk) = std::env::var("ANDROID_HOME") {
            let candidate = PathBuf::from(sdk)
                .join("platform-tools")
                .join(if cfg!(windows) { "adb.exe" } else { "adb" });
            if candidate.exists() {
                return Self { adb_path: candidate };
            }
        }
        Self {
            adb_path: PathBuf::from(if cfg!(windows) { "adb.exe" } else { "adb" }),
        }
    }

    pub async fn run_adb(&self, serial: Option<&str>, args: &[&str]) -> Result<String> {
        let mut cmd = Command::new(&self.adb_path);
        #[cfg(windows)]
        {
            #[allow(unused_imports)]
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x08000000); // CREATE_NO_WINDOW
        }
        if let Some(s) = serial {
            cmd.arg("-s").arg(s);
        }
        cmd.args(args);
        cmd.stdout(Stdio::piped()).stderr(Stdio::piped());
        let out = cmd.output().await.context("failed to execute adb")?;
        if !out.status.success() {
            let err = String::from_utf8_lossy(&out.stderr);
            let stdout = String::from_utf8_lossy(&out.stdout);
            return Err(anyhow!("adb {:?} failed: {} {}", args, err.trim(), stdout.trim()));
        }
        Ok(String::from_utf8_lossy(&out.stdout).into_owned())
    }

    pub async fn list_devices(&self) -> Result<Vec<AdbDeviceInfo>> {
        let out = self.run_adb(None, &["devices", "-l"]).await?;
        let mut list = Vec::new();
        for line in out.lines().skip(1) {
            let line = line.trim();
            if line.is_empty() || line.starts_with('*') {
                continue;
            }
            let parts: Vec<&str> = line.split_whitespace().collect();
            if parts.len() < 2 {
                continue;
            }
            let serial = parts[0].to_string();
            let state = parts[1].to_string();
            let mut model = String::new();
            let mut product = String::new();
            for kv in &parts[2..] {
                if let Some(m) = kv.strip_prefix("model:") {
                    model = m.replace('_', " ");
                } else if let Some(p) = kv.strip_prefix("product:") {
                    product = p.to_string();
                }
            }
            let transport_type = if serial.contains(':') { "wifi" } else { "usb" }.to_string();
            list.push(AdbDeviceInfo {
                serial,
                state,
                model,
                product,
                transport_type,
            });
        }
        Ok(list)
    }

    pub async fn pair_wireless(&self, host_port: &str, pairing_code: &str) -> Result<String> {
        self.run_adb(None, &["pair", host_port, pairing_code]).await
    }

    pub async fn connect_wireless(&self, host_port: &str) -> Result<String> {
        self.run_adb(None, &["connect", host_port]).await
    }

    /// Clamps Android STREAM_MUSIC volume down to minimum audible level (1 / 15) before audio verification.
    pub async fn enforce_minimum_safe_volume(&self, serial: &str) -> Result<()> {
        // Android cmd media_session volume --stream 3 --set 1 (STREAM_MUSIC = 3)
        let _ = self
            .run_adb(
                Some(serial),
                &["shell", "cmd media_session volume --stream 3 --set 1 || media volume --stream 3 --set 1"],
            )
            .await;
        Ok(())
    }

    /// Deploys `openmeld-server.dex` (and optionally `openmeld-helper.apk`), starts the UID 2000 server,
    /// and sets up an `adb forward` local port to `localabstract:openmeld`.
    pub async fn bootstrap_device_server(
        &self,
        serial: &str,
        dex_local_path: &Path,
        apk_local_path: Option<&Path>,
        lan_listen_port: u16,
    ) -> Result<u16> {
        if !dex_local_path.exists() {
            return Err(anyhow!("server DEX missing at {:?}", dex_local_path));
        }
        let dex_str = dex_local_path
            .to_str()
            .ok_or_else(|| anyhow!("invalid dex path"))?;
        self.run_adb(Some(serial), &["push", dex_str, REMOTE_DEX_PATH])
            .await?;

        if let Some(apk) = apk_local_path {
            if apk.exists() {
                let ver_check = self
                    .run_adb(
                        Some(serial),
                        &["shell", "dumpsys package org.openmeld.helper 2>/dev/null | grep versionName || true"],
                    )
                    .await
                    .unwrap_or_default();
                if !ver_check.contains("versionName=0.2.1") {
                    if let Some(apk_str) = apk.to_str() {
                        if self.run_adb(Some(serial), &["install", "-r", "-g", apk_str]).await.is_err() {
                            // Handle signature rotation from older ephemeral CI debug keystores cleanly
                            let _ = self.run_adb(Some(serial), &["uninstall", "org.openmeld.helper"]).await;
                            let _ = self.run_adb(Some(serial), &["install", "-r", "-g", apk_str]).await;
                        }
                    }
                }
            }
        }

        // Kill stale server instance in an isolated shell using [o]rg regex so pkill never matches its own subshell
        let _ = self
            .run_adb(
                Some(serial),
                &["shell", "pkill -f '[o]rg.openmeld.server.OpenMeldServer' >/dev/null 2>&1 || true"],
            )
            .await;

        let launch_cmd = format!(
            "CLASSPATH={REMOTE_DEX_PATH} nohup app_process / {SERVER_MAIN_CLASS} --port {lan_listen_port} >/data/local/tmp/openmeld-server.log 2>&1 </dev/null &"
        );
        self.run_adb(Some(serial), &["shell", &launch_cmd]).await?;

        // Start helper foreground/binding receiver if installed
        let _ = self
            .run_adb(
                Some(serial),
                &[
                    "shell",
                    "am startservice -n org.openmeld.helper/.MeldBridgeService >/dev/null 2>&1 || true",
                ],
            )
            .await;

        tokio::time::sleep(Duration::from_millis(350)).await;

        let fwd_out = self
            .run_adb(Some(serial), &["forward", "tcp:0", "localabstract:openmeld"])
            .await?;
        let port: u16 = fwd_out
            .trim()
            .parse()
            .with_context(|| format!("unexpected adb forward port output: {}", fwd_out.trim()))?;
        Ok(port)
    }

    /// Installs single `.apk` or split `.apks / .apkm / .xapk` packages via `pm install-create / install-write / install-commit`.
    pub async fn install_package_bundle(&self, serial: &str, path: &Path) -> Result<PackageMetadata> {
        let meta = inspect_package_file(path)?;
        let ext = path
            .extension()
            .and_then(|s| s.to_str())
            .unwrap_or("apk")
            .to_ascii_lowercase();

        if ext == "apk" {
            let p_str = path.to_str().ok_or_else(|| anyhow!("invalid path"))?;
            self.run_adb(Some(serial), &["install", "-r", p_str]).await?;
            return Ok(meta);
        }

        // Split bundle installation
        let temp_dir = std::env::temp_dir().join(format!("openmeld_pkg_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&temp_dir);
        std::fs::create_dir_all(&temp_dir)?;

        let mut split_paths = Vec::new();
        let mut obb_paths = Vec::new();
        {
            let f = std::fs::File::open(path)?;
            let mut archive = zip::ZipArchive::new(f)?;
            for i in 0..archive.len() {
                let mut entry = archive.by_index(i)?;
                let raw_name = entry.name().replace('\\', "/");
                let safe_name = raw_name.rsplit('/').next().unwrap_or("part.bin").to_string();
                if raw_name.ends_with(".apk") {
                    let out_p = temp_dir.join(&safe_name);
                    let mut out_f = std::fs::File::create(&out_p)?;
                    std::io::copy(&mut entry, &mut out_f)?;
                    split_paths.push(out_p);
                } else if raw_name.ends_with(".obb") {
                    let out_p = temp_dir.join(&safe_name);
                    let mut out_f = std::fs::File::create(&out_p)?;
                    std::io::copy(&mut entry, &mut out_f)?;
                    obb_paths.push((safe_name, out_p));
                }
            }
        }

        let total_apk_size: u64 = split_paths
            .iter()
            .filter_map(|p| std::fs::metadata(p).ok().map(|m| m.len()))
            .sum();
        let create_out = self
            .run_adb(
                Some(serial),
                &["shell", &format!("pm install-create -S {total_apk_size}")],
            )
            .await?;
        let session_id = create_out
            .split('[')
            .nth(1)
            .and_then(|s| s.split(']').next())
            .ok_or_else(|| anyhow!("failed to parse pm install session: {create_out}"))?
            .trim()
            .to_string();

        for (idx, sp) in split_paths.iter().enumerate() {
            let sz = std::fs::metadata(sp)?.len();
            let remote_tmp = format!("/data/local/tmp/openmeld_split_{idx}.apk");
            self.run_adb(Some(serial), &["push", sp.to_str().unwrap(), &remote_tmp])
                .await?;
            self.run_adb(
                Some(serial),
                &[
                    "shell",
                    &format!("pm install-write -S {sz} {session_id} split_{idx}.apk {remote_tmp} && rm -f {remote_tmp}"),
                ],
            )
            .await?;
        }

        self.run_adb(
            Some(serial),
            &["shell", &format!("pm install-commit {session_id}")],
        )
        .await?;

        if !obb_paths.is_empty() && !meta.package_name.is_empty() {
            let obb_dir = format!("/sdcard/Android/obb/{}", meta.package_name);
            let _ = self
                .run_adb(Some(serial), &["shell", &format!("mkdir -p {obb_dir}")])
                .await;
            for (obb_name, obb_local) in &obb_paths {
                let _ = self
                    .run_adb(
                        Some(serial),
                        &["push", obb_local.to_str().unwrap(), &format!("{obb_dir}/{obb_name}")],
                    )
                    .await;
            }
        }

        let _ = std::fs::remove_dir_all(&temp_dir);
        Ok(meta)
    }
}

#[derive(Debug, Clone)]
pub enum SessionEvent {
    Control(ControlMessage),
    VideoFrame(Bytes),
    AudioFrame(Bytes),
    CameraFrame(Bytes),
    WidgetFrame(Bytes),
    Disconnected(String),
}

pub struct MeldSession {
    pub serial: String,
    pub device_hello: RwLock<Option<ControlMessage>>,
    pub mounted_sync_root: RwLock<Option<PathBuf>>,
    pub vfs_cache: Arc<BoundedVfsCache>,
    tx_writer: mpsc::Sender<WireFrame>,
    event_bus: broadcast::Sender<SessionEvent>,
    next_req_id: AtomicU64,
    pending_control: Arc<Mutex<HashMap<u64, oneshot::Sender<ControlMessage>>>>,
    pending_chunks: Arc<Mutex<HashMap<u64, mpsc::Sender<Bytes>>>>,
    connected: Arc<AtomicBool>,
    last_clipboard_sha256: Mutex<String>,
}

impl MeldSession {
    pub async fn connect_tcp(serial: String, addr: &str, client_platform: &str) -> Result<Arc<Self>> {
        let mut last_err = None;
        let mut stream_opt = None;
        for _ in 0..8 {
            match TcpStream::connect(addr).await {
                Ok(s) => {
                    let _ = s.set_nodelay(true);
                    stream_opt = Some(s);
                    break;
                }
                Err(e) => {
                    last_err = Some(e);
                    tokio::time::sleep(Duration::from_millis(200)).await;
                }
            }
        }
        let stream = stream_opt
            .ok_or_else(|| anyhow!("failed to connect to {addr}: {:?}", last_err))?;
        let (mut reader, mut writer) = stream.into_split();

        let (tx_writer, mut rx_writer) = mpsc::channel::<WireFrame>(512);
        let (event_bus, _) = broadcast::channel::<SessionEvent>(512);
        let pending_control: Arc<Mutex<HashMap<u64, oneshot::Sender<ControlMessage>>>> =
            Arc::new(Mutex::new(HashMap::new()));
        let pending_chunks: Arc<Mutex<HashMap<u64, mpsc::Sender<Bytes>>>> =
            Arc::new(Mutex::new(HashMap::new()));
        let connected = Arc::new(AtomicBool::new(true));

        let session = Arc::new(Self {
            serial,
            device_hello: RwLock::new(None),
            mounted_sync_root: RwLock::new(None),
            vfs_cache: Arc::new(BoundedVfsCache::new(32 * 1024 * 1024, Duration::from_secs(15))),
            tx_writer: tx_writer.clone(),
            event_bus: event_bus.clone(),
            next_req_id: AtomicU64::new(1),
            pending_control: pending_control.clone(),
            pending_chunks: pending_chunks.clone(),
            connected: connected.clone(),
            last_clipboard_sha256: Mutex::new(String::new()),
        });

        // Writer loop
        let connected_w = connected.clone();
        tokio::spawn(async move {
            while let Some(frame) = rx_writer.recv().await {
                if frame.write_to(&mut writer).await.is_err() {
                    break;
                }
            }
            connected_w.store(false, Ordering::SeqCst);
        });

        // Reader loop
        let session_r = session.clone();
        tokio::spawn(async move {
            loop {
                match WireFrame::read_from(&mut reader).await {
                    Ok(frame) => match frame.frame_type {
                        FrameType::Ping => {
                            let _ = session_r
                                .tx_writer
                                .try_send(WireFrame {
                                    frame_type: FrameType::Pong,
                                    payload: frame.payload,
                                });
                        }
                        FrameType::Pong => {}
                        FrameType::VideoH264 => {
                            let _ = session_r
                                .event_bus
                                .send(SessionEvent::VideoFrame(frame.payload));
                        }
                        FrameType::AudioPcm => {
                            let _ = session_r
                                .event_bus
                                .send(SessionEvent::AudioFrame(frame.payload));
                        }
                        FrameType::CameraH264 => {
                            let _ = session_r
                                .event_bus
                                .send(SessionEvent::CameraFrame(frame.payload));
                        }
                        FrameType::WidgetFrame => {
                            let _ = session_r
                                .event_bus
                                .send(SessionEvent::WidgetFrame(frame.payload));
                        }
                        FrameType::FileChunk => {
                            if frame.payload.len() >= 17 {
                                let req_id = u64::from_be_bytes(
                                    frame.payload[0..8].try_into().unwrap_or([0; 8]),
                                );
                                let eof = frame.payload[16] != 0;
                                let chunk = frame.payload.slice(17..);
                                let sender = {
                                    let mut map = session_r.pending_chunks.lock();
                                    if eof {
                                        map.remove(&req_id)
                                    } else {
                                        map.get(&req_id).cloned()
                                    }
                                };
                                if let Some(tx) = sender {
                                    let _ = tx.send(chunk).await;
                                }
                            }
                        }
                        FrameType::ControlJson => {
                            if let Ok(msg) = serde_json::from_slice::<ControlMessage>(&frame.payload)
                            {
                                if matches!(msg, ControlMessage::DeviceHello { .. }) {
                                    *session_r.device_hello.write() = Some(msg.clone());
                                }
                                if let Some(req_id) = extract_response_req_id(&msg) {
                                    if let Some(waiter) = session_r.pending_control.lock().remove(&req_id)
                                    {
                                        let _ = waiter.send(msg);
                                        continue;
                                    }
                                }
                                let _ = session_r.event_bus.send(SessionEvent::Control(msg));
                            }
                        }
                        FrameType::InputFast => {}
                    },
                    Err(e) => {
                        session_r.connected.store(false, Ordering::SeqCst);
                        session_r.pending_control.lock().clear();
                        session_r.pending_chunks.lock().clear();
                        let _ = session_r
                            .event_bus
                            .send(SessionEvent::Disconnected(e.to_string()));
                        break;
                    }
                }
            }
        });

        // Send DesktopHello immediately
        session
            .send_control(&ControlMessage::DesktopHello {
                client_name: "OpenMeld Desktop".to_string(),
                platform: client_platform.to_string(),
                protocol_version: 1,
                auth_token: None,
            })
            .await?;

        Ok(session)
    }

    pub fn is_connected(&self) -> bool {
        self.connected.load(Ordering::SeqCst)
    }

    pub fn subscribe(&self) -> broadcast::Receiver<SessionEvent> {
        self.event_bus.subscribe()
    }

    pub fn next_id(&self) -> u64 {
        self.next_req_id.fetch_add(1, Ordering::Relaxed)
    }

    pub async fn send_control(&self, msg: &ControlMessage) -> Result<()> {
        let frame = WireFrame::control(msg)?;
        self.tx_writer
            .send(frame)
            .await
            .map_err(|_| anyhow!("session writer closed"))
    }

    pub fn send_fast_input(&self, ev: FastInputEvent) -> Result<()> {
        let frame = ev.to_wire_frame();
        self.tx_writer
            .try_send(frame)
            .map_err(|_| anyhow!("fast input queue full or closed"))
    }

    pub async fn set_clipboard_dedup(
        &self,
        mime: &str,
        text: Option<String>,
        image_png_b64: Option<String>,
        sha256: String,
    ) -> Result<bool> {
        {
            let mut last = self.last_clipboard_sha256.lock();
            if *last == sha256 {
                return Ok(false);
            }
            *last = sha256.clone();
        }
        self.send_control(&ControlMessage::ClipboardUpdate {
            mime: mime.to_string(),
            text,
            image_png_b64,
            sha256,
        })
        .await?;
        Ok(true)
    }

    pub async fn request_control(
        &self,
        req_id: u64,
        msg: ControlMessage,
        timeout: Duration,
    ) -> Result<ControlMessage> {
        let (tx, rx) = oneshot::channel();
        self.pending_control.lock().insert(req_id, tx);
        if let Err(e) = self.send_control(&msg).await {
            self.pending_control.lock().remove(&req_id);
            return Err(e);
        }
        match tokio::time::timeout(timeout, rx).await {
            Ok(Ok(resp)) => Ok(resp),
            Ok(Err(_)) => Err(anyhow!("session disconnected while awaiting response")),
            Err(_) => {
                self.pending_control.lock().remove(&req_id);
                Err(anyhow!("RPC request {req_id} timed out"))
            }
        }
    }

    pub async fn fs_list_dir(&self, path: &str) -> Result<Vec<FsEntry>> {
        if let Some(cached) = self.vfs_cache.get_dir(path) {
            return Ok(cached);
        }
        let req_id = self.next_id();
        let resp = self
            .request_control(
                req_id,
                ControlMessage::FsListDirRequest {
                    req_id,
                    path: path.to_string(),
                },
                Duration::from_secs(10),
            )
            .await?;
        match resp {
            ControlMessage::FsListDirResponse { entries, error, .. } => {
                if let Some(err) = error {
                    return Err(anyhow!(err));
                }
                self.vfs_cache.put_dir(path.to_string(), entries.clone());
                Ok(entries)
            }
            other => Err(anyhow!("unexpected response: {other:?}")),
        }
    }

    pub async fn fs_read_range(&self, path: &str, offset: u64, length: u32) -> Result<Bytes> {
        if let Some(cached) = self.vfs_cache.get_block(path, offset) {
            if cached.len() == length as usize {
                return Ok(cached);
            }
        }
        let req_id = self.next_id();
        let (tx, mut rx) = mpsc::channel::<Bytes>(32);
        self.pending_chunks.lock().insert(req_id, tx);
        self.send_control(&ControlMessage::FsReadRangeRequest {
            req_id,
            path: path.to_string(),
            offset,
            length,
        })
        .await?;

        let mut out = BytesMut::with_capacity(length as usize);
        let collect = async {
            while let Some(chunk) = rx.recv().await {
                out.extend_from_slice(&chunk);
            }
        };
        let _ = tokio::time::timeout(Duration::from_secs(20), collect).await;
        self.pending_chunks.lock().remove(&req_id);
        let bytes = out.freeze();
        self.vfs_cache.put_block(path.to_string(), offset, bytes.clone());
        Ok(bytes)
    }

    pub async fn fs_write_file(&self, remote_path: &str, data: &[u8]) -> Result<()> {
        let fname = remote_path.rsplit('/').next().unwrap_or(remote_path);
        if meld_storage::should_ignore_os_metadata_file(fname) {
            return Ok(());
        }
        let req_id = self.next_id();
        let (tx, rx) = oneshot::channel();
        self.pending_control.lock().insert(req_id, tx);

        self.send_control(&ControlMessage::FsWriteBegin {
            req_id,
            path: remote_path.to_string(),
            truncate: true,
        })
        .await?;

        const CHUNK_SZ: usize = 256 * 1024;
        let mut offset = 0usize;
        if data.is_empty() {
            let mut buf = BytesMut::with_capacity(17);
            buf.put_u64(req_id);
            buf.put_u64(0);
            buf.put_u8(1);
            self.tx_writer
                .send(WireFrame {
                    frame_type: FrameType::FileChunk,
                    payload: buf.freeze(),
                })
                .await?;
        } else {
            while offset < data.len() {
                let end = (offset + CHUNK_SZ).min(data.len());
                let eof = if end >= data.len() { 1u8 } else { 0u8 };
                let mut buf = BytesMut::with_capacity(17 + (end - offset));
                buf.put_u64(req_id);
                buf.put_u64(offset as u64);
                buf.put_u8(eof);
                buf.extend_from_slice(&data[offset..end]);
                self.tx_writer
                    .send(WireFrame {
                        frame_type: FrameType::FileChunk,
                        payload: buf.freeze(),
                    })
                    .await?;
                offset = end;
            }
        }

        self.vfs_cache.invalidate_path(remote_path);
        match tokio::time::timeout(Duration::from_secs(30), rx).await {
            Ok(Ok(ControlMessage::FsWriteAck { error: Some(e), .. })) => Err(anyhow!(e)),
            Ok(Ok(_)) => Ok(()),
            _ => {
                self.pending_control.lock().remove(&req_id);
                Err(anyhow!("fs_write_file timed out"))
            }
        }
    }

    pub async fn mcp_observe(
        &self,
        include_screenshot: bool,
    ) -> Result<(i32, i32, String, Vec<UiNodeSummary>, Vec<String>, Vec<String>, Option<String>)> {
        let req_id = self.next_id();
        let resp = self
            .request_control(
                req_id,
                ControlMessage::McpObserveRequest {
                    req_id,
                    include_screenshot,
                },
                Duration::from_secs(12),
            )
            .await?;
        match resp {
            ControlMessage::McpObserveResponse {
                display_width,
                display_height,
                foreground_package,
                elements,
                flashed_toasts,
                app_notifications,
                screenshot_png_b64,
                ..
            } => Ok((
                display_width,
                display_height,
                foreground_package,
                elements,
                flashed_toasts,
                app_notifications,
                screenshot_png_b64,
            )),
            other => Err(anyhow!("unexpected MCP observe response: {other:?}")),
        }
    }
}

fn extract_response_req_id(msg: &ControlMessage) -> Option<u64> {
    match msg {
        ControlMessage::FsListDirResponse { req_id, .. }
        | ControlMessage::FsWriteAck { req_id, .. }
        | ControlMessage::FsMutateResponse { req_id, .. }
        | ControlMessage::FsThumbnailResponse { req_id, .. }
        | ControlMessage::StorageAnalyzeResponse { req_id, .. }
        | ControlMessage::McpObserveResponse { req_id, .. } => Some(*req_id),
        _ => None,
    }
}

/// Local IPC JSON-line RPC server (`127.0.0.1:27183`) allowing `openmeld-mcp-server` to drive
/// the currently active desktop session and obtain the mounted File Explorer / Finder SyncRoot path.
#[derive(Debug, Serialize, Deserialize)]
#[serde(tag = "op", rename_all = "snake_case")]
pub enum DaemonIpcRequest {
    ListSessions,
    GetMountedFilesPath { serial: Option<String> },
    Observe { serial: Option<String>, include_screenshot: bool },
    Tap { serial: Option<String>, x: f32, y: f32 },
    Swipe { serial: Option<String>, x1: f32, y1: f32, x2: f32, y2: f32, duration_ms: u64 },
    TypeText { serial: Option<String>, text: String },
    PressKey { serial: Option<String>, keycode: i32 },
    LaunchApp { serial: Option<String>, package_name: String },
    ListApps { serial: Option<String> },
}

pub async fn start_daemon_ipc_listener(
    sessions: Arc<RwLock<HashMap<String, Arc<MeldSession>>>>,
    port: u16,
) -> Result<()> {
    let listener = TcpListener::bind(("127.0.0.1", port)).await?;
    tokio::spawn(async move {
        while let Ok((mut sock, _)) = listener.accept().await {
            let sessions_c = sessions.clone();
            tokio::spawn(async move {
                let mut len_buf = [0u8; 4];
                while sock.read_exact(&mut len_buf).await.is_ok() {
                    let len = u32::from_be_bytes(len_buf) as usize;
                    if len > 8 * 1024 * 1024 {
                        break;
                    }
                    let mut body = vec![0u8; len];
                    if sock.read_exact(&mut body).await.is_err() {
                        break;
                    }
                    let resp_json = match serde_json::from_slice::<DaemonIpcRequest>(&body) {
                        Ok(req) => handle_daemon_ipc_request(&sessions_c, req).await,
                        Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
                    };
                    let out = serde_json::to_vec(&resp_json).unwrap_or_default();
                    let _ = sock.write_all(&(out.len() as u32).to_be_bytes()).await;
                    let _ = sock.write_all(&out).await;
                }
            });
        }
    });
    Ok(())
}

fn pick_session(
    sessions: &RwLock<HashMap<String, Arc<MeldSession>>>,
    serial: Option<&str>,
) -> Option<Arc<MeldSession>> {
    let map = sessions.read();
    if let Some(s) = serial {
        map.get(s).cloned()
    } else {
        map.values().find(|sess| sess.is_connected()).cloned()
    }
}

pub async fn execute_ipc_on_single_session(
    sess: Arc<MeldSession>,
    req: DaemonIpcRequest,
) -> serde_json::Value {
    let mut map = HashMap::new();
    map.insert(sess.serial.clone(), sess);
    let rw = RwLock::new(map);
    handle_daemon_ipc_request(&rw, req).await
}

async fn handle_daemon_ipc_request(
    sessions: &RwLock<HashMap<String, Arc<MeldSession>>>,
    req: DaemonIpcRequest,
) -> serde_json::Value {
    match req {
        DaemonIpcRequest::ListSessions => {
            let list: Vec<serde_json::Value> = sessions
                .read()
                .values()
                .map(|s| {
                    serde_json::json!({
                        "serial": s.serial,
                        "connected": s.is_connected(),
                        "device": *s.device_hello.read(),
                        "mounted_path": *s.mounted_sync_root.read(),
                    })
                })
                .collect();
            serde_json::json!({"ok": true, "sessions": list})
        }
        DaemonIpcRequest::GetMountedFilesPath { serial } => {
            if let Some(sess) = pick_session(sessions, serial.as_deref()) {
                let path = sess.mounted_sync_root.read().clone();
                serde_json::json!({"ok": true, "serial": sess.serial, "mounted_path": path})
            } else {
                serde_json::json!({"ok": false, "error": "no active Android session"})
            }
        }
        DaemonIpcRequest::Observe { serial, include_screenshot } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            match sess.mcp_observe(include_screenshot).await {
                Ok((w, h, pkg, elems, toasts, notifs, shot)) => serde_json::json!({
                    "ok": true,
                    "serial": sess.serial,
                    "display_width": w,
                    "display_height": h,
                    "foreground_package": pkg,
                    "elements": elems,
                    "flashed_toasts": toasts,
                    "app_notifications": notifs,
                    "screenshot_png_b64": shot,
                }),
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::Tap { serial, x, y } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            let _ = sess.send_fast_input(FastInputEvent {
                kind: 0,
                display_id: 0,
                action: 0,
                pointer_count: 1,
                x1: x,
                y1: y,
                x2: 0.0,
                y2: 0.0,
                scroll_x: 0.0,
                scroll_y: 0.0,
                keycode: 0,
                meta_state: 0,
            });
            tokio::time::sleep(Duration::from_millis(40)).await;
            let _ = sess.send_fast_input(FastInputEvent {
                kind: 0,
                display_id: 0,
                action: 1,
                pointer_count: 1,
                x1: x,
                y1: y,
                x2: 0.0,
                y2: 0.0,
                scroll_x: 0.0,
                scroll_y: 0.0,
                keycode: 0,
                meta_state: 0,
            });
            tokio::time::sleep(Duration::from_millis(300)).await;
            Box::pin(handle_daemon_ipc_request(
                sessions,
                DaemonIpcRequest::Observe {
                    serial: Some(sess.serial.clone()),
                    include_screenshot: false,
                },
            ))
            .await
        }
        DaemonIpcRequest::Swipe { serial, x1, y1, x2, y2, duration_ms } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            let steps = ((duration_ms / 16).clamp(4, 40)) as usize;
            let _ = sess.send_fast_input(FastInputEvent {
                kind: 0,
                display_id: 0,
                action: 0,
                pointer_count: 1,
                x1,
                y1,
                x2: 0.0,
                y2: 0.0,
                scroll_x: 0.0,
                scroll_y: 0.0,
                keycode: 0,
                meta_state: 0,
            });
            for i in 1..=steps {
                let t = (i as f32) / (steps as f32);
                let _ = sess.send_fast_input(FastInputEvent {
                    kind: 0,
                    display_id: 0,
                    action: 2,
                    pointer_count: 1,
                    x1: x1 + (x2 - x1) * t,
                    y1: y1 + (y2 - y1) * t,
                    x2: 0.0,
                    y2: 0.0,
                    scroll_x: 0.0,
                    scroll_y: 0.0,
                    keycode: 0,
                    meta_state: 0,
                });
                tokio::time::sleep(Duration::from_millis(16)).await;
            }
            let _ = sess.send_fast_input(FastInputEvent {
                kind: 0,
                display_id: 0,
                action: 1,
                pointer_count: 1,
                x1: x2,
                y1: y2,
                x2: 0.0,
                y2: 0.0,
                scroll_x: 0.0,
                scroll_y: 0.0,
                keycode: 0,
                meta_state: 0,
            });
            tokio::time::sleep(Duration::from_millis(350)).await;
            Box::pin(handle_daemon_ipc_request(
                sessions,
                DaemonIpcRequest::Observe {
                    serial: Some(sess.serial.clone()),
                    include_screenshot: false,
                },
            ))
            .await
        }
        DaemonIpcRequest::TypeText { serial, text } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            let _ = sess
                .send_control(&ControlMessage::ImeCommitText {
                    display_id: 0,
                    text,
                })
                .await;
            tokio::time::sleep(Duration::from_millis(250)).await;
            Box::pin(handle_daemon_ipc_request(
                sessions,
                DaemonIpcRequest::Observe {
                    serial: Some(sess.serial.clone()),
                    include_screenshot: false,
                },
            ))
            .await
        }
        DaemonIpcRequest::PressKey { serial, keycode } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            for action in [0u8, 1u8] {
                let _ = sess.send_fast_input(FastInputEvent {
                    kind: 2,
                    display_id: 0,
                    action,
                    pointer_count: 0,
                    x1: 0.0,
                    y1: 0.0,
                    x2: 0.0,
                    y2: 0.0,
                    scroll_x: 0.0,
                    scroll_y: 0.0,
                    keycode,
                    meta_state: 0,
                });
            }
            tokio::time::sleep(Duration::from_millis(300)).await;
            Box::pin(handle_daemon_ipc_request(
                sessions,
                DaemonIpcRequest::Observe {
                    serial: Some(sess.serial.clone()),
                    include_screenshot: false,
                },
            ))
            .await
        }
        DaemonIpcRequest::LaunchApp { serial, package_name } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            let _ = sess
                .send_control(&ControlMessage::LaunchApp {
                    package_name,
                    in_meld_window: false,
                    width: 0,
                    height: 0,
                    dpi: 0,
                })
                .await;
            tokio::time::sleep(Duration::from_millis(600)).await;
            Box::pin(handle_daemon_ipc_request(
                sessions,
                DaemonIpcRequest::Observe {
                    serial: Some(sess.serial.clone()),
                    include_screenshot: false,
                },
            ))
            .await
        }
        DaemonIpcRequest::ListApps { serial } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            let mut rx = sess.subscribe();
            let _ = sess
                .send_control(&ControlMessage::ListAppsRequest {
                    include_icons: false,
                })
                .await;
            let wait = tokio::time::timeout(Duration::from_secs(8), async move {
                while let Ok(ev) = rx.recv().await {
                    if let SessionEvent::Control(ControlMessage::ListAppsResponse { apps }) = ev {
                        return Some(apps);
                    }
                }
                None
            })
            .await;
            match wait {
                Ok(Some(apps)) => serde_json::json!({"ok": true, "apps": apps}),
                _ => serde_json::json!({"ok": false, "error": "timed out listing apps"}),
            }
        }
    }
}
