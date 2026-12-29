#include "openmeld_shell.h"
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <audiopolicy.h>
#include <audiosessiontypes.h>
#include <avrt.h>
#include <wrl/client.h>
#include <atomic>
#include <climits>
#include <cmath>
#include <cstring>
#include <deque>
#include <mutex>
#include <thread>
#include <vector>
#include <algorithm>

using Microsoft::WRL::ComPtr;

namespace {

// Mandatory OpenMeld safety rule: initial WASAPI render volume MUST be clamped to <= 2% (0.02f).
static constexpr float kMandatoryInitialSafeVolumeCap = 0.02f;

// COM IMMNotificationClient for live default audio endpoint hot-swap (1:1 AudioPlayer.OnDefaultDeviceChanged)
class EndpointChangeNotificationClient final : public IMMNotificationClient {
public:
    EndpointChangeNotificationClient(
        std::atomic<bool>* changedFlag,
        HANDLE wakeEvent,
        bool watchCommunicationsCapture,
        std::atomic<bool>* activeStreamGate = nullptr)
        : changedFlag_(changedFlag),
          wakeEvent_(wakeEvent),
          watchCommCapture_(watchCommunicationsCapture),
          activeStreamGate_(activeStreamGate) {}

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override {
        if (!ppvObject) return E_POINTER;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(IMMNotificationClient)) {
            *ppvObject = static_cast<IMMNotificationClient*>(this);
            AddRef();
            return S_OK;
        }
        *ppvObject = nullptr;
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return ++refCount_;
    }

    ULONG STDMETHODCALLTYPE Release() override {
        ULONG next = --refCount_;
        if (next == 0u) {
            delete this;
        }
        return next;
    }

