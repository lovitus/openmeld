use anyhow::{anyhow, Context, Result};
use bytes::{BufMut, Bytes, BytesMut};
use meld_apk::{inspect_package_file, PackageMetadata};
use meld_protocol::{
    AppEntry, CallAudioFrameHeader, ControlMessage, FastInputEvent, FrameType, FsEntry,
    UiNodeSummary, WireFrame,
};
use meld_storage::BoundedVfsCache;
use parking_lot::{Mutex, RwLock};
use rand::Rng;
use serde::{Deserialize, Serialize};
use std::collections::{BTreeSet, HashMap};
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::process::Command;
use tokio::sync::{broadcast, mpsc, oneshot};

pub const DEFAULT_DAEMON_IPC_PORT: u16 = 27183;
pub const DEFAULT_ADB_SERVER_PORT: u16 = 5037;
pub const REMOTE_DEX_PATH: &str = "/data/local/tmp/openmeld-server.dex";
pub const SERVER_MAIN_CLASS: &str = "org.openmeld.server.OpenMeldServer";
pub const HELPER_EXPECTED_VERSION_NAME: &str = "0.3.1";

fn default_swipe_duration_ms() -> u64 {
    300
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct AdbDeviceInfo {
    pub serial: String,
    pub state: String, // "device" | "offline" | "unauthorized"
    pub model: String,
    pub product: String,
    pub transport_type: String, // "usb" | "wifi"
}

/// Android Studio Wi-Fi ADB QR Pairing Payload (`WIFI:T:ADB;S:studio-<8HEX>;P:<10CHARS>;;`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct WirelessAdbQrPayload {
    pub ssid: String,
    pub password: String,
    pub qr_payload: String,
}

impl WirelessAdbQrPayload {
    pub const PASSWORD_ALPHABET: &'static [u8; 32] = b"abcdefghijkmnpqrstuvwxyz23456789";

    pub fn generate() -> Self {
        let mut rng = rand::thread_rng();
        let rand_bytes: [u8; 4] = rng.gen();
        let ssid = format!(
            "studio-{:02X}{:02X}{:02X}{:02X}",
            rand_bytes[0], rand_bytes[1], rand_bytes[2], rand_bytes[3]
        );
        let password: String = (0..10)
            .map(|_| {
                let idx = rng.gen_range(0..Self::PASSWORD_ALPHABET.len());
                Self::PASSWORD_ALPHABET[idx] as char
            })
            .collect();
        let qr_payload = format!("WIFI:T:ADB;S:{ssid};P:{password};;");
        Self {
            ssid,
            password,
            qr_payload,
        }
    }
}

