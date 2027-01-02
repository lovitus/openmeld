use anyhow::{anyhow, Context, Result};
use bytes::{BufMut, Bytes, BytesMut};
use meld_apk::{inspect_package_file, PackageMetadata};
use meld_protocol::{
    AppEntry, CallAudioFrameHeader, ControlMessage, FastInputEvent, FrameType, FsEntry,
    UiNodeSummary, VideoFrameHeader, WireFrame,
};
use meld_storage::BoundedVfsCache;
use parking_lot::{Mutex, RwLock};
use rand::Rng;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::{BTreeSet, HashMap, VecDeque};
use std::io::Read;
use std::net::SocketAddr;
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, OnceLock};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpSocket, TcpStream};
use tokio::process::Command;
use tokio::sync::{broadcast, mpsc, oneshot, watch, Notify};

pub const DEFAULT_DAEMON_IPC_PORT: u16 = 27183;
pub const DEFAULT_ADB_SERVER_PORT: u16 = 5037;
pub const REMOTE_DEX_PATH: &str = "/data/local/tmp/openmeld-server.dex";
pub const REMOTE_DEX_SHA256_PATH: &str = "/data/local/tmp/openmeld-server.dex.sha256";
pub const REMOTE_APK_SHA256_PATH: &str = "/data/local/tmp/openmeld-helper.apk.sha256";
pub const LEGACY_REMOTE_LOG_PATH: &str = "/data/local/tmp/openmeld-server.log";
pub const LEGACY_REMOTE_ICON_CACHE_PATH: &str = "/data/local/tmp/OpenMeldLock/app_icons_96_v1.dat";
pub const SERVER_MAIN_CLASS: &str = "org.openmeld.server.OpenMeldServer";
pub const HELPER_EXPECTED_VERSION_NAME: &str = "0.7.4";
/// Bulk `FileChunk` slice cap (`32 KiB`) so an in-flight chunk yields to `InputFast` in `< 0.5 ms`.
pub const FILE_CHUNK_SLICE_BYTES: usize = 32 * 1024;

/// POSIX shell command that enumerates every secondary Android user (`uid > 0`) from `pm list users`
/// and provisions `org.openmeld.helper` via `install-existing` when missing, printing `MISSING_UID:<uid>`
/// for any secondary profile where `install-existing` was blocked by ROM policy so the caller can
/// fall back to direct streaming APK install (`--user <uid>`).
pub const WORK_PROFILE_HELPER_PROVISION_SHELL_CMD: &str = concat!(
    "for uid in $(pm list users 2>/dev/null | sed -n 's/.*UserInfo{\\([0-9][0-9]*\\):.*/\\1/p'); do ",
    "if [ \"$uid\" -gt 0 ] 2>/dev/null; then ",
    "if ! pm path --user \"$uid\" org.openmeld.helper 2>/dev/null | grep -q 'package:'; then ",
    "cmd package install-existing --user \"$uid\" org.openmeld.helper >/dev/null 2>&1 || ",
    "pm install-existing --user \"$uid\" org.openmeld.helper >/dev/null 2>&1 || true; ",
    "if ! pm path --user \"$uid\" org.openmeld.helper 2>/dev/null | grep -q 'package:'; then ",
    "pm install-existing --user \"$uid\" org.openmeld.helper >/dev/null 2>&1 || true; ",
    "if ! pm path --user \"$uid\" org.openmeld.helper 2>/dev/null | grep -q 'package:'; then ",
    "printf 'MISSING_UID:%s\\n' \"$uid\"; ",
    "fi; ",
    "fi; ",
    "fi; ",
    "fi; ",
    "done"
);

/// Builds the single-round-trip POSIX shell readiness probe returning 4 space-separated flags:
/// `DEX_OK SOCK_OK APK_OK PROFILE_APK_OK`.
fn build_device_readiness_probe_cmd(dex_sha256: &str, apk_sha256: Option<&str>) -> String {
    let user_enum_sed = "sed -n 's/.*UserInfo{\\([0-9][0-9]*\\):.*/\\1/p'";
    let apk_probe_clause = if let Some(apk_sha) = apk_sha256 {
        format!(
            concat!(
                "APK_OK=0; ",
                "if [ \"$(cat {remote_apk_sha} 2>/dev/null)\" = '{apk_sha}' ] && ",
                "dumpsys package org.openmeld.helper 2>/dev/null | grep -q 'versionName={expected_ver}' && ",
                "pm path --user 0 org.openmeld.helper 2>/dev/null | grep -q 'package:'; ",
                "then APK_OK=1; fi; ",
                "PROFILE_APK_OK=1; ",
                "for uid in $(pm list users 2>/dev/null | {user_enum_sed}); do ",
                "if [ \"$uid\" -gt 0 ] 2>/dev/null; then ",
                "if ! pm path --user \"$uid\" org.openmeld.helper 2>/dev/null | grep -q 'package:'; then ",
                "PROFILE_APK_OK=0; break; ",
                "fi; ",
                "fi; ",
                "done"
            ),
            remote_apk_sha = REMOTE_APK_SHA256_PATH,
            apk_sha = apk_sha,
            expected_ver = HELPER_EXPECTED_VERSION_NAME,
            user_enum_sed = user_enum_sed,
        )
    } else {
        "APK_OK=1; PROFILE_APK_OK=1".to_string()
    };

    format!(
        concat!(
            "if [ -e {legacy_log} ] || [ -e {legacy_icon} ] || [ -e {legacy_icon}.tmp ]; then ",
            "rm -f {legacy_log} {legacy_icon} {legacy_icon}.tmp >/dev/null 2>&1 || true; ",
            "fi; ",
            "DEX_OK=0; if [ -s {remote_dex} ] && [ \"$(cat {remote_dex_sha} 2>/dev/null)\" = '{dex_sha}' ]; then DEX_OK=1; fi; ",
            "SOCK_OK=0; if grep -q ' @openmeld$' /proc/net/unix 2>/dev/null; then SOCK_OK=1; fi; ",
            "{apk_probe_clause}; ",
            "printf '%s %s %s %s\\n' \"$DEX_OK\" \"$SOCK_OK\" \"$APK_OK\" \"$PROFILE_APK_OK\""
        ),
        legacy_log = LEGACY_REMOTE_LOG_PATH,
        legacy_icon = LEGACY_REMOTE_ICON_CACHE_PATH,
        remote_dex = REMOTE_DEX_PATH,
        remote_dex_sha = REMOTE_DEX_SHA256_PATH,
        dex_sha = dex_sha256,
        apk_probe_clause = apk_probe_clause,
    )
}

/// Parses the 4 space-separated readiness flags (`DEX_OK SOCK_OK APK_OK PROFILE_APK_OK`)
/// emitted on the final non-empty line of `build_device_readiness_probe_cmd`.
fn parse_device_readiness_probe(output: &str) -> (bool, bool, bool, bool) {
    let line = output
        .lines()
        .rev()
        .find(|l| !l.trim().is_empty())
        .unwrap_or("");
    let mut flags = line.split_whitespace();
    let dex_ok = flags.next() == Some("1");
    let sock_ok = flags.next() == Some("1");
    let apk_ok = flags.next() == Some("1");
    let profile_apk_ok = flags.next() == Some("1");
    (dex_ok, sock_ok, apk_ok, profile_apk_ok)
}

/// Parses `MISSING_UID:<uid>` markers emitted by `WORK_PROFILE_HELPER_PROVISION_SHELL_CMD`,
/// returning sorted, deduplicated secondary Android user IDs (`uid > 0`) that still require
/// direct streaming APK installation (`--user <uid>`).
pub fn parse_missing_profile_uids(output: &str) -> Vec<u32> {
    let mut uids = BTreeSet::new();
    for line in output.lines() {
        if let Some((_, rest)) = line.trim().split_once("MISSING_UID:") {
            let token = rest.split_whitespace().next().unwrap_or("");
            if let Ok(uid) = token.parse::<u32>() {
                if uid > 0 {
                    uids.insert(uid);
                }
            }
        }
    }
    uids.into_iter().collect()
}

/// Mandatory safety command silently clamping both Android `STREAM_MUSIC` (3) and `STREAM_VOICE_CALL` (0) to `1`
/// (`cmd audio set-stream-volume <stream> 1 0` passes `flags = 0`, avoiding `FLAG_SHOW_UI` volume popups on `Display 0`).
pub const SAFE_VOLUME_CLAMP_SHELL_CMD: &str = concat!(
    "cmd audio set-stream-volume 3 1 0 >/dev/null 2>&1 || ",
    "cmd media_session volume --stream 3 --set 1 >/dev/null 2>&1 || ",
    "media volume --stream 3 --set 1 >/dev/null 2>&1 || true; ",
    "cmd audio set-stream-volume 0 1 0 >/dev/null 2>&1 || ",
    "cmd media_session volume --stream 0 --set 1 >/dev/null 2>&1 || ",
    "media volume --stream 0 --set 1 >/dev/null 2>&1 || true"
);

fn default_true() -> bool {
    true
}

fn default_swipe_duration_ms() -> u64 {
    300
}

fn default_wait_timeout_ms() -> u64 {
    5000
}

fn now_unix_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

/// Exact `OpenMeld` exponential reconnection backoff with bounded jitter:
/// `base_ms = min(60000, 2000 << min(attempt, 6))`
/// `jitter_ms = (attempt == 0) ? 0 : rand(0..=base_ms / 5)`
/// `delay_ms = min(60000, base_ms + jitter_ms)`
pub struct ReconnectBackoff;

impl ReconnectBackoff {
    pub const MAX_DELAY_MS: u64 = 60_000;
    pub const INITIAL_BASE_MS: u64 = 2_000;

    pub fn base_delay_ms(attempt: u32) -> u64 {
        let shift = attempt.min(6);
        (Self::INITIAL_BASE_MS << shift).min(Self::MAX_DELAY_MS)
    }

    pub fn delay_with_jitter_sample(attempt: u32, jitter_ms: u64) -> Duration {
        let base = Self::base_delay_ms(attempt);
        let bounded_jitter = if attempt == 0 {
            0
        } else {
            jitter_ms.min(base / 5)
        };
        Duration::from_millis((base + bounded_jitter).min(Self::MAX_DELAY_MS))
    }

    pub fn delay(attempt: u32) -> Duration {
        let base = Self::base_delay_ms(attempt);
        let jitter = if attempt == 0 {
            0
        } else {
            rand::thread_rng().gen_range(0..=(base / 5))
        };
        Duration::from_millis((base + jitter).min(Self::MAX_DELAY_MS))
    }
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

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AdbTransportReadiness {
    ReadyDevice,
    Unauthorized,
    Offline,
    OtherNonReady,
    Missing,
}

impl AdbTransportReadiness {
    pub fn is_ready_device(self) -> bool {
        self == Self::ReadyDevice
    }

    pub fn needs_stale_purge(self) -> bool {
        !matches!(self, Self::ReadyDevice | Self::Missing)
    }
}

/// Returns `true` when `serial` identifies a wireless TCP `IP:Port` ADB transport.
pub fn is_wireless_tcp_serial(serial: &str) -> bool {
    let s = serial.trim();
    !s.is_empty() && s.contains(':')
}

/// Classifies the current ADB transport readiness of `serial` within a `host:devices-l` snapshot.
pub fn classify_adb_device_state(
    devices: &[AdbDeviceInfo],
    serial: &str,
) -> AdbTransportReadiness {
    let target = serial.trim();
    match devices.iter().find(|d| d.serial.trim() == target) {
        Some(dev) => match dev.state.trim() {
            "device" => AdbTransportReadiness::ReadyDevice,
            "unauthorized" => AdbTransportReadiness::Unauthorized,
            "offline" => AdbTransportReadiness::Offline,
            _ => AdbTransportReadiness::OtherNonReady,
        },
        None => AdbTransportReadiness::Missing,
    }
}

fn wireless_adb_handshake_timeout_message(saw_unauthorized: bool) -> &'static str {
    if saw_unauthorized {
        "device unauthorized: 请在手机/平板屏幕上勾选「一律允许」并点击「允许调试」，然后再次点击连接"
    } else {
        "device offline: 无线 ADB 端口已连通但 ADB 握手未就绪（请确认手机开发者选项中的「无线调试 / USB调试」处于开启状态，若为小米/澎湃系统请同时确认未休眠断连）"
    }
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

/// Opens an outbound TCP stream with `TCP_NODELAY` configured before the SYN handshake whenever
/// `addr` is a socket IP literal, and always re-asserted on the connected `TcpStream`.
async fn connect_tcp_stream_nodelay(addr: &str) -> std::io::Result<TcpStream> {
    if let Ok(sock_addr) = addr.parse::<SocketAddr>() {
        let socket = if sock_addr.is_ipv4() {
            TcpSocket::new_v4()?
        } else {
            TcpSocket::new_v6()?
        };
        let _ = socket.set_nodelay(true);
        let stream = socket.connect(sock_addr).await?;
        let _ = stream.set_nodelay(true);
        Ok(stream)
    } else {
        let stream = TcpStream::connect(addr).await?;
        let _ = stream.set_nodelay(true);
        Ok(stream)
    }
}

fn sha256_hex_lowercase(bytes: &[u8]) -> String {
    let digest = Sha256::digest(bytes);
    let mut out = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write;
        let _ = write!(&mut out, "{b:02x}");
    }
    out
}

async fn connect_adb_smart_socket() -> Result<TcpStream> {
    let addr = resolve_adb_server_addr();
    let stream = tokio::time::timeout(
        Duration::from_millis(450),
        connect_tcp_stream_nodelay(&addr),
    )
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
    if len > 8 * 1024 * 1024 {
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

fn posix_single_quote(s: &str) -> String {
    format!("'{}'", s.replace('\'', "'\\''"))
}

fn is_safe_android_package_name(pkg: &str) -> bool {
    !pkg.is_empty()
        && pkg.len() <= 255
        && pkg.contains('.')
        && pkg
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'.')
}

fn parse_pm_install_session_id(out: &str) -> Option<String> {
    let start = out.find('[')?;
    let rest = &out[start + 1..];
    let end = rest.find(']')?;
    let digits = rest[..end].trim();
    if !digits.is_empty() && digits.bytes().all(|b| b.is_ascii_digit()) {
        Some(digits.to_string())
    } else {
        None
    }
}

type SerialServerInitLockMap = Mutex<HashMap<String, Arc<tokio::sync::Mutex<()>>>>;

fn shared_server_init_locks() -> Arc<SerialServerInitLockMap> {
    static SERVER_INIT_LOCKS: OnceLock<Arc<SerialServerInitLockMap>> = OnceLock::new();
    SERVER_INIT_LOCKS
        .get_or_init(|| Arc::new(Mutex::new(HashMap::new())))
        .clone()
}

fn adb_daemon_start_lock() -> &'static tokio::sync::Mutex<()> {
    static ADB_DAEMON_START_LOCK: OnceLock<tokio::sync::Mutex<()>> = OnceLock::new();
    ADB_DAEMON_START_LOCK.get_or_init(|| tokio::sync::Mutex::new(()))
}

fn bundled_adb_candidates(base_dir: &Path, adb_name: &str) -> [PathBuf; 4] {
    [
        base_dir.join("Payload").join("platform-tools").join(adb_name),
        base_dir.join("platform-tools").join(adb_name),
        base_dir.join("adb").join(adb_name),
        base_dir.join("resources").join("platform-tools").join(adb_name),
    ]
}

fn macos_app_bundle_parent_adb_candidates(exe_parent: &Path, adb_name: &str) -> [PathBuf; 3] {
    [
        exe_parent
            .join("Resources")
            .join("Payload")
            .join("platform-tools")
            .join(adb_name),
        exe_parent
            .join("Resources")
            .join("platform-tools")
            .join(adb_name),
        exe_parent
            .join("Helpers")
            .join("platform-tools")
            .join(adb_name),
    ]
}

#[cfg(any(unix, test))]
fn unix_system_adb_fallbacks() -> [&'static Path; 5] {
    [
        Path::new("/opt/homebrew/bin/adb"),
        Path::new("/usr/local/bin/adb"),
        Path::new("/opt/homebrew/share/android-commandlinetools/platform-tools/adb"),
        Path::new("/usr/local/share/android-commandlinetools/platform-tools/adb"),
        Path::new("/opt/local/bin/adb"),
    ]
}

#[allow(clippy::too_many_arguments)]
fn resolve_adb_path_from_env(
    explicit_path: Option<PathBuf>,
    exe_dir: Option<&Path>,
    cwd: Option<&Path>,
    android_home: Option<&std::ffi::OsStr>,
    android_sdk_root: Option<&std::ffi::OsStr>,
    local_app_data: Option<&std::ffi::OsStr>,
    home_dir: Option<&std::ffi::OsStr>,
    system_fallbacks: &[&Path],
    adb_name: &str,
) -> PathBuf {
    if let Some(p) = explicit_path {
        if p.is_file() {
            return p;
        }
        for candidate in bundled_adb_candidates(&p, adb_name) {
            if candidate.is_file() {
                return candidate;
            }
        }
        for candidate in macos_app_bundle_parent_adb_candidates(&p, adb_name) {
            if candidate.is_file() {
                return candidate;
            }
        }
        let contents_dir = p.join("Contents");
        for candidate in macos_app_bundle_parent_adb_candidates(&contents_dir, adb_name) {
            if candidate.is_file() {
                return candidate;
            }
        }
    }

    if let Some(dir) = exe_dir {
        for candidate in bundled_adb_candidates(dir, adb_name) {
            if candidate.is_file() {
                return candidate;
            }
        }
        if let Some(exe_parent) = dir.parent() {
            for candidate in macos_app_bundle_parent_adb_candidates(exe_parent, adb_name) {
                if candidate.is_file() {
                    return candidate;
                }
            }
        }
    }

    if let Some(dir) = cwd {
        for candidate in bundled_adb_candidates(dir, adb_name) {
            if candidate.is_file() {
                return candidate;
            }
        }
    }

    for sdk in [android_home, android_sdk_root].into_iter().flatten() {
        if !sdk.is_empty() {
            let candidate = PathBuf::from(sdk).join("platform-tools").join(adb_name);
            if candidate.is_file() {
                return candidate;
            }
        }
    }

    if let Some(local) = local_app_data {
        if !local.is_empty() {
            let candidate = PathBuf::from(local)
                .join("Android")
                .join("Sdk")
                .join("platform-tools")
                .join(adb_name);
            if candidate.is_file() {
                return candidate;
            }
        }
    }

    if let Some(home) = home_dir {
        if !home.is_empty() {
            let home_path = PathBuf::from(home);
            let home_sdk_candidates = [
                home_path
                    .join("Library")
                    .join("Android")
                    .join("sdk")
                    .join("platform-tools")
                    .join(adb_name),
                home_path
                    .join("Android")
                    .join("Sdk")
                    .join("platform-tools")
                    .join(adb_name),
            ];
            for candidate in home_sdk_candidates {
                if candidate.is_file() {
                    return candidate;
                }
            }
        }
    }

    for fallback in system_fallbacks {
        if fallback.is_file() {
            return (*fallback).to_path_buf();
        }
    }

    PathBuf::from(adb_name)
}

#[derive(Clone)]
pub struct AdbBridge {
    adb_path: PathBuf,
    server_init_locks: Arc<SerialServerInitLockMap>,
}

impl AdbBridge {
    fn with_path(adb_path: PathBuf) -> Self {
        Self {
            adb_path,
            server_init_locks: shared_server_init_locks(),
        }
    }

    pub fn discover(explicit_path: Option<PathBuf>) -> Self {
        let adb_name = if cfg!(windows) { "adb.exe" } else { "adb" };
        let exe_dir = std::env::current_exe()
            .ok()
            .and_then(|exe| exe.parent().map(Path::to_path_buf));
        let cwd = std::env::current_dir().ok();
        let android_home = std::env::var_os("ANDROID_HOME");
        let android_sdk_root = std::env::var_os("ANDROID_SDK_ROOT");
        #[cfg(windows)]
        let local_app_data = std::env::var_os("LOCALAPPDATA");
        #[cfg(not(windows))]
        let local_app_data: Option<std::ffi::OsString> = None;
        let home_dir = std::env::var_os("HOME");
        #[cfg(unix)]
        let unix_fallbacks = unix_system_adb_fallbacks();
        #[cfg(unix)]
        let system_fallbacks: &[&Path] = &unix_fallbacks;
        #[cfg(not(unix))]
        let system_fallbacks: &[&Path] = &[];

        Self::with_path(resolve_adb_path_from_env(
            explicit_path,
            exe_dir.as_deref(),
            cwd.as_deref(),
            android_home.as_deref(),
            android_sdk_root.as_deref(),
            local_app_data.as_deref(),
            home_dir.as_deref(),
            system_fallbacks,
            adb_name,
        ))
    }

    pub fn adb_path(&self) -> &Path {
        &self.adb_path
    }

    fn server_init_lock(&self, serial: &str) -> Arc<tokio::sync::Mutex<()>> {
        let key = serial.trim();
        let mut map = self.server_init_locks.lock();
        if let Some(existing) = map.get(key) {
            return Arc::clone(existing);
        }
        let created = Arc::new(tokio::sync::Mutex::new(()));
        map.insert(key.to_string(), Arc::clone(&created));
        created
    }

