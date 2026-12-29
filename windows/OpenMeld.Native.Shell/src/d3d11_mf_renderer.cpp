#include "openmeld_shell.h"
#include <windowsx.h>
#include <imm.h>
#include <d3d11.h>
#include <d3d11_1.h>
#include <d3d11_4.h>
#include <dxgi1_2.h>
#include <d3dcompiler.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfobjects.h>
#include <mftransform.h>
#include <mferror.h>
#include <codecapi.h>
#include <wrl/client.h>
#include <atomic>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <utility>
#include <vector>
#include <string>
#include <algorithm>
#include <cmath>
#include <cstring>

using Microsoft::WRL::ComPtr;

namespace {

// CLSID_CMSH264DecoderMFT {62CE7E72-4C71-4D20-B15D-452831A87D9D}
static const GUID kClsidCmsH264DecoderMFT = {
    0x62ce7e72, 0x4c71, 0x4d20, { 0xb1, 0x5d, 0x45, 0x28, 0x31, 0xa8, 0x7d, 0x9d }
};

// D3D11_DECODER_PROFILE_H264_VLD_NOFGT {1B81BE68-A0C7-11D3-B984-00C04F2E73C5}
static const GUID kH264VldNoFgtProfile = {
    0x1b81be68, 0xa0c7, 0x11d3, { 0xb9, 0x84, 0x00, 0xc0, 0x4f, 0x2e, 0x73, 0xc5 }
};

// CODECAPI_AVLowLatencyMode {9C27891A-ED7A-40E1-B8E8-B22727A024EE}
static const GUID kCodecApiAvLowLatencyMode = {
    0x9c27891a, 0xed7a, 0x40e1, { 0xb8, 0xe8, 0xb2, 0x27, 0x27, 0xa0, 0x24, 0xee }
};

static constexpr DWORD kNv12FourCC = 0x3231564Eu; // 'NV12' (842094158)
static constexpr UINT_PTR kTimerLongPress = 1001u;
static constexpr UINT_PTR kTimerPinchEnd  = 1002u;
static constexpr UINT kMsgApplyImeMode    = WM_APP + 0x4Du;
static constexpr ULONGLONG kLumaSampleIntervalMs = 600ULL;

// Fallback HLSL quad used ONLY if ID3D11VideoDevice / VideoProcessor creation fails on software WARP
static const char* kQuadHlsl = R"(
struct VSOut {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};
VSOut VSMain(uint id : SV_VertexID) {
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    o.uv = uv;
    return o;
}
Texture2D tex0 : register(t0);
SamplerState samp0 : register(s0);
float4 PSMain(VSOut i) : SV_TARGET {
    return tex0.Sample(samp0, i.uv);
}
)";

static std::once_flag g_mfAndClassOnce;
static LARGE_INTEGER g_qpcFreq{};
static const wchar_t* kSurfaceClassName = L"OpenMeldStreamSurfaceWnd";

uint32_t ElapsedMicrosSince(LONGLONG startQpc) {
    if (startQpc <= 0 || g_qpcFreq.QuadPart <= 0) return 1u;
    LARGE_INTEGER now{};
    QueryPerformanceCounter(&now);
    LONGLONG delta = (std::max)(0LL, now.QuadPart - startQpc);
    uint64_t freq = static_cast<uint64_t>(g_qpcFreq.QuadPart);
    uint64_t d = static_cast<uint64_t>(delta);
    uint64_t us = (d / freq) * 1000000ULL + ((d % freq) * 1000000ULL) / freq;
    if (us == 0ULL) us = 1ULL;
    if (us > 0xFFFFFFFFULL) us = 0xFFFFFFFFULL;
    return static_cast<uint32_t>(us);
}

inline uint8_t ClampByte(int v) {
    return static_cast<uint8_t>(v < 0 ? 0 : (v > 255 ? 255 : v));
}

// Used ONLY on exotic software WARP devices where ID3D11VideoDevice is unavailable
void ConvertNv12CropToBgraFallback(
    const uint8_t* nv12,
    int32_t strideSigned,
    const RECT& crop,
    uint32_t planeHeight,
    bool isBt601,
    bool isFullRange,
    uint8_t* dstBgra,
    uint32_t dstPitch)
{
    uint32_t cropRight = static_cast<uint32_t>((std::max)(0L, crop.right));
    uint32_t stride = static_cast<uint32_t>(std::abs(strideSigned));
    if (stride < cropRight) stride = cropRight;

    uint32_t left = static_cast<uint32_t>((std::max)(0L, crop.left));
    uint32_t top  = static_cast<uint32_t>((std::max)(0L, crop.top));
    uint32_t visW = static_cast<uint32_t>((std::max)(0L, crop.right - crop.left));
    uint32_t visH = static_cast<uint32_t>((std::max)(0L, crop.bottom - crop.top));

    const uint8_t* yPlane  = nv12;
    const uint8_t* uvPlane = nv12 + (stride * planeHeight);

    for (uint32_t y = 0; y < visH; ++y) {
        uint32_t sy = top + y;
        const uint8_t* yRow  = yPlane + sy * stride;
        const uint8_t* uvRow = uvPlane + (sy / 2u) * stride;
        uint8_t* outRow = dstBgra + y * dstPitch;

        for (uint32_t x = 0; x < visW; ++x) {
            uint32_t sx = left + x;
            int rawY = static_cast<int>(yRow[sx]);
            uint32_t uvIdx = (sx & ~1u);
            int U = static_cast<int>(uvRow[uvIdx]) - 128;
            int V = static_cast<int>(uvRow[uvIdx + 1u]) - 128;

            int R = 0, G = 0, B = 0;
            if (isFullRange) {
                int C = rawY * 256;
                if (isBt601) {
                    R = (C + 359 * V + 128) >> 8;
                    G = (C - 88 * U - 183 * V + 128) >> 8;
                    B = (C + 454 * U + 128) >> 8;
                } else {
                    R = (C + 403 * V + 128) >> 8;
                    G = (C - 48 * U - 120 * V + 128) >> 8;
                    B = (C + 475 * U + 128) >> 8;
                }
            } else {
                int Y = (std::max)(0, rawY - 16);
                int C = 298 * Y;
                if (isBt601) {
                    R = (C + 409 * V + 128) >> 8;
                    G = (C - 100 * U - 208 * V + 128) >> 8;
                    B = (C + 516 * U + 128) >> 8;
                } else {
                    R = (C + 459 * V + 128) >> 8;
                    G = (C - 55 * U - 136 * V + 128) >> 8;
                    B = (C + 541 * U + 128) >> 8;
                }
            }

            outRow[x * 4u + 0u] = ClampByte(B);
            outRow[x * 4u + 1u] = ClampByte(G);
            outRow[x * 4u + 2u] = ClampByte(R);
            outRow[x * 4u + 3u] = 255;
        }
    }
}

struct AnnexBScanResult {
    bool hasSps = false;
    bool hasPps = false;
    bool hasIdr = false;
    bool hasNonIdrSlice = false;
    std::vector<uint8_t> spsNal;
    std::vector<uint8_t> ppsNal;
};

AnnexBScanResult ScanAnnexBNals(const uint8_t* data, uint32_t len) {
    AnnexBScanResult res{};
    if (!data || len < 4) return res;

    auto findStartCode = [&](uint32_t from, uint32_t& scPos, uint32_t& payloadPos) -> bool {
        for (uint32_t i = from; i + 3 <= len; ++i) {
            if (data[i] == 0x00 && data[i + 1] == 0x00) {
                if (data[i + 2] == 0x01) {
                    scPos = (i > from && data[i - 1] == 0x00) ? (i - 1) : i;
                    payloadPos = i + 3;
                    return true;
                }
                if (i + 4 <= len && data[i + 2] == 0x00 && data[i + 3] == 0x01) {
                    scPos = i;
                    payloadPos = i + 4;
                    return true;
                }
            }
        }
        return false;
    };

    uint32_t curSc = 0, curPayload = 0;
    if (!findStartCode(0, curSc, curPayload)) {
        return res;
    }

    while (curPayload < len) {
        uint32_t nextSc = len, nextPayload = len;
        bool hasNext = findStartCode(curPayload, nextSc, nextPayload);
        uint32_t nalEnd = hasNext ? nextSc : len;

        if (curPayload < nalEnd) {
            uint8_t nalType = data[curPayload] & 0x1Fu;
            if (nalType == 7u) {
                res.hasSps = true;
                res.spsNal.assign({ 0x00, 0x00, 0x00, 0x01 });
                res.spsNal.insert(res.spsNal.end(), data + curPayload, data + nalEnd);
            } else if (nalType == 8u) {
                res.hasPps = true;
                res.ppsNal.assign({ 0x00, 0x00, 0x00, 0x01 });
                res.ppsNal.insert(res.ppsNal.end(), data + curPayload, data + nalEnd);
            } else if (nalType == 5u) {
                res.hasIdr = true;
            } else if (nalType == 1u || nalType == 2u) {
                res.hasNonIdrSlice = true;
            }
        }

        if (!hasNext) break;
        curSc = nextSc;
        curPayload = nextPayload;
    }
    return res;
}

bool CanDecodeH264Hardware(ID3D11VideoDevice* videoDev) {
    if (!videoDev) return false;
    UINT count = videoDev->GetVideoDecoderProfileCount();
    for (UINT i = 0; i < count; ++i) {
        GUID profile{};
        if (SUCCEEDED(videoDev->GetVideoDecoderProfile(i, &profile)) && profile == kH264VldNoFgtProfile) {
            return true;
        }
    }
    return false;
}

// Win32 VirtualKey -> Android KeyEvent keycode mapping (1:1 AndroidKeys.cs & MirrorStage.OnKey)
int32_t MapWin32VkToAndroidKeycode(WPARAM vk, bool mapPrintableRawKeys) {
    if (mapPrintableRawKeys) {
        if (vk >= 'A' && vk <= 'Z') {
            return 29 + static_cast<int32_t>(vk - 'A'); // KEYCODE_A = 29 .. KEYCODE_Z = 54
        }
        if (vk >= '0' && vk <= '9') {
            return 7 + static_cast<int32_t>(vk - '0');  // KEYCODE_0 = 7  .. KEYCODE_9 = 16
        }
        if (vk >= VK_NUMPAD0 && vk <= VK_NUMPAD9) {
            return 7 + static_cast<int32_t>(vk - VK_NUMPAD0); // KEYCODE_0 = 7 .. KEYCODE_9 = 16
        }
        if (vk == VK_SPACE) {
            return 62; // KEYCODE_SPACE
        }
    }
    if (vk >= VK_F1 && vk <= VK_F12) {
        return 131 + static_cast<int32_t>(vk - VK_F1);  // KEYCODE_F1 = 131 .. KEYCODE_F12 = 142
    }
    switch (vk) {
        case VK_BACK:         return 67;  // KEYCODE_DEL
        case VK_DELETE:       return 112; // KEYCODE_FORWARD_DEL
        case VK_INSERT:       return 124; // KEYCODE_INSERT
        case VK_RETURN:       return 66;  // KEYCODE_ENTER
        case VK_ESCAPE:       return 4;   // KEYCODE_BACK (default Back shortcut)
        case VK_TAB:          return 61;  // KEYCODE_TAB
        case VK_UP:           return 19;  // KEYCODE_DPAD_UP
        case VK_DOWN:         return 20;  // KEYCODE_DPAD_DOWN
        case VK_LEFT:         return 21;  // KEYCODE_DPAD_LEFT
        case VK_RIGHT:        return 22;  // KEYCODE_DPAD_RIGHT
        case VK_HOME:         return 122; // KEYCODE_MOVE_HOME
        case VK_END:          return 123; // KEYCODE_MOVE_END
        case VK_PRIOR:        return 92;  // KEYCODE_PAGE_UP
        case VK_NEXT:         return 93;  // KEYCODE_PAGE_DOWN
        case VK_VOLUME_MUTE:  return 164; // KEYCODE_VOLUME_MUTE
        case VK_VOLUME_DOWN:  return 25;  // KEYCODE_VOLUME_DOWN
        case VK_VOLUME_UP:    return 24;  // KEYCODE_VOLUME_UP
        case VK_BROWSER_BACK: return 4;   // KEYCODE_BACK
        default:              return 0;
    }
}

bool IsPrintableRawVk(WPARAM vk) {
    return (vk >= 'A' && vk <= 'Z')
        || (vk >= '0' && vk <= '9')
        || (vk >= VK_NUMPAD0 && vk <= VK_NUMPAD9)
        || (vk == VK_SPACE);
}

// Android MetaState bitmask: includes BOTH generic AND left-side modifier bits!
int32_t CurrentAndroidMetaState() {
    int32_t meta = 0;
    if ((GetKeyState(VK_SHIFT) & 0x8000) != 0)   meta |= 0x0041; // 65:    META_SHIFT_ON | META_SHIFT_LEFT_ON
    if ((GetKeyState(VK_CONTROL) & 0x8000) != 0) meta |= 0x3000; // 12288: META_CTRL_ON  | META_CTRL_LEFT_ON
    if ((GetKeyState(VK_MENU) & 0x8000) != 0)    meta |= 0x0012; // 18:    META_ALT_ON   | META_ALT_LEFT_ON
    return meta;
}

uint32_t ExtractPhysicalKeyId(WPARAM wParam, LPARAM lParam) {
    uint32_t scanCode = (static_cast<uint32_t>(lParam) >> 16) & 0xFFu;
    bool isExtended = (static_cast<uint32_t>(lParam) & (1u << 24)) != 0;
    if (scanCode == 0u) {
        return 0x20000u | static_cast<uint32_t>(wParam & 0xFFFFu);
    }
    return scanCode | (isExtended ? 0x10000u : 0u);
}

struct PendingSurfaceNotifications {
    bool resolutionChanged = false;
    uint32_t resW = 0;
    uint32_t resH = 0;
    bool syncFrameNeeded = false;
    bool lumaUpdated = false;
    float lumaValue = 0.0f;
};

struct OmStreamSurface {
    HWND hwnd = nullptr;
    bool ownsHwnd = false;
    OmSurfaceEventCallback eventCb = nullptr;

