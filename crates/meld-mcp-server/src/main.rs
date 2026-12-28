use anyhow::{anyhow, Result};
use meld_transport::{AdbBridge, DaemonIpcRequest, MeldSession, DEFAULT_DAEMON_IPC_PORT};
use parking_lot::{Mutex, RwLock};
use rand::Rng;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use tokio::io::{
    AsyncBufRead, AsyncBufReadExt, AsyncReadExt, AsyncWrite, AsyncWriteExt, BufReader,
};
use tokio::net::TcpStream;
use tokio::sync::watch;

const MAX_STDIO_MESSAGE_BYTES: usize = 1_048_576; // 1 MiB
const SUPPORTED_MCP_VERSIONS: &[&str] = &[
    "2024-11-05",
    "2025-03-26",
    "2025-06-18",
    "2025-11-25",
];

const SERVER_INSTRUCTIONS: &str = "This server is Android Use, the user's connection to their Android phone through OpenMeld. Start every task on the phone's screen with phone_connect; for the phone's files, call phone_files and use your own file tools on the folders it returns. A screen is listed one element per line as `[ref] role \"label\" @x,y (state)`; a ref stays valid across screens while its element keeps its label, so act on refs and use x,y only for things without one. Every action waits for the UI to settle and returns the new screen, or only what changed, so do not call phone_observe after an action; use it to wait for loading (waitMs) or when you need a screenshot. Toasts and foreground app notifications are reported above the screen. Ask the user before payments, sending messages, deleting data, or account and security changes.";

#[derive(Default)]
struct McpClientContext {
    selected_device: Option<String>,
    task_id: String,
    task_name: Option<String>,
    user_acknowledgement_text: Option<String>,
}

struct StdioOutput {
    writer: tokio::io::Stdout,
    use_content_length: bool,
}

fn generate_uuid_v4_string() -> String {
    let mut b: [u8; 16] = rand::thread_rng().gen();
    b[6] = (b[6] & 0x0F) | 0x40;
    b[8] = (b[8] & 0x3F) | 0x80;
    format!(
        "{:02x}{:02x}{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
        b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7], b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]
    )
}

fn negotiate_protocol_version(requested: Option<&str>) -> &'static str {
    if let Some(req) = requested {
        if let Some(&matched) = SUPPORTED_MCP_VERSIONS.iter().rfind(|&&v| v <= req) {
            return matched;
        }
        return SUPPORTED_MCP_VERSIONS[0];
    }
    "2025-03-26"
}

fn canonical_request_id_key(id: &Value) -> Option<String> {
    match id {
        Value::String(_) | Value::Number(_) => serde_json::to_string(id).ok(),
        _ => None,
    }
}

async fn read_bounded_line<R: AsyncBufRead + Unpin>(
    reader: &mut R,
    max_bytes: usize,
) -> Result<Option<Vec<u8>>> {
    let mut line = Vec::new();
    loop {
        let available = reader.fill_buf().await?;
        if available.is_empty() {
            return if line.is_empty() {
                Ok(None)
            } else {
                if line.last() == Some(&b'\r') {
                    line.pop();
                }
                Ok(Some(line))
            };
        }
        if let Some(nl_pos) = available.iter().position(|&b| b == b'\n') {
            if line.len() + nl_pos > max_bytes {
                reader.consume(nl_pos + 1);
                return Err(anyhow!("JSON-RPC message exceeds maximum allowed size"));
            }
            line.extend_from_slice(&available[..nl_pos]);
            reader.consume(nl_pos + 1);
            if line.last() == Some(&b'\r') {
                line.pop();
            }
            return Ok(Some(line));
        }
        let chunk_len = available.len();
        if line.len() + chunk_len > max_bytes {
            reader.consume(chunk_len);
            return Err(anyhow!("JSON-RPC line exceeds maximum allowed size"));
        }
        line.extend_from_slice(available);
        reader.consume(chunk_len);
    }
}

fn strip_utf8_bom(bytes: &mut Vec<u8>) {
    if bytes.starts_with(&[0xEF, 0xBB, 0xBF]) {
        bytes.drain(0..3);
    }
}

/// Auto-detects BOTH `Content-Length: <N>\r\n\r\n` LSP-style framing AND newline-delimited
/// JSON-RPC (`\n`), stripping UTF-8 BOMs on initial payloads.
async fn read_mcp_payload<R: AsyncBufRead + Unpin>(
    reader: &mut R,
    first_payload: &mut bool,
    use_content_length: &mut bool,
) -> Result<Option<Vec<u8>>> {
    loop {
        let Some(mut line) = read_bounded_line(reader, MAX_STDIO_MESSAGE_BYTES).await? else {
            return Ok(None);
        };
        if *first_payload {
            strip_utf8_bom(&mut line);
            *first_payload = false;
        } else {
            strip_utf8_bom(&mut line);
        }

        if line.iter().all(|b| b.is_ascii_whitespace()) {
            continue;
        }

        if line.len() >= 15 && line[..15].eq_ignore_ascii_case(b"content-length:") {
            *use_content_length = true;
            let len_str = std::str::from_utf8(&line[15..])
                .map_err(|_| anyhow!("invalid Content-Length header encoding"))?
                .trim();
            let mut content_len: usize = len_str
                .parse()
                .map_err(|_| anyhow!("invalid Content-Length value"))?;

            // Read remaining headers until blank line (`\r\n`)
            let mut header_count = 1usize;
            loop {
                if header_count > 32 {
                    return Err(anyhow!("too many MCP stdio headers"));
                }
                let Some(hdr) = read_bounded_line(reader, 8192).await? else {
                    return Err(anyhow!("unexpected EOF inside Content-Length header block"));
                };
                if hdr.is_empty() {
                    break;
                }
                if hdr.len() >= 15 && hdr[..15].eq_ignore_ascii_case(b"content-length:") {
                    let s = std::str::from_utf8(&hdr[15..])
                        .map_err(|_| anyhow!("invalid Content-Length header"))?
                        .trim();
                    content_len = s
                        .parse()
                        .map_err(|_| anyhow!("invalid Content-Length value"))?;
                }
                header_count += 1;
            }

            if content_len == 0 || content_len > MAX_STDIO_MESSAGE_BYTES {
                return Err(anyhow!(
                    "Content-Length {content_len} outside 1..={MAX_STDIO_MESSAGE_BYTES}"
                ));
            }
            let mut payload = vec![0u8; content_len];
            reader.read_exact(&mut payload).await?;
            strip_utf8_bom(&mut payload);
            return Ok(Some(payload));
        }

        return Ok(Some(line));
    }
}

