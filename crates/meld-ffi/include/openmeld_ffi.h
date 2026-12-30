#pragma once
/*
 * Canonical C99 / Swift / C++ FFI Header for OpenMeld Core (`crates/meld-ffi`, v0.7.2+)
 *
 * Linked library:
 *   - macOS:   libmeld_ffi.dylib (universal arm64 + x86_64)
 *   - Windows: meld_ffi.dll
 *   - Linux:   libmeld_ffi.so
 *
 * Memory Ownership Rules:
 *   1. Every `char*` returned by `meld_*` MUST be freed via `meld_string_free(ptr)`.
 *   2. Every `out_ptr` buffer returned by `meld_fs_read_range` MUST be freed via
 *      `meld_buffer_free(out_ptr, out_len)`.
 *   3. Hot-path fire-and-forget functions (`meld_post_control_json`, `meld_send_fast_input*`,
 *      `meld_send_call_audio_uplink`) allocate zero heap return strings and return `0` on
 *      success or `-1` when no active session exists for `serial` (trigger auto-reconnect).
 */

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct MeldEngine MeldEngine;

/* FrameType discriminants delivered to OnBinaryFrameCallback */
enum MeldFrameType {
    MELD_FRAME_CONTROL_JSON   = 0x01,
    MELD_FRAME_VIDEO_H264     = 0x02, /* 17-byte BE VideoFrameHeader + Annex-B H.264 NALs */
    MELD_FRAME_AUDIO_PCM      = 0x03, /* 14-byte BE AudioFrameHeader + 48kHz stereo PCM16LE */
    MELD_FRAME_INPUT_FAST     = 0x04, /* 43-byte BE FastInputEvent */
    MELD_FRAME_FILE_CHUNK     = 0x05,
    MELD_FRAME_CAMERA_H264    = 0x06, /* 17-byte BE VideoFrameHeader + Camera2 Annex-B H.264 */
    MELD_FRAME_WIDGET_FRAME   = 0x07, /* [widget_id:i32_be][png_bytes...] */
    MELD_FRAME_PING           = 0x08,
    MELD_FRAME_PONG           = 0x09,
    MELD_FRAME_CALL_AUDIO_PCM = 0x0A  /* 9-byte BE CallAudioFrameHeader + 16kHz mono PCM16LE */
};

typedef void (*OnControlJsonCallback)(
    void* user_data,
    const char* serial_utf8,
    const char* control_json_utf8);

typedef void (*OnBinaryFrameCallback)(
    void* user_data,
    const char* serial_utf8,
    uint8_t frame_type,
    const uint8_t* data_ptr,
    size_t data_len);

/* Lifecycle & Allocation Leak Auditing */
MeldEngine* meld_engine_create(uint16_t ipc_port);
void        meld_engine_destroy(MeldEngine* handle);
void        meld_string_free(char* ptr);
void        meld_buffer_free(uint8_t* ptr, size_t len);
int64_t     meld_debug_live_allocations(void);

void meld_register_callbacks(
    MeldEngine* handle,
    void* user_data,
    OnControlJsonCallback on_control,
    OnBinaryFrameCallback on_binary);

/* ADB Discovery, Wireless Pairing, ConnectCode (12-char Base32 + Luhn-mod-32) & Audio Safety */
char* meld_list_adb_devices_json(MeldEngine* handle);
char* meld_pair_wireless_adb(MeldEngine* handle, const char* host_port, const char* code);
char* meld_connect_wireless_adb(MeldEngine* handle, const char* host_port);
char* meld_generate_wireless_adb_qr_json(MeldEngine* handle);
char* meld_generate_connect_code_json(uint16_t version_code);
char* meld_validate_connect_code_json(const char* code_utf8);
char* meld_enforce_safe_min_volume(MeldEngine* handle, const char* serial);

/* Session Bootstrap & File Manager SyncRoot Registration */
char* meld_connect_usb_device(
    MeldEngine* handle,
    const char* serial,
    const char* dex_path,
    const char* apk_path);

char* meld_connect_tcp_endpoint(
    MeldEngine* handle,
    const char* serial_label,
    const char* host_port);

int meld_set_mounted_sync_root(
    MeldEngine* handle,
    const char* serial,
    const char* mount_path);

/* Control Plane Dispatch (`meld_post_control_json` = zero-alloc hot path; returns 0 or -1) */
int   meld_post_control_json(MeldEngine* handle, const char* serial, const char* control_json);
char* meld_send_control_json(MeldEngine* handle, const char* serial, const char* control_json);
int   meld_set_mcp_paused(MeldEngine* handle, const char* serial, int paused);

/* Zero-Allocation 50-Byte Atomic Wire Fast Input (`InputFast = 0x04`) */
int meld_send_fast_input_timed(
    MeldEngine* handle,
    const char* serial,
    uint8_t kind,
    int32_t display_id,
    uint8_t action,
    uint8_t pointer_count,
    float x1,
    float y1,
    float x2,
    float y2,
    float scroll_x,
    float scroll_y,
    int32_t keycode,
    int32_t meta_state,
    uint32_t timing_us);

int meld_send_fast_input(
    MeldEngine* handle,
    const char* serial,
    uint8_t kind,
    int32_t display_id,
    uint8_t action,
    uint8_t pointer_count,
    float x1,
    float y1,
    float x2,
    float y2,
    float scroll_x,
    float scroll_y,
    int32_t keycode,
    int32_t meta_state);

/* Direct 16 kHz Mono PCM16LE Telephony Voice Uplink & Universal Clipboard */
int meld_send_call_audio_uplink(
    MeldEngine* handle,
    const char* serial,
    const uint8_t* pcm16le_ptr,
    size_t pcm_len);

int meld_set_clipboard(
    MeldEngine* handle,
    const char* serial,
    const char* mime,
    const char* text_utf8,
    const char* image_png_b64);

/* Streaming VFS (Finder FileProvider / Explorer Cloud Files) & APK/XAPK/APKS/APKM Bundles */
char* meld_fs_list_dir_json(MeldEngine* handle, const char* serial, const char* remote_path);

int meld_fs_read_range(
    MeldEngine* handle,
    const char* serial,
    const char* remote_path,
    uint64_t offset,
    uint32_t length,
    uint8_t** out_ptr,
    size_t* out_len);

int meld_fs_write_file(
    MeldEngine* handle,
    const char* serial,
    const char* remote_path,
    const uint8_t* data_ptr,
    size_t data_len);

char* meld_inspect_package_json(const char* package_path);
char* meld_install_package_json(MeldEngine* handle, const char* serial, const char* package_path);

/* Embedded Zero-Install Web Desktop Host */
char* meld_start_web_host(MeldEngine* handle, uint16_t port, const char* web_root_dir);
char* meld_rotate_web_host_code_json(MeldEngine* handle);
int   meld_stop_web_host(MeldEngine* handle);

#ifdef __cplusplus
}
#endif