    std::recursive_mutex mtx;
    int viewW = 640;
    int viewH = 960;
    uint32_t visibleW = 960;
    uint32_t visibleH = 1280;
    uint32_t planeW = 960;
    uint32_t planeH = 1280;
    uint32_t streamHintW = 0;
    uint32_t streamHintH = 0;
    RECT displayRect{ 0, 0, 960, 1280 };
    DXGI_COLOR_SPACE_TYPE colorSpace = DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709;
    bool isBt601 = false;
    bool isFullRange = false;
    int32_t nv12Stride = 960;
    uint32_t lastReportedW = 0;
    uint32_t lastReportedH = 0;
    bool hasReceivedBitstream = false;
    bool hasValidPicture = false;
    bool hasDecodedAnyFrame = false;

    // Keyframe gating & SPS/PPS cache
    std::vector<uint8_t> cachedSps;
    std::vector<uint8_t> cachedPps;
    bool awaitingKeyFrame = true;
    bool recoveredFromFailure = false;

    // Luma sampling state
    ULONGLONG lastLumaSampleTickMs = 0;
    ComPtr<ID3D11Texture2D> lumaStagingTex;
    uint32_t lumaStagingW = 0;
    uint32_t lumaStagingH = 0;

    // Decoupled presentation thread & rotation hold state (1:1 VideoRenderer.cs)
    std::atomic<bool> disposed{ false };
    std::atomic<bool> holdPresentation{ false };
    HANDLE presentRequestedEvent = nullptr;
    std::thread presentThread;
    bool viewportDirty = false;
    int swapChainW = 640;
    int swapChainH = 960;

    // Pointer, Multi-Touch, Hover, Right-Click Long-Press, Pinch & Keyboard/IME state
    std::atomic<uint32_t> lastTimingUs{ 0 };
    std::atomic<int> rightClickMode{ 0 }; // 0 = 600ms Long-Press (default), 1 = Android BACK (4)
    std::atomic<int> pcImeEnabled{ 1 };   // 1 = PC IME bridge enabled (default), 0 = raw keycodes for A-Z, 0-9, Space

    struct TouchContactSlot {
        bool active = false;
        UINT32 pointerId = 0;
        int slotIndex = 0; // 0..9 -> emitted as 1-based pointer_count (1..10)
        LONGLONG downQpc = 0;
        float lastAx = 0.0f;
        float lastAy = 0.0f;
    };
    static constexpr int kMaxTouchSlots = 10;
    TouchContactSlot touchSlots[kMaxTouchSlots]{};

    bool pointerDown = false;
    bool pointerDragging = false;
    bool releasingCaptureSelf = false;
    int pointerDownClientX = 0;
    int pointerDownClientY = 0;
    float pointerDownAx = 0.0f;
    float pointerDownAy = 0.0f;
    LONGLONG pointerDownQpc = 0;

    bool hoverActive = false;
    bool trackingMouseLeave = false;
    LONGLONG hoverStartQpc = 0;
    ULONGLONG lastHoverTickMs = 0;
    int lastHoverAx = -1;
    int lastHoverAy = -1;

    bool rightPressActive = false;
    bool rightButtonPhysicallyDown = false;
    bool rightPressTimerElapsed = false;
    float rightPressAx = 0.0f;
    float rightPressAy = 0.0f;
    LONGLONG rightPressDownQpc = 0;

    bool pinchActive = false;
    float pinchCenterX = 0.0f;
    float pinchCenterY = 0.0f;
    float pinchSpan = 120.0f;

    bool imeComposing = false;
    bool suppressNextCharFromRawKey = false;
    wchar_t pendingHighSurrogate = 0;
    std::unordered_map<uint32_t, std::pair<int32_t, int32_t>> pressedKeys;

    float androidCaretX = 100.0f;
    float androidCaretY = 200.0f;
    float androidCaretH = 28.0f;

    // D3D11 + VideoProcessor + MediaFoundation Hardware/Software Decode Pipeline
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11VideoDevice> videoDevice;
    ComPtr<ID3D11VideoContext> videoContext;
    ComPtr<ID3D11VideoContext1> videoContext1;
    ComPtr<IDXGISwapChain1> swapChain;
    ComPtr<ID3D11RenderTargetView> rtv;

    bool useVideoProcessor = false;
    uint32_t surfaceTexW = 0;
    uint32_t surfaceTexH = 0;
    RECT surfaceDisplayRect{ 0, 0, 0, 0 };
    DXGI_COLOR_SPACE_TYPE surfaceColorSpace = DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709;
    ComPtr<ID3D11Texture2D> pictureTex;
    ComPtr<ID3D11VideoProcessorEnumerator> processorEnum;
    ComPtr<ID3D11VideoProcessor> videoProcessor;
    ComPtr<ID3D11VideoProcessorInputView> pictureInputView;
    ComPtr<ID3D11VideoProcessorOutputView> backBufferOutputView;

    // WARP-only HLSL fallback (active ONLY if ID3D11VideoDevice / VideoProcessor creation fails)
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps;
    ComPtr<ID3D11SamplerState> sampler;
    ComPtr<ID3D11Texture2D> fallbackBgraTex;
    ComPtr<ID3D11ShaderResourceView> fallbackBgraSrv;
    std::vector<uint8_t> fallbackBgra;

    ComPtr<IMFTransform> decoder;
    ComPtr<IMFDXGIDeviceManager> dxgiDeviceManager;
    UINT dxgiResetToken = 0;
    bool isHardwareDecoder = false;
    ComPtr<IMFSample> swOutputSample;
    DWORD outSampleSize = 0;

    void ComputeAspectViewport(float& vpX, float& vpY, float& vpW, float& vpH) const {
        float vw = static_cast<float>((std::max)(1, viewW));
        float vh = static_cast<float>((std::max)(1, viewH));
        float fw = static_cast<float>((std::max)(1u, visibleW));
        float fh = static_cast<float>((std::max)(1u, visibleH));
        float scale = (std::min)(vw / fw, vh / fh);
        vpW = (std::max)(1.0f, fw * scale);
        vpH = (std::max)(1.0f, fh * scale);
        vpX = (vw - vpW) * 0.5f;
        vpY = (vh - vpH) * 0.5f;
    }

    // Maps physical client pixel (cx, cy) into Android [0 .. visibleW - 1] x [0 .. visibleH - 1].
    // Returns false if (cx, cy) lies outside the aspect-fitted video sub-rectangle and clampToRect is false.
    bool MapClientPointToAndroid(int cx, int cy, float& outAx, float& outAy, bool clampToRect) {
        std::lock_guard<std::recursive_mutex> lk(mtx);
        float vpX = 0.0f, vpY = 0.0f, vpW = 1.0f, vpH = 1.0f;
        ComputeAspectViewport(vpX, vpY, vpW, vpH);
        float fcx = static_cast<float>(cx);
        float fcy = static_cast<float>(cy);
        bool inside = (fcx >= vpX && fcx < (vpX + vpW) && fcy >= vpY && fcy < (vpY + vpH));
        if (!inside && !clampToRect) {
            return false;
        }

        uint32_t vw = (std::max)(1u, visibleW);
        uint32_t vh = (std::max)(1u, visibleH);
        float maxX = static_cast<float>(vw - 1u);
        float maxY = static_cast<float>(vh - 1u);
        float normX = std::clamp((fcx - vpX) / vpW, 0.0f, 1.0f);
        float normY = std::clamp((fcy - vpY) / vpH, 0.0f, 1.0f);
        outAx = std::clamp(std::floor(normX * static_cast<float>(vw)), 0.0f, maxX);
        outAy = std::clamp(std::floor(normY * static_cast<float>(vh)), 0.0f, maxY);
        return true;
    }

    void SyncImeWindowToAndroidCaret() {
        if (!hwnd || pcImeEnabled.load() == 0) return;
        int localX = 40, localY = 80, localH = 24;
        {
            std::lock_guard<std::recursive_mutex> lk(mtx);
            float vpX = 0.0f, vpY = 0.0f, vpW = 1.0f, vpH = 1.0f;
            ComputeAspectViewport(vpX, vpY, vpW, vpH);
            localX = static_cast<int>(vpX + (androidCaretX / static_cast<float>((std::max)(1u, visibleW))) * vpW);
            localY = static_cast<int>(vpY + (androidCaretY / static_cast<float>((std::max)(1u, visibleH))) * vpH);
            localH = (std::max)(18, static_cast<int>((androidCaretH / static_cast<float>((std::max)(1u, visibleH))) * vpH));
        }
        om_ime_set_caret_pos(hwnd, localX, localY, localH);
    }

