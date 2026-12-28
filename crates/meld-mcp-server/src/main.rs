use anyhow::{anyhow, Result};
use meld_transport::{AdbBridge, DaemonIpcRequest, MeldSession, DEFAULT_DAEMON_IPC_PORT};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::Arc;
use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader};
use tokio::net::TcpStream;

#[tokio::main]
async fn main() -> Result<()> {
    let ipc_port: u16 = std::env::var("OPENMELD_IPC_PORT")
        .ok()
        .and_then(|s| s.parse().ok())
        .unwrap_or(DEFAULT_DAEMON_IPC_PORT);

    let stdin = tokio::io::stdin();
    let mut stdout = tokio::io::stdout();
    let mut lines = BufReader::new(stdin).lines();
    let mut fallback_sessions: HashMap<String, Arc<MeldSession>> = HashMap::new();

    while let Ok(Some(line)) = lines.next_line().await {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        let Ok(req) = serde_json::from_str::<Value>(trimmed) else {
            continue;
        };
        let id = req.get("id").cloned();
        let method = req.get("method").and_then(|m| m.as_str()).unwrap_or("");
        let params = req.get("params").cloned().unwrap_or_else(|| json!({}));

        // JSON-RPC notifications have no id
        if id.is_none() {
            continue;
        }

        let response = match method {
            "initialize" => json!({
                "jsonrpc": "2.0",
                "id": id,
                "result": {
                    "protocolVersion": "2024-11-05",
                    "capabilities": { "tools": {} },
                    "serverInfo": {
                        "name": "openmeld-android-use",
                        "version": env!("CARGO_PKG_VERSION")
                    }
                }
            }),
            "ping" => json!({ "jsonrpc": "2.0", "id": id, "result": {} }),
            "tools/list" => json!({
                "jsonrpc": "2.0",
                "id": id,
                "result": { "tools": mcp_tool_definitions() }
            }),
            "tools/call" => {
                let tool_name = params.get("name").and_then(|n| n.as_str()).unwrap_or("");
                let args = params.get("arguments").cloned().unwrap_or_else(|| json!({}));
                match execute_mcp_tool(tool_name, args, ipc_port, &mut fallback_sessions).await {
                    Ok(content_blocks) => json!({
                        "jsonrpc": "2.0",
                        "id": id,
                        "result": {
                            "content": content_blocks,
                            "isError": false
                        }
                    }),
                    Err(e) => json!({
                        "jsonrpc": "2.0",
                        "id": id,
                        "result": {
                            "content": [{ "type": "text", "text": format!("Error: {e}") }],
                            "isError": true
                        }
                    }),
                }
            }
            _ => json!({
                "jsonrpc": "2.0",
                "id": id,
                "error": { "code": -32601, "message": format!("Method not found: {method}") }
            }),
        };

        let mut out = serde_json::to_vec(&response)?;
        out.push(b'\n');
        stdout.write_all(&out).await?;
        stdout.flush().await?;
    }

    Ok(())
}

async fn call_daemon_ipc(port: u16, req: &DaemonIpcRequest) -> Result<Value> {
    let mut stream = TcpStream::connect(("127.0.0.1", port)).await?;
    let payload = serde_json::to_vec(req)?;
    stream
        .write_all(&(payload.len() as u32).to_be_bytes())
        .await?;
    stream.write_all(&payload).await?;
    let mut len_buf = [0u8; 4];
    stream.read_exact(&mut len_buf).await?;
    let len = u32::from_be_bytes(len_buf) as usize;
    let mut resp = vec![0u8; len];
    stream.read_exact(&mut resp).await?;
    Ok(serde_json::from_slice(&resp)?)
}

