use anyhow::Result;
use axum::{
    extract::{
        ws::{Message, WebSocket, WebSocketUpgrade},
        ConnectInfo, Query, State,
    },
    http::{header, HeaderMap, StatusCode},
    response::{IntoResponse, Response},
    routing::get,
    Router,
};
use base64::{engine::general_purpose::STANDARD as BASE64_STD, Engine};
use bytes::Bytes;
use futures_util::{SinkExt, StreamExt};
use meld_protocol::{ConnectCode, ControlMessage, FastInputEvent};
use meld_transport::{MeldSession, SessionEvent};
use parking_lot::{Mutex, RwLock};
use rand::Rng;
use serde::Deserialize;
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::net::{IpAddr, SocketAddr};
use std::path::PathBuf;
use std::sync::Arc;
use std::time::{Duration, Instant};
use tokio::sync::{mpsc, oneshot};

/// Alpha-transparent `64x64` Green Penguin + 4-Pane Frosted Glass brand icon (`image/png`).
pub const FAVICON_PNG_BYTES: &[u8] = include_bytes!("../assets/favicon.png");

/// Pairing codes expire 5 minutes (`300s`) after generation or rotation.
pub const PAIRING_CODE_TTL: Duration = Duration::from_secs(300);
/// Per-IP brute-force exponential backoff bounds (`2s` initial, capped at `120s`).
pub const BACKOFF_INITIAL_SECS: u64 = 2;
pub const BACKOFF_MAX_SECS: u64 = 120;

#[derive(Debug, Clone)]
struct IpBackoffRecord {
    failures: u32,
    locked_until: Option<Instant>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PairingReject {
    RateLimited { retry_after_secs: u64 },
    Expired { backoff_secs: u64 },
    InvalidCode { backoff_secs: u64 },
}

pub struct PairingSecurityGate {
    pairing_code: Arc<RwLock<String>>,
    issued_at: RwLock<Instant>,
    ip_backoff: Mutex<HashMap<IpAddr, IpBackoffRecord>>,
}

impl PairingSecurityGate {
    pub fn new(pairing_code: Arc<RwLock<String>>, now: Instant) -> Self {
        Self {
            pairing_code,
            issued_at: RwLock::new(now),
            ip_backoff: Mutex::new(HashMap::new()),
        }
    }

    pub fn backoff_secs_for_failures(failures: u32) -> u64 {
        if failures == 0 {
            return 0;
        }
        let shift = failures.saturating_sub(1).min(6);
        (BACKOFF_INITIAL_SECS << shift).min(BACKOFF_MAX_SECS)
    }

    pub fn reset_ttl(&self, now: Instant) {
        *self.issued_at.write() = now;
    }

    pub fn ttl_remaining_secs(&self, now: Instant) -> u64 {
        let issued = *self.issued_at.read();
        let elapsed = now.saturating_duration_since(issued);
        PAIRING_CODE_TTL.saturating_sub(elapsed).as_secs()
    }

    pub fn verify_attempt(
        &self,
        ip: IpAddr,
        candidate: &str,
        now: Instant,
    ) -> std::result::Result<(), PairingReject> {
        {
            let map = self.ip_backoff.lock();
            if let Some(rec) = map.get(&ip) {
                if let Some(until) = rec.locked_until {
                    if now < until {
                        let rem = until.saturating_duration_since(now).as_secs().max(1);
                        return Err(PairingReject::RateLimited {
                            retry_after_secs: rem,
                        });
                    }
                }
            }
        }

        let issued = *self.issued_at.read();
        if now.saturating_duration_since(issued) > PAIRING_CODE_TTL {
            let backoff = self.record_failure(ip, now);
            return Err(PairingReject::Expired {
                backoff_secs: backoff,
            });
        }

        let expected = self.pairing_code.read().trim().to_string();
        let cand_trimmed = candidate.trim();
        let matches = if expected.len() == ConnectCode::LENGTH {
            ConnectCode::normalize(cand_trimmed) == ConnectCode::normalize(&expected)
        } else {
            !expected.is_empty() && cand_trimmed == expected
        };

        if matches {
            self.ip_backoff.lock().remove(&ip);
            Ok(())
        } else {
            let backoff = self.record_failure(ip, now);
            Err(PairingReject::InvalidCode {
                backoff_secs: backoff,
            })
        }
    }

    fn record_failure(&self, ip: IpAddr, now: Instant) -> u64 {
        let mut map = self.ip_backoff.lock();
        if map.len() > 4096 {
            map.retain(|_, v| v.locked_until.map_or(false, |u| now < u));
        }
        let entry = map.entry(ip).or_insert(IpBackoffRecord {
            failures: 0,
            locked_until: None,
        });
        entry.failures = entry.failures.saturating_add(1);
        let delay_secs = Self::backoff_secs_for_failures(entry.failures);
        entry.locked_until = Some(now + Duration::from_secs(delay_secs));
        delay_secs
    }
}

#[derive(Clone)]
pub struct WebDesktopState {
    pub sessions: Arc<RwLock<HashMap<String, Arc<MeldSession>>>>,
    pub pairing_code: Arc<RwLock<String>>,
    pub security_gate: Arc<PairingSecurityGate>,
    pub web_root: PathBuf,
}

#[derive(Deserialize)]
pub struct WsAuthQuery {
    pub code: String,
    pub serial: Option<String>,
}

pub struct RunningWebHost {
    pub listen_addr: SocketAddr,
    pub pairing_code: Arc<RwLock<String>>,
    security_gate: Arc<PairingSecurityGate>,
    shutdown_tx: Option<oneshot::Sender<()>>,
}

impl RunningWebHost {
    pub fn rotate_code(&self) -> String {
        let code = generate_six_digit_code();
        *self.pairing_code.write() = code.clone();
        self.security_gate.reset_ttl(Instant::now());
        code
    }

    pub fn ttl_remaining_secs(&self) -> u64 {
        self.security_gate.ttl_remaining_secs(Instant::now())
    }