    void ApplyImmAssociation() {
        if (!hwnd) return;
        if (pcImeEnabled.load() != 0) {
            ImmAssociateContextEx(hwnd, nullptr, IACE_DEFAULT);
            SyncImeWindowToAndroidCaret();
        } else {
            if (imeComposing) {
                HIMC himc = ImmGetContext(hwnd);
                if (himc) {
                    ImmNotifyIME(himc, NI_COMPOSITIONSTR, CPS_CANCEL, 0);
                    ImmReleaseContext(hwnd, himc);
                }
                imeComposing = false;
                if (eventCb) {
                    eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, L"");
                }
            }
            ImmAssociateContext(hwnd, nullptr);
        }
    }

    TouchContactSlot* FindTouchSlot(UINT32 pid) {
        for (int i = 0; i < kMaxTouchSlots; ++i) {
            if (touchSlots[i].active && touchSlots[i].pointerId == pid) {
                return &touchSlots[i];
            }
        }
        return nullptr;
    }

    TouchContactSlot* AllocateTouchSlot(UINT32 pid) {
        if (auto* existing = FindTouchSlot(pid)) {
            return existing;
        }
        bool slot0BusyByMouse = pointerDown || rightPressActive;
        for (int i = 0; i < kMaxTouchSlots; ++i) {
            if (i == 0 && slot0BusyByMouse) continue;
            if (!touchSlots[i].active) {
                touchSlots[i].active = true;
                touchSlots[i].pointerId = pid;
                touchSlots[i].slotIndex = i;
                touchSlots[i].downQpc = 0;
                touchSlots[i].lastAx = 0.0f;
                touchSlots[i].lastAy = 0.0f;
                return &touchSlots[i];
            }
        }
        return nullptr;
    }

    bool HasActiveTouchSlots() const {
        for (int i = 0; i < kMaxTouchSlots; ++i) {
            if (touchSlots[i].active) return true;
        }
        return false;
    }

    void CancelAllTouchSlots() {
        for (int i = 0; i < kMaxTouchSlots; ++i) {
            if (touchSlots[i].active) {
                uint32_t elapsed = ElapsedMicrosSince(touchSlots[i].downQpc);
                int slotCount = touchSlots[i].slotIndex + 1;
                float ax = touchSlots[i].lastAx;
                float ay = touchSlots[i].lastAy;
                touchSlots[i].active = false;
                if (eventCb) {
                    lastTimingUs.store(elapsed);
                    eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 3, slotCount, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                }
            }
        }
    }

    void RequestPresent() {
        if (!disposed.load() && presentRequestedEvent != nullptr) {
            SetEvent(presentRequestedEvent);
        }
    }

    void SetHoldPresentation(bool hold) {
        holdPresentation.store(hold);
        if (!hold) {
            RequestPresent();
        }
    }

    void ShutdownPresentThread() {
        {
            std::lock_guard<std::recursive_mutex> lk(mtx);
            disposed.store(true);
        }
        if (presentRequestedEvent != nullptr) {
            SetEvent(presentRequestedEvent);
        }
        if (presentThread.joinable()) {
            presentThread.join();
        }
        if (presentRequestedEvent != nullptr) {
            CloseHandle(presentRequestedEvent);
            presentRequestedEvent = nullptr;
        }
    }

    void ReleaseAllKeys() {
        if (pressedKeys.empty()) return;
        std::vector<std::pair<int32_t, int32_t>> toRelease;
        toRelease.reserve(pressedKeys.size());
        for (const auto& kv : pressedKeys) {
            toRelease.push_back(kv.second);
        }
        pressedKeys.clear();
        if (eventCb) {
            lastTimingUs.store(0u);
            for (const auto& km : toRelease) {
                eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, km.first, km.second, nullptr);
            }
        }
    }

    void FinishActivePinch() {
        if (!pinchActive) return;
        if (hwnd) KillTimer(hwnd, kTimerPinchEnd);
        pinchActive = false;
        if (eventCb) {
            float maxX = 1.0f;
            {
                std::lock_guard<std::recursive_mutex> lk(mtx);
                maxX = static_cast<float>((std::max)(1u, visibleW) - 1u);
            }
            float x1 = std::clamp(pinchCenterX - pinchSpan, 0.0f, maxX);
            float x2 = std::clamp(pinchCenterX + pinchSpan, 0.0f, maxX);
            lastTimingUs.store(0u);
            eventCb(OM_SURFACE_EVENT_FAST_INPUT, 3, 1, 2, x1, pinchCenterY, x2, pinchCenterY, 0, 0, 0, 0, nullptr);
        }
    }

    void FinishActiveRightPress() {
        if (!rightPressActive) return;
        if (hwnd) KillTimer(hwnd, kTimerLongPress);
        rightPressActive = false;
        rightButtonPhysicallyDown = false;
        rightPressTimerElapsed = false;
        if (eventCb) {
            lastTimingUs.store(ElapsedMicrosSince(rightPressDownQpc));
            eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 1, 1, rightPressAx, rightPressAy, 0, 0, 0, 0, 0, 0, nullptr);
        }
    }

    bool EnsureFallbackShadersLocked() {
        if (vs && ps && sampler) return true;
        if (!device) return false;
        ComPtr<ID3DBlob> vsBlob, psBlob, errBlob;
        if (FAILED(D3DCompile(kQuadHlsl, std::strlen(kQuadHlsl), nullptr, nullptr, nullptr, "VSMain", "vs_4_0", 0, 0, &vsBlob, &errBlob))) return false;
        if (FAILED(D3DCompile(kQuadHlsl, std::strlen(kQuadHlsl), nullptr, nullptr, nullptr, "PSMain", "ps_4_0", 0, 0, &psBlob, &errBlob))) return false;
        if (FAILED(device->CreateVertexShader(vsBlob->GetBufferPointer(), vsBlob->GetBufferSize(), nullptr, &vs))) return false;
        if (FAILED(device->CreatePixelShader(psBlob->GetBufferPointer(), psBlob->GetBufferSize(), nullptr, &ps))) return false;

        D3D11_SAMPLER_DESC sd{};
        sd.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
        sd.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
        sd.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
        sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        sd.MaxLOD = D3D11_FLOAT32_MAX;
        return SUCCEEDED(device->CreateSamplerState(&sd, &sampler));
    }

    bool InitD3dAndMf(HWND targetHwnd, int w, int h) {
        hwnd = targetHwnd;
        viewW = (std::max)(64, w);
        viewH = (std::max)(64, h);

        static const D3D_FEATURE_LEVEL kFeatureLevels[] = {
            D3D_FEATURE_LEVEL_11_1,
            D3D_FEATURE_LEVEL_11_0,
            D3D_FEATURE_LEVEL_10_1,
            D3D_FEATURE_LEVEL_10_0
        };
        D3D_FEATURE_LEVEL flOut{};
        HRESULT hr = D3D11CreateDevice(
            nullptr,
            D3D_DRIVER_TYPE_HARDWARE,
            nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
            kFeatureLevels,
            static_cast<UINT>(sizeof(kFeatureLevels) / sizeof(kFeatureLevels[0])),
            D3D11_SDK_VERSION,
            &device,
            &flOut,
            &context);
        if (FAILED(hr)) {
            hr = D3D11CreateDevice(
                nullptr,
                D3D_DRIVER_TYPE_HARDWARE,
                nullptr,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                kFeatureLevels,
                static_cast<UINT>(sizeof(kFeatureLevels) / sizeof(kFeatureLevels[0])),
                D3D11_SDK_VERSION,
                &device,
                &flOut,
                &context);
        }
        if (FAILED(hr)) {
            hr = D3D11CreateDevice(
                nullptr,
                D3D_DRIVER_TYPE_WARP,
                nullptr,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
                kFeatureLevels,
                static_cast<UINT>(sizeof(kFeatureLevels) / sizeof(kFeatureLevels[0])),
                D3D11_SDK_VERSION,
                &device,
                &flOut,
                &context);
        }
        if (FAILED(hr)) {
            hr = D3D11CreateDevice(
                nullptr,
                D3D_DRIVER_TYPE_WARP,
                nullptr,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                kFeatureLevels,
                static_cast<UINT>(sizeof(kFeatureLevels) / sizeof(kFeatureLevels[0])),
                D3D11_SDK_VERSION,
                &device,
                &flOut,
                &context);
            if (FAILED(hr)) return false;
        }

        // Enable multithread protection for zero-copy DXGI/MFT surface sharing
        ComPtr<ID3D11Multithread> mt;
        if (SUCCEEDED(device.As(&mt)) && mt) {
            mt->SetMultithreadProtected(TRUE);
        }

        // Eliminate multi-frame DXGI presentation queue latency (1:1 VideoRenderer.cs)
        ComPtr<IDXGIDevice1> dxgiDev1;
        if (SUCCEEDED(device.As(&dxgiDev1)) && dxgiDev1) {
            dxgiDev1->SetMaximumFrameLatency(1u);
        }

        device.As(&videoDevice);
        context.As(&videoContext);
        context.As(&videoContext1);

        ComPtr<IDXGIDevice> dxgiDev;
        if (FAILED(device.As(&dxgiDev))) return false;
        ComPtr<IDXGIAdapter> adapter;
        if (FAILED(dxgiDev->GetAdapter(&adapter))) return false;
        ComPtr<IDXGIFactory2> factory;
        if (FAILED(adapter->GetParent(IID_PPV_ARGS(&factory)))) return false;

        DXGI_SWAP_CHAIN_DESC1 scd{};
        scd.Width = static_cast<UINT>(viewW);
        scd.Height = static_cast<UINT>(viewH);
        scd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        scd.SampleDesc.Count = 1;
        scd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        scd.BufferCount = 2;
        scd.Scaling = DXGI_SCALING_NONE;
        scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        scd.AlphaMode = DXGI_ALPHA_MODE_IGNORE;

        hr = factory->CreateSwapChainForHwnd(device.Get(), hwnd, &scd, nullptr, nullptr, &swapChain);
        if (FAILED(hr)) {
            scd.Scaling = DXGI_SCALING_STRETCH;
            hr = factory->CreateSwapChainForHwnd(device.Get(), hwnd, &scd, nullptr, nullptr, &swapChain);
        }
        if (FAILED(hr)) {
            scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
            hr = factory->CreateSwapChainForHwnd(device.Get(), hwnd, &scd, nullptr, nullptr, &swapChain);
            if (FAILED(hr)) return false;
        }

        swapChainW = viewW;
        swapChainH = viewH;
        viewportDirty = false;
        RebuildSwapChainViewsLocked();
        PendingSurfaceNotifications ignored{};
        if (!InitH264DecoderLocked(/*allowHardware=*/true, ignored)) {
            return false;
        }

        presentRequestedEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!presentRequestedEvent) {
            return false;
        }
        presentThread = std::thread([this]() { PresentLoop(); });
        RequestPresent();
        return true;
    }

    void ReleasePictureSurfaceLocked() {
        lumaStagingTex.Reset();
        lumaStagingW = 0;
        lumaStagingH = 0;
        backBufferOutputView.Reset();
        pictureInputView.Reset();
        videoProcessor.Reset();
        processorEnum.Reset();
        pictureTex.Reset();
        surfaceTexW = 0;
        surfaceTexH = 0;
        useVideoProcessor = false;
    }

    void RebuildSwapChainViewsLocked() {
        rtv.Reset();
        backBufferOutputView.Reset();
        if (!swapChain || !device) return;
        ComPtr<ID3D11Texture2D> backBuf;
        if (SUCCEEDED(swapChain->GetBuffer(0, IID_PPV_ARGS(&backBuf))) && backBuf) {
            device->CreateRenderTargetView(backBuf.Get(), nullptr, &rtv);
            if (useVideoProcessor && videoDevice && processorEnum) {
                D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
                ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
                ovd.Texture2D.MipSlice = 0;
                if (FAILED(videoDevice->CreateVideoProcessorOutputView(
                        backBuf.Get(), processorEnum.Get(), &ovd, &backBufferOutputView))) {
                    backBufferOutputView.Reset();
                }
            }
        }
    }

    bool EnsurePictureSurfaceLocked() {
        uint32_t evenPlaneW = (planeW + 1u) & ~1u;
        uint32_t evenPlaneH = (planeH + 1u) & ~1u;
        if (evenPlaneW == 0 || evenPlaneH == 0 || !device) return false;

        if (useVideoProcessor && pictureTex && videoProcessor && pictureInputView
            && surfaceTexW == evenPlaneW && surfaceTexH == evenPlaneH
            && surfaceDisplayRect.left == displayRect.left
            && surfaceDisplayRect.top == displayRect.top
            && surfaceDisplayRect.right == displayRect.right
            && surfaceDisplayRect.bottom == displayRect.bottom
            && surfaceColorSpace == colorSpace) {
            return true;
        }

        ReleasePictureSurfaceLocked();

        if (videoDevice && videoContext) {
            D3D11_TEXTURE2D_DESC td{};
            td.Width = evenPlaneW;
            td.Height = evenPlaneH;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = DXGI_FORMAT_NV12;
            td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = 0;

            ComPtr<ID3D11Texture2D> nv12Tex;
            if (SUCCEEDED(device->CreateTexture2D(&td, nullptr, &nv12Tex)) && nv12Tex) {
                D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd{};
                cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
                cd.InputFrameRate.Numerator = 60;
                cd.InputFrameRate.Denominator = 1;
                cd.InputWidth = evenPlaneW;
                cd.InputHeight = evenPlaneH;
                cd.OutputFrameRate.Numerator = 60;
                cd.OutputFrameRate.Denominator = 1;
                cd.OutputWidth = (std::max)(2u, visibleW);
                cd.OutputHeight = (std::max)(2u, visibleH);
                cd.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;

                ComPtr<ID3D11VideoProcessorEnumerator> vpEnum;
                ComPtr<ID3D11VideoProcessor> vp;
                ComPtr<ID3D11VideoProcessorInputView> inView;
                if (SUCCEEDED(videoDevice->CreateVideoProcessorEnumerator(&cd, &vpEnum)) && vpEnum
                    && SUCCEEDED(videoDevice->CreateVideoProcessor(vpEnum.Get(), 0, &vp)) && vp) {
                    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
                    ivd.FourCC = 0;
                    ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
                    ivd.Texture2D.MipSlice = 0;
                    ivd.Texture2D.ArraySlice = 0;
                    if (SUCCEEDED(videoDevice->CreateVideoProcessorInputView(nv12Tex.Get(), vpEnum.Get(), &ivd, &inView)) && inView) {
                        pictureTex = nv12Tex;
                        processorEnum = vpEnum;
                        videoProcessor = vp;
                        pictureInputView = inView;
                        surfaceTexW = evenPlaneW;
                        surfaceTexH = evenPlaneH;
                        surfaceDisplayRect = displayRect;
                        surfaceColorSpace = colorSpace;
                        useVideoProcessor = true;

                        videoContext->VideoProcessorSetStreamAutoProcessingMode(videoProcessor.Get(), 0, FALSE);
                        videoContext->VideoProcessorSetStreamFrameFormat(videoProcessor.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
                        if (videoContext1) {
                            videoContext1->VideoProcessorSetStreamColorSpace1(videoProcessor.Get(), 0, colorSpace);
                            videoContext1->VideoProcessorSetOutputColorSpace1(videoProcessor.Get(), DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
                        } else {
                            D3D11_VIDEO_PROCESSOR_COLOR_SPACE streamCs{};
                            streamCs.Usage = 0;
                            streamCs.RGB_Range = 0;
                            streamCs.YCbCr_Matrix = isBt601 ? 0u : 1u;
                            streamCs.YCbCr_xvYCC = 0;
                            streamCs.Nominal_Range = isFullRange ? D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255
                                                                 : D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
                            videoContext->VideoProcessorSetStreamColorSpace(videoProcessor.Get(), 0, &streamCs);

                            D3D11_VIDEO_PROCESSOR_COLOR_SPACE outCs{};
                            outCs.Usage = 0;
                            outCs.RGB_Range = 0;
                            outCs.YCbCr_Matrix = 1;
                            outCs.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255;
                            videoContext->VideoProcessorSetOutputColorSpace(videoProcessor.Get(), &outCs);
                        }
                        videoContext->VideoProcessorSetStreamSourceRect(videoProcessor.Get(), 0, TRUE, &displayRect);

                        D3D11_VIDEO_COLOR bgColor{};
                        bgColor.RGBA.R = 0.0f;
                        bgColor.RGBA.G = 0.0f;
                        bgColor.RGBA.B = 0.0f;
                        bgColor.RGBA.A = 1.0f;
                        videoContext->VideoProcessorSetOutputBackgroundColor(videoProcessor.Get(), FALSE, &bgColor);

                        RebuildSwapChainViewsLocked();
                        return true;
                    }
                }
            }
        }

        // Software WARP fallback ONLY if ID3D11VideoDevice / VideoProcessor creation failed
        useVideoProcessor = false;
        EnsureFallbackShadersLocked();
        EnsureFallbackBgraTextureLocked(visibleW, visibleH);
        return (fallbackBgraTex != nullptr);
    }

    void EnsureFallbackBgraTextureLocked(uint32_t w, uint32_t h) {
        if (w == 0 || h == 0 || !device) return;
        if (fallbackBgraTex && fallbackBgraSrv) {
            D3D11_TEXTURE2D_DESC existing{};
            fallbackBgraTex->GetDesc(&existing);
            if (existing.Width == w && existing.Height == h) return;
        }
        fallbackBgraSrv.Reset();
        fallbackBgraTex.Reset();
        D3D11_TEXTURE2D_DESC td{};
        td.Width = w;
        td.Height = h;
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_DYNAMIC;
        td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        td.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (SUCCEEDED(device->CreateTexture2D(&td, nullptr, &fallbackBgraTex)) && fallbackBgraTex) {
            device->CreateShaderResourceView(fallbackBgraTex.Get(), nullptr, &fallbackBgraSrv);
        }
    }

    bool InitH264DecoderLocked(bool allowHardware, PendingSurfaceNotifications& notify) {
        decoder.Reset();
        swOutputSample.Reset();
        dxgiDeviceManager.Reset();
        dxgiResetToken = 0;
        isHardwareDecoder = false;

        HRESULT hr = CoCreateInstance(
            kClsidCmsH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&decoder));
        if (FAILED(hr) || !decoder) return false;

        ComPtr<IMFAttributes> attrs;
        if (SUCCEEDED(decoder->GetAttributes(&attrs)) && attrs) {
            attrs->SetUINT32(kCodecApiAvLowLatencyMode, 1u);
            if (allowHardware
                && MFGetAttributeUINT32(attrs.Get(), MF_SA_D3D11_AWARE, 0u) != 0u
                && CanDecodeH264Hardware(videoDevice.Get())) {
                UINT resetToken = 0;
                ComPtr<IMFDXGIDeviceManager> devMgr;
                if (SUCCEEDED(MFCreateDXGIDeviceManager(&resetToken, &devMgr)) && devMgr) {
                    if (SUCCEEDED(devMgr->ResetDevice(device.Get(), resetToken))) {
                        if (SUCCEEDED(decoder->ProcessMessage(
                                MFT_MESSAGE_SET_D3D_MANAGER,
                                reinterpret_cast<ULONG_PTR>(devMgr.Get())))) {
                            dxgiDeviceManager = devMgr;
                            dxgiResetToken = resetToken;
                            isHardwareDecoder = true;
                        }
                    }
                }
            }
        }

        ComPtr<IMFMediaType> inType;
        if (FAILED(MFCreateMediaType(&inType)) || !inType) return false;
        inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        inType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
        if (FAILED(decoder->SetInputType(0, inType.Get(), 0))) {
            MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, 960, 1280);
            if (FAILED(decoder->SetInputType(0, inType.Get(), 0))) return false;
        }

        if (!NegotiateNv12OutputLocked(notify)) return false;

        decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        return true;
    }

    bool NegotiateNv12OutputLocked(PendingSurfaceNotifications& notify) {
        if (!decoder) return false;
        for (DWORD i = 0; ; ++i) {
            ComPtr<IMFMediaType> avail;
            if (FAILED(decoder->GetOutputAvailableType(0, i, &avail)) || !avail) break;
            GUID sub{};
            if (FAILED(avail->GetGUID(MF_MT_SUBTYPE, &sub)) || sub != MFVideoFormat_NV12) continue;

            if (SUCCEEDED(decoder->SetOutputType(0, avail.Get(), 0))) {
                UINT32 fw = 0, fh = 0;
                if (SUCCEEDED(MFGetAttributeSize(avail.Get(), MF_MT_FRAME_SIZE, &fw, &fh)) && fw > 0 && fh > 0) {
                    planeW = fw;
                    planeH = fh;
                    displayRect = RECT{ 0, 0, static_cast<LONG>(fw), static_cast<LONG>(fh) };

                    // Read full MFVideoArea (OffsetX.value, OffsetY.value, Area.cx, Area.cy)
                    MFVideoArea area{};
                    UINT32 blobLen = 0;
                    if ((SUCCEEDED(avail->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, reinterpret_cast<UINT8*>(&area), sizeof(area), &blobLen)) && blobLen >= sizeof(area))
                        || (SUCCEEDED(avail->GetBlob(MF_MT_GEOMETRIC_APERTURE, reinterpret_cast<UINT8*>(&area), sizeof(area), &blobLen)) && blobLen >= sizeof(area))) {
                        LONG left = static_cast<LONG>(area.OffsetX.value);
                        LONG top  = static_cast<LONG>(area.OffsetY.value);
                        LONG cx   = area.Area.cx;
                        LONG cy   = area.Area.cy;
                        if (left >= 0 && top >= 0 && cx > 0 && cy > 0
                            && static_cast<uint32_t>(left + cx) <= fw
                            && static_cast<uint32_t>(top + cy) <= fh) {
                            displayRect.left   = left;
                            displayRect.top    = top;
                            displayRect.right  = left + cx;
                            displayRect.bottom = top + cy;
                        }
                    }

                    if (streamHintW > 0 && streamHintH > 0) {
                        uint32_t mbHintW = (streamHintW + 15u) & ~15u;
                        uint32_t mbHintH = (streamHintH + 15u) & ~15u;
                        uint32_t mbFw    = (fw + 15u) & ~15u;
                        uint32_t mbFh    = (fh + 15u) & ~15u;
                        if (streamHintW <= fw && streamHintH <= fh && mbHintW == mbFw && mbHintH == mbFh) {
                            displayRect.right  = (std::min)(displayRect.right,  displayRect.left + static_cast<LONG>(streamHintW));
                            displayRect.bottom = (std::min)(displayRect.bottom, displayRect.top  + static_cast<LONG>(streamHintH));
                        }
                    }

                    visibleW = static_cast<uint32_t>((std::max)(1L, displayRect.right - displayRect.left));
                    visibleH = static_cast<uint32_t>((std::max)(1L, displayRect.bottom - displayRect.top));

                    // BT.709 (HD >= 1280 or >= 921600 px) vs BT.601 + Studio (16..235) vs Full (0..255) range
                    UINT32 defaultMatrix = (fw >= 1280u || fh >= 1280u || (static_cast<uint64_t>(fw) * fh) >= 921600ULL)
                        ? 1u /* MFVideoTransferMatrix_BT709 */
                        : 2u /* MFVideoTransferMatrix_BT601 */;
                    isBt601 = (MFGetAttributeUINT32(avail.Get(), MF_MT_YUV_MATRIX, defaultMatrix) == 2u);
                    isFullRange = (MFGetAttributeUINT32(avail.Get(), MF_MT_VIDEO_NOMINAL_RANGE, 2u) == 1u);

                    if (isBt601) {
                        colorSpace = isFullRange
                            ? DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P601
                            : DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P601;
                    } else {
                        colorSpace = isFullRange
                            ? DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P709
                            : DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709;
                    }

                    UINT32 stRaw = 0;
                    if (SUCCEEDED(avail->GetUINT32(MF_MT_DEFAULT_STRIDE, &stRaw)) && stRaw != 0) {
                        nv12Stride = static_cast<int32_t>(stRaw);
                    } else {
                        nv12Stride = static_cast<int32_t>(planeW);
                    }
                }

                MFT_OUTPUT_STREAM_INFO osi{};
                decoder->GetOutputStreamInfo(0, &osi);
                uint32_t absStride = static_cast<uint32_t>(std::abs(nv12Stride));
                outSampleSize = (std::max)(osi.cbSize, static_cast<DWORD>(absStride * planeH * 3u / 2u));

                swOutputSample.Reset();
                if (!isHardwareDecoder && !(osi.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
                    ComPtr<IMFMediaBuffer> buf2d;
                    if (SUCCEEDED(MFCreate2DMediaBuffer(planeW, planeH, kNv12FourCC, FALSE, &buf2d)) && buf2d) {
                        ComPtr<IMFSample> samp;
                        if (SUCCEEDED(MFCreateSample(&samp)) && samp) {
                            samp->AddBuffer(buf2d.Get());
                            swOutputSample = samp;
                        }
                    }
                }

                EnsurePictureSurfaceLocked();

                if (hasReceivedBitstream && visibleW > 0 && visibleH > 0
                    && (visibleW != lastReportedW || visibleH != lastReportedH)) {
                    lastReportedW = visibleW;
                    lastReportedH = visibleH;
                    notify.resolutionChanged = true;
                    notify.resW = visibleW;
                    notify.resH = visibleH;
                }
                return true;
            }
        }
        return false;
    }

    // Replicates the last even 2-pixel NV12 strip across macroblock padding (1:1 VideoRenderer.FillPadding)
    void FillPaddingLocked() {
        if (!pictureTex || !context) return;
        LONG evenRight = (displayRect.right + 1L) & ~1L;
        if (evenRight - 2L >= displayRect.left) {
            D3D11_BOX srcBox{};
            srcBox.left   = static_cast<UINT>(evenRight - 2L);
            srcBox.top    = 0u;
            srcBox.front  = 0u;
            srcBox.right  = static_cast<UINT>(evenRight);
            srcBox.bottom = surfaceTexH;
            srcBox.back   = 1u;
            for (UINT x = static_cast<UINT>(evenRight); x + 2u <= surfaceTexW; x += 2u) {
                context->CopySubresourceRegion(pictureTex.Get(), 0u, x, 0u, 0u, pictureTex.Get(), 0u, &srcBox);
            }
        }

        LONG evenBottom = (displayRect.bottom + 1L) & ~1L;
        if (evenBottom - 2L >= displayRect.top) {
            D3D11_BOX srcBox{};
            srcBox.left   = 0u;
            srcBox.top    = static_cast<UINT>(evenBottom - 2L);
            srcBox.front  = 0u;
            srcBox.right  = surfaceTexW;
            srcBox.bottom = static_cast<UINT>(evenBottom);
            srcBox.back   = 1u;
            for (UINT y = static_cast<UINT>(evenBottom); y + 2u <= surfaceTexH; y += 2u) {
                context->CopySubresourceRegion(pictureTex.Get(), 0u, 0u, y, 0u, pictureTex.Get(), 0u, &srcBox);
            }
        }
    }

    HRESULT BlitVideoProcessorLocked(ID3D11VideoProcessorOutputView* targetView, const RECT& destRect, const RECT& targetBounds) {
        if (!videoContext || !videoProcessor || !pictureInputView || !targetView) return E_FAIL;
        videoContext->VideoProcessorSetStreamSourceRect(videoProcessor.Get(), 0u, TRUE, &displayRect);
        videoContext->VideoProcessorSetStreamDestRect(videoProcessor.Get(), 0u, TRUE, &destRect);
        videoContext->VideoProcessorSetOutputTargetRect(videoProcessor.Get(), TRUE, &targetBounds);

        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = pictureInputView.Get();
        return videoContext->VideoProcessorBlt(videoProcessor.Get(), targetView, 0u, 1u, &stream);
    }

    bool SampleTopBarLumaLocked(float& outAvgLuma) {
        if (!hasValidPicture || visibleW == 0 || visibleH == 0) return false;

        float vpX = 0.0f, vpY = 0.0f, vpW = 1.0f, vpH = 1.0f;
        ComputeAspectViewport(vpX, vpY, vpW, vpH);
        double normTopHeight = std::clamp(35.0 / (std::max)(35.0, static_cast<double>(vpH)), 0.03, 0.14);

        if (useVideoProcessor && pictureTex && device && context) {
            int visWi = static_cast<int>(visibleW);
            int visHi = static_cast<int>(visibleH);
            int x0 = displayRect.left;
            int y0 = displayRect.top;
            int x1 = displayRect.left + visWi;
            int y1 = displayRect.top + (std::max)(2, static_cast<int>(std::ceil(normTopHeight * visHi)));

            int boxLeft   = (std::max)(0, x0 & ~1);
            int boxTop    = (std::max)(0, y0 & ~1);
            int boxRight  = (std::min)(static_cast<int>(surfaceTexW), (x1 + 1) & ~1);
            int boxBottom = (std::min)(static_cast<int>(surfaceTexH), (y1 + 1) & ~1);
            int boxW = boxRight - boxLeft;
            int boxH = boxBottom - boxTop;
            if (boxW <= 0 || boxH <= 0) return false;

            if (!lumaStagingTex || lumaStagingW != static_cast<uint32_t>(boxW) || lumaStagingH != static_cast<uint32_t>(boxH)) {
                lumaStagingTex.Reset();
                D3D11_TEXTURE2D_DESC sd{};
                sd.Width = static_cast<UINT>(boxW);
                sd.Height = static_cast<UINT>(boxH);
                sd.MipLevels = 1;
                sd.ArraySize = 1;
                sd.Format = DXGI_FORMAT_NV12;
                sd.SampleDesc.Count = 1;
                sd.Usage = D3D11_USAGE_STAGING;
                sd.BindFlags = 0;
                sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                if (FAILED(device->CreateTexture2D(&sd, nullptr, &lumaStagingTex)) || !lumaStagingTex) {
                    return false;
                }
                lumaStagingW = static_cast<uint32_t>(boxW);
                lumaStagingH = static_cast<uint32_t>(boxH);
            }

            D3D11_BOX srcBox{};
            srcBox.left   = static_cast<UINT>(boxLeft);
            srcBox.top    = static_cast<UINT>(boxTop);
            srcBox.front  = 0u;
            srcBox.right  = static_cast<UINT>(boxRight);
            srcBox.bottom = static_cast<UINT>(boxBottom);
            srcBox.back   = 1u;
            context->CopySubresourceRegion(lumaStagingTex.Get(), 0u, 0u, 0u, 0u, pictureTex.Get(), 0u, &srcBox);

            D3D11_MAPPED_SUBRESOURCE mapped{};
            if (FAILED(context->Map(lumaStagingTex.Get(), 0u, D3D11_MAP_READ, 0u, &mapped))) {
                return false;
            }
            double sum = 0.0;
            const auto* basePtr = static_cast<const uint8_t*>(mapped.pData);
            int spanW = (std::max)(1, x1 - x0);
            int spanH = (std::max)(1, y1 - y0);
            for (int r = 0; r < 4; ++r) {
                int sy = std::clamp(y0 + (std::min)(static_cast<int>((r + 0.5) / 4.0 * spanH), spanH - 1), boxTop, boxBottom - 1) - boxTop;
                const uint8_t* rowPtr = basePtr + static_cast<size_t>(sy) * mapped.RowPitch;
                for (int c = 0; c < 8; ++c) {
                    int sx = std::clamp(x0 + (std::min)(static_cast<int>((c + 0.5) / 8.0 * spanW), spanW - 1), boxLeft, boxRight - 1) - boxLeft;
                    uint8_t yByte = rowPtr[sx];
                    if (isFullRange) {
                        sum += static_cast<double>(yByte) / 255.0;
                    } else {
                        sum += std::clamp((static_cast<double>(yByte) - 16.0) / 219.0, 0.0, 1.0);
                    }
                }
            }
            context->Unmap(lumaStagingTex.Get(), 0u);
            outAvgLuma = static_cast<float>(sum / 32.0);
            return true;
        }

        if (!fallbackBgra.empty()) {
            int spanW = static_cast<int>(visibleW);
            int spanH = (std::max)(1, static_cast<int>(std::ceil(normTopHeight * visibleH)));
            double sum = 0.0;
            for (int r = 0; r < 4; ++r) {
                int sy = (std::min)(static_cast<int>((r + 0.5) / 4.0 * spanH), static_cast<int>(visibleH) - 1);
                for (int c = 0; c < 8; ++c) {
                    int sx = (std::min)(static_cast<int>((c + 0.5) / 8.0 * spanW), static_cast<int>(visibleW) - 1);
                    size_t idx = (static_cast<size_t>(sy) * visibleW + static_cast<size_t>(sx)) * 4u;
                    double b = fallbackBgra[idx + 0u] / 255.0;
                    double g = fallbackBgra[idx + 1u] / 255.0;
                    double cr = fallbackBgra[idx + 2u] / 255.0;
                    sum += 0.2126 * cr + 0.7152 * g + 0.0722 * b;
                }
            }
            outAvgLuma = static_cast<float>(sum / 32.0);
            return true;
        }
        return false;
    }

    void DispatchNotifications(const PendingSurfaceNotifications& notify) {
        if (!eventCb) return;
        if (notify.resolutionChanged) {
            eventCb(OM_SURFACE_EVENT_RESOLUTION_CHANGED, 0, 0, 0,
                    static_cast<float>(notify.resW), static_cast<float>(notify.resH),
                    0, 0, 0, 0, 0, 0, nullptr);
        }
        if (notify.syncFrameNeeded) {
            eventCb(OM_SURFACE_EVENT_SYNC_FRAME_NEEDED, 0, 0, 0,
                    0, 0, 0, 0, 0, 0, 0, 0, nullptr);
        }
        if (notify.lumaUpdated) {
            eventCb(OM_SURFACE_EVENT_LUMA_UPDATED, 0, 0, 0,
                    notify.lumaValue, 0, 0, 0, 0, 0, 0, 0, nullptr);
        }
    }

    void TriggerDecodeRecoveryLocked(PendingSurfaceNotifications& notify) {
        if (decoder) {
            decoder->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
        }
        awaitingKeyFrame = true;
        if (!recoveredFromFailure) {
            recoveredFromFailure = true;
            notify.syncFrameNeeded = true;
        }
    }

    int FeedDecoderBufferLocked(const uint8_t* prefix, uint32_t prefixLen, const uint8_t* body, uint32_t bodyLen, int64_t ptsUs, PendingSurfaceNotifications& notify) {
        uint32_t totalLen = prefixLen + bodyLen;
        ComPtr<IMFMediaBuffer> inBuf;
        if (FAILED(MFCreateMemoryBuffer(totalLen, &inBuf)) || !inBuf) return -1;
        BYTE* dst = nullptr;
        if (FAILED(inBuf->Lock(&dst, nullptr, nullptr))) return -1;
        if (prefixLen > 0 && prefix) {
            std::memcpy(dst, prefix, prefixLen);
        }
        std::memcpy(dst + prefixLen, body, bodyLen);
        inBuf->Unlock();
        inBuf->SetCurrentLength(totalLen);

        ComPtr<IMFSample> inSample;
        if (FAILED(MFCreateSample(&inSample)) || !inSample) return -1;
        inSample->AddBuffer(inBuf.Get());
        inSample->SetSampleTime(ptsUs * 10);

        HRESULT hr = decoder->ProcessInput(0, inSample.Get(), 0);
        if (hr == MF_E_NOTACCEPTING) {
            DrainOutputsLocked(notify);
            hr = decoder->ProcessInput(0, inSample.Get(), 0);
        }
        if (FAILED(hr)) {
            TriggerDecodeRecoveryLocked(notify);
            return -1;
        }
        if (!DrainOutputsLocked(notify)) {
            return -1;
        }
        return 0;
    }

    int SubmitNal(const uint8_t* data, uint32_t len, int64_t ptsUs) {
        if (!data || len == 0) return -1;
        PendingSurfaceNotifications notify{};
        int rc = 0;

        {
            std::lock_guard<std::recursive_mutex> lk(mtx);
            if (!decoder) return -1;
            hasReceivedBitstream = true;

            AnnexBScanResult scan = ScanAnnexBNals(data, len);
            if (scan.hasSps) cachedSps = std::move(scan.spsNal);
            if (scan.hasPps) cachedPps = std::move(scan.ppsNal);

            // Config-only packet (SPS/PPS without slice): flush MFT on mid-stream resize, cache parameter sets, and gate until IDR
            if ((scan.hasSps || scan.hasPps) && !scan.hasIdr && !scan.hasNonIdrSlice) {
                if (hasDecodedAnyFrame && decoder) {
                    decoder->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
                }
                awaitingKeyFrame = true;
                recoveredFromFailure = false;
                return 0;
            }

            if (awaitingKeyFrame) {
                if (!scan.hasIdr) {
                    return 0; // Drop orphan P-frames while awaiting IDR keyframe
                }
                awaitingKeyFrame = false;
            }

            // Prepend cached SPS/PPS onto IDR keyframes whenever not already inline in this access unit
            std::vector<uint8_t> prefix;
            if (scan.hasIdr) {
                if (!scan.hasSps && !cachedSps.empty()) {
                    prefix.insert(prefix.end(), cachedSps.begin(), cachedSps.end());
                }
                if (!scan.hasPps && !cachedPps.empty()) {
                    prefix.insert(prefix.end(), cachedPps.begin(), cachedPps.end());
                }
            }

            rc = FeedDecoderBufferLocked(
                prefix.empty() ? nullptr : prefix.data(),
                static_cast<uint32_t>(prefix.size()),
                data,
                len,
                ptsUs,
                notify);

            // Automatic software MFT fallback if a broken hybrid-GPU driver fails D3D11VA on the first IDR
            if (rc != 0 && isHardwareDecoder && !hasDecodedAnyFrame && scan.hasIdr) {
                PendingSurfaceNotifications fallbackNotify{};
                if (InitH264DecoderLocked(/*allowHardware=*/false, fallbackNotify)) {
                    awaitingKeyFrame = false;
                    recoveredFromFailure = false;
                    notify.syncFrameNeeded = false;
                    rc = FeedDecoderBufferLocked(
                        prefix.empty() ? nullptr : prefix.data(),
                        static_cast<uint32_t>(prefix.size()),
                        data,
                        len,
                        ptsUs,
                        notify);
                    if (fallbackNotify.resolutionChanged) {
                        notify.resolutionChanged = true;
                        notify.resW = fallbackNotify.resW;
                        notify.resH = fallbackNotify.resH;
                    }
                }
            }
        }

        DispatchNotifications(notify);
        return rc;
    }

    bool DrainOutputsLocked(PendingSurfaceNotifications& notify) {
        while (true) {
            MFT_OUTPUT_STREAM_INFO osi{};
            if (FAILED(decoder->GetOutputStreamInfo(0, &osi))) {
                TriggerDecodeRecoveryLocked(notify);
                return false;
            }

            ComPtr<IMFSample> callerSample;
            MFT_OUTPUT_DATA_BUFFER odb{};
            odb.dwStreamID = 0;

            if (!(osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES))) {
                if (swOutputSample) {
                    odb.pSample = swOutputSample.Get();
                } else {
                    DWORD allocSz = (std::max)(outSampleSize, static_cast<DWORD>(2560u * 1600u * 3u / 2u));
                    ComPtr<IMFMediaBuffer> outBuf;
                    if (FAILED(MFCreateMemoryBuffer(allocSz, &outBuf))) break;
                    MFCreateSample(&callerSample);
                    callerSample->AddBuffer(outBuf.Get());
                    odb.pSample = callerSample.Get();
                }
            }

            DWORD status = 0;
            HRESULT hr = decoder->ProcessOutput(0, 1, &odb, &status);
            if (odb.pEvents) odb.pEvents->Release();

            if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
                NegotiateNv12OutputLocked(notify);
                continue;
            }
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) {
                return true;
            }
            if (FAILED(hr)) {
                if ((osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES))
                    && odb.pSample && odb.pSample != swOutputSample.Get() && odb.pSample != callerSample.Get()) {
                    odb.pSample->Release();
                }
                TriggerDecodeRecoveryLocked(notify);
                return false;
            }

            IMFSample* readySample = odb.pSample ? odb.pSample : callerSample.Get();
            if (readySample) {
                UploadSampleAndRenderLocked(readySample, notify);
                if (odb.pSample && odb.pSample != swOutputSample.Get() && odb.pSample != callerSample.Get()) {
                    odb.pSample->Release();
                }
            }
        }
        return true;
    }

    void UploadSampleAndRenderLocked(IMFSample* sample, PendingSurfaceNotifications& notify) {
        if (!sample) return;
        EnsurePictureSurfaceLocked();

        if (useVideoProcessor && pictureTex && context) {
            bool copied = false;
            ComPtr<IMFMediaBuffer> firstBuf;
            if (SUCCEEDED(sample->GetBufferByIndex(0, &firstBuf)) && firstBuf) {
                // 1. Zero-Copy Hardware D3D11VA Texture Path (IMFDXGIBuffer -> GPU CopySubresourceRegion)
                ComPtr<IMFDXGIBuffer> dxgiBuf;
                if (SUCCEEDED(firstBuf.As(&dxgiBuf)) && dxgiBuf) {
                    ComPtr<ID3D11Texture2D> decodedTex;
                    UINT subIdx = 0;
                    if (SUCCEEDED(dxgiBuf->GetResource(IID_PPV_ARGS(&decodedTex))) && decodedTex) {
                        dxgiBuf->GetSubresourceIndex(&subIdx);
                        D3D11_TEXTURE2D_DESC srcDesc{};
                        decodedTex->GetDesc(&srcDesc);
                        D3D11_BOX box{};
                        box.left   = 0u;
                        box.top    = 0u;
                        box.front  = 0u;
                        box.right  = (std::min)(surfaceTexW, srcDesc.Width);
                        box.bottom = (std::min)(surfaceTexH, srcDesc.Height);
                        box.back   = 1u;
                        context->CopySubresourceRegion(pictureTex.Get(), 0u, 0u, 0u, 0u, decodedTex.Get(), subIdx, &box);
                        copied = true;
                    }
                }

                // 2. Software MFT 2D Buffer Fallback (IMF2DBuffer -> GPU UpdateSubresource into NV12 texture)
                if (!copied) {
                    ComPtr<IMF2DBuffer> buf2d;
                    if (SUCCEEDED(firstBuf.As(&buf2d)) && buf2d) {
                        BYTE* scanline0 = nullptr;
                        LONG pitch = 0;
                        if (SUCCEEDED(buf2d->Lock2D(&scanline0, &pitch))) {
                            if (pitch > 0 && scanline0) {
                                context->UpdateSubresource(pictureTex.Get(), 0u, nullptr, scanline0, static_cast<UINT>(pitch), 0u);
                                copied = true;
                            }
                            buf2d->Unlock2D();
                        }
                    }
                }
            }

            // 3. Contiguous Buffer Fallback into NV12 texture
            if (!copied) {
                ComPtr<IMFMediaBuffer> contig;
                if (SUCCEEDED(sample->ConvertToContiguousBuffer(&contig)) && contig) {
                    BYTE* raw = nullptr;
                    DWORD curLen = 0;
                    if (SUCCEEDED(contig->Lock(&raw, nullptr, &curLen)) && raw) {
                        uint32_t absStride = (std::max)(planeW, static_cast<uint32_t>(std::abs(nv12Stride)));
                        if (curLen >= absStride * surfaceTexH * 3u / 2u) {
                            context->UpdateSubresource(pictureTex.Get(), 0u, nullptr, raw, absStride, 0u);
                            copied = true;
                        } else if (curLen >= absStride * visibleH * 3u / 2u) {
                            std::vector<uint8_t> packed(static_cast<size_t>(surfaceTexW) * surfaceTexH * 3u / 2u, 0u);
                            uint32_t copyW = (std::min)(surfaceTexW, absStride);
                            uint32_t copyYRows = (std::min)(surfaceTexH, visibleH);
                            for (uint32_t r = 0; r < copyYRows; ++r) {
                                std::memcpy(packed.data() + static_cast<size_t>(r) * surfaceTexW, raw + static_cast<size_t>(r) * absStride, copyW);
                            }
                            const uint8_t* srcUv = raw + static_cast<size_t>(absStride) * copyYRows;
                            uint8_t* dstUv = packed.data() + static_cast<size_t>(surfaceTexW) * surfaceTexH;
                            uint32_t copyUvRows = (std::min)(surfaceTexH / 2u, copyYRows / 2u);
                            for (uint32_t r = 0; r < copyUvRows; ++r) {
                                std::memcpy(dstUv + static_cast<size_t>(r) * surfaceTexW, srcUv + static_cast<size_t>(r) * absStride, copyW);
                            }
                            context->UpdateSubresource(pictureTex.Get(), 0u, nullptr, packed.data(), surfaceTexW, 0u);
                            copied = true;
                        }
                        contig->Unlock();
                    }
                }
            }

            if (copied) {
                FillPaddingLocked();
                hasValidPicture = true;
                hasDecodedAnyFrame = true;
                recoveredFromFailure = false;

                ULONGLONG nowTick = GetTickCount64();
                if (nowTick - lastLumaSampleTickMs >= kLumaSampleIntervalMs) {
                    float avgLuma = 0.0f;
                    if (SampleTopBarLumaLocked(avgLuma)) {
                        lastLumaSampleTickMs = nowTick;
                        notify.lumaUpdated = true;
                        notify.lumaValue = avgLuma;
                    }
                }
                RequestPresent();
            }
            return;
        }

        // WARP-only HLSL fallback path (used ONLY if ID3D11VideoDevice creation failed)
        ComPtr<IMFMediaBuffer> buf;
        if (FAILED(sample->ConvertToContiguousBuffer(&buf)) || !buf) return;
        BYTE* raw = nullptr;
        DWORD curLen = 0;
        if (FAILED(buf->Lock(&raw, nullptr, &curLen)) || !raw) return;

        EnsureFallbackBgraTextureLocked(visibleW, visibleH);
        uint32_t absStride = (std::max)(planeW, static_cast<uint32_t>(std::abs(nv12Stride)));
        uint32_t effPlaneH = (curLen >= absStride * planeH * 3u / 2u) ? planeH : visibleH;

        if (fallbackBgraTex && curLen >= absStride * static_cast<uint32_t>(displayRect.bottom)) {
            fallbackBgra.resize(static_cast<size_t>(visibleW) * visibleH * 4u);
            ConvertNv12CropToBgraFallback(raw, static_cast<int32_t>(absStride), displayRect, effPlaneH, isBt601, isFullRange, fallbackBgra.data(), visibleW * 4u);

            D3D11_MAPPED_SUBRESOURCE mapped{};
            if (SUCCEEDED(context->Map(fallbackBgraTex.Get(), 0u, D3D11_MAP_WRITE_DISCARD, 0u, &mapped))) {
                for (uint32_t y = 0; y < visibleH; ++y) {
                    std::memcpy(
                        static_cast<uint8_t*>(mapped.pData) + static_cast<size_t>(y) * mapped.RowPitch,
                        fallbackBgra.data() + static_cast<size_t>(y) * visibleW * 4u,
                        static_cast<size_t>(visibleW) * 4u);
                }
                context->Unmap(fallbackBgraTex.Get(), 0u);
            }
            hasValidPicture = true;
            hasDecodedAnyFrame = true;
            recoveredFromFailure = false;
        }
        buf->Unlock();

        ULONGLONG nowTick = GetTickCount64();
        if (nowTick - lastLumaSampleTickMs >= kLumaSampleIntervalMs) {
            float avgLuma = 0.0f;
            if (SampleTopBarLumaLocked(avgLuma)) {
                lastLumaSampleTickMs = nowTick;
                notify.lumaUpdated = true;
                notify.lumaValue = avgLuma;
            }
        }
        RequestPresent();
    }

    bool PrepareBackBufferForPresentLocked() {
        if (!swapChain || !context) return false;

        if (useVideoProcessor && hasValidPicture && videoContext && videoProcessor && pictureInputView) {
            if (!backBufferOutputView && videoDevice && processorEnum) {
                ComPtr<ID3D11Texture2D> backBuf;
                if (SUCCEEDED(swapChain->GetBuffer(0, IID_PPV_ARGS(&backBuf))) && backBuf) {
                    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
                    ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
                    ovd.Texture2D.MipSlice = 0;
                    videoDevice->CreateVideoProcessorOutputView(backBuf.Get(), processorEnum.Get(), &ovd, &backBufferOutputView);
                }
            }
            if (backBufferOutputView) {
                float vpX = 0.0f, vpY = 0.0f, vpW = 1.0f, vpH = 1.0f;
                ComputeAspectViewport(vpX, vpY, vpW, vpH);
                RECT destRect{
                    static_cast<LONG>(std::lround(vpX)),
                    static_cast<LONG>(std::lround(vpY)),
                    static_cast<LONG>(std::lround(vpX + vpW)),
                    static_cast<LONG>(std::lround(vpY + vpH))
                };
                RECT targetBounds{ 0, 0, static_cast<LONG>(swapChainW), static_cast<LONG>(swapChainH) };
                if (SUCCEEDED(BlitVideoProcessorLocked(backBufferOutputView.Get(), destRect, targetBounds))) {
                    return true;
                }
            }
        }

        if (!rtv) return false;
        const float clearColor[4] = { 0.0f, 0.0f, 0.0f, 1.0f };
        context->ClearRenderTargetView(rtv.Get(), clearColor);

        if (!useVideoProcessor && hasValidPicture && fallbackBgraSrv && vs && ps && sampler) {
            float vpX = 0.0f, vpY = 0.0f, vpW = 1.0f, vpH = 1.0f;
            ComputeAspectViewport(vpX, vpY, vpW, vpH);

            D3D11_VIEWPORT vp{};
            vp.TopLeftX = vpX;
            vp.TopLeftY = vpY;
            vp.Width = vpW;
            vp.Height = vpH;
            vp.MinDepth = 0.0f;
            vp.MaxDepth = 1.0f;

            ID3D11RenderTargetView* rtvs[] = { rtv.Get() };
            context->OMSetRenderTargets(1, rtvs, nullptr);
            context->RSSetViewports(1, &vp);
            context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            context->IASetInputLayout(nullptr);
            context->VSSetShader(vs.Get(), nullptr, 0);
            context->PSSetShader(ps.Get(), nullptr, 0);
            ID3D11ShaderResourceView* srvs[] = { fallbackBgraSrv.Get() };
            context->PSSetShaderResources(0, 1, srvs);
            ID3D11SamplerState* samps[] = { sampler.Get() };
            context->PSSetSamplers(0, 1, samps);
            context->Draw(3, 0);

            ID3D11ShaderResourceView* nullSrv[] = { nullptr };
            context->PSSetShaderResources(0, 1, nullSrv);
        }
        return true;
    }

    // Dedicated background presentation loop (1:1 VideoRenderer.PresentLoop):
    // Runs ResizeBuffers + VideoProcessorBlt under mtx, then releases mtx BEFORE swapChain->Present(0, 0)
    // so neither H.264 decoding nor Win32 WndProc input/sizing ever stalls on DXGI Present!
    void PresentLoop() {
        while (true) {
            DWORD waitRc = WaitForSingleObject(presentRequestedEvent, INFINITE);
            if (waitRc != WAIT_OBJECT_0 || disposed.load()) {
                break;
            }

            ComPtr<IDXGISwapChain1> scToPresent;
            {
                std::lock_guard<std::recursive_mutex> lk(mtx);
                if (disposed.load()) {
                    break;
                }
                if (holdPresentation.load()) {
                    continue;
                }
                if (!swapChain || !context) {
                    continue;
                }

                if (viewportDirty || viewW != swapChainW || viewH != swapChainH) {
                    viewportDirty = false;
                    context->OMSetRenderTargets(0, nullptr, nullptr);
                    rtv.Reset();
                    backBufferOutputView.Reset();
                    if (SUCCEEDED(swapChain->ResizeBuffers(
                            2,
                            static_cast<UINT>(viewW),
                            static_cast<UINT>(viewH),
                            DXGI_FORMAT_B8G8R8A8_UNORM,
                            0))) {
                        swapChainW = viewW;
                        swapChainH = viewH;
                    }
                    RebuildSwapChainViewsLocked();
                }

                if (PrepareBackBufferForPresentLocked()) {
                    scToPresent = swapChain;
                }
            }

            if (scToPresent && !disposed.load()) {
                scToPresent->Present(0, 0);
            }
        }
    }

    int CaptureBgraLocked(uint8_t* outBgra, uint32_t capacity, int32_t* outW, int32_t* outH) {
        if (!hasValidPicture || visibleW == 0 || visibleH == 0) return -1;
        *outW = static_cast<int32_t>(visibleW);
        *outH = static_cast<int32_t>(visibleH);
        uint64_t needed64 = static_cast<uint64_t>(visibleW) * visibleH * 4ULL;
        if (needed64 > 0x7FFFFFFFULL) return -1;
        uint32_t needed = static_cast<uint32_t>(needed64);
        if (!outBgra) return static_cast<int>(needed);
        if (capacity < needed) return -1;

        // Zero-per-frame-overhead 1:1 GPU VideoProcessorBlt capture (1:1 VideoRenderer.TryCaptureFrame)
        if (useVideoProcessor && device && context && videoDevice && processorEnum && videoProcessor && pictureInputView) {
            D3D11_TEXTURE2D_DESC rtDesc{};
            rtDesc.Width = visibleW;
            rtDesc.Height = visibleH;
            rtDesc.MipLevels = 1;
            rtDesc.ArraySize = 1;
            rtDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            rtDesc.SampleDesc.Count = 1;
            rtDesc.Usage = D3D11_USAGE_DEFAULT;
            rtDesc.BindFlags = D3D11_BIND_RENDER_TARGET;

            ComPtr<ID3D11Texture2D> rtTex;
            if (FAILED(device->CreateTexture2D(&rtDesc, nullptr, &rtTex)) || !rtTex) return -1;

            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
            ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            ovd.Texture2D.MipSlice = 0;
            ComPtr<ID3D11VideoProcessorOutputView> capView;
            if (FAILED(videoDevice->CreateVideoProcessorOutputView(rtTex.Get(), processorEnum.Get(), &ovd, &capView)) || !capView) {
                return -1;
            }

            RECT nativeRect{ 0, 0, static_cast<LONG>(visibleW), static_cast<LONG>(visibleH) };
            if (FAILED(BlitVideoProcessorLocked(capView.Get(), nativeRect, nativeRect))) {
                return -1;
            }

            D3D11_TEXTURE2D_DESC stDesc{};
            stDesc.Width = visibleW;
            stDesc.Height = visibleH;
            stDesc.MipLevels = 1;
            stDesc.ArraySize = 1;
            stDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            stDesc.SampleDesc.Count = 1;
            stDesc.Usage = D3D11_USAGE_STAGING;
            stDesc.BindFlags = 0;
            stDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

            ComPtr<ID3D11Texture2D> stageTex;
            if (FAILED(device->CreateTexture2D(&stDesc, nullptr, &stageTex)) || !stageTex) return -1;
            context->CopyResource(stageTex.Get(), rtTex.Get());

            D3D11_MAPPED_SUBRESOURCE mapped{};
            if (FAILED(context->Map(stageTex.Get(), 0u, D3D11_MAP_READ, 0u, &mapped))) return -1;
            const auto* srcBytes = static_cast<const uint8_t*>(mapped.pData);
            size_t rowBytes = static_cast<size_t>(visibleW) * 4u;
            for (uint32_t y = 0; y < visibleH; ++y) {
                std::memcpy(outBgra + static_cast<size_t>(y) * rowBytes, srcBytes + static_cast<size_t>(y) * mapped.RowPitch, rowBytes);
            }
            context->Unmap(stageTex.Get(), 0u);
            return static_cast<int>(needed);
        }

        if (fallbackBgra.size() >= needed) {
            std::memcpy(outBgra, fallbackBgra.data(), needed);
            return static_cast<int>(needed);
        }
        return -1;
    }

    void SetStreamSizeHint(int w, int h) {
        if (w <= 0 || h <= 0) return;
        PendingSurfaceNotifications notify{};
        {
            std::lock_guard<std::recursive_mutex> lk(mtx);
            uint32_t uw = static_cast<uint32_t>(w);
            uint32_t uh = static_cast<uint32_t>(h);
            streamHintW = uw;
            streamHintH = uh;

            if (!hasDecodedAnyFrame) {
                visibleW = uw;
                visibleH = uh;
                displayRect = RECT{ 0, 0, static_cast<LONG>(uw), static_cast<LONG>(uh) };
            } else {
                uint32_t mbHintW = (uw + 15u) & ~15u;
                uint32_t mbHintH = (uh + 15u) & ~15u;
                uint32_t mbPw    = (planeW + 15u) & ~15u;
                uint32_t mbPh    = (planeH + 15u) & ~15u;
                if (uw <= planeW && uh <= planeH && mbHintW == mbPw && mbHintH == mbPh) {
                    LONG newRight  = displayRect.left + static_cast<LONG>(uw);
                    LONG newBottom = displayRect.top  + static_cast<LONG>(uh);
                    if (newRight != displayRect.right || newBottom != displayRect.bottom) {
                        displayRect.right  = newRight;
                        displayRect.bottom = newBottom;
                        visibleW = uw;
                        visibleH = uh;
                        EnsurePictureSurfaceLocked();
                        if (hasValidPicture) {
                            FillPaddingLocked();
                            RequestPresent();
                        }
                        if (visibleW != lastReportedW || visibleH != lastReportedH) {
                            lastReportedW = visibleW;
                            lastReportedH = visibleH;
                            notify.resolutionChanged = true;
                            notify.resW = visibleW;
                            notify.resH = visibleH;
                        }
                    }
                }
            }
        }
        DispatchNotifications(notify);
    }

    void ResizeViewport(int w, int h) {
        int nw = (std::max)(64, w);
        int nh = (std::max)(64, h);
        {
            std::lock_guard<std::recursive_mutex> lk(mtx);
            if (nw == viewW && nh == viewH && !viewportDirty) return;
            viewW = nw;
            viewH = nh;
            viewportDirty = true;
        }
        RequestPresent();
    }
};