async fn write_mcp_payload<W: AsyncWrite + Unpin>(
    writer: &mut W,
    response: &Value,
    use_content_length: bool,
) -> Result<()> {
    let bytes = serde_json::to_vec(response)?;
    if use_content_length {
        let header = format!("Content-Length: {}\r\n\r\n", bytes.len());
        writer.write_all(header.as_bytes()).await?;
        writer.write_all(&bytes).await?;
    } else {
        writer.write_all(&bytes).await?;
        writer.write_all(b"\n").await?;
    }
    writer.flush().await?;
    Ok(())
}

async fn send_stdio_json(out: &Arc<tokio::sync::Mutex<StdioOutput>>, response: &Value) -> Result<()> {
    let mut guard = out.lock().await;
    let use_cl = guard.use_content_length;
    write_mcp_payload(&mut guard.writer, response, use_cl).await
}

#[tokio::main]
async fn main() -> Result<()> {
    let ipc_port: u16 = std::env::var("OPENMELD_IPC_PORT")
        .ok()
        .and_then(|s| s.parse().ok())
        .unwrap_or(DEFAULT_DAEMON_IPC_PORT);

    let mut reader = BufReader::new(tokio::io::stdin());
    let output = Arc::new(tokio::sync::Mutex::new(StdioOutput {
        writer: tokio::io::stdout(),
        use_content_length: false,
    }));

    let initialized = Arc::new(AtomicBool::new(false));
    let shutdown_requested = Arc::new(AtomicBool::new(false));
    let context = Arc::new(RwLock::new(McpClientContext {
        selected_device: None,
        task_id: generate_uuid_v4_string(),
        task_name: None,
        user_acknowledgement_text: None,
    }));
    let fallback_sessions: Arc<tokio::sync::Mutex<HashMap<String, Arc<MeldSession>>>> =
        Arc::new(tokio::sync::Mutex::new(HashMap::new()));
    let in_flight: Arc<Mutex<HashMap<String, watch::Sender<bool>>>> =
        Arc::new(Mutex::new(HashMap::new()));

    let mut first_payload = true;
    let mut local_use_content_length = false;

    while !shutdown_requested.load(Ordering::SeqCst) {
        let payload = match read_mcp_payload(
            &mut reader,
            &mut first_payload,
            &mut local_use_content_length,
        )
        .await
        {
            Ok(Some(bytes)) => {
                if local_use_content_length {
                    output.lock().await.use_content_length = true;
                }
                bytes
            }
            Ok(None) => break,
            Err(e) => {
                let err_resp = json!({
                    "jsonrpc": "2.0",
                    "id": Value::Null,
                    "error": { "code": -32700, "message": format!("Parse error: {e}") }
                });
                let _ = send_stdio_json(&output, &err_resp).await;
                continue;
            }
        };

        let req: Value = match serde_json::from_slice::<Value>(&payload) {
            Ok(v) if v.is_object() => v,
            _ => {
                let err_resp = json!({
                    "jsonrpc": "2.0",
                    "id": Value::Null,
                    "error": { "code": -32700, "message": "Parse error: invalid JSON-RPC object." }
                });
                let _ = send_stdio_json(&output, &err_resp).await;
                continue;
            }
        };

        let id = req.get("id").cloned();
        let method = req.get("method").and_then(|m| m.as_str()).unwrap_or("");
        let params = req.get("params").cloned().unwrap_or_else(|| json!({}));

        // Handle notifications/cancelled before generic notification filter
        if method == "notifications/cancelled" {
            if let Some(req_id_val) = params.get("requestId") {
                if let Some(key) = canonical_request_id_key(req_id_val) {
                    if let Some(cancel_tx) = in_flight.lock().get(&key).cloned() {
                        let _ = cancel_tx.send(true);
                    }
                }
            }
            continue;
        }

        // JSON-RPC notifications have no id (e.g. notifications/initialized)
        if id.is_none() || id == Some(Value::Null) || method.starts_with("notifications/") {
            continue;
        }

        match method {
            "initialize" => {
                initialized.store(true, Ordering::SeqCst);
                let requested_ver = params.get("protocolVersion").and_then(|v| v.as_str());
                let negotiated = negotiate_protocol_version(requested_ver);
                let resp = json!({
                    "jsonrpc": "2.0",
                    "id": id,
                    "result": {
                        "protocolVersion": negotiated,
                        "capabilities": {
                            "tools": { "listChanged": false }
                        },
                        "serverInfo": {
                            "name": "openmeld-android-use",
                            "title": "Android Use by OpenMeld",
                            "version": env!("CARGO_PKG_VERSION")
                        },
                        "instructions": SERVER_INSTRUCTIONS
                    }
                });
                send_stdio_json(&output, &resp).await?;
            }
            "ping" => {
                let resp = json!({ "jsonrpc": "2.0", "id": id, "result": {} });
                send_stdio_json(&output, &resp).await?;
            }
            "shutdown" => {
                shutdown_requested.store(true, Ordering::SeqCst);
                let resp = json!({ "jsonrpc": "2.0", "id": id, "result": {} });
                send_stdio_json(&output, &resp).await?;
            }
            "tools/list" => {
                let resp = json!({
                    "jsonrpc": "2.0",
                    "id": id,
                    "result": { "tools": mcp_tool_definitions() }
                });
                send_stdio_json(&output, &resp).await?;
            }
            "tools/call" => {
                let id_val = id.unwrap_or(Value::Null);
                let Some(key) = canonical_request_id_key(&id_val) else {
                    let resp = json!({
                        "jsonrpc": "2.0",
                        "id": id_val,
                        "error": { "code": -32600, "message": "Request id must be a string or number." }
                    });
                    send_stdio_json(&output, &resp).await?;
                    continue;
                };

                let (cancel_tx, mut cancel_rx) = watch::channel(false);
                {
                    let mut active = in_flight.lock();
                    if active.contains_key(&key) {
                        let resp = json!({
                            "jsonrpc": "2.0",
                            "id": id_val,
                            "error": { "code": -32600, "message": "Request id is already in flight." }
                        });
                        drop(active);
                        send_stdio_json(&output, &resp).await?;
                        continue;
                    }
                    active.insert(key.clone(), cancel_tx);
                }

                let tool_name = params
                    .get("name")
                    .and_then(|n| n.as_str())
                    .unwrap_or("")
                    .to_string();
                let args = params.get("arguments").cloned().unwrap_or_else(|| json!({}));
                let out_c = output.clone();
                let ctx_c = context.clone();
                let fb_c = fallback_sessions.clone();
                let inflight_c = in_flight.clone();

                tokio::spawn(async move {
                    let outcome = tokio::select! {
                        _ = async {
                            while !*cancel_rx.borrow_and_update() {
                                if cancel_rx.changed().await.is_err() {
                                    std::future::pending::<()>().await;
                                }
                            }
                        } => None,
                        res = execute_mcp_tool(&tool_name, args, ipc_port, &ctx_c, &fb_c) => Some(res),
                    };

                    inflight_c.lock().remove(&key);

                    if let Some(res) = outcome {
                        if !*cancel_rx.borrow() {
                            let response = match res {
                                Ok(content_blocks) => json!({
                                    "jsonrpc": "2.0",
                                    "id": id_val,
                                    "result": {
                                        "content": content_blocks,
                                        "isError": false
                                    }
                                }),
                                Err(e) => json!({
                                    "jsonrpc": "2.0",
                                    "id": id_val,
                                    "result": {
                                        "content": [{ "type": "text", "text": format!("Error: {e}") }],
                                        "isError": true
                                    }
                                }),
                            };
                            let _ = send_stdio_json(&out_c, &response).await;
                        }
                    }
                });
            }
            _ => {
                let resp = json!({
                    "jsonrpc": "2.0",
                    "id": id,
                    "error": { "code": -32601, "message": format!("Method not found: {method}") }
                });
                send_stdio_json(&output, &resp).await?;
            }
        }
    }

    // Cancel any remaining in-flight tool calls on EOF / shutdown
    {
        let active = in_flight.lock();
        for tx in active.values() {
            let _ = tx.send(true);
        }
    }

    Ok(())
}

