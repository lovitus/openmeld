use meld_apk::inspect_package_file;
use meld_protocol::{ControlMessage, FastInputEvent};
use meld_storage::ConnectCode;
use meld_transport::{
    start_daemon_ipc_listener, AdbBridge, MeldSession, SessionEvent, WirelessAdbQrPayload,
    DEFAULT_DAEMON_IPC_PORT,
};
use meld_web_host::{start_web_desktop_host, RunningWebHost};
use parking_lot::{Mutex, RwLock};
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::ffi::{CStr, CString};
use std::net::SocketAddr;
use std::os::raw::{c_char, c_int, c_uchar, c_void};
use std::path::{Path, PathBuf};
use std::ptr;
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::Arc;
use tokio::runtime::Runtime;

static LIVE_ALLOCATIONS: AtomicI64 = AtomicI64::new(0);

pub type OnControlJsonCallback = extern "C" fn(
    user_data: *mut c_void,
    serial_utf8: *const c_char,
    control_json_utf8: *const c_char,
);

pub type OnBinaryFrameCallback = extern "C" fn(
    user_data: *mut c_void,
    serial_utf8: *const c_char,
    frame_type: u8,
    data_ptr: *const c_uchar,
    data_len: usize,
);

struct CallbackSink {
    user_data: usize,
    on_control: Option<OnControlJsonCallback>,
    on_binary: Option<OnBinaryFrameCallback>,
}

pub struct MeldEngine {
    rt: Runtime,
    adb: AdbBridge,
    sessions: Arc<RwLock<HashMap<String, Arc<MeldSession>>>>,
    callbacks: Arc<RwLock<CallbackSink>>,
    web_host: Mutex<Option<RunningWebHost>>,
    last_wireless_qr: RwLock<Option<WirelessAdbQrPayload>>,
}

fn alloc_c_string(s: String) -> *mut c_char {
    let clean = s.replace('\0', " ");
    let cs = CString::new(clean).unwrap_or_else(|_| CString::new("{}").unwrap());
    LIVE_ALLOCATIONS.fetch_add(1, Ordering::Relaxed);
    cs.into_raw()
}

fn cstr_to_str<'a>(ptr: *const c_char) -> Option<&'a str> {
    if ptr.is_null() {
        return None;
    }
    unsafe { CStr::from_ptr(ptr).to_str().ok() }
}

fn json_ok<T: serde::Serialize>(val: T) -> *mut c_char {
    alloc_c_string(
        serde_json::to_string(&serde_json::json!({"ok": true, "data": val}))
            .unwrap_or_else(|_| "{\"ok\":false}".into()),
    )
}

fn json_err(msg: impl ToString) -> *mut c_char {
    alloc_c_string(
        serde_json::to_string(&serde_json::json!({"ok": false, "error": msg.to_string()}))
            .unwrap_or_else(|_| "{\"ok\":false}".into()),
    )
}

#[no_mangle]
pub extern "C" fn meld_string_free(ptr: *mut c_char) {
    if !ptr.is_null() {
        unsafe {
            let _ = CString::from_raw(ptr);
        }
        LIVE_ALLOCATIONS.fetch_sub(1, Ordering::Relaxed);
    }
}

#[no_mangle]
pub extern "C" fn meld_buffer_free(ptr: *mut c_uchar, len: usize) {
    if !ptr.is_null() {
        unsafe {
            let _ = Vec::from_raw_parts(ptr, len, len);
        }
        LIVE_ALLOCATIONS.fetch_sub(1, Ordering::Relaxed);
    }
}

#[no_mangle]
pub extern "C" fn meld_debug_live_allocations() -> i64 {
    LIVE_ALLOCATIONS.load(Ordering::Relaxed)
}