    /// Spawns `adb start-server` with `Stdio::null()` (preventing Windows daemon pipe-inheritance deadlocks)
    /// ONLY when `127.0.0.1:5037` is not yet listening.
    pub async fn start_daemon_if_needed(&self) -> Result<()> {
        if connect_adb_smart_socket().await.is_ok() {
            return Ok(());
        }
        let _start_guard = adb_daemon_start_lock().lock().await;
        if connect_adb_smart_socket().await.is_ok() {
            return Ok(());
        }

        let port: u16 = std::env::var("ANDROID_ADB_SERVER_PORT")
            .ok()
            .and_then(|p| p.parse().ok())
            .unwrap_or(DEFAULT_ADB_SERVER_PORT);
        let port_str = port.to_string();

        let mut cmd = Command::new(&self.adb_path);
        #[cfg(windows)]
        {
            #[allow(unused_imports)]
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x08000000); // CREATE_NO_WINDOW
        }
        cmd.stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null());
        cmd.args(["-P", &port_str, "start-server"]);

        let status = tokio::time::timeout(Duration::from_secs(8), cmd.status())
            .await
            .with_context(|| format!("adb start-server timed out ({})", self.adb_path.display()))?
            .with_context(|| {
                format!(
                    "failed to launch bundled/system adb ({})",
                    self.adb_path.display()
                )
            })?;

        for _ in 0..25 {
            if connect_adb_smart_socket().await.is_ok() {
                return Ok(());
            }
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
        if connect_adb_smart_socket().await.is_ok() {
            return Ok(());
        }
        Err(anyhow!(
            "adb start-server exited ({status}) but 127.0.0.1:{port} is not listening (adb={})",
            self.adb_path.display()
        ))
    }

    /// Opens a `TCP_NODELAY` smart-socket connection to `127.0.0.1:5037`, starting `adb start-server`
    /// once if the ADB daemon is not yet listening.
    pub async fn connect_smart_socket(&self) -> Result<TcpStream> {
        if let Ok(stream) = connect_adb_smart_socket().await {
            return Ok(stream);
        }
        self.start_daemon_if_needed().await?;
        connect_adb_smart_socket().await
    }

    /// Opens a device-targeted ADB transport stream (`host:transport:<serial>` -> `<service>`).
    pub async fn smart_open_transport(&self, serial: &str, service: &str) -> Result<TcpStream> {
        let mut stream = self.connect_smart_socket().await?;
        adb_smart_request(&mut stream, &format!("host:transport:{serial}")).await?;
        adb_smart_request(&mut stream, service).await?;
        Ok(stream)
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
        let mut stream = self.connect_smart_socket().await?;
        adb_smart_request(&mut stream, "host:devices-l").await?;
        let text = adb_smart_read_len_string(&mut stream).await?;
        Ok(parse_adb_devices_l(&text))
    }

    /// Continuous zero-polling `host:track-devices-l` smart-socket device watcher with `ReconnectBackoff`.
    pub async fn track_devices(
        &self,
    ) -> Result<(mpsc::Receiver<Vec<AdbDeviceInfo>>, tokio::task::AbortHandle)> {
        let bridge = self.clone();
        let (tx, rx) = mpsc::channel::<Vec<AdbDeviceInfo>>(16);
        let join = tokio::spawn(async move {
            let mut attempt = 0u32;
            loop {
                match bridge.connect_smart_socket().await {
                    Ok(mut stream) => {
                        if adb_smart_request(&mut stream, "host:track-devices-l")
                            .await
                            .is_ok()
                        {
                            attempt = 0;
                            while let Ok(snapshot) = adb_smart_read_len_string(&mut stream).await {
                                if tx.send(parse_adb_devices_l(&snapshot)).await.is_err() {
                                    return;
                                }
                            }
                        }
                    }
                    Err(_) => {}
                }
                if tx.is_closed() {
                    return;
                }
                tokio::time::sleep(ReconnectBackoff::delay(attempt)).await;
                attempt = attempt.saturating_add(1);
            }
        });
        Ok((rx, join.abort_handle()))
    }

    /// Starts an event-driven `AdbDeviceTracker` backed by ADB's push-based `host:track-devices-l`
    /// TCP smart-socket stream (`0.00%` idle CPU, zero interval polling timers).
    pub fn start_device_tracker(&self) -> AdbDeviceTracker {
        AdbDeviceTracker::start(self.clone())
    }

    /// Queries ADB server protocol version via `host:version` TCP smart-socket.
    pub async fn smart_host_version(&self) -> Result<u32> {
        let mut stream = self.connect_smart_socket().await?;
        adb_smart_request(&mut stream, "host:version").await?;
        let hex_ver = adb_smart_read_len_string(&mut stream).await?;
        u32::from_str_radix(hex_ver.trim(), 16).context("invalid host:version hex reply")
    }

    /// Sets up an ADB port forward (`tcp:0 -> <remote_spec>`, e.g. `localabstract:openmeld` or `tcp:12969`)
    /// over the `127.0.0.1:5037` smart-socket.
    pub async fn smart_forward_port(&self, serial: &str, remote_spec: &str) -> Result<u16> {
        let mut stream = self.connect_smart_socket().await?;
        let req = format!("host-serial:{serial}:forward:tcp:0;{remote_spec}");
        adb_smart_request(&mut stream, &req).await?;
        adb_smart_read_status(&mut stream).await?;
        let port_str = adb_smart_read_len_string(&mut stream).await?;
        port_str
            .trim()
            .parse::<u16>()
            .with_context(|| format!("invalid allocated forward port: {}", port_str.trim()))
    }

    pub async fn smart_forward_tcp(&self, serial: &str, remote_port: u16) -> Result<u16> {
        self.smart_forward_port(serial, &format!("tcp:{remote_port}"))
            .await
    }

    pub async fn smart_remove_forward(&self, serial: &str, local_port: u16) -> Result<()> {
        let mut stream = self.connect_smart_socket().await?;
        let req = format!("host-serial:{serial}:killforward:tcp:{local_port}");
        adb_smart_request(&mut stream, &req).await?;
        adb_smart_read_status(&mut stream).await
    }

    /// Executes a command over legacy ADB Shell v1 (`shell:<cmd>`) directly over `127.0.0.1:5037`
    /// and reads stdout to EOF under `timeout` without spawning an `adb` CLI subprocess.
    pub async fn smart_shell_v1(
        &self,
        serial: &str,
        command: &str,
        timeout: Duration,
    ) -> Result<String> {
        tokio::time::timeout(timeout, async {
            let mut stream = self
                .smart_open_transport(serial, &format!("shell:{command}"))
                .await?;
            let mut out_buf = Vec::new();
            stream.read_to_end(&mut out_buf).await?;
            Ok::<String, anyhow::Error>(String::from_utf8_lossy(&out_buf).into_owned())
        })
        .await
        .context("ADB shell v1 timed out")?
    }

    /// Executes a command over ADB Shell v2 (`shell,v2,raw:<cmd>`, 5-byte LE framing) directly over `127.0.0.1:5037`.
    pub async fn smart_shell_v2(
        &self,
        serial: &str,
        command: &str,
        stdin_bytes: &[u8],
        timeout: Duration,
    ) -> Result<(String, String, u8)> {
        let mut cursor = std::io::Cursor::new(stdin_bytes);
        self.smart_shell_v2_streaming_stdin(serial, command, &mut cursor, timeout)
            .await
    }

    /// Executes an ADB Shell v2 command while streaming arbitrary-sized stdin in 64 KiB `ShellPacket::Stdin` (0) frames.
    /// Avoids allocating a 64 KiB buffer when `stdin_reader` is empty or small (`<= 4 KiB`).
    pub async fn smart_shell_v2_streaming_stdin<R: AsyncRead + Unpin>(
        &self,
        serial: &str,
        command: &str,
        stdin_reader: &mut R,
        timeout: Duration,
    ) -> Result<(String, String, u8)> {
        tokio::time::timeout(timeout, async {
            let mut stream = self
                .smart_open_transport(serial, &format!("shell,v2,raw:{command}"))
                .await?;

            let mut small_probe = [0u8; 4096];
            let first_n = stdin_reader.read(&mut small_probe).await?;
            if first_n > 0 {
                let mut first_hdr = [0u8; 5];
                first_hdr[0] = 0; // ShellPacket::Stdin
                first_hdr[1..5].copy_from_slice(&(first_n as u32).to_le_bytes());
                stream.write_all(&first_hdr).await?;
                stream.write_all(&small_probe[..first_n]).await?;

                if first_n == small_probe.len() {
                    let mut pkt = vec![0u8; 5 + 65536];
                    loop {
                        let n = stdin_reader.read(&mut pkt[5..]).await?;
                        if n == 0 {
                            break;
                        }
                        pkt[0] = 0; // ShellPacket::Stdin
                        pkt[1..5].copy_from_slice(&(n as u32).to_le_bytes());
                        stream.write_all(&pkt[..5 + n]).await?;
                    }
                }
            }
            // ShellPacket::CloseStdin = 4
            stream.write_all(&[4u8, 0, 0, 0, 0]).await?;
            stream.flush().await?;

            let mut stdout_buf = Vec::new();
            let mut stderr_buf = Vec::new();
            let exit_code: u8;
            let mut hdr = [0u8; 5];
            loop {
                stream.read_exact(&mut hdr).await?;
                let pkt_id = hdr[0];
                let pkt_len = u32::from_le_bytes([hdr[1], hdr[2], hdr[3], hdr[4]]) as usize;
                if pkt_len > 32 * 1024 * 1024 {
                    return Err(anyhow!("ADB shell v2 packet exceeds 32 MiB"));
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
            Ok::<(String, String, u8), anyhow::Error>((
                String::from_utf8_lossy(&stdout_buf).into_owned(),
                String::from_utf8_lossy(&stderr_buf).into_owned(),
                exit_code,
            ))
        })
        .await
        .context("ADB shell v2 timed out")?
    }

    /// Streams a file directly to Android via the native ADB `sync:` (`SEND`) binary protocol (zero `adb push` subprocess!).
    pub async fn smart_sync_push_reader<R: AsyncRead + Unpin>(
        &self,
        serial: &str,
        remote_path: &str,
        mode: u32,
        mtime_sec: u32,
        reader: &mut R,
    ) -> Result<()> {
        let mut stream = self.smart_open_transport(serial, "sync:").await?;
        let spec = format!("{remote_path},{mode}");
        let mut send_hdr = Vec::with_capacity(8 + spec.len());
        send_hdr.extend_from_slice(b"SEND");
        send_hdr.extend_from_slice(&(spec.len() as u32).to_le_bytes());
        send_hdr.extend_from_slice(spec.as_bytes());
        stream.write_all(&send_hdr).await?;

        let mut pkt = vec![0u8; 8 + 65536];
        pkt[0..4].copy_from_slice(b"DATA");
        loop {
            let n = reader.read(&mut pkt[8..]).await?;
            if n == 0 {
                break;
            }
            pkt[4..8].copy_from_slice(&(n as u32).to_le_bytes());
            stream.write_all(&pkt[..8 + n]).await?;
        }

        let mut done_hdr = [0u8; 8];
        done_hdr[0..4].copy_from_slice(b"DONE");
        done_hdr[4..8].copy_from_slice(&mtime_sec.to_le_bytes());
        stream.write_all(&done_hdr).await?;
        stream.flush().await?;

        let mut resp_hdr = [0u8; 8];
        stream.read_exact(&mut resp_hdr).await?;
        let tag = &resp_hdr[0..4];
        let msg_len =
            u32::from_le_bytes([resp_hdr[4], resp_hdr[5], resp_hdr[6], resp_hdr[7]]) as usize;
        if tag == b"OKAY" {
            Ok(())
        } else if tag == b"FAIL" {
            let mut err_buf = vec![0u8; msg_len.min(65536)];
            if !err_buf.is_empty() {
                let _ = stream.read_exact(&mut err_buf).await;
            }
            Err(anyhow!(
                "ADB sync SEND failed for {remote_path}: {}",
                String::from_utf8_lossy(&err_buf)
            ))
        } else {
            Err(anyhow!(
                "unexpected ADB sync reply: {:?}",
                String::from_utf8_lossy(tag)
            ))
        }
    }

    /// Zero-temp-file single-APK streaming installer via native ADB smart-socket:
    /// streams exact `<length>` APK bytes directly into `exec:cmd package install -r -t -S <length>`.
    pub async fn smart_install_apk_stream<R: AsyncRead + Unpin>(
        &self,
        serial: &str,
        apk_reader: &mut R,
        length: u64,
        extra_flags: &str,
    ) -> Result<String> {
        let svc = if extra_flags.trim().is_empty() {
            format!("exec:cmd package install -r -t -S {length}")
        } else {
            format!("exec:cmd package install -r -t {} -S {length}", extra_flags.trim())
        };
        let mut stream = self.smart_open_transport(serial, &svc).await?;
        let mut buf = vec![0u8; 65536];
        let mut remaining = length;
        while remaining > 0 {
            let to_read = (remaining.min(buf.len() as u64)) as usize;
            let n = apk_reader.read(&mut buf[..to_read]).await?;
            if n == 0 {
                return Err(anyhow!(
                    "unexpected EOF while streaming APK ({remaining} bytes remaining)"
                ));
            }
            stream.write_all(&buf[..n]).await?;
            remaining -= n as u64;
        }
        stream.flush().await?;

        let mut reply_bytes = Vec::new();
        stream.read_to_end(&mut reply_bytes).await?;
        let reply = String::from_utf8_lossy(&reply_bytes).trim().to_string();
        if !reply.contains("Success") {
            return Err(anyhow!(
                "{}",
                if reply.is_empty() {
                    "package install returned empty response".to_string()
                } else {
                    reply
                }
            ));
        }
        Ok(reply)
    }

    /// Lists connected Android devices via native TCP smart-socket (`127.0.0.1:5037` `host:devices-l`).
    pub async fn list_devices(&self) -> Result<Vec<AdbDeviceInfo>> {
        self.list_devices_smart_socket().await
    }

    pub async fn pair_wireless(&self, host_port: &str, pairing_code: &str) -> Result<String> {
        let mut stream = self.connect_smart_socket().await?;
        let svc = format!("host:pair:{pairing_code}:{host_port}");
        adb_smart_request(&mut stream, &svc).await?;
        let reply = adb_smart_read_len_string(&mut stream).await?;
        if reply.starts_with("Successfully paired") {
            Ok(reply)
        } else {
            Err(anyhow!(reply))
        }
    }

    async fn send_host_connect(&self, host_port: &str) -> Result<String> {
        let mut stream = self.connect_smart_socket().await?;
        let svc = format!("host:connect:{host_port}");
        adb_smart_request(&mut stream, &svc).await?;
        let reply = adb_smart_read_len_string(&mut stream).await?;
        let trimmed = reply.trim_start();
        if trimmed.starts_with("connected to") || trimmed.starts_with("already connected") {
            Ok(reply)
        } else {
            Err(anyhow!(reply))
        }
    }

    pub async fn connect_wireless(&self, host_port: &str) -> Result<String> {
        let host_port = host_port.trim();
        if host_port.is_empty() {
            return Err(anyhow!("empty wireless ADB host:port"));
        }

        // Step 1: Purge stale non-`device` transport (e.g. half-closed `offline` or `unauthorized`)
        // BEFORE issuing `host:connect:`, so `adb server` does not short-circuit with "already connected".
        if let Ok(devices) = self.list_devices().await {
            if classify_adb_device_state(&devices, host_port).needs_stale_purge() {
                let _ = self.disconnect_wireless(host_port).await;
                tokio::time::sleep(Duration::from_millis(100)).await;
            }
        }

        // Step 2: Connect + force disconnect/reconnect if `adb server` replied "already connected"
        // while `host_port` is missing or still not in `"device"` state.
        let mut reply = self.send_host_connect(host_port).await?;
        if reply.trim_start().starts_with("already connected") {
            let ready = self
                .list_devices()
                .await
                .map(|devs| classify_adb_device_state(&devs, host_port).is_ready_device())
                .unwrap_or(false);
            if !ready {
                let _ = self.disconnect_wireless(host_port).await;
                tokio::time::sleep(Duration::from_millis(120)).await;
                reply = self.send_host_connect(host_port).await?;
            }
        }

        // Step 3: Wait for ADB `CNXN` + RSA `AUTH` challenge-response handshake to reach `"device"`
        // (up to 6s for `offline -> device` with one automatic +2.2s retry, or up to 22s if `"unauthorized"`
        // so the user has time to tap "允许调试" on the phone screen in a single click).
        let start = Instant::now();
        let mut retried_offline = false;
        let mut saw_unauthorized = false;
        loop {
            if let Ok(devices) = self.list_devices().await {
                match classify_adb_device_state(&devices, host_port) {
                    AdbTransportReadiness::ReadyDevice => {
                        return Ok(reply);
                    }
                    AdbTransportReadiness::Unauthorized => {
                        saw_unauthorized = true;
                    }
                    AdbTransportReadiness::Offline => {
                        if !retried_offline && start.elapsed() >= Duration::from_millis(2200) {
                            retried_offline = true;
                            let _ = self.disconnect_wireless(host_port).await;
                            tokio::time::sleep(Duration::from_millis(120)).await;
                            if let Ok(fresh_reply) = self.send_host_connect(host_port).await {
                                reply = fresh_reply;
                            }
                        }
                    }
                    AdbTransportReadiness::OtherNonReady | AdbTransportReadiness::Missing => {}
                }
            }

            let max_wait = Duration::from_secs(if saw_unauthorized { 22 } else { 6 });
            if start.elapsed() >= max_wait {
                break;
            }
            tokio::time::sleep(Duration::from_millis(150)).await;
        }

        Err(anyhow!(
            "{}",
            wireless_adb_handshake_timeout_message(saw_unauthorized)
        ))
    }

    pub async fn disconnect_wireless(&self, host_port: &str) -> Result<String> {
        let mut stream = self.connect_smart_socket().await?;
        let svc = format!("host:disconnect:{host_port}");
        adb_smart_request(&mut stream, &svc).await?;
        adb_smart_read_len_string(&mut stream).await
    }

    /// Clamps Android `STREAM_MUSIC` (3) and `STREAM_VOICE_CALL` (0) down to minimum safe level (`1 / 15`).
    pub async fn enforce_minimum_safe_volume(&self, serial: &str) -> Result<()> {
        if self
            .smart_shell_v2(serial, SAFE_VOLUME_CLAMP_SHELL_CMD, &[], Duration::from_secs(4))
            .await
            .is_err()
            && self
                .smart_shell_v1(serial, SAFE_VOLUME_CLAMP_SHELL_CMD, Duration::from_secs(4))
                .await
                .is_err()
        {
            let _ = self
                .run_adb(Some(serial), &["shell", SAFE_VOLUME_CLAMP_SHELL_CMD])
                .await;
        }
        Ok(())
    }

    /// Ensures `openmeld-server.dex` and `openmeld-helper.apk` (`versionName == 0.7.4`) are up to date
    /// across both primary `User 0` and any secondary Work Profiles (`uid > 0`), and that `@openmeld`
    /// abstract Unix socket is listening.
    ///
    /// Fast warm path (`< 50 ms`): performs a single combined 4-flag readiness probe
    /// (`DEX_OK SOCK_OK APK_OK PROFILE_APK_OK`) over `shell,v2,raw:` (with legacy `shell:` smart-socket
    /// fallback over `127.0.0.1:5037` before any CLI subprocess). When DEX SHA-256, User 0 APK
    /// SHA-256 + `versionName=0.7.4` + `pm path --user 0`, all secondary user `pm path --user <uid>`, and
    /// `@openmeld` all match and `!force_restart`, returns immediately without re-pushing DEX or restarting
    /// `OpenMeldServer`. Whenever `openmeld-server.dex` changed (or `force_restart` is true), cleanly
    /// terminates the older server (`pkill -f` + `pkill -9 -f`) + any legacy `openmeld_ime_watchdog`
    /// processes, waits for the old `@openmeld` socket to vanish, pushes the updated DEX + `.sha256`,
    /// installs/repairs the `0.7.4` helper APK on User 0 and all Work Profiles (`install-existing` with
    /// `--user <uid>` streaming fallback), and launches the updated DEX with `>/dev/null 2>&1` (`0` Android flash disk writes).
    pub async fn ensure_device_server_ready(
        &self,
        serial: &str,
        dex_local_path: &Path,
        apk_local_path: Option<&Path>,
        lan_listen_port: u16,
        force_restart: bool,
    ) -> Result<()> {
        let serial = serial.trim();
        let serial_lock = self.server_init_lock(serial);
        let _serial_init_guard = serial_lock.lock().await;

        if serial.contains(':') {
            let ready = self
                .list_devices()
                .await
                .map(|devs| classify_adb_device_state(&devs, serial).is_ready_device())
                .unwrap_or(false);
            if !ready {
                self.connect_wireless(serial)
                    .await
                    .with_context(|| format!("wireless ADB reconnect failed for {serial}"))?;
            }
        }

        let dex_bytes = tokio::fs::read(dex_local_path)
            .await
            .with_context(|| format!("server DEX missing at {:?}", dex_local_path))?;
        let dex_sha256 = sha256_hex_lowercase(&dex_bytes);

        let apk_bundle: Option<(&Path, Vec<u8>, String)> = match apk_local_path {
            Some(apk) if apk.exists() => {
                let bytes = tokio::fs::read(apk).await?;
                let sha = sha256_hex_lowercase(&bytes);
                Some((apk, bytes, sha))
            }
            _ => None,
        };

        let probe_cmd = build_device_readiness_probe_cmd(
            &dex_sha256,
            apk_bundle.as_ref().map(|(_, _, sha)| sha.as_str()),
        );

        let probe_out = match self
            .smart_shell_v2(serial, &probe_cmd, &[], Duration::from_secs(10))
            .await
        {
            Ok((stdout, _, _)) => stdout,
            Err(_) => self
                .smart_shell_v1(serial, &probe_cmd, Duration::from_secs(10))
                .await
                .unwrap_or_default(),
        };
        let (dex_ok, sock_ok, apk_ok, profile_apk_ok) = parse_device_readiness_probe(&probe_out);

        if !force_restart && dex_ok && sock_ok && apk_ok && profile_apk_ok {
            return Ok(());
        }

        // Mandatory restart whenever openmeld-server.dex SHA-256 changed, @openmeld is down, or force_restart is requested!
        let need_server_restart = force_restart || !dex_ok || !sock_ok;

        if need_server_restart {
            // 1) Kill any previous OpenMeldServer PID (`pkill -f` SIGTERM -> `pkill -9 -f` SIGKILL)
            //    BEFORE overwriting openmeld-server.dex or re-binding `@openmeld`, wipe any leftover legacy
            //    `openmeld_ime_watchdog` / `ImeWatchdogMain` processes, and wait until `@openmeld` completely
            //    vanishes from `/proc/net/unix` so the new server never hits `Address already in use`
            //    (`[o]...` prevents `pkill -f` matching `sh -c` itself).
            let pre_dex_unlink = if !dex_ok {
                format!(
                    "rm -f {REMOTE_DEX_PATH} {REMOTE_DEX_SHA256_PATH} >/dev/null 2>&1 || true; "
                )
            } else {
                String::new()
            };
            let cleanup_cmd = format!(
                "pkill -f '[o]rg.openmeld.server.OpenMeldServer' >/dev/null 2>&1 || true; \
                 (sleep 0.05 2>/dev/null || sleep 0.1); \
                 pkill -9 -f '[o]rg.openmeld.server.OpenMeldServer' >/dev/null 2>&1 || true; \
                 pkill -f '[o]penmeld_ime_watchdog' >/dev/null 2>&1 || true; \
                 pkill -9 -f '[o]penmeld_ime_watchdog' >/dev/null 2>&1 || true; \
                 pkill -9 -f '[I]meWatchdogMain' >/dev/null 2>&1 || true; \
                 j=0; while [ $j -lt 50 ]; do \
                     grep -q ' @openmeld$' /proc/net/unix 2>/dev/null || break; \
                     pkill -9 -f '[o]rg.openmeld.server.OpenMeldServer' >/dev/null 2>&1 || true; \
                     (sleep 0.03 2>/dev/null || sleep 0.1); \
                     j=$((j+1)); \
                 done; \
                 {pre_dex_unlink}\
                 rm -f {LEGACY_REMOTE_LOG_PATH} {LEGACY_REMOTE_ICON_CACHE_PATH} {LEGACY_REMOTE_ICON_CACHE_PATH}.tmp >/dev/null 2>&1 || true"
            );
            if self
                .smart_shell_v2(serial, &cleanup_cmd, &[], Duration::from_secs(6))
                .await
                .is_err()
                && self
                    .smart_shell_v1(serial, &cleanup_cmd, Duration::from_secs(6))
                    .await
                    .is_err()
            {
                let _ = self.run_adb(Some(serial), &["shell", &cleanup_cmd]).await;
            }
        }

        if !dex_ok {
            let mtime_sec = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_secs() as u32)
                .unwrap_or(1_700_000_000);
            let mut dex_cursor = std::io::Cursor::new(&dex_bytes);
            if self
                .smart_sync_push_reader(
                    serial,
                    REMOTE_DEX_PATH,
                    0o644,
                    mtime_sec,
                    &mut dex_cursor,
                )
                .await
                .is_err()
            {
                let dex_str = dex_local_path
                    .to_str()
                    .ok_or_else(|| anyhow!("invalid dex path"))?;
                self.run_adb(Some(serial), &["push", dex_str, REMOTE_DEX_PATH])
                    .await?;
            }
            let write_dex_sha_cmd =
                format!("printf '%s' '{dex_sha256}' > {REMOTE_DEX_SHA256_PATH}");
            if self
                .smart_shell_v2(serial, &write_dex_sha_cmd, &[], Duration::from_secs(6))
                .await
                .is_err()
                && self
                    .smart_shell_v1(serial, &write_dex_sha_cmd, Duration::from_secs(6))
                    .await
                    .is_err()
            {
                let _ = self
                    .run_adb(Some(serial), &["shell", &write_dex_sha_cmd])
                    .await;
            }
        }

        let mut installed_ok = false;
        if !apk_ok {
            if let Some((apk_path, ref apk_bytes, ref apk_sha)) = apk_bundle {
                let apk_len = apk_bytes.len() as u64;
                let mut apk_cursor = std::io::Cursor::new(apk_bytes.as_slice());
                installed_ok = self
                    .smart_install_apk_stream(serial, &mut apk_cursor, apk_len, "-g")
                    .await
                    .is_ok();
                if !installed_ok {
                    // Handle keystore rotation from older CI builds cleanly
                    let uninstall_cmd = "pm uninstall org.openmeld.helper >/dev/null 2>&1 || true";
                    if self
                        .smart_shell_v2(serial, uninstall_cmd, &[], Duration::from_secs(8))
                        .await
                        .is_err()
                    {
                        let _ = self
                            .smart_shell_v1(serial, uninstall_cmd, Duration::from_secs(8))
                            .await;
                    }
                    let mut retry_cursor = std::io::Cursor::new(apk_bytes.as_slice());
                    installed_ok = self
                        .smart_install_apk_stream(serial, &mut retry_cursor, apk_len, "-g")
                        .await
                        .is_ok();
                }
                if !installed_ok {
                    if let Some(apk_str) = apk_path.to_str() {
                        installed_ok = self
                            .run_adb(Some(serial), &["install", "-r", "-t", "-g", apk_str])
                            .await
                            .is_ok();
                    }
                }
                if installed_ok {
                    let post_apk_cmd = format!(
                        "printf '%s' '{apk_sha}' > {REMOTE_APK_SHA256_PATH}; \
                         am startservice -n org.openmeld.helper/.MeldBridgeService >/dev/null 2>&1 || true"
                    );
                    if self
                        .smart_shell_v2(serial, &post_apk_cmd, &[], Duration::from_secs(8))
                        .await
                        .is_err()
                        && self
                            .smart_shell_v1(serial, &post_apk_cmd, Duration::from_secs(8))
                            .await
                            .is_err()
                    {
                        let _ = self.run_adb(Some(serial), &["shell", &post_apk_cmd]).await;
                    }
                }
            }
        }

        if (!apk_ok || !profile_apk_ok) && (installed_ok || apk_ok) {
            let prov_out = match self
                .smart_shell_v2(
                    serial,
                    WORK_PROFILE_HELPER_PROVISION_SHELL_CMD,
                    &[],
                    Duration::from_secs(12),
                )
                .await
            {
                Ok((stdout, _, _)) => stdout,
                Err(_) => match self
                    .smart_shell_v1(
                        serial,
                        WORK_PROFILE_HELPER_PROVISION_SHELL_CMD,
                        Duration::from_secs(12),
                    )
                    .await
                {
                    Ok(stdout) => stdout,
                    Err(_) => self
                        .run_adb(
                            Some(serial),
                            &["shell", WORK_PROFILE_HELPER_PROVISION_SHELL_CMD],
                        )
                        .await
                        .unwrap_or_default(),
                },
            };

            let missing_uids = parse_missing_profile_uids(&prov_out);
            if !missing_uids.is_empty() {
                if let Some((apk_path, ref apk_bytes, _)) = apk_bundle {
                    let apk_len = apk_bytes.len() as u64;
                    for uid in missing_uids {
                        let mut cursor = std::io::Cursor::new(apk_bytes.as_slice());
                        let extra_flags = format!("-g --user {uid}");
                        let stream_ok = self
                            .smart_install_apk_stream(serial, &mut cursor, apk_len, &extra_flags)
                            .await
                            .is_ok();
                        if !stream_ok {
                            if let Some(apk_str) = apk_path.to_str() {
                                let uid_str = uid.to_string();
                                let _ = self
                                    .run_adb(
                                        Some(serial),
                                        &["install", "-r", "-t", "-g", "--user", &uid_str, apk_str],
                                    )
                                    .await;
                            }
                        }
                    }
                }
            }
        }

        if need_server_restart {
            // 2) Launch OpenMeldServer in its own detached session (`setsid` with `nohup` fallback)
            //    redirected to `>/dev/null 2>&1` (ZERO Android flash storage writes!),
            //    kick companion MeldBridgeService, and poll `/proc/net/unix` at 30ms cadence until
            //    the fresh `@openmeld` abstract socket binds before connecting.
            let launch_script = format!(
                "if command -v setsid >/dev/null 2>&1; then \
                     CLASSPATH={REMOTE_DEX_PATH} setsid app_process / {SERVER_MAIN_CLASS} --port {lan_listen_port} >/dev/null 2>&1 </dev/null & \
                 else \
                     (CLASSPATH={REMOTE_DEX_PATH} nohup app_process / {SERVER_MAIN_CLASS} --port {lan_listen_port} >/dev/null 2>&1 </dev/null &); \
                 fi; \
                 am startservice -n org.openmeld.helper/.MeldBridgeService >/dev/null 2>&1 || true; \
                 i=0; while [ $i -lt 160 ]; do \
                     if grep -q ' @openmeld$' /proc/net/unix 2>/dev/null; then printf 'OPENMELD_READY\\n'; exit 0; fi; \
                     (sleep 0.03 2>/dev/null || sleep 0.1); \
                     i=$((i+1)); \
                 done; \
                 exit 1"
            );
            let (launch_out, launch_err, launch_rc) = match self
                .smart_shell_v2(serial, &launch_script, &[], Duration::from_secs(12))
                .await
            {
                Ok(res) => res,
                Err(_) => match self
                    .smart_shell_v1(serial, &launch_script, Duration::from_secs(12))
                    .await
                {
                    Ok(v1_out) => {
                        let rc: u8 = if v1_out.contains("OPENMELD_READY") { 0 } else { 1 };
                        (v1_out, String::new(), rc)
                    }
                    Err(_) => {
                        let cli_out = self
                            .run_adb(Some(serial), &["shell", &launch_script])
                            .await?;
                        let rc: u8 = if cli_out.contains("OPENMELD_READY") { 0 } else { 1 };
                        (cli_out, String::new(), rc)
                    }
                },
            };
            if launch_rc != 0 || !launch_out.contains("OPENMELD_READY") {
                return Err(anyhow!(
                    "OpenMeldServer failed to bind @openmeld socket (rc={launch_rc}): {} {}",
                    launch_out.trim(),
                    launch_err.trim()
                ));
            }
        }

        Ok(())
    }

    /// Deploys `openmeld-server.dex` and verifies/installs `openmeld-helper.apk` (`versionName=0.7.4`)
    /// across User 0 and secondary Work Profiles entirely over native ADB TCP smart-sockets, starts the
    /// UID 2000 server if needed, and forwards a local TCP port to `localabstract:openmeld`.
    pub async fn bootstrap_device_server(
        &self,
        serial: &str,
        dex_local_path: &Path,
        apk_local_path: Option<&Path>,
        lan_listen_port: u16,
    ) -> Result<u16> {
        self.ensure_device_server_ready(
            serial,
            dex_local_path,
            apk_local_path,
            lan_listen_port,
            false,
        )
        .await?;

        self.smart_forward_port(serial, "localabstract:openmeld")
            .await
    }

    /// Zero-temp-file streaming package installer supporting single `.apk` (`exec:cmd package install -r -t -S <length>`)
    /// and split `.apks / .apkm / .xapk` bundles (`pm install-create -r -S <total>` -> streaming `pm install-write` ->
    /// `pm install-commit`, with `pm install-abandon` rollback on error, plus streaming `sync:` `.obb` push to `/sdcard/Android/obb/<pkg>/`).
    pub async fn install_package_bundle(
        &self,
        serial: &str,
        path: &Path,
    ) -> Result<PackageMetadata> {
        let meta = inspect_package_file(path)?;

        if meta.container_format.eq_ignore_ascii_case("APK") {
            let len = tokio::fs::metadata(path).await?.len();
            let mut file = tokio::fs::File::open(path).await?;
            self.smart_install_apk_stream(serial, &mut file, len, "")
                .await?;
            return Ok(meta);
        }

        // Split bundle (.apks / .xapk / .apkm): index ZIP entries without extracting temp files to disk!
        let mut apk_entries: Vec<(u8, usize, String, u64)> = Vec::new();
        let mut obb_entries: Vec<(usize, String)> = Vec::new();
        {
            let f = std::fs::File::open(path)?;
            let mut archive = zip::ZipArchive::new(f)?;
            for idx in 0..archive.len() {
                let entry = archive.by_index_raw(idx)?;
                let raw_name = entry.name().replace('\\', "/");
                let lower = raw_name.to_ascii_lowercase();
                if lower.ends_with(".apk") {
                    let score = if lower == "base.apk" || lower.ends_with("/base.apk") {
                        0
                    } else if lower.contains("base-") || lower == "base-master.apk" {
                        1
                    } else if !lower.contains("split") && !lower.contains("config.") {
                        2
                    } else {
                        3
                    };
                    apk_entries.push((score, idx, raw_name, entry.size()));
                } else if lower.ends_with(".obb") {
                    let base_name = raw_name
                        .rsplit('/')
                        .next()
                        .unwrap_or("main.obb")
                        .to_string();
                    obb_entries.push((idx, base_name));
                }
            }
        }

        if apk_entries.is_empty() {
            return Err(anyhow!("bundle contains no installable .apk entries"));
        }
        apk_entries.sort_by(|a, b| a.0.cmp(&b.0).then_with(|| a.2.cmp(&b.2)));

        let total_apk_size: u64 = apk_entries.iter().map(|e| e.3).sum();
        let (create_out, create_err, create_rc) = self
            .smart_shell_v2(
                serial,
                &format!("pm install-create -r -t -S {total_apk_size}"),
                &[],
                Duration::from_secs(30),
            )
            .await?;
        if create_rc != 0 || !create_out.trim_start().starts_with("Success") {
            return Err(anyhow!(
                "pm install-create failed: {} {}",
                create_out.trim(),
                create_err.trim()
            ));
        }
        let session_id = parse_pm_install_session_id(&create_out).ok_or_else(|| {
            anyhow!("failed to parse pm install-create session ID from: {create_out}")
        })?;

        let write_and_commit: Result<()> = async {
            for (ord, &(_, zip_idx, _, split_len)) in apk_entries.iter().enumerate() {
                let mut stream = self
                    .smart_open_transport(
                        serial,
                        &format!(
                            "exec:cmd package install-write -S {split_len} {session_id} {ord}.apk -"
                        ),
                    )
                    .await?;

                // Stream ZIP split entry in 64 KiB chunks directly into adbd transport socket
                let path_owned = path.to_path_buf();
                let (chunk_tx, mut chunk_rx) = mpsc::channel::<Result<Vec<u8>>>(8);
                tokio::task::spawn_blocking(move || {
                    let res: Result<()> = (|| {
                        let f = std::fs::File::open(&path_owned)?;
                        let mut archive = zip::ZipArchive::new(f)?;
                        let mut entry = archive.by_index(zip_idx)?;
                        let mut buf = vec![0u8; 65536];
                        loop {
                            let n = entry.read(&mut buf)?;
                            if n == 0 {
                                break;
                            }
                            if chunk_tx.blocking_send(Ok(buf[..n].to_vec())).is_err() {
                                break;
                            }
                        }
                        Ok(())
                    })();
                    if let Err(e) = res {
                        let _ = chunk_tx.blocking_send(Err(e));
                    }
                });

                let mut written = 0u64;
                while let Some(item) = chunk_rx.recv().await {
                    let bytes = item?;
                    stream.write_all(&bytes).await?;
                    written += bytes.len() as u64;
                }
                if written != split_len {
                    return Err(anyhow!(
                        "split {ord}.apk size mismatch (expected {split_len}, streamed {written})"
                    ));
                }
                stream.flush().await?;

                let mut reply_buf = Vec::new();
                stream.read_to_end(&mut reply_buf).await?;
                let reply = String::from_utf8_lossy(&reply_buf);
                if !reply.contains("Success") {
                    return Err(anyhow!(
                        "pm install-write failed for split {ord}: {}",
                        reply.trim()
                    ));
                }
            }

            let (commit_out, commit_err, commit_rc) = self
                .smart_shell_v2(
                    serial,
                    &format!("pm install-commit {session_id}"),
                    &[],
                    Duration::from_secs(180),
                )
                .await?;
            if commit_rc != 0 || !commit_out.contains("Success") {
                return Err(anyhow!(
                    "pm install-commit failed: {} {}",
                    commit_out.trim(),
                    commit_err.trim()
                ));
            }
            Ok(())
        }
        .await;

        if let Err(err) = write_and_commit {
            // Mandatory rollback: abandon staged PackageManager session on failure
            let _ = self
                .smart_shell_v2(
                    serial,
                    &format!("pm install-abandon {session_id}"),
                    &[],
                    Duration::from_secs(10),
                )
                .await;
            return Err(err);
        }

        // Stream any `.obb` expansion payloads directly to `/sdcard/Android/obb/<package_name>/` over `sync:`
        if !obb_entries.is_empty() && is_safe_android_package_name(&meta.package_name) {
            let obb_dir = format!("/sdcard/Android/obb/{}", meta.package_name);
            let _ = self
                .smart_shell_v2(
                    serial,
                    &format!("mkdir -p {}", posix_single_quote(&obb_dir)),
                    &[],
                    Duration::from_secs(10),
                )
                .await?;

            let mtime_sec = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_secs() as u32)
                .unwrap_or(1_700_000_000);

            for (zip_idx, obb_name) in obb_entries {
                let safe_obb: String = obb_name
                    .chars()
                    .map(|c| {
                        if c.is_ascii_alphanumeric() || matches!(c, '.' | '_' | '-') {
                            c
                        } else {
                            '_'
                        }
                    })
                    .collect();
                let remote_obb = format!("{obb_dir}/{safe_obb}");
                let (mut pipe_tx, mut pipe_rx) = tokio::io::duplex(256 * 1024);
                let path_owned = path.to_path_buf();
                let rt_handle = tokio::runtime::Handle::current();

                let producer = tokio::task::spawn_blocking(move || -> Result<()> {
                    let f = std::fs::File::open(&path_owned)?;
                    let mut archive = zip::ZipArchive::new(f)?;
                    let mut entry = archive.by_index(zip_idx)?;
                    let mut buf = vec![0u8; 65536];
                    loop {
                        let n = entry.read(&mut buf)?;
                        if n == 0 {
                            break;
                        }
                        rt_handle.block_on(pipe_tx.write_all(&buf[..n]))?;
                    }
                    rt_handle.block_on(pipe_tx.shutdown())?;
                    Ok(())
                });

                self.smart_sync_push_reader(serial, &remote_obb, 0o664, mtime_sec, &mut pipe_rx)
                    .await?;
                producer
                    .await
                    .map_err(|e| anyhow!("OBB stream reader panicked: {e}"))??;
            }
        }

        Ok(meta)
    }
}