async fn ensure_headless_session(
    serial_opt: Option<String>,
    fallback_sessions: &mut HashMap<String, Arc<MeldSession>>,
) -> Result<Arc<MeldSession>> {
    if let Some(ref s) = serial_opt {
        if let Some(existing) = fallback_sessions.get(s) {
            if existing.is_connected() {
                return Ok(existing.clone());
            }
        }
    } else if let Some(existing) = fallback_sessions.values().find(|x| x.is_connected()) {
        return Ok(existing.clone());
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
    fallback_sessions.insert(target.serial, sess.clone());
    Ok(sess)
}

fn format_observation_blocks(obs: &Value) -> Vec<Value> {
    let mut lines = Vec::new();
    let serial = obs.get("serial").and_then(|v| v.as_str()).unwrap_or("default");
    let w = obs.get("display_width").and_then(|v| v.as_i64()).unwrap_or(0);
    let h = obs.get("display_height").and_then(|v| v.as_i64()).unwrap_or(0);
    let pkg = obs
        .get("foreground_package")
        .and_then(|v| v.as_str())
        .unwrap_or("unknown");
    lines.push(format!("Device: {serial} | Screen: {w}x{h} | App: {pkg}"));

    if let Some(toasts) = obs.get("flashed_toasts").and_then(|v| v.as_array()) {
        if !toasts.is_empty() {
            let t_list: Vec<&str> = toasts.iter().filter_map(|x| x.as_str()).collect();
            lines.push(format!("Flashed Toasts: {}", t_list.join(" | ")));
        }
    }
    if let Some(notifs) = obs.get("app_notifications").and_then(|v| v.as_array()) {
        if !notifs.is_empty() {
            let n_list: Vec<&str> = notifs.iter().filter_map(|x| x.as_str()).collect();
            lines.push(format!("App Notifications: {}", n_list.join(" | ")));
        }
    }

    lines.push("Elements:".to_string());
    if let Some(elems) = obs.get("elements").and_then(|v| v.as_array()) {
        for el in elems {
            let idx = el.get("index").and_then(|v| v.as_u64()).unwrap_or(0);
            let cls = el
                .get("class_name")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .rsplit('.')
                .next()
                .unwrap_or("");
            let txt = el.get("text").and_then(|v| v.as_str()).unwrap_or("");
            let desc = el.get("content_desc").and_then(|v| v.as_str()).unwrap_or("");
            let bounds = el.get("bounds").cloned().unwrap_or_else(|| json!([0, 0, 0, 0]));
            let mut flags = Vec::new();
            if el.get("clickable").and_then(|v| v.as_bool()).unwrap_or(false) {
                flags.push("click");
            }
            if el.get("editable").and_then(|v| v.as_bool()).unwrap_or(false) {
                flags.push("edit");
            }
            if el.get("scrollable").and_then(|v| v.as_bool()).unwrap_or(false) {
                flags.push("scroll");
            }
            lines.push(format!(
                "  [{idx}] {cls} text={txt:?} desc={desc:?} bounds={bounds} ({})",
                flags.join(",")
            ));
        }
    }

    let mut blocks = vec![json!({ "type": "text", "text": lines.join("\n") })];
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
    fallback_sessions: &mut HashMap<String, Arc<MeldSession>>,
) -> Result<Value> {
    if let Ok(val) = call_daemon_ipc(ipc_port, &req).await {
        if val.get("ok").and_then(|b| b.as_bool()).unwrap_or(false) {
            return Ok(val);
        }
    }
    // Headless fallback directly via ADB session
    match req {
        DaemonIpcRequest::ListSessions => {
            let adb = AdbBridge::discover(None);
            let devs = adb.list_devices().await?;
            Ok(json!({ "ok": true, "devices": devs }))
        }
        DaemonIpcRequest::Observe { serial, include_screenshot } => {
            let sess = ensure_headless_session(serial, fallback_sessions).await?;
            let (w, h, pkg, elems, toasts, notifs, shot) = sess.mcp_observe(include_screenshot).await?;
            Ok(json!({
                "ok": true,
                "serial": sess.serial,
                "display_width": w,
                "display_height": h,
                "foreground_package": pkg,
                "elements": elems,
                "flashed_toasts": toasts,
                "app_notifications": notifs,
                "screenshot_png_b64": shot,
            }))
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
                DaemonIpcRequest::Tap { serial, .. }
                | DaemonIpcRequest::Swipe { serial, .. }
                | DaemonIpcRequest::TypeText { serial, .. }
                | DaemonIpcRequest::PressKey { serial, .. }
                | DaemonIpcRequest::LaunchApp { serial, .. }
                | DaemonIpcRequest::ListApps { serial } => serial.clone(),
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
    fallback_sessions: &mut HashMap<String, Arc<MeldSession>>,
) -> Result<Vec<Value>> {
    let serial = args.get("serial").and_then(|v| v.as_str()).map(String::from);

    match name {
        "phone_connect" => {
            let sessions = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::ListSessions,
                fallback_sessions,
            )
            .await?;
            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::Observe {
                    serial,
                    include_screenshot: false,
                },
                fallback_sessions,
            )
            .await;
            let mut blocks = vec![json!({
                "type": "text",
                "text": format!("Connected devices:\n{}", serde_json::to_string_pretty(&sessions)?)
            })];
            if let Ok(o) = obs {
                blocks.extend(format_observation_blocks(&o));
            }
            Ok(blocks)
        }
        "phone_observe" => {
            let include_screenshot = args
                .get("screenshot")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::Observe {
                    serial,
                    include_screenshot,
                },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs))
        }
        "phone_tap" => {
            let x = args.get("x").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32;
            let y = args.get("y").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32;
            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::Tap { serial, x, y },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs))
        }
        "phone_swipe" => {
            let x1 = args.get("x1").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32;
            let y1 = args.get("y1").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32;
            let x2 = args.get("x2").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32;
            let y2 = args.get("y2").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32;
            let duration_ms = args.get("duration_ms").and_then(|v| v.as_u64()).unwrap_or(300);
            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::Swipe {
                    serial,
                    x1,
                    y1,
                    x2,
                    y2,
                    duration_ms,
                },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs))
        }
        "phone_type" => {
            let text = args
                .get("text")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .to_string();
            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::TypeText { serial, text },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs))
        }
        "phone_key" => {
            let keycode = args.get("keycode").and_then(|v| v.as_i64()).unwrap_or(4) as i32;
            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::PressKey { serial, keycode },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs))
        }
        "phone_launch" => {
            let package_name = args
                .get("package")
                .and_then(|v| v.as_str())
                .ok_or_else(|| anyhow!("missing 'package' argument"))?
                .to_string();
            let obs = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::LaunchApp {
                    serial,
                    package_name,
                },
                fallback_sessions,
            )
            .await?;
            Ok(format_observation_blocks(&obs))
        }
        "phone_apps" => {
            let res = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::ListApps { serial },
                fallback_sessions,
            )
            .await?;
            Ok(vec![json!({
                "type": "text",
                "text": serde_json::to_string_pretty(&res)?
            })])
        }
        "phone_files" => {
            let res = dispatch_or_fallback(
                ipc_port,
                DaemonIpcRequest::GetMountedFilesPath { serial },
                fallback_sessions,
            )
            .await?;
            Ok(vec![json!({
                "type": "text",
                "text": format!(
                    "Android storage mounted in desktop file manager:\n{}",
                    serde_json::to_string_pretty(&res)?
                )
            })])
        }
        other => Err(anyhow!("unknown tool: {other}")),
    }
}

