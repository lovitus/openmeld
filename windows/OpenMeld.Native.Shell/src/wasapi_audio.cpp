#include "openmeld_shell.h"
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <audiopolicy.h>
#include <wrl/client.h>
#include <mutex>
#include <algorithm>

using Microsoft::WRL::ComPtr;

namespace {

struct WasapiAudioPlayer {
    std::mutex mtx;
    ComPtr<IMMDevice> device;
    ComPtr<IAudioClient> audioClient;
    ComPtr<IAudioRenderClient> renderClient;
    ComPtr<ISimpleAudioVolume> volumeControl;
    UINT32 bufferFrameCount = 0;
    uint16_t channels = 2;
    uint16_t bytesPerFrame = 4;

    bool Init(uint32_t sampleRate, uint16_t ch, float initialSafeVolume) {
        CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        channels = ch > 0 ? ch : 2;
        bytesPerFrame = channels * 2; // PCM16LE

        ComPtr<IMMDeviceEnumerator> enumerator;
        HRESULT hr = CoCreateInstance(
            __uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator));
        if (FAILED(hr)) return false;

        if (FAILED(enumerator->GetDefaultAudioEndpoint(eRender, eConsole, &device))) return false;
        if (FAILED(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, &audioClient))) return false;

        WAVEFORMATEX wfx{};
        wfx.wFormatTag = WAVE_FORMAT_PCM;
        wfx.nChannels = channels;
        wfx.nSamplesPerSec = sampleRate > 0 ? sampleRate : 48000;
        wfx.wBitsPerSample = 16;
        wfx.nBlockAlign = bytesPerFrame;
        wfx.nAvgBytesPerSec = wfx.nSamplesPerSec * wfx.nBlockAlign;

        DWORD streamFlags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        REFERENCE_TIME hnsBuffer = 60 * 10000; // 60ms low-latency buffer
        hr = audioClient->Initialize(AUDCLNT_SHAREMODE_SHARED, streamFlags, hnsBuffer, 0, &wfx, nullptr);
        if (FAILED(hr)) return false;

        if (FAILED(audioClient->GetBufferSize(&bufferFrameCount))) return false;
        if (FAILED(audioClient->GetService(IID_PPV_ARGS(&renderClient)))) return false;
        audioClient->GetService(IID_PPV_ARGS(&volumeControl));

        // Mandatory safety guard: clamp initial audio session volume (default 2% = 0.02f)
        float clamped = std::clamp(initialSafeVolume, 0.0f, 1.0f);
        if (volumeControl) {
            volumeControl->SetMasterVolume(clamped, nullptr);
        }

        return SUCCEEDED(audioClient->Start());
    }

    int SetVolume(float vol) {
        std::lock_guard<std::mutex> lk(mtx);
        if (!volumeControl) return -1;
        float clamped = std::clamp(vol, 0.0f, 1.0f);
        return SUCCEEDED(volumeControl->SetMasterVolume(clamped, nullptr)) ? 0 : -1;
    }

    int SubmitPcm16(const uint8_t* pcm, uint32_t byteLen) {
        std::lock_guard<std::mutex> lk(mtx);
        if (!audioClient || !renderClient || !pcm || byteLen < bytesPerFrame) return -1;

        UINT32 padding = 0;
        if (FAILED(audioClient->GetCurrentPadding(&padding))) return -1;
        UINT32 availFrames = (bufferFrameCount > padding) ? (bufferFrameCount - padding) : 0;
        UINT32 inFrames = byteLen / bytesPerFrame;
        UINT32 writeFrames = std::min(availFrames, inFrames);
        if (writeFrames == 0) return 0;

        BYTE* dst = nullptr;
        if (FAILED(renderClient->GetBuffer(writeFrames, &dst))) return -1;
        memcpy(dst, pcm, writeFrames * bytesPerFrame);
        renderClient->ReleaseBuffer(writeFrames, 0);
        return static_cast<int>(writeFrames);
    }

    ~WasapiAudioPlayer() {
        if (audioClient) {
            audioClient->Stop();
        }
    }
};

} // namespace

OM_API void* om_audio_player_create(uint32_t sample_rate, uint16_t channels, float initial_safe_volume) {
    auto* p = new WasapiAudioPlayer();
    if (!p->Init(sample_rate, channels, initial_safe_volume)) {
        delete p;
        return nullptr;
    }
    return p;
}

OM_API int om_audio_player_set_volume(void* handle, float volume_0_to_1) {
    if (!handle) return -1;
    return static_cast<WasapiAudioPlayer*>(handle)->SetVolume(volume_0_to_1);
}

OM_API int om_audio_player_submit_pcm16(void* handle, const uint8_t* pcm_data, uint32_t byte_len) {
    if (!handle) return -1;
    return static_cast<WasapiAudioPlayer*>(handle)->SubmitPcm16(pcm_data, byte_len);
}

OM_API void om_audio_player_destroy(void* handle) {
    if (!handle) return;
    delete static_cast<WasapiAudioPlayer*>(handle);
}