std::wstring ReadImmCompositionWString(HIMC himc, DWORD flag) {
    LONG byteLen = ImmGetCompositionStringW(himc, flag, nullptr, 0);
    if (byteLen <= 0) return L"";
    std::wstring out(static_cast<size_t>(byteLen / sizeof(wchar_t)), L'\0');
    ImmGetCompositionStringW(himc, flag, out.data(), static_cast<DWORD>(byteLen));
    return out;
}

LRESULT CALLBACK SurfaceWndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) {
    auto* surf = reinterpret_cast<OmStreamSurface*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));

    switch (msg) {
        case WM_NCCREATE: {
            auto* cs = reinterpret_cast<CREATESTRUCTW*>(lParam);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
        case WM_GETDLGCODE:
            return DLGC_WANTALLKEYS | DLGC_WANTCHARS | DLGC_WANTARROWS | DLGC_WANTTAB;

        case WM_SIZE:
            if (surf) {
                int w = LOWORD(lParam);
                int h = HIWORD(lParam);
                if (w > 16 && h > 16) surf->ResizeViewport(w, h);
            }
            return 0;

        case WM_PAINT:
            if (surf) {
                PAINTSTRUCT ps{};
                BeginPaint(hwnd, &ps);
                EndPaint(hwnd, &ps);
                surf->RequestPresent();
                return 0;
            }
            break;

        case kMsgApplyImeMode:
            if (surf) {
                surf->ApplyImmAssociation();
            }
            return 0;

        case WM_SETFOCUS:
            if (surf) {
                surf->ApplyImmAssociation();
            } else {
                ImmAssociateContextEx(hwnd, nullptr, IACE_DEFAULT);
            }
            break;

        case WM_KILLFOCUS:
            if (surf) {
                surf->imeComposing = false;
                surf->suppressNextCharFromRawKey = false;
                surf->pendingHighSurrogate = 0;
                surf->ReleaseAllKeys();
                surf->CancelAllTouchSlots();
                surf->FinishActivePinch();
                surf->FinishActiveRightPress();
            }
            break;

        case WM_CAPTURECHANGED:
            if (surf && !surf->releasingCaptureSelf && reinterpret_cast<HWND>(lParam) != hwnd) {
                if (surf->pointerDown) {
                    surf->pointerDown = false;
                    if (surf->eventCb) {
                        surf->lastTimingUs.store(ElapsedMicrosSince(surf->pointerDownQpc));
                        surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 3, 1, 0, 0, 0, 0, 0, 0, 0, 0, nullptr);
                    }
                }
                surf->FinishActiveRightPress();
            }
            return 0;

        case WM_MOUSELEAVE:
            if (surf) {
                surf->trackingMouseLeave = false;
                surf->hoverActive = false;
            }
            return 0;

        case WM_TIMER:
            if (surf) {
                if (wParam == kTimerLongPress) {
                    KillTimer(hwnd, kTimerLongPress);
                    surf->rightPressTimerElapsed = true;
                    if (surf->rightPressActive && !surf->rightButtonPhysicallyDown) {
                        surf->rightPressActive = false;
                        if (surf->eventCb) {
                            uint32_t elapsed = (std::max)(600000u, ElapsedMicrosSince(surf->rightPressDownQpc));
                            surf->lastTimingUs.store(elapsed);
                            surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 1, 1,
                                          surf->rightPressAx, surf->rightPressAy, 0, 0, 0, 0, 0, 0, nullptr);
                        }
                    }
                    return 0;
                }
                if (wParam == kTimerPinchEnd) {
                    surf->FinishActivePinch();
                    return 0;
                }
            }
            break;

        case WM_POINTERDOWN:
        case WM_POINTERUPDATE:
        case WM_POINTERUP: {
            if (!surf || !surf->eventCb) break;
            UINT32 pid = GET_POINTERID_WPARAM(wParam);
            POINTER_INPUT_TYPE ptType = PT_POINTER;
            // CRITICAL: Ignore PT_MOUSE so DefWindowProcW routes mouse events exclusively to WM_LBUTTON* (zero double-clicks!)
            if (!GetPointerType(pid, &ptType) || ptType == PT_MOUSE) {
                break;
            }
            if (ptType != PT_TOUCH && ptType != PT_PEN) {
                break;
            }
            POINTER_INFO pi{};
            if (!GetPointerInfo(pid, &pi)) {
                break;
            }
            POINT clientPt = pi.ptPixelLocation;
            ScreenToClient(hwnd, &clientPt);

            if (msg == WM_POINTERDOWN) {
                SetFocus(hwnd);
                surf->ApplyImmAssociation();
                float ax = 0.0f, ay = 0.0f;
                if (!surf->MapClientPointToAndroid(clientPt.x, clientPt.y, ax, ay, /*clampToRect=*/false)) {
                    return 0;
                }
                auto* slot = surf->AllocateTouchSlot(pid);
                if (!slot) {
                    return 0;
                }
                surf->hoverActive = false;
                LARGE_INTEGER qpc{};
                QueryPerformanceCounter(&qpc);
                slot->downQpc = qpc.QuadPart;
                slot->lastAx = ax;
                slot->lastAy = ay;
                if (slot->slotIndex == 0) {
                    {
                        std::lock_guard<std::recursive_mutex> lk(surf->mtx);
                        surf->androidCaretX = ax;
                        surf->androidCaretY = ay;
                    }
                    surf->SyncImeWindowToAndroidCaret();
                }
                surf->lastTimingUs.store(0u);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 0, slot->slotIndex + 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                return 0;
            }

            if (msg == WM_POINTERUPDATE) {
                auto* slot = surf->FindTouchSlot(pid);
                if (!slot) {
                    return 0;
                }
                if ((pi.pointerFlags & POINTER_FLAG_CANCELED) != 0 || IS_POINTER_CANCELED_WPARAM(wParam)) {
                    uint32_t elapsed = ElapsedMicrosSince(slot->downQpc);
                    int slotCount = slot->slotIndex + 1;
                    float ax = slot->lastAx;
                    float ay = slot->lastAy;
                    slot->active = false;
                    surf->lastTimingUs.store(elapsed);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 3, slotCount, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                    return 0;
                }
                if ((pi.pointerFlags & POINTER_FLAG_INCONTACT) != 0) {
                    float ax = slot->lastAx, ay = slot->lastAy;
                    surf->MapClientPointToAndroid(clientPt.x, clientPt.y, ax, ay, /*clampToRect=*/true);
                    slot->lastAx = ax;
                    slot->lastAy = ay;
                    surf->lastTimingUs.store(ElapsedMicrosSince(slot->downQpc));
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 2, slot->slotIndex + 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                }
                return 0;
            }

            // WM_POINTERUP
            auto* slot = surf->FindTouchSlot(pid);
            if (slot) {
                bool canceled = ((pi.pointerFlags & POINTER_FLAG_CANCELED) != 0) || IS_POINTER_CANCELED_WPARAM(wParam);
                float ax = slot->lastAx, ay = slot->lastAy;
                surf->MapClientPointToAndroid(clientPt.x, clientPt.y, ax, ay, /*clampToRect=*/true);
                uint32_t elapsed = ElapsedMicrosSince(slot->downQpc);
                int slotCount = slot->slotIndex + 1;
                slot->active = false;
                surf->lastTimingUs.store(elapsed);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, canceled ? 3 : 1, slotCount, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
            }
            return 0;
        }

        case WM_POINTERCAPTURECHANGED: {
            if (!surf || !surf->eventCb) break;
            UINT32 pid = GET_POINTERID_WPARAM(wParam);
            POINTER_INPUT_TYPE ptType = PT_POINTER;
            if (GetPointerType(pid, &ptType) && ptType == PT_MOUSE) {
                break;
            }
            if (auto* slot = surf->FindTouchSlot(pid)) {
                uint32_t elapsed = ElapsedMicrosSince(slot->downQpc);
                int slotCount = slot->slotIndex + 1;
                float ax = slot->lastAx;
                float ay = slot->lastAy;
                slot->active = false;
                surf->lastTimingUs.store(elapsed);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 3, slotCount, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                return 0;
            }
            break;
        }

        case WM_LBUTTONDOWN:
        case WM_LBUTTONDBLCLK:
            SetFocus(hwnd);
            if (surf) surf->ApplyImmAssociation();
            if (surf && surf->eventCb) {
                int cx = GET_X_LPARAM(lParam);
                int cy = GET_Y_LPARAM(lParam);
                float ax = 0.0f, ay = 0.0f;
                // Ignore clicks outside the aspect-fitted video rectangle; never hijack left-edge taps!
                if (!surf->MapClientPointToAndroid(cx, cy, ax, ay, /*clampToRect=*/false)) {
                    return 0;
                }
                surf->FinishActiveRightPress();
                surf->hoverActive = false;
                if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0) {
                    SetCapture(hwnd);
                }
                surf->pointerDown = true;
                surf->pointerDragging = false;
                surf->pointerDownClientX = cx;
                surf->pointerDownClientY = cy;
                surf->pointerDownAx = ax;
                surf->pointerDownAy = ay;
                {
                    // Anchor fallback IME caret right at the tapped coordinate until Android reports exact CursorAnchorInfo
                    std::lock_guard<std::recursive_mutex> lk(surf->mtx);
                    surf->androidCaretX = ax;
                    surf->androidCaretY = ay;
                }
                surf->SyncImeWindowToAndroidCaret();
                LARGE_INTEGER qpc{};
                QueryPerformanceCounter(&qpc);
                surf->pointerDownQpc = qpc.QuadPart;
                surf->lastTimingUs.store(0u);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 0, 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
            }
            return 0;

        case WM_MOUSEMOVE:
            if (surf && surf->eventCb) {
                int cx = GET_X_LPARAM(lParam);
                int cy = GET_Y_LPARAM(lParam);
                if (surf->pointerDown) {
                    if (!surf->pointerDragging) {
                        int dx = cx - surf->pointerDownClientX;
                        int dy = cy - surf->pointerDownClientY;
                        // 4px physical mouse click-jitter deadzone so crisp desktop clicks never turn into cancelled scroll/drags
                        if (dx * dx + dy * dy <= 16) {
                            return 0;
                        }
                        surf->pointerDragging = true;
                    }
                    float ax = 0.0f, ay = 0.0f;
                    surf->MapClientPointToAndroid(cx, cy, ax, ay, /*clampToRect=*/true);
                    surf->lastTimingUs.store(ElapsedMicrosSince(surf->pointerDownQpc));
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 2, 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                } else if (!surf->rightPressActive && !surf->HasActiveTouchSlots()) {
                    if (!surf->trackingMouseLeave) {
                        TRACKMOUSEEVENT tme{};
                        tme.cbSize = sizeof(tme);
                        tme.dwFlags = TME_LEAVE;
                        tme.hwndTrack = hwnd;
                        if (TrackMouseEvent(&tme)) {
                            surf->trackingMouseLeave = true;
                        }
                    }
                    float ax = 0.0f, ay = 0.0f;
                    if (surf->MapClientPointToAndroid(cx, cy, ax, ay, /*clampToRect=*/false)) {
                        int iax = static_cast<int>(ax);
                        int iay = static_cast<int>(ay);
                        ULONGLONG nowTick = GetTickCount64();
                        if (!surf->hoverActive) {
                            surf->hoverActive = true;
                            LARGE_INTEGER qpc{};
                            QueryPerformanceCounter(&qpc);
                            surf->hoverStartQpc = qpc.QuadPart;
                        } else if ((iax == surf->lastHoverAx && iay == surf->lastHoverAy)
                                   || (nowTick - surf->lastHoverTickMs < 16ULL)) {
                            return 0;
                        }
                        surf->lastHoverAx = iax;
                        surf->lastHoverAy = iay;
                        surf->lastHoverTickMs = nowTick;
                        surf->lastTimingUs.store(ElapsedMicrosSince(surf->hoverStartQpc));
                        // Emit Mouse Hover (kind = 5, action = 2 -> ACTION_HOVER_MOVE / SOURCE_MOUSE)
                        surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 5, 2, 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                    } else {
                        surf->hoverActive = false;
                        surf->lastHoverAx = -1;
                        surf->lastHoverAy = -1;
                    }
                }
            }
            return 0;

        case WM_LBUTTONUP:
            if (surf && surf->pointerDown) {
                bool wasDragging = surf->pointerDragging;
                float ax = surf->pointerDownAx;
                float ay = surf->pointerDownAy;
                LONGLONG downQpc = surf->pointerDownQpc;
                surf->pointerDown = false;
                surf->pointerDragging = false;
                if (GetCapture() == hwnd) {
                    surf->releasingCaptureSelf = true;
                    ReleaseCapture();
                    surf->releasingCaptureSelf = false;
                }
                if (surf->eventCb) {
                    if (wasDragging) {
                        surf->MapClientPointToAndroid(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam), ax, ay, /*clampToRect=*/true);
                    }
                    surf->lastTimingUs.store(ElapsedMicrosSince(downQpc));
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 1, 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                }
            }
            return 0;

        case WM_RBUTTONDOWN:
        case WM_RBUTTONDBLCLK:
            SetFocus(hwnd);
            if (surf && surf->eventCb) {
                if (surf->rightClickMode.load() == 1) {
                    // Custom mode 1: Android BACK (keycode 4)
                    surf->lastTimingUs.store(0u);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, 4, 0, nullptr);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, 4, 0, nullptr);
                } else if (!surf->pointerDown) {
                    // Default mode 0: 600ms Android Long-Press
                    float ax = 0.0f, ay = 0.0f;
                    if (!surf->MapClientPointToAndroid(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam), ax, ay, /*clampToRect=*/false)) {
                        return 0;
                    }
                    surf->FinishActiveRightPress();
                    surf->hoverActive = false;
                    if ((GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0) {
                        SetCapture(hwnd);
                    }
                    surf->rightPressActive = true;
                    surf->rightButtonPhysicallyDown = true;
                    surf->rightPressTimerElapsed = false;
                    surf->rightPressAx = ax;
                    surf->rightPressAy = ay;
                    LARGE_INTEGER qpc{};
                    QueryPerformanceCounter(&qpc);
                    surf->rightPressDownQpc = qpc.QuadPart;
                    surf->lastTimingUs.store(0u);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 0, 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                    SetTimer(hwnd, kTimerLongPress, 600u, nullptr);
                }
            }
            return 0;

        case WM_RBUTTONUP:
            if (surf && surf->rightPressActive) {
                if (GetCapture() == hwnd) {
                    surf->releasingCaptureSelf = true;
                    ReleaseCapture();
                    surf->releasingCaptureSelf = false;
                }
                surf->rightButtonPhysicallyDown = false;
                if (surf->rightPressTimerElapsed) {
                    surf->rightPressActive = false;
                    if (surf->eventCb) {
                        surf->lastTimingUs.store(ElapsedMicrosSince(surf->rightPressDownQpc));
                        surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 1, 1,
                                      surf->rightPressAx, surf->rightPressAy, 0, 0, 0, 0, 0, 0, nullptr);
                    }
                }
                // Otherwise kTimerLongPress remains active until 600ms elapses, then emits Touch Up!
            }
            return 0;

        case WM_MBUTTONDOWN:
            SetFocus(hwnd);
            if (surf && surf->eventCb) {
                surf->lastTimingUs.store(0u);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, nullptr);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, 3, 0, nullptr);
            }
            return 0;

        case WM_XBUTTONDOWN:
            SetFocus(hwnd);
            if (surf && surf->eventCb) {
                int kc = (GET_XBUTTON_WPARAM(wParam) == XBUTTON1) ? 4 : 187;
                surf->lastTimingUs.store(0u);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, kc, 0, nullptr);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, kc, 0, nullptr);
            }
            return TRUE;

        case WM_MOUSEWHEEL:
        case WM_MOUSEHWHEEL:
            if (surf && surf->eventCb) {
                POINT pt{ GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam) };
                ScreenToClient(hwnd, &pt);
                float ax = 0.0f, ay = 0.0f;
                bool inside = surf->MapClientPointToAndroid(pt.x, pt.y, ax, ay, /*clampToRect=*/surf->pinchActive);
                if (!inside) return 0;

                short delta = GET_WHEEL_DELTA_WPARAM(wParam);
                surf->lastTimingUs.store(0u);

                if (msg == WM_MOUSEWHEEL && (GET_KEYSTATE_WPARAM(wParam) & MK_CONTROL) != 0) {
                    // Stateful 2-finger pinch: Begin (0) -> Move* (2) -> 180ms debounced End (1)
                    uint32_t vw = 960u, vh = 1280u;
                    {
                        std::lock_guard<std::recursive_mutex> lk(surf->mtx);
                        vw = (std::max)(1u, surf->visibleW);
                        vh = (std::max)(1u, surf->visibleH);
                    }
                    float minDim = static_cast<float>((std::min)(vw, vh));
                    float maxX = static_cast<float>(vw - 1u);
                    float baseSpan = (std::max)(40.0f, (std::min)(120.0f, minDim * 0.20f));
                    float maxSpan  = (std::max)(baseSpan * 2.5f, minDim * 0.45f);

                    if (!surf->pinchActive) {
                        surf->pinchActive = true;
                        surf->pinchCenterX = ax;
                        surf->pinchCenterY = ay;
                        surf->pinchSpan = baseSpan;
                        float bx1 = std::clamp(surf->pinchCenterX - surf->pinchSpan, 0.0f, maxX);
                        float bx2 = std::clamp(surf->pinchCenterX + surf->pinchSpan, 0.0f, maxX);
                        surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 3, 0, 2, bx1, surf->pinchCenterY, bx2, surf->pinchCenterY, 0, 0, 0, 0, nullptr);
                    }

                    float step = (static_cast<float>(delta) / 120.0f) * 28.0f;
                    surf->pinchSpan = std::clamp(surf->pinchSpan + step, 20.0f, maxSpan);
                    float mx1 = std::clamp(surf->pinchCenterX - surf->pinchSpan, 0.0f, maxX);
                    float mx2 = std::clamp(surf->pinchCenterX + surf->pinchSpan, 0.0f, maxX);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 3, 2, 2, mx1, surf->pinchCenterY, mx2, surf->pinchCenterY, 0, 0, 0, 0, nullptr);
                    SetTimer(hwnd, kTimerPinchEnd, 180u, nullptr);
                } else if (msg == WM_MOUSEWHEEL) {
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 1, 2, 1, ax, ay, 0, 0, 0.0f, static_cast<float>(delta) / 120.0f, 0, 0, nullptr);
                } else {
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 1, 2, 1, ax, ay, 0, 0, -static_cast<float>(delta) / 120.0f, 0.0f, 0, 0, nullptr);
                }
            }
            return 0;

        case WM_IME_STARTCOMPOSITION:
            if (surf) {
                surf->imeComposing = true;
                surf->SyncImeWindowToAndroidCaret();
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);

        case WM_IME_COMPOSITION:
            if (surf && surf->eventCb) {
                surf->imeComposing = true;
                surf->SyncImeWindowToAndroidCaret();
                HIMC himc = ImmGetContext(hwnd);
                if (himc) {
                    if ((lParam & GCS_RESULTSTR) != 0) {
                        std::wstring res = ReadImmCompositionWString(himc, GCS_RESULTSTR);
                        std::wstring comp = ((lParam & GCS_COMPSTR) != 0)
                            ? ReadImmCompositionWString(himc, GCS_COMPSTR)
                            : L"";
                        ImmReleaseContext(hwnd, himc);
                        if (!res.empty()) {
                            surf->eventCb(OM_SURFACE_EVENT_IME_COMMIT, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, res.c_str());
                        }
                        surf->eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, comp.c_str());
                        return 0; // Suppress duplicate WM_IME_CHAR / WM_CHAR synthesis
                    }
                    if ((lParam & GCS_COMPSTR) != 0) {
                        std::wstring comp = ReadImmCompositionWString(himc, GCS_COMPSTR);
                        ImmReleaseContext(hwnd, himc);
                        surf->eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, comp.c_str());
                        return DefWindowProcW(hwnd, msg, wParam, lParam);
                    }
                    ImmReleaseContext(hwnd, himc);
                }
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);

        case WM_IME_ENDCOMPOSITION:
            if (surf) {
                surf->imeComposing = false;
                if (surf->eventCb) {
                    surf->eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, L"");
                }
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);

        case WM_KEYDOWN:
        case WM_SYSKEYDOWN: {
            if (!surf || !surf->eventCb) break;
            surf->suppressNextCharFromRawKey = false;
            // CRITICAL: Never intercept keys while CJK IME composition is active!
            if (surf->imeComposing || wParam == VK_PROCESSKEY) {
                break;
            }
            bool ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool alt  = (GetKeyState(VK_MENU) & 0x8000) != 0;
            bool pcIme = (surf->pcImeEnabled.load() != 0);
            if (ctrl && !alt && wParam == 'V') {
                surf->suppressNextCharFromRawKey = true;
                surf->eventCb(OM_SURFACE_EVENT_PASTE_REQUEST, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, nullptr);
                return 0;
            }
            bool mapPrintableRaw = (ctrl && !alt) || alt || !pcIme;
            int32_t ak = MapWin32VkToAndroidKeycode(wParam, mapPrintableRaw);
            if (ak > 0) {
                if (IsPrintableRawVk(wParam)) {
                    surf->suppressNextCharFromRawKey = true;
                }
                uint32_t physKey = ExtractPhysicalKeyId(wParam, lParam);
                int32_t meta = CurrentAndroidMetaState();
                surf->pressedKeys[physKey] = { ak, meta };
                surf->lastTimingUs.store(0u);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, ak, meta, nullptr);
                return 0;
            }
            break;
        }

        case WM_KEYUP:
        case WM_SYSKEYUP: {
            if (!surf || !surf->eventCb) break;
            if (wParam == VK_CONTROL && surf->pinchActive) {
                surf->FinishActivePinch();
            }
            uint32_t physKey = ExtractPhysicalKeyId(wParam, lParam);
            auto it = surf->pressedKeys.find(physKey);
            if (it != surf->pressedKeys.end()) {
                int32_t ak = it->second.first;
                int32_t meta = it->second.second;
                surf->pressedKeys.erase(it);
                surf->lastTimingUs.store(0u);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, ak, meta, nullptr);
                return 0;
            }
            if (surf->imeComposing || wParam == VK_PROCESSKEY) {
                break;
            }
            bool ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool alt  = (GetKeyState(VK_MENU) & 0x8000) != 0;
            bool pcIme = (surf->pcImeEnabled.load() != 0);
            if (ctrl && !alt && wParam == 'V') return 0;
            bool mapPrintableRaw = (ctrl && !alt) || alt || !pcIme;
            int32_t ak = MapWin32VkToAndroidKeycode(wParam, mapPrintableRaw);
            if (ak > 0) {
                surf->lastTimingUs.store(0u);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, ak, CurrentAndroidMetaState(), nullptr);
                return 0;
            }
            break;
        }

        case WM_CHAR: {
            if (!surf || !surf->eventCb) break;
            if (surf->imeComposing) break;
            if (surf->suppressNextCharFromRawKey) {
                surf->suppressNextCharFromRawKey = false;
                return 0;
            }
            bool ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool alt  = (GetKeyState(VK_MENU) & 0x8000) != 0;
            if (ctrl && !alt) return 0; // Ctrl+key already handled in WM_KEYDOWN

            wchar_t ch = static_cast<wchar_t>(wParam);
            if (surf->pcImeEnabled.load() == 0) {
                if (ch == L' ' || (ch >= L'0' && ch <= L'9') || (ch >= L'A' && ch <= L'Z') || (ch >= L'a' && ch <= L'z')) {
                    return 0;
                }
            }
            if (IS_HIGH_SURROGATE(ch)) {
                surf->pendingHighSurrogate = ch;
                return 0;
            }
            if (IS_LOW_SURROGATE(ch) && surf->pendingHighSurrogate != 0) {
                wchar_t pair[3] = { surf->pendingHighSurrogate, ch, 0 };
                surf->pendingHighSurrogate = 0;
                surf->eventCb(OM_SURFACE_EVENT_IME_COMMIT, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, pair);
                return 0;
            }
            surf->pendingHighSurrogate = 0;
            if (ch >= 0x20 && ch != 0x7F) {
                wchar_t single[2] = { ch, 0 };
                surf->eventCb(OM_SURFACE_EVENT_IME_COMMIT, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, single);
                return 0;
            }
            break;
        }
    }
    return DefWindowProcW(hwnd, msg, wParam, lParam);
}