#[cfg(windows)]
fn openmeld_windows_pipe_path() -> String {
    use sha2::{Digest, Sha256};
    let domain = std::env::var("USERDOMAIN").unwrap_or_default();
    let user = std::env::var("USERNAME").unwrap_or_default();
    let digest = Sha256::digest(format!("{domain}\\{user}").as_bytes());
    let hex_24: String = digest
        .iter()
        .take(12)
        .map(|b| format!("{b:02x}"))
        .collect();
    format!(r"\\.\pipe\OpenMeld.Mcp.{hex_24}")
}

#[cfg(windows)]
async fn try_call_windows_mcp_pipe(
    command: &str,
    args: &Value,
    ctx: &Arc<RwLock<McpClientContext>>,
    explicit_device: Option<&str>,
) -> Option<Result<Vec<Value>>> {
    use tokio::net::windows::named_pipe::ClientOptions;
    let pipe_path = openmeld_windows_pipe_path();
    let mut pipe = ClientOptions::new().open(&pipe_path).ok()?;

    let mut req_obj = args.as_object().cloned().unwrap_or_default();
    req_obj.remove("device");
    req_obj.remove("serial");
    req_obj.remove("task");
    req_obj.remove("confirm");

    {
        let g = ctx.read();
        req_obj.insert("taskId".into(), Value::String(g.task_id.clone()));
        if let Some(ref tn) = g.task_name {
            req_obj.insert("taskName".into(), Value::String(tn.clone()));
        }
        if let Some(ref ack) = g.user_acknowledgement_text {
            req_obj.insert(
                "userAcknowledgementText".into(),
                Value::String(ack.clone()),
            );
        }
        if let Some(dev) = explicit_device.or(g.selected_device.as_deref()) {
            req_obj.insert("deviceSerial".into(), Value::String(dev.to_string()));
        }
    }
    req_obj.insert("id".into(), Value::String(generate_uuid_v4_string()));
    req_obj.insert("protocolVersion".into(), Value::Number(2.into()));
    req_obj.insert("initialized".into(), Value::Bool(true));
    req_obj.insert("command".into(), Value::String(command.to_string()));

    let payload = serde_json::to_vec(&Value::Object(req_obj)).ok()?;
    let write_and_read = async {
        pipe.write_all(&(payload.len() as u32).to_be_bytes())
            .await?;
        pipe.write_all(&payload).await?;
        pipe.flush().await?;

        let mut len_buf = [0u8; 4];
        pipe.read_exact(&mut len_buf).await?;
        let resp_len = u32::from_be_bytes(len_buf) as usize;
        if resp_len == 0 || resp_len > 33_554_432 {
            return Err(anyhow!("invalid MCP pipe frame size"));
        }
        let mut resp_bytes = vec![0u8; resp_len];
        pipe.read_exact(&mut resp_bytes).await?;
        let resp_val: Value = serde_json::from_slice::<Value>(&resp_bytes)?;
        Ok::<Value, anyhow::Error>(resp_val)
    };

    match tokio::time::timeout(std::time::Duration::from_secs(75), write_and_read).await {
        Ok(Ok(resp_val)) => {
            if let Some(dev_ser) = resp_val
                .get("deviceSerial")
                .or_else(|| resp_val.get("device_serial"))
                .and_then(|v| v.as_str())
            {
                if !dev_ser.is_empty() {
                    ctx.write().selected_device = Some(dev_ser.to_string());
                }
            }
            let ok = resp_val.get("ok").and_then(|v| v.as_bool()).unwrap_or(false);
            let text = resp_val
                .get("text")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .to_string();
            if !ok {
                return Some(Err(anyhow!(if text.is_empty() {
                    "MCP control request failed".to_string()
                } else {
                    text
                })));
            }
            let mut blocks = vec![json!({ "type": "text", "text": text })];
            if let Some(img) = resp_val
                .get("imagePNGBase64")
                .or_else(|| resp_val.get("image_png_base64"))
                .and_then(|v| v.as_str())
            {
                if !img.is_empty() {
                    blocks.push(json!({
                        "type": "image",
                        "data": img,
                        "mimeType": "image/png"
                    }));
                }
            }
            Some(Ok(blocks))
        }
        _ => None,
    }
}

