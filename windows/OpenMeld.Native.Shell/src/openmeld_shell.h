#pragma once
#include <windows.h>
#include <stdint.h>

#ifdef OPENMELD_SHELL_EXPORTS
#define OM_API extern "C" __declspec(dllexport)
#else
#define OM_API extern "C" __declspec(dllexport)
#endif

// 1. Direct3D 11 + MediaFoundation Hardware H.264 Renderer
OM_API void* om_video_renderer_create(HWND target_hwnd, int initial_width, int initial_height);
OM_API int   om_video_renderer_submit_h264(void* handle, const uint8_t* nal_data, uint32_t nal_len, int64_t pts_us);
OM_API void  om_video_renderer_resize(void* handle, int view_width, int view_height);
OM_API void  om_video_renderer_destroy(void* handle);

// 2. WASAPI Low-Latency Audio Renderer (with mandatory safe low-volume clamp)
OM_API void* om_audio_player_create(uint32_t sample_rate, uint16_t channels, float initial_safe_volume);
OM_API int   om_audio_player_set_volume(void* handle, float volume_0_to_1);
OM_API int   om_audio_player_submit_pcm16(void* handle, const uint8_t* pcm_data, uint32_t byte_len);
OM_API void  om_audio_player_destroy(void* handle);

// 3. Windows File Explorer Navigation Pane & Cloud Files (cldapi.dll) SyncRoot Mount
typedef int (__stdcall *OmFetchRangeCallback)(
    const wchar_t* relative_path,
    uint64_t offset,
    uint32_t length,
    uint8_t* out_buffer,
    uint32_t* out_read);

OM_API void* om_cf_mount_device(
    const wchar_t* device_id,
    const wchar_t* display_name,
    const wchar_t* local_root_path,
    OmFetchRangeCallback fetch_callback);
OM_API int   om_cf_create_placeholder(
    const wchar_t* local_root_path,
    const wchar_t* relative_name,
    int is_directory,
    uint64_t file_size,
    int64_t modified_unix_ms);
OM_API void  om_cf_unmount_device(void* mount_handle);

// 4. Native Win32 IMM32 Cursor-Following IME, DWM Mica/Acrylic Chrome & Virtual Camera Probe
OM_API void  om_ime_set_caret_pos(HWND hwnd, int caret_x, int caret_y, int caret_height);
OM_API void  om_window_apply_fluent_chrome(HWND hwnd, int dark_mode);
OM_API void* om_vcam_start(const wchar_t* friendly_name);
OM_API void  om_vcam_stop(void* vcam_handle);
