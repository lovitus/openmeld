#pragma once
#include <windows.h>
#include <stdint.h>

#define OM_API extern "C" __declspec(dllexport)

// Surface Event Types emitted directly from the native Win32 WndProc & D3D11/MFT pipeline
enum OmSurfaceEventType : int32_t {
    OM_SURFACE_EVENT_FAST_INPUT         = 1, // touch / hover / scroll / pinch / key
    OM_SURFACE_EVENT_IME_COMPOSING      = 2, // text_utf16 holds live IME composition string (L"" when ended)
    OM_SURFACE_EVENT_IME_COMMIT         = 3, // text_utf16 holds committed ASCII / Chinese / Emoji string
    OM_SURFACE_EVENT_PASTE_REQUEST      = 4, // Ctrl+V pressed -> sync PC clipboard & paste
    OM_SURFACE_EVENT_RESOLUTION_CHANGED = 5, // x1 = visible video W, y1 = visible video H
    OM_SURFACE_EVENT_SYNC_FRAME_NEEDED  = 6, // MFT decode recovery requests IDR keyframe
    OM_SURFACE_EVENT_LUMA_UPDATED       = 7, // x1 = averageTopBarLuma (0.0..1.0) sampled every 600ms
};

typedef void (__stdcall *OmSurfaceEventCallback)(
    int32_t event_type,
    int32_t kind,
    int32_t action,
    int32_t pointer_count,
    float x1,
    float y1,
    float x2,
    float y2,
    float scroll_x,
    float scroll_y,
    int32_t keycode,
    int32_t meta_state,
    const wchar_t* text_utf16);

// 1. Interactive Win32 Surface + Aspect-Ratio Preserving D3D11VA + MediaFoundation Hardware H.264 Renderer
OM_API void*    om_surface_create(
    HWND parent_hwnd,
    int initial_width,
    int initial_height,
    OmSurfaceEventCallback event_cb);
OM_API HWND     om_surface_get_hwnd(void* handle);
OM_API int      om_surface_submit_h264(void* handle, const uint8_t* nal_data, uint32_t nal_len, int64_t pts_us);
OM_API void     om_surface_set_stream_size(void* handle, int stream_width, int stream_height);
OM_API void     om_surface_resize(void* handle, int view_width, int view_height);
OM_API void     om_surface_set_android_caret(void* handle, float android_x, float android_y, float android_h);
OM_API int      om_surface_capture_bgra(void* handle, uint8_t* out_bgra, uint32_t capacity, int32_t* out_w, int32_t* out_h);
OM_API uint32_t om_surface_get_last_timing_us(void* handle);
OM_API void     om_surface_set_right_click_mode(void* handle, int mode);
OM_API void     om_surface_get_video_rect(void* handle, float* out_x, float* out_y, float* out_w, float* out_h);
OM_API void     om_surface_hold_presentation(void* handle, int hold);
OM_API void     om_surface_set_pc_keyboard_mode(void* handle, int pc_ime_enabled);
OM_API void     om_surface_destroy(void* handle);

// Legacy aliases kept for standalone camera preview surface
OM_API void* om_video_renderer_create(HWND target_hwnd, int initial_width, int initial_height);
OM_API int   om_video_renderer_submit_h264(void* handle, const uint8_t* nal_data, uint32_t nal_len, int64_t pts_us);
OM_API void  om_video_renderer_resize(void* handle, int view_width, int view_height);
OM_API void  om_video_renderer_destroy(void* handle);

// 2. WASAPI Pro-Audio Low-Latency Renderer (2s idle auto-release + mandatory 0.02f safe initial volume clamp)
OM_API void* om_audio_player_create(uint32_t sample_rate, uint16_t channels, float initial_safe_volume);
OM_API int   om_audio_player_set_volume(void* handle, float volume_0_to_1);
OM_API int   om_audio_player_submit_pcm16(void* handle, const uint8_t* pcm_data, uint32_t byte_len);
OM_API void  om_audio_player_destroy(void* handle);

// 2b. Full-Duplex 16 kHz WASAPI Communications Call Audio Engine (mandatory 0.02f safe initial volume clamp)
typedef void (__stdcall *OmCallUplinkCallback)(const uint8_t* pcm16le_640b, uint32_t byte_len);
OM_API void* om_call_audio_create(OmCallUplinkCallback uplink_cb, float initial_safe_volume);
OM_API int   om_call_audio_submit_downlink_pcm16(void* handle, const uint8_t* pcm_data, uint32_t byte_len);
OM_API void  om_call_audio_set_mute(void* handle, int muted);
OM_API int   om_call_audio_set_volume(void* handle, float volume_0_to_1);
OM_API void  om_call_audio_destroy(void* handle);

// 3. Recursive Windows File Explorer Navigation Pane & Cloud Files (cldapi.dll) SyncRoot Mount
typedef int (__stdcall *OmFetchRangeCallback)(
    const wchar_t* relative_path,
    uint64_t offset,
    uint32_t length,
    uint8_t* out_buffer,
    uint32_t* out_read);

// Populates directory entries when Windows Explorer expands ANY folder at ANY depth.
// Format returned into out_table_utf16: tab/newline table "name\tis_dir(0|1)\tsize\tmodified_ms\n..."
typedef int (__stdcall *OmFetchDirEntriesCallback)(
    const wchar_t* relative_dir_path,
    wchar_t* out_table_utf16,
    uint32_t max_chars);

OM_API void* om_cf_mount_device_v2(
    const wchar_t* device_id,
    const wchar_t* display_name,
    const wchar_t* local_root_path,
    OmFetchRangeCallback fetch_data_cb,
    OmFetchDirEntriesCallback fetch_dir_cb);

OM_API int   om_cf_create_placeholder(
    const wchar_t* local_dir_path,
    const wchar_t* relative_name,
    int is_directory,
    uint64_t file_size,
    int64_t modified_unix_ms);
OM_API int   om_cf_enable_dir_population(const wchar_t* local_dir_path);
OM_API int   om_cf_dehydrate_placeholder(const wchar_t* local_file_path);
OM_API void  om_cf_unmount_device(void* mount_handle);

// 4. Native Win32 IMM32 Cursor-Following IME, DWM Mica/Acrylic Chrome, Desktop DefView & Virtual Camera Probe
OM_API void  om_ime_set_caret_pos(HWND hwnd, int caret_x, int caret_y, int caret_height);
OM_API void  om_window_apply_fluent_chrome(HWND hwnd, int dark_mode);
OM_API HWND  om_desktop_find_shelldll_defview(void);
OM_API void* om_vcam_start(const wchar_t* friendly_name);
OM_API void  om_vcam_stop(void* vcam_handle);