async fn call_daemon_ipc(port: u16, req: &DaemonIpcRequest) -> Result<Value> {
    let mut stream = tokio::time::timeout(
        std::time::Duration::from_millis(800),
        TcpStream::connect(("127.0.0.1", port)),
    )
    .await??;
    let _ = stream.set_nodelay(true);
    let payload = serde_json::to_vec(req)?;
    stream
        .write_all(&(payload.len() as u32).to_be_bytes())
        .await?;
    stream.write_all(&payload).await?;
    let mut len_buf = [0u8; 4];
    stream.read_exact(&mut len_buf).await?;
    let len = u32::from_be_bytes(len_buf) as usize;
    if len > 33_554_432 {
        return Err(anyhow!("IPC response exceeds 32 MiB"));
    }
    let mut resp = vec![0u8; len];
    stream.read_exact(&mut resp).await?;
    Ok(serde_json::from_slice::<Value>(&resp)?)
}

async fn ensure_headless_session(
    serial_opt: Option<String>,
    fallback_sessions: &Arc<tokio::sync::Mutex<HashMap<String, Arc<MeldSession>>>>,
) -> Result<Arc<MeldSession>> {
    {
        let map = fallback_sessions.lock().await;
        if let Some(ref s) = serial_opt {
            if let Some(existing) = map.get(s) {
                if existing.is_connected() {
                    return Ok(existing.clone());
                }
            }
        } else if let Some(existing) = map.values().find(|x| x.is_connected()) {
            return Ok(existing.clone());
        }
    }

    let adb = AdbBridge::discover(None);
    let devices = adb.list_devices().await?;
    let target = if let Some(s) = serial_opt {
        devices
            .into_iter()
            .find(|d| d.serial == s && d.state == "device")
            .ok_or_else(|| anyhow!("specified Android device '{s}' is not online"))?
    } else {
        devices
            .into_iter()
            .find(|d| d.state == "device")
            .ok_or_else(|| anyhow!("no online Android device found via ADB"))?
    };

    let exe_dir = std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(PathBuf::from))
        .unwrap_or_else(|| PathBuf::from("."));
    let dex = exe_dir.join("Payload").join("openmeld-server.dex");
    let apk = exe_dir.join("Payload").join("openmeld-helper.apk");
    let port = adb
        .bootstrap_device_server(&target.serial, &dex, Some(&apk), 27185)
        .await?;
    let sess = MeldSession::connect_tcp(
        target.serial.clone(),
        &format!("127.0.0.1:{port}"),
        "mcp-headless",
    )
    .await?;
    fallback_sessions
        .lock()
        .await
        .insert(target.serial, sess.clone());
    Ok(sess)
}