/// Event-driven ADB device watcher backed by `host:track-devices-l` over `127.0.0.1:5037`.
/// Blocks purely on passive TCP socket `await` (`0.00%` idle CPU, zero polling timers) and publishes
/// instantaneous device snapshots over a `tokio::sync::watch` channel.
pub struct AdbDeviceTracker {
    rx: watch::Receiver<Vec<AdbDeviceInfo>>,
    abort: tokio::task::AbortHandle,
}

impl AdbDeviceTracker {
    pub fn start(bridge: AdbBridge) -> Self {
        let (tx, rx) = watch::channel::<Vec<AdbDeviceInfo>>(Vec::new());
        let join = tokio::spawn(async move {
            let mut attempt = 0u32;
            loop {
                if tx.is_closed() {
                    return;
                }
                if let Ok(mut stream) = bridge.connect_smart_socket().await {
                    if adb_smart_request(&mut stream, "host:track-devices-l")
                        .await
                        .is_ok()
                    {
                        attempt = 0;
                        while let Ok(snapshot) = adb_smart_read_len_string(&mut stream).await {
                            let parsed = parse_adb_devices_l(&snapshot);
                            if tx.send(parsed).is_err() {
                                return;
                            }
                        }
                    }
                }
                if tx.is_closed() {
                    return;
                }
                tokio::time::sleep(ReconnectBackoff::delay(attempt)).await;
                attempt = attempt.saturating_add(1);
            }
        });
        Self {
            rx,
            abort: join.abort_handle(),
        }
    }

    /// Returns the latest cached ADB device snapshot without any I/O or allocation beyond cloning the list.
    pub fn devices(&self) -> Vec<AdbDeviceInfo> {
        self.rx.borrow().clone()
    }

    /// Subscribes an additional zero-polling `watch::Receiver` to device plug/unplug transitions.
    pub fn subscribe(&self) -> watch::Receiver<Vec<AdbDeviceInfo>> {
        self.rx.clone()
    }

    pub fn stop(&self) {
        self.abort.abort();
    }
}

impl Drop for AdbDeviceTracker {
    fn drop(&mut self) {
        self.abort.abort();
    }
}

// ==================== Outbound Priority Scheduling & Pointer Coalescing ====================

#[derive(Debug, Clone)]
enum RealTimeQueueItem {
    FastInput(FastInputEvent),
    FrameAck {
        display_id: i32,
        cumulative_bytes: u64,
    },
    RawFrame(WireFrame),
}

#[derive(Default)]
struct CoordinatorQueues {
    high: VecDeque<RealTimeQueueItem>,
    control: VecDeque<WireFrame>,
}

/// Decompiled `MirrorSessionCoordinator` parity:
/// - Eliminates Head-of-Line blocking via 3-tier priority scheduling:
///   1) `high`: `InputFast`, `CallAudioPcm`, `Ping/Pong`, `FrameAck`, `RequestSyncFrame`, `Ime*`, and display/audio commands
///      (drained contiguously into a single reusable `BytesMut` and flushed in ONE `write_all` syscall!)
///   2) `control`: normal RPC/control frames (`FsWriteBegin`, `ListAppsRequest`, large clipboard images), popped one at a time
///      with immediate preemption by `high`, and strictly ahead of bulk `FileChunk`s.
///   3) `tx_bulk_chunks` (in `MeldSession`): 32 KiB `FileChunk` slices (`< 0.5 ms` per slice).
/// - Performs in-place Move (`kind` in `0 | 3 | 4`, `action == 2`) and Hover (`kind == 5`) pointer coalescing keyed by
///   `(kind, action, display_id, pointer_count)` while NEVER dropping `Scroll` (`kind == 1`), `Down` (`action == 0`),
///   `Up` (`action == 1`), `Cancel` (`action == 3`), or `Key` (`kind == 2`), and purging obsolete un-sent `Hover`
///   on the same display whenever `Down`, `Up`, or `Scroll` arrives.
pub struct MirrorSessionCoordinator {
    queues: Mutex<CoordinatorQueues>,
    notify: Notify,
}

impl Default for MirrorSessionCoordinator {
    fn default() -> Self {
        Self::new()
    }
}