#[no_mangle]
pub extern "C" fn meld_engine_create(ipc_port: u16) -> *mut MeldEngine {
    let Ok(rt) = tokio::runtime::Builder::new_multi_thread()
        .worker_threads(4)
        .enable_all()
        .build()
    else {
        return ptr::null_mut();
    };

    let sessions = Arc::new(RwLock::new(HashMap::new()));
    let port = if ipc_port == 0 {
        DEFAULT_DAEMON_IPC_PORT
    } else {
        ipc_port
    };
    let sessions_ipc = sessions.clone();
    rt.spawn(async move {
        let _ = start_daemon_ipc_listener(sessions_ipc, port).await;
    });

    let engine = Box::new(MeldEngine {
        rt,
        adb: AdbBridge::discover(None),
        sessions,
        callbacks: Arc::new(RwLock::new(CallbackSink {
            user_data: 0,
            on_control: None,
            on_binary: None,
        })),
        web_host: Mutex::new(None),
        last_wireless_qr: RwLock::new(None),
    });
    LIVE_ALLOCATIONS.fetch_add(1, Ordering::Relaxed);
    Box::into_raw(engine)
}

#[no_mangle]
pub extern "C" fn meld_engine_destroy(handle: *mut MeldEngine) {
    if !handle.is_null() {
        unsafe {
            let engine = Box::from_raw(handle);
            if let Some(mut wh) = engine.web_host.lock().take() {
                wh.stop();
            }
            engine.sessions.write().clear();
            drop(engine);
        }
        LIVE_ALLOCATIONS.fetch_sub(1, Ordering::Relaxed);
    }
}

#[no_mangle]
pub extern "C" fn meld_register_callbacks(
    handle: *mut MeldEngine,
    user_data: *mut c_void,
    on_control: Option<OnControlJsonCallback>,
    on_binary: Option<OnBinaryFrameCallback>,
) {
    if handle.is_null() {
        return;
    }
    let engine = unsafe { &*handle };
    let mut cb = engine.callbacks.write();
    cb.user_data = user_data as usize;
    cb.on_control = on_control;
    cb.on_binary = on_binary;
}

#[no_mangle]
pub extern "C" fn meld_list_adb_devices_json(handle: *mut MeldEngine) -> *mut c_char {
    if handle.is_null() {
        return json_err("null engine handle");
    }
    let engine = unsafe { &*handle };
    match engine.rt.block_on(engine.adb.list_devices()) {
        Ok(devs) => json_ok(devs),
        Err(e) => json_err(e),
    }
}

#[no_mangle]
pub extern "C" fn meld_pair_wireless_adb(
    handle: *mut MeldEngine,
    host_port: *const c_char,
    code: *const c_char,
) -> *mut c_char {
    if handle.is_null() {
        return json_err("null engine handle");
    }
    let (Some(hp), Some(c)) = (cstr_to_str(host_port), cstr_to_str(code)) else {
        return json_err("invalid string argument");
    };
    let engine = unsafe { &*handle };
    match engine.rt.block_on(engine.adb.pair_wireless(hp, c)) {
        Ok(out) => json_ok(out),
        Err(e) => json_err(e),
    }
}

#[no_mangle]
pub extern "C" fn meld_generate_wireless_adb_qr_json(handle: *mut MeldEngine) -> *mut c_char {
    let payload = WirelessAdbQrPayload::generate();
    if !handle.is_null() {
        let engine = unsafe { &*handle };
        *engine.last_wireless_qr.write() = Some(payload.clone());
    }
    json_ok(payload)
}

#[no_mangle]
pub extern "C" fn meld_generate_connect_code_json(version_code: u16) -> *mut c_char {
    let generated = ConnectCode::generate(version_code);
    json_ok(generated)
}

#[no_mangle]
pub extern "C" fn meld_validate_connect_code_json(code_utf8: *const c_char) -> *mut c_char {
    let Some(raw) = cstr_to_str(code_utf8) else {
        return json_err("invalid connect code string");
    };
    match ConnectCode::decode(raw) {
        Some(decoded) => json_ok(decoded),
        None => json_err("invalid connect code or checksum mismatch"),
    }
}

#[no_mangle]
pub extern "C" fn meld_enforce_safe_min_volume(
    handle: *mut MeldEngine,
    serial: *const c_char,
) -> *mut c_char {
    if handle.is_null() {
        return json_err("null engine handle");
    }
    let Some(s) = cstr_to_str(serial) else {
        return json_err("invalid serial");
    };
    let engine = unsafe { &*handle };
    match engine.rt.block_on(engine.adb.enforce_minimum_safe_volume(s)) {
        Ok(()) => json_ok("volume clamped to minimum safe level"),
        Err(e) => json_err(e),
    }
}