fn format_observation_blocks(obs: &Value, prefix: Option<&str>) -> Vec<Value> {
    let body_text = if let Some(formatted) = obs.get("formatted_text").and_then(|v| v.as_str()) {
        formatted.to_string()
    } else {
        // Fallback synthesis using `[ref] role "label" @cx,cy (state)` presentation
        let mut lines = Vec::new();
        let pkg = obs
            .get("foreground_package")
            .and_then(|v| v.as_str())
            .filter(|s| !s.is_empty())
            .unwrap_or("unknown");
        let w = obs.get("display_width").and_then(|v| v.as_i64()).unwrap_or(0);
        let h = obs
            .get("display_height")
            .and_then(|v| v.as_i64())
            .unwrap_or(0);

        if let Some(toasts) = obs.get("flashed_toasts").and_then(|v| v.as_array()) {
            for t in toasts.iter().filter_map(|x| x.as_str()) {
                if !t.trim().is_empty() {
                    lines.push(format!("Toast · {pkg}: {:?}", t.trim()));
                }
            }
        }
        if let Some(notifs) = obs.get("app_notifications").and_then(|v| v.as_array()) {
            for n in notifs.iter().filter_map(|x| x.as_str()) {
                if !n.trim().is_empty() {
                    lines.push(format!("Notification posted · {pkg}: {:?}", n.trim()));
                }
            }
        }

        lines.push(format!("app {pkg} · {w}x{h}"));
        if let Some(elems) = obs.get("elements").and_then(|v| v.as_array()) {
            for (pos, el) in elems.iter().take(200).enumerate() {
                let ref_num = pos + 1;
                let cls = el
                    .get("class_name")
                    .and_then(|v| v.as_str())
                    .unwrap_or("");
                let editable = el
                    .get("editable")
                    .and_then(|v| v.as_bool())
                    .unwrap_or(false)
                    || cls.to_ascii_lowercase().contains("edittext");
                let clickable = el
                    .get("clickable")
                    .and_then(|v| v.as_bool())
                    .unwrap_or(false);
                let scrollable = el
                    .get("scrollable")
                    .and_then(|v| v.as_bool())
                    .unwrap_or(false);
                let role = if editable {
                    "input"
                } else if scrollable {
                    "scroll"
                } else if cls.contains("Switch") {
                    "switch"
                } else if cls.contains("CheckBox") {
                    "checkbox"
                } else if clickable {
                    "button"
                } else {
                    "text"
                };

                let txt = el.get("text").and_then(|v| v.as_str()).unwrap_or("");
                let desc = el.get("content_desc").and_then(|v| v.as_str()).unwrap_or("");
                let label_part = if !txt.is_empty() {
                    format!("{txt:?}")
                } else if !desc.is_empty() {
                    if editable {
                        format!("hint {desc:?}")
                    } else {
                        format!("{desc:?}")
                    }
                } else if editable {
                    "empty".to_string()
                } else {
                    String::new()
                };

                let b = el.get("bounds").and_then(|v| v.as_array());
                let (cx, cy) = if let Some(arr) = b {
                    let l = arr.first().and_then(|x| x.as_i64()).unwrap_or(0);
                    let t = arr.get(1).and_then(|x| x.as_i64()).unwrap_or(0);
                    let r = arr.get(2).and_then(|x| x.as_i64()).unwrap_or(0);
                    let bt = arr.get(3).and_then(|x| x.as_i64()).unwrap_or(0);
                    ((l + r) / 2, (t + bt) / 2)
                } else {
                    (0, 0)
                };

                if label_part.is_empty() {
                    lines.push(format!("[{ref_num}] {role} @{cx},{cy}"));
                } else {
                    lines.push(format!("[{ref_num}] {role} {label_part} @{cx},{cy}"));
                }
            }
        }
        lines.join("\n")
    };

    let full_text = match prefix {
        Some(p) if !p.is_empty() => format!("{p}\n{body_text}"),
        _ => body_text,
    };

    let mut blocks = vec![json!({ "type": "text", "text": full_text })];
    if let Some(b64) = obs.get("screenshot_png_b64").and_then(|v| v.as_str()) {
        if !b64.is_empty() {
            blocks.push(json!({
                "type": "image",
                "data": b64,
                "mimeType": "image/png"
            }));
        }
    }
    blocks
}

async fn dispatch_or_fallback(
    ipc_port: u16,
    req: DaemonIpcRequest,
    fallback_sessions: &Arc<tokio::sync::Mutex<HashMap<String, Arc<MeldSession>>>>,
) -> Result<Value> {
    if let Ok(val) = call_daemon_ipc(ipc_port, &req).await {
        if val.get("ok").and_then(|b| b.as_bool()).unwrap_or(false) {
            return Ok(val);
        }
        // If daemon is online and returned a specific action validation error (other than no active session), propagate it
        if let Some(err_str) = val.get("error").and_then(|e| e.as_str()) {
            if err_str != "no active Android session" {
                return Err(anyhow!("{err_str}"));
            }
        }
    }

    // Headless fallback directly via ADB session
    match req {
        DaemonIpcRequest::ListSessions => {
            let adb = AdbBridge::discover(None);
            let devs = adb.list_devices().await?;
            Ok(json!({ "ok": true, "devices": devs }))
        }
        DaemonIpcRequest::GetMountedFilesPath { serial } => {
            let sess = ensure_headless_session(serial, fallback_sessions).await?;
            let default_dir = dirs_mount_path(&sess.serial);
            Ok(json!({
                "ok": true,
                "serial": sess.serial,
                "mounted_path": default_dir,
            }))
        }
        other => {
            let serial_opt = match &other {
                DaemonIpcRequest::Observe { serial, .. }
                | DaemonIpcRequest::Tap { serial, .. }
                | DaemonIpcRequest::Swipe { serial, .. }
                | DaemonIpcRequest::TypeText { serial, .. }
                | DaemonIpcRequest::PressKey { serial, .. }
                | DaemonIpcRequest::LaunchApp { serial, .. }
                | DaemonIpcRequest::ListApps { serial, .. } => serial.clone(),
                _ => None,
            };
            let sess = ensure_headless_session(serial_opt, fallback_sessions).await?;
            let val = meld_transport::execute_ipc_on_single_session(sess, other).await;
            if val.get("ok").and_then(|b| b.as_bool()).unwrap_or(false) {
                Ok(val)
            } else {
                let err_msg = val
                    .get("error")
                    .and_then(|e| e.as_str())
                    .unwrap_or("headless session action failed");
                Err(anyhow!("{err_msg}"))
            }
        }
    }
}