/// Parses lines from either `host:devices-l` (ADB TCP smart-socket) or `adb devices -l` (CLI stdout).
pub fn parse_adb_devices_l(out: &str) -> Vec<AdbDeviceInfo> {
    let mut list = Vec::new();
    for raw_line in out.lines() {
        let line = raw_line.trim();
        if line.is_empty() || line.starts_with('*') || line.starts_with("List of devices") {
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
        let transport_type = if serial.contains(':') || serial.contains("._adb-tls-") {
            "wifi"
        } else {
            "usb"
        }
        .to_string();
        list.push(AdbDeviceInfo {
            serial,
            state,
            model,
            product,
            transport_type,
        });
    }
    list
}

fn resolve_adb_server_addr() -> String {
    if let Ok(sock) = std::env::var("ADB_SERVER_SOCKET") {
        if let Some(addr) = sock.strip_prefix("tcp:") {
            if !addr.is_empty() {
                return addr.to_string();
            }
        }
    }
    let port: u16 = std::env::var("ANDROID_ADB_SERVER_PORT")
        .ok()
        .and_then(|p| p.parse().ok())
        .unwrap_or(DEFAULT_ADB_SERVER_PORT);
    format!("127.0.0.1:{port}")
}

async fn connect_adb_smart_socket() -> Result<TcpStream> {
    let addr = resolve_adb_server_addr();
    let stream = tokio::time::timeout(Duration::from_millis(350), TcpStream::connect(&addr))
        .await
        .with_context(|| format!("ADB smart-socket connect timeout ({addr})"))?
        .with_context(|| format!("failed to connect to ADB server ({addr})"))?;
    let _ = stream.set_nodelay(true);
    Ok(stream)
}

async fn adb_smart_read_len_string(stream: &mut TcpStream) -> Result<String> {
    let mut len_hex = [0u8; 4];
    stream.read_exact(&mut len_hex).await?;
    let hex_str = std::str::from_utf8(&len_hex).context("invalid ADB hex length header")?;
    let len = usize::from_str_radix(hex_str, 16).context("invalid ADB hex length digits")?;
    if len > 4 * 1024 * 1024 {
        return Err(anyhow!("ADB smart-socket payload too large ({len} bytes)"));
    }
    let mut buf = vec![0u8; len];
    if len > 0 {
        stream.read_exact(&mut buf).await?;
    }
    Ok(String::from_utf8_lossy(&buf).into_owned())
}

async fn adb_smart_read_status(stream: &mut TcpStream) -> Result<()> {
    let mut status = [0u8; 4];
    stream.read_exact(&mut status).await?;
    if &status == b"OKAY" {
        Ok(())
    } else if &status == b"FAIL" {
        let msg = adb_smart_read_len_string(stream)
            .await
            .unwrap_or_else(|_| "unknown error".to_string());
        Err(anyhow!("ADB smart-socket FAIL: {msg}"))
    } else {
        Err(anyhow!(
            "unexpected ADB smart-socket status: {:?}",
            String::from_utf8_lossy(&status)
        ))
    }
}

async fn adb_smart_request(stream: &mut TcpStream, service: &str) -> Result<()> {
    let framed = format!("{:04x}{service}", service.len());
    stream.write_all(framed.as_bytes()).await?;
    adb_smart_read_status(stream).await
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
            return Err(anyhow!(
                "adb {:?} failed: {} {}",
                args,
                err.trim(),
                stdout.trim()
            ));
        }
        Ok(String::from_utf8_lossy(&out.stdout).into_owned())
    }

    /// Native ADB TCP smart-socket (`127.0.0.1:5037`) `host:devices-l` query (`<2ms`, zero process spawn).
    pub async fn list_devices_smart_socket(&self) -> Result<Vec<AdbDeviceInfo>> {
        let mut stream = connect_adb_smart_socket().await?;
        adb_smart_request(&mut stream, "host:devices-l").await?;
        let text = adb_smart_read_len_string(&mut stream).await?;
        Ok(parse_adb_devices_l(&text))
    }

    /// Queries ADB server protocol version via `host:version` TCP smart-socket.
    pub async fn smart_host_version(&self) -> Result<u32> {
        let mut stream = connect_adb_smart_socket().await?;
        adb_smart_request(&mut stream, "host:version").await?;
        let hex_ver = adb_smart_read_len_string(&mut stream).await?;
        u32::from_str_radix(hex_ver.trim(), 16).context("invalid host:version hex reply")
    }

    /// Sets up an ADB port forward (`tcp:0 -> <remote_spec>`) over the `127.0.0.1:5037` smart-socket.
    pub async fn smart_forward_port(&self, serial: &str, remote_spec: &str) -> Result<u16> {
        let mut stream = connect_adb_smart_socket().await?;
        let req = format!("host-serial:{serial}:forward:tcp:0;{remote_spec}");
        adb_smart_request(&mut stream, &req).await?;
        adb_smart_read_status(&mut stream).await?;
        let port_str = adb_smart_read_len_string(&mut stream).await?;
        port_str
            .trim()
            .parse::<u16>()
            .with_context(|| format!("invalid allocated forward port: {}", port_str.trim()))
    }

    /// Executes a command over ADB Shell v2 (`shell,v2,raw:<cmd>`, 5-byte LE framing) directly over `127.0.0.1:5037`.
    pub async fn smart_shell_v2(
        &self,
        serial: &str,
        command: &str,
        stdin_bytes: &[u8],
        timeout: Duration,
    ) -> Result<(String, String, u8)> {
        tokio::time::timeout(timeout, async {
            let mut stream = connect_adb_smart_socket().await?;
            adb_smart_request(&mut stream, &format!("host:transport:{serial}")).await?;
            adb_smart_request(&mut stream, &format!("shell,v2,raw:{command}")).await?;

            // ShellPacket::Stdin = 0, CloseStdin = 4
            if !stdin_bytes.is_empty() {
                let mut hdr = [0u8; 5];
                hdr[0] = 0;
                hdr[1..5].copy_from_slice(&(stdin_bytes.len() as u32).to_le_bytes());
                stream.write_all(&hdr).await?;
                stream.write_all(stdin_bytes).await?;
            }
            stream.write_all(&[4u8, 0, 0, 0, 0]).await?;

            let mut stdout_buf = Vec::new();
            let mut stderr_buf = Vec::new();
            let exit_code: u8;
            let mut hdr = [0u8; 5];
            loop {
                stream.read_exact(&mut hdr).await?;
                let pkt_id = hdr[0];
                let pkt_len = u32::from_le_bytes([hdr[1], hdr[2], hdr[3], hdr[4]]) as usize;
                if pkt_len > 16 * 1024 * 1024 {
                    return Err(anyhow!("ADB shell v2 packet exceeds 16 MiB"));
                }
                let mut payload = vec![0u8; pkt_len];
                if pkt_len > 0 {
                    stream.read_exact(&mut payload).await?;
                }
                match pkt_id {
                    1 => stdout_buf.extend_from_slice(&payload),
                    2 => stderr_buf.extend_from_slice(&payload),
                    3 => {
                        exit_code = payload.first().copied().unwrap_or(0);
                        break;
                    }
                    _ => {}
                }
            }
            Ok((
                String::from_utf8_lossy(&stdout_buf).into_owned(),
                String::from_utf8_lossy(&stderr_buf).into_owned(),
                exit_code,
            ))
        })
        .await
        .context("ADB shell v2 timed out")?
    }

    /// Lists connected Android devices using `<2ms` TCP smart-socket (`127.0.0.1:5037` `host:devices-l`)
    /// with automatic `adb devices -l` CLI fallback (which starts the ADB daemon if not running).
    pub async fn list_devices(&self) -> Result<Vec<AdbDeviceInfo>> {
        if let Ok(devices) = self.list_devices_smart_socket().await {
            return Ok(devices);
        }
        let out = self.run_adb(None, &["devices", "-l"]).await?;
        Ok(parse_adb_devices_l(&out))
    }

    pub async fn pair_wireless(&self, host_port: &str, pairing_code: &str) -> Result<String> {
        if let Ok(mut stream) = connect_adb_smart_socket().await {
            let svc = format!("host:pair:{pairing_code}:{host_port}");
            if adb_smart_request(&mut stream, &svc).await.is_ok() {
                if let Ok(reply) = adb_smart_read_len_string(&mut stream).await {
                    if reply.starts_with("Successfully paired") {
                        return Ok(reply);
                    }
                    return Err(anyhow!(reply));
                }
            }
        }
        self.run_adb(None, &["pair", host_port, pairing_code]).await
    }

    pub async fn connect_wireless(&self, host_port: &str) -> Result<String> {
        if let Ok(mut stream) = connect_adb_smart_socket().await {
            let svc = format!("host:connect:{host_port}");
            if adb_smart_request(&mut stream, &svc).await.is_ok() {
                if let Ok(reply) = adb_smart_read_len_string(&mut stream).await {
                    if reply.starts_with("connected to") || reply.starts_with("already connected") {
                        return Ok(reply);
                    }
                    return Err(anyhow!(reply));
                }
            }
        }
        self.run_adb(None, &["connect", host_port]).await
    }

    /// Clamps Android STREAM_MUSIC (and STREAM_VOICE_CALL) volume down to minimum audible level (`1 / 15`).
    pub async fn enforce_minimum_safe_volume(&self, serial: &str) -> Result<()> {
        let cmd = "cmd media_session volume --stream 3 --set 1 || media volume --stream 3 --set 1; cmd media_session volume --stream 0 --set 1 >/dev/null 2>&1 || true";
        if self
            .smart_shell_v2(serial, cmd, &[], Duration::from_secs(4))
            .await
            .is_err()
        {
            let _ = self.run_adb(Some(serial), &["shell", cmd]).await;
        }
        Ok(())
    }

    /// Deploys `openmeld-server.dex` (and optionally `openmeld-helper.apk` verified against `versionName=0.3.0`),
    /// starts the UID 2000 server, and sets up an `adb forward` local port to `localabstract:openmeld`.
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
                let ver_cmd =
                    "dumpsys package org.openmeld.helper 2>/dev/null | grep versionName || true";
                let ver_check = match self
                    .smart_shell_v2(serial, ver_cmd, &[], Duration::from_secs(6))
                    .await
                {
                    Ok((out, _, _)) => out,
                    Err(_) => self
                        .run_adb(Some(serial), &["shell", ver_cmd])
                        .await
                        .unwrap_or_default(),
                };
                let expected_tag = format!("versionName={HELPER_EXPECTED_VERSION_NAME}");
                if !ver_check.contains(&expected_tag) {
                    if let Some(apk_str) = apk.to_str() {
                        if self
                            .run_adb(Some(serial), &["install", "-r", "-g", apk_str])
                            .await
                            .is_err()
                        {
                            // Handle signature rotation from older ephemeral CI debug keystores cleanly
                            let _ = self
                                .run_adb(Some(serial), &["uninstall", "org.openmeld.helper"])
                                .await;
                            let _ = self
                                .run_adb(Some(serial), &["install", "-r", "-g", apk_str])
                                .await;
                        }
                    }
                }
            }
        }

        // Kill stale server instance in an isolated shell using [o]rg regex so pkill never matches its own subshell
        let _ = self
            .run_adb(
                Some(serial),
                &[
                    "shell",
                    "pkill -f '[o]rg.openmeld.server.OpenMeldServer' >/dev/null 2>&1 || true",
                ],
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

        if let Ok(port) = self
            .smart_forward_port(serial, "localabstract:openmeld")
            .await
        {
            return Ok(port);
        }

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
    pub async fn install_package_bundle(
        &self,
        serial: &str,
        path: &Path,
    ) -> Result<PackageMetadata> {
        let meta = inspect_package_file(path)?;
        let ext = path
            .extension()
            .and_then(|s| s.to_str())
            .unwrap_or("apk")
            .to_ascii_lowercase();

        if ext == "apk" {
            let p_str = path.to_str().ok_or_else(|| anyhow!("invalid path"))?;
            self.run_adb(Some(serial), &["install", "-r", p_str])
                .await?;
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
                &["shell", &format!("pm install-create -r -S {total_apk_size}")],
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
                    &format!(
                        "pm install-write -S {sz} {session_id} split_{idx}.apk {remote_tmp} && rm -f {remote_tmp}"
                    ),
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
                        &[
                            "push",
                            obb_local.to_str().unwrap(),
                            &format!("{obb_dir}/{obb_name}"),
                        ],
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
    CallAudioFrame(Bytes),
    Disconnected(String),
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct McpCachedElement {
    pub ref_id: u32,
    pub role: String,
    pub label: String,
    pub center_x: f32,
    pub center_y: f32,
    pub bounds: [i32; 4], // [left, top, right, bottom]
    pub clickable: bool,
    pub editable: bool,
    pub scrollable: bool,
    pub focused: bool,
    pub enabled: bool,
    pub password: bool,
    pub line: String,
}

#[derive(Default)]
struct McpSessionState {
    next_ref_id: u32,
    identity_to_refs: HashMap<String, Vec<u32>>,
    active_elements: HashMap<u32, McpCachedElement>,
    last_order: Vec<u32>,
    last_lines: HashMap<u32, String>,
    last_names: HashMap<u32, String>,
    last_screen_key: String,
    last_width: i32,
    last_height: i32,
    last_digest: String,
}

fn classify_mcp_role(el: &UiNodeSummary) -> &'static str {
    let editable =
        el.editable || el.class_name.to_ascii_lowercase().contains("edittext");
    if editable {
        return "input";
    }
    if el.scrollable {
        return "scroll";
    }
    if el.class_name.contains("Switch") {
        return "switch";
    }
    if el.class_name.contains("CheckBox") {
        return "checkbox";
    }
    if el.class_name.contains("RadioButton") {
        return "radio";
    }
    if el.class_name.contains("Tab") {
        return "tab";
    }
    if el.class_name.contains("Image") {
        return if el.clickable { "button" } else { "image" };
    }
    if el.clickable || el.long_clickable {
        "button"
    } else {
        "text"
    }
}

fn quote_mcp_str(s: &str) -> String {
    format!("\"{}\"", s.replace('\\', "\\\\").replace('"', "\\\""))
}

fn format_mcp_element_line(ref_id: u32, role: &str, el: &UiNodeSummary) -> (String, String, String) {
    let editable = role == "input";
    let mut parts = vec![format!("[{ref_id}]"), role.to_string()];
    let primary_label;

    if el.password {
        parts.push("password".to_string());
        primary_label = "password".to_string();
    } else if editable {
        if !el.text.is_empty() {
            parts.push(quote_mcp_str(&el.text));
            primary_label = el.text.clone();
        } else if !el.content_desc.is_empty() {
            parts.push(format!("hint {}", quote_mcp_str(&el.content_desc)));
            primary_label = el.content_desc.clone();
        } else {
            parts.push("empty".to_string());
            primary_label = String::new();
        }
    } else if !el.text.is_empty() {
        parts.push(quote_mcp_str(&el.text));
        primary_label = el.text.clone();
        if !el.content_desc.is_empty() && el.content_desc != el.text {
            parts.push(format!("· {}", quote_mcp_str(&el.content_desc)));
        }
    } else if !el.content_desc.is_empty() {
        parts.push(quote_mcp_str(&el.content_desc));
        primary_label = el.content_desc.clone();
    } else if !el.resource_id.is_empty() {
        let short_id = el.resource_id.rsplit('/').next().unwrap_or(&el.resource_id);
        parts.push(format!("#{short_id}"));
        primary_label = format!("#{short_id}");
    } else {
        primary_label = String::new();
    }

    let cx = ((el.bounds[0] + el.bounds[2]) as f64 / 2.0).round() as i32;
    let cy = ((el.bounds[1] + el.bounds[3]) as f64 / 2.0).round() as i32;
    parts.push(format!("@{cx},{cy}"));

    let mut states = Vec::new();
    if el.checkable {
        states.push(if el.checked { "on" } else { "off" });
    }
    if el.selected {
        states.push("selected");
    }
    if el.focused {
        states.push("focused");
    }
    if !el.enabled {
        states.push("disabled");
    }
    if !states.is_empty() {
        parts.push(format!("({})", states.join(", ")));
    }

    let short_name = if primary_label.is_empty() {
        format!("[{ref_id}] {role}")
    } else {
        format!("[{ref_id}] {role} {}", quote_mcp_str(&primary_label))
    };

    (parts.join(" "), primary_label, short_name)
}

impl McpSessionState {
    fn update_and_render(
        &mut self,
        width: i32,
        height: i32,
        pkg: &str,
        elements: &[UiNodeSummary],
        flashed_toasts: &[String],
        app_notifications: &[String],
        changes_only: bool,
    ) -> (String, Vec<McpCachedElement>) {
        if self.next_ref_id == 0 {
            self.next_ref_id = 1;
        }
        if width > 0 {
            self.last_width = width;
        }
        if height > 0 {
            self.last_height = height;
        }

        // Compute stable RefKeys matching McpPresentation.IdentityKeys
        let raw_keys: Vec<String> = elements
            .iter()
            .map(|el| {
                let role = classify_mcp_role(el);
                let txt_key = if role == "input" { "" } else { el.text.as_str() };
                format!(
                    "{pkg}|{}|{}|{txt_key}|{}",
                    el.class_name, el.resource_id, el.content_desc
                )
            })
            .collect();

        let mut key_counts: HashMap<&str, usize> = HashMap::new();
        for k in &raw_keys {
            *key_counts.entry(k.as_str()).or_insert(0) += 1;
        }

        let mut anchor = String::new();
        let identity_keys: Vec<String> = raw_keys
            .iter()
            .map(|k| {
                if key_counts.get(k.as_str()).copied().unwrap_or(0) != 1 {
                    format!("{k}\n{anchor}")
                } else {
                    anchor = k.clone();
                    k.clone()
                }
            })
            .collect();

        let mut ordinals: HashMap<String, usize> = HashMap::new();
        let mut active_map = HashMap::new();
        let mut cached_list = Vec::with_capacity(elements.len().min(200));
        let mut next_lines = HashMap::new();
        let mut next_names = HashMap::new();
        let mut next_order = Vec::new();

        for (idx, el) in elements.iter().take(200).enumerate() {
            let id_key = &identity_keys[idx];
            let ord = ordinals.get(id_key).copied().unwrap_or(0);
            ordinals.insert(id_key.clone(), ord + 1);

            let ref_id = {
                let list = self.identity_to_refs.entry(id_key.clone()).or_default();
                if ord >= list.len() {
                    let allocated = self.next_ref_id;
                    self.next_ref_id += 1;
                    list.push(allocated);
                }
                list[ord]
            };

            let role = classify_mcp_role(el);
            let (line, label, short_name) = format_mcp_element_line(ref_id, role, el);
            let cx = (el.bounds[0] + el.bounds[2]) as f32 / 2.0;
            let cy = (el.bounds[1] + el.bounds[3]) as f32 / 2.0;

            let cached = McpCachedElement {
                ref_id,
                role: role.to_string(),
                label,
                center_x: cx,
                center_y: cy,
                bounds: el.bounds,
                clickable: el.clickable || el.long_clickable,
                editable: role == "input",
                scrollable: el.scrollable,
                focused: el.focused,
                enabled: el.enabled,
                password: el.password,
                line: line.clone(),
            };
            active_map.insert(ref_id, cached.clone());
            cached_list.push(cached);
            next_lines.insert(ref_id, line);
            next_names.insert(ref_id, short_name);
            next_order.push(ref_id);
        }

        let mut out_lines = Vec::new();
        for t in flashed_toasts {
            if !t.trim().is_empty() {
                out_lines.push(format!("Toast · {pkg}: {}", quote_mcp_str(t.trim())));
            }
        }
        for n in app_notifications {
            if !n.trim().is_empty() {
                out_lines.push(format!(
                    "Notification posted · {pkg}: {}",
                    quote_mcp_str(n.trim())
                ));
            }
        }

        let pkg_label = if pkg.is_empty() { "unknown" } else { pkg };
        let header = format!("app {pkg_label} · {width}x{height}");
        out_lines.push(header);

        let screen_key = pkg_label.to_string();
        let can_diff =
            changes_only && self.last_screen_key == screen_key && !cached_list.is_empty();

        let mut emitted_diff = false;
        if can_diff {
            let mut added = Vec::new();
            let mut updated = Vec::new();
            let mut gone = Vec::new();

            for &r in &self.last_order {
                if !next_lines.contains_key(&r) {
                    if let Some(name) = self.last_names.get(&r) {
                        gone.push(format!("- {name} (gone)"));
                    }
                }
            }
            for &r in &next_order {
                let line = &next_lines[&r];
                match self.last_lines.get(&r) {
                    None => added.push(format!("+ {line}")),
                    Some(prev) if prev != line => updated.push(format!("~ {line}")),
                    _ => {}
                }
            }

            let diff_count = added.len() + updated.len() + gone.len();
            if diff_count == 0 {
                out_lines.push("Element list unchanged.".to_string());
                emitted_diff = true;
            } else if diff_count <= (cached_list.len() / 3).max(4) {
                out_lines.push(
                    "Changes since the last listing (+ new, ~ updated, - gone; everything else is unchanged):"
                        .to_string(),
                );
                out_lines.extend(gone);
                out_lines.extend(updated);
                out_lines.extend(added);
                emitted_diff = true;
            }
        }

        if !emitted_diff {
            for &r in &next_order {
                if let Some(line) = next_lines.get(&r) {
                    out_lines.push(line.clone());
                }
            }
            if elements.len() > cached_list.len() {
                out_lines.push(format!(
                    "… {} more elements not listed; scroll to bring them into view.",
                    elements.len() - cached_list.len()
                ));
            }
            if elements.is_empty() {
                out_lines.push(
                    "No readable UI elements yet. If it is loading, use phone_observe with waitMs; otherwise use screenshot=true to see the pixels."
                        .to_string(),
                );
            }
        }

        self.active_elements = active_map;
        self.last_order = next_order;
        self.last_lines = next_lines;
        self.last_names = next_names;
        self.last_screen_key = screen_key;
        self.last_digest = format!(
            "{pkg_label}|{}|{}",
            elements.len(),
            cached_list
                .iter()
                .map(|c| c.line.as_str())
                .collect::<Vec<_>>()
                .join(";")
        );

        (out_lines.join("\n"), cached_list)
    }
}

/// Maps OpenMeld MCP key names (and common aliases or numeric strings) to Android `KeyEvent` keycodes.
pub fn resolve_android_keycode(key_name: &str) -> Option<i32> {
    let norm = key_name.trim().to_ascii_lowercase();
    match norm.as_str() {
        "back" => Some(4),
        "home" => Some(3),
        "recents" | "app_switch" => Some(187),
        "enter" | "return" => Some(66),
        "tab" => Some(61),
        "delete" | "backspace" => Some(67),
        "forward_delete" => Some(112),
        "escape" | "esc" => Some(111),
        "dpad_up" | "up" => Some(19),
        "dpad_down" | "down" => Some(20),
        "dpad_left" | "left" => Some(21),
        "dpad_right" | "right" => Some(22),
        "dpad_center" | "center" => Some(23),
        "page_up" => Some(92),
        "page_down" => Some(93),
        "space" => Some(62),
        other => other.parse::<i32>().ok(),
    }
}

/// Computes directional swipe `(start_x, start_y, end_x, end_y)` inside `[left, top, right, bottom]`
/// (`"down"` scrolls down to reveal content below).
pub fn compute_directional_swipe(bounds: [i32; 4], direction: &str) -> Result<(f32, f32, f32, f32)> {
    let left = bounds[0] as f32;
    let top = bounds[1] as f32;
    let w = (bounds[2] - bounds[0]).max(1) as f32;
    let h = (bounds[3] - bounds[1]).max(1) as f32;
    let cx = left + w * 0.5;
    let cy = top + h * 0.5;

    match direction.trim().to_ascii_lowercase().as_str() {
        "up" => Ok((cx, top + h * 0.25, cx, top + h * 0.75)),
        "down" => Ok((cx, top + h * 0.75, cx, top + h * 0.25)),
        "left" => Ok((left + w * 0.25, cy, left + w * 0.75, cy)),
        "right" => Ok((left + w * 0.75, cy, left + w * 0.25, cy)),
        other => Err(anyhow!(
            "direction must be one of: up, down, left, right (got '{other}')"
        )),
    }
}

/// Resolves an app launch query against the device app catalog by exact package name,
/// exact display label (case-insensitive), unique substring match, or package fallback.
pub fn resolve_launch_target(query: &str, catalog: &[AppEntry]) -> Result<(String, String)> {
    let trimmed = query.trim();
    if trimmed.is_empty() {
        return Err(anyhow!("phone_launch requires a non-empty app name or package"));
    }

    if let Some(exact_pkg) = catalog.iter().find(|a| a.package_name == trimmed) {
        let label = if exact_pkg.label.is_empty() {
            exact_pkg.package_name.clone()
        } else {
            exact_pkg.label.clone()
        };
        return Ok((exact_pkg.package_name.clone(), label));
    }

    let q_lower = trimmed.to_lowercase();
    if let Some(exact_label) = catalog.iter().find(|a| a.label.to_lowercase() == q_lower) {
        return Ok((exact_label.package_name.clone(), exact_label.label.clone()));
    }

    let label_matches: Vec<&AppEntry> = catalog
        .iter()
        .filter(|a| a.label.to_lowercase().contains(&q_lower))
        .collect();
    let candidates = if !label_matches.is_empty() {
        label_matches
    } else {
        catalog
            .iter()
            .filter(|a| a.package_name.to_lowercase().contains(&q_lower))
            .collect()
    };

    let distinct_pkgs: BTreeSet<&str> = candidates.iter().map(|a| a.package_name.as_str()).collect();
    if distinct_pkgs.len() == 1 {
        let hit = candidates[0];
        let label = if hit.label.is_empty() {
            hit.package_name.clone()
        } else {
            hit.label.clone()
        };
        return Ok((hit.package_name.clone(), label));
    }
    if distinct_pkgs.len() > 1 {
        let options: Vec<String> = candidates
            .iter()
            .take(10)
            .map(|a| format!("{} — {}", a.label, a.package_name))
            .collect();
        return Err(anyhow!(
            "Several apps match \"{trimmed}\"; call phone_launch with one package:\n{}",
            options.join("\n")
        ));
    }

    if trimmed.contains('.') && !trimmed.contains(' ') {
        return Ok((trimmed.to_string(), trimmed.to_string()));
    }

    Err(anyhow!(
        "No app matches \"{trimmed}\". Use phone_apps to see installed apps."
    ))
}

pub struct MeldSession {
    pub serial: String,
    pub device_hello: RwLock<Option<ControlMessage>>,
    pub mounted_sync_root: RwLock<Option<PathBuf>>,
    pub vfs_cache: Arc<BoundedVfsCache>,
    session_epoch: Instant,
    tx_writer: mpsc::Sender<WireFrame>,
    event_bus: broadcast::Sender<SessionEvent>,
    next_req_id: AtomicU64,
    pending_control: Arc<Mutex<HashMap<u64, oneshot::Sender<ControlMessage>>>>,
    pending_chunks: Arc<Mutex<HashMap<u64, mpsc::Sender<Bytes>>>>,
    connected: Arc<AtomicBool>,
    last_clipboard_sha256: Mutex<String>,
    mcp_state: Mutex<McpSessionState>,
    cached_apps: RwLock<Vec<AppEntry>>,
    task_aborts: Mutex<Vec<tokio::task::AbortHandle>>,
}

impl MeldSession {
    pub async fn connect_tcp(
        serial: String,
        addr: &str,
        client_platform: &str,
    ) -> Result<Arc<Self>> {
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
        let stream =
            stream_opt.ok_or_else(|| anyhow!("failed to connect to {addr}: {:?}", last_err))?;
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
            vfs_cache: Arc::new(BoundedVfsCache::new(
                32 * 1024 * 1024,
                Duration::from_secs(15),
            )),
            session_epoch: Instant::now(),
            tx_writer: tx_writer.clone(),
            event_bus: event_bus.clone(),
            next_req_id: AtomicU64::new(1),
            pending_control: pending_control.clone(),
            pending_chunks: pending_chunks.clone(),
            connected: connected.clone(),
            last_clipboard_sha256: Mutex::new(String::new()),
            mcp_state: Mutex::new(McpSessionState::default()),
            cached_apps: RwLock::new(Vec::new()),
            task_aborts: Mutex::new(Vec::new()),
        });

        // Writer loop
        let connected_w = connected.clone();
        let writer_join = tokio::spawn(async move {
            while let Some(frame) = rx_writer.recv().await {
                if frame.write_to(&mut writer).await.is_err() {
                    break;
                }
            }
            connected_w.store(false, Ordering::SeqCst);
        });
        session.task_aborts.lock().push(writer_join.abort_handle());

        // Reader loop
        let session_r = session.clone();
        let reader_join = tokio::spawn(async move {
            loop {
                match WireFrame::read_from(&mut reader).await {
                    Ok(frame) => match frame.frame_type {
                        FrameType::Ping => {
                            let _ = session_r.tx_writer.try_send(WireFrame {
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
                        FrameType::CallAudioPcm => {
                            let _ = session_r
                                .event_bus
                                .send(SessionEvent::CallAudioFrame(frame.payload));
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
                            if let Ok(msg) =
                                serde_json::from_slice::<ControlMessage>(&frame.payload)
                            {
                                match &msg {
                                    ControlMessage::DeviceHello { .. } => {
                                        *session_r.device_hello.write() = Some(msg.clone());
                                    }
                                    ControlMessage::ListAppsResponse { apps } => {
                                        *session_r.cached_apps.write() = apps.clone();
                                    }
                                    _ => {}
                                }
                                if let Some(req_id) = extract_response_req_id(&msg) {
                                    let waiter = session_r.pending_control.lock().remove(&req_id);
                                    if let Some(w) = waiter {
                                        let _ = w.send(msg);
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
        session.task_aborts.lock().push(reader_join.abort_handle());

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

    pub fn shutdown(&self) {
        self.connected.store(false, Ordering::SeqCst);
        self.pending_control.lock().clear();
        self.pending_chunks.lock().clear();
        for h in self.task_aborts.lock().drain(..) {
            h.abort();
        }
    }

    pub fn send_control_nonblocking(&self, msg: &ControlMessage) -> Result<()> {
        let frame = WireFrame::control(msg)?;
        self.tx_writer
            .try_send(frame)
            .map_err(|_| anyhow!("session control queue full or closed"))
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

    /// Sends a 16 kHz Mono PCM16LE uplink voice frame (`FrameType::CallAudioPcm = 0x0A`, `direction = 1`)
    /// with a monotonic microsecond timestamp.
    pub fn send_call_audio_uplink(&self, pcm16le: &[u8]) -> Result<()> {
        let pts_us = self.session_epoch.elapsed().as_micros() as i64;
        let frame = CallAudioFrameHeader {
            direction: CallAudioFrameHeader::DIRECTION_UPLINK,
            pts_us,
        }
        .encode_frame(pcm16le);
        self.tx_writer
            .try_send(frame)
            .map_err(|_| anyhow!("call audio uplink queue full or closed"))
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
            paste_now: false,
            target_display_id: 0,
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
        self.vfs_cache
            .put_block(path.to_string(), offset, bytes.clone());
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
    ) -> Result<(
        i32,
        i32,
        String,
        Vec<UiNodeSummary>,
        Vec<String>,
        Vec<String>,
        Option<String>,
    )> {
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

    pub async fn fetch_apps_catalog(&self) -> Result<Vec<AppEntry>> {
        let mut rx = self.subscribe();
        self.send_control(&ControlMessage::ListAppsRequest {
            include_icons: false,
        })
        .await?;
        let apps = tokio::time::timeout(Duration::from_secs(8), async move {
            while let Ok(ev) = rx.recv().await {
                if let SessionEvent::Control(ControlMessage::ListAppsResponse { apps }) = ev {
                    return Some(apps);
                }
            }
            None
        })
        .await
        .ok()
        .flatten()
        .ok_or_else(|| anyhow!("timed out listing launchable apps"))?;
        *self.cached_apps.write() = apps.clone();
        Ok(apps)
    }

    pub async fn mcp_observe_formatted(
        &self,
        include_screenshot: bool,
        wait_ms: Option<u64>,
        changes_only: bool,
        prefix_note: Option<&str>,
    ) -> Result<serde_json::Value> {
        let wait_budget_ms = wait_ms.unwrap_or(0).min(30_000);
        if wait_budget_ms > 0 {
            let baseline = self.mcp_state.lock().last_digest.clone();
            let deadline = Instant::now() + Duration::from_millis(wait_budget_ms);
            while Instant::now() < deadline {
                tokio::time::sleep(Duration::from_millis(250)).await;
                if let Ok((_, _, ref pkg, ref elems, _, _, _)) = self.mcp_observe(false).await {
                    let probe = format!(
                        "{}|{}|{}",
                        if pkg.is_empty() { "unknown" } else { pkg },
                        elems.len(),
                        elems
                            .iter()
                            .take(20)
                            .map(|e| e.text.as_str())
                            .collect::<Vec<_>>()
                            .join(",")
                    );
                    if !baseline.starts_with(&format!(
                        "{}|{}|",
                        if pkg.is_empty() { "unknown" } else { pkg },
                        elems.len()
                    )) || probe.is_empty()
                    {
                        break;
                    }
                }
            }
        }

        let (w, h, pkg, elems, toasts, notifs, shot) = self.mcp_observe(include_screenshot).await?;
        let (mut formatted_text, cached_refs) = self.mcp_state.lock().update_and_render(
            w,
            h,
            &pkg,
            &elems,
            &toasts,
            &notifs,
            changes_only,
        );
        if let Some(note) = prefix_note {
            if !note.is_empty() {
                formatted_text = format!("{note}\n{formatted_text}");
            }
        }

        Ok(serde_json::json!({
            "ok": true,
            "serial": self.serial,
            "display_width": w,
            "display_height": h,
            "foreground_package": pkg,
            "formatted_text": formatted_text,
            "refs": cached_refs,
            "elements": elems,
            "flashed_toasts": toasts,
            "app_notifications": notifs,
            "screenshot_png_b64": shot,
        }))
    }

    async fn resolve_mcp_ref(&self, ref_id: u32) -> Result<McpCachedElement> {
        {
            let g = self.mcp_state.lock();
            if !g.active_elements.is_empty() {
                if let Some(found) = g.active_elements.get(&ref_id).cloned() {
                    return Ok(found);
                }
            }
        }
        // Populate cache with a fresh observation and retry
        let _ = self.mcp_observe_formatted(false, None, false, None).await?;
        let g = self.mcp_state.lock();
        g.active_elements
            .get(&ref_id)
            .cloned()
            .ok_or_else(|| anyhow!("There is no [{ref_id}] on this screen. Call phone_observe to refresh element refs."))
    }

    fn largest_scrollable_or_screen_bounds(&self) -> [i32; 4] {
        let g = self.mcp_state.lock();
        if let Some(best) = g
            .active_elements
            .values()
            .filter(|e| e.scrollable)
            .max_by_key(|e| {
                let bw = (e.bounds[2] - e.bounds[0]).max(0) as i64;
                let bh = (e.bounds[3] - e.bounds[1]).max(0) as i64;
                bw * bh
            })
        {
            return best.bounds;
        }
        let w = if g.last_width > 0 { g.last_width } else { 1080 };
        let h = if g.last_height > 0 { g.last_height } else { 2400 };
        [0, 0, w, h]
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

/// Local IPC RPC protocol (`127.0.0.1:27183`) allowing `openmeld-mcp-server` to drive
/// the currently active desktop session (`[ref]` element cache/lookup, directional swipes,
/// named keys, app label resolution, and mounted File Explorer / Finder SyncRoot path).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "op", rename_all = "snake_case")]
pub enum DaemonIpcRequest {
    ListSessions,
    GetMountedFilesPath {
        #[serde(default)]
        serial: Option<String>,
    },
    Observe {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, alias = "waitMs")]
        wait_ms: Option<u64>,
        #[serde(default, alias = "screenshot")]
        include_screenshot: bool,
    },
    Tap {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, rename = "ref", alias = "element_ref")]
        element_ref: Option<u32>,
        #[serde(default)]
        x: Option<f32>,
        #[serde(default)]
        y: Option<f32>,
        #[serde(default, alias = "longPress")]
        long_press: bool,
    },
    Swipe {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default)]
        direction: Option<String>,
        #[serde(default, rename = "ref", alias = "element_ref")]
        element_ref: Option<u32>,
        #[serde(default, alias = "startX")]
        x1: Option<f32>,
        #[serde(default, alias = "startY")]
        y1: Option<f32>,
        #[serde(default, alias = "endX")]
        x2: Option<f32>,
        #[serde(default, alias = "endY")]
        y2: Option<f32>,
        #[serde(default = "default_swipe_duration_ms", alias = "durationMs")]
        duration_ms: u64,
    },
    TypeText {
        #[serde(default)]
        serial: Option<String>,
        text: String,
        #[serde(default, rename = "ref", alias = "element_ref")]
        element_ref: Option<u32>,
        #[serde(default)]
        append: bool,
        #[serde(default)]
        submit: bool,
    },
    PressKey {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default)]
        key: Option<String>,
        #[serde(default)]
        keycode: Option<i32>,
    },
    LaunchApp {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, alias = "package_name", alias = "package")]
        app: String,
    },
    ListApps {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default)]
        query: Option<String>,
    },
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

async fn perform_touch_tap(sess: &MeldSession, x: f32, y: f32, long_press: bool) {
    if !long_press {
        let _ = sess.send_fast_input(FastInputEvent {
            kind: 0,
            display_id: 0,
            action: 0,
            pointer_count: 1,
            x1: x,
            y1: y,
            timing_us: 0,
            ..Default::default()
        });
        tokio::time::sleep(Duration::from_millis(40)).await;
        let _ = sess.send_fast_input(FastInputEvent {
            kind: 0,
            display_id: 0,
            action: 1,
            pointer_count: 1,
            x1: x,
            y1: y,
            timing_us: 40_000,
            ..Default::default()
        });
    } else {
        // 650 ms stationary pointer hold for longPress
        perform_touch_swipe(sess, x, y, x, y, 650).await;
    }
}

async fn perform_touch_swipe(
    sess: &MeldSession,
    x1: f32,
    y1: f32,
    x2: f32,
    y2: f32,
    duration_ms: u64,
) {
    let clamped_ms = duration_ms.clamp(80, 2000);
    let steps = ((clamped_ms / 20).clamp(4, 32)) as usize;
    let step_sleep = Duration::from_millis(clamped_ms / (steps as u64));
    let started = Instant::now();

    let _ = sess.send_fast_input(FastInputEvent {
        kind: 0,
        display_id: 0,
        action: 0,
        pointer_count: 1,
        x1,
        y1,
        timing_us: 0,
        ..Default::default()
    });
    for i in 1..=steps {
        tokio::time::sleep(step_sleep).await;
        let t = (i as f32) / (steps as f32);
        let elapsed_us = started.elapsed().as_micros().min(u32::MAX as u128) as u32;
        let _ = sess.send_fast_input(FastInputEvent {
            kind: 0,
            display_id: 0,
            action: 2,
            pointer_count: 1,
            x1: x1 + (x2 - x1) * t,
            y1: y1 + (y2 - y1) * t,
            timing_us: elapsed_us,
            ..Default::default()
        });
    }
    let total_us = (clamped_ms * 1000).min(u32::MAX as u64) as u32;
    let _ = sess.send_fast_input(FastInputEvent {
        kind: 0,
        display_id: 0,
        action: 1,
        pointer_count: 1,
        x1: x2,
        y1: y2,
        timing_us: total_us,
        ..Default::default()
    });
}

fn send_key_down_up(sess: &MeldSession, keycode: i32) {
    for (action, timing_us) in [(0u8, 0u32), (1u8, 1000u32)] {
        let _ = sess.send_fast_input(FastInputEvent {
            kind: 2,
            display_id: 0,
            action,
            keycode,
            timing_us,
            ..Default::default()
        });
    }
}

pub async fn handle_daemon_ipc_request(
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
        DaemonIpcRequest::Observe {
            serial,
            wait_ms,
            include_screenshot,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            match sess
                .mcp_observe_formatted(include_screenshot, wait_ms, false, None)
                .await
            {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::Tap {
            serial,
            element_ref,
            x,
            y,
            long_press,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            let (tx, ty) = if let Some(r) = element_ref {
                match sess.resolve_mcp_ref(r).await {
                    Ok(el) => {
                        if !el.enabled {
                            return serde_json::json!({"ok": false, "error": format!("[{r}] is disabled.")});
                        }
                        (el.center_x, el.center_y)
                    }
                    Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
                }
            } else if let (Some(px), Some(py)) = (x, y) {
                (px, py)
            } else {
                return serde_json::json!({"ok": false, "error": "phone_tap requires ref, or both x and y."});
            };

            perform_touch_tap(&sess, tx, ty, long_press).await;
            tokio::time::sleep(Duration::from_millis(300)).await;
            match sess.mcp_observe_formatted(false, None, true, None).await {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::Swipe {
            serial,
            direction,
            element_ref,
            x1,
            y1,
            x2,
            y2,
            duration_ms,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };

            let (sx1, sy1, sx2, sy2) = if let Some(ref dir) = direction {
                let target_bounds = if let Some(r) = element_ref {
                    match sess.resolve_mcp_ref(r).await {
                        Ok(el) => el.bounds,
                        Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
                    }
                } else {
                    let need_observe = sess.mcp_state.lock().active_elements.is_empty();
                    if need_observe {
                        let _ = sess.mcp_observe_formatted(false, None, false, None).await;
                    }
                    sess.largest_scrollable_or_screen_bounds()
                };
                match compute_directional_swipe(target_bounds, dir) {
                    Ok(pts) => pts,
                    Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
                }
            } else if let (Some(a), Some(b), Some(c), Some(d)) = (x1, y1, x2, y2) {
                (a, b, c, d)
            } else {
                return serde_json::json!({
                    "ok": false,
                    "error": "phone_swipe requires direction (up|down|left|right), or startX, startY, endX, endY."
                });
            };

            perform_touch_swipe(&sess, sx1, sy1, sx2, sy2, duration_ms).await;
            tokio::time::sleep(Duration::from_millis(350)).await;
            match sess.mcp_observe_formatted(false, None, true, None).await {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::TypeText {
            serial,
            text,
            element_ref,
            append,
            submit,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            if let Some(r) = element_ref {
                match sess.resolve_mcp_ref(r).await {
                    Ok(el) => {
                        if !el.enabled {
                            return serde_json::json!({"ok": false, "error": format!("[{r}] is disabled.")});
                        }
                        if !el.focused || !el.editable {
                            perform_touch_tap(&sess, el.center_x, el.center_y, false).await;
                            tokio::time::sleep(Duration::from_millis(250)).await;
                        }
                    }
                    Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
                }
            }

            if !append {
                // ImeEditorCommand 3 = SelectAll so subsequent ImeCommitText replaces existing field contents
                let _ = sess
                    .send_control(&ControlMessage::ImeEditorCommand {
                        display_id: 0,
                        command: 3,
                    })
                    .await;
                tokio::time::sleep(Duration::from_millis(40)).await;
            }

            let _ = sess
                .send_control(&ControlMessage::ImeCommitText {
                    display_id: 0,
                    text,
                })
                .await;

            if submit {
                tokio::time::sleep(Duration::from_millis(80)).await;
                send_key_down_up(&sess, 66); // KEYCODE_ENTER
            }

            tokio::time::sleep(Duration::from_millis(250)).await;
            match sess.mcp_observe_formatted(false, None, true, None).await {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::PressKey {
            serial,
            key,
            keycode,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            let resolved_code = if let Some(ref k_name) = key {
                match resolve_android_keycode(k_name) {
                    Some(c) => c,
                    None => {
                        return serde_json::json!({
                            "ok": false,
                            "error": format!("Unsupported key '{k_name}'. Expected back, home, recents, enter, tab, delete, forward_delete, escape, dpad_up/down/left/right/center, page_up, or page_down.")
                        })
                    }
                }
            } else if let Some(code) = keycode {
                code
            } else {
                return serde_json::json!({"ok": false, "error": "phone_key requires key or keycode."});
            };

            send_key_down_up(&sess, resolved_code);
            tokio::time::sleep(Duration::from_millis(300)).await;
            match sess.mcp_observe_formatted(false, None, true, None).await {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::LaunchApp { serial, app } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            let cached = sess.cached_apps.read().clone();
            let (resolved_pkg, resolved_label) = match resolve_launch_target(&app, &cached) {
                Ok(pair) if !cached.is_empty() => pair,
                _ => {
                    let refreshed = sess.fetch_apps_catalog().await.unwrap_or_default();
                    match resolve_launch_target(&app, &refreshed) {
                        Ok(pair) => pair,
                        Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
                    }
                }
            };

            let _ = sess
                .send_control(&ControlMessage::LaunchApp {
                    package_name: resolved_pkg.clone(),
                    in_meld_window: false,
                    width: 0,
                    height: 0,
                    dpi: 0,
                })
                .await;
            tokio::time::sleep(Duration::from_millis(600)).await;
            let note = format!("Opened {resolved_label} ({resolved_pkg}).");
            match sess
                .mcp_observe_formatted(false, None, false, Some(&note))
                .await
            {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::ListApps { serial, query } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            let apps = match sess.fetch_apps_catalog().await {
                Ok(a) => a,
                Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
            };
            let q = query.as_deref().unwrap_or("").trim().to_lowercase();
            let filtered: Vec<AppEntry> = apps
                .into_iter()
                .filter(|a| {
                    q.is_empty()
                        || a.label.to_lowercase().contains(&q)
                        || a.package_name.to_lowercase().contains(&q)
                })
                .collect();

            let mut lines: Vec<String> = filtered
                .iter()
                .take(150)
                .map(|a| {
                    let lbl = if a.label.is_empty() {
                        &a.package_name
                    } else {
                        &a.label
                    };
                    format!("{lbl} — {}", a.package_name)
                })
                .collect();
            if filtered.len() > 150 {
                lines.push(format!(
                    "… {} more; pass query to narrow the list.",
                    filtered.len() - 150
                ));
            }
            if lines.is_empty() {
                lines.push(if q.is_empty() {
                    "No launchable apps.".to_string()
                } else {
                    format!("No app matches \"{}\".", query.as_deref().unwrap_or(""))
                });
            }

            serde_json::json!({
                "ok": true,
                "apps": filtered,
                "formatted_text": lines.join("\n"),
            })
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parse_adb_devices_l_handles_both_smart_socket_and_cli_formats() {
        let smart_socket_payload = "\
R58N123456A            device usb:1-2 product:e1qxxx model:SM_S921B device:e1q transport_id:4\n\
192.168.1.42:39123     device product:husky model:Pixel_8_Pro device:husky transport_id:5\n";
        let parsed_smart = parse_adb_devices_l(smart_socket_payload);
        assert_eq!(parsed_smart.len(), 2);
        assert_eq!(parsed_smart[0].serial, "R58N123456A");
        assert_eq!(parsed_smart[0].model, "SM S921B");
        assert_eq!(parsed_smart[0].transport_type, "usb");
        assert_eq!(parsed_smart[1].transport_type, "wifi");

        let cli_payload = format!("List of devices attached\n* daemon started successfully\n{smart_socket_payload}");
        let parsed_cli = parse_adb_devices_l(&cli_payload);
        assert_eq!(parsed_cli, parsed_smart);
    }

    #[test]
    fn wireless_adb_qr_payload_matches_android_studio_spec() {
        let qr = WirelessAdbQrPayload::generate();
        assert!(qr.ssid.starts_with("studio-"));
        assert_eq!(qr.ssid.len(), 7 + 8);
        assert_eq!(qr.password.len(), 10);
        assert_eq!(
            qr.qr_payload,
            format!("WIFI:T:ADB;S:{};P:{};;", qr.ssid, qr.password)
        );
    }

    #[test]
    fn mcp_key_swipe_ref_and_launch_resolver_parity() {
        assert_eq!(resolve_android_keycode("back"), Some(4));
        assert_eq!(resolve_android_keycode("home"), Some(3));
        assert_eq!(resolve_android_keycode("recents"), Some(187));
        assert_eq!(resolve_android_keycode("enter"), Some(66));
        assert_eq!(resolve_android_keycode("forward_delete"), Some(112));
        assert_eq!(resolve_android_keycode("page_down"), Some(93));

        // Down reveals content below -> finger swipes from 75% Y up to 25% Y
        let (sx, sy, ex, ey) = compute_directional_swipe([0, 0, 1000, 2000], "down").unwrap();
        assert_eq!((sx, sy, ex, ey), (500.0, 1500.0, 500.0, 500.0));

        // App launch resolver
        let catalog = vec![
            AppEntry {
                package_name: "com.android.settings".into(),
                label: "Settings".into(),
                ..Default::default()
            },
            AppEntry {
                package_name: "org.openmeld.helper".into(),
                label: "OpenMeld Helper".into(),
                ..Default::default()
            },
        ];
        assert_eq!(
            resolve_launch_target("settings", &catalog).unwrap().0,
            "com.android.settings"
        );
        assert_eq!(
            resolve_launch_target("OpenMeld", &catalog).unwrap().0,
            "org.openmeld.helper"
        );

        // Stable [ref] presentation
        let mut st = McpSessionState::default();
        let elems = vec![
            UiNodeSummary {
                index: 0,
                class_name: "android.widget.Button".into(),
                text: "Search".into(),
                clickable: true,
                bounds: [400, 100, 680, 264],
                ..Default::default()
            },
            UiNodeSummary {
                index: 1,
                class_name: "android.widget.EditText".into(),
                content_desc: "Type query".into(),
                editable: true,
                focused: true,
                bounds: [40, 100, 380, 264],
                ..Default::default()
            },
        ];
        let (txt, refs) = st.update_and_render(
            1080,
            2400,
            "com.android.settings",
            &elems,
            &["Saved".into()],
            &[],
            false,
        );
        assert!(txt.contains("Toast · com.android.settings: \"Saved\""));
        assert!(txt.contains("[1] button \"Search\" @540,182"));
        assert!(txt.contains("[2] input hint \"Type query\" @210,182 (focused)"));
        assert_eq!(refs.len(), 2);
    }
}