    pub fn stop(&mut self) {
        if let Some(tx) = self.shutdown_tx.take() {
            let _ = tx.send(());
        }
    }
}

pub fn generate_six_digit_code() -> String {
    let n: u32 = rand::thread_rng().gen_range(100_000..=999_999);
    format!("{n}")
}

pub async fn start_web_desktop_host(
    bind_addr: SocketAddr,
    web_root: PathBuf,
    sessions: Arc<RwLock<HashMap<String, Arc<MeldSession>>>>,
) -> Result<RunningWebHost> {
    let code = Arc::new(RwLock::new(generate_six_digit_code()));
    let gate = Arc::new(PairingSecurityGate::new(code.clone(), Instant::now()));
    let state = WebDesktopState {
        sessions,
        pairing_code: code.clone(),
        security_gate: gate.clone(),
        web_root,
    };

    let app = Router::new()
        .route("/", get(serve_index))
        .route("/favicon.png", get(serve_favicon))
        .route("/favicon.ico", get(serve_favicon))
        .route("/app.js", get(serve_js))
        .route("/styles.css", get(serve_css))
        .route("/ws", get(ws_handler))
        .with_state(state);

    let tcp_sock = if bind_addr.is_ipv4() {
        tokio::net::TcpSocket::new_v4()?
    } else {
        tokio::net::TcpSocket::new_v6()?
    };
    let _ = tcp_sock.set_nodelay(true);
    tcp_sock.bind(bind_addr)?;
    let listener = tcp_sock.listen(1024)?;
    let local_addr = listener.local_addr()?;
    let (shutdown_tx, shutdown_rx) = oneshot::channel::<()>();

    tokio::spawn(async move {
        let _ = axum::serve(
            listener,
            app.into_make_service_with_connect_info::<SocketAddr>(),
        )
        .with_graceful_shutdown(async move {
            let _ = shutdown_rx.await;
        })
        .await;
    });

    Ok(RunningWebHost {
        listen_addr: local_addr,
        pairing_code: code,
        security_gate: gate,
        shutdown_tx: Some(shutdown_tx),
    })
}

async fn serve_index() -> Response {
    (
        [
            (header::CONTENT_TYPE, "text/html; charset=utf-8"),
            (header::CACHE_CONTROL, "no-store, no-cache, must-revalidate"),
            (header::PRAGMA, "no-cache"),
        ],
        SELF_CONTAINED_INDEX_HTML,
    )
        .into_response()
}

async fn serve_js() -> Response {
    (
        [
            (header::CONTENT_TYPE, "application/javascript; charset=utf-8"),
            (header::CACHE_CONTROL, "no-store, no-cache, must-revalidate"),
            (header::PRAGMA, "no-cache"),
        ],
        SELF_CONTAINED_APP_JS,
    )
        .into_response()
}

async fn serve_favicon() -> Response {
    (
        [
            (header::CONTENT_TYPE, "image/png"),
            (header::CACHE_CONTROL, "public, max-age=86400"),
        ],
        FAVICON_PNG_BYTES,
    )
        .into_response()
}

async fn serve_css() -> Response {
    (
        [
            (header::CONTENT_TYPE, "text/css; charset=utf-8"),
            (header::CACHE_CONTROL, "no-store, no-cache, must-revalidate"),
            (header::PRAGMA, "no-cache"),
        ],
        SELF_CONTAINED_STYLES_CSS,
    )
        .into_response()
}

fn validate_same_host_origin(headers: &HeaderMap) -> bool {
    let Some(origin_val) = headers.get(header::ORIGIN).and_then(|v| v.to_str().ok()) else {
        return true;
    };
    let Some(host_val) = headers.get(header::HOST).and_then(|v| v.to_str().ok()) else {
        return true;
    };
    let stripped = origin_val
        .strip_prefix("http://")
        .or_else(|| origin_val.strip_prefix("https://"))
        .unwrap_or("");
    let origin_host = stripped.split('/').next().unwrap_or("");
    origin_host.eq_ignore_ascii_case(host_val)
}

async fn ws_handler(
    ws: WebSocketUpgrade,
    ConnectInfo(peer_addr): ConnectInfo<SocketAddr>,
    headers: HeaderMap,
    Query(q): Query<WsAuthQuery>,
    State(st): State<WebDesktopState>,
) -> Response {
    if !validate_same_host_origin(&headers) {
        return (StatusCode::FORBIDDEN, "Cross-origin WebSocket rejected").into_response();
    }

    let client_ip = peer_addr.ip();
    match st
        .security_gate
        .verify_attempt(client_ip, &q.code, Instant::now())
    {
        Ok(()) => ws.on_upgrade(move |socket| handle_browser_ws(socket, st, q.serial)),
        Err(PairingReject::RateLimited { retry_after_secs }) => (
            StatusCode::TOO_MANY_REQUESTS,
            [(header::RETRY_AFTER, retry_after_secs.to_string())],
            format!(
                "Too many failed pairing attempts. Try again in {retry_after_secs}s."
            ),
        )
            .into_response(),
        Err(PairingReject::Expired { backoff_secs }) => (
            StatusCode::UNAUTHORIZED,
            [(header::RETRY_AFTER, backoff_secs.to_string())],
            "Pairing code expired (5-minute TTL). Generate a fresh code in OpenMeld.",
        )
            .into_response(),
        Err(PairingReject::InvalidCode { backoff_secs }) => (
            StatusCode::UNAUTHORIZED,
            [(header::RETRY_AFTER, backoff_secs.to_string())],
            format!("Invalid OpenMeld pairing code (locked for {backoff_secs}s)."),
        )
            .into_response(),
    }
}

#[derive(Deserialize)]
#[serde(tag = "web_op", rename_all = "snake_case")]
enum BrowserGatewayOp {
    ListDir {
        req_id: u64,
        path: String,
    },
    DownloadFile {
        req_id: u64,
        path: String,
    },
    UploadFile {
        req_id: u64,
        file_name: String,
        data_b64: String,
    },
    PushClipboard {
        text: String,
        #[serde(default)]
        paste_now: bool,
        #[serde(default)]
        display_id: i32,
    },
    CanvasSnapshot {
        #[serde(default)]
        display_id: i32,
    },
}

fn build_tagged_binary(tag: u8, payload: &Bytes) -> Vec<u8> {
    let mut out = Vec::with_capacity(1 + payload.len());
    out.push(tag);
    out.extend_from_slice(payload);
    out
}

async fn handle_browser_ws(socket: WebSocket, st: WebDesktopState, serial_pref: Option<String>) {
    let sess_opt = {
        let map = st.sessions.read();
        if let Some(ref s) = serial_pref {
            map.get(s).cloned()
        } else {
            map.values().find(|x| x.is_connected()).cloned()
        }
    };
    let Some(sess) = sess_opt else {
        let (mut ws_tx, _) = socket.split();
        let _ = ws_tx
            .send(Message::Text(
                serde_json::json!({
                    "type": "gateway_error",
                    "error": "No connected Android phone session in OpenMeld."
                })
                .to_string(),
            ))
            .await;
        return;
    };

    let (mut ws_sink, mut ws_rx) = socket.split();
    let (out_tx, mut out_rx) = mpsc::channel::<Message>(256);

    let writer_task = tokio::spawn(async move {
        while let Some(msg) = out_rx.recv().await {
            if ws_sink.send(msg).await.is_err() {
                break;
            }
        }
    });

    // Subscribe before replaying cached hello & video SPS/PPS + IDR frames
    let mut sub = sess.subscribe();

    let initial_hello = sess.device_hello.read().clone();
    if let Some(hello) = initial_hello {
        if let Ok(txt) = serde_json::to_string(&hello) {
            let _ = out_tx.send(Message::Text(txt)).await;
        }
    }

    // Replay cached SPS/PPS config & latest IDR keyframes so WebCodecs starts in <50ms!
    let cached_cfgs: Vec<Bytes> = sess.cached_video_configs.read().values().cloned().collect();
    for cfg in cached_cfgs {
        let _ = out_tx
            .send(Message::Binary(build_tagged_binary(0x02, &cfg)))
            .await;
    }
    let cached_idrs: Vec<Bytes> = sess
        .cached_video_keyframes
        .read()
        .values()
        .cloned()
        .collect();
    for idr in cached_idrs {
        let _ = out_tx
            .send(Message::Binary(build_tagged_binary(0x02, &idr)))
            .await;
    }

    let out_tx_fwd = out_tx.clone();
    let forward_task = tokio::spawn(async move {
        loop {
            match sub.recv().await {
                Ok(ev) => match ev {
                    SessionEvent::Control(msg) => {
                        if let Ok(txt) = serde_json::to_string(&msg) {
                            if out_tx_fwd.send(Message::Text(txt)).await.is_err() {
                                break;
                            }
                        }
                    }
                    SessionEvent::RawControlJson(raw_txt) => {
                        if out_tx_fwd.send(Message::Text(raw_txt)).await.is_err() {
                            break;
                        }
                    }
                    SessionEvent::VideoFrame(payload) => {
                        if out_tx_fwd
                            .try_send(Message::Binary(build_tagged_binary(0x02, &payload)))
                            .is_err()
                        {
                            // Drop stale video frame on slow browser Wi-Fi rather than building latency
                        }
                    }
                    SessionEvent::AudioFrame(payload) => {
                        let _ = out_tx_fwd
                            .try_send(Message::Binary(build_tagged_binary(0x03, &payload)));
                    }
                    SessionEvent::WidgetFrame(payload) => {
                        let _ = out_tx_fwd
                            .try_send(Message::Binary(build_tagged_binary(0x07, &payload)));
                    }
                    SessionEvent::CallAudioFrame(payload) => {
                        let _ = out_tx_fwd
                            .try_send(Message::Binary(build_tagged_binary(0x0A, &payload)));
                    }
                    SessionEvent::CameraFrame(_) => {}
                    SessionEvent::Disconnected(_) => break,
                },
                Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => continue,
                Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
            }
        }
    });

    while let Some(Ok(msg)) = ws_rx.next().await {
        match msg {
            Message::Text(txt) => {
                if let Ok(gw_op) = serde_json::from_str::<BrowserGatewayOp>(&txt) {
                    let sess_c = sess.clone();
                    let tx_c = out_tx.clone();
                    tokio::spawn(async move {
                        handle_browser_gateway_op(sess_c, tx_c, gw_op).await;
                    });
                } else if let Ok(ctrl) = serde_json::from_str::<ControlMessage>(&txt) {
                    if let ControlMessage::OpenMainDisplay { .. } = &ctrl {
                        // Replay cached main display SPS/PPS + IDR immediately if already streaming
                        let cfg = sess.cached_video_configs.read().get(&0).cloned();
                        let idr = sess.cached_video_keyframes.read().get(&0).cloned();
                        if let Some(c) = cfg {
                            let _ = out_tx
                                .send(Message::Binary(build_tagged_binary(0x02, &c)))
                                .await;
                        }
                        if let Some(k) = idr {
                            let _ = out_tx
                                .send(Message::Binary(build_tagged_binary(0x02, &k)))
                                .await;
                        }
                    }
                    let _ = sess.send_control(&ctrl).await;
                } else if let Ok(inp) = serde_json::from_str::<FastInputEvent>(&txt) {
                    let _ = sess.send_fast_input(inp);
                }
            }
            Message::Binary(bin) => {
                if bin.first().copied() == Some(0x0A) && bin.len() > 1 {
                    let _ = sess.send_call_audio_uplink(&bin[1..]);
                } else if bin.first().copied() == Some(0x04) && bin.len() > 1 {
                    let zero_copy_payload = Bytes::from(bin).slice(1..);
                    if let Ok(inp) = FastInputEvent::parse(zero_copy_payload) {
                        let _ = sess.send_fast_input(inp);
                    }
                }
            }
            Message::Close(_) => break,
            _ => {}
        }
    }

    forward_task.abort();
    drop(out_tx);
    writer_task.abort();
}

async fn handle_browser_gateway_op(
    sess: Arc<MeldSession>,
    out_tx: mpsc::Sender<Message>,
    op: BrowserGatewayOp,
) {
    match op {
        BrowserGatewayOp::ListDir { req_id, path } => {
            let resp = match sess.fs_list_dir(&path).await {
                Ok(entries) => serde_json::json!({
                    "type": "web_fs_list_response",
                    "req_id": req_id,
                    "path": path,
                    "ok": true,
                    "entries": entries,
                }),
                Err(e) => serde_json::json!({
                    "type": "web_fs_list_response",
                    "req_id": req_id,
                    "path": path,
                    "ok": false,
                    "error": e.to_string(),
                }),
            };
            let _ = out_tx.send(Message::Text(resp.to_string())).await;
        }
        BrowserGatewayOp::DownloadFile { req_id, path } => {
            // Read up to 20 MiB in 512 KiB blocks for browser download
            const MAX_WEB_DOWNLOAD: u64 = 20 * 1024 * 1024;
            const STEP: u32 = 512 * 1024;
            let mut acc = Vec::new();
            let mut offset = 0u64;
            let mut err_msg = None;

            while offset < MAX_WEB_DOWNLOAD {
                match sess.fs_read_range(&path, offset, STEP).await {
                    Ok(chunk) => {
                        let got = chunk.len();
                        acc.extend_from_slice(&chunk);
                        offset += got as u64;
                        if (got as u32) < STEP {
                            break;
                        }
                    }
                    Err(e) => {
                        err_msg = Some(e.to_string());
                        break;
                    }
                }
            }

            let file_name = path.rsplit('/').next().unwrap_or("download.bin");
            let resp = if let Some(err) = err_msg {
                serde_json::json!({
                    "type": "web_fs_download_response",
                    "req_id": req_id,
                    "ok": false,
                    "error": err,
                })
            } else {
                serde_json::json!({
                    "type": "web_fs_download_response",
                    "req_id": req_id,
                    "ok": true,
                    "file_name": file_name,
                    "data_b64": BASE64_STD.encode(&acc),
                })
            };
            let _ = out_tx.send(Message::Text(resp.to_string())).await;
        }
        BrowserGatewayOp::UploadFile {
            req_id,
            file_name,
            data_b64,
        } => {
            let safe_name: String = file_name
                .chars()
                .map(|c| {
                    if matches!(c, '/' | '\\' | ':' | '*' | '?' | '"' | '<' | '>' | '|')
                        || c.is_control()
                    {
                        '_'
                    } else {
                        c
                    }
                })
                .collect();
            let remote_path = format!("/storage/emulated/0/Download/OpenMeld/{safe_name}");
            let resp = match BASE64_STD.decode(data_b64.as_bytes()) {
                Ok(bytes) if bytes.len() <= 32 * 1024 * 1024 => {
                    match sess.fs_write_file(&remote_path, &bytes).await {
                        Ok(()) => serde_json::json!({
                            "type": "web_fs_upload_response",
                            "req_id": req_id,
                            "ok": true,
                            "remote_path": remote_path,
                            "bytes": bytes.len(),
                        }),
                        Err(e) => serde_json::json!({
                            "type": "web_fs_upload_response",
                            "req_id": req_id,
                            "ok": false,
                            "error": e.to_string(),
                        }),
                    }
                }
                Ok(_) => serde_json::json!({
                    "type": "web_fs_upload_response",
                    "req_id": req_id,
                    "ok": false,
                    "error": "Upload exceeds 32 MiB web gateway cap; use Explorer Cloud Files for multi-GB files.",
                }),
                Err(e) => serde_json::json!({
                    "type": "web_fs_upload_response",
                    "req_id": req_id,
                    "ok": false,
                    "error": format!("Invalid Base64 upload payload: {e}"),
                }),
            };
            let _ = out_tx.send(Message::Text(resp.to_string())).await;
        }
        BrowserGatewayOp::PushClipboard {
            text,
            paste_now,
            display_id,
        } => {
            let mut hasher = Sha256::new();
            hasher.update(text.as_bytes());
            let sha: String = hasher
                .finalize()
                .iter()
                .map(|b| format!("{b:02x}"))
                .collect();
            let _ = sess
                .send_control(&ControlMessage::ClipboardUpdate {
                    mime: "text/plain".to_string(),
                    text: Some(text),
                    image_png_b64: None,
                    sha256: sha,
                    paste_now,
                    target_display_id: display_id,
                })
                .await;
        }
        BrowserGatewayOp::CanvasSnapshot { display_id } => {
            if let Ok(obs) = sess
                .mcp_observe_on_display(true, Some(display_id))
                .await
            {
                if let Some(png_b64) = obs.6 {
                    let msg = serde_json::json!({
                        "type": "web_canvas_fallback_frame",
                        "display_id": display_id,
                        "width": obs.0,
                        "height": obs.1,
                        "png_b64": png_b64,
                    });
                    let _ = out_tx.send(Message::Text(msg.to_string())).await;
                }
            }
        }
    }
}

// ==================== Self-Contained Dark Fluent HTML5 WebCodecs Console ====================

const SELF_CONTAINED_INDEX_HTML: &str = r#"<!DOCTYPE html>
<html lang="zh-CN">
<head>
  <meta charset="UTF-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>OpenMeld Web Console</title>
  <link rel="icon" type="image/png" href="/favicon.png" />
  <link rel="stylesheet" href="/styles.css" />
</head>
<body>
  <div id="auth-overlay" class="overlay">
    <div class="auth-card">
      <div class="brand-row">
        <img class="brand-icon" src="/favicon.png" width="32" height="32" alt="OpenMeld" />
        <h1>OpenMeld Web Console</h1>
      </div>
      <p>输入 OpenMeld 桌面端显示的 6 位局域网连接码（5 分钟有效，含防爆破保护）即可通过 WebCodecs 实时操控手机屏幕、独立应用窗口、剪贴板与文件。</p>
      <div class="auth-row">
        <input id="code-input" type="text" maxlength="14" placeholder="6 位连接码" autocomplete="off" />
        <button id="connect-btn" class="primary-btn">立即连接</button>
      </div>
      <div id="auth-error" class="error-msg"></div>
    </div>
  </div>