fn dirs_mount_path(serial: &str) -> PathBuf {
    let home = std::env::var("USERPROFILE")
        .or_else(|_| std::env::var("HOME"))
        .map(PathBuf::from)
        .unwrap_or_else(|_| std::env::temp_dir());
    home.join("OpenMeld").join(serial)
}

async fn execute_mcp_tool(
    name: &str,
    args: Value,
    ipc_port: u16,
    ctx: &Arc<RwLock<McpClientContext>>,
    fallback_sessions: &Arc<tokio::sync::Mutex<HashMap<String, Arc<MeldSession>>>>,
) -> Result<Vec<Value>> {
    let explicit_device = args
        .get("device")
        .or_else(|| args.get("serial"))
        .and_then(|v| v.as_str())
        .filter(|s| !s.trim().is_empty())
        .map(|s| s.trim().to_string());

    if name == "phone_connect" {
        let mut g = ctx.write();
        if let Some(task) = args.get("task").and_then(|v| v.as_str()) {
            if g.task_name.as_deref() != Some(task) {
                g.task_name = Some(task.to_string());
                g.task_id = generate_uuid_v4_string();
            }
        }
        if let Some(confirm) = args.get("confirm").and_then(|v| v.as_str()) {
            g.user_acknowledgement_text = Some(confirm.to_string());
        }
        if let Some(ref dev) = explicit_device {
            g.selected_device = Some(dev.clone());
        }
    }

    #[cfg(windows)]
    if let Some(cmd_suffix) = name.strip_prefix("phone_") {
        if let Some(pipe_result) =
            try_call_windows_mcp_pipe(cmd_suffix, &args, ctx, explicit_device.as_deref()).await
        {
            return pipe_result;
        }
    }

    let serial = explicit_device
        .clone()
        .or_else(|| ctx.read().selected_device.clone());

    match name {
        "phone_connect" => {
            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::Observe {
                    serial: explicit_device.clone(),
                    wait_ms: None,
                    include_screenshot: false,
                },
                fallback_sessions,
            )
            .await?;

            let resolved_serial = obs
                .get("serial")
                .and_then(|v| v.as_str())
                .unwrap_or("default")
                .to_string();
            ctx.write().selected_device = Some(resolved_serial.clone());

            let w = obs.get("display_width").and_then(|v| v.as_i64()).unwrap_or(0);
            let h = obs
                .get("display_height")
                .and_then(|v| v.as_i64())
                .unwrap_or(0);
            let header = format!(
                "Connected to Android phone (device={resolved_serial}). Coordinates are pixels of the {w}x{h} frame."
            );
            Ok(format_observation_blocks(&obs, Some(&header)))
        }
        "phone_observe" => {
            let wait_ms = args
                .get("waitMs")
                .or_else(|| args.get("wait_ms"))
                .and_then(|v| v.as_u64())
                .map(|ms| ms.min(30_000));
            let include_screenshot = args
                .get("screenshot")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::Observe {
                    serial,
                    wait_ms,
                    include_screenshot,
                },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs, None))
        }
        "phone_tap" => {
            let element_ref = args
                .get("ref")
                .and_then(|v| v.as_u64())
                .map(|r| r as u32);
            let x = args.get("x").and_then(|v| v.as_f64()).map(|n| n as f32);
            let y = args.get("y").and_then(|v| v.as_f64()).map(|n| n as f32);
            let long_press = args
                .get("longPress")
                .or_else(|| args.get("long_press"))
                .and_then(|v| v.as_bool())
                .unwrap_or(false);

            if element_ref.is_none() && (x.is_none() || y.is_none()) {
                return Err(anyhow!("phone_tap needs ref, or both x and y."));
            }

            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::Tap {
                    serial,
                    element_ref,
                    x,
                    y,
                    long_press,
                },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs, None))
        }
        "phone_swipe" => {
            let direction = args
                .get("direction")
                .and_then(|v| v.as_str())
                .map(String::from);
            let element_ref = args
                .get("ref")
                .and_then(|v| v.as_u64())
                .map(|r| r as u32);
            let x1 = args
                .get("startX")
                .or_else(|| args.get("x1"))
                .and_then(|v| v.as_f64())
                .map(|n| n as f32);
            let y1 = args
                .get("startY")
                .or_else(|| args.get("y1"))
                .and_then(|v| v.as_f64())
                .map(|n| n as f32);
            let x2 = args
                .get("endX")
                .or_else(|| args.get("x2"))
                .and_then(|v| v.as_f64())
                .map(|n| n as f32);
            let y2 = args
                .get("endY")
                .or_else(|| args.get("y2"))
                .and_then(|v| v.as_f64())
                .map(|n| n as f32);
            let duration_ms = args
                .get("durationMs")
                .or_else(|| args.get("duration_ms"))
                .and_then(|v| v.as_u64())
                .unwrap_or(300)
                .clamp(80, 1200);

            if direction.is_none() && (x1.is_none() || y1.is_none() || x2.is_none() || y2.is_none())
            {
                return Err(anyhow!(
                    "phone_swipe needs direction (up|down|left|right), or startX, startY, endX and endY."
                ));
            }

            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::Swipe {
                    serial,
                    direction,
                    element_ref,
                    x1,
                    y1,
                    x2,
                    y2,
                    duration_ms,
                },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs, None))
        }
        "phone_type" => {
            let text = args
                .get("text")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .ok_or_else(|| anyhow!("phone_type requires non-empty 'text'"))?
                .to_string();
            let element_ref = args
                .get("ref")
                .and_then(|v| v.as_u64())
                .map(|r| r as u32);
            let append = args
                .get("append")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            let submit = args
                .get("submit")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);

            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::TypeText {
                    serial,
                    text,
                    element_ref,
                    append,
                    submit,
                },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs, None))
        }
        "phone_key" => {
            let key = args.get("key").and_then(|v| {
                v.as_str()
                    .map(String::from)
                    .or_else(|| v.as_i64().map(|n| n.to_string()))
            });
            let keycode = args.get("keycode").and_then(|v| v.as_i64()).map(|n| n as i32);
            if key.is_none() && keycode.is_none() {
                return Err(anyhow!("phone_key requires 'key' (e.g. \"back\", \"home\", \"enter\") or integer 'keycode'."));
            }

            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::PressKey {
                    serial,
                    key,
                    keycode,
                },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs, None))
        }
        "phone_launch" => {
            let app = args
                .get("app")
                .or_else(|| args.get("package"))
                .and_then(|v| v.as_str())
                .filter(|s| !s.trim().is_empty())
                .ok_or_else(|| anyhow!("phone_launch requires 'app' (display name or package name)"))?
                .to_string();
            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::LaunchApp { serial, app },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs, None))
        }
        "phone_apps" => {
            let query = args
                .get("query")
                .and_then(|v| v.as_str())
                .map(String::from);
            let res = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::ListApps { serial, query },
                fallback_sessions,
            )
            .await?;
            let txt = if let Some(formatted) = res.get("formatted_text").and_then(|v| v.as_str()) {
                formatted.to_string()
            } else {
                serde_json::to_string_pretty(&res)?
            };
            Ok(vec![json!({
                "type": "text",
                "text": txt
            })])
        }
        "phone_files" => {
            let res = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::GetMountedFilesPath {
                    serial: explicit_device.or(serial),
                },
                fallback_sessions,
            )
            .await?;
            let dev_ser = res
                .get("serial")
                .and_then(|v| v.as_str())
                .unwrap_or("default");
            let mount_str = res
                .get("mounted_path")
                .and_then(|v| v.as_str())
                .map(String::from)
                .unwrap_or_else(|| dirs_mount_path(dev_ser).display().to_string());
            let msg = format!(
                "Phone storage folders on this PC (device={dev_ser}):\n- {mount_str}\n\nReading a file downloads it from the phone; writing or saving a file uploads it to the phone. Deleting removes the file directly from the phone with no Recycle Bin."
            );
            Ok(vec![json!({
                "type": "text",
                "text": msg
            })])
        }
        other => Err(anyhow!("unknown tool: {other}")),
    }
}