    HRESULT STDMETHODCALLTYPE OnDeviceStateChanged(LPCWSTR /*pwstrDeviceId*/, DWORD /*dwNewState*/) override {
        if (watchCommCapture_) {
            if (changedFlag_) changedFlag_->store(true, std::memory_order_release);
            if (wakeEvent_) SetEvent(wakeEvent_);
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE OnDeviceAdded(LPCWSTR /*pwstrDeviceId*/) override {
        if (watchCommCapture_) {
            if (changedFlag_) changedFlag_->store(true, std::memory_order_release);
            if (wakeEvent_) SetEvent(wakeEvent_);
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE OnDeviceRemoved(LPCWSTR /*pwstrDeviceId*/) override {
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE OnDefaultDeviceChanged(EDataFlow flow, ERole role, LPCWSTR /*pwstrDefaultDeviceId*/) override {
        bool relevant = false;
        if (!watchCommCapture_) {
            relevant = (flow == eRender) && (role == eConsole || role == eMultimedia);
        } else {
            relevant = (flow == eRender || flow == eCapture) && (role == eCommunications || role == eConsole);
        }
        if (relevant) {
            if (changedFlag_) {
                changedFlag_->store(true, std::memory_order_release);
            }
            if (wakeEvent_ && (!activeStreamGate_ || activeStreamGate_->load(std::memory_order_acquire))) {
                SetEvent(wakeEvent_);
            }
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE OnPropertyValueChanged(LPCWSTR /*pwstrDeviceId*/, const PROPERTYKEY /*key*/) override {
        return S_OK;
    }

private:
    ~EndpointChangeNotificationClient() = default;

    std::atomic<ULONG> refCount_{ 1u };
    std::atomic<bool>* changedFlag_ = nullptr;
    HANDLE wakeEvent_ = nullptr;
    bool watchCommCapture_ = false;
    std::atomic<bool>* activeStreamGate_ = nullptr;
};

// ============================================================================
// 1. System Audio Player (Pro-Audio thread + 120ms prime + 2s idle auto-release + endpoint hot-swap)
// ============================================================================
struct WasapiAudioPlayer {
    static constexpr uint32_t kMaxRingBufferBytes = 256u * 1024u; // Strict <= 256 KiB cap

    uint32_t sampleRate = 48000;
    uint16_t channels = 2;
    uint16_t bytesPerFrame = 4;
    uint32_t primeBytes = (48000 * 120 / 1000) * 4; // 120 ms prime depth (1:1 AudioPlayer.StartBuffer)
    uint32_t maxQueuedBytes = 48000 * 4 * 4 / 10;    // ~400 ms bounded cap (~75 KiB @ 48 kHz stereo)

    std::atomic<float> targetVolume{ kMandatoryInitialSafeVolumeCap };
    std::atomic<bool> volumeDirty{ false };
    std::atomic<bool> endpointChanged{ false };
    std::atomic<bool> streamOpen{ false };

    std::mutex queueMtx;
    std::vector<uint8_t> ringBuf;
    size_t ringHead = 0;
    size_t queuedBytes = 0;
    bool buffering = true;
    ULONGLONG firstBufferedTickMs = 0;

    HANDLE stopEvent = nullptr;
    HANDLE wakeEvent = nullptr;
    HANDLE renderEvent = nullptr;
    std::thread renderThread;

    bool Init(uint32_t rate, uint16_t ch, float initialSafeVolume) {
        sampleRate = (rate > 0u) ? rate : 48000u;
        channels = (ch > 0u) ? ch : 2u;
        bytesPerFrame = static_cast<uint16_t>(channels * 2u); // PCM16LE
        uint32_t alignedHardCap = (kMaxRingBufferBytes / bytesPerFrame) * bytesPerFrame;
        if (alignedHardCap < static_cast<uint32_t>(bytesPerFrame * 2u)) {
            alignedHardCap = static_cast<uint32_t>(bytesPerFrame * 2u);
        }

        // Exact 120 ms prime depth (1:1 AudioPlayer.StartBuffer = 120ms), bounded cleanly within <= 256 KiB cap
        uint32_t primeFrames = (std::max)(
            1u,
            static_cast<uint32_t>((static_cast<uint64_t>(sampleRate) * 120ULL) / 1000ULL));
        primeBytes = (std::min)(primeFrames * bytesPerFrame, alignedHardCap / 2u);
        primeBytes = (std::max)(static_cast<uint32_t>(bytesPerFrame), (primeBytes / bytesPerFrame) * bytesPerFrame);

        // ~400 ms max buffered backlog (75 KiB @ 48kHz stereo, strictly <= 256 KiB; allocated lazily on first SubmitPcm16)
        uint32_t desiredMax = (std::max)(
            primeBytes * 3u,
            static_cast<uint32_t>((static_cast<uint64_t>(sampleRate) * bytesPerFrame * 4ULL) / 10ULL));
        maxQueuedBytes = (std::min)(desiredMax, alignedHardCap);
        maxQueuedBytes = (std::max)(primeBytes, (maxQueuedBytes / bytesPerFrame) * bytesPerFrame);
        ringHead = 0;
        queuedBytes = 0;

        float safeInit = (std::isnan(initialSafeVolume) || initialSafeVolume < 0.0f)
            ? kMandatoryInitialSafeVolumeCap
            : std::clamp(initialSafeVolume, 0.0f, kMandatoryInitialSafeVolumeCap);
        targetVolume.store(safeInit, std::memory_order_release);

        stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        wakeEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        renderEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!stopEvent || !wakeEvent || !renderEvent) {
            CleanupHandles();
            return false;
        }

        renderThread = std::thread([this]() { RenderThreadMain(); });
        return true;
    }

    int SetVolume(float vol) {
        if (std::isnan(vol)) return -1;
        float clamped = std::clamp(vol, 0.0f, 1.0f);
        targetVolume.store(clamped, std::memory_order_release);
        volumeDirty.store(true, std::memory_order_release);
        // Only wake the render thread if a WASAPI session is actively open; idle thread stays in INFINITE sleep!
        if (wakeEvent && streamOpen.load(std::memory_order_acquire)) {
            SetEvent(wakeEvent);
        }
        return 0;
    }

    int SubmitPcm16(const uint8_t* pcm, uint32_t byteLen) {
        if (!pcm || byteLen < bytesPerFrame) return -1;
        uint32_t alignedBytes = (byteLen / bytesPerFrame) * bytesPerFrame;
        if (alignedBytes == 0u) return 0;

        {
            std::lock_guard<std::mutex> lk(queueMtx);
            if (ringBuf.empty()) {
                if (maxQueuedBytes == 0u) return -1;
                ringBuf.assign(maxQueuedBytes, 0u);
            }
            const size_t cap = ringBuf.size();
            if (cap == 0u) return -1;
            bool wasEmpty = (queuedBytes == 0u);

            const uint8_t* src = pcm;
            size_t toWrite = alignedBytes;
            if (toWrite > cap) {
                size_t skip = ((toWrite - cap) / bytesPerFrame) * bytesPerFrame;
                src += skip;
                toWrite -= skip;
            }
            if (queuedBytes + toWrite > cap) {
                size_t drop = (queuedBytes + toWrite) - cap;
                ringHead = (ringHead + drop) % cap;
                queuedBytes -= drop;
            }

            size_t tail = (ringHead + queuedBytes) % cap;
            size_t firstPart = (std::min)(toWrite, cap - tail);
            std::memcpy(ringBuf.data() + tail, src, firstPart);
            if (toWrite > firstPart) {
                std::memcpy(ringBuf.data(), src + firstPart, toWrite - firstPart);
            }
            queuedBytes += toWrite;

            if (wasEmpty || firstBufferedTickMs == 0ULL) {
                firstBufferedTickMs = GetTickCount64();
            }
        }
        if (wakeEvent) SetEvent(wakeEvent);
        return static_cast<int>(alignedBytes / bytesPerFrame);
    }

    bool HasQueuedPcm() {
        std::lock_guard<std::mutex> lk(queueMtx);
        return queuedBytes >= bytesPerFrame;
    }

    // Returns INFINITE (0.00% CPU, 0 timer ticks/sec) whenever no PCM packets are queued!
    DWORD ComputeIdleWaitTimeoutMs() {
        std::lock_guard<std::mutex> lk(queueMtx);
        if (queuedBytes < bytesPerFrame) {
            return INFINITE;
        }
        if (queuedBytes >= primeBytes || firstBufferedTickMs == 0ULL) {
            return 0u;
        }
        ULONGLONG elapsed = GetTickCount64() - firstBufferedTickMs;
        if (elapsed >= 140ULL) {
            return 0u;
        }
        return static_cast<DWORD>(140ULL - elapsed);
    }

    bool IsPrimedToOpen() {
        std::lock_guard<std::mutex> lk(queueMtx);
        if (queuedBytes >= primeBytes) {
            return true;
        }
        if (queuedBytes >= bytesPerFrame && firstBufferedTickMs != 0ULL
            && (GetTickCount64() - firstBufferedTickMs >= 140ULL)) {
            return true;
        }
        return false;
    }

    void ClearQueue(bool releaseIdleMemory = false) {
        std::lock_guard<std::mutex> lk(queueMtx);
        ringHead = 0;
        queuedBytes = 0;
        buffering = true;
        firstBufferedTickMs = 0;
        if (releaseIdleMemory && !ringBuf.empty()) {
            std::vector<uint8_t>().swap(ringBuf);
        }
    }

    uint32_t DequeueBytes(uint8_t* dst, uint32_t maxBytes) {
        uint32_t written = 0;
        {
            std::lock_guard<std::mutex> lk(queueMtx);
            const size_t cap = ringBuf.size();
            if (buffering) {
                bool ready = (queuedBytes >= primeBytes)
                    || (queuedBytes >= bytesPerFrame && firstBufferedTickMs != 0ULL
                        && (GetTickCount64() - firstBufferedTickMs >= 140ULL));
                if (!ready || cap == 0u) {
                    std::memset(dst, 0, maxBytes);
                    return 0u;
                }
                buffering = false;
            }
            size_t take = (std::min)(queuedBytes, static_cast<size_t>(maxBytes));
            if (take > 0u && cap > 0u) {
                size_t firstPart = (std::min)(take, cap - ringHead);
                std::memcpy(dst, ringBuf.data() + ringHead, firstPart);
                if (take > firstPart) {
                    std::memcpy(dst + firstPart, ringBuf.data(), take - firstPart);
                }
                ringHead = (ringHead + take) % cap;
                queuedBytes -= take;
                written = static_cast<uint32_t>(take);
            }
            if (written < maxBytes) {
                // Re-arm 120ms prime cushion on underrun (1:1 AudioPlayer.Dequeue)
                buffering = true;
                firstBufferedTickMs = (queuedBytes > 0u) ? GetTickCount64() : 0ULL;
            }
        }
        if (written < maxBytes) {
            std::memset(dst + written, 0, maxBytes - written);
        }
        return written;
    }

    struct OpenRenderSession {
        ComPtr<IMMDevice> device;
        ComPtr<IAudioClient> client;
        ComPtr<IAudioRenderClient> render;
        ComPtr<ISimpleAudioVolume> volume;
        UINT32 bufferFrames = 0;
        bool eventDriven = false;

        void Close() {
            if (client) {
                client->Stop();
            }
            volume.Reset();
            render.Reset();
            client.Reset();
            device.Reset();
            bufferFrames = 0;
            eventDriven = false;
        }
    };

    bool OpenWasapiStream(OpenRenderSession& out) {
        out.Close();

        ComPtr<IMMDeviceEnumerator> enumerator;
        HRESULT hr = CoCreateInstance(
            __uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator));
        if (FAILED(hr) || !enumerator) return false;

        if (FAILED(enumerator->GetDefaultAudioEndpoint(eRender, eConsole, &out.device)) || !out.device) {
            return false;
        }
        ComPtr<IAudioClient2> client2;
        if (SUCCEEDED(out.device->Activate(__uuidof(IAudioClient2), CLSCTX_ALL, nullptr, &client2)) && client2) {
            AudioClientProperties props{};
            props.cbSize = sizeof(AudioClientProperties);
            props.bIsOffload = FALSE;
            props.eCategory = AudioCategory_Media;
            props.Options = AUDCLNT_STREAMOPTIONS_NONE;
            client2->SetClientProperties(&props);
            out.client = client2;
        } else if (FAILED(out.device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, &out.client)) || !out.client) {
            out.Close();
            return false;
        }

        WAVEFORMATEX wfx{};
        wfx.wFormatTag = WAVE_FORMAT_PCM;
        wfx.nChannels = channels;
        wfx.nSamplesPerSec = sampleRate;
        wfx.wBitsPerSample = 16;
        wfx.nBlockAlign = bytesPerFrame;
        wfx.nAvgBytesPerSec = sampleRate * bytesPerFrame;
        wfx.cbSize = 0;

        DWORD baseFlags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        DWORD eventFlags = baseFlags | AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_NOPERSIST;
        hr = out.client->Initialize(AUDCLNT_SHAREMODE_SHARED, eventFlags, 0, 0, &wfx, nullptr);
        if (FAILED(hr)) {
            hr = out.client->Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                baseFlags | AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                0, 0, &wfx, nullptr);
        }
        if (SUCCEEDED(hr)) {
            ResetEvent(renderEvent);
            if (SUCCEEDED(out.client->SetEventHandle(renderEvent))) {
                out.eventDriven = true;
            } else {
                out.Close();
                return false;
            }
        } else {
            REFERENCE_TIME hnsBuffer = 60 * 10000; // 60 ms fallback for drivers without event-callback SRC
            hr = out.client->Initialize(AUDCLNT_SHAREMODE_SHARED, baseFlags, hnsBuffer, 0, &wfx, nullptr);
            if (FAILED(hr)) {
                out.Close();
                return false;
            }
            out.eventDriven = false;
        }

        if (FAILED(out.client->GetBufferSize(&out.bufferFrames)) || out.bufferFrames == 0) {
            out.Close();
            return false;
        }
        if (FAILED(out.client->GetService(IID_PPV_ARGS(&out.render))) || !out.render) {
            out.Close();
            return false;
        }
        out.client->GetService(IID_PPV_ARGS(&out.volume));

        // CRITICAL SAFETY: Apply clamped volume BEFORE starting the WASAPI stream!
        if (out.volume) {
            out.volume->SetMasterVolume(std::clamp(targetVolume.load(), 0.0f, 1.0f), nullptr);
        }
        volumeDirty.store(false);
        return true;
    }

    // Returns: 0 = ok, 1 = 2s idle threshold reached (release stream), -1 = WASAPI error / invalidated
    int FillRenderBuffer(OpenRenderSession& sess, uint64_t& silentFrames) {
        if (!sess.client || !sess.render) return -1;

        if (volumeDirty.exchange(false) && sess.volume) {
            sess.volume->SetMasterVolume(std::clamp(targetVolume.load(), 0.0f, 1.0f), nullptr);
        }

        UINT32 padding = 0;
        if (FAILED(sess.client->GetCurrentPadding(&padding))) return -1;
        UINT32 availFrames = (sess.bufferFrames > padding) ? (sess.bufferFrames - padding) : 0u;
        if (availFrames == 0u) return 0;

        BYTE* dst = nullptr;
        if (FAILED(sess.render->GetBuffer(availFrames, &dst)) || !dst) return -1;
        uint32_t realBytes = DequeueBytes(dst, availFrames * bytesPerFrame);
        if (FAILED(sess.render->ReleaseBuffer(availFrames, 0))) return -1;

        if (realBytes > 0u) {
            silentFrames = 0;
        } else {
            silentFrames += availFrames;
        }

        // Auto-close WASAPI render stream after 2 seconds of continuous silence!
        uint64_t idleThresholdFrames = static_cast<uint64_t>(sampleRate) * 2ULL;
        if (silentFrames >= idleThresholdFrames && !HasQueuedPcm()) {
            return 1;
        }
        return 0;
    }

    void RenderThreadMain() {
        HRESULT hrCo = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        DWORD mmcssTaskIndex = 0;
        HANDLE mmcssHandle = AvSetMmThreadCharacteristicsW(L"Pro Audio", &mmcssTaskIndex);

        ComPtr<IMMDeviceEnumerator> notifyEnumerator;
        EndpointChangeNotificationClient* notifyClient = nullptr;
        bool notifyRegistered = false;
        if (SUCCEEDED(CoCreateInstance(
                __uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&notifyEnumerator)))
            && notifyEnumerator) {
            notifyClient = new EndpointChangeNotificationClient(
                &endpointChanged, wakeEvent, /*watchCommunicationsCapture=*/false, &streamOpen);
            if (SUCCEEDED(notifyEnumerator->RegisterEndpointNotificationCallback(notifyClient))) {
                notifyRegistered = true;
            }
        }

        OpenRenderSession sess{};
        bool streamActive = false;
        uint64_t silentFrames = 0;

        while (true) {
            if (!streamActive) {
                HANDLE idleHandles[2] = { stopEvent, wakeEvent };
                DWORD idleTimeoutMs = ComputeIdleWaitTimeoutMs();
                DWORD waitRc = WaitForMultipleObjects(2, idleHandles, FALSE, idleTimeoutMs);
                if (waitRc == WAIT_OBJECT_0) break;

                endpointChanged.store(false, std::memory_order_release);
                if (!IsPrimedToOpen()) {
                    continue;
                }

                if (OpenWasapiStream(sess)) {
                    silentFrames = 0;
                    int fillRc = FillRenderBuffer(sess, silentFrames);
                    if (fillRc >= 0 && SUCCEEDED(sess.client->Start())) {
                        streamActive = true;
                        streamOpen.store(true, std::memory_order_release);
                    } else {
                        sess.Close();
                    }
                } else {
                    // Endpoint unavailable (e.g. headless VM or unplugged speakers); clear queue and sleep INFINITE
                    ClearQueue(/*releaseIdleMemory=*/true);
                    if (WaitForSingleObject(stopEvent, 250) == WAIT_OBJECT_0) break;
                }
            } else {
                HANDLE activeHandles[3] = { stopEvent, renderEvent, wakeEvent };
                DWORD timeoutMs = sess.eventDriven ? 500u : 10u;
                DWORD waitRc = WaitForMultipleObjects(3, activeHandles, FALSE, timeoutMs);
                if (waitRc == WAIT_OBJECT_0) break;

                if (endpointChanged.exchange(false, std::memory_order_acq_rel)) {
                    // Default render endpoint changed (e.g. headphones plugged/unplugged) -> hot-swap seamlessly
                    // while preserving user-set targetVolume!
                    sess.Close();
                    streamActive = false;
                    streamOpen.store(false, std::memory_order_release);
                    silentFrames = 0;
                    if (OpenWasapiStream(sess)) {
                        int fillRc = FillRenderBuffer(sess, silentFrames);
                        if (fillRc >= 0 && SUCCEEDED(sess.client->Start())) {
                            streamActive = true;
                            streamOpen.store(true, std::memory_order_release);
                            continue;
                        }
                        sess.Close();
                    }
                    if (HasQueuedPcm()) SetEvent(wakeEvent);
                    continue;
                }

                int fillRc = FillRenderBuffer(sess, silentFrames);
                if (fillRc == 1) {
                    // 2 seconds of continuous silence -> close IAudioClient & enter INFINITE sleep (0.00% CPU)!
                    sess.Close();
                    streamActive = false;
                    streamOpen.store(false, std::memory_order_release);
                    silentFrames = 0;
                    if (!HasQueuedPcm()) {
                        ClearQueue(/*releaseIdleMemory=*/true);
                    }
                } else if (fillRc < 0) {
                    // Stream invalidated -> close & hot-reopen if PCM remains queued
                    sess.Close();
                    streamActive = false;
                    streamOpen.store(false, std::memory_order_release);
                    silentFrames = 0;
                    if (HasQueuedPcm()) SetEvent(wakeEvent);
                }
            }
        }

        sess.Close();
        streamOpen.store(false, std::memory_order_release);
        if (notifyRegistered && notifyEnumerator && notifyClient) {
            notifyEnumerator->UnregisterEndpointNotificationCallback(notifyClient);
        }
        if (notifyClient) {
            notifyClient->Release();
            notifyClient = nullptr;
        }
        notifyEnumerator.Reset();
        if (mmcssHandle) {
            AvRevertMmThreadCharacteristics(mmcssHandle);
        }
        if (SUCCEEDED(hrCo)) {
            CoUninitialize();
        }
    }

    void CleanupHandles() {
        if (stopEvent) { CloseHandle(stopEvent); stopEvent = nullptr; }
        if (wakeEvent) { CloseHandle(wakeEvent); wakeEvent = nullptr; }
        if (renderEvent) { CloseHandle(renderEvent); renderEvent = nullptr; }
    }

    ~WasapiAudioPlayer() {
        if (stopEvent) {
            SetEvent(stopEvent);
        }
        if (renderThread.joinable()) {
            renderThread.join();
        }
        CleanupHandles();
    }
};

// ============================================================================
// 2. Full-Duplex 16 kHz Mono Call Audio Engine (1:1 CallAudioEngine.cs parity)
// ============================================================================

// Adaptive 16 kHz mono playback jitter queue (64-sample linear-crossfade drift trimmer)
class CallPlaybackQueue {
public:
    static constexpr int kSampleRate        = 16000;
    static constexpr int kFrameSamples      = 320;   // 20 ms
    static constexpr int kPrimeDepth        = 640;   // 40 ms
    static constexpr int kTargetDepth       = 960;   // 60 ms
    static constexpr int kMaximumDepth      = 6400;  // 400 ms
    static constexpr int kTrimWindowSamples = 32000; // 2.0 s
    static constexpr int kCrossfadeSamples  = 64;

    CallPlaybackQueue() : samples_(12800, 0) {}

    void Enqueue(const uint8_t* pcm, uint32_t byteLen) {
        if (!pcm || byteLen < 2u) return;
        int count = static_cast<int>(byteLen / 2u);
        std::lock_guard<std::mutex> lk(mtx_);
        ReserveLocked(count);
        std::memcpy(samples_.data() + tail_, pcm, static_cast<size_t>(count) * sizeof(int16_t));
        tail_ += count;
        int overflow = (tail_ - head_) - kMaximumDepth;
        if (overflow > 0) {
            head_ += overflow;
        }
    }

    bool Render(int16_t* output, int outCount) {
        if (!output || outCount <= 0) return false;
        std::lock_guard<std::mutex> lk(mtx_);
        if (!primed_) {
            if ((tail_ - head_) < kPrimeDepth) {
                std::memset(output, 0, static_cast<size_t>(outCount) * sizeof(int16_t));
                return false;
            }
            primed_ = true;
            windowMinDepth_ = INT_MAX;
            windowRendered_ = 0;
        }

        int avail = tail_ - head_;
        int copyCount = (std::min)(avail, outCount);
        if (copyCount > 0) {
            std::memcpy(output, samples_.data() + head_, static_cast<size_t>(copyCount) * sizeof(int16_t));
            head_ += copyCount;
        }
        if (copyCount < outCount) {
            std::memset(output + copyCount, 0, static_cast<size_t>(outCount - copyCount) * sizeof(int16_t));
            primed_ = false;
            return copyCount > 0;
        }

        TrimBacklogLocked(outCount);
        return true;
    }

    void Clear() {
        std::lock_guard<std::mutex> lk(mtx_);
        head_ = 0;
        tail_ = 0;
        primed_ = false;
        windowMinDepth_ = INT_MAX;
        windowRendered_ = 0;
    }

private:
    void TrimBacklogLocked(int rendered) {
        windowMinDepth_ = (std::min)(windowMinDepth_, tail_ - head_);
        windowRendered_ += rendered;
        if (windowRendered_ < kTrimWindowSamples) {
            return;
        }

        int excess = windowMinDepth_ - kTargetDepth;
        windowMinDepth_ = INT_MAX;
        windowRendered_ = 0;
        if (excess > 0) {
            int remainingAfterTrim = (tail_ - head_) - excess;
            int xfade = (std::min)(kCrossfadeSamples, (std::min)(excess, remainingAfterTrim));
            for (int i = 0; i < xfade; ++i) {
                float alpha = static_cast<float>(i + 1) / static_cast<float>(xfade + 1);
                int dstIdx = head_ + excess + i;
                float blended = static_cast<float>(samples_[head_ + i]) * (1.0f - alpha)
                              + static_cast<float>(samples_[dstIdx]) * alpha;
                long rounded = std::clamp(std::lround(blended), -32768L, 32767L);
                samples_[dstIdx] = static_cast<int16_t>(rounded);
            }
            head_ += excess;
        }
    }

    void ReserveLocked(int count) {
        if (static_cast<size_t>(tail_ + count) > samples_.size()) {
            int live = tail_ - head_;
            if (static_cast<size_t>(live + count) > samples_.size()) {
                size_t newCap = (std::max)(samples_.size() * 2u, static_cast<size_t>(live + count));
                std::vector<int16_t> grown(newCap, 0);
                if (live > 0) {
                    std::memcpy(grown.data(), samples_.data() + head_, static_cast<size_t>(live) * sizeof(int16_t));
                }
                samples_.swap(grown);
            } else if (live > 0 && head_ > 0) {
                std::memmove(samples_.data(), samples_.data() + head_, static_cast<size_t>(live) * sizeof(int16_t));
            }
            head_ = 0;
            tail_ = live;
        }
    }

    std::mutex mtx_;
    std::vector<int16_t> samples_;
    int head_ = 0;
    int tail_ = 0;
    bool primed_ = false;
    int windowMinDepth_ = INT_MAX;
    int windowRendered_ = 0;
};

// 16 kHz mono microphone uplink framer (exact 640-byte / 20ms frames)
class CallUplinkFramer {
public:
    static constexpr uint32_t kFrameBytes = 640u;

    void Append(const uint8_t* pcmOrNullIfSilent, uint32_t byteLen, bool muted, OmCallUplinkCallback cb) {
        static const uint8_t kZeroFrame[kFrameBytes] = { 0 };
        while (byteLen > 0u) {
            uint32_t take = (std::min)(byteLen, kFrameBytes - filled_);
            if (pcmOrNullIfSilent) {
                std::memcpy(carry_ + filled_, pcmOrNullIfSilent, take);
                pcmOrNullIfSilent += take;
            } else {
                std::memset(carry_ + filled_, 0, take);
            }
            filled_ += take;
            byteLen -= take;
            if (filled_ < kFrameBytes) {
                break;
            }
            filled_ = 0u;
            if (cb) {
                cb(muted ? kZeroFrame : carry_, kFrameBytes);
            }
        }
    }

    void Reset() {
        filled_ = 0u;
    }

private:
    uint8_t carry_[kFrameBytes]{};
    uint32_t filled_ = 0u;
};

struct WasapiCallAudioEngine {
    OmCallUplinkCallback uplinkCb = nullptr;
    CallPlaybackQueue playbackQueue;
    CallUplinkFramer uplinkFramer;

    std::atomic<bool> muted{ false };
    std::atomic<float> targetVolume{ kMandatoryInitialSafeVolumeCap };
    std::atomic<bool> volumeDirty{ false };
    std::atomic<bool> endpointChanged{ false };

    HANDLE stopEvent = nullptr;
    HANDLE controlEvent = nullptr;
    HANDLE renderEvent = nullptr;
    HANDLE captureEvent = nullptr;
    std::thread audioThread;

    struct CommStream {
        ComPtr<IMMDevice> endpoint;
        ComPtr<IAudioClient> client;
        ComPtr<IAudioRenderClient> render;
        ComPtr<IAudioCaptureClient> capture;
        ComPtr<ISimpleAudioVolume> volume;
        UINT32 bufferFrames = 0;
        bool active = false;

        void Close() {
            if (client) {
                client->Stop();
            }
            volume.Reset();
            capture.Reset();
            render.Reset();
            client.Reset();
            endpoint.Reset();
            bufferFrames = 0;
            active = false;
        }
    };

    bool Init(OmCallUplinkCallback cb, float initialSafeVolume) {
        uplinkCb = cb;
        float safeInit = (std::isnan(initialSafeVolume) || initialSafeVolume < 0.0f)
            ? kMandatoryInitialSafeVolumeCap
            : std::clamp(initialSafeVolume, 0.0f, kMandatoryInitialSafeVolumeCap);
        targetVolume.store(safeInit);

        stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        controlEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        renderEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        captureEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!stopEvent || !controlEvent || !renderEvent || !captureEvent) {
            CleanupHandles();
            return false;
        }

        audioThread = std::thread([this]() { CallAudioThreadMain(); });
        return true;
    }

    int SubmitDownlink(const uint8_t* pcm, uint32_t byteLen) {
        if (!pcm || byteLen < 2u) return -1;
        playbackQueue.Enqueue(pcm, byteLen);
        return static_cast<int>(byteLen / 2u);
    }

    void SetMute(bool isMuted) {
        muted.store(isMuted);
    }

    int SetVolume(float vol) {
        if (std::isnan(vol)) return -1;
        targetVolume.store(std::clamp(vol, 0.0f, 1.0f));
        volumeDirty.store(true);
        if (controlEvent) SetEvent(controlEvent);
        return 0;
    }

    bool OpenCommEndpoint(IMMDeviceEnumerator* enumerator, bool isRender, HANDLE readyEvent, CommStream& out) {
        out.Close();
        if (!enumerator) return false;

        EDataFlow flow = isRender ? eRender : eCapture;
        if (FAILED(enumerator->GetDefaultAudioEndpoint(flow, eCommunications, &out.endpoint)) || !out.endpoint) {
            if (FAILED(enumerator->GetDefaultAudioEndpoint(flow, eConsole, &out.endpoint)) || !out.endpoint) {
                return false;
            }
        }

        ComPtr<IAudioClient2> client2;
        if (SUCCEEDED(out.endpoint->Activate(__uuidof(IAudioClient2), CLSCTX_ALL, nullptr, &client2)) && client2) {
            AudioClientProperties props{};
            props.cbSize = sizeof(AudioClientProperties);
            props.bIsOffload = FALSE;
            props.eCategory = AudioCategory_Communications;
            props.Options = AUDCLNT_STREAMOPTIONS_NONE;
            client2->SetClientProperties(&props);
            out.client = client2;
        } else {
            if (FAILED(out.endpoint->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, &out.client)) || !out.client) {
                out.Close();
                return false;
            }
        }

        WAVEFORMATEX wfx{};
        wfx.wFormatTag = WAVE_FORMAT_PCM;
        wfx.nChannels = 1;
        wfx.nSamplesPerSec = 16000;
        wfx.wBitsPerSample = 16;
        wfx.nBlockAlign = 2;
        wfx.nAvgBytesPerSec = 32000;
        wfx.cbSize = 0;

        REFERENCE_TIME hnsBuffer = 600000; // 60 ms (1:1 CallAudioEngine.CommunicationsStream)
        DWORD flags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK
                    | AUDCLNT_STREAMFLAGS_NOPERSIST
                    | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                    | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        HRESULT hr = out.client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, hnsBuffer, 0, &wfx, nullptr);
        if (FAILED(hr)) {
            flags &= ~AUDCLNT_STREAMFLAGS_NOPERSIST;
            hr = out.client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, hnsBuffer, 0, &wfx, nullptr);
            if (FAILED(hr)) {
                out.Close();
                return false;
            }
        }

        if (FAILED(out.client->GetBufferSize(&out.bufferFrames)) || out.bufferFrames == 0) {
            out.Close();
            return false;
        }
        if (FAILED(out.client->SetEventHandle(readyEvent))) {
            out.Close();
            return false;
        }

        if (isRender) {
            if (FAILED(out.client->GetService(IID_PPV_ARGS(&out.render))) || !out.render) {
                out.Close();
                return false;
            }
            out.client->GetService(IID_PPV_ARGS(&out.volume));
            // CRITICAL SAFETY: Apply mandatory 0.02f initial volume clamp BEFORE Start()!
            if (out.volume) {
                out.volume->SetMasterVolume(std::clamp(targetVolume.load(), 0.0f, 1.0f), nullptr);
            }
            volumeDirty.store(false);
        } else {
            if (FAILED(out.client->GetService(IID_PPV_ARGS(&out.capture))) || !out.capture) {
                out.Close();
                return false;
            }
        }

        if (FAILED(out.client->Start())) {
            out.Close();
            return false;
        }
        out.active = true;
        return true;
    }

    void CallAudioThreadMain() {
        HRESULT hrCo = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        DWORD mmcssTaskIndex = 0;
        HANDLE mmcssHandle = AvSetMmThreadCharacteristicsW(L"Pro Audio", &mmcssTaskIndex);

        ComPtr<IMMDeviceEnumerator> notifyEnumerator;
        EndpointChangeNotificationClient* notifyClient = nullptr;
        bool notifyRegistered = false;
        if (SUCCEEDED(CoCreateInstance(
                __uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&notifyEnumerator)))
            && notifyEnumerator) {
            notifyClient = new EndpointChangeNotificationClient(&endpointChanged, controlEvent, /*watchCommunicationsCapture=*/true);
            if (SUCCEEDED(notifyEnumerator->RegisterEndpointNotificationCallback(notifyClient))) {
                notifyRegistered = true;
            }
        }

        while (WaitForSingleObject(stopEvent, 0) != WAIT_OBJECT_0) {
            endpointChanged.store(false);
            ComPtr<IMMDeviceEnumerator> enumerator;
            CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator));

            CommStream renderStream{};
            CommStream captureStream{};
            if (enumerator) {
                OpenCommEndpoint(enumerator.Get(), /*isRender=*/true, renderEvent, renderStream);
                OpenCommEndpoint(enumerator.Get(), /*isRender=*/false, captureEvent, captureStream);
            }
            enumerator.Reset();

            if (!renderStream.active && !captureStream.active) {
                // No audio devices available (e.g. headless CI); wait on endpoint notification or stop
                HANDLE noDevHandles[2] = { stopEvent, controlEvent };
                DWORD waitRc = WaitForMultipleObjects(2, noDevHandles, FALSE, notifyRegistered ? INFINITE : 1000u);
                if (waitRc == WAIT_OBJECT_0) break;
                continue;
            }

            uplinkFramer.Reset();
            bool needReopen = false;

            while (!needReopen) {
                HANDLE handles[4] = { stopEvent, controlEvent, renderEvent, captureEvent };
                DWORD waitRc = WaitForMultipleObjects(4, handles, FALSE, 500);
                if (waitRc == WAIT_OBJECT_0) {
                    renderStream.Close();
                    captureStream.Close();
                    if (notifyRegistered && notifyEnumerator && notifyClient) {
                        notifyEnumerator->UnregisterEndpointNotificationCallback(notifyClient);
                    }
                    if (notifyClient) {
                        notifyClient->Release();
                        notifyClient = nullptr;
                    }
                    notifyEnumerator.Reset();
                    if (mmcssHandle) AvRevertMmThreadCharacteristics(mmcssHandle);
                    if (SUCCEEDED(hrCo)) CoUninitialize();
                    return;
                }

                if (endpointChanged.exchange(false)) {
                    needReopen = true;
                    break;
                }

                if (volumeDirty.exchange(false) && renderStream.active && renderStream.volume) {
                    renderStream.volume->SetMasterVolume(std::clamp(targetVolume.load(), 0.0f, 1.0f), nullptr);
                }

                if (renderStream.active && (waitRc == WAIT_OBJECT_0 + 2 || waitRc == WAIT_TIMEOUT)) {
                    UINT32 padding = 0;
                    if (FAILED(renderStream.client->GetCurrentPadding(&padding))) {
                        needReopen = true;
                        break;
                    }
                    int availFrames = (renderStream.bufferFrames > padding)
                        ? static_cast<int>(renderStream.bufferFrames - padding)
                        : 0;
                    if (availFrames > 0) {
                        BYTE* dst = nullptr;
                        if (FAILED(renderStream.render->GetBuffer(static_cast<UINT32>(availFrames), &dst)) || !dst) {
                            needReopen = true;
                            break;
                        }
                        playbackQueue.Render(reinterpret_cast<int16_t*>(dst), availFrames);
                        if (FAILED(renderStream.render->ReleaseBuffer(static_cast<UINT32>(availFrames), 0))) {
                            needReopen = true;
                            break;
                        }
                    }
                }

                if (captureStream.active && (waitRc == WAIT_OBJECT_0 + 3 || waitRc == WAIT_TIMEOUT)) {
                    std::vector<uint8_t> captureScratch;
                    while (true) {
                        UINT32 nextPacketFrames = 0;
                        if (FAILED(captureStream.capture->GetNextPacketSize(&nextPacketFrames))) {
                            needReopen = true;
                            break;
                        }
                        if (nextPacketFrames == 0u) break;

                        BYTE* capData = nullptr;
                        UINT32 framesRead = 0;
                        DWORD capFlags = 0;
                        if (FAILED(captureStream.capture->GetBuffer(&capData, &framesRead, &capFlags, nullptr, nullptr))) {
                            needReopen = true;
                            break;
                        }
                        uint32_t packetBytes = framesRead * 2u;
                        bool isSilent = ((capFlags & AUDCLNT_BUFFERFLAGS_SILENT) != 0) || (capData == nullptr);
                        if (!isSilent && packetBytes > 0u) {
                            captureScratch.assign(capData, capData + packetBytes);
                        }
                        // Release WASAPI capture DMA buffer immediately BEFORE invoking external FFI uplinkCb!
                        HRESULT hrRel = captureStream.capture->ReleaseBuffer(framesRead);
                        if (FAILED(hrRel)) {
                            needReopen = true;
                            break;
                        }
                        if (packetBytes > 0u) {
                            uplinkFramer.Append(
                                isSilent ? nullptr : captureScratch.data(),
                                packetBytes,
                                muted.load(),
                                uplinkCb);
                        }
                    }
                }
            }

            renderStream.Close();
            captureStream.Close();
            // Brief backoff before reopening invalidated endpoints (1:1 CallAudioEngine.Run)
            if (WaitForSingleObject(stopEvent, 200) == WAIT_OBJECT_0) break;
        }

        if (notifyRegistered && notifyEnumerator && notifyClient) {
            notifyEnumerator->UnregisterEndpointNotificationCallback(notifyClient);
        }
        if (notifyClient) {
            notifyClient->Release();
            notifyClient = nullptr;
        }
        notifyEnumerator.Reset();
        if (mmcssHandle) {
            AvRevertMmThreadCharacteristics(mmcssHandle);
        }
        if (SUCCEEDED(hrCo)) {
            CoUninitialize();
        }
    }

    void CleanupHandles() {
        if (stopEvent) { CloseHandle(stopEvent); stopEvent = nullptr; }
        if (controlEvent) { CloseHandle(controlEvent); controlEvent = nullptr; }
        if (renderEvent) { CloseHandle(renderEvent); renderEvent = nullptr; }
        if (captureEvent) { CloseHandle(captureEvent); captureEvent = nullptr; }
    }

    ~WasapiCallAudioEngine() {
        if (stopEvent) {
            SetEvent(stopEvent);
        }
        if (audioThread.joinable()) {
            audioThread.join();
        }
        playbackQueue.Clear();
        CleanupHandles();
    }
};

} // namespace