fn attach_session_pump(engine: &MeldEngine, sess: Arc<MeldSession>) {
    let callbacks = engine.callbacks.clone();
    let mut rx = sess.subscribe();
    let serial_c = CString::new(sess.serial.clone()).unwrap_or_default();

    engine.rt.spawn(async move {
        loop {
            let ev = match rx.recv().await {
                Ok(e) => e,
                Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => continue,
                Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
            };
            match ev {
                SessionEvent::Control(msg) => {
                    if let Ok(json) = serde_json::to_string(&msg) {
                        if let Ok(c_json) = CString::new(json) {
                            let cb = callbacks.read();
                            if let Some(f) = cb.on_control {
                                f(cb.user_data as *mut c_void, serial_c.as_ptr(), c_json.as_ptr());
                            }
                        }
                    }
                }
                SessionEvent::VideoFrame(b) => dispatch_bin(&callbacks, &serial_c, 0x02, &b),
                SessionEvent::AudioFrame(b) => dispatch_bin(&callbacks, &serial_c, 0x03, &b),
                SessionEvent::CameraFrame(b) => dispatch_bin(&callbacks, &serial_c, 0x06, &b),
                SessionEvent::WidgetFrame(b) => dispatch_bin(&callbacks, &serial_c, 0x07, &b),
                SessionEvent::CallAudioFrame(b) => dispatch_bin(&callbacks, &serial_c, 0x0A, &b),
                SessionEvent::Disconnected(reason) => {
                    let payload =
                        serde_json::json!({"type": "disconnected", "reason": reason}).to_string();
                    if let Ok(c_json) = CString::new(payload) {
                        let cb = callbacks.read();
                        if let Some(f) = cb.on_control {
                            f(cb.user_data as *mut c_void, serial_c.as_ptr(), c_json.as_ptr());
                        }
                    }
                    break;
                }
            }
        }
    });
}

fn dispatch_bin(callbacks: &RwLock<CallbackSink>, serial: &CString, ftype: u8, bytes: &[u8]) {
    let cb = callbacks.read();
    if let Some(f) = cb.on_binary {
        f(
            cb.user_data as *mut c_void,
            serial.as_ptr(),
            ftype,
            bytes.as_ptr(),
            bytes.len(),
        );
    }
}

#[no_mangle]
pub extern "C" fn meld_connect_usb_device(
    handle: *mut MeldEngine,
    serial: *const c_char,
    dex_path: *const c_char,
    apk_path: *const c_char,
) -> *mut c_char {
    if handle.is_null() {
        return json_err("null engine handle");
    }
    let (Some(ser), Some(dex)) = (cstr_to_str(serial), cstr_to_str(dex_path)) else {
        return json_err("invalid serial or dex_path");
    };
    let apk_opt = cstr_to_str(apk_path)
        .filter(|s| !s.is_empty())
        .map(PathBuf::from);
    let engine = unsafe { &*handle };
    let platform = if cfg!(windows) {
        "windows"
    } else if cfg!(target_os = "macos") {
        "macos"
    } else {
        "linux"
    };

    let res = engine.rt.block_on(async {
        let local_port = engine
            .adb
            .bootstrap_device_server(ser, Path::new(dex), apk_opt.as_deref(), 27185)
            .await?;
        let addr = format!("127.0.0.1:{local_port}");
        MeldSession::connect_tcp(ser.to_string(), &addr, platform).await
    });

    match res {
        Ok(sess) => {
            attach_session_pump(engine, sess.clone());
            engine.sessions.write().insert(ser.to_string(), sess);
            json_ok(serde_json::json!({"serial": ser, "transport": "usb_adb"}))
        }
        Err(e) => json_err(e),
    }
}