fn mcp_tool_definitions() -> Value {
    json!([
        {
            "name": "phone_connect",
            "description": "Connect to the user's Android phone and return its current screen. Call first; call again to switch phones, start a new task, or pass on the user's confirmation.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "device": { "type": "string", "maxLength": 512, "description": "Device serial; needed only when several phones are connected." },
                    "task": { "type": "string", "maxLength": 160, "description": "Short name of the user's task, shown to the user in OpenMeld." },
                    "confirm": { "type": "string", "maxLength": 512, "description": "The user's exact words, only after OpenMeld asked for their explicit confirmation." }
                }
            }
        },
        {
            "name": "phone_observe",
            "description": "Return the current screen as `[ref] role \"label\" @cx,cy (state)` lines plus flashed toasts and notifications. waitMs first waits up to that long for the next UI change; screenshot adds a PNG image.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "waitMs": { "type": "integer", "minimum": 0, "maximum": 30000 },
                    "screenshot": { "type": "boolean" },
                    "device": { "type": "string", "maxLength": 512 }
                }
            }
        },
        {
            "name": "phone_tap",
            "description": "Tap an element by ref, or a point by x,y. Set longPress=true for a 650ms long press. Returns the resulting screen.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "ref": { "type": "integer", "minimum": 1, "description": "Element ref from the latest screen listing." },
                    "x": { "type": "number", "minimum": 0 },
                    "y": { "type": "number", "minimum": 0 },
                    "longPress": { "type": "boolean" },
                    "device": { "type": "string", "maxLength": 512 }
                }
            }
        },
        {
            "name": "phone_swipe",
            "description": "Scroll toward direction (down reveals content below) inside ref or the main scrollable area, or swipe from startX,startY to endX,endY. Returns the resulting screen.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "direction": { "type": "string", "enum": ["up", "down", "left", "right"] },
                    "ref": { "type": "integer", "minimum": 1, "description": "Element ref from the latest screen listing." },
                    "startX": { "type": "number", "minimum": 0 },
                    "startY": { "type": "number", "minimum": 0 },
                    "endX": { "type": "number", "minimum": 0 },
                    "endY": { "type": "number", "minimum": 0 },
                    "durationMs": { "type": "integer", "minimum": 80, "maximum": 1200 },
                    "device": { "type": "string", "maxLength": 512 }
                }
            }
        },
        {
            "name": "phone_type",
            "description": "Type into the input ref, or the focused input. Replaces its text unless append is true; submit presses Enter afterwards. Returns the resulting screen.",
            "inputSchema": {
                "type": "object",
                "required": ["text"],
                "properties": {
                    "text": { "type": "string", "minLength": 1, "maxLength": 16384 },
                    "ref": { "type": "integer", "minimum": 1, "description": "Element ref from the latest screen listing." },
                    "append": { "type": "boolean" },
                    "submit": { "type": "boolean" },
                    "device": { "type": "string", "maxLength": 512 }
                }
            }
        },
        {
            "name": "phone_key",
            "description": "Press a named Android key (e.g. back, home, recents, enter, tab, delete, forward_delete, escape, dpad_*, page_*) or integer keycode. Returns the resulting screen.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "key": {
                        "type": "string",
                        "enum": [
                            "back",
                            "home",
                            "recents",
                            "enter",
                            "tab",
                            "delete",
                            "forward_delete",
                            "escape",
                            "dpad_up",
                            "dpad_down",
                            "dpad_left",
                            "dpad_right",
                            "dpad_center",
                            "page_up",
                            "page_down"
                        ]
                    },
                    "keycode": { "type": "integer", "description": "Optional integer Android KeyEvent keycode." },
                    "device": { "type": "string", "maxLength": 512 }
                }
            }
        },
        {
            "name": "phone_launch",
            "description": "Open an app by display name or package name. Returns the resulting screen.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "app": { "type": "string", "minLength": 1, "maxLength": 512, "description": "App display name or package name." },
                    "package": { "type": "string", "maxLength": 512, "description": "Optional package name alias." },
                    "device": { "type": "string", "maxLength": 512 }
                }
            }
        },
        {
            "name": "phone_apps",
            "description": "List launchable apps as `Name — package`, optionally filtered by query.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "query": { "type": "string", "maxLength": 512 },
                    "device": { "type": "string", "maxLength": 512 }
                }
            }
        },
        {
            "name": "phone_files",
            "description": "Return the folders on this PC that hold the phone's storage. Reading a file downloads it from the phone; writing one uploads it; deleting removes it from the phone with no Recycle Bin.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "device": { "type": "string", "maxLength": 512, "description": "Device serial; needed only when several phones are connected." }
                }
            }
        }
    ])
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    #[tokio::test]
    async fn stdio_auto_detects_bom_content_length_and_newline_jsonrpc() {
        let m1 = r#"{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}"#;
        let m2 = r#"{"jsonrpc":"2.0","id":2,"method":"ping"}"#;
        let mut wire = vec![0xEF, 0xBB, 0xBF];
        wire.extend_from_slice(
            format!(
                "Content-Length: {}\r\nContent-Type: application/vscode-jsonrpc; charset=utf-8\r\n\r\n{}",
                m1.len(),
                m1
            )
            .as_bytes(),
        );
        wire.extend_from_slice(format!("Content-Length: {}\r\n\r\n{}", m2.len(), m2).as_bytes());

        let mut reader = BufReader::new(Cursor::new(wire));
        let mut first = true;
        let mut use_cl = false;

        let p1 = read_mcp_payload(&mut reader, &mut first, &mut use_cl)
            .await
            .unwrap()
            .unwrap();
        assert!(use_cl);
        assert_eq!(std::str::from_utf8(&p1).unwrap(), m1);

        let p2 = read_mcp_payload(&mut reader, &mut first, &mut use_cl)
            .await
            .unwrap()
            .unwrap();
        assert_eq!(std::str::from_utf8(&p2).unwrap(), m2);
        assert!(read_mcp_payload(&mut reader, &mut first, &mut use_cl)
            .await
            .unwrap()
            .is_none());

        // Newline-delimited with BOM
        let mut nl_wire = vec![0xEF, 0xBB, 0xBF];
        nl_wire.extend_from_slice(format!("{m1}\n{m2}\r\n").as_bytes());
        let mut nl_reader = BufReader::new(Cursor::new(nl_wire));
        let mut nl_first = true;
        let mut nl_cl = false;
        let np1 = read_mcp_payload(&mut nl_reader, &mut nl_first, &mut nl_cl)
            .await
            .unwrap()
            .unwrap();
        assert!(!nl_cl);
        assert_eq!(std::str::from_utf8(&np1).unwrap(), m1);
        let np2 = read_mcp_payload(&mut nl_reader, &mut nl_first, &mut nl_cl)
            .await
            .unwrap()
            .unwrap();
        assert_eq!(std::str::from_utf8(&np2).unwrap(), m2);
    }

    #[test]
    fn mcp_version_negotiation_supports_2024_and_2025_revisions() {
        assert_eq!(negotiate_protocol_version(Some("2024-11-05")), "2024-11-05");
        assert_eq!(negotiate_protocol_version(Some("2025-03-26")), "2025-03-26");
        assert_eq!(negotiate_protocol_version(Some("2025-06-18")), "2025-06-18");
        assert_eq!(negotiate_protocol_version(None), "2025-03-26");
    }
}