// ==================== System Audio Exports ====================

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

// ==================== Full-Duplex 16 kHz Call Audio Exports ====================

OM_API void* om_call_audio_create(OmCallUplinkCallback uplink_cb, float initial_safe_volume) {
    auto* eng = new WasapiCallAudioEngine();
    if (!eng->Init(uplink_cb, initial_safe_volume)) {
        delete eng;
        return nullptr;
    }
    return eng;
}

OM_API int om_call_audio_submit_downlink_pcm16(void* handle, const uint8_t* pcm_data, uint32_t byte_len) {
    if (!handle) return -1;
    return static_cast<WasapiCallAudioEngine*>(handle)->SubmitDownlink(pcm_data, byte_len);
}

OM_API void om_call_audio_set_mute(void* handle, int muted) {
    if (!handle) return;
    static_cast<WasapiCallAudioEngine*>(handle)->SetMute(muted != 0);
}

OM_API int om_call_audio_set_volume(void* handle, float volume_0_to_1) {
    if (!handle) return -1;
    return static_cast<WasapiCallAudioEngine*>(handle)->SetVolume(volume_0_to_1);
}

OM_API void om_call_audio_destroy(void* handle) {
    if (!handle) return;
    delete static_cast<WasapiCallAudioEngine*>(handle);
}