impl MirrorSessionCoordinator {
    pub fn new() -> Self {
        Self {
            queues: Mutex::new(CoordinatorQueues {
                high: VecDeque::with_capacity(64),
                control: VecDeque::with_capacity(16),
            }),
            notify: Notify::new(),
        }
    }

    /// Enqueues a `FastInputEvent`, purging any obsolete un-sent `Hover` (`kind == 5`) on the same
    /// `display_id` when `Down` (`0`), `Up` (`1`), or `Scroll` (`kind == 1`) arrives, and coalescing
    /// consecutive un-sent `Move` or `Hover` packets in-place.
    pub fn enqueue_fast_input(&self, ev: FastInputEvent) {
        {
            let mut g = self.queues.lock();
            if ev.action == 0 || ev.action == 1 || ev.kind == 1 {
                g.high.retain(|item| {
                    !matches!(
                        item,
                        RealTimeQueueItem::FastInput(existing)
                            if existing.display_id == ev.display_id && existing.kind == 5
                    )
                });
            }

            let mut coalesced = false;
            if ev.is_coalesceable_move_or_hover() {
                for item in g.high.iter_mut().rev() {
                    match item {
                        RealTimeQueueItem::FastInput(existing)
                            if existing.display_id == ev.display_id =>
                        {
                            if existing.is_coalesceable_move_or_hover()
                                && existing.kind == ev.kind
                                && existing.action == ev.action
                                && existing.pointer_count == ev.pointer_count
                            {
                                *existing = ev;
                                coalesced = true;
                            }
                            // Only coalesce consecutive matching Move/Hover packets on this display!
                            break;
                        }
                        RealTimeQueueItem::RawFrame(f)
                            if f.frame_type == FrameType::ControlJson =>
                        {
                            // Do not coalesce pointer movement across a high-priority control barrier!
                            break;
                        }
                        _ => {}
                    }
                }
            }
            if !coalesced {
                g.high.push_back(RealTimeQueueItem::FastInput(ev));
            }
        }
        self.notify.notify_one();
    }

    /// Enqueues a `ControlMessage`, coalescing un-flushed `FrameAck` credits per `display_id` and
    /// routing real-time interactive messages (`Ime*`, `RequestSyncFrame`, display/audio/call commands)
    /// to the `high` lane ahead of heavy/normal control requests.
    pub fn enqueue_control(&self, msg: &ControlMessage) -> Result<()> {
        if let ControlMessage::FrameAck {
            display_id,
            cumulative_bytes,
        } = *msg
        {
            let mut g = self.queues.lock();
            for item in g.high.iter_mut().rev() {
                if let RealTimeQueueItem::FrameAck {
                    display_id: existing_disp,
                    cumulative_bytes: ref mut existing_bytes,
                } = item
                {
                    if *existing_disp == display_id {
                        *existing_bytes = (*existing_bytes).max(cumulative_bytes);
                        drop(g);
                        self.notify.notify_one();
                        return Ok(());
                    }
                }
            }
            g.high.push_back(RealTimeQueueItem::FrameAck {
                display_id,
                cumulative_bytes,
            });
            drop(g);
            self.notify.notify_one();
            return Ok(());
        }

        let frame = WireFrame::control(msg)?;
        let is_high = msg.is_realtime_priority()
            || matches!(
                msg,
                ControlMessage::ClipboardUpdate {
                    paste_now: true,
                    image_png_b64: None,
                    ..
                }
            );
        if is_high {
            self.enqueue_realtime_frame(frame);
        } else {
            self.enqueue_normal_control_frame(frame);
        }
        Ok(())
    }

    pub fn enqueue_realtime_frame(&self, frame: WireFrame) {
        self.queues
            .lock()
            .high
            .push_back(RealTimeQueueItem::RawFrame(frame));
        self.notify.notify_one();
    }

    pub fn enqueue_normal_control_frame(&self, frame: WireFrame) {
        self.queues.lock().control.push_back(frame);
        self.notify.notify_one();
    }

    pub fn has_pending(&self) -> bool {
        let g = self.queues.lock();
        !g.high.is_empty() || !g.control.is_empty()
    }

    pub async fn notified(&self) {
        self.notify.notified().await;
    }

    /// Atomically drains ALL queued `high`-priority real-time frames directly into `dst`
    /// (`FastInputEvent` encodes via its 50-byte stack array with zero intermediate heap allocations)
    /// so the writer task flushes the entire coalesced batch in ONE single `write_all` syscall.
    pub fn drain_high_into(&self, dst: &mut BytesMut) -> usize {
        let mut g = self.queues.lock();
        if g.high.is_empty() {
            return 0;
        }
        let mut count = 0usize;
        while let Some(item) = g.high.pop_front() {
            match item {
                RealTimeQueueItem::FastInput(ev) => {
                    ev.encode_wire_into(dst);
                    count += 1;
                }
                RealTimeQueueItem::FrameAck {
                    display_id,
                    cumulative_bytes,
                } => {
                    if let Ok(f) = WireFrame::control(&ControlMessage::FrameAck {
                        display_id,
                        cumulative_bytes,
                    }) {
                        f.encode_into(dst);
                        count += 1;
                    }
                }
                RealTimeQueueItem::RawFrame(f) => {
                    f.encode_into(dst);
                    count += 1;
                }
            }
        }
        if g.high.capacity() > 256 {
            g.high.shrink_to(64);
        }
        count
    }

    /// Pops at most ONE normal control frame into `dst`, yielding immediately (`false`) if any
    /// `high`-priority packet is waiting so `InputFast` / `Ime*` always preempts normal RPCs.
    pub fn pop_next_control_into(&self, dst: &mut BytesMut) -> bool {
        let mut g = self.queues.lock();
        if !g.high.is_empty() {
            return false;
        }
        if let Some(frame) = g.control.pop_front() {
            frame.encode_into(dst);
            if g.control.is_empty() && g.control.capacity() > 64 {
                g.control.shrink_to(16);
            }
            true
        } else {
            false
        }
    }

    /// Atomically drains all currently queued `high` and `control` frames in priority order.
    pub fn drain_frames(&self) -> Vec<WireFrame> {
        let mut g = self.queues.lock();
        if g.high.is_empty() && g.control.is_empty() {
            return Vec::new();
        }
        let mut out = Vec::with_capacity(g.high.len() + g.control.len());
        while let Some(item) = g.high.pop_front() {
            match item {
                RealTimeQueueItem::FastInput(ev) => out.push(ev.to_wire_frame()),
                RealTimeQueueItem::FrameAck {
                    display_id,
                    cumulative_bytes,
                } => {
                    if let Ok(f) = WireFrame::control(&ControlMessage::FrameAck {
                        display_id,
                        cumulative_bytes,
                    }) {
                        out.push(f);
                    }
                }
                RealTimeQueueItem::RawFrame(f) => out.push(f),
            }
        }
        while let Some(ctrl_frame) = g.control.pop_front() {
            out.push(ctrl_frame);
        }
        out
    }
}

#[derive(Debug, Clone)]
pub enum SessionEvent {
    Control(ControlMessage),
    /// Unknown future JSON `type` object forwarded verbatim without crashing or disconnecting.
    RawControlJson(String),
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
    let editable = el.editable || el.class_name.to_ascii_lowercase().contains("edittext");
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

/// Formats an accessibility element matching decompiled `McpPresentation.Line` 1:1:
/// `[ref] role "label" @x,y state` (space-separated bare state words: `on`/`off`, `selected`, `focused`, `disabled`).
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

    if el.checkable {
        parts.push(if el.checked { "on" } else { "off" }.to_string());
    }
    if el.selected {
        parts.push("selected".to_string());
    }
    if el.focused {
        parts.push("focused".to_string());
    }
    if !el.enabled {
        parts.push("disabled".to_string());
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
pub fn compute_directional_swipe(
    bounds: [i32; 4],
    direction: &str,
) -> Result<(f32, f32, f32, f32)> {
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

/// Formats an `AppEntry` line for `phone_apps`, tagging Work Profile apps (`user_id > 0` or `is_work_profile`)
/// as `[work user=<id> "<profile>"]` (e.g. `[work user=10 "壶中界"]`) and games as `[game]`.
pub fn format_mcp_app_line(a: &AppEntry) -> String {
    let lbl = if a.label.is_empty() {
        &a.package_name
    } else {
        &a.label
    };
    let is_work = a.user_id > 0 || a.is_work_profile;
    let mut suffix = String::new();
    if is_work {
        let prof = a.profile_name.trim();
        if prof.is_empty() {
            suffix.push_str(&format!(" [work user={}]", a.user_id));
        } else {
            suffix.push_str(&format!(" [work user={} \"{}\"]", a.user_id, prof));
        }
    }
    if a.is_game {
        suffix.push_str(" [game]");
    }
    format!("{lbl} — {}{suffix}", a.package_name)
}

fn strip_app_icons_for_metadata_cache(apps: &[AppEntry]) -> Vec<AppEntry> {
    apps.iter()
        .map(|a| AppEntry {
            package_name: a.package_name.clone(),
            label: a.label.clone(),
            launch_activity: a.launch_activity.clone(),
            version_name: a.version_name.clone(),
            is_system: a.is_system,
            is_game: a.is_game,
            icon_png_b64: None,
            user_id: a.user_id,
            is_work_profile: a.is_work_profile,
            profile_name: a.profile_name.clone(),
        })
        .collect()
}

/// Resolves an app launch query against the device app catalog by exact package name,
/// exact display label (case-insensitive), unique substring match, or package fallback,
/// honoring an optional Android `user_id` (`0` = Personal, `>0` = Work Profile e.g. `10`).
pub fn resolve_launch_target_for_user(
    query: &str,
    requested_user_id: Option<i32>,
    catalog: &[AppEntry],
) -> Result<(String, String, i32)> {
    let trimmed = query.trim();
    if trimmed.is_empty() {
        return Err(anyhow!(
            "phone_launch_app requires a non-empty app name or package"
        ));
    }

    let select_best_entry = |matches: &[&AppEntry]| -> Option<(String, String, i32)> {
        if matches.is_empty() {
            return None;
        }
        let chosen = if let Some(uid) = requested_user_id {
            matches
                .iter()
                .copied()
                .find(|a| a.user_id == uid)
                .unwrap_or(matches[0])
        } else {
            matches
                .iter()
                .copied()
                .find(|a| a.user_id == 0 && !a.is_work_profile)
                .unwrap_or(matches[0])
        };
        let label = if chosen.label.is_empty() {
            chosen.package_name.clone()
        } else {
            chosen.label.clone()
        };
        let resolved_uid = requested_user_id.unwrap_or(chosen.user_id);
        Some((chosen.package_name.clone(), label, resolved_uid))
    };

    let pool: Vec<&AppEntry> = if let Some(uid) = requested_user_id {
        let exact_user: Vec<&AppEntry> = catalog.iter().filter(|a| a.user_id == uid).collect();
        if exact_user.is_empty() {
            catalog.iter().collect()
        } else {
            exact_user
        }
    } else {
        catalog.iter().collect()
    };

    let exact_pkgs: Vec<&AppEntry> = pool
        .iter()
        .copied()
        .filter(|a| a.package_name == trimmed)
        .collect();
    if let Some(hit) = select_best_entry(&exact_pkgs) {
        return Ok(hit);
    }

    let q_lower = trimmed.to_lowercase();
    let exact_labels: Vec<&AppEntry> = pool
        .iter()
        .copied()
        .filter(|a| a.label.to_lowercase() == q_lower)
        .collect();
    let distinct_exact_pkgs: BTreeSet<&str> =
        exact_labels.iter().map(|a| a.package_name.as_str()).collect();
    if distinct_exact_pkgs.len() == 1 {
        if let Some(hit) = select_best_entry(&exact_labels) {
            return Ok(hit);
        }
    }

    let label_matches: Vec<&AppEntry> = pool
        .iter()
        .copied()
        .filter(|a| a.label.to_lowercase().contains(&q_lower))
        .collect();
    let candidates = if !label_matches.is_empty() {
        label_matches
    } else {
        pool.iter()
            .copied()
            .filter(|a| a.package_name.to_lowercase().contains(&q_lower))
            .collect()
    };

    let distinct_pkgs: BTreeSet<&str> =
        candidates.iter().map(|a| a.package_name.as_str()).collect();
    if distinct_pkgs.len() == 1 {
        if let Some(hit) = select_best_entry(&candidates) {
            return Ok(hit);
        }
    }
    if distinct_pkgs.len() > 1 {
        let options: Vec<String> = candidates
            .iter()
            .take(10)
            .map(|a| format_mcp_app_line(a))
            .collect();
        return Err(anyhow!(
            "Several apps match \"{trimmed}\"; call phone_launch_app with one package:\n{}",
            options.join("\n")
        ));
    }

    if trimmed.contains('.') && !trimmed.contains(' ') {
        return Ok((
            trimmed.to_string(),
            trimmed.to_string(),
            requested_user_id.unwrap_or(0),
        ));
    }

    Err(anyhow!(
        "No app matches \"{trimmed}\". Use phone_apps to see installed apps."
    ))
}

/// Resolves an app launch query against the device app catalog by exact package name,
/// exact display label (case-insensitive), unique substring match, or package fallback.
pub fn resolve_launch_target(query: &str, catalog: &[AppEntry]) -> Result<(String, String)> {
    let (pkg, label, _) = resolve_launch_target_for_user(query, None, catalog)?;
    Ok((pkg, label))
}

pub struct MeldSession {
    pub serial: String,
    pub device_hello: RwLock<Option<ControlMessage>>,
    pub mounted_sync_root: RwLock<Option<PathBuf>>,
    pub vfs_cache: Arc<BoundedVfsCache>,
    pub cached_video_configs: RwLock<HashMap<i32, Bytes>>,
    pub cached_video_keyframes: RwLock<HashMap<i32, Bytes>>,
    session_epoch: Instant,
    coordinator: Arc<MirrorSessionCoordinator>,
    tx_bulk_chunks: mpsc::Sender<WireFrame>,
    event_bus: broadcast::Sender<SessionEvent>,
    control_bus: broadcast::Sender<SessionEvent>,
    disconnect_reason: Arc<RwLock<Option<String>>>,
    next_req_id: AtomicU64,
    mcp_step_seq: AtomicU64,
    mcp_paused: AtomicBool,
    mcp_resume_note_pending: AtomicBool,
    pending_control: Arc<Mutex<HashMap<u64, oneshot::Sender<ControlMessage>>>>,
    pending_chunks: Arc<Mutex<HashMap<u64, mpsc::Sender<Bytes>>>>,
    connected: Arc<AtomicBool>,
    last_clipboard_sha256: Mutex<String>,
    latest_clipboard_text: RwLock<Option<String>>,
    mcp_state: Mutex<McpSessionState>,
    cached_apps: RwLock<Vec<AppEntry>>,
    task_aborts: Mutex<Vec<tokio::task::AbortHandle>>,
}

impl MeldSession {
    /// Connects to an Android device over USB/ADB using a direct `TCP_NODELAY` smart-socket transport
    /// (`host:transport:<serial>` -> `localabstract:openmeld`), eliminating the `adb forward` localhost
    /// port-proxy hop and ephemeral port allocation race, with automatic self-healing server restart
    /// and seamless fallback to `adb forward` if direct transport is ever rejected.
    pub async fn connect_usb_adb(
        adb: &AdbBridge,
        serial: String,
        dex_local_path: &Path,
        apk_local_path: Option<&Path>,
        lan_listen_port: u16,
        client_platform: &str,
    ) -> Result<Arc<Self>> {
        adb.ensure_device_server_ready(
            &serial,
            dex_local_path,
            apk_local_path,
            lan_listen_port,
            false,
        )
        .await?;

        for attempt in 0..4 {
            if let Ok(stream) = adb
                .smart_open_transport(&serial, "localabstract:openmeld")
                .await
            {
                let _ = stream.set_nodelay(true);
                return Self::from_stream(serial, stream, client_platform).await;
            }
            if attempt < 3 {
                tokio::time::sleep(Duration::from_millis(25)).await;
            }
        }

        // Self-heal if @openmeld was stale/wedged: force one clean OpenMeldServer restart and retry direct transport
        let _ = adb
            .ensure_device_server_ready(
                &serial,
                dex_local_path,
                apk_local_path,
                lan_listen_port,
                true,
            )
            .await;

        for attempt in 0..6 {
            if let Ok(stream) = adb
                .smart_open_transport(&serial, "localabstract:openmeld")
                .await
            {
                let _ = stream.set_nodelay(true);
                return Self::from_stream(serial, stream, client_platform).await;
            }
            if attempt < 5 {
                tokio::time::sleep(Duration::from_millis(35)).await;
            }
        }

        // Fallback to classic `adb forward` TCP tunnel if a custom ADB server proxy blocks direct localabstract
        let local_port = adb
            .smart_forward_port(&serial, "localabstract:openmeld")
            .await?;
        let addr = format!("127.0.0.1:{local_port}");
        Self::connect_tcp(serial, &addr, client_platform).await
    }

    pub async fn connect_tcp(
        serial: String,
        addr: &str,
        client_platform: &str,
    ) -> Result<Arc<Self>> {
        let mut last_err = None;
        let mut stream_opt = None;
        for _ in 0..20 {
            match connect_tcp_stream_nodelay(addr).await {
                Ok(s) => {
                    let _ = s.set_nodelay(true);
                    stream_opt = Some(s);
                    break;
                }
                Err(e) => {
                    last_err = Some(e);
                    tokio::time::sleep(Duration::from_millis(40)).await;
                }
            }
        }
        let stream =
            stream_opt.ok_or_else(|| anyhow!("failed to connect to {addr}: {:?}", last_err))?;
        Self::from_stream(serial, stream, client_platform).await
    }

    pub async fn from_stream(
        serial: String,
        stream: TcpStream,
        client_platform: &str,
    ) -> Result<Arc<Self>> {
        let _ = stream.set_nodelay(true);
        let (mut reader, mut writer) = stream.into_split();

        let coordinator = Arc::new(MirrorSessionCoordinator::new());
        let (tx_bulk_chunks, mut rx_bulk_chunks) = mpsc::channel::<WireFrame>(128);
        let (event_bus, _) = broadcast::channel::<SessionEvent>(512);
        // Dedicated control-only broadcast channel (1024 slots, isolated from high-rate VideoH264/AudioPcm frames)
        // so DisplayOpened / DisplayOpenFailed / DisplayClosed / Disconnected can NEVER lag or drop!
        let (control_bus, _) = broadcast::channel::<SessionEvent>(1024);
        let disconnect_reason: Arc<RwLock<Option<String>>> = Arc::new(RwLock::new(None));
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
                8 * 1024 * 1024,
                Duration::from_secs(15),
            )),
            cached_video_configs: RwLock::new(HashMap::new()),
            cached_video_keyframes: RwLock::new(HashMap::new()),
            session_epoch: Instant::now(),
            coordinator: coordinator.clone(),
            tx_bulk_chunks,
            event_bus: event_bus.clone(),
            control_bus: control_bus.clone(),
            disconnect_reason: disconnect_reason.clone(),
            next_req_id: AtomicU64::new(1),
            mcp_step_seq: AtomicU64::new(1),
            mcp_paused: AtomicBool::new(false),
            mcp_resume_note_pending: AtomicBool::new(false),
            pending_control: pending_control.clone(),
            pending_chunks: pending_chunks.clone(),
            connected: connected.clone(),
            last_clipboard_sha256: Mutex::new(String::new()),
            latest_clipboard_text: RwLock::new(None),
            mcp_state: Mutex::new(McpSessionState::default()),
            cached_apps: RwLock::new(Vec::new()),
            task_aborts: Mutex::new(Vec::new()),
        });