fn mcp_tool_definitions() -> Value {
    json!([
        {
            "name": "phone_connect",
            "description": "Connect to a paired Android phone/tablet (or list connected devices) and return its current screen observation.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "serial": { "type": "string", "description": "Optional ADB serial when multiple phones are connected." }
                }
            }
        },
        {
            "name": "phone_observe",
            "description": "Observe the phone's current screen as a compact list of interactive UI elements, flashed toasts, and foreground app notifications, with an optional PNG screenshot.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "serial": { "type": "string" },
                    "screenshot": { "type": "boolean", "description": "Set true when web canvas/image pixels are needed beyond UI elements." }
                }
            }
        },
        {
            "name": "phone_tap",
            "description": "Tap screen coordinates (x, y) on Phone Screen and return the resulting screen.",
            "inputSchema": {
                "type": "object",
                "required": ["x", "y"],
                "properties": {
                    "serial": { "type": "string" },
                    "x": { "type": "number" },
                    "y": { "type": "number" }
                }
            }
        },
        {
            "name": "phone_swipe",
            "description": "Swipe from (x1, y1) to (x2, y2) over duration_ms and return the resulting screen.",
            "inputSchema": {
                "type": "object",
                "required": ["x1", "y1", "x2", "y2"],
                "properties": {
                    "serial": { "type": "string" },
                    "x1": { "type": "number" },
                    "y1": { "type": "number" },
                    "x2": { "type": "number" },
                    "y2": { "type": "number" },
                    "duration_ms": { "type": "integer", "default": 300 }
                }
            }
        },
        {
            "name": "phone_type",
            "description": "Commit UTF-8 text into the currently focused Android input field and return the resulting screen.",
            "inputSchema": {
                "type": "object",
                "required": ["text"],
                "properties": {
                    "serial": { "type": "string" },
                    "text": { "type": "string" }
                }
            }
        },
        {
            "name": "phone_key",
            "description": "Send an Android KeyEvent keycode (e.g. 4=BACK, 3=HOME, 66=ENTER, 187=APP_SWITCH) and return the resulting screen.",
            "inputSchema": {
                "type": "object",
                "required": ["keycode"],
                "properties": {
                    "serial": { "type": "string" },
                    "keycode": { "type": "integer" }
                }
            }
        },
        {
            "name": "phone_launch",
            "description": "Launch an installed Android package by package name and return the resulting screen.",
            "inputSchema": {
                "type": "object",
                "required": ["package"],
                "properties": {
                    "serial": { "type": "string" },
                    "package": { "type": "string" }
                }
            }
        },
        {
            "name": "phone_apps",
            "description": "List installed launchable Android applications on the connected phone.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "serial": { "type": "string" }
                }
            }
        },
        {
            "name": "phone_files",
            "description": "Return the local File Explorer (Windows) or Finder (macOS) folder path where the phone's storage is mounted.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "serial": { "type": "string" }
                }
            }
        }
    ])
}