void EnsureMfAndWindowClass() {
    std::call_once(g_mfAndClassOnce, []() {
        QueryPerformanceFrequency(&g_qpcFreq);
        CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        MFStartup(MF_VERSION, MFSTARTUP_LITE);

        WNDCLASSEXW wc{};
        wc.cbSize = sizeof(wc);
        wc.style = CS_DBLCLKS | CS_HREDRAW | CS_VREDRAW;
        wc.lpfnWndProc = SurfaceWndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
        wc.lpszClassName = kSurfaceClassName;
        RegisterClassExW(&wc);
    });
}

} // namespace

OM_API void* om_surface_create(
    HWND parent_hwnd,
    int initial_width,
    int initial_height,
    OmSurfaceEventCallback event_cb)
{
    EnsureMfAndWindowClass();
    auto* s = new OmStreamSurface();
    s->eventCb = event_cb;
    s->ownsHwnd = true;

    int w = (std::max)(64, initial_width);
    int h = (std::max)(64, initial_height);
    HWND child = CreateWindowExW(
        0,
        kSurfaceClassName,
        L"",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_CLIPCHILDREN,
        0, 0, w, h,
        parent_hwnd,
        nullptr,
        GetModuleHandleW(nullptr),
        s);
    if (!child) {
        delete s;
        return nullptr;
    }
    ImmAssociateContextEx(child, nullptr, IACE_DEFAULT);
    if (!s->InitD3dAndMf(child, w, h)) {
        s->ShutdownPresentThread();
        DestroyWindow(child);
        delete s;
        return nullptr;
    }
    return s;
}