        // 3-Tier Priority Writer Loop:
        // 1) Coalesces & drains ALL high-priority real-time frames into ONE contiguous `BytesMut` -> single `write_all` syscall!
        // 2) Pops ONE normal control frame at a time (yielding immediately to new `high` arrivals), strictly before `FileChunk`s.
        // 3) Sends at most ONE 32 KiB `FileChunk` (`< 0.5 ms`) before re-checking real-time queues!
        let connected_w = connected.clone();
        let coord_w = coordinator.clone();
        let pending_control_w = pending_control.clone();
        let pending_chunks_w = pending_chunks.clone();
        let event_bus_w = event_bus.clone();
        let control_bus_w = control_bus.clone();
        let disconnect_reason_w = disconnect_reason.clone();
        let writer_join = tokio::spawn(async move {
            let mut write_buf = BytesMut::with_capacity(16 * 1024);
            let mut write_err: Option<String> = None;
            'writer_loop: loop {
                loop {
                    write_buf.clear();
                    if coord_w.drain_high_into(&mut write_buf) > 0 {
                        if let Err(e) = writer.write_all(&write_buf).await {
                            write_err = Some(e.to_string());
                            break 'writer_loop;
                        }
                        continue;
                    }

                    write_buf.clear();
                    if coord_w.pop_next_control_into(&mut write_buf) {
                        if let Err(e) = writer.write_all(&write_buf).await {
                            write_err = Some(e.to_string());
                            break 'writer_loop;
                        }
                        continue;
                    }

                    break;
                }

                if write_buf.capacity() > 64 * 1024 {
                    write_buf = BytesMut::with_capacity(16 * 1024);
                }

                tokio::select! {
                    biased;
                    _ = coord_w.notified() => {}
                    bulk_opt = rx_bulk_chunks.recv() => {
                        match bulk_opt {
                            Some(bulk_frame) => {
                                write_buf.clear();
                                bulk_frame.encode_into(&mut write_buf);
                                if let Err(e) = writer.write_all(&write_buf).await {
                                    write_err = Some(e.to_string());
                                    break 'writer_loop;
                                }
                            }
                            None => {
                                if !coord_w.has_pending() {
                                    break 'writer_loop;
                                }
                            }
                        }
                    }
                }
            }
            if let Some(reason) = write_err {
                {
                    let mut dr = disconnect_reason_w.write();
                    if dr.is_none() {
                        *dr = Some(reason.clone());
                    }
                }
                let was_connected = connected_w.swap(false, Ordering::SeqCst);
                pending_control_w.lock().clear();
                pending_chunks_w.lock().clear();
                if was_connected {
                    let _ = control_bus_w.send(SessionEvent::Disconnected(reason.clone()));
                    let _ = event_bus_w.send(SessionEvent::Disconnected(reason));
                }
            } else {
                connected_w.store(false, Ordering::SeqCst);
            }
        });
        session.task_aborts.lock().push(writer_join.abort_handle());

        // Reader Loop (resilient to unknown future JSON `type` messages!)
        let session_r = session.clone();
        let reader_join = tokio::spawn(async move {
            loop {
                match WireFrame::read_from(&mut reader).await {
                    Ok(frame) => match frame.frame_type {
                        FrameType::Ping => {
                            session_r.coordinator.enqueue_realtime_frame(WireFrame {
                                frame_type: FrameType::Pong,
                                payload: frame.payload,
                            });
                        }
                        FrameType::Pong => {}
                        FrameType::VideoH264 => {
                            if let Ok((hdr, _)) = VideoFrameHeader::parse(frame.payload.clone()) {
                                if hdr.is_config {
                                    session_r
                                        .cached_video_configs
                                        .write()
                                        .insert(hdr.display_id, frame.payload.clone());
                                } else if hdr.is_keyframe && frame.payload.len() <= 512 * 1024 {
                                    session_r
                                        .cached_video_keyframes
                                        .write()
                                        .insert(hdr.display_id, frame.payload.clone());
                                }
                            }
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
                            match serde_json::from_slice::<ControlMessage>(&frame.payload) {
                                Ok(msg) => {
                                    match &msg {
                                        ControlMessage::DeviceHello { .. } => {
                                            *session_r.device_hello.write() = Some(msg.clone());
                                        }
                                        ControlMessage::DeviceTelemetryChanged {
                                            battery_level,
                                            battery_charging,
                                            screen_on,
                                            keyguard_locked,
                                        } => {
                                            if let Some(ControlMessage::DeviceHello {
                                                battery_level: ref mut bl,
                                                battery_charging: ref mut bc,
                                                screen_on: ref mut so,
                                                keyguard_locked: ref mut kl,
                                                ..
                                            }) = *session_r.device_hello.write()
                                            {
                                                if *battery_level >= 0 {
                                                    *bl = Some(*battery_level);
                                                }
                                                *bc = Some(*battery_charging);
                                                *so = Some(*screen_on);
                                                *kl = Some(*keyguard_locked);
                                            }
                                        }
                                        ControlMessage::DisplayPowerChanged {
                                            display_id: 0,
                                            power_on,
                                        } => {
                                            if let Some(ControlMessage::DeviceHello {
                                                screen_on: ref mut so,
                                                ..
                                            }) = *session_r.device_hello.write()
                                            {
                                                *so = Some(*power_on);
                                            }
                                        }
                                        ControlMessage::ListAppsResponse { apps } => {
                                            *session_r.cached_apps.write() =
                                                strip_app_icons_for_metadata_cache(apps);
                                        }
                                        ControlMessage::ClipboardUpdate { text, .. } => {
                                            if let Some(t) = text {
                                                *session_r.latest_clipboard_text.write() =
                                                    Some(t.clone());
                                            }
                                        }
                                        ControlMessage::DisplayClosed { display_id } => {
                                            session_r
                                                .cached_video_configs
                                                .write()
                                                .remove(display_id);
                                            session_r
                                                .cached_video_keyframes
                                                .write()
                                                .remove(display_id);
                                        }
                                        _ => {}
                                    }
                                    if let Some(req_id) = extract_response_req_id(&msg) {
                                        let waiter =
                                            session_r.pending_control.lock().remove(&req_id);
                                        if let Some(w) = waiter {
                                            let _ = w.send(msg);
                                            continue;
                                        }
                                    }
                                    let _ = session_r
                                        .control_bus
                                        .send(SessionEvent::Control(msg.clone()));
                                    let _ = session_r.event_bus.send(SessionEvent::Control(msg));
                                }
                                Err(_) => {
                                    // Unknown future JSON `type` from Android: NEVER crash or disconnect!
                                    if let Ok(val) =
                                        serde_json::from_slice::<serde_json::Value>(&frame.payload)
                                    {
                                        if val.is_object() {
                                            let raw_str =
                                                String::from_utf8_lossy(&frame.payload)
                                                    .into_owned();
                                            let _ = session_r
                                                .control_bus
                                                .send(SessionEvent::RawControlJson(raw_str.clone()));
                                            let _ = session_r
                                                .event_bus
                                                .send(SessionEvent::RawControlJson(raw_str));
                                        }
                                    }
                                }
                            }
                        }
                        FrameType::InputFast => {}
                    },
                    Err(e) => {
                        let reason = e.to_string();
                        {
                            let mut dr = session_r.disconnect_reason.write();
                            if dr.is_none() {
                                *dr = Some(reason.clone());
                            }
                        }
                        let was_connected = session_r.connected.swap(false, Ordering::SeqCst);
                        session_r.pending_control.lock().clear();
                        session_r.pending_chunks.lock().clear();
                        if was_connected {
                            let _ = session_r
                                .control_bus
                                .send(SessionEvent::Disconnected(reason.clone()));
                            let _ = session_r
                                .event_bus
                                .send(SessionEvent::Disconnected(reason));
                        }
                        break;
                    }
                }
            }
        });
        session.task_aborts.lock().push(reader_join.abort_handle());

        // Send DesktopHello immediately over real-time queue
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

    pub fn disconnect_reason(&self) -> Option<String> {
        self.disconnect_reason.read().clone()
    }

    pub fn set_mcp_paused(&self, paused: bool) {
        let was_paused = self.mcp_paused.swap(paused, Ordering::SeqCst);
        if was_paused && !paused {
            self.mcp_resume_note_pending.store(true, Ordering::SeqCst);
        }
    }

    pub fn is_mcp_paused(&self) -> bool {
        self.mcp_paused.load(Ordering::SeqCst)
    }

    fn take_mcp_resume_note(&self) -> Option<&'static str> {
        if self.mcp_resume_note_pending.swap(false, Ordering::SeqCst) {
            Some("Note: the user operated the phone and has handed control back; the screen may have changed.")
        } else {
            None
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn emit_mcp_activity_step(
        &self,
        task_id: &str,
        task_name: &str,
        tool: &str,
        kind: &str,
        summary: &str,
        display_id: i32,
        element_ref: Option<u32>,
        bounds: Option<[i32; 4]>,
        x: Option<f32>,
        y: Option<f32>,
        end_x: Option<f32>,
        end_y: Option<f32>,
    ) {
        let step_id = self.mcp_step_seq.fetch_add(1, Ordering::Relaxed);
        let fg_pkg = self.mcp_state.lock().last_screen_key.clone();
        let resolved_task_name = if task_name.trim().is_empty() {
            "Android Use AI 任务".to_string()
        } else {
            task_name.to_string()
        };
        let msg = ControlMessage::McpActivityStep {
            id: format!("mcp-step-{step_id}"),
            step_id,
            task_id: task_id.to_string(),
            task_name: resolved_task_name,
            command: tool.to_string(),
            tool: tool.to_string(),
            kind: kind.to_string(),
            state: "completed".to_string(),
            summary: summary.to_string(),
            package_name: fg_pkg,
            display_id,
            element_ref,
            bounds,
            bounds_left: bounds.map(|b| b[0]),
            bounds_top: bounds.map(|b| b[1]),
            bounds_right: bounds.map(|b| b[2]),
            bounds_bottom: bounds.map(|b| b[3]),
            x,
            y,
            end_x,
            end_y,
            timestamp_ms: now_unix_ms(),
            paused: self.is_mcp_paused(),
        };
        let _ = self.control_bus.send(SessionEvent::Control(msg.clone()));
        let _ = self.event_bus.send(SessionEvent::Control(msg));
    }

    pub fn shutdown(&self) {
        self.connected.store(false, Ordering::SeqCst);
        self.pending_control.lock().clear();
        self.pending_chunks.lock().clear();
        self.vfs_cache.clear();
        self.cached_video_configs.write().clear();
        self.cached_video_keyframes.write().clear();
        self.cached_apps.write().clear();
        for h in self.task_aborts.lock().drain(..) {
            h.abort();
        }
    }

    pub fn send_control_nonblocking(&self, msg: &ControlMessage) -> Result<()> {
        if !self.is_connected() {
            return Err(anyhow!("session closed"));
        }
        if let ControlMessage::SetMcpPaused { paused } = *msg {
            self.set_mcp_paused(paused);
            return Ok(());
        }
        self.coordinator.enqueue_control(msg)
    }

    pub fn send_raw_control_json_nonblocking(&self, raw_json: Bytes) -> Result<()> {
        if !self.is_connected() {
            return Err(anyhow!("session closed"));
        }
        self.coordinator
            .enqueue_realtime_frame(WireFrame::raw_control_json(raw_json));
        Ok(())
    }

    pub fn subscribe(&self) -> broadcast::Receiver<SessionEvent> {
        self.event_bus.subscribe()
    }

    /// Subscribes to the dedicated lossless control-only broadcast channel (`Control`, `RawControlJson`,
    /// and `Disconnected`), completely isolated from high-rate `VideoH264` and `AudioPcm` media traffic.
    pub fn subscribe_control(&self) -> broadcast::Receiver<SessionEvent> {
        self.control_bus.subscribe()
    }

    pub fn next_id(&self) -> u64 {
        self.next_req_id.fetch_add(1, Ordering::Relaxed)
    }

    pub async fn send_control(&self, msg: &ControlMessage) -> Result<()> {
        self.send_control_nonblocking(msg)
    }

    pub fn send_fast_input(&self, ev: FastInputEvent) -> Result<()> {
        if !self.is_connected() {
            return Err(anyhow!("session closed"));
        }
        self.coordinator.enqueue_fast_input(ev);
        Ok(())
    }

    /// Sends a 16 kHz Mono PCM16LE uplink voice frame (`FrameType::CallAudioPcm = 0x0A`, `direction = 1`)
    /// over the High-Priority Real-Time lane so call audio NEVER stalls behind file transfers.
    pub fn send_call_audio_uplink(&self, pcm16le: &[u8]) -> Result<()> {
        if !self.is_connected() {
            return Err(anyhow!("session closed"));
        }
        let pts_us = self.session_epoch.elapsed().as_micros() as i64;
        let frame = CallAudioFrameHeader {
            direction: CallAudioFrameHeader::DIRECTION_UPLINK,
            pts_us,
        }
        .encode_frame(pcm16le);
        self.coordinator.enqueue_realtime_frame(frame);
        Ok(())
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
        if let Some(ref t) = text {
            *self.latest_clipboard_text.write() = Some(t.clone());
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

        // Bulk FileChunks route through the bounded bulk channel (`tx_bulk_chunks`) in 32 KiB slices
        // (`< 0.5 ms` per chunk), yielding between every slice to High-Priority Real-Time packets!
        const CHUNK_SZ: usize = FILE_CHUNK_SLICE_BYTES;
        let mut offset = 0usize;
        if data.is_empty() {
            let mut buf = BytesMut::with_capacity(17);
            buf.put_u64(req_id);
            buf.put_u64(0);
            buf.put_u8(1);
            self.tx_bulk_chunks
                .send(WireFrame {
                    frame_type: FrameType::FileChunk,
                    payload: buf.freeze(),
                })
                .await
                .map_err(|_| anyhow!("session bulk writer closed"))?;
        } else {
            while offset < data.len() {
                let end = (offset + CHUNK_SZ).min(data.len());
                let eof = if end >= data.len() { 1u8 } else { 0u8 };
                let mut buf = BytesMut::with_capacity(17 + (end - offset));
                buf.put_u64(req_id);
                buf.put_u64(offset as u64);
                buf.put_u8(eof);
                buf.extend_from_slice(&data[offset..end]);
                self.tx_bulk_chunks
                    .send(WireFrame {
                        frame_type: FrameType::FileChunk,
                        payload: buf.freeze(),
                    })
                    .await
                    .map_err(|_| anyhow!("session bulk writer closed"))?;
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

    pub async fn mcp_observe(&self, include_screenshot: bool) -> Result<McpRawObservation> {
        self.mcp_observe_on_display(include_screenshot, None).await
    }

    pub async fn mcp_observe_on_display(
        &self,
        include_screenshot: bool,
        display_id: Option<i32>,
    ) -> Result<McpRawObservation> {
        let req_id = self.next_id();
        let resp = self
            .request_control(
                req_id,
                ControlMessage::McpObserveRequest {
                    req_id,
                    include_screenshot,
                    display_id,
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
        let mut rx = self.subscribe_control();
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
        *self.cached_apps.write() = strip_app_icons_for_metadata_cache(&apps);
        Ok(apps)
    }

    pub async fn mcp_observe_formatted(
        &self,
        include_screenshot: bool,
        wait_ms: Option<u64>,
        changes_only: bool,
        prefix_note: Option<&str>,
    ) -> Result<serde_json::Value> {
        self.mcp_observe_formatted_on_display(
            include_screenshot,
            wait_ms,
            changes_only,
            prefix_note,
            None,
        )
        .await
    }

    pub async fn mcp_observe_formatted_on_display(
        &self,
        include_screenshot: bool,
        wait_ms: Option<u64>,
        changes_only: bool,
        prefix_note: Option<&str>,
        display_id: Option<i32>,
    ) -> Result<serde_json::Value> {
        let resume_note = self.take_mcp_resume_note();
        let effective_changes_only = if resume_note.is_some() {
            false
        } else {
            changes_only
        };

        let wait_budget_ms = wait_ms.unwrap_or(0).min(30_000);
        if wait_budget_ms > 0 {
            let mut baseline_opt: Option<String> = None;
            let deadline = Instant::now() + Duration::from_millis(wait_budget_ms);
            while Instant::now() < deadline {
                if baseline_opt.is_some() {
                    tokio::time::sleep(Duration::from_millis(120)).await;
                }
                if let Ok((_, _, ref pkg, ref elems, ref toasts, ref notifs, _)) =
                    self.mcp_observe_on_display(false, display_id).await
                {
                    let mut probe = format!(
                        "{}|{}|{}|{}",
                        if pkg.is_empty() { "unknown" } else { pkg },
                        elems.len(),
                        toasts.len(),
                        notifs.len()
                    );
                    for el in elems.iter().take(64) {
                        use std::fmt::Write;
                        let _ = write!(
                            &mut probe,
                            ";{}:{}:{}:{}:{}:{:?}",
                            el.resource_id,
                            el.text,
                            el.content_desc,
                            el.checked as u8,
                            el.focused as u8,
                            el.bounds
                        );
                    }
                    match baseline_opt {
                        None => baseline_opt = Some(probe),
                        Some(ref base) if base != &probe => break,
                        _ => {}
                    }
                }
            }
        }

        let (w, h, pkg, elems, toasts, notifs, shot) = self
            .mcp_observe_on_display(include_screenshot, display_id)
            .await?;
        let (mut formatted_text, cached_refs) = self.mcp_state.lock().update_and_render(
            w,
            h,
            &pkg,
            &elems,
            &toasts,
            &notifs,
            effective_changes_only,
        );
        if let Some(note) = prefix_note {
            if !note.is_empty() {
                formatted_text = format!("{note}\n{formatted_text}");
            }
        }
        if let Some(rnote) = resume_note {
            formatted_text = format!("{rnote}\n{formatted_text}");
        }

        Ok(serde_json::json!({
            "ok": true,
            "serial": self.serial,
            "display_id": display_id.unwrap_or(0),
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

    async fn resolve_mcp_ref(
        &self,
        ref_id: u32,
        display_id: Option<i32>,
    ) -> Result<McpCachedElement> {
        {
            let g = self.mcp_state.lock();
            if !g.active_elements.is_empty() {
                if let Some(found) = g.active_elements.get(&ref_id).cloned() {
                    return Ok(found);
                }
            }
        }
        let _ = self
            .mcp_observe_formatted_on_display(false, None, false, None, display_id)
            .await?;
        let g = self.mcp_state.lock();
        g.active_elements.get(&ref_id).cloned().ok_or_else(|| {
            anyhow!(
                "There is no [{ref_id}] on this screen. Call phone_observe / phone_screen to refresh element refs."
            )
        })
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
        let h = if g.last_height > 0 {
            g.last_height
        } else {
            2400
        };
        [0, 0, w, h]
    }
}

type McpRawObservation = (
    i32,
    i32,
    String,
    Vec<UiNodeSummary>,
    Vec<String>,
    Vec<String>,
    Option<String>,
);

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
/// the active desktop session with full `Android Use` tool parity and live `mcp_activity_step` emission.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "op", rename_all = "snake_case")]
pub enum DaemonIpcRequest {
    ListSessions,
    ConnectDevice {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default)]
        task_id: Option<String>,
        #[serde(default)]
        task_name: Option<String>,
    },
    DisconnectDevice {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default)]
        task_id: Option<String>,
        #[serde(default)]
        task_name: Option<String>,
    },
    GetMountedFilesPath {
        #[serde(default)]
        serial: Option<String>,
    },
    Observe {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, alias = "displayId")]
        display_id: Option<i32>,
        #[serde(default, alias = "waitMs")]
        wait_ms: Option<u64>,
        #[serde(default, alias = "screenshot")]
        include_screenshot: bool,
        #[serde(default)]
        task_id: Option<String>,
        #[serde(default)]
        task_name: Option<String>,
        #[serde(default)]
        tool_name: Option<String>,
    },
    Tap {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, alias = "displayId")]
        display_id: Option<i32>,
        #[serde(default, rename = "ref", alias = "element_ref")]
        element_ref: Option<u32>,
        #[serde(default)]
        x: Option<f32>,
        #[serde(default)]
        y: Option<f32>,
        #[serde(default, alias = "longPress")]
        long_press: bool,
        #[serde(default, alias = "durationMs")]
        duration_ms: Option<u64>,
        #[serde(default)]
        task_id: Option<String>,
        #[serde(default)]
        task_name: Option<String>,
        #[serde(default)]
        tool_name: Option<String>,
    },
    Swipe {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, alias = "displayId")]
        display_id: Option<i32>,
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
        #[serde(default)]
        task_id: Option<String>,
        #[serde(default)]
        task_name: Option<String>,
    },
    Scroll {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, alias = "displayId")]
        display_id: Option<i32>,
        #[serde(default)]
        direction: Option<String>,
        #[serde(default, rename = "ref", alias = "element_ref")]
        element_ref: Option<u32>,
        #[serde(default)]
        x: Option<f32>,
        #[serde(default)]
        y: Option<f32>,
        #[serde(default, alias = "deltaX")]
        delta_x: Option<f32>,
        #[serde(default, alias = "deltaY")]
        delta_y: Option<f32>,
        #[serde(default)]
        task_id: Option<String>,
        #[serde(default)]
        task_name: Option<String>,
    },
    TypeText {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, alias = "displayId")]
        display_id: Option<i32>,
        text: String,
        #[serde(default, rename = "ref", alias = "element_ref")]
        element_ref: Option<u32>,
        #[serde(default, alias = "clearFirst")]
        clear_first: Option<bool>,
        #[serde(default)]
        append: bool,
        #[serde(default)]
        submit: bool,
        #[serde(default)]
        task_id: Option<String>,
        #[serde(default)]
        task_name: Option<String>,
    },
    PressKey {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, alias = "displayId")]
        display_id: Option<i32>,
        #[serde(default)]
        key: Option<String>,
        #[serde(default)]
        keycode: Option<i32>,
        #[serde(default)]
        task_id: Option<String>,
        #[serde(default)]
        task_name: Option<String>,
        #[serde(default)]
        tool_name: Option<String>,
    },
    LaunchApp {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, alias = "displayId")]
        display_id: Option<i32>,
        #[serde(default, alias = "package_name", alias = "package")]
        app: String,
        #[serde(default, alias = "inFusionWindow")]
        in_fusion_window: bool,
        #[serde(default, alias = "userId")]
        user_id: Option<i32>,
        #[serde(default)]
        task_id: Option<String>,
        #[serde(default)]
        task_name: Option<String>,
        #[serde(default)]
        tool_name: Option<String>,
    },
    ListApps {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default)]
        query: Option<String>,
        #[serde(default = "default_true", alias = "includeWorkProfile")]
        include_work_profile: bool,
        #[serde(default, alias = "workOnly")]
        work_only: bool,
        #[serde(default, alias = "userId")]
        user_id: Option<i32>,
    },
    WaitFor {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, alias = "displayId")]
        display_id: Option<i32>,
        #[serde(default)]
        text: Option<String>,
        #[serde(default, rename = "ref", alias = "element_ref")]
        element_ref: Option<u32>,
        #[serde(default)]
        package: Option<String>,
        #[serde(default)]
        gone: bool,
        #[serde(default = "default_wait_timeout_ms", alias = "timeoutMs")]
        timeout_ms: u64,
        #[serde(default)]
        task_id: Option<String>,
        #[serde(default)]
        task_name: Option<String>,
    },
    Clipboard {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default, alias = "displayId")]
        display_id: Option<i32>,
        #[serde(default)]
        action: Option<String>,
        #[serde(default)]
        text: Option<String>,
        #[serde(default)]
        paste: bool,
        #[serde(default)]
        task_id: Option<String>,
        #[serde(default)]
        task_name: Option<String>,
    },
    SetMcpPaused {
        #[serde(default)]
        serial: Option<String>,
        #[serde(default)]
        paused: bool,
    },
}