#[no_mangle]
pub extern "C" fn meld_connect_tcp_endpoint(
    handle: *mut MeldEngine,
    serial_label: *const c_char,
    host_port: *const c_char,
) -> *mut c_char {
    if handle.is_null() {
        return json_err("null engine handle");
    }
    let (Some(ser), Some(hp)) = (cstr_to_str(serial_label), cstr_to_str(host_port)) else {
        return json_err("invalid arguments");
    };
    let engine = unsafe { &*handle };
    let platform = if cfg!(windows) {
        "windows"
    } else if cfg!(target_os = "macos") {
        "macos"
    } else {
        "linux"
    };
    match engine
        .rt
        .block_on(MeldSession::connect_tcp(ser.to_string(), hp, platform))
    {
        Ok(sess) => {
            attach_session_pump(engine, sess.clone());
            engine.sessions.write().insert(ser.to_string(), sess);
            json_ok(serde_json::json!({"serial": ser, "endpoint": hp}))
        }
        Err(e) => json_err(e),
    }
}

#[no_mangle]
pub extern "C" fn meld_set_mounted_sync_root(
    handle: *mut MeldEngine,
    serial: *const c_char,
    mount_path: *const c_char,
) -> c_int {
    if handle.is_null() {
        return -1;
    }
    let (Some(ser), Some(mp)) = (cstr_to_str(serial), cstr_to_str(mount_path)) else {
        return -1;
    };
    let engine = unsafe { &*handle };
    if let Some(sess) = engine.sessions.read().get(ser) {
        *sess.mounted_sync_root.write() = Some(PathBuf::from(mp));
        return 0;
    }
    -1
}

#[no_mangle]
pub extern "C" fn meld_send_control_json(
    handle: *mut MeldEngine,
    serial: *const c_char,
    control_json: *const c_char,
) -> *mut c_char {
    if handle.is_null() {
        return json_err("null engine handle");
    }
    let (Some(ser), Some(js)) = (cstr_to_str(serial), cstr_to_str(control_json)) else {
        return json_err("invalid arguments");
    };
    let msg: ControlMessage = match serde_json::from_str(js) {
        Ok(m) => m,
        Err(e) => return json_err(format!("invalid ControlMessage JSON: {e}")),
    };
    let engine = unsafe { &*handle };
    let Some(sess) = engine.sessions.read().get(ser).cloned() else {
        return json_err("session not found");
    };
    match engine.rt.block_on(sess.send_control(&msg)) {
        Ok(()) => json_ok(true),
        Err(e) => json_err(e),
    }
}

#[no_mangle]
pub extern "C" fn meld_send_fast_input_timed(
    handle: *mut MeldEngine,
    serial: *const c_char,
    kind: u8,
    display_id: i32,
    action: u8,
    pointer_count: u8,
    x1: f32,
    y1: f32,
    x2: f32,
    y2: f32,
    scroll_x: f32,
    scroll_y: f32,
    keycode: i32,
    meta_state: i32,
    timing_us: u32,
) -> c_int {
    if handle.is_null() {
        return -1;
    }
    let Some(ser) = cstr_to_str(serial) else {
        return -1;
    };
    let engine = unsafe { &*handle };
    let Some(sess) = engine.sessions.read().get(ser).cloned() else {
        return -1;
    };
    let ev = FastInputEvent {
        kind,
        display_id,
        action,
        pointer_count,
        x1,
        y1,
        x2,
        y2,
        scroll_x,
        scroll_y,
        keycode,
        meta_state,
        timing_us,
    };
    if sess.send_fast_input(ev).is_ok() {
        0
    } else {
        -1
    }
}

#[no_mangle]
pub extern "C" fn meld_send_fast_input(
    handle: *mut MeldEngine,
    serial: *const c_char,
    kind: u8,
    display_id: i32,
    action: u8,
    pointer_count: u8,
    x1: f32,
    y1: f32,
    x2: f32,
    y2: f32,
    scroll_x: f32,
    scroll_y: f32,
    keycode: i32,
    meta_state: i32,
) -> c_int {
    meld_send_fast_input_timed(
        handle,
        serial,
        kind,
        display_id,
        action,
        pointer_count,
        x1,
        y1,
        x2,
        y2,
        scroll_x,
        scroll_y,
        keycode,
        meta_state,
        0,
    )
}