OM_API HWND om_surface_get_hwnd(void* handle) {
    return handle ? static_cast<OmStreamSurface*>(handle)->hwnd : nullptr;
}

OM_API int om_surface_submit_h264(void* handle, const uint8_t* nal_data, uint32_t nal_len, int64_t pts_us) {
    return handle ? static_cast<OmStreamSurface*>(handle)->SubmitNal(nal_data, nal_len, pts_us) : -1;
}

OM_API void om_surface_set_stream_size(void* handle, int stream_width, int stream_height) {
    if (handle) static_cast<OmStreamSurface*>(handle)->SetStreamSizeHint(stream_width, stream_height);
}

OM_API void om_surface_resize(void* handle, int view_width, int view_height) {
    if (handle) static_cast<OmStreamSurface*>(handle)->ResizeViewport(view_width, view_height);
}

OM_API void om_surface_set_android_caret(void* handle, float android_x, float android_y, float android_h) {
    if (!handle) return;
    auto* s = static_cast<OmStreamSurface*>(handle);
    {
        std::lock_guard<std::recursive_mutex> lk(s->mtx);
        s->androidCaretX = android_x;
        s->androidCaretY = android_y;
        s->androidCaretH = android_h;
    }
    s->SyncImeWindowToAndroidCaret();
}