pub async fn start_daemon_ipc_listener(
    sessions: Arc<RwLock<HashMap<String, Arc<MeldSession>>>>,
    port: u16,
) -> Result<()> {
    let bind_addr: SocketAddr = ([127, 0, 0, 1], port).into();
    let socket = TcpSocket::new_v4()?;
    let _ = socket.set_nodelay(true);
    socket.bind(bind_addr)?;
    let listener = socket.listen(128)?;
    tokio::spawn(async move {
        while let Ok((mut sock, _)) = listener.accept().await {
            let _ = sock.set_nodelay(true);
            let sessions_c = sessions.clone();
            tokio::spawn(async move {
                let mut len_buf = [0u8; 4];
                let mut framed_out = Vec::with_capacity(4096);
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
                    framed_out.clear();
                    framed_out.extend_from_slice(&[0u8; 4]);
                    if serde_json::to_writer(&mut framed_out, &resp_json).is_ok() {
                        let payload_len = (framed_out.len() - 4) as u32;
                        framed_out[0..4].copy_from_slice(&payload_len.to_be_bytes());
                        if sock.write_all(&framed_out).await.is_err() {
                            break;
                        }
                    }
                    if framed_out.capacity() > 64 * 1024 {
                        framed_out = Vec::with_capacity(4096);
                    }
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

async fn perform_touch_tap(
    sess: &MeldSession,
    display_id: i32,
    x: f32,
    y: f32,
    long_press: bool,
    hold_ms: Option<u64>,
) {
    if !long_press {
        let _ = sess.send_fast_input(FastInputEvent {
            kind: 0,
            display_id,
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
            display_id,
            action: 1,
            pointer_count: 1,
            x1: x,
            y1: y,
            timing_us: 40_000,
            ..Default::default()
        });
    } else {
        let hold = hold_ms.unwrap_or(650).clamp(300, 3000);
        perform_touch_swipe(sess, display_id, x, y, x, y, hold).await;
    }
}

async fn perform_touch_swipe(
    sess: &MeldSession,
    display_id: i32,
    x1: f32,
    y1: f32,
    x2: f32,
    y2: f32,
    duration_ms: u64,
) {
    let clamped_ms = duration_ms.clamp(80, 3000);
    let steps = ((clamped_ms / 20).clamp(4, 32)) as usize;
    let step_sleep = Duration::from_millis(clamped_ms / (steps as u64));
    let started = Instant::now();

    let _ = sess.send_fast_input(FastInputEvent {
        kind: 0,
        display_id,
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
            display_id,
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
        display_id,
        action: 1,
        pointer_count: 1,
        x1: x2,
        y1: y2,
        timing_us: total_us,
        ..Default::default()
    });
}

fn send_key_down_up(sess: &MeldSession, display_id: i32, keycode: i32) {
    for (action, timing_us) in [(0u8, 0u32), (1u8, 1000u32)] {
        let _ = sess.send_fast_input(FastInputEvent {
            kind: 2,
            display_id,
            action,
            keycode,
            timing_us,
            ..Default::default()
        });
    }
}

fn check_mcp_paused_error(sess: &MeldSession) -> Option<serde_json::Value> {
    if sess.is_mcp_paused() {
        Some(serde_json::json!({
            "ok": false,
            "error": "AI control is paused by the user in OpenMeld. Wait for the user to click Resume."
        }))
    } else {
        None
    }
}

pub async fn handle_daemon_ipc_request(
    sessions: &RwLock<HashMap<String, Arc<MeldSession>>>,
    req: DaemonIpcRequest,
) -> serde_json::Value {
    match req {
        DaemonIpcRequest::ListSessions => {
            let session_list: Vec<serde_json::Value> = sessions
                .read()
                .values()
                .map(|s| {
                    serde_json::json!({
                        "serial": s.serial,
                        "connected": s.is_connected(),
                        "mcp_paused": s.is_mcp_paused(),
                        "device": *s.device_hello.read(),
                        "mounted_path": *s.mounted_sync_root.read(),
                    })
                })
                .collect();
            let adb_devices = AdbBridge::discover(None)
                .list_devices()
                .await
                .unwrap_or_default();
            serde_json::json!({
                "ok": true,
                "sessions": session_list,
                "devices": adb_devices,
            })
        }
        DaemonIpcRequest::ConnectDevice {
            serial,
            task_id,
            task_name,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            let tid = task_id.unwrap_or_default();
            let tname = task_name.unwrap_or_default();
            let summary = if tname.is_empty() {
                format!("Connected to {}", sess.serial)
            } else {
                format!("Task: {tname}")
            };
            sess.emit_mcp_activity_step(
                &tid,
                &tname,
                "phone_connect",
                "Connect",
                &summary,
                0,
                None,
                None,
                None,
                None,
                None,
                None,
            );
            match sess
                .mcp_observe_formatted_on_display(false, None, false, None, None)
                .await
            {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::DisconnectDevice {
            serial,
            task_id,
            task_name,
        } => {
            if let Some(sess) = pick_session(sessions, serial.as_deref()) {
                sess.emit_mcp_activity_step(
                    &task_id.unwrap_or_default(),
                    &task_name.unwrap_or_default(),
                    "phone_disconnect",
                    "Disconnect",
                    &format!("Disconnected MCP session from {}", sess.serial),
                    0,
                    None,
                    None,
                    None,
                    None,
                    None,
                    None,
                );
                serde_json::json!({"ok": true, "serial": sess.serial, "disconnected": true})
            } else {
                serde_json::json!({"ok": true, "disconnected": true})
            }
        }
        DaemonIpcRequest::SetMcpPaused { serial, paused } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            sess.set_mcp_paused(paused);
            serde_json::json!({"ok": true, "serial": sess.serial, "paused": paused})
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
            display_id,
            wait_ms,
            include_screenshot,
            task_id,
            task_name,
            tool_name,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            if let Some(paused_err) = check_mcp_paused_error(&sess) {
                return paused_err;
            }
            let disp = display_id.unwrap_or(0);
            let tool = tool_name.as_deref().unwrap_or("phone_observe");
            let summary = if include_screenshot {
                format!("Observe screen + PNG screenshot (display {disp})")
            } else if let Some(ms) = wait_ms.filter(|&m| m > 0) {
                format!("Observe screen (wait up to {ms} ms)")
            } else {
                format!("Observe screen (display {disp})")
            };
            sess.emit_mcp_activity_step(
                &task_id.unwrap_or_default(),
                &task_name.unwrap_or_default(),
                tool,
                "Observe",
                &summary,
                disp,
                None,
                None,
                None,
                None,
                None,
                None,
            );
            match sess
                .mcp_observe_formatted_on_display(
                    include_screenshot,
                    wait_ms,
                    false,
                    None,
                    display_id,
                )
                .await
            {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::Tap {
            serial,
            display_id,
            element_ref,
            x,
            y,
            long_press,
            duration_ms,
            task_id,
            task_name,
            tool_name,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            if let Some(paused_err) = check_mcp_paused_error(&sess) {
                return paused_err;
            }
            let disp = display_id.unwrap_or(0);
            let (tx, ty, bounds, step_desc) = if let Some(r) = element_ref {
                match sess.resolve_mcp_ref(r, display_id).await {
                    Ok(el) => {
                        if !el.enabled {
                            return serde_json::json!({"ok": false, "error": format!("[{r}] is disabled.")});
                        }
                        let desc = if el.label.is_empty() {
                            format!("[{r}] {}", el.role)
                        } else {
                            format!("[{r}] {} \"{}\"", el.role, el.label)
                        };
                        (el.center_x, el.center_y, Some(el.bounds), desc)
                    }
                    Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
                }
            } else if let (Some(px), Some(py)) = (x, y) {
                (px, py, None, format!("@{},{}", px.round() as i32, py.round() as i32))
            } else {
                return serde_json::json!({"ok": false, "error": "phone_click / phone_tap requires ref, or both x and y."});
            };

            let kind_str = if long_press { "LongPress" } else { "Click" };
            let tool = tool_name.as_deref().unwrap_or(if long_press {
                "phone_long_press"
            } else {
                "phone_click"
            });
            sess.emit_mcp_activity_step(
                &task_id.unwrap_or_default(),
                &task_name.unwrap_or_default(),
                tool,
                kind_str,
                &format!("{kind_str} {step_desc}"),
                disp,
                element_ref,
                bounds,
                Some(tx),
                Some(ty),
                None,
                None,
            );

            perform_touch_tap(&sess, disp, tx, ty, long_press, duration_ms).await;
            tokio::time::sleep(Duration::from_millis(300)).await;
            match sess
                .mcp_observe_formatted_on_display(false, None, true, None, display_id)
                .await
            {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::Swipe {
            serial,
            display_id,
            direction,
            element_ref,
            x1,
            y1,
            x2,
            y2,
            duration_ms,
            task_id,
            task_name,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            if let Some(paused_err) = check_mcp_paused_error(&sess) {
                return paused_err;
            }
            let disp = display_id.unwrap_or(0);
            let mut ref_bounds = None;

            let (sx1, sy1, sx2, sy2, summary) = if let Some(ref dir) = direction {
                let target_bounds = if let Some(r) = element_ref {
                    match sess.resolve_mcp_ref(r, display_id).await {
                        Ok(el) => {
                            ref_bounds = Some(el.bounds);
                            el.bounds
                        }
                        Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
                    }
                } else {
                    let need_observe = sess.mcp_state.lock().active_elements.is_empty();
                    if need_observe {
                        let _ = sess
                            .mcp_observe_formatted_on_display(false, None, false, None, display_id)
                            .await;
                    }
                    sess.largest_scrollable_or_screen_bounds()
                };
                match compute_directional_swipe(target_bounds, dir) {
                    Ok((a, b, c, d)) => (
                        a,
                        b,
                        c,
                        d,
                        if let Some(r) = element_ref {
                            format!("Swipe {dir} on [{r}]")
                        } else {
                            format!("Swipe {dir}")
                        },
                    ),
                    Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
                }
            } else if let (Some(a), Some(b), Some(c), Some(d)) = (x1, y1, x2, y2) {
                (
                    a,
                    b,
                    c,
                    d,
                    format!(
                        "Swipe @{},{} -> @{},{}",
                        a.round() as i32,
                        b.round() as i32,
                        c.round() as i32,
                        d.round() as i32
                    ),
                )
            } else {
                return serde_json::json!({
                    "ok": false,
                    "error": "phone_swipe requires direction (up|down|left|right), or startX, startY, endX, endY."
                });
            };

            sess.emit_mcp_activity_step(
                &task_id.unwrap_or_default(),
                &task_name.unwrap_or_default(),
                "phone_swipe",
                "Swipe",
                &summary,
                disp,
                element_ref,
                ref_bounds,
                Some(sx1),
                Some(sy1),
                Some(sx2),
                Some(sy2),
            );

            perform_touch_swipe(&sess, disp, sx1, sy1, sx2, sy2, duration_ms).await;
            tokio::time::sleep(Duration::from_millis(350)).await;
            match sess
                .mcp_observe_formatted_on_display(false, None, true, None, display_id)
                .await
            {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::Scroll {
            serial,
            display_id,
            direction,
            element_ref,
            x,
            y,
            delta_x,
            delta_y,
            task_id,
            task_name,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            if let Some(paused_err) = check_mcp_paused_error(&sess) {
                return paused_err;
            }
            let disp = display_id.unwrap_or(0);
            let mut ref_bounds = None;

            let target_bounds = if let Some(r) = element_ref {
                match sess.resolve_mcp_ref(r, display_id).await {
                    Ok(el) => {
                        ref_bounds = Some(el.bounds);
                        el.bounds
                    }
                    Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
                }
            } else {
                let need_observe = sess.mcp_state.lock().active_elements.is_empty();
                if need_observe {
                    let _ = sess
                        .mcp_observe_formatted_on_display(false, None, false, None, display_id)
                        .await;
                }
                sess.largest_scrollable_or_screen_bounds()
            };

            let cx = x.unwrap_or(((target_bounds[0] + target_bounds[2]) as f32) * 0.5);
            let cy = y.unwrap_or(((target_bounds[1] + target_bounds[3]) as f32) * 0.5);
            let (dx, dy) = if let Some(ref dir) = direction {
                match dir.trim().to_ascii_lowercase().as_str() {
                    "down" => (0.0f32, -3.0f32),
                    "up" => (0.0f32, 3.0f32),
                    "right" => (-3.0f32, 0.0f32),
                    "left" => (3.0f32, 0.0f32),
                    other => {
                        return serde_json::json!({
                            "ok": false,
                            "error": format!("direction must be up, down, left, or right (got '{other}')")
                        })
                    }
                }
            } else {
                (delta_x.unwrap_or(0.0), delta_y.unwrap_or(-3.0))
            };

            let summary = if let Some(ref dir) = direction {
                format!("Scroll {dir} @{},{}" , cx.round() as i32, cy.round() as i32)
            } else {
                format!("Scroll ({dx:.1}, {dy:.1}) @{},{}", cx.round() as i32, cy.round() as i32)
            };
            sess.emit_mcp_activity_step(
                &task_id.unwrap_or_default(),
                &task_name.unwrap_or_default(),
                "phone_scroll",
                "Scroll",
                &summary,
                disp,
                element_ref,
                ref_bounds,
                Some(cx),
                Some(cy),
                None,
                None,
            );

            // Inject native mouse wheel scroll (`kind = 1`) AND fallback touch drag if directional
            let _ = sess.send_fast_input(FastInputEvent {
                kind: 1,
                display_id: disp,
                action: 2,
                pointer_count: 1,
                x1: cx,
                y1: cy,
                scroll_x: dx,
                scroll_y: dy,
                ..Default::default()
            });
            if let Some(ref dir) = direction {
                if let Ok((sx1, sy1, sx2, sy2)) = compute_directional_swipe(target_bounds, dir) {
                    perform_touch_swipe(&sess, disp, sx1, sy1, sx2, sy2, 260).await;
                }
            }

            tokio::time::sleep(Duration::from_millis(300)).await;
            match sess
                .mcp_observe_formatted_on_display(false, None, true, None, display_id)
                .await
            {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::TypeText {
            serial,
            display_id,
            text,
            element_ref,
            clear_first,
            append,
            submit,
            task_id,
            task_name,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            if let Some(paused_err) = check_mcp_paused_error(&sess) {
                return paused_err;
            }
            let disp = display_id.unwrap_or(0);
            let mut ref_bounds = None;
            let mut ref_xy = None;
            let mut is_password = false;

            if let Some(r) = element_ref {
                match sess.resolve_mcp_ref(r, display_id).await {
                    Ok(el) => {
                        if !el.enabled {
                            return serde_json::json!({"ok": false, "error": format!("[{r}] is disabled.")});
                        }
                        ref_bounds = Some(el.bounds);
                        ref_xy = Some((el.center_x, el.center_y));
                        is_password = el.password;
                        if !el.focused || !el.editable {
                            perform_touch_tap(&sess, disp, el.center_x, el.center_y, false, None)
                                .await;
                            tokio::time::sleep(Duration::from_millis(250)).await;
                        }
                    }
                    Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
                }
            }

            let preview_txt = if is_password {
                "••••••••".to_string()
            } else if text.chars().count() > 36 {
                format!("{}…", text.chars().take(36).collect::<String>())
            } else {
                text.clone()
            };
            let summary = if let Some(r) = element_ref {
                format!("Type \"{preview_txt}\" into [{r}]")
            } else {
                format!("Type \"{preview_txt}\"")
            };
            sess.emit_mcp_activity_step(
                &task_id.unwrap_or_default(),
                &task_name.unwrap_or_default(),
                "phone_type",
                "Type",
                &summary,
                disp,
                element_ref,
                ref_bounds,
                ref_xy.map(|p| p.0),
                ref_xy.map(|p| p.1),
                None,
                None,
            );

            // `clear_first` takes precedence when explicitly supplied; otherwise defaults to `!append`
            let should_clear_first = clear_first.unwrap_or(!append);
            if should_clear_first {
                // ImeEditorCommand(SelectAll = 3) selects all existing text so subsequent ImeCommitText replaces it!
                let _ = sess
                    .send_control(&ControlMessage::ImeEditorCommand {
                        display_id: disp,
                        command: 3,
                    })
                    .await;
                tokio::time::sleep(Duration::from_millis(45)).await;
                if text.is_empty() {
                    send_key_down_up(&sess, disp, 67); // KEYCODE_DEL clears selection when text is empty
                }
            }

            if !text.is_empty() {
                let _ = sess
                    .send_control(&ControlMessage::ImeCommitText {
                        display_id: disp,
                        text,
                    })
                    .await;
            }

            if submit {
                tokio::time::sleep(Duration::from_millis(80)).await;
                send_key_down_up(&sess, disp, 66); // KEYCODE_ENTER
            }

            tokio::time::sleep(Duration::from_millis(250)).await;
            match sess
                .mcp_observe_formatted_on_display(false, None, true, None, display_id)
                .await
            {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::PressKey {
            serial,
            display_id,
            key,
            keycode,
            task_id,
            task_name,
            tool_name,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            if let Some(paused_err) = check_mcp_paused_error(&sess) {
                return paused_err;
            }
            let disp = display_id.unwrap_or(0);
            let (resolved_code, key_label) = if let Some(ref k_name) = key {
                match resolve_android_keycode(k_name) {
                    Some(c) => (c, k_name.clone()),
                    None => {
                        return serde_json::json!({
                            "ok": false,
                            "error": format!("Unsupported key '{k_name}'. Expected back, home, recents, enter, tab, delete, forward_delete, escape, dpad_up/down/left/right/center, page_up, or page_down.")
                        })
                    }
                }
            } else if let Some(code) = keycode {
                (code, format!("keycode {code}"))
            } else {
                return serde_json::json!({"ok": false, "error": "phone_press_key / phone_key requires key or keycode."});
            };

            sess.emit_mcp_activity_step(
                &task_id.unwrap_or_default(),
                &task_name.unwrap_or_default(),
                tool_name.as_deref().unwrap_or("phone_press_key"),
                "Key",
                &format!("Press key {key_label}"),
                disp,
                None,
                None,
                None,
                None,
                None,
                None,
            );

            send_key_down_up(&sess, disp, resolved_code);
            tokio::time::sleep(Duration::from_millis(300)).await;
            match sess
                .mcp_observe_formatted_on_display(false, None, true, None, display_id)
                .await
            {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::LaunchApp {
            serial,
            display_id,
            app,
            in_fusion_window,
            user_id,
            task_id,
            task_name,
            tool_name,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            if let Some(paused_err) = check_mcp_paused_error(&sess) {
                return paused_err;
            }
            let disp = display_id.unwrap_or(0);
            let cached = sess.cached_apps.read().clone();
            let (resolved_pkg, resolved_label, resolved_uid) =
                match resolve_launch_target_for_user(&app, user_id, &cached) {
                    Ok(triple) if !cached.is_empty() => triple,
                    _ => {
                        let refreshed = sess.fetch_apps_catalog().await.unwrap_or_default();
                        match resolve_launch_target_for_user(&app, user_id, &refreshed) {
                            Ok(triple) => triple,
                            Err(e) => {
                                return serde_json::json!({"ok": false, "error": e.to_string()})
                            }
                        }
                    }
                };

            let profile_suffix = if resolved_uid > 0 {
                format!(" [work user={resolved_uid}]")
            } else {
                String::new()
            };
            sess.emit_mcp_activity_step(
                &task_id.unwrap_or_default(),
                &task_name.unwrap_or_default(),
                tool_name.as_deref().unwrap_or("phone_launch_app"),
                "Launch",
                &format!("Launch {resolved_label} ({resolved_pkg}){profile_suffix}"),
                disp,
                None,
                None,
                None,
                None,
                None,
                None,
            );

            if in_fusion_window {
                let _ = sess
                    .send_control(&ControlMessage::OpenMeldAppDisplay {
                        package_name: resolved_pkg.clone(),
                        activity: None,
                        width: 960,
                        height: 1280,
                        dpi: 240,
                        bitrate_bps: 8_000_000,
                        pins_density: false,
                        user_id: resolved_uid,
                    })
                    .await;
            } else {
                let _ = sess
                    .send_control(&ControlMessage::LaunchApp {
                        package_name: resolved_pkg.clone(),
                        in_meld_window: false,
                        display_id: 0,
                        width: 0,
                        height: 0,
                        dpi: 0,
                        user_id: resolved_uid,
                    })
                    .await;
            }
            tokio::time::sleep(Duration::from_millis(600)).await;
            let note = format!("Opened {resolved_label} ({resolved_pkg}){profile_suffix}.");
            match sess
                .mcp_observe_formatted_on_display(false, None, false, Some(&note), display_id)
                .await
            {
                Ok(v) => v,
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::ListApps {
            serial,
            query,
            include_work_profile,
            work_only,
            user_id,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            let apps = match sess.fetch_apps_catalog().await {
                Ok(a) => a,
                Err(e) => return serde_json::json!({"ok": false, "error": e.to_string()}),
            };
            let q = query.as_deref().unwrap_or("").trim().to_lowercase();
            let summary = if q.is_empty() {
                format!("List launchable apps ({} installed)", apps.len())
            } else {
                format!("Search launchable apps (query=\"{q}\")")
            };
            sess.emit_mcp_activity_step(
                "",
                "",
                "phone_apps",
                "Apps",
                &summary,
                0,
                None,
                None,
                None,
                None,
                None,
                None,
            );
            let filtered: Vec<AppEntry> = apps
                .into_iter()
                .filter(|a| {
                    let is_work = a.user_id > 0 || a.is_work_profile;
                    if !include_work_profile && is_work {
                        return false;
                    }
                    if work_only && !is_work {
                        return false;
                    }
                    if let Some(uid) = user_id {
                        if a.user_id != uid {
                            return false;
                        }
                    }
                    if q.is_empty() {
                        return true;
                    }
                    a.label.to_lowercase().contains(&q)
                        || a.package_name.to_lowercase().contains(&q)
                        || a.profile_name.to_lowercase().contains(&q)
                        || (is_work && (q == "work" || q == "工作"))
                })
                .collect();

            const MAX_APP_LINES: usize = 300;
            let mut lines: Vec<String> = filtered
                .iter()
                .take(MAX_APP_LINES)
                .map(format_mcp_app_line)
                .collect();
            if filtered.len() > MAX_APP_LINES {
                lines.push(format!(
                    "… {} more; pass query to narrow the list.",
                    filtered.len() - MAX_APP_LINES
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
        DaemonIpcRequest::WaitFor {
            serial,
            display_id,
            text,
            element_ref,
            package,
            gone,
            timeout_ms,
            task_id,
            task_name,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            if let Some(paused_err) = check_mcp_paused_error(&sess) {
                return paused_err;
            }
            let disp = display_id.unwrap_or(0);
            let budget_ms = timeout_ms.clamp(100, 30_000);
            let cond_desc = if let Some(ref t) = text {
                format!("text \"{t}\"")
            } else if let Some(r) = element_ref {
                format!("ref [{r}]")
            } else if let Some(ref p) = package {
                format!("package {p}")
            } else {
                "UI change".to_string()
            };
            sess.emit_mcp_activity_step(
                &task_id.unwrap_or_default(),
                &task_name.unwrap_or_default(),
                "phone_wait_for",
                "Wait",
                &format!(
                    "Wait up to {budget_ms} ms for {cond_desc}{}",
                    if gone { " to disappear" } else { "" }
                ),
                disp,
                element_ref,
                None,
                None,
                None,
                None,
                None,
            );

            let needle_lower = text.as_ref().map(|s| s.to_lowercase());
            let pkg_lower = package.as_ref().map(|s| s.to_lowercase());
            let deadline = Instant::now() + Duration::from_millis(budget_ms);
            let mut matched = false;

            loop {
                if let Ok(obs) = sess
                    .mcp_observe_formatted_on_display(false, None, false, None, display_id)
                    .await
                {
                    let fg_pkg = obs
                        .get("foreground_package")
                        .and_then(|v| v.as_str())
                        .unwrap_or("")
                        .to_lowercase();
                    let present = if let Some(ref needle) = needle_lower {
                        obs.get("elements")
                            .and_then(|v| v.as_array())
                            .map(|arr| {
                                arr.iter().any(|el| {
                                    let t = el
                                        .get("text")
                                        .and_then(|x| x.as_str())
                                        .unwrap_or("")
                                        .to_lowercase();
                                    let d = el
                                        .get("content_desc")
                                        .and_then(|x| x.as_str())
                                        .unwrap_or("")
                                        .to_lowercase();
                                    let rid = el
                                        .get("resource_id")
                                        .and_then(|x| x.as_str())
                                        .unwrap_or("")
                                        .to_lowercase();
                                    t.contains(needle) || d.contains(needle) || rid.contains(needle)
                                })
                            })
                            .unwrap_or(false)
                    } else if let Some(r) = element_ref {
                        sess.mcp_state.lock().active_elements.contains_key(&r)
                    } else if let Some(ref p) = pkg_lower {
                        fg_pkg.contains(p)
                    } else {
                        true
                    };

                    if (!gone && present) || (gone && !present) {
                        matched = true;
                        break;
                    }
                }
                if Instant::now() >= deadline {
                    break;
                }
                tokio::time::sleep(Duration::from_millis(250)).await;
            }

            let status_note = if matched {
                format!("Condition satisfied ({cond_desc}).")
            } else {
                format!("Timed out after {budget_ms} ms waiting for {cond_desc}.")
            };
            match sess
                .mcp_observe_formatted_on_display(false, None, false, Some(&status_note), display_id)
                .await
            {
                Ok(mut v) => {
                    if let Some(obj) = v.as_object_mut() {
                        obj.insert("matched".into(), serde_json::Value::Bool(matched));
                    }
                    v
                }
                Err(e) => serde_json::json!({"ok": false, "error": e.to_string()}),
            }
        }
        DaemonIpcRequest::Clipboard {
            serial,
            display_id,
            action,
            text,
            paste,
            task_id,
            task_name,
        } => {
            let Some(sess) = pick_session(sessions, serial.as_deref()) else {
                return serde_json::json!({"ok": false, "error": "no active Android session"});
            };
            if let Some(paused_err) = check_mcp_paused_error(&sess) {
                return paused_err;
            }
            let disp = display_id.unwrap_or(0);
            let is_set = action
                .as_deref()
                .map(|a| a.eq_ignore_ascii_case("set") || a.eq_ignore_ascii_case("write"))
                .unwrap_or_else(|| text.is_some());

            if is_set {
                let txt = text.unwrap_or_default();
                let mut hasher = Sha256::new();
                hasher.update(txt.as_bytes());
                let sha_hex: String = hasher
                    .finalize()
                    .iter()
                    .map(|b| format!("{b:02x}"))
                    .collect();

                *sess.latest_clipboard_text.write() = Some(txt.clone());
                sess.emit_mcp_activity_step(
                    &task_id.unwrap_or_default(),
                    &task_name.unwrap_or_default(),
                    "phone_clipboard",
                    "Clipboard",
                    &format!(
                        "{} phone clipboard ({} chars)",
                        if paste { "Set & paste" } else { "Set" },
                        txt.chars().count()
                    ),
                    disp,
                    None,
                    None,
                    None,
                    None,
                    None,
                    None,
                );

                let _ = sess
                    .send_control(&ControlMessage::ClipboardUpdate {
                        mime: "text/plain".to_string(),
                        text: Some(txt.clone()),
                        image_png_b64: None,
                        sha256: sha_hex,
                        paste_now: paste,
                        target_display_id: disp,
                    })
                    .await;
                serde_json::json!({
                    "ok": true,
                    "serial": sess.serial,
                    "action": "set",
                    "pasted": paste,
                    "text": txt,
                })
            } else {
                let current = sess.latest_clipboard_text.read().clone().unwrap_or_default();
                sess.emit_mcp_activity_step(
                    &task_id.unwrap_or_default(),
                    &task_name.unwrap_or_default(),
                    "phone_clipboard",
                    "Clipboard",
                    "Read phone clipboard",
                    disp,
                    None,
                    None,
                    None,
                    None,
                    None,
                    None,
                );
                serde_json::json!({
                    "ok": true,
                    "serial": sess.serial,
                    "action": "get",
                    "text": current,
                })
            }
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

        let cli_payload = format!(
            "List of devices attached\n* daemon started successfully\n{smart_socket_payload}"
        );
        let parsed_cli = parse_adb_devices_l(&cli_payload);
        assert_eq!(parsed_cli, parsed_smart);
    }

    #[test]
    fn reconnect_backoff_matches_decompiled_formula_and_caps_at_60s() {
        assert_eq!(ReconnectBackoff::base_delay_ms(0), 2_000);
        assert_eq!(ReconnectBackoff::delay(0), Duration::from_millis(2_000));
        assert_eq!(ReconnectBackoff::base_delay_ms(1), 4_000);
        assert_eq!(ReconnectBackoff::base_delay_ms(2), 8_000);
        assert_eq!(ReconnectBackoff::base_delay_ms(3), 16_000);
        assert_eq!(ReconnectBackoff::base_delay_ms(4), 32_000);
        assert_eq!(ReconnectBackoff::base_delay_ms(5), 60_000);
        assert_eq!(ReconnectBackoff::base_delay_ms(6), 60_000);
        assert_eq!(ReconnectBackoff::base_delay_ms(99), 60_000);

        // Attempt 1 with max 20% jitter: 4000 + 800 = 4800 ms
        assert_eq!(
            ReconnectBackoff::delay_with_jitter_sample(1, 99_999),
            Duration::from_millis(4_800)
        );
        // Attempt 5 capped at 60_000 ms even with jitter
        assert_eq!(
            ReconnectBackoff::delay_with_jitter_sample(5, 12_000),
            Duration::from_millis(60_000)
        );
    }

    #[test]
    fn mirror_session_coordinator_coalesces_1000hz_moves_and_hovers_while_preserving_down_up_barriers() {
        let coord = MirrorSessionCoordinator::new();

        // Down -> 500 Move samples -> Up -> Down -> 300 Move samples -> Hover on display 2
        coord.enqueue_fast_input(FastInputEvent {
            kind: 0,
            display_id: 0,
            action: 0, // Down
            pointer_count: 1,
            x1: 10.0,
            y1: 20.0,
            timing_us: 0,
            ..Default::default()
        });
        for i in 1..=500 {
            coord.enqueue_fast_input(FastInputEvent {
                kind: 0,
                display_id: 0,
                action: 2, // Move
                pointer_count: 1,
                x1: 10.0 + i as f32,
                y1: 20.0 + i as f32,
                timing_us: i * 1000,
                ..Default::default()
            });
        }
        // Interleaved Hover on display 2 must coalesce independently without touching display 0!
        for h in 1..=50 {
            coord.enqueue_fast_input(FastInputEvent {
                kind: 5, // Hover
                display_id: 2,
                action: 2,
                pointer_count: 1,
                x1: h as f32,
                y1: h as f32 * 2.0,
                timing_us: h * 500,
                ..Default::default()
            });
        }
        coord.enqueue_fast_input(FastInputEvent {
            kind: 0,
            display_id: 0,
            action: 1, // Up barrier!
            pointer_count: 1,
            x1: 510.0,
            y1: 520.0,
            timing_us: 505_000,
            ..Default::default()
        });
        // Second gesture after Up MUST NOT merge backwards across Up!
        coord.enqueue_fast_input(FastInputEvent {
            kind: 0,
            display_id: 0,
            action: 0, // Down #2
            pointer_count: 1,
            x1: 100.0,
            y1: 100.0,
            timing_us: 0,
            ..Default::default()
        });
        for j in 1..=200 {
            coord.enqueue_fast_input(FastInputEvent {
                kind: 0,
                display_id: 0,
                action: 2, // Move #2
                pointer_count: 1,
                x1: 100.0 + j as f32,
                y1: 100.0,
                timing_us: j * 1000,
                ..Default::default()
            });
        }

        let drained = coord.drain_frames();
        // Expected 6 coalesced packets out of 753 enqueued:
        // 1) Down #1, 2) Coalesced Move #1 (x=510, y=520), 3) Coalesced Hover disp=2 (x=50, y=100),
        // 4) Up #1, 5) Down #2, 6) Coalesced Move #2 (x=300, y=100)
        assert_eq!(drained.len(), 6);
        let parsed: Vec<FastInputEvent> = drained
            .into_iter()
            .map(|f| FastInputEvent::parse(f.payload).unwrap())
            .collect();
        assert_eq!((parsed[0].action, parsed[0].x1), (0, 10.0));
        assert_eq!(
            (parsed[1].action, parsed[1].x1, parsed[1].timing_us),
            (2, 510.0, 500_000)
        );
        assert_eq!(
            (parsed[2].kind, parsed[2].display_id, parsed[2].x1),
            (5, 2, 50.0)
        );
        assert_eq!(parsed[3].action, 1);
        assert_eq!((parsed[4].action, parsed[4].x1), (0, 100.0));
        assert_eq!(
            (parsed[5].action, parsed[5].x1, parsed[5].timing_us),
            (2, 300.0, 200_000)
        );
    }

    #[test]
    fn mandatory_volume_safety_and_helper_version_constants() {
        assert_eq!(HELPER_EXPECTED_VERSION_NAME, "0.7.4");
        assert_eq!(FILE_CHUNK_SLICE_BYTES, 32 * 1024);
        assert!(SAFE_VOLUME_CLAMP_SHELL_CMD.contains("cmd audio set-stream-volume 3 1 0"));
        assert!(SAFE_VOLUME_CLAMP_SHELL_CMD.contains("cmd audio set-stream-volume 0 1 0"));
        assert!(SAFE_VOLUME_CLAMP_SHELL_CMD.contains("--stream 3 --set 1"));
        assert!(SAFE_VOLUME_CLAMP_SHELL_CMD.contains("--stream 0 --set 1"));
        assert!(
            SAFE_VOLUME_CLAMP_SHELL_CMD.find("cmd audio set-stream-volume 3 1 0").unwrap()
                < SAFE_VOLUME_CLAMP_SHELL_CMD.find("cmd media_session volume --stream 3 --set 1").unwrap()
        );
        assert!(
            SAFE_VOLUME_CLAMP_SHELL_CMD.find("cmd audio set-stream-volume 0 1 0").unwrap()
                < SAFE_VOLUME_CLAMP_SHELL_CMD.find("cmd media_session volume --stream 0 --set 1").unwrap()
        );
        assert_eq!(
            parse_pm_install_session_id("Success: created install session [9182736]\n"),
            Some("9182736".to_string())
        );
    }

    #[test]
    fn work_profile_readiness_probe_and_missing_uid_parser() {
        // 1) Readiness probe builder with local APK SHA-256 checks User 0 (`--user 0`) + secondary users (`uid > 0`)
        let probe_with_apk = build_device_readiness_probe_cmd("dex_sha_abc", Some("apk_sha_def"));
        assert!(probe_with_apk.contains("versionName=0.7.4"));
        assert!(probe_with_apk.contains("pm path --user 0 org.openmeld.helper"));
        assert!(
            probe_with_apk
                .contains("sed -n 's/.*UserInfo{\\([0-9][0-9]*\\):.*/\\1/p'")
        );
        assert!(probe_with_apk.contains("PROFILE_APK_OK=1"));
        assert!(probe_with_apk.contains("PROFILE_APK_OK=0"));
        assert!(probe_with_apk.contains(
            "printf '%s %s %s %s\\n' \"$DEX_OK\" \"$SOCK_OK\" \"$APK_OK\" \"$PROFILE_APK_OK\""
        ));

        let probe_without_apk = build_device_readiness_probe_cmd("dex_sha_abc", None);
        assert!(probe_without_apk.contains("APK_OK=1; PROFILE_APK_OK=1"));

        // 2) 4-flag probe output parser (`DEX_OK SOCK_OK APK_OK PROFILE_APK_OK`)
        assert_eq!(
            parse_device_readiness_probe("1 1 1 1\n"),
            (true, true, true, true)
        );
        assert_eq!(
            parse_device_readiness_probe("1 1 1 0\n"),
            (true, true, true, false)
        );
        assert_eq!(
            parse_device_readiness_probe("1 1 0 0\r\n"),
            (true, true, false, false)
        );
        assert_eq!(
            parse_device_readiness_probe("warning banner\n1 0 1 0\n"),
            (true, false, true, false)
        );
        assert_eq!(
            parse_device_readiness_probe(""),
            (false, false, false, false)
        );
        // Legacy 3-flag output must never falsely report `profile_apk_ok = true`
        assert_eq!(
            parse_device_readiness_probe("1 1 1\n"),
            (true, true, true, false)
        );

        // 3) Provisioning command & `parse_missing_profile_uids`
        assert!(WORK_PROFILE_HELPER_PROVISION_SHELL_CMD
            .contains("cmd package install-existing --user \"$uid\" org.openmeld.helper"));
        assert!(WORK_PROFILE_HELPER_PROVISION_SHELL_CMD
            .contains("pm install-existing --user \"$uid\" org.openmeld.helper"));
        assert!(WORK_PROFILE_HELPER_PROVISION_SHELL_CMD
            .contains("printf 'MISSING_UID:%s\\n' \"$uid\""));

        assert!(parse_missing_profile_uids("").is_empty());
        assert!(parse_missing_profile_uids("Package org.openmeld.helper installed for user: 10\n").is_empty());
        assert_eq!(parse_missing_profile_uids("MISSING_UID:10\n"), vec![10]);
        assert_eq!(
            parse_missing_profile_uids(
                "  MISSING_UID:999\r\nnoise line\nMISSING_UID:0\nMISSING_UID:10\nMISSING_UID:10\nMISSING_UID:invalid\nwarning MISSING_UID:150 trailing\n"
            ),
            vec![10, 150, 999]
        );
    }

    #[test]
    fn work_profile_mcp_formatting_and_user_id_launch_resolution() {
        let personal_chrome = AppEntry {
            package_name: "com.android.chrome".into(),
            label: "Chrome".into(),
            user_id: 0,
            is_work_profile: false,
            profile_name: String::new(),
            ..Default::default()
        };
        let work_chrome = AppEntry {
            package_name: "com.android.chrome".into(),
            label: "Chrome".into(),
            user_id: 10,
            is_work_profile: true,
            profile_name: "壶中界".into(),
            ..Default::default()
        };
        let work_only_files = AppEntry {
            package_name: "com.sec.android.app.myfiles".into(),
            label: "我的文件".into(),
            user_id: 10,
            is_work_profile: true,
            profile_name: "壶中界".into(),
            icon_png_b64: Some("AAAA".into()),
            ..Default::default()
        };

        assert_eq!(
            format_mcp_app_line(&personal_chrome),
            "Chrome — com.android.chrome"
        );
        assert_eq!(
            format_mcp_app_line(&work_chrome),
            "Chrome — com.android.chrome [work user=10 \"壶中界\"]"
        );

        let catalog = vec![personal_chrome, work_chrome, work_only_files];
        // Omitted user_id prefers personal user 0 when present in both profiles
        assert_eq!(
            resolve_launch_target_for_user("Chrome", None, &catalog).unwrap(),
            ("com.android.chrome".into(), "Chrome".into(), 0)
        );
        // Explicit user_id=10 selects Work Profile user 10
        assert_eq!(
            resolve_launch_target_for_user("Chrome", Some(10), &catalog).unwrap(),
            ("com.android.chrome".into(), "Chrome".into(), 10)
        );
        // Work-only app auto-resolves user 10 when user_id is omitted
        assert_eq!(
            resolve_launch_target_for_user("我的文件", None, &catalog).unwrap(),
            ("com.sec.android.app.myfiles".into(), "我的文件".into(), 10)
        );

        let stripped = strip_app_icons_for_metadata_cache(&catalog);
        assert!(stripped.iter().all(|a| a.icon_png_b64.is_none()));
        assert_eq!(stripped[2].user_id, 10);
        assert_eq!(stripped[2].profile_name, "壶中界");
    }

    #[tokio::test]
    async fn priority_scheduler_preempts_normal_control_preserves_scroll_and_purges_stale_hover() {
        let coord = MirrorSessionCoordinator::new();

        // 1) Enqueue a normal (non-realtime) control message first (e.g. FsWriteBegin / ListAppsRequest)
        coord
            .enqueue_control(&ControlMessage::FsWriteBegin {
                req_id: 77,
                path: "/sdcard/Download/big.bin".into(),
                truncate: true,
            })
            .unwrap();

        // 2) Enqueue Hover on display 0, followed by Touch Down -> Hover on display 0 MUST be purged so Down never waits behind Hover!
        coord.enqueue_fast_input(FastInputEvent {
            kind: 5, // Hover
            display_id: 0,
            action: 2,
            pointer_count: 1,
            x1: 99.0,
            y1: 99.0,
            ..Default::default()
        });
        coord.enqueue_fast_input(FastInputEvent {
            kind: 0, // Touch Down
            display_id: 0,
            action: 0,
            pointer_count: 1,
            x1: 120.0,
            y1: 240.0,
            ..Default::default()
        });
        coord.enqueue_fast_input(FastInputEvent {
            kind: 0, // Touch Up
            display_id: 0,
            action: 1,
            pointer_count: 1,
            x1: 120.0,
            y1: 240.0,
            timing_us: 12_000,
            ..Default::default()
        });

        // 3) Enqueue TWO consecutive Scroll detents (kind == 1, action == 2) -> NEITHER may be overwritten/dropped!
        coord.enqueue_fast_input(FastInputEvent {
            kind: 1,
            display_id: 0,
            action: 2,
            pointer_count: 1,
            x1: 120.0,
            y1: 240.0,
            scroll_y: -1.0,
            ..Default::default()
        });
        coord.enqueue_fast_input(FastInputEvent {
            kind: 1,
            display_id: 0,
            action: 2,
            pointer_count: 1,
            x1: 120.0,
            y1: 240.0,
            scroll_y: -1.5,
            ..Default::default()
        });

        // 4) Enqueue realtime ImeCommitText and coalesced FrameAck
        coord
            .enqueue_control(&ControlMessage::ImeCommitText {
                display_id: 0,
                text: "快".into(),
            })
            .unwrap();
        coord
            .enqueue_control(&ControlMessage::FrameAck {
                display_id: 0,
                cumulative_bytes: 100_000,
            })
            .unwrap();
        coord
            .enqueue_control(&ControlMessage::FrameAck {
                display_id: 0,
                cumulative_bytes: 250_000,
            })
            .unwrap();

        // pop_next_control_into MUST yield (`false`) while high-priority events are pending!
        let mut ctrl_probe = BytesMut::new();
        assert!(!coord.pop_next_control_into(&mut ctrl_probe));
        assert!(ctrl_probe.is_empty());

        // Single-buffer contiguous high-priority drain must contain all 6 high-priority frames (Down, Up, Scroll#1, Scroll#2, ImeCommitText, coalesced FrameAck)
        let mut wire_batch = BytesMut::new();
        let high_count = coord.drain_high_into(&mut wire_batch);
        assert_eq!(high_count, 6);

        let mut slice = wire_batch.as_ref();
        let mut decoded_high = Vec::new();
        while !slice.is_empty() {
            decoded_high.push(WireFrame::read_from(&mut slice).await.unwrap());
        }
        assert_eq!(decoded_high.len(), 6);
        let inp0 = FastInputEvent::parse(decoded_high[0].payload.clone()).unwrap();
        let inp1 = FastInputEvent::parse(decoded_high[1].payload.clone()).unwrap();
        let sc0 = FastInputEvent::parse(decoded_high[2].payload.clone()).unwrap();
        let sc1 = FastInputEvent::parse(decoded_high[3].payload.clone()).unwrap();
        assert_eq!((inp0.kind, inp0.action), (0, 0)); // Touch Down (Hover purged!)
        assert_eq!((inp1.kind, inp1.action), (0, 1)); // Touch Up
        assert_eq!((sc0.kind, sc0.scroll_y), (1, -1.0)); // Scroll #1 preserved
        assert_eq!((sc1.kind, sc1.scroll_y), (1, -1.5)); // Scroll #2 preserved

        // Now that high queue is empty, pop_next_control_into drains FsWriteBegin cleanly
        assert!(coord.pop_next_control_into(&mut ctrl_probe));
        let mut ctrl_slice = ctrl_probe.as_ref();
        let ctrl_frame = WireFrame::read_from(&mut ctrl_slice).await.unwrap();
        match serde_json::from_slice::<ControlMessage>(&ctrl_frame.payload).unwrap() {
            ControlMessage::FsWriteBegin { req_id: 77, .. } => {}
            other => panic!("expected FsWriteBegin after high lane, got {other:?}"),
        }
        assert!(!coord.has_pending());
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

        // Stable [ref] presentation matching McpPresentation.Line: `[ref] role "label" @x,y state`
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
        assert!(txt.contains("[2] input hint \"Type query\" @210,182 focused"));
        assert_eq!(refs.len(), 2);
    }

    #[tokio::test]
    async fn meld_session_from_stream_sends_hello_and_atomic_50_byte_fast_input() {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();

        let server_task = tokio::spawn(async move {
            let (mut sock, _) = listener.accept().await.unwrap();
            assert!(sock.nodelay().unwrap_or(false) || sock.set_nodelay(true).is_ok());
            let hello = WireFrame::read_from(&mut sock).await.unwrap();
            assert_eq!(hello.frame_type, FrameType::ControlJson);
            let fast = WireFrame::read_from(&mut sock).await.unwrap();
            assert_eq!(fast.frame_type, FrameType::InputFast);
            assert_eq!(fast.payload.len(), FastInputEvent::PAYLOAD_LEN);
            FastInputEvent::parse(fast.payload).unwrap()
        });

        let client_stream = connect_tcp_stream_nodelay(&addr.to_string()).await.unwrap();
        assert!(client_stream.nodelay().unwrap());
        let sess = MeldSession::from_stream("TESTSERIAL".into(), client_stream, "windows")
            .await
            .unwrap();
        sess.send_fast_input(FastInputEvent {
            kind: 0,
            display_id: 0,
            action: 0,
            pointer_count: 1,
            x1: 512.0,
            y1: 768.0,
            timing_us: 0,
            ..Default::default()
        })
        .unwrap();

        let received = server_task.await.unwrap();
        assert_eq!((received.kind, received.action, received.x1, received.y1), (0, 0, 512.0, 768.0));
        sess.shutdown();
    }

    #[tokio::test]
    async fn control_bus_delivers_display_events_and_disconnect_without_dropping_under_video_flood() {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();

        let server_task = tokio::spawn(async move {
            let (mut sock, _) = listener.accept().await.unwrap();
            let _hello = WireFrame::read_from(&mut sock).await.unwrap();

            // Flood 700 VideoH264 frames (> 512 media ring capacity) interleaved with DisplayOpened & DisplayOpenFailed
            let mut fake_video = BytesMut::with_capacity(32);
            fake_video.put_i32(0);
            fake_video.put_i64(1000);
            fake_video.put_u8(0);
            fake_video.put_u16(720);
            fake_video.put_u16(1280);
            fake_video.extend_from_slice(&[0u8; 8]);
            let video_frame = WireFrame {
                frame_type: FrameType::VideoH264,
                payload: fake_video.freeze(),
            };

            let opened = WireFrame::control(&ControlMessage::DisplayOpened {
                display_id: 7,
                package_name: Some("com.coolapk.market".into()),
                width: 960,
                height: 1280,
                dpi: 240,
                is_virtual: true,
                user_id: 10,
            })
            .unwrap();
            opened.write_to(&mut sock).await.unwrap();

            for _ in 0..700 {
                video_frame.write_to(&mut sock).await.unwrap();
            }

            let failed = WireFrame::control(&ControlMessage::DisplayOpenFailed {
                package_name: "com.android.calendar".into(),
                user_id: 0,
                is_virtual: true,
                error: "test failure".into(),
            })
            .unwrap();
            failed.write_to(&mut sock).await.unwrap();
            drop(sock);
        });

        let client_stream = connect_tcp_stream_nodelay(&addr.to_string()).await.unwrap();
        let sess = MeldSession::from_stream("FLOOD_DEV".into(), client_stream, "windows")
            .await
            .unwrap();
        let mut rx_ctrl = sess.subscribe_control();

        server_task.await.unwrap();
        // Wait briefly so reader_join finishes draining all 700 video frames + control events + EOF
        tokio::time::sleep(Duration::from_millis(80)).await;

        let mut saw_opened = false;
        let mut saw_failed = false;
        let mut saw_disconnected = false;
        while let Ok(ev) = tokio::time::timeout(Duration::from_secs(2), rx_ctrl.recv()).await {
            match ev.unwrap() {
                SessionEvent::Control(ControlMessage::DisplayOpened {
                    display_id: 7,
                    user_id: 10,
                    ..
                }) => saw_opened = true,
                SessionEvent::Control(ControlMessage::DisplayOpenFailed {
                    package_name,
                    error,
                    ..
                }) if package_name == "com.android.calendar" && error == "test failure" => {
                    saw_failed = true;
                }
                SessionEvent::Disconnected(_) => {
                    saw_disconnected = true;
                    break;
                }
                _ => {}
            }
        }
        assert!(saw_opened, "DisplayOpened must never drop under video flood");
        assert!(saw_failed, "DisplayOpenFailed must never drop under video flood");
        assert!(saw_disconnected, "Disconnected must be delivered cleanly");
    }

    #[tokio::test]
    async fn per_serial_server_init_locks_deduplicate_same_serial_and_isolate_distinct_serials() {
        let bridge_a = AdbBridge::discover(None);
        let bridge_b = bridge_a.clone();
        let bridge_c = AdbBridge::discover(None);

        let lock_same_1 = bridge_a.server_init_lock("R9TX405TZDP");
        let lock_same_2 = bridge_b.server_init_lock("R9TX405TZDP");
        let lock_same_trimmed = bridge_c.server_init_lock("  R9TX405TZDP  ");
        let lock_other = bridge_a.server_init_lock("192.168.234.226:5555");

        assert!(
            Arc::ptr_eq(&lock_same_1, &lock_same_2),
            "identical serial must share the exact same Arc<tokio::sync::Mutex<()>> across clones"
        );
        assert!(
            Arc::ptr_eq(&lock_same_1, &lock_same_trimmed),
            "identical serial must share the same lock across independent AdbBridge::discover instances"
        );
        assert!(
            !Arc::ptr_eq(&lock_same_1, &lock_other),
            "different serials must get independent async locks"
        );

        let held_guard = lock_same_1.lock().await;
        assert!(
            lock_same_2.try_lock().is_err(),
            "concurrent init for the same serial must serialize behind the held lock"
        );
        assert!(
            lock_other.try_lock().is_ok(),
            "concurrent init for a different serial must proceed without blocking"
        );
        drop(held_guard);
        assert!(
            lock_same_2.try_lock().is_ok(),
            "same-serial lock must become immediately acquirable once first caller finishes"
        );
    }

    #[test]
    fn wireless_serial_detection_and_adb_state_classification() {
        assert!(is_wireless_tcp_serial("192.168.234.135:5555"));
        assert!(is_wireless_tcp_serial("  192.168.234.189:41235  "));
        assert!(is_wireless_tcp_serial("[fe80::1]:5555"));
        assert!(!is_wireless_tcp_serial("R9TX405TZDP"));
        assert!(!is_wireless_tcp_serial("emulator-5554"));
        assert!(!is_wireless_tcp_serial("   "));

        let sample = "\
List of devices attached
R9TX405TZDP            device product:gta9pwifi model:SM_X210 device:gta9pwifi transport_id:4
192.168.234.135:5555   offline product:renoir model:M2101K9G device:renoir transport_id:9
192.168.234.189:5555   unauthorized transport_id:11
192.168.234.200:5555   device product:umi model:Mi_10 device:umi transport_id:12
192.168.234.201:5555   connecting transport_id:13
";
        let devices = parse_adb_devices_l(sample);
        assert_eq!(devices.len(), 5);

        let usb_ready = classify_adb_device_state(&devices, "R9TX405TZDP");
        assert_eq!(usb_ready, AdbTransportReadiness::ReadyDevice);
        assert!(usb_ready.is_ready_device());
        assert!(!usb_ready.needs_stale_purge());

        let wadb_ready = classify_adb_device_state(&devices, "192.168.234.200:5555");
        assert_eq!(wadb_ready, AdbTransportReadiness::ReadyDevice);
        assert!(wadb_ready.is_ready_device());
        assert!(!wadb_ready.needs_stale_purge());

        let wadb_offline = classify_adb_device_state(&devices, " 192.168.234.135:5555 ");
        assert_eq!(wadb_offline, AdbTransportReadiness::Offline);
        assert!(!wadb_offline.is_ready_device());
        assert!(wadb_offline.needs_stale_purge());

        let wadb_unauth = classify_adb_device_state(&devices, "192.168.234.189:5555");
        assert_eq!(wadb_unauth, AdbTransportReadiness::Unauthorized);
        assert!(!wadb_unauth.is_ready_device());
        assert!(wadb_unauth.needs_stale_purge());

        let wadb_connecting = classify_adb_device_state(&devices, "192.168.234.201:5555");
        assert_eq!(wadb_connecting, AdbTransportReadiness::OtherNonReady);
        assert!(!wadb_connecting.is_ready_device());
        assert!(wadb_connecting.needs_stale_purge());

        let wadb_missing = classify_adb_device_state(&devices, "192.168.234.250:5555");
        assert_eq!(wadb_missing, AdbTransportReadiness::Missing);
        assert!(!wadb_missing.is_ready_device());
        assert!(!wadb_missing.needs_stale_purge());

        let unauth_err = wireless_adb_handshake_timeout_message(true);
        assert!(unauth_err.starts_with("device unauthorized:"));
        assert!(unauth_err.contains("允许调试"));

        let offline_err = wireless_adb_handshake_timeout_message(false);
        assert!(offline_err.starts_with("device offline:"));
        assert!(offline_err.contains("无线调试"));
    }

    #[test]
    fn adb_bridge_discover_prioritizes_portable_payload_bundle_over_sdk_and_path() {
        let adb_name = if cfg!(windows) { "adb.exe" } else { "adb" };
        let unique = format!(
            "openmeld_adb_discover_{}_{}",
            std::process::id(),
            now_unix_ms()
        );
        let temp_root = std::env::temp_dir().join(unique);
        let payload_dir = temp_root.join("Payload").join("platform-tools");
        let sdk_dir = temp_root.join("fake_sdk");
        let sdk_pt = sdk_dir.join("platform-tools");
        let local_appdata = temp_root.join("local_appdata");
        let local_sdk_pt = local_appdata
            .join("Android")
            .join("Sdk")
            .join("platform-tools");

        std::fs::create_dir_all(&payload_dir).unwrap();
        std::fs::create_dir_all(&sdk_pt).unwrap();
        std::fs::create_dir_all(&local_sdk_pt).unwrap();

        let bundled_adb = payload_dir.join(adb_name);
        let bundled_win_adb = payload_dir.join("adb.exe");
        let sdk_adb = sdk_pt.join("adb.exe");
        let local_adb = local_sdk_pt.join("adb.exe");

        std::fs::write(&bundled_adb, b"stub").unwrap();
        std::fs::write(&bundled_win_adb, b"stub").unwrap();
        std::fs::write(&sdk_adb, b"stub").unwrap();
        std::fs::write(&local_adb, b"stub").unwrap();

        let explicit_file_bridge = AdbBridge::discover(Some(bundled_win_adb.clone()));
        assert_eq!(explicit_file_bridge.adb_path(), bundled_win_adb.as_path());

        let explicit_dir_bridge = AdbBridge::discover(Some(temp_root.clone()));
        assert_eq!(explicit_dir_bridge.adb_path(), bundled_adb.as_path());

        let resolved_from_exe = resolve_adb_path_from_env(
            None,
            Some(&temp_root),
            None,
            Some(sdk_dir.as_os_str()),
            Some(sdk_dir.as_os_str()),
            Some(local_appdata.as_os_str()),
            None,
            &[],
            "adb.exe",
        );
        assert_eq!(resolved_from_exe, bundled_win_adb);

        let empty_exe_dir = temp_root.join("empty_bin");
        std::fs::create_dir_all(&empty_exe_dir).unwrap();
        let resolved_from_cwd = resolve_adb_path_from_env(
            None,
            Some(&empty_exe_dir),
            Some(&temp_root),
            Some(sdk_dir.as_os_str()),
            None,
            Some(local_appdata.as_os_str()),
            None,
            &[],
            "adb.exe",
        );
        assert_eq!(resolved_from_cwd, bundled_win_adb);

        let resolved_from_sdk = resolve_adb_path_from_env(
            None,
            Some(&empty_exe_dir),
            Some(&empty_exe_dir),
            None,
            Some(sdk_dir.as_os_str()),
            Some(local_appdata.as_os_str()),
            None,
            &[],
            "adb.exe",
        );
        assert_eq!(resolved_from_sdk, sdk_adb);

        let resolved_from_local = resolve_adb_path_from_env(
            None,
            Some(&empty_exe_dir),
            Some(&empty_exe_dir),
            None,
            None,
            Some(local_appdata.as_os_str()),
            None,
            &[],
            "adb.exe",
        );
        assert_eq!(resolved_from_local, local_adb);

        let resolved_fallback = resolve_adb_path_from_env(
            None,
            Some(&empty_exe_dir),
            Some(&empty_exe_dir),
            None,
            None,
            None,
            None,
            &[],
            "adb.exe",
        );
        assert_eq!(resolved_fallback, PathBuf::from("adb.exe"));

        let _ = std::fs::remove_dir_all(&temp_root);
    }

    #[test]
    fn adb_bridge_discover_supports_macos_app_bundle_resources_and_home_sdk_fallback() {
        let default_fallbacks = unix_system_adb_fallbacks();
        assert_eq!(default_fallbacks[0], Path::new("/opt/homebrew/bin/adb"));
        assert_eq!(default_fallbacks[1], Path::new("/usr/local/bin/adb"));
        assert_eq!(
            default_fallbacks[2],
            Path::new("/opt/homebrew/share/android-commandlinetools/platform-tools/adb")
        );
        assert_eq!(
            default_fallbacks[3],
            Path::new("/usr/local/share/android-commandlinetools/platform-tools/adb")
        );
        assert_eq!(default_fallbacks[4], Path::new("/opt/local/bin/adb"));

        let unique = format!(
            "openmeld_macos_adb_discover_{}_{}",
            std::process::id(),
            now_unix_ms()
        );
        let temp_root = std::env::temp_dir().join(unique);
        let app_root = temp_root.join("OpenMeld.app");
        let contents_dir = app_root.join("Contents");
        let macos_exe_dir = contents_dir.join("MacOS");
        let bundle_res_payload_pt = contents_dir
            .join("Resources")
            .join("Payload")
            .join("platform-tools");
        let bundle_res_direct_pt = contents_dir.join("Resources").join("platform-tools");
        let bundle_helpers_pt = contents_dir.join("Helpers").join("platform-tools");

        let android_home_dir = temp_root.join("env_android_home");
        let android_home_pt = android_home_dir.join("platform-tools");

        let fake_home = temp_root.join("Users").join("openmeld");
        let macos_home_sdk_pt = fake_home
            .join("Library")
            .join("Android")
            .join("sdk")
            .join("platform-tools");
        let linux_home_sdk_pt = fake_home
            .join("Android")
            .join("Sdk")
            .join("platform-tools");

        let fake_homebrew_bin = temp_root.join("opt").join("homebrew").join("bin");
        let fake_usr_local_bin = temp_root.join("usr").join("local").join("bin");
        let fake_cmdtools_pt = temp_root
            .join("opt")
            .join("homebrew")
            .join("share")
            .join("android-commandlinetools")
            .join("platform-tools");

        let unbundled_exe_dir = temp_root.join("unbundled").join("bin");

        for dir in [
            &macos_exe_dir,
            &bundle_res_payload_pt,
            &bundle_res_direct_pt,
            &bundle_helpers_pt,
            &android_home_pt,
            &macos_home_sdk_pt,
            &linux_home_sdk_pt,
            &fake_homebrew_bin,
            &fake_usr_local_bin,
            &fake_cmdtools_pt,
            &unbundled_exe_dir,
        ] {
            std::fs::create_dir_all(dir).unwrap();
        }

        let bundle_res_payload_adb = bundle_res_payload_pt.join("adb");
        let bundle_res_direct_adb = bundle_res_direct_pt.join("adb");
        let bundle_helpers_adb = bundle_helpers_pt.join("adb");
        let android_home_adb = android_home_pt.join("adb");
        let macos_home_sdk_adb = macos_home_sdk_pt.join("adb");
        let linux_home_sdk_adb = linux_home_sdk_pt.join("adb");
        let fake_homebrew_adb = fake_homebrew_bin.join("adb");
        let fake_usr_local_adb = fake_usr_local_bin.join("adb");
        let fake_cmdtools_adb = fake_cmdtools_pt.join("adb");

        for file in [
            &bundle_res_payload_adb,
            &bundle_res_direct_adb,
            &bundle_helpers_adb,
            &android_home_adb,
            &macos_home_sdk_adb,
            &linux_home_sdk_adb,
            &fake_homebrew_adb,
            &fake_usr_local_adb,
            &fake_cmdtools_adb,
        ] {
            std::fs::write(file, b"stub").unwrap();
        }

        let fallbacks = [
            fake_homebrew_adb.as_path(),
            fake_usr_local_adb.as_path(),
            fake_cmdtools_adb.as_path(),
        ];

        // 1) OpenMeld.app/Contents/MacOS resolves Contents/Resources/Payload/platform-tools/adb
        //    ahead of Resources/platform-tools, Helpers/platform-tools, $ANDROID_HOME,
        //    $HOME/Library/Android/sdk, and Homebrew fallbacks.
        let resolved_bundle_payload = resolve_adb_path_from_env(
            None,
            Some(&macos_exe_dir),
            Some(&unbundled_exe_dir),
            Some(android_home_dir.as_os_str()),
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_bundle_payload, bundle_res_payload_adb);

        // Explicit OpenMeld.app directory also resolves Contents/Resources/Payload/platform-tools/adb.
        let resolved_explicit_app = resolve_adb_path_from_env(
            Some(app_root.clone()),
            Some(&unbundled_exe_dir),
            Some(&unbundled_exe_dir),
            Some(android_home_dir.as_os_str()),
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_explicit_app, bundle_res_payload_adb);

        // 2) Secondary .app bundle locations: Contents/Resources/platform-tools/adb then Contents/Helpers/platform-tools/adb.
        std::fs::remove_file(&bundle_res_payload_adb).unwrap();
        let resolved_bundle_res = resolve_adb_path_from_env(
            None,
            Some(&macos_exe_dir),
            Some(&unbundled_exe_dir),
            Some(android_home_dir.as_os_str()),
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_bundle_res, bundle_res_direct_adb);

        std::fs::remove_file(&bundle_res_direct_adb).unwrap();
        let resolved_bundle_helpers = resolve_adb_path_from_env(
            None,
            Some(&macos_exe_dir),
            Some(&unbundled_exe_dir),
            Some(android_home_dir.as_os_str()),
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_bundle_helpers, bundle_helpers_adb);

        // Direct exe_dir/Payload/platform-tools/adb still outranks <exe_parent>/Helpers/platform-tools/adb.
        let direct_exe_payload_pt = macos_exe_dir.join("Payload").join("platform-tools");
        std::fs::create_dir_all(&direct_exe_payload_pt).unwrap();
        let direct_exe_payload_adb = direct_exe_payload_pt.join("adb");
        std::fs::write(&direct_exe_payload_adb, b"stub").unwrap();
        let resolved_direct_exe = resolve_adb_path_from_env(
            None,
            Some(&macos_exe_dir),
            Some(&unbundled_exe_dir),
            Some(android_home_dir.as_os_str()),
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_direct_exe, direct_exe_payload_adb);

        // 3) Unbundled: $ANDROID_HOME outranks $HOME/Library/Android/sdk and Homebrew.
        let resolved_unbundled_env_sdk = resolve_adb_path_from_env(
            None,
            Some(&unbundled_exe_dir),
            Some(&unbundled_exe_dir),
            Some(android_home_dir.as_os_str()),
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_unbundled_env_sdk, android_home_adb);

        // 4) Unbundled GUI Finder/Dock launch (no ANDROID_HOME/ANDROID_SDK_ROOT):
        //    $HOME/Library/Android/sdk/platform-tools/adb resolves first, then $HOME/Android/Sdk/platform-tools/adb.
        let resolved_macos_home_sdk = resolve_adb_path_from_env(
            None,
            Some(&unbundled_exe_dir),
            Some(&unbundled_exe_dir),
            None,
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_macos_home_sdk, macos_home_sdk_adb);

        std::fs::remove_file(&macos_home_sdk_adb).unwrap();
        let resolved_linux_home_sdk = resolve_adb_path_from_env(
            None,
            Some(&unbundled_exe_dir),
            Some(&unbundled_exe_dir),
            None,
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_linux_home_sdk, linux_home_sdk_adb);

        // 5) Unbundled without SDK in $HOME: Homebrew /opt/homebrew/bin/adb -> /usr/local/bin/adb
        //    -> /opt/homebrew/share/android-commandlinetools/platform-tools/adb -> bare "adb".
        std::fs::remove_file(&linux_home_sdk_adb).unwrap();
        let resolved_homebrew = resolve_adb_path_from_env(
            None,
            Some(&unbundled_exe_dir),
            Some(&unbundled_exe_dir),
            None,
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_homebrew, fake_homebrew_adb);

        std::fs::remove_file(&fake_homebrew_adb).unwrap();
        let resolved_usr_local = resolve_adb_path_from_env(
            None,
            Some(&unbundled_exe_dir),
            Some(&unbundled_exe_dir),
            None,
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_usr_local, fake_usr_local_adb);

        std::fs::remove_file(&fake_usr_local_adb).unwrap();
        let resolved_cmdtools = resolve_adb_path_from_env(
            None,
            Some(&unbundled_exe_dir),
            Some(&unbundled_exe_dir),
            None,
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_cmdtools, fake_cmdtools_adb);

        std::fs::remove_file(&fake_cmdtools_adb).unwrap();
        let resolved_bare = resolve_adb_path_from_env(
            None,
            Some(&unbundled_exe_dir),
            Some(&unbundled_exe_dir),
            None,
            None,
            None,
            Some(fake_home.as_os_str()),
            &fallbacks,
            "adb",
        );
        assert_eq!(resolved_bare, PathBuf::from("adb"));

        let _ = std::fs::remove_dir_all(&temp_root);
    }
}