#[no_mangle]
pub extern "C" fn meld_send_call_audio_uplink(
    handle: *mut MeldEngine,
    serial: *const c_char,
    pcm16le_ptr: *const u8,
    pcm_len: usize,
) -> c_int {
    if handle.is_null() || pcm16le_ptr.is_null() || pcm_len == 0 || pcm_len > 1024 * 1024 {
        return -1;
    }
    let Some(ser) = cstr_to_str(serial) else {
        return -1;
    };
    let engine = unsafe { &*handle };
    let Some(sess) = engine.sessions.read().get(ser).cloned() else {
        return -1;
    };
    let pcm = unsafe { std::slice::from_raw_parts(pcm16le_ptr, pcm_len) };
    if sess.send_call_audio_uplink(pcm).is_ok() {
        0
    } else {
        -1
    }
}

#[no_mangle]
pub extern "C" fn meld_set_clipboard(
    handle: *mut MeldEngine,
    serial: *const c_char,
    mime: *const c_char,
    text_utf8: *const c_char,
    image_png_b64: *const c_char,
) -> c_int {
    if handle.is_null() {
        return -1;
    }
    let (Some(ser), Some(m)) = (cstr_to_str(serial), cstr_to_str(mime)) else {
        return -1;
    };
    let text = cstr_to_str(text_utf8)
        .filter(|s| !s.is_empty())
        .map(String::from);
    let img = cstr_to_str(image_png_b64)
        .filter(|s| !s.is_empty())
        .map(String::from);
    let mut hasher = Sha256::new();
    if let Some(ref t) = text {
        hasher.update(t.as_bytes());
    }
    if let Some(ref i) = img {
        hasher.update(i.as_bytes());
    }
    let sha = hasher
        .finalize()
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect::<String>();

    let engine = unsafe { &*handle };
    let Some(sess) = engine.sessions.read().get(ser).cloned() else {
        return -1;
    };
    match engine.rt.block_on(sess.set_clipboard_dedup(m, text, img, sha)) {
        Ok(_) => 0,
        Err(_) => -1,
    }
}

#[no_mangle]
pub extern "C" fn meld_fs_list_dir_json(
    handle: *mut MeldEngine,
    serial: *const c_char,
    remote_path: *const c_char,
) -> *mut c_char {
    if handle.is_null() {
        return json_err("null engine handle");
    }
    let (Some(ser), Some(rp)) = (cstr_to_str(serial), cstr_to_str(remote_path)) else {
        return json_err("invalid arguments");
    };
    let engine = unsafe { &*handle };
    let Some(sess) = engine.sessions.read().get(ser).cloned() else {
        return json_err("session not found");
    };
    match engine.rt.block_on(sess.fs_list_dir(rp)) {
        Ok(entries) => json_ok(entries),
        Err(e) => json_err(e),
    }
}

#[no_mangle]
pub extern "C" fn meld_fs_read_range(
    handle: *mut MeldEngine,
    serial: *const c_char,
    remote_path: *const c_char,
    offset: u64,
    length: u32,
    out_ptr: *mut *mut c_uchar,
    out_len: *mut usize,
) -> c_int {
    if handle.is_null() || out_ptr.is_null() || out_len.is_null() {
        return -1;
    }
    let (Some(ser), Some(rp)) = (cstr_to_str(serial), cstr_to_str(remote_path)) else {
        return -1;
    };
    let engine = unsafe { &*handle };
    let Some(sess) = engine.sessions.read().get(ser).cloned() else {
        return -1;
    };
    match engine.rt.block_on(sess.fs_read_range(rp, offset, length)) {
        Ok(bytes) => {
            let mut vec = bytes.to_vec();
            vec.shrink_to_fit();
            let len = vec.len();
            let ptr = vec.as_mut_ptr();
            std::mem::forget(vec);
            LIVE_ALLOCATIONS.fetch_add(1, Ordering::Relaxed);
            unsafe {
                *out_ptr = ptr;
                *out_len = len;
            }
            0
        }
        Err(_) => -1,
    }
}

#[no_mangle]
pub extern "C" fn meld_fs_write_file(
    handle: *mut MeldEngine,
    serial: *const c_char,
    remote_path: *const c_char,
    data_ptr: *const c_uchar,
    data_len: usize,
) -> c_int {
    if handle.is_null() {
        return -1;
    }
    let (Some(ser), Some(rp)) = (cstr_to_str(serial), cstr_to_str(remote_path)) else {
        return -1;
    };
    let data = if data_ptr.is_null() || data_len == 0 {
        &[][..]
    } else {
        unsafe { std::slice::from_raw_parts(data_ptr, data_len) }
    };
    let engine = unsafe { &*handle };
    let Some(sess) = engine.sessions.read().get(ser).cloned() else {
        return -1;
    };
    if engine.rt.block_on(sess.fs_write_file(rp, data)).is_ok() {
        0
    } else {
        -1
    }
}

