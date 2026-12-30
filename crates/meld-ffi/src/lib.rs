use bytes::Bytes;
use meld_apk::inspect_package_file;
use meld_protocol::{ControlMessage, FastInputEvent};
use meld_storage::ConnectCode;
use meld_transport::{
    start_daemon_ipc_listener, AdbBridge, AdbDeviceInfo, MeldSession, SessionEvent,
    WirelessAdbQrPayload, DEFAULT_DAEMON_IPC_PORT,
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
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::Arc;
use std::time::Duration;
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

#[derive(Clone, Copy)]
struct CallbackSink {
    user_data: usize,
    on_control: Option<OnControlJsonCallback>,
    on_binary: Option<OnBinaryFrameCallback>,
}

pub struct MeldEngine {
    shutting_down: Arc<AtomicBool>,
    adb: AdbBridge,
    sessions: Arc<RwLock<HashMap<String, Arc<MeldSession>>>>,
    callbacks: Arc<RwLock<CallbackSink>>,
    pump_aborts: Mutex<HashMap<String, Vec<tokio::task::AbortHandle>>>,
    web_host: Mutex<Option<RunningWebHost>>,
    last_wireless_qr: RwLock<Option<WirelessAdbQrPayload>>,
    ipc_abort: Mutex<Option<tokio::task::AbortHandle>>,
    tracker_abort: Mutex<Option<tokio::task::AbortHandle>>,
    rt: Option<Runtime>,
}

struct TaskAbortGuard(tokio::task::AbortHandle);

impl Drop for TaskAbortGuard {
    fn drop(&mut self) {
        self.0.abort();
    }
}

fn adb_devices_snapshot_key(devs: &[AdbDeviceInfo]) -> Vec<(String, String, String, String)> {
    devs.iter()
        .map(|d| {
            (
                d.serial.clone(),
                d.state.clone(),
                d.model.clone(),
                d.transport_type.clone(),
            )
        })
        .collect()
}

fn format_adb_devices_changed_json(devs: &[AdbDeviceInfo]) -> Option<CString> {
    let payload = serde_json::json!({
        "type": "adb_devices_changed",
        "devices": devs,
    });
    let json = serde_json::to_string(&payload).ok()?;
    CString::new(json.replace('\0', " ")).ok()
}

impl MeldEngine {
    fn run_blocking<T, F>(&self, fut: F) -> Result<T, anyhow::Error>
    where
        F: std::future::Future<Output = Result<T, anyhow::Error>>,
    {
        if self.shutting_down.load(Ordering::SeqCst) {
            return Err(anyhow::anyhow!("engine is shutting down"));
        }
        let Some(ref rt) = self.rt else {
            return Err(anyhow::anyhow!("runtime unavailable"));
        };
        let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            if tokio::runtime::Handle::try_current().is_ok() {
                tokio::task::block_in_place(|| rt.handle().block_on(fut))
            } else {
                rt.block_on(fut)
            }
        }));
        match res {
            Ok(inner) => inner,
            Err(_) => Err(anyhow::anyhow!("runtime shutting down during operation")),
        }
    }
}