  <div id="desktop-stage" class="desktop hidden">
    <div id="drop-veil" class="drop-veil hidden">释放文件以直传至手机 /Download/OpenMeld</div>
    <div id="windows-layer" class="windows-layer"></div>

    <aside id="start-drawer" class="drawer start-menu hidden">
      <div class="drawer-header">
        <input id="app-filter" type="text" placeholder="搜索手机应用并在独立窗口启动..." />
      </div>
      <div id="app-grid" class="app-grid"></div>
    </aside>

    <aside id="tools-drawer" class="drawer tools-panel hidden">
      <h3>双向剪贴板同步</h3>
      <textarea id="clip-box" rows="3" placeholder="在此粘贴或输入文字发送至手机..."></textarea>
      <div class="row-gap">
        <button id="clip-push-btn" class="pill-btn">发送至剪贴板</button>
        <button id="clip-paste-btn" class="primary-btn">直接粘贴到焦点输入框</button>
      </div>

      <h3 class="mt-16">手机文件直传与浏览</h3>
      <div class="row-gap">
        <input id="file-picker" type="file" multiple class="hidden" />
        <button id="upload-btn" class="primary-btn">上传文件到手机</button>
        <button id="refresh-fs-btn" class="pill-btn">刷新 Download</button>
      </div>
      <div id="upload-status" class="muted-note">支持拖拽文件到网页任意位置直接上传</div>
      <div id="fs-list" class="fs-list"></div>
    </aside>

    <aside id="notif-drawer" class="drawer hidden">
      <div class="row-between">
        <h3>手机实时通知</h3>
        <button id="clear-notif-btn" class="pill-btn">清空</button>
      </div>
      <div id="notif-list"></div>
    </aside>