#[no_mangle]
pub extern "C" fn meld_inspect_package_json(package_path: *const c_char) -> *mut c_char {
    let Some(p) = cstr_to_str(package_path) else {
        return json_err("invalid package_path");
    };
    match inspect_package_file(Path::new(p)) {
        Ok(meta) => json_ok(meta),
        Err(e) => json_err(e),
    }
}

#[no_mangle]
pub extern "C" fn meld_install_package_json(
    handle: *mut MeldEngine,
    serial: *const c_char,
    package_path: *const c_char,
) -> *mut c_char {
    if handle.is_null() {
        return json_err("null engine handle");
    }
    let (Some(ser), Some(p)) = (cstr_to_str(serial), cstr_to_str(package_path)) else {
        return json_err("invalid arguments");
    };
    let engine = unsafe { &*handle };
    match engine
        .rt
        .block_on(engine.adb.install_package_bundle(ser, Path::new(p)))
    {
        Ok(meta) => json_ok(meta),
        Err(e) => json_err(e),
    }
}

#[no_mangle]
pub extern "C" fn meld_start_web_host(
    handle: *mut MeldEngine,
    port: u16,
    web_root_dir: *const c_char,
) -> *mut c_char {
    if handle.is_null() {
        return json_err("null engine handle");
    }
    let Some(root_str) = cstr_to_str(web_root_dir) else {
        return json_err("invalid web_root_dir");
    };
    let engine = unsafe { &*handle };
    let bind: SocketAddr = ([0, 0, 0, 0], if port == 0 { 27184 } else { port }).into();
    let sessions = engine.sessions.clone();
    match engine
        .rt
        .block_on(start_web_desktop_host(bind, PathBuf::from(root_str), sessions))
    {
        Ok(host) => {
            let addr = host.listen_addr.to_string();
            let code = host.pairing_code.read().clone();
            if let Some(mut old) = engine.web_host.lock().replace(host) {
                old.stop();
            }
            json_ok(serde_json::json!({"listen": addr, "pairing_code": code}))
        }
        Err(e) => json_err(e),
    }
}

#[no_mangle]
pub extern "C" fn meld_stop_web_host(handle: *mut MeldEngine) -> c_int {
    if handle.is_null() {
        return -1;
    }
    let engine = unsafe { &*handle };
    if let Some(mut wh) = engine.web_host.lock().take() {
        wh.stop();
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ffi_lifecycle_and_generators_have_zero_leaked_allocations() {
        let baseline = meld_debug_live_allocations();
        let eng = meld_engine_create(0);
        assert!(!eng.is_null());

        let qr_ptr = meld_generate_wireless_adb_qr_json(eng);
        let qr_str = unsafe { CStr::from_ptr(qr_ptr).to_str().unwrap().to_string() };
        meld_string_free(qr_ptr);
        let qr_val: serde_json::Value = serde_json::from_str(&qr_str).unwrap();
        assert_eq!(qr_val["ok"], true);
        assert!(qr_val["data"]["ssid"].as_str().unwrap().starts_with("studio-"));
        assert!(qr_val["data"]["qr_payload"]
            .as_str()
            .unwrap()
            .starts_with("WIFI:T:ADB;S:studio-"));

        let cc_ptr = meld_generate_connect_code_json(300);
        let cc_str = unsafe { CStr::from_ptr(cc_ptr).to_str().unwrap().to_string() };
        meld_string_free(cc_ptr);
        let cc_val: serde_json::Value = serde_json::from_str(&cc_str).unwrap();
        assert_eq!(cc_val["ok"], true);
        assert_eq!(cc_val["data"]["normalized"].as_str().unwrap().len(), 12);
        assert_eq!(cc_val["data"]["version_code"], 300);

        meld_engine_destroy(eng);
        assert_eq!(meld_debug_live_allocations(), baseline);
    }
}