fn alloc_c_string(s: String) -> *mut c_char {
    let clean = s.replace('\0', " ");
    let cs = CString::new(clean)
        .unwrap_or_else(|_| unsafe { CString::from_vec_unchecked(b"{}".to_vec()) });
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

fn json_err(msg: impl std::fmt::Display) -> *mut c_char {
    alloc_c_string(
        serde_json::to_string(&serde_json::json!({"ok": false, "error": format!("{msg:#}")}))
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
        .worker_threads(2)
        .enable_all()
        .build()
    else {
        return ptr::null_mut();
    };

    let shutting_down = Arc::new(AtomicBool::new(false));
    let adb = AdbBridge::discover(None);
    let sessions = Arc::new(RwLock::new(HashMap::new()));
    let callbacks = Arc::new(RwLock::new(CallbackSink {
        user_data: 0,
        on_control: None,
        on_binary: None,
    }));

    let port = if ipc_port == 0 {
        DEFAULT_DAEMON_IPC_PORT
    } else {
        ipc_port
    };
    let sessions_ipc = sessions.clone();
    let ipc_join = rt.spawn(async move {
        let _ = start_daemon_ipc_listener(sessions_ipc, port).await;
    });

    let adb_clone = adb.clone();
    let callbacks_tracker = callbacks.clone();
    let shutting_tracker = shutting_down.clone();
    let tracker_join = rt.spawn(async move {
        let mut last_key: Option<Vec<(String, String, String, String)>> = None;
        let mut backoff_attempt = 0u32;
        loop {
            if shutting_tracker.load(Ordering::SeqCst) {
                return;
            }
            if let Ok((mut rx, inner_abort)) = adb_clone.track_devices().await {
                let _inner_guard = TaskAbortGuard(inner_abort);
                backoff_attempt = 0;
                while let Some(devs) = rx.recv().await {
                    if shutting_tracker.load(Ordering::SeqCst) {
                        return;
                    }
                    let key = adb_devices_snapshot_key(&devs);
                    if last_key.as_ref() == Some(&key) {
                        continue;
                    }
                    let Some((user_data, f)) =
                        snapshot_control_cb(&callbacks_tracker, &shutting_tracker)
                    else {
                        continue;
                    };
                    last_key = Some(key);
                    if let Some(c_json) = format_adb_devices_changed_json(&devs) {
                        if !shutting_tracker.load(Ordering::SeqCst) {
                            f(user_data as *mut c_void, c"".as_ptr(), c_json.as_ptr());
                        }
                    }
                }
            }
            if shutting_tracker.load(Ordering::SeqCst) {
                return;
            }
            let delay_ms = (1_000u64 << backoff_attempt.min(5)).min(30_000);
            tokio::time::sleep(Duration::from_millis(delay_ms)).await;
            backoff_attempt = backoff_attempt.saturating_add(1);
        }
    });

    let engine = Box::new(MeldEngine {
        shutting_down,
        adb,
        sessions,
        callbacks,
        pump_aborts: Mutex::new(HashMap::new()),
        web_host: Mutex::new(None),
        last_wireless_qr: RwLock::new(None),
        ipc_abort: Mutex::new(Some(ipc_join.abort_handle())),
        tracker_abort: Mutex::new(Some(tracker_join.abort_handle())),
        rt: Some(rt),
    });
    LIVE_ALLOCATIONS.fetch_add(1, Ordering::Relaxed);
    Box::into_raw(engine)
}

#[no_mangle]
pub extern "C" fn meld_engine_destroy(handle: *mut MeldEngine) {
    if !handle.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| unsafe {
            let mut engine = Box::from_raw(handle);
            engine.shutting_down.store(true, Ordering::SeqCst);
            {
                let mut cb = engine.callbacks.write();
                cb.on_control = None;
                cb.on_binary = None;
            }
            if let Some(h) = engine.ipc_abort.lock().take() {
                h.abort();
            }
            if let Some(h) = engine.tracker_abort.lock().take() {
                h.abort();
            }
            {
                let mut pumps = engine.pump_aborts.lock();
                for handles in pumps.values_mut() {
                    for h in handles.drain(..) {
                        h.abort();
                    }
                }
                pumps.clear();
            }
            if let Some(mut wh) = engine.web_host.lock().take() {
                wh.stop();
            }
            {
                let mut map = engine.sessions.write();
                for sess in map.values() {
                    sess.shutdown();
                }
                map.clear();
            }
            if let Some(rt) = engine.rt.take() {
                rt.shutdown_timeout(Duration::from_millis(200));
            }
            drop(engine);
        }));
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
    match engine.run_blocking(engine.adb.list_devices()) {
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
    match engine.run_blocking(engine.adb.pair_wireless(hp, c)) {
        Ok(out) => json_ok(out),
        Err(e) => json_err(e),
    }
}

#[no_mangle]
pub extern "C" fn meld_connect_wireless_adb(
    handle: *mut MeldEngine,
    host_port: *const c_char,
) -> *mut c_char {
    if handle.is_null() {
        return json_err("null engine handle");
    }
    let Some(hp) = cstr_to_str(host_port) else {
        return json_err("invalid host_port");
    };
    let engine = unsafe { &*handle };
    match engine.run_blocking(engine.adb.connect_wireless(hp)) {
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
    match engine.run_blocking(engine.adb.enforce_minimum_safe_volume(s)) {
        Ok(()) => json_ok("volume clamped to minimum safe level"),
        Err(e) => json_err(e),
    }
}

#[inline]
fn snapshot_control_cb(
    callbacks: &RwLock<CallbackSink>,
    shutting_down: &AtomicBool,
) -> Option<(usize, OnControlJsonCallback)> {
    if shutting_down.load(Ordering::Acquire) {
        return None;
    }
    let sink = *callbacks.read();
    sink.on_control.map(|f| (sink.user_data, f))
}

#[inline]
fn snapshot_binary_cb(
    callbacks: &RwLock<CallbackSink>,
    shutting_down: &AtomicBool,
) -> Option<(usize, OnBinaryFrameCallback)> {
    if shutting_down.load(Ordering::Acquire) {
        return None;
    }
    let sink = *callbacks.read();
    sink.on_binary.map(|f| (sink.user_data, f))
}

fn emit_control_to_callback(
    callbacks: &RwLock<CallbackSink>,
    shutting_down: &AtomicBool,
    serial_c: &CString,
    msg: &ControlMessage,
) {
    let Some((user_data, f)) = snapshot_control_cb(callbacks, shutting_down) else {
        return;
    };
    if let Ok(json) = serde_json::to_string(msg) {
        if let Ok(c_json) = CString::new(json) {
            if !shutting_down.load(Ordering::Acquire) {
                // Invoke foreign C# callback WITHOUT holding `callbacks.read()` lock!
                f(user_data as *mut c_void, serial_c.as_ptr(), c_json.as_ptr());
            }
        }
    }
}

fn attach_session_pump(engine: &MeldEngine, sess: Arc<MeldSession>) {
    let Some(ref rt) = engine.rt else {
        return;
    };

    // Abort any previous pump tasks registered for this serial on reconnect
    if let Some(mut old_handles) = engine.pump_aborts.lock().remove(&sess.serial) {
        for h in old_handles.drain(..) {
            h.abort();
        }
    }

    // Subscribe BOTH independent channels BEFORE checking cached `device_hello` / `is_connected`
    // (`rx_ctrl` uses `subscribe_control()`, 1024-slot lossless control channel isolated from video/audio frames!)
    let mut rx_bin = sess.subscribe();
    let mut rx_ctrl = sess.subscribe_control();
    let initial_hello = sess.device_hello.read().clone();

    let callbacks_bin = engine.callbacks.clone();
    let shutting_bin = engine.shutting_down.clone();
    let serial_bin = CString::new(sess.serial.clone()).unwrap_or_default();
    let sess_bin = sess.clone();

    // 1) Dedicated Ultra-Low-Latency Binary Media Pump (`VideoH264`, `AudioPcm`, `CallAudioPcm`, `CameraH264`, `WidgetFrame`):
    //    NEVER stalls behind large `ControlJson` serialization or C# `JsonDocument` parsing (e.g. 73-icon `ListAppsResponse`)!
    let bin_join = rt.spawn(async move {
        if !sess_bin.is_connected() {
            return;
        }
        loop {
            let ev = match rx_bin.recv().await {
                Ok(e) => e,
                Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => {
                    if !sess_bin.is_connected() {
                        break;
                    }
                    continue;
                }
                Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
            };
            match ev {
                SessionEvent::VideoFrame(b) => {
                    dispatch_bin(&callbacks_bin, &shutting_bin, &serial_bin, 0x02, &b)
                }
                SessionEvent::AudioFrame(b) => {
                    dispatch_bin(&callbacks_bin, &shutting_bin, &serial_bin, 0x03, &b)
                }
                SessionEvent::CameraFrame(b) => {
                    dispatch_bin(&callbacks_bin, &shutting_bin, &serial_bin, 0x06, &b)
                }
                SessionEvent::WidgetFrame(b) => {
                    dispatch_bin(&callbacks_bin, &shutting_bin, &serial_bin, 0x07, &b)
                }
                SessionEvent::CallAudioFrame(b) => {
                    dispatch_bin(&callbacks_bin, &shutting_bin, &serial_bin, 0x0A, &b)
                }
                SessionEvent::Disconnected(_) => break,
                SessionEvent::Control(_) | SessionEvent::RawControlJson(_) => {}
            }
        }
    });

    // 2) Dedicated Control JSON Pump (`DeviceHello`, `DisplayOpened`, `DisplayOpenFailed`, `ListAppsResponse`, `Disconnected`, etc.)
    let callbacks_ctrl = engine.callbacks.clone();
    let shutting_ctrl = engine.shutting_down.clone();
    let sessions_ctrl = engine.sessions.clone();
    let sess_ctrl = sess.clone();
    let serial_str = sess.serial.clone();
    let serial_ctrl = CString::new(serial_str.clone()).unwrap_or_default();

    let ctrl_join = rt.spawn(async move {
        let handle_disconnect = |reason: String| {
            let should_notify = {
                let mut map = sessions_ctrl.write();
                match map.get(&serial_str) {
                    Some(current) if Arc::ptr_eq(current, &sess_ctrl) => {
                        map.remove(&serial_str);
                        true
                    }
                    None => true,
                    Some(_) => {
                        // A newly reconnected MeldSession has already replaced `sess_ctrl`!
                        // Never evict the newer session and do not emit a stale disconnect for it.
                        false
                    }
                }
            };
            sess_ctrl.shutdown();
            if should_notify {
                if let Some((user_data, f)) =
                    snapshot_control_cb(&callbacks_ctrl, &shutting_ctrl)
                {
                    let payload = serde_json::json!({
                        "type": "session_disconnected",
                        "serial": &serial_str,
                        "reason": reason,
                    })
                    .to_string();
                    if let Ok(c_json) = CString::new(payload) {
                        if !shutting_ctrl.load(Ordering::Acquire) {
                            f(user_data as *mut c_void, serial_ctrl.as_ptr(), c_json.as_ptr());
                        }
                    }
                }
            }
        };

        let mut hello_delivered = false;
        if let Some(ref hello_msg) = initial_hello {
            emit_control_to_callback(&callbacks_ctrl, &shutting_ctrl, &serial_ctrl, hello_msg);
            hello_delivered = true;
        }

        if !sess_ctrl.is_connected() {
            let reason = sess_ctrl
                .disconnect_reason()
                .unwrap_or_else(|| "session closed".to_string());
            handle_disconnect(reason);
            return;
        }

        loop {
            let ev = match rx_ctrl.recv().await {
                Ok(e) => e,
                Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => {
                    if !sess_ctrl.is_connected() {
                        let reason = sess_ctrl
                            .disconnect_reason()
                            .unwrap_or_else(|| "session closed".to_string());
                        handle_disconnect(reason);
                        break;
                    }
                    continue;
                }
                Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
            };
            match ev {
                SessionEvent::Control(msg) => {
                    if matches!(msg, ControlMessage::DeviceHello { .. }) {
                        if hello_delivered {
                            continue;
                        }
                        hello_delivered = true;
                    }
                    emit_control_to_callback(&callbacks_ctrl, &shutting_ctrl, &serial_ctrl, &msg);
                }
                SessionEvent::RawControlJson(raw_json) => {
                    if let Some((user_data, f)) =
                        snapshot_control_cb(&callbacks_ctrl, &shutting_ctrl)
                    {
                        if let Ok(c_json) = CString::new(raw_json.replace('\0', " ")) {
                            if !shutting_ctrl.load(Ordering::Acquire) {
                                f(user_data as *mut c_void, serial_ctrl.as_ptr(), c_json.as_ptr());
                            }
                        }
                    }
                }
                SessionEvent::Disconnected(reason) => {
                    handle_disconnect(reason);
                    break;
                }
                SessionEvent::VideoFrame(_)
                | SessionEvent::AudioFrame(_)
                | SessionEvent::CameraFrame(_)
                | SessionEvent::WidgetFrame(_)
                | SessionEvent::CallAudioFrame(_) => {}
            }
        }
    });

    engine.pump_aborts.lock().insert(
        sess.serial.clone(),
        vec![bin_join.abort_handle(), ctrl_join.abort_handle()],
    );
}

#[inline]
fn dispatch_bin(
    callbacks: &RwLock<CallbackSink>,
    shutting_down: &AtomicBool,
    serial: &CString,
    ftype: u8,
    bytes: &[u8],
) {
    if let Some((user_data, f)) = snapshot_binary_cb(callbacks, shutting_down) {
        // Invoke foreign C# callback WITHOUT holding `callbacks.read()` lock!
        f(
            user_data as *mut c_void,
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

    let res = engine.run_blocking(MeldSession::connect_usb_adb(
        &engine.adb,
        ser.to_string(),
        Path::new(dex),
        apk_opt.as_deref(),
        27185,
        platform,
    ));

    match res {
        Ok(sess) => {
            if let Some(old) = engine.sessions.write().insert(ser.to_string(), sess.clone()) {
                old.shutdown();
            }
            attach_session_pump(engine, sess);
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
    match engine.run_blocking(MeldSession::connect_tcp(ser.to_string(), hp, platform)) {
        Ok(sess) => {
            if let Some(old) = engine.sessions.write().insert(ser.to_string(), sess.clone()) {
                old.shutdown();
            }
            attach_session_pump(engine, sess);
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

fn dispatch_control_json_internal(
    engine: &MeldEngine,
    ser: &str,
    js: &str,
) -> Result<(), String> {
    if engine.shutting_down.load(Ordering::Acquire) {
        return Err("engine is shutting down".to_string());
    }
    let Some(sess) = engine.sessions.read().get(ser).cloned() else {
        return Err("session not found".to_string());
    };

    match serde_json::from_str::<ControlMessage>(js) {
        Ok(msg) => sess
            .send_control_nonblocking(&msg)
            .map_err(|e| e.to_string()),
        Err(e) => {
            // Forward valid future JSON objects carrying a `"type"` tag verbatim without breaking compatibility
            if let Ok(val) = serde_json::from_str::<serde_json::Value>(js) {
                if val.is_object() && val.get("type").and_then(|v| v.as_str()).is_some() {
                    return sess
                        .send_raw_control_json_nonblocking(Bytes::copy_from_slice(js.as_bytes()))
                        .map_err(|err| err.to_string());
                }
            }
            Err(format!("invalid ControlMessage JSON: {e}"))
        }
    }
}

/// Lightweight zero-return-allocation fire-and-forget control send (`0` on success, `-1` on error).
/// Eliminates heap `CString` result allocation and `meld_string_free` round-trips on high-frequency
/// events such as `frame_ack`, `ime_set_composing`, `ime_commit_text`, and `resize_virtual_display`.
#[no_mangle]
pub extern "C" fn meld_post_control_json(
    handle: *mut MeldEngine,
    serial: *const c_char,
    control_json: *const c_char,
) -> c_int {
    if handle.is_null() {
        return -1;
    }
    let (Some(ser), Some(js)) = (cstr_to_str(serial), cstr_to_str(control_json)) else {
        return -1;
    };
    let engine = unsafe { &*handle };
    if dispatch_control_json_internal(engine, ser, js).is_ok() {
        0
    } else {
        -1
    }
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
    let engine = unsafe { &*handle };
    match dispatch_control_json_internal(engine, ser, js) {
        Ok(()) => json_ok(true),
        Err(err) => json_err(err),
    }
}

#[no_mangle]
pub extern "C" fn meld_set_mcp_paused(
    handle: *mut MeldEngine,
    serial: *const c_char,
    paused: c_int,
) -> c_int {
    if handle.is_null() {
        return -1;
    }
    let engine = unsafe { &*handle };
    let is_paused = paused != 0;
    if let Some(ser) = cstr_to_str(serial).filter(|s| !s.is_empty()) {
        if let Some(sess) = engine.sessions.read().get(ser) {
            sess.set_mcp_paused(is_paused);
            return 0;
        }
        return -1;
    }
    for sess in engine.sessions.read().values() {
        sess.set_mcp_paused(is_paused);
    }
    0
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
    match engine.run_blocking(sess.set_clipboard_dedup(m, text, img, sha)) {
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
    match engine.run_blocking(sess.fs_list_dir(rp)) {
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
    match engine.run_blocking(sess.fs_read_range(rp, offset, length)) {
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
    if engine.run_blocking(sess.fs_write_file(rp, data)).is_ok() {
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
    match engine.run_blocking(engine.adb.install_package_bundle(ser, Path::new(p))) {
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
    match engine.run_blocking(start_web_desktop_host(
        bind,
        PathBuf::from(root_str),
        sessions,
    )) {
        Ok(host) => {
            let addr = host.listen_addr.to_string();
            let code = host.pairing_code.read().clone();
            let ttl = host.ttl_remaining_secs();
            if let Some(mut old) = engine.web_host.lock().replace(host) {
                old.stop();
            }
            json_ok(serde_json::json!({
                "listen": addr,
                "pairing_code": code,
                "ttl_seconds": ttl
            }))
        }
        Err(e) => json_err(e),
    }
}

#[no_mangle]
pub extern "C" fn meld_rotate_web_host_code_json(handle: *mut MeldEngine) -> *mut c_char {
    if handle.is_null() {
        return json_err("null engine handle");
    }
    let engine = unsafe { &*handle };
    let guard = engine.web_host.lock();
    let Some(ref host) = *guard else {
        return json_err("web host is not running");
    };
    let code = host.rotate_code();
    let addr = host.listen_addr.to_string();
    let ttl = host.ttl_remaining_secs();
    json_ok(serde_json::json!({
        "listen": addr,
        "pairing_code": code,
        "ttl_seconds": ttl
    }))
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

    static FFI_TEST_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn ffi_lifecycle_and_generators_have_zero_leaked_allocations() {
        let _guard = FFI_TEST_LOCK.lock();
        let baseline = meld_debug_live_allocations();
        let eng = meld_engine_create(37183);
        assert!(!eng.is_null());
        assert!(unsafe { (*eng).tracker_abort.lock().is_some() });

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

    #[test]
    fn meld_post_control_json_and_fast_input_dispatch_with_zero_heap_return_allocations() {
        let _guard = FFI_TEST_LOCK.lock();
        let baseline = meld_debug_live_allocations();
        let eng = meld_engine_create(37184);
        assert!(!eng.is_null());
        let after_create = meld_debug_live_allocations();

        // Bind an ephemeral loopback server to verify live FFI fast control & fast input dispatch
        let (addr, server_rx) = {
            let engine_ref = unsafe { &*eng };
            let rt = engine_ref.rt.as_ref().unwrap();
            let (tx, rx) = std::sync::mpsc::channel();
            let bound_addr = rt.block_on(async move {
                let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
                let local = listener.local_addr().unwrap();
                tokio::spawn(async move {
                    let (mut sock, _) = listener.accept().await.unwrap();
                    let _hello = meld_protocol::WireFrame::read_from(&mut sock).await.unwrap();
                    let f1 = meld_protocol::WireFrame::read_from(&mut sock).await.unwrap();
                    let f2 = meld_protocol::WireFrame::read_from(&mut sock).await.unwrap();
                    let _ = tx.send((f1.frame_type, f2.frame_type));
                });
                local
            });
            (bound_addr, rx)
        };

        let ser_c = CString::new("FFI_TEST_DEV").unwrap();
        let hp_c = CString::new(addr.to_string()).unwrap();
        let conn_ptr = meld_connect_tcp_endpoint(eng, ser_c.as_ptr(), hp_c.as_ptr());
        meld_string_free(conn_ptr);
        assert_eq!(meld_debug_live_allocations(), after_create);

        // Fire-and-forget meld_post_control_json MUST NOT increment LIVE_ALLOCATIONS!
        let ack_c =
            CString::new(r#"{"type":"frame_ack","display_id":0,"cumulative_bytes":524288}"#)
                .unwrap();
        assert_eq!(
            meld_post_control_json(eng, ser_c.as_ptr(), ack_c.as_ptr()),
            0
        );
        assert_eq!(meld_debug_live_allocations(), after_create);

        assert_eq!(
            meld_send_fast_input_timed(
                eng,
                ser_c.as_ptr(),
                0,
                0,
                0,
                1,
                250.0,
                500.0,
                0.0,
                0.0,
                0.0,
                0.0,
                0,
                0,
                0,
            ),
            0
        );
        assert_eq!(meld_debug_live_allocations(), after_create);

        let (ft1, ft2) = server_rx.recv_timeout(Duration::from_secs(3)).unwrap();
        assert!(
            matches!(
                (ft1, ft2),
                (
                    meld_protocol::FrameType::ControlJson,
                    meld_protocol::FrameType::InputFast
                ) | (
                    meld_protocol::FrameType::InputFast,
                    meld_protocol::FrameType::ControlJson
                )
            )
        );

        meld_engine_destroy(eng);
        assert_eq!(meld_debug_live_allocations(), baseline);
    }

    extern "C" fn capture_control_json_cb(
        user_data: *mut c_void,
        serial_utf8: *const c_char,
        control_json_utf8: *const c_char,
    ) {
        if user_data.is_null() || serial_utf8.is_null() || control_json_utf8.is_null() {
            return;
        }
        let sink = unsafe { &*(user_data as *const Mutex<Vec<(String, String)>>) };
        let ser = unsafe { CStr::from_ptr(serial_utf8).to_string_lossy().into_owned() };
        let js = unsafe { CStr::from_ptr(control_json_utf8).to_string_lossy().into_owned() };
        sink.lock().push((ser, js));
    }

    #[test]
    fn session_disconnect_evicts_dead_session_emits_callback_and_preserves_reconnected_session() {
        let _guard = FFI_TEST_LOCK.lock();
        let baseline = meld_debug_live_allocations();
        let eng = meld_engine_create(37185);
        assert!(!eng.is_null());

        let events: Mutex<Vec<(String, String)>> = Mutex::new(Vec::new());
        meld_register_callbacks(
            eng,
            (&events as *const Mutex<Vec<(String, String)>>) as *mut c_void,
            Some(capture_control_json_cb),
            None,
        );

        let (addr1, drop_tx1) = {
            let engine_ref = unsafe { &*eng };
            let rt = engine_ref.rt.as_ref().unwrap();
            let (tx, rx) = tokio::sync::oneshot::channel::<()>();
            let bound = rt.block_on(async move {
                let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
                let local = listener.local_addr().unwrap();
                tokio::spawn(async move {
                    let (mut sock, _) = listener.accept().await.unwrap();
                    let _hello = meld_protocol::WireFrame::read_from(&mut sock).await.unwrap();
                    let _ = rx.await;
                    drop(sock);
                });
                local
            });
            (bound, tx)
        };

        let ser_c = CString::new("USB_DROP_DEV").unwrap();
        let hp1_c = CString::new(addr1.to_string()).unwrap();
        let conn1_ptr = meld_connect_tcp_endpoint(eng, ser_c.as_ptr(), hp1_c.as_ptr());
        meld_string_free(conn1_ptr);

        // Drop remote socket #1 -> must evict dead session from engine.sessions and emit session_disconnected!
        let _ = drop_tx1.send(());
        let deadline = std::time::Instant::now() + Duration::from_secs(3);
        let mut saw_disconnect = false;
        while std::time::Instant::now() < deadline {
            {
                let guard = events.lock();
                for (ser, js) in guard.iter() {
                    if let Ok(v) = serde_json::from_str::<serde_json::Value>(js) {
                        if v["type"] == "session_disconnected" {
                            assert_eq!(ser, "USB_DROP_DEV");
                            assert_eq!(v["serial"], "USB_DROP_DEV");
                            assert!(!v["reason"].as_str().unwrap_or("").is_empty());
                            saw_disconnect = true;
                            break;
                        }
                    }
                }
            }
            if saw_disconnect {
                break;
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        assert!(saw_disconnect, "expected session_disconnected callback");

        let engine_ref = unsafe { &*eng };
        assert!(
            engine_ref.sessions.read().get("USB_DROP_DEV").is_none(),
            "dead MeldSession must be evicted from engine.sessions"
        );
        let open_c = CString::new(
            r#"{"type":"open_meld_app_display","package_name":"com.coolapk.market","user_id":10,"width":960,"height":1280,"dpi":240,"bitrate_bps":8000000}"#,
        )
        .unwrap();
        assert_eq!(
            meld_post_control_json(eng, ser_c.as_ptr(), open_c.as_ptr()),
            -1,
            "meld_post_control_json must return -1 once dead session is evicted so C# auto-reconnects"
        );

        // Reconnect to a fresh server #2 and verify post_control_json succeeds cleanly (`0`)
        let (addr2, server2_rx) = {
            let rt = engine_ref.rt.as_ref().unwrap();
            let (tx, rx) = std::sync::mpsc::channel();
            let bound = rt.block_on(async move {
                let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
                let local = listener.local_addr().unwrap();
                tokio::spawn(async move {
                    let (mut sock, _) = listener.accept().await.unwrap();
                    let _hello = meld_protocol::WireFrame::read_from(&mut sock).await.unwrap();
                    let cmd = meld_protocol::WireFrame::read_from(&mut sock).await.unwrap();
                    let parsed: ControlMessage = serde_json::from_slice(&cmd.payload).unwrap();
                    let _ = tx.send(parsed);
                });
                local
            });
            (bound, rx)
        };
        let hp2_c = CString::new(addr2.to_string()).unwrap();
        let conn2_ptr = meld_connect_tcp_endpoint(eng, ser_c.as_ptr(), hp2_c.as_ptr());
        meld_string_free(conn2_ptr);

        assert_eq!(
            meld_post_control_json(eng, ser_c.as_ptr(), open_c.as_ptr()),
            0
        );
        match server2_rx.recv_timeout(Duration::from_secs(3)).unwrap() {
            ControlMessage::OpenMeldAppDisplay {
                package_name,
                user_id,
                ..
            } => {
                assert_eq!(package_name, "com.coolapk.market");
                assert_eq!(user_id, 10);
            }
            other => panic!("expected OpenMeldAppDisplay, got {other:?}"),
        }

        meld_register_callbacks(eng, ptr::null_mut(), None, None);
        meld_engine_destroy(eng);
        assert_eq!(meld_debug_live_allocations(), baseline);
    }

    #[test]
    fn adb_devices_tracker_dedup_key_and_payload_format() {
        let dev_unauth = AdbDeviceInfo {
            serial: "R9TX405TZDP".into(),
            state: "unauthorized".into(),
            model: String::new(),
            product: String::new(),
            transport_type: "usb".into(),
        };
        let dev_ready = AdbDeviceInfo {
            serial: "R9TX405TZDP".into(),
            state: "device".into(),
            model: "SM X210".into(),
            product: "gta9pwifi".into(),
            transport_type: "usb".into(),
        };

        let k1 = adb_devices_snapshot_key(std::slice::from_ref(&dev_unauth));
        let k1_dup = adb_devices_snapshot_key(std::slice::from_ref(&dev_unauth));
        let k2 = adb_devices_snapshot_key(std::slice::from_ref(&dev_ready));
        assert_eq!(k1, k1_dup, "identical snapshot must deduplicate");
        assert_ne!(k1, k2, "unauthorized -> device transition must emit");

        let c_json = format_adb_devices_changed_json(std::slice::from_ref(&dev_ready)).unwrap();
        let parsed: serde_json::Value = serde_json::from_str(c_json.to_str().unwrap()).unwrap();
        assert_eq!(parsed["type"], "adb_devices_changed");
        assert_eq!(parsed["devices"][0]["serial"], "R9TX405TZDP");
        assert_eq!(parsed["devices"][0]["state"], "device");
        assert_eq!(parsed["devices"][0]["model"], "SM X210");
        assert_eq!(parsed["devices"][0]["transport_type"], "usb");
    }
}