    <footer class="taskbar">
      <div class="taskbar-left">
        <img class="taskbar-brand-icon" src="/favicon.png" width="24" height="24" alt="OpenMeld" title="OpenMeld Web Console" />
        <button id="start-btn" class="pill-btn">应用启动器</button>
        <button id="main-screen-btn" class="primary-btn">手机主屏镜像</button>
        <button id="tools-btn" class="pill-btn">剪贴板与文件</button>
      </div>
      <div id="taskbar-windows" class="taskbar-center"></div>
      <div class="taskbar-right">
        <span id="codec-badge" class="status-pill">WebCodecs 就绪</span>
        <span id="device-badge" class="status-pill">等待设备</span>
        <button id="notif-btn" class="pill-btn">通知</button>
      </div>
    </footer>
  </div>

  <script src="/app.js"></script>
</body>
</html>
"#;

const SELF_CONTAINED_STYLES_CSS: &str = r#":root {
  --bg-deep: #0b0f17;
  --panel: rgba(23, 29, 43, 0.90);
  --panel-elev: rgba(31, 41, 59, 0.94);
  --border: rgba(148, 163, 184, 0.18);
  --accent: #3b82f6;
  --accent-hover: #2563eb;
  --text: #f8fafc;
  --muted: #94a3b8;
  --danger: #f87171;
  --success: #22c55e;
}
* { box-sizing: border-box; margin: 0; padding: 0; font-family: "Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, sans-serif; }
body { background: radial-gradient(circle at 18% 15%, #17233a 0%, #090d16 70%); color: var(--text); height: 100vh; overflow: hidden; }
.hidden { display: none !important; }
.overlay { display: flex; align-items: center; justify-content: center; height: 100vh; padding: 16px; }
.auth-card { background: var(--panel); border: 1px solid var(--border); backdrop-filter: blur(22px); padding: 30px; border-radius: 16px; width: 440px; max-width: 100%; box-shadow: 0 24px 56px rgba(0,0,0,0.6); }
.brand-row { display: flex; align-items: center; gap: 11px; margin-bottom: 12px; }
.brand-icon { width: 32px; height: 32px; flex-shrink: 0; filter: drop-shadow(0 2px 8px rgba(56, 189, 248, 0.25)); }
.taskbar-brand-icon { width: 24px; height: 24px; flex-shrink: 0; margin-right: 2px; filter: drop-shadow(0 1px 4px rgba(56, 189, 248, 0.22)); }
.auth-card h1 { font-size: 20px; font-weight: 600; }
.auth-card p { font-size: 13.5px; color: var(--muted); line-height: 1.55; margin-bottom: 18px; }
.auth-row { display: flex; gap: 10px; }
.auth-row input { flex: 1; padding: 10px 14px; border-radius: 9px; border: 1px solid var(--border); background: rgba(11, 15, 23, 0.85); color: var(--text); font-size: 17px; letter-spacing: 2px; text-align: center; outline: none; }
.auth-row input:focus, textarea:focus, .drawer-header input:focus, .ime-input:focus { border-color: var(--accent); }
button { cursor: pointer; color: var(--text); border: 1px solid transparent; padding: 8px 14px; border-radius: 8px; font-weight: 600; font-size: 12.5px; transition: background 0.15s, border-color 0.15s; }
.primary-btn { background: var(--accent); }
.primary-btn:hover { background: var(--accent-hover); }
.pill-btn { background: rgba(255,255,255,0.07); border-color: var(--border); }
.pill-btn:hover { background: rgba(255,255,255,0.13); }
.error-msg { color: var(--danger); font-size: 12.5px; margin-top: 10px; min-height: 18px; }
.desktop { position: relative; width: 100vw; height: 100vh; }
.drop-veil { position: absolute; inset: 14px; z-index: 900; border: 2px dashed var(--accent); border-radius: 16px; background: rgba(15, 23, 42, 0.82); display: flex; align-items: center; justify-content: center; font-size: 18px; font-weight: 600; pointer-events: none; }
.windows-layer { position: absolute; inset: 0 0 52px 0; overflow: hidden; }
.meld-win { position: absolute; background: #070a11; border: 1px solid var(--border); border-radius: 13px; box-shadow: 0 22px 50px rgba(0,0,0,0.65); display: flex; flex-direction: column; resize: both; overflow: hidden; min-width: 300px; min-height: 440px; }
.meld-titlebar { height: 36px; background: var(--panel-elev); border-bottom: 1px solid var(--border); display: flex; align-items: center; justify-content: space-between; padding: 0 10px 0 12px; cursor: move; user-select: none; font-size: 12.5px; font-weight: 600; }
.title-actions { display: flex; gap: 5px; }
.icon-btn { padding: 3px 8px; border-radius: 6px; background: rgba(255,255,255,0.06); font-size: 11.5px; }
.icon-btn:hover { background: rgba(255,255,255,0.16); }
.close-win:hover { background: #dc2626; }
.meld-canvas-wrap { flex: 1; position: relative; background: #000; display: flex; align-items: center; justify-content: center; overflow: hidden; touch-action: none; }
.meld-canvas-wrap canvas { width: 100%; height: 100%; object-fit: contain; }
.ime-bar { height: 34px; background: rgba(15, 23, 42, 0.96); border-top: 1px solid var(--border); display: flex; gap: 6px; padding: 4px 8px; }
.ime-input { flex: 1; background: rgba(255,255,255,0.06); border: 1px solid var(--border); border-radius: 6px; color: var(--text); padding: 0 8px; font-size: 12px; outline: none; }
.meld-navbar { height: 36px; background: var(--panel-elev); border-top: 1px solid var(--border); display: flex; justify-content: space-around; align-items: center; padding: 0 8px; }
.taskbar { position: absolute; bottom: 0; left: 0; right: 0; height: 52px; background: var(--panel); backdrop-filter: blur(20px); border-top: 1px solid var(--border); display: flex; align-items: center; justify-content: space-between; padding: 0 14px; z-index: 500; }
.taskbar-left, .taskbar-right, .taskbar-center { display: flex; align-items: center; gap: 8px; }
.status-pill { font-size: 11.5px; color: var(--muted); background: rgba(255,255,255,0.05); border: 1px solid var(--border); padding: 5px 10px; border-radius: 999px; }
.drawer { position: absolute; bottom: 60px; right: 14px; width: 360px; max-height: 74vh; overflow-y: auto; background: var(--panel-elev); backdrop-filter: blur(24px); border: 1px solid var(--border); border-radius: 14px; padding: 14px; z-index: 600; box-shadow: 0 20px 44px rgba(0,0,0,0.6); }
.start-menu { left: 14px; right: auto; width: 430px; }
.tools-panel { left: 150px; right: auto; width: 390px; }
.drawer h3 { font-size: 13.5px; margin-bottom: 8px; }
.mt-16 { margin-top: 16px; }
.row-gap { display: flex; gap: 8px; align-items: center; margin-top: 8px; }
.row-between { display: flex; justify-content: space-between; align-items: center; margin-bottom: 8px; }
textarea { width: 100%; background: rgba(11,15,23,0.8); border: 1px solid var(--border); border-radius: 8px; color: var(--text); padding: 8px 10px; font-size: 12.5px; resize: vertical; outline: none; }
.drawer-header input { width: 100%; padding: 9px 12px; border-radius: 8px; border: 1px solid var(--border); background: rgba(11,15,23,0.85); color: var(--text); margin-bottom: 10px; outline: none; }
.app-grid { display: grid; grid-template-columns: repeat(3, 1fr); gap: 8px; }
.app-item { background: rgba(255,255,255,0.05); border: 1px solid var(--border); padding: 10px 8px; border-radius: 10px; display: flex; flex-direction: column; align-items: center; gap: 6px; text-align: center; font-size: 11.5px; }
.app-item:hover { background: rgba(59,130,246,0.18); border-color: var(--accent); }
.app-icon { width: 36px; height: 36px; border-radius: 9px; object-fit: cover; background: rgba(59,130,246,0.22); display: flex; align-items: center; justify-content: center; font-weight: 700; font-size: 14px; }
.muted-note { font-size: 11.5px; color: var(--muted); margin-top: 6px; }
.fs-list { margin-top: 10px; display: flex; flex-direction: column; gap: 5px; max-height: 220px; overflow-y: auto; }
.fs-row { display: flex; justify-content: space-between; align-items: center; background: rgba(255,255,255,0.04); padding: 6px 9px; border-radius: 7px; font-size: 12px; }
.fs-name { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; max-width: 230px; }
.notif-card { background: rgba(255,255,255,0.05); border: 1px solid var(--border); padding: 10px; border-radius: 9px; margin-top: 8px; font-size: 12.5px; line-height: 1.45; }
"#;

const SELF_CONTAINED_APP_JS: &str = r#"(() => {
  let ws = null;
  let allApps = [];
  let nextReqId = 1;
  let currentFsPath = "/storage/emulated/0/Download";
  const hasWebCodecs = typeof window.VideoDecoder === "function";
  const windows = new Map(); // displayId -> windowObj
  const pendingAppWindows = new Map(); // packageName -> windowObj
  const bufferedConfigByDisplay = new Map(); // displayId -> Uint8Array

  const authOverlay = document.getElementById("auth-overlay");
  const desktopStage = document.getElementById("desktop-stage");
  const codeInput = document.getElementById("code-input");
  const authError = document.getElementById("auth-error");
  const windowsLayer = document.getElementById("windows-layer");
  const startDrawer = document.getElementById("start-drawer");
  const toolsDrawer = document.getElementById("tools-drawer");
  const notifDrawer = document.getElementById("notif-drawer");
  const appGrid = document.getElementById("app-grid");
  const appFilter = document.getElementById("app-filter");
  const notifList = document.getElementById("notif-list");
  const deviceBadge = document.getElementById("device-badge");
  const codecBadge = document.getElementById("codec-badge");
  const clipBox = document.getElementById("clip-box");
  const fsList = document.getElementById("fs-list");
  const uploadStatus = document.getElementById("upload-status");
  const dropVeil = document.getElementById("drop-veil");

  codecBadge.textContent = hasWebCodecs ? "WebCodecs H.264 硬件解码" : "Canvas 兼容渲染模式";

  async function tryConnect() {
    const code = codeInput.value.trim();
    if (!code) return;
    authError.textContent = "正在验证安全连接码...";
    const proto = location.protocol === "https:" ? "wss:" : "ws:";
    const wsUrl = `${proto}//${location.host}/ws?code=${encodeURIComponent(code)}`;

    try {
      ws = new WebSocket(wsUrl);
      ws.binaryType = "arraybuffer";
    } catch (e) {
      authError.textContent = "连接初始化失败: " + e;
      return;
    }

    let opened = false;
    ws.onopen = () => {
      opened = true;
      authError.textContent = "";
      authOverlay.classList.add("hidden");
      desktopStage.classList.remove("hidden");
      sendJson({ type: "list_apps_request", include_icons: true });
      spawnOrFocusMainScreen();
      requestDirListing(currentFsPath);
    };
    ws.onerror = () => {
      if (!opened) {
        authError.textContent = "连接被拒绝：连接码错误、已超过 5 分钟有效期或触发防爆破退避锁定。";
      }
    };
    ws.onclose = () => {
      if (opened) {
        deviceBadge.textContent = "连接已断开";
      }
    };
    ws.onmessage = (ev) => {
      if (typeof ev.data === "string") {
        try { handleControlJson(JSON.parse(ev.data)); } catch (_) {}
      } else {
        handleBinaryFrame(new Uint8Array(ev.data));
      }
    };
  }

  document.getElementById("connect-btn").onclick = tryConnect;
  codeInput.addEventListener("keydown", (e) => { if (e.key === "Enter") tryConnect(); });

  function sendJson(obj) {
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify(obj));
    }
  }

  // Reusable 44-byte binary FastInput packet ([0x04, ...43-byte Big-Endian FastInputEvent])
  // eliminating JSON.stringify + Rust JSON parse overhead on every pointer/wheel/key event.
  const fastInputScratch = new ArrayBuffer(44);
  const fastInputBytes = new Uint8Array(fastInputScratch);
  const fastInputView = new DataView(fastInputScratch);
  fastInputBytes[0] = 0x04;

  function sendFastInputBinary(kind, displayId, action, pointerCount, x1, y1, x2, y2, scrollX, scrollY, keycode, metaState, timingUs) {
    if (!ws || ws.readyState !== WebSocket.OPEN) return;
    fastInputBytes[1] = kind & 0xFF;
    fastInputView.setInt32(2, displayId | 0, false);
    fastInputBytes[6] = action & 0xFF;
    fastInputBytes[7] = pointerCount & 0xFF;
    fastInputView.setFloat32(8, x1, false);
    fastInputView.setFloat32(12, y1, false);
    fastInputView.setFloat32(16, x2, false);
    fastInputView.setFloat32(20, y2, false);
    fastInputView.setFloat32(24, scrollX, false);
    fastInputView.setFloat32(28, scrollY, false);
    fastInputView.setInt32(32, keycode | 0, false);
    fastInputView.setInt32(36, metaState | 0, false);
    fastInputView.setUint32(40, timingUs >>> 0, false);
    ws.send(fastInputScratch);
  }

  // Extract exact WebCodecs codec string (e.g. avc1.42C029 / avc1.64002A) from Annex-B SPS NAL (type 7)
  function deriveAvcCodecFromAnnexB(nal) {
    for (let i = 0; i + 7 < nal.length; i++) {
      let scLen = 0;
      if (nal[i] === 0 && nal[i + 1] === 0 && nal[i + 2] === 1) scLen = 3;
      else if (nal[i] === 0 && nal[i + 1] === 0 && nal[i + 2] === 0 && nal[i + 3] === 1) scLen = 4;
      if (scLen > 0) {
        const hdrPos = i + scLen;
        if (hdrPos + 3 < nal.length && (nal[hdrPos] & 0x1F) === 7) {
          const p = nal[hdrPos + 1].toString(16).padStart(2, "0").toUpperCase();
          const c = nal[hdrPos + 2].toString(16).padStart(2, "0").toUpperCase();
          const l = nal[hdrPos + 3].toString(16).padStart(2, "0").toUpperCase();
          return `avc1.${p}${c}${l}`;
        }
      }
    }
    return "avc1.42E028";
  }

  function handleControlJson(msg) {
    switch (msg.type) {
      case "gateway_error":
        alert(msg.error || "Gateway Error");
        break;
      case "device_hello":
        deviceBadge.textContent = `${msg.manufacturer || ""} ${msg.model || msg.serial} · Android ${msg.android_release || ""}`.trim();
        break;
      case "list_apps_response":
        allApps = msg.apps || [];
        renderApps();
        break;
      case "display_opened": {
        const id = msg.display_id;
        const uid = msg.user_id || 0;
        const compositeKey = msg.package_name ? `${msg.package_name}#${uid}` : "";
        const matchedKey = pendingAppWindows.has(compositeKey)
          ? compositeKey
          : (msg.package_name && pendingAppWindows.has(msg.package_name) ? msg.package_name : "");
        if (matchedKey) {
          const wObj = pendingAppWindows.get(matchedKey);
          pendingAppWindows.delete(matchedKey);
          wObj.displayId = id;
          wObj.remoteW = msg.width || wObj.remoteW;
          wObj.remoteH = msg.height || wObj.remoteH;
          windows.set(id, wObj);
          sendJson({ type: "request_sync_frame", display_id: id });
        }
        break;
      }
      case "clipboard_update":
        if (msg.text) clipBox.value = msg.text;
        break;
      case "notification_posted": {
        const card = document.createElement("div");
        card.className = "notif-card";
        const otp = msg.otp_code ? ` <span style="color:#38bdf8">[验证码 ${escapeHtml(msg.otp_code)}]</span>` : "";
        card.innerHTML = `<strong>${escapeHtml(msg.app_name || "App")} · ${escapeHtml(msg.title || "")}${otp}</strong><div>${escapeHtml(msg.body || "")}</div>`;
        notifList.prepend(card);
        break;
      }
      case "web_canvas_fallback_frame": {
        const wObj = windows.get(msg.display_id || 0);
        if (wObj && msg.png_b64) {
          const img = new Image();
          img.onload = () => {
            if (msg.width > 0 && msg.height > 0) {
              wObj.remoteW = msg.width;
              wObj.remoteH = msg.height;
              wObj.canvas.width = msg.width;
              wObj.canvas.height = msg.height;
            }
            wObj.ctx.drawImage(img, 0, 0, wObj.canvas.width, wObj.canvas.height);
          };
          img.src = "data:image/png;base64," + msg.png_b64;
        }
        break;
      }
      case "web_fs_list_response":
        renderFsList(msg);
        break;
      case "web_fs_download_response":
        if (msg.ok && msg.data_b64) {
          const bin = atob(msg.data_b64);
          const arr = new Uint8Array(bin.length);
          for (let i = 0; i < bin.length; i++) arr[i] = bin.charCodeAt(i);
          const blob = new Blob([arr]);
          const a = document.createElement("a");
          a.href = URL.createObjectURL(blob);
          a.download = msg.file_name || "download.bin";
          a.click();
          setTimeout(() => URL.revokeObjectURL(a.href), 5000);
        } else {
          uploadStatus.textContent = "下载失败: " + (msg.error || "未知错误");
        }
        break;
      case "web_fs_upload_response":
        if (msg.ok) {
          uploadStatus.textContent = `已上传至 ${msg.remote_path} (${(msg.bytes / 1024).toFixed(1)} KB)`;
          requestDirListing("/storage/emulated/0/Download/OpenMeld");
        } else {
          uploadStatus.textContent = "上传失败: " + (msg.error || "未知错误");
        }
        break;
    }
  }

  function ensureDecoder(wObj, spsBytes) {
    if (!hasWebCodecs) return;
    const codecStr = spsBytes ? deriveAvcCodecFromAnnexB(spsBytes) : (wObj.codecStr || "avc1.42E028");
    if (wObj.decoder && wObj.decoder.state === "configured" && wObj.codecStr === codecStr) return;
    if (wObj.decoder) { try { wObj.decoder.close(); } catch (_) {} }
    wObj.codecStr = codecStr;
    wObj.awaitingKey = true;
    wObj.decoder = new VideoDecoder({
      output: (frame) => {
        if (wObj.canvas.width !== frame.displayWidth || wObj.canvas.height !== frame.displayHeight) {
          wObj.canvas.width = frame.displayWidth;
          wObj.canvas.height = frame.displayHeight;
        }
        wObj.remoteW = frame.displayWidth || wObj.remoteW;
        wObj.remoteH = frame.displayHeight || wObj.remoteH;
        wObj.ctx.drawImage(frame, 0, 0);
        wObj.hasRenderedFrame = true;
        frame.close();
      },
      error: () => {
        wObj.decoder = null;
        wObj.awaitingKey = true;
        if (wObj.displayId >= 0) sendJson({ type: "request_sync_frame", display_id: wObj.displayId });
      }
    });
    try {
      wObj.decoder.configure({ codec: codecStr, optimizeForLatency: true, hardwareAcceleration: "prefer-hardware" });
    } catch (_) {
      try {
        wObj.decoder.configure({ codec: codecStr, optimizeForLatency: true });
      } catch (_) {
        wObj.decoder.configure({ codec: "avc1.42E028", optimizeForLatency: true });
      }
    }
  }

  function handleBinaryFrame(bytes) {
    if (bytes.length < 18 || bytes[0] !== 0x02) return;
    const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    const displayId = view.getInt32(1, false);
    const ptsHi = view.getInt32(5, false);
    const ptsLo = view.getUint32(9, false);
    const ptsUs = ptsHi >= 0 ? (ptsHi * 4294967296 + ptsLo) : Math.trunc(performance.now() * 1000);
    const flags = bytes[13];
    const width = view.getUint16(14, false);
    const height = view.getUint16(16, false);
    const nal = bytes.subarray(18);

    if ((flags & 0x02) !== 0) {
      bufferedConfigByDisplay.set(displayId, nal.slice());
    }

    const wObj = windows.get(displayId);
    if (!wObj) return;
    if (width > 0) wObj.remoteW = width;
    if (height > 0) wObj.remoteH = height;

    wObj.rxBytes = (wObj.rxBytes || 0) + nal.length;
    if (wObj.rxBytes - (wObj.ackedBytes || 0) >= 262144) {
      wObj.ackedBytes = wObj.rxBytes;
      sendJson({ type: "frame_ack", display_id: displayId, cumulative_bytes: wObj.rxBytes });
    }

    if (!hasWebCodecs) return;

    if ((flags & 0x02) !== 0) {
      wObj.spsPps = nal.slice();
      ensureDecoder(wObj, wObj.spsPps);
      return;
    }

    if (!wObj.spsPps && bufferedConfigByDisplay.has(displayId)) {
      wObj.spsPps = bufferedConfigByDisplay.get(displayId);
    }
    ensureDecoder(wObj, wObj.spsPps);
    if (!wObj.decoder || wObj.decoder.state !== "configured") return;

    const isKey = (flags & 0x01) !== 0;
    if (wObj.awaitingKey && !isKey) {
      sendJson({ type: "request_sync_frame", display_id: displayId });
      return;
    }

    let chunkData = nal;
    if (isKey && wObj.spsPps) {
      const merged = new Uint8Array(wObj.spsPps.length + nal.length);
      merged.set(wObj.spsPps, 0);
      merged.set(nal, wObj.spsPps.length);
      chunkData = merged;
    }

    try {
      wObj.decoder.decode(new EncodedVideoChunk({
        type: isKey ? "key" : "delta",
        timestamp: ptsUs,
        data: chunkData
      }));
      if (isKey) wObj.awaitingKey = false;
    } catch (_) {
      wObj.awaitingKey = true;
      sendJson({ type: "request_sync_frame", display_id: displayId });
    }
  }

  function spawnOrFocusMainScreen() {
    if (windows.has(0)) return;
    spawnWindow("手机主屏幕", 0, null);
    sendJson({ type: "open_main_display", max_size: 1280, bitrate_bps: 8000000, max_fps: 60 });
    sendJson({ type: "request_sync_frame", display_id: 0 });
  }

  function spawnWindow(title, displayId, pkgName) {
    const winEl = document.createElement("div");
    winEl.className = "meld-win";
    winEl.style.width = "372px";
    winEl.style.height = "720px";
    winEl.style.left = `${44 + windows.size * 46}px`;
    winEl.style.top = `${28 + windows.size * 24}px`;

    winEl.innerHTML = `
      <div class="meld-titlebar">
        <span>${escapeHtml(title)}</span>
        <div class="title-actions">
          <button class="icon-btn sync-idr" title="刷新关键帧">IDR</button>
          <button class="icon-btn close-win" title="关闭窗口">✕</button>
        </div>
      </div>
      <div class="meld-canvas-wrap"><canvas width="720" height="1560"></canvas></div>
      <div class="ime-bar">
        <input class="ime-input" type="text" placeholder="直接输入中英文并按回车发送到手机..." />
        <button class="primary-btn ime-send">发送</button>
      </div>
      <div class="meld-navbar">
        <button class="pill-btn" data-key="4">返回</button>
        <button class="pill-btn" data-key="3">桌面</button>
        <button class="pill-btn" data-key="187">多任务</button>
      </div>
    `;
    windowsLayer.appendChild(winEl);

    const canvas = winEl.querySelector("canvas");
    const canvasWrap = winEl.querySelector(".meld-canvas-wrap");
    const ctx2d = canvas.getContext("2d", { alpha: false, desynchronized: true }) || canvas.getContext("2d");
    const wObj = {
      displayId,
      winEl,
      canvas,
      ctx: ctx2d,
      decoder: null,
      spsPps: bufferedConfigByDisplay.get(displayId) || null,
      codecStr: null,
      awaitingKey: true,
      hasRenderedFrame: false,
      fallbackTimer: null,
      resizeTimer: null,
      resizeObserver: null,
      remoteW: 1080,
      remoteH: 2340,
      lastSentX: -1,
      lastSentY: -1,
      downAtMs: 0
    };

    if (displayId >= 0) windows.set(displayId, wObj);
    else if (pkgName) pendingAppWindows.set(pkgName, wObj);

    // Canvas fallback timer when WebCodecs is unavailable (e.g. non-HTTPS LAN IP)
    if (!hasWebCodecs) {
      wObj.fallbackTimer = setInterval(() => {
        if (wObj.displayId >= 0) {
          sendJson({ web_op: "canvas_snapshot", display_id: wObj.displayId });
        }
      }, 900);
    }

    const bar = winEl.querySelector(".meld-titlebar");
    let dragOffX = 0, dragOffY = 0, dragging = false;
    bar.addEventListener("pointerdown", (e) => {
      if (e.target.closest("button")) return;
      dragging = true;
      dragOffX = e.clientX - winEl.offsetLeft;
      dragOffY = e.clientY - winEl.offsetTop;
      bar.setPointerCapture(e.pointerId);
    });
    bar.addEventListener("pointermove", (e) => {
      if (!dragging) return;
      winEl.style.left = `${Math.max(0, e.clientX - dragOffX)}px`;
      winEl.style.top = `${Math.max(0, e.clientY - dragOffY)}px`;
    });
    bar.addEventListener("pointerup", () => { dragging = false; });

    let activePointerId = null;
    const mapPoint = (e) => {
      const r = canvas.getBoundingClientRect();
      const cw = r.width || 1;
      const ch = r.height || 1;
      const videoAspect = (wObj.remoteW || 1080) / (wObj.remoteH || 2340);
      const boxAspect = cw / ch;
      let vx = 0, vy = 0, vw = cw, vh = ch;
      if (boxAspect > videoAspect) {
        vw = ch * videoAspect;
        vx = (cw - vw) * 0.5;
      } else {
        vh = cw / videoAspect;
        vy = (ch - vh) * 0.5;
      }
      const nx = Math.max(0, Math.min(1, (e.clientX - r.left - vx) / Math.max(1, vw)));
      const ny = Math.max(0, Math.min(1, (e.clientY - r.top - vy) / Math.max(1, vh)));
      return [nx * wObj.remoteW, ny * wObj.remoteH];
    };

    const emitKeyTap = (kc) => {
      const disp = Math.max(0, wObj.displayId);
      sendFastInputBinary(2, disp, 0, 0, 0, 0, 0, 0, 0, 0, kc, 0, 0);
      sendFastInputBinary(2, disp, 1, 0, 0, 0, 0, 0, 0, 0, kc, 0, 1000);
    };

    const emitPointer = (kind, action, e) => {
      if (wObj.displayId < 0) return;
      const [x1, y1] = mapPoint(e);
      if (kind === 5) {
        if ((ws && ws.bufferedAmount > 65536) || (Math.abs(x1 - wObj.lastSentX) < 0.75 && Math.abs(y1 - wObj.lastSentY) < 0.75)) {
          return;
        }
      }
      wObj.lastSentX = x1;
      wObj.lastSentY = y1;
      const timingUs = action === 0 ? 0 : Math.max(1, Math.trunc((performance.now() - wObj.downAtMs) * 1000));
      sendFastInputBinary(kind, wObj.displayId, action, 1, x1, y1, 0, 0, 0, 0, 0, 0, timingUs);
    };

    canvas.addEventListener("contextmenu", (e) => e.preventDefault());
    canvas.addEventListener("pointerdown", (e) => {
      if (e.button === 2) {
        e.preventDefault();
        emitKeyTap(4); // Right-click -> Android Back
        return;
      }
      if (e.button !== 0 && e.pointerType === "mouse") return;
      activePointerId = e.pointerId;
      wObj.downAtMs = performance.now();
      try { canvas.setPointerCapture(e.pointerId); } catch (_) {}
      emitPointer(0, 0, e);
    });
    canvas.addEventListener("pointermove", (e) => {
      if (activePointerId === e.pointerId) emitPointer(0, 2, e);
      else if (activePointerId === null && e.pointerType === "mouse") emitPointer(5, 2, e);
    });
    canvas.addEventListener("pointerup", (e) => {
      if (activePointerId !== e.pointerId) return;
      activePointerId = null;
      emitPointer(0, 1, e);
      if (!hasWebCodecs && wObj.displayId >= 0) {
        setTimeout(() => sendJson({ web_op: "canvas_snapshot", display_id: wObj.displayId }), 200);
      }
    });
    const cancelPointer = (e) => {
      if (activePointerId === null || (e && e.pointerId !== undefined && activePointerId !== e.pointerId)) return;
      activePointerId = null;
      if (wObj.displayId >= 0) {
        const timingUs = Math.max(1, Math.trunc((performance.now() - wObj.downAtMs) * 1000));
        sendFastInputBinary(0, wObj.displayId, 3, 1, wObj.lastSentX > 0 ? wObj.lastSentX : 0, wObj.lastSentY > 0 ? wObj.lastSentY : 0, 0, 0, 0, 0, 0, 0, timingUs);
      }
    };
    canvas.addEventListener("pointercancel", cancelPointer);
    canvas.addEventListener("lostpointercapture", cancelPointer);

    canvas.addEventListener("wheel", (e) => {
      e.preventDefault();
      if (wObj.displayId < 0) return;
      const [x1, y1] = mapPoint(e);
      const scale = e.deltaMode === 1 ? (1 / 3) : (e.deltaMode === 2 ? 1 : (1 / 120));
      sendFastInputBinary(1, wObj.displayId, 2, 1, x1, y1, 0, 0, -e.deltaX * scale, -e.deltaY * scale, 0, 0, 0);
    }, { passive: false });

    if (typeof ResizeObserver === "function" && canvasWrap) {
      let lastReqW = 0, lastReqH = 0;
      wObj.resizeObserver = new ResizeObserver((entries) => {
        if (wObj.displayId <= 0 || !entries.length) return;
        const cr = entries[0].contentRect;
        const dpr = Math.min(2, window.devicePixelRatio || 1);
        const targetW = Math.min(1600, Math.max(320, Math.round((cr.width * dpr) / 8) * 8));
        const targetH = Math.min(1600, Math.max(320, Math.round((cr.height * dpr) / 8) * 8));
        if (targetW === lastReqW && targetH === lastReqH) return;
        if (wObj.resizeTimer) clearTimeout(wObj.resizeTimer);
        wObj.resizeTimer = setTimeout(() => {
          if (wObj.displayId > 0) {
            lastReqW = targetW;
            lastReqH = targetH;
            sendJson({
              type: "resize_virtual_display",
              display_id: wObj.displayId,
              width: targetW,
              height: targetH,
              dpi: 240,
              pins_density: false
            });
          }
        }, 90);
      });
      wObj.resizeObserver.observe(canvasWrap);
    }

    const imeInput = winEl.querySelector(".ime-input");
    const commitIme = () => {
      const val = imeInput.value;
      if (!val || wObj.displayId < 0) return;
      sendJson({ type: "ime_commit_text", display_id: wObj.displayId, text: val });
      imeInput.value = "";
    };
    winEl.querySelector(".ime-send").onclick = commitIme;
    imeInput.addEventListener("keydown", (e) => {
      if (e.key === "Enter") { e.preventDefault(); commitIme(); }
    });

    winEl.querySelectorAll("[data-key]").forEach((btn) => {
      btn.onclick = () => {
        const kc = parseInt(btn.getAttribute("data-key"), 10);
        emitKeyTap(kc);
      };
    });

    winEl.querySelector(".sync-idr").onclick = () => {
      if (wObj.displayId >= 0) {
        sendJson({ type: "request_sync_frame", display_id: wObj.displayId });
        if (!hasWebCodecs) sendJson({ web_op: "canvas_snapshot", display_id: wObj.displayId });
      }
    };

    winEl.querySelector(".close-win").onclick = () => {
      if (wObj.fallbackTimer) clearInterval(wObj.fallbackTimer);
      if (wObj.resizeTimer) clearTimeout(wObj.resizeTimer);
      if (wObj.resizeObserver) { try { wObj.resizeObserver.disconnect(); } catch (_) {} }
      if (wObj.displayId > 0) sendJson({ type: "close_display", display_id: wObj.displayId });
      if (wObj.displayId >= 0) windows.delete(wObj.displayId);
      if (wObj.decoder) { try { wObj.decoder.close(); } catch (_) {} }
      winEl.remove();
    };
  }

  function renderApps() {
    const q = appFilter.value.trim().toLowerCase();
    appGrid.innerHTML = "";
    allApps
      .filter((a) => !q || (a.label || "").toLowerCase().includes(q) || (a.package_name || "").toLowerCase().includes(q) || (a.profile_name || "").toLowerCase().includes(q))
      .forEach((app) => {
        const uid = app.user_id || 0;
        const isWork = uid > 0 || !!app.is_work_profile;
        const b = document.createElement("button");
        b.className = "app-item";
        const iconHtml = app.icon_png_b64
          ? `<img class="app-icon" src="data:image/png;base64,${app.icon_png_b64}" alt="" />`
          : `<div class="app-icon">${escapeHtml((app.label || app.package_name || "A").slice(0, 1))}</div>`;
        const displayTitle = isWork
          ? `${app.label || app.package_name} (${app.profile_name || "工作"})`
          : (app.label || app.package_name);
        b.innerHTML = `${iconHtml}<span>${escapeHtml(displayTitle)}</span>`;
        b.onclick = () => {
          startDrawer.classList.add("hidden");
          const slotKey = `${app.package_name}#${uid}`;
          spawnWindow(displayTitle, -1, slotKey);
          sendJson({
            type: "open_meld_app_display",
            package_name: app.package_name,
            user_id: uid,
            width: 960,
            height: 1440,
            dpi: 240,
            bitrate_bps: 8000000,
            pins_density: false
          });
        };
        appGrid.appendChild(b);
      });
  }

  function requestDirListing(path) {
    currentFsPath = path;
    sendJson({ web_op: "list_dir", req_id: nextReqId++, path });
  }

  function renderFsList(msg) {
    fsList.innerHTML = "";
    if (!msg.ok) {
      fsList.innerHTML = `<div class="muted-note">${escapeHtml(msg.error || "无法读取目录")}</div>`;
      return;
    }
    if (msg.path && msg.path !== "/storage/emulated/0") {
      const up = document.createElement("div");
      up.className = "fs-row";
      up.innerHTML = `<span class="fs-name">.. (返回上级目录)</span><button class="pill-btn">打开</button>`;
      up.querySelector("button").onclick = () => {
        const parent = msg.path.split("/").slice(0, -1).join("/") || "/storage/emulated/0";
        requestDirListing(parent);
      };
      fsList.appendChild(up);
    }
    (msg.entries || []).slice(0, 100).forEach((entry) => {
      const row = document.createElement("div");
      row.className = "fs-row";
      const sizeTxt = entry.is_dir ? "文件夹" : `${(entry.size / 1024).toFixed(1)} KB`;
      row.innerHTML = `<span class="fs-name" title="${escapeHtml(entry.name)}">${escapeHtml(entry.name)} · ${sizeTxt}</span><button class="pill-btn">${entry.is_dir ? "进入" : "下载"}</button>`;
      row.querySelector("button").onclick = () => {
        const full = entry.path || `${msg.path}/${entry.name}`;
        if (entry.is_dir) requestDirListing(full);
        else {
          uploadStatus.textContent = `正在下载 ${entry.name}...`;
          sendJson({ web_op: "download_file", req_id: nextReqId++, path: full });
        }
      };
      fsList.appendChild(row);
    });
  }

  async function uploadFiles(fileList) {
    for (const file of Array.from(fileList)) {
      uploadStatus.textContent = `正在上传 ${file.name}...`;
      const buf = await file.arrayBuffer();
      const bytes = new Uint8Array(buf);
      let binary = "";
      const step = 0x8000;
      for (let i = 0; i < bytes.length; i += step) {
        binary += String.fromCharCode.apply(null, bytes.subarray(i, i + step));
      }
      sendJson({
        web_op: "upload_file",
        req_id: nextReqId++,
        file_name: file.name,
        data_b64: btoa(binary)
      });
    }
  }

  appFilter.oninput = renderApps;
  document.getElementById("start-btn").onclick = () => startDrawer.classList.toggle("hidden");
  document.getElementById("tools-btn").onclick = () => toolsDrawer.classList.toggle("hidden");
  document.getElementById("notif-btn").onclick = () => notifDrawer.classList.toggle("hidden");
  document.getElementById("clear-notif-btn").onclick = () => { notifList.innerHTML = ""; };
  document.getElementById("main-screen-btn").onclick = spawnOrFocusMainScreen;

  document.getElementById("clip-push-btn").onclick = () => {
    if (clipBox.value) sendJson({ web_op: "push_clipboard", text: clipBox.value, paste_now: false, display_id: 0 });
  };
  document.getElementById("clip-paste-btn").onclick = () => {
    if (clipBox.value) sendJson({ web_op: "push_clipboard", text: clipBox.value, paste_now: true, display_id: 0 });
  };

  const filePicker = document.getElementById("file-picker");
  document.getElementById("upload-btn").onclick = () => filePicker.click();
  filePicker.onchange = () => { if (filePicker.files && filePicker.files.length) uploadFiles(filePicker.files); };
  document.getElementById("refresh-fs-btn").onclick = () => requestDirListing("/storage/emulated/0/Download");

  window.addEventListener("dragover", (e) => {
    e.preventDefault();
    if (!desktopStage.classList.contains("hidden")) dropVeil.classList.remove("hidden");
  });
  window.addEventListener("dragleave", (e) => {
    if (e.relatedTarget === null) dropVeil.classList.add("hidden");
  });
  window.addEventListener("drop", (e) => {
    e.preventDefault();
    dropVeil.classList.add("hidden");
    if (e.dataTransfer && e.dataTransfer.files && e.dataTransfer.files.length) {
      toolsDrawer.classList.remove("hidden");
      uploadFiles(e.dataTransfer.files);
    }
  });

  function escapeHtml(s) {
    return String(s || "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  }
})();
"#;

#[cfg(test)]
mod tests {
    use super::*;
    use std::net::Ipv4Addr;

    #[test]
    fn pairing_security_gate_enforces_5min_ttl_and_per_ip_exponential_backoff_2s_to_120s() {
        let code = Arc::new(RwLock::new("482910".to_string()));
        let t0 = Instant::now();
        let gate = PairingSecurityGate::new(code.clone(), t0);

        // Verify exact backoff progression: 2s -> 4s -> 8s -> 16s -> 32s -> 64s -> 120s cap
        assert_eq!(PairingSecurityGate::backoff_secs_for_failures(0), 0);
        assert_eq!(PairingSecurityGate::backoff_secs_for_failures(1), 2);
        assert_eq!(PairingSecurityGate::backoff_secs_for_failures(2), 4);
        assert_eq!(PairingSecurityGate::backoff_secs_for_failures(3), 8);
        assert_eq!(PairingSecurityGate::backoff_secs_for_failures(4), 16);
        assert_eq!(PairingSecurityGate::backoff_secs_for_failures(5), 32);
        assert_eq!(PairingSecurityGate::backoff_secs_for_failures(6), 64);
        assert_eq!(PairingSecurityGate::backoff_secs_for_failures(7), 120);
        assert_eq!(PairingSecurityGate::backoff_secs_for_failures(25), 120);

        let attacker_ip = IpAddr::V4(Ipv4Addr::new(192, 168, 1, 88));
        let honest_ip = IpAddr::V4(Ipv4Addr::new(192, 168, 1, 12));

        // 1st wrong guess -> InvalidCode with 2s backoff
        assert_eq!(
            gate.verify_attempt(attacker_ip, "000000", t0),
            Err(PairingReject::InvalidCode { backoff_secs: 2 })
        );
        // Immediate retry 1s later -> RateLimited (even if guessing the right code!)
        assert_eq!(
            gate.verify_attempt(attacker_ip, "482910", t0 + Duration::from_secs(1)),
            Err(PairingReject::RateLimited {
                retry_after_secs: 1
            })
        );
        // Honest client on a different IP is NOT blocked by attacker's IP backoff
        assert!(gate
            .verify_attempt(honest_ip, "482910", t0 + Duration::from_secs(1))
            .is_ok());

        // 2nd wrong guess by attacker after 2s window -> 4s backoff
        assert_eq!(
            gate.verify_attempt(attacker_ip, "111111", t0 + Duration::from_secs(3)),
            Err(PairingReject::InvalidCode { backoff_secs: 4 })
        );
        // Valid redeem after 4s window clears attacker's failure counter
        assert!(gate
            .verify_attempt(attacker_ip, "482910", t0 + Duration::from_secs(8))
            .is_ok());
        assert_eq!(
            gate.verify_attempt(attacker_ip, "999999", t0 + Duration::from_secs(9)),
            Err(PairingReject::InvalidCode { backoff_secs: 2 })
        );

        // After 301 seconds (> 5-minute TTL), even the exact code is rejected as Expired!
        assert_eq!(
            gate.verify_attempt(honest_ip, "482910", t0 + Duration::from_secs(301)),
            Err(PairingReject::Expired { backoff_secs: 2 })
        );

        // Rotating / resetting TTL restores validity
        gate.reset_ttl(t0 + Duration::from_secs(310));
        assert!(gate
            .verify_attempt(honest_ip, "482910", t0 + Duration::from_secs(315))
            .is_ok());
    }

    #[test]
    fn embedded_64x64_transparent_favicon_and_html_brand_wiring() {
        assert_eq!(&FAVICON_PNG_BYTES[0..8], b"\x89PNG\r\n\x1a\n");
        assert_eq!(&FAVICON_PNG_BYTES[12..16], b"IHDR");
        let w = u32::from_be_bytes(FAVICON_PNG_BYTES[16..20].try_into().unwrap());
        let h = u32::from_be_bytes(FAVICON_PNG_BYTES[20..24].try_into().unwrap());
        let bit_depth = FAVICON_PNG_BYTES[24];
        let color_type = FAVICON_PNG_BYTES[25];
        assert_eq!((w, h), (64, 64));
        assert_eq!(bit_depth, 8);
        assert_eq!(color_type, 6); // 8-bit RGBA with alpha channel
        assert!(SELF_CONTAINED_INDEX_HTML
            .contains(r#"<link rel="icon" type="image/png" href="/favicon.png" />"#));
        assert!(SELF_CONTAINED_INDEX_HTML.contains(r#"class="brand-icon" src="/favicon.png""#));
    }
}