OM_API int om_surface_capture_bgra(void* handle, uint8_t* out_bgra, uint32_t capacity, int32_t* out_w, int32_t* out_h) {
    if (!handle || !out_w || !out_h) return -1;
    auto* s = static_cast<OmStreamSurface*>(handle);
    std::lock_guard<std::recursive_mutex> lk(s->mtx);
    return s->CaptureBgraLocked(out_bgra, capacity, out_w, out_h);
}

OM_API uint32_t om_surface_get_last_timing_us(void* handle) {
    return handle ? static_cast<OmStreamSurface*>(handle)->lastTimingUs.load() : 0u;
}

OM_API void om_surface_set_right_click_mode(void* handle, int mode) {
    if (!handle) return;
    static_cast<OmStreamSurface*>(handle)->rightClickMode.store(mode == 1 ? 1 : 0);
}

OM_API void om_surface_get_video_rect(void* handle, float* out_x, float* out_y, float* out_w, float* out_h) {
    float vx = 0.0f, vy = 0.0f, vw = 0.0f, vh = 0.0f;
    if (handle) {
        auto* s = static_cast<OmStreamSurface*>(handle);
        std::lock_guard<std::recursive_mutex> lk(s->mtx);
        s->ComputeAspectViewport(vx, vy, vw, vh);
    }
    if (out_x) *out_x = vx;
    if (out_y) *out_y = vy;
    if (out_w) *out_w = vw;
    if (out_h) *out_h = vh;
}

