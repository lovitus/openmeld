use anyhow::Result;
use axum::{
    extract::{
        ws::{Message, WebSocket, WebSocketUpgrade},
        Query, State,
    },
    http::{header, StatusCode},
    response::{IntoResponse, Response},
    routing::get,
    Router,
};
use futures_util::{SinkExt, StreamExt};
use meld_protocol::{ControlMessage, FastInputEvent};
use meld_transport::{MeldSession, SessionEvent};
use parking_lot::RwLock;
use rand::Rng;
use serde::Deserialize;
use std::collections::HashMap;
use std::net::SocketAddr;
use std::path::PathBuf;
use std::sync::Arc;
use tokio::sync::oneshot;

#[derive(Clone)]
pub struct WebDesktopState {
    pub sessions: Arc<RwLock<HashMap<String, Arc<MeldSession>>>>,
    pub pairing_code: Arc<RwLock<String>>,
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
    shutdown_tx: Option<oneshot::Sender<()>>,
}

impl RunningWebHost {
    pub fn rotate_code(&self) -> String {
        let code = generate_six_digit_code();
        *self.pairing_code.write() = code.clone();
        code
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
    let state = WebDesktopState {
        sessions,
        pairing_code: code.clone(),
        web_root,
    };

    let app = Router::new()
        .route("/", get(serve_index))
        .route("/app.js", get(serve_js))
        .route("/styles.css", get(serve_css))
        .route("/ws", get(ws_handler))
        .with_state(state);

    let listener = tokio::net::TcpListener::bind(bind_addr).await?;
    let local_addr = listener.local_addr()?;
    let (shutdown_tx, shutdown_rx) = oneshot::channel::<()>();

    tokio::spawn(async move {
        let _ = axum::serve(listener, app)
            .with_graceful_shutdown(async move {
                let _ = shutdown_rx.await;
            })
            .await;
    });

    Ok(RunningWebHost {
        listen_addr: local_addr,
        pairing_code: code,
        shutdown_tx: Some(shutdown_tx),
    })
}

async fn serve_index(State(st): State<WebDesktopState>) -> Response {
    serve_static_file(&st.web_root.join("index.html"), "text/html; charset=utf-8").await
}

async fn serve_js(State(st): State<WebDesktopState>) -> Response {
    serve_static_file(&st.web_root.join("app.js"), "application/javascript; charset=utf-8").await
}

async fn serve_css(State(st): State<WebDesktopState>) -> Response {
    serve_static_file(&st.web_root.join("styles.css"), "text/css; charset=utf-8").await
}

async fn serve_static_file(path: &PathBuf, content_type: &'static str) -> Response {
    match tokio::fs::read(path).await {
        Ok(bytes) => ([(header::CONTENT_TYPE, content_type)], bytes).into_response(),
        Err(_) => (StatusCode::NOT_FOUND, "Web asset not found").into_response(),
    }
}

async fn ws_handler(
    ws: WebSocketUpgrade,
    Query(q): Query<WsAuthQuery>,
    State(st): State<WebDesktopState>,
) -> Response {
    let expected = st.pairing_code.read().clone();
    if q.code.trim() != expected {
        return (StatusCode::UNAUTHORIZED, "Invalid OpenMeld connection code").into_response();
    }
    ws.on_upgrade(move |socket| handle_browser_ws(socket, st, q.serial))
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
        return;
    };

    let (mut ws_tx, mut ws_rx) = socket.split();
    let mut sub = sess.subscribe();

    let initial_hello_txt = sess
        .device_hello
        .read()
        .as_ref()
        .and_then(|hello| serde_json::to_string(hello).ok());
    if let Some(txt) = initial_hello_txt {
        let _ = ws_tx.send(Message::Text(txt)).await;
    }

    let forward_task = tokio::spawn(async move {
        while let Ok(ev) = sub.recv().await {
            match ev {
                SessionEvent::Control(msg) => {
                    if let Ok(txt) = serde_json::to_string(&msg) {
                        if ws_tx.send(Message::Text(txt)).await.is_err() {
                            break;
                        }
                    }
                }
                SessionEvent::VideoFrame(payload) => {
                    let mut tagged = Vec::with_capacity(1 + payload.len());
                    tagged.push(0x02);
                    tagged.extend_from_slice(&payload);
                    if ws_tx.send(Message::Binary(tagged)).await.is_err() {
                        break;
                    }
                }
                SessionEvent::AudioFrame(payload) => {
                    let mut tagged = Vec::with_capacity(1 + payload.len());
                    tagged.push(0x03);
                    tagged.extend_from_slice(&payload);
                    if ws_tx.send(Message::Binary(tagged)).await.is_err() {
                        break;
                    }
                }
                SessionEvent::WidgetFrame(payload) => {
                    let mut tagged = Vec::with_capacity(1 + payload.len());
                    tagged.push(0x07);
                    tagged.extend_from_slice(&payload);
                    if ws_tx.send(Message::Binary(tagged)).await.is_err() {
                        break;
                    }
                }
                SessionEvent::CallAudioFrame(payload) => {
                    let mut tagged = Vec::with_capacity(1 + payload.len());
                    tagged.push(0x0A);
                    tagged.extend_from_slice(&payload);
                    if ws_tx.send(Message::Binary(tagged)).await.is_err() {
                        break;
                    }
                }
                SessionEvent::CameraFrame(_) => {}
                SessionEvent::Disconnected(_) => break,
            }
        }
    });

    while let Some(Ok(msg)) = ws_rx.next().await {
        match msg {
            Message::Text(txt) => {
                if let Ok(ctrl) = serde_json::from_str::<ControlMessage>(&txt) {
                    let _ = sess.send_control(&ctrl).await;
                } else if let Ok(inp) = serde_json::from_str::<FastInputEvent>(&txt) {
                    let _ = sess.send_fast_input(inp);
                }
            }
            Message::Binary(bin) => {
                if bin.first().copied() == Some(0x0A) && bin.len() > 1 {
                    let _ = sess.send_call_audio_uplink(&bin[1..]);
                }
            }
            Message::Close(_) => break,
            _ => {}
        }
    }

    forward_task.abort();
}