OM_API void om_surface_hold_presentation(void* handle, int hold) {
    if (!handle) return;
    static_cast<OmStreamSurface*>(handle)->SetHoldPresentation(hold != 0);
}

OM_API void om_surface_set_pc_keyboard_mode(void* handle, int pc_ime_enabled) {
    if (!handle) return;
    auto* s = static_cast<OmStreamSurface*>(handle);
    s->pcImeEnabled.store(pc_ime_enabled != 0 ? 1 : 0);
    if (s->hwnd) {
        DWORD wndTid = GetWindowThreadProcessId(s->hwnd, nullptr);
        if (wndTid == GetCurrentThreadId()) {
            s->ApplyImmAssociation();
        } else {
            PostMessageW(s->hwnd, kMsgApplyImeMode, 0, 0);
        }
    }
}

OM_API void om_surface_destroy(void* handle) {
    if (!handle) return;
    auto* s = static_cast<OmStreamSurface*>(handle);
    s->eventCb = nullptr;
    s->ShutdownPresentThread();
    if (s->hwnd) {
        KillTimer(s->hwnd, kTimerLongPress);
        KillTimer(s->hwnd, kTimerPinchEnd);
    }
    if (s->ownsHwnd && s->hwnd) {
        SetWindowLongPtrW(s->hwnd, GWLP_USERDATA, 0);
        DestroyWindow(s->hwnd);
        s->hwnd = nullptr;
    }
    delete s;
}

// Standalone renderer entry points for external HWND (e.g. live camera preview control)
OM_API void* om_video_renderer_create(HWND target_hwnd, int initial_width, int initial_height) {
    EnsureMfAndWindowClass();
    auto* s = new OmStreamSurface();
    s->ownsHwnd = false;
    if (!s->InitD3dAndMf(target_hwnd, initial_width, initial_height)) {
        s->ShutdownPresentThread();
        delete s;
        return nullptr;
    }
    return s;
}

OM_API int om_video_renderer_submit_h264(void* handle, const uint8_t* nal_data, uint32_t nal_len, int64_t pts_us) {
    return om_surface_submit_h264(handle, nal_data, nal_len, pts_us);
}

OM_API void om_video_renderer_resize(void* handle, int view_width, int view_height) {
    om_surface_resize(handle, view_width, view_height);
}

OM_API void om_video_renderer_destroy(void* handle) {
    om_surface_destroy(handle);
}
