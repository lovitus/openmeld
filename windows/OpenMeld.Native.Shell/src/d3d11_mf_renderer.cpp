#include "openmeld_shell.h"
#include <windowsx.h>
#include <imm.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <d3dcompiler.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <codecapi.h>
#include <wrl/client.h>
#include <mutex>
#include <vector>
#include <string>
#include <algorithm>
#include <cmath>

using Microsoft::WRL::ComPtr;

namespace {

// CLSID_CMSH264DecoderMFT {62CE7E72-4C71-4D20-B15D-452831A87D9D}
static const GUID kClsidCmsH264DecoderMFT = {
    0x62ce7e72, 0x4c71, 0x4d20, { 0xb1, 0x5d, 0x45, 0x28, 0x31, 0xa8, 0x7d, 0x9d }
};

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
static const wchar_t* kSurfaceClassName = L"OpenMeldStreamSurfaceWnd";

inline uint8_t ClampByte(int v) {
    return static_cast<uint8_t>(v < 0 ? 0 : (v > 255 ? 255 : v));
}

void ConvertNv12ToBgra(
    const uint8_t* nv12,
    int32_t strideSigned,
    uint32_t visibleW,
    uint32_t visibleH,
    uint32_t planeHeight,
    uint8_t* dstBgra,
    uint32_t dstPitch)
{
    uint32_t stride = static_cast<uint32_t>(std::abs(strideSigned));
    if (stride < visibleW) stride = visibleW;
    const uint8_t* yPlane = nv12;
    const uint8_t* uvPlane = nv12 + (stride * planeHeight);

    for (uint32_t y = 0; y < visibleH; ++y) {
        const uint8_t* yRow = yPlane + y * stride;
        const uint8_t* uvRow = uvPlane + (y / 2) * stride;
        uint8_t* outRow = dstBgra + y * dstPitch;

        for (uint32_t x = 0; x < visibleW; ++x) {
            int Y = static_cast<int>(yRow[x]) - 16;
            if (Y < 0) Y = 0;
            uint32_t uvIdx = (x & ~1u);
            int U = static_cast<int>(uvRow[uvIdx]) - 128;
            int V = static_cast<int>(uvRow[uvIdx + 1]) - 128;

            int C = 298 * Y;
            int B = (C + 516 * U + 128) >> 8;
            int G = (C - 100 * U - 208 * V + 128) >> 8;
            int R = (C + 409 * V + 128) >> 8;

            outRow[x * 4 + 0] = ClampByte(B);
            outRow[x * 4 + 1] = ClampByte(G);
            outRow[x * 4 + 2] = ClampByte(R);
            outRow[x * 4 + 3] = 255;
        }
    }
}

// Maps Win32 Virtual-Key codes to Android KeyEvent keycodes for non-printable navigation & shortcuts
int32_t MapWin32VkToAndroidKeycode(WPARAM vk, bool ctrlHeld) {
    if (ctrlHeld) {
        if (vk >= 'A' && vk <= 'Z') {
            return 29 + static_cast<int32_t>(vk - 'A'); // KEYCODE_A = 29 .. KEYCODE_Z = 54
        }
    }
    switch (vk) {
        case VK_BACK:   return 67;  // KEYCODE_DEL
        case VK_DELETE: return 112; // KEYCODE_FORWARD_DEL
        case VK_RETURN: return 66;  // KEYCODE_ENTER
        case VK_ESCAPE: return 4;   // KEYCODE_BACK (escape acts as Back on Android desktop windows)
        case VK_TAB:    return 61;  // KEYCODE_TAB
        case VK_UP:     return 19;  // KEYCODE_DPAD_UP
        case VK_DOWN:   return 20;  // KEYCODE_DPAD_DOWN
        case VK_LEFT:   return 21;  // KEYCODE_DPAD_LEFT
        case VK_RIGHT:  return 22;  // KEYCODE_DPAD_RIGHT
        case VK_HOME:   return 122; // KEYCODE_MOVE_HOME
        case VK_END:    return 123; // KEYCODE_MOVE_END
        case VK_PRIOR:  return 92;  // KEYCODE_PAGE_UP
        case VK_NEXT:   return 93;  // KEYCODE_PAGE_DOWN
        case VK_F1:     return 82;  // KEYCODE_MENU
        case VK_BROWSER_BACK: return 4;
        default:        return 0;
    }
}

int32_t CurrentAndroidMetaState() {
    int32_t meta = 0;
    if ((GetKeyState(VK_SHIFT) & 0x8000) != 0)   meta |= 0x00000001; // META_SHIFT_ON
    if ((GetKeyState(VK_MENU) & 0x8000) != 0)    meta |= 0x00000002; // META_ALT_ON
    if ((GetKeyState(VK_CONTROL) & 0x8000) != 0) meta |= 0x00001000; // META_CTRL_ON
    return meta;
}

struct OmStreamSurface {
    HWND hwnd = nullptr;
    bool ownsHwnd = false;
    OmSurfaceEventCallback eventCb = nullptr;

    std::mutex mtx;
    int viewW = 640;
    int viewH = 960;
    uint32_t visibleW = 960;
    uint32_t visibleH = 1280;
    uint32_t planeW = 960;
    uint32_t planeH = 1280;
    int32_t nv12Stride = 960;
    uint32_t lastReportedW = 0;
    uint32_t lastReportedH = 0;
    bool hasReceivedBitstream = false;

    // Input & IME tracking
    bool pointerDown = false;
    bool predictiveBack = false;
    float pinchSpan = 120.0f;
    wchar_t pendingHighSurrogate = 0;
    float androidCaretX = 100.0f;
    float androidCaretY = 200.0f;
    float androidCaretH = 28.0f;

    // Latest decoded BGRA snapshot for instant lossless screenshot & repaint on resize
    std::vector<uint8_t> latestBgra;

    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDXGISwapChain1> swapChain;
    ComPtr<ID3D11RenderTargetView> rtv;
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps;
    ComPtr<ID3D11SamplerState> sampler;
    ComPtr<ID3D11Texture2D> frameTex;
    ComPtr<ID3D11ShaderResourceView> frameSrv;
    ComPtr<IMFTransform> decoder;
    DWORD outSampleSize = 0;

    void ComputeAspectViewport(float& vpX, float& vpY, float& vpW, float& vpH) const {
        float vw = static_cast<float>(std::max(1, viewW));
        float vh = static_cast<float>(std::max(1, viewH));
        float fw = static_cast<float>(std::max(1u, visibleW));
        float fh = static_cast<float>(std::max(1u, visibleH));
        float scale = std::min(vw / fw, vh / fh);
        vpW = std::max(1.0f, fw * scale);
        vpH = std::max(1.0f, fh * scale);
        vpX = (vw - vpW) * 0.5f;
        vpY = (vh - vpH) * 0.5f;
    }

    void MapClientPointToAndroid(int cx, int cy, float& outAx, float& outAy, bool& nearLeftEdge) {
        std::lock_guard<std::mutex> lk(mtx);
        float vpX, vpY, vpW, vpH;
        ComputeAspectViewport(vpX, vpY, vpW, vpH);
        float relX = static_cast<float>(cx) - vpX;
        float relY = static_cast<float>(cy) - vpY;
        nearLeftEdge = (relX >= -8.0f && relX <= 16.0f);
        float normX = std::clamp(relX / vpW, 0.0f, 1.0f);
        float normY = std::clamp(relY / vpH, 0.0f, 1.0f);
        outAx = normX * static_cast<float>(visibleW);
        outAy = normY * static_cast<float>(visibleH);
    }

    void SyncImeWindowToAndroidCaret() {
        if (!hwnd) return;
        int localX = 40, localY = 80, localH = 24;
        {
            std::lock_guard<std::mutex> lk(mtx);
            float vpX, vpY, vpW, vpH;
            ComputeAspectViewport(vpX, vpY, vpW, vpH);
            localX = static_cast<int>(vpX + (androidCaretX / std::max(1u, visibleW)) * vpW);
            localY = static_cast<int>(vpY + (androidCaretY / std::max(1u, visibleH)) * vpH);
            localH = std::max(18, static_cast<int>((androidCaretH / std::max(1u, visibleH)) * vpH));
        }
        om_ime_set_caret_pos(hwnd, localX, localY, localH);
    }

    bool InitD3dAndMf(HWND targetHwnd, int w, int h) {
        hwnd = targetHwnd;
        viewW = std::max(64, w);
        viewH = std::max(64, h);

        UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
        D3D_FEATURE_LEVEL flOut{};
        HRESULT hr = D3D11CreateDevice(
            nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
            nullptr, 0, D3D11_SDK_VERSION, &device, &flOut, &context);
        if (FAILED(hr)) {
            hr = D3D11CreateDevice(
                nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                nullptr, 0, D3D11_SDK_VERSION, &device, &flOut, &context);
            if (FAILED(hr)) return false;
        }

        // Compile aspect-preserving quad shaders
        ComPtr<ID3DBlob> vsBlob, psBlob, errBlob;
        if (FAILED(D3DCompile(kQuadHlsl, strlen(kQuadHlsl), nullptr, nullptr, nullptr, "VSMain", "vs_4_0", 0, 0, &vsBlob, &errBlob))) return false;
        if (FAILED(D3DCompile(kQuadHlsl, strlen(kQuadHlsl), nullptr, nullptr, nullptr, "PSMain", "ps_4_0", 0, 0, &psBlob, &errBlob))) return false;
        if (FAILED(device->CreateVertexShader(vsBlob->GetBufferPointer(), vsBlob->GetBufferSize(), nullptr, &vs))) return false;
        if (FAILED(device->CreatePixelShader(psBlob->GetBufferPointer(), psBlob->GetBufferSize(), nullptr, &ps))) return false;

        D3D11_SAMPLER_DESC sd{};
        sd.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
        sd.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
        sd.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
        sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        sd.MaxLOD = D3D11_FLOAT32_MAX;
        device->CreateSamplerState(&sd, &sampler);

        ComPtr<IDXGIDevice> dxgiDev;
        if (FAILED(device.As(&dxgiDev))) return false;
        ComPtr<IDXGIAdapter> adapter;
        if (FAILED(dxgiDev->GetAdapter(&adapter))) return false;
        ComPtr<IDXGIFactory2> factory;
        if (FAILED(adapter->GetParent(IID_PPV_ARGS(&factory)))) return false;

        DXGI_SWAP_CHAIN_DESC1 scd{};
        scd.Width = viewW;
        scd.Height = viewH;
        scd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        scd.SampleDesc.Count = 1;
        scd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        scd.BufferCount = 2;
        scd.Scaling = DXGI_SCALING_NONE; // Never stretch SwapChain; HLSL viewport preserves exact aspect ratio!
        scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        scd.AlphaMode = DXGI_ALPHA_MODE_IGNORE;

        hr = factory->CreateSwapChainForHwnd(device.Get(), hwnd, &scd, nullptr, nullptr, &swapChain);
        if (FAILED(hr)) {
            scd.Scaling = DXGI_SCALING_STRETCH;
            hr = factory->CreateSwapChainForHwnd(device.Get(), hwnd, &scd, nullptr, nullptr, &swapChain);
            if (FAILED(hr)) return false;
        }
        RebuildRenderTargetView();
        return InitH264Decoder(960, 1280);
    }

    void RebuildRenderTargetView() {
        rtv.Reset();
        if (!swapChain || !device) return;
        ComPtr<ID3D11Texture2D> backBuf;
        if (SUCCEEDED(swapChain->GetBuffer(0, IID_PPV_ARGS(&backBuf)))) {
            device->CreateRenderTargetView(backBuf.Get(), nullptr, &rtv);
        }
    }

    bool InitH264Decoder(uint32_t w, uint32_t h) {
        decoder.Reset();
        HRESULT hr = CoCreateInstance(
            kClsidCmsH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&decoder));
        if (FAILED(hr)) return false;

        ComPtr<IMFAttributes> attrs;
        if (SUCCEEDED(decoder->GetAttributes(&attrs)) && attrs) {
            attrs->SetUINT32(CODECAPI_AVLowLatencyMode, TRUE);
        }

        ComPtr<IMFMediaType> inType;
        MFCreateMediaType(&inType);
        inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        inType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
        MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, w, h);
        if (FAILED(decoder->SetInputType(0, inType.Get(), 0))) return false;
        if (!NegotiateNv12Output()) return false;

        decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        return true;
    }

    bool NegotiateNv12Output() {
        for (DWORD i = 0; ; ++i) {
            ComPtr<IMFMediaType> avail;
            if (FAILED(decoder->GetOutputAvailableType(0, i, &avail))) break;
            GUID sub{};
            avail->GetGUID(MF_MT_SUBTYPE, &sub);
            if (sub == MFVideoFormat_NV12) {
                if (SUCCEEDED(decoder->SetOutputType(0, avail.Get(), 0))) {
                    UINT32 fw = 0, fh = 0;
                    MFGetAttributeSize(avail.Get(), MF_MT_FRAME_SIZE, &fw, &fh);
                    if (fw > 0 && fh > 0) {
                        planeW = fw;
                        planeH = fh;
                        visibleW = fw;
                        visibleH = fh;

                        // Respect exact H.264 crop rectangle (e.g. 1080 inside 1088 macroblock height)
                        MFVideoArea area{};
                        if (SUCCEEDED(avail->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, reinterpret_cast<UINT8*>(&area), sizeof(area), nullptr))
                            || SUCCEEDED(avail->GetBlob(MF_MT_GEOMETRIC_APERTURE, reinterpret_cast<UINT8*>(&area), sizeof(area), nullptr))) {
                            if (area.Area.cx > 0 && area.Area.cy > 0
                                && static_cast<uint32_t>(area.Area.cx) <= fw
                                && static_cast<uint32_t>(area.Area.cy) <= fh) {
                                visibleW = static_cast<uint32_t>(area.Area.cx);
                                visibleH = static_cast<uint32_t>(area.Area.cy);
                            }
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
                    outSampleSize = std::max<DWORD>(osi.cbSize, absStride * planeH * 3 / 2);
                    EnsureFrameTexture(visibleW, visibleH);

                    if (hasReceivedBitstream && (visibleW != lastReportedW || visibleH != lastReportedH) && visibleW > 0 && visibleH > 0) {
                        lastReportedW = visibleW;
                        lastReportedH = visibleH;
                        if (eventCb) {
                            eventCb(OM_SURFACE_EVENT_RESOLUTION_CHANGED, 0, 0, 0,
                                    static_cast<float>(visibleW), static_cast<float>(visibleH),
                                    0, 0, 0, 0, 0, 0, nullptr);
                        }
                    }
                    return true;
                }
            }
        }
        return false;
    }

    void EnsureFrameTexture(uint32_t w, uint32_t h) {
        if (w == 0 || h == 0 || !device) return;
        if (frameTex && frameSrv) {
            D3D11_TEXTURE2D_DESC existing{};
            frameTex->GetDesc(&existing);
            if (existing.Width == w && existing.Height == h) return;
        }
        frameSrv.Reset();
        frameTex.Reset();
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
        if (SUCCEEDED(device->CreateTexture2D(&td, nullptr, &frameTex))) {
            device->CreateShaderResourceView(frameTex.Get(), nullptr, &frameSrv);
        }
    }

    int SubmitNal(const uint8_t* data, uint32_t len, int64_t ptsUs) {
        std::lock_guard<std::mutex> lk(mtx);
        if (!decoder || !data || len == 0) return -1;
        hasReceivedBitstream = true;

        ComPtr<IMFMediaBuffer> inBuf;
        if (FAILED(MFCreateMemoryBuffer(len, &inBuf))) return -1;
        BYTE* dst = nullptr;
        if (FAILED(inBuf->Lock(&dst, nullptr, nullptr))) return -1;
        memcpy(dst, data, len);
        inBuf->Unlock();
        inBuf->SetCurrentLength(len);

        ComPtr<IMFSample> inSample;
        MFCreateSample(&inSample);
        inSample->AddBuffer(inBuf.Get());
        inSample->SetSampleTime(ptsUs * 10);

        HRESULT hr = decoder->ProcessInput(0, inSample.Get(), 0);
        if (hr == MF_E_NOTACCEPTING) {
            DrainOutputsLocked();
            hr = decoder->ProcessInput(0, inSample.Get(), 0);
        }
        DrainOutputsLocked();
        return SUCCEEDED(hr) ? 0 : -1;
    }

    void DrainOutputsLocked() {
        while (true) {
            MFT_OUTPUT_STREAM_INFO osi{};
            decoder->GetOutputStreamInfo(0, &osi);

            ComPtr<IMFSample> outSample;
            if (!(osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES))) {
                DWORD allocSz = std::max<DWORD>(outSampleSize, 2560 * 1600 * 3 / 2);
                ComPtr<IMFMediaBuffer> outBuf;
                if (FAILED(MFCreateMemoryBuffer(allocSz, &outBuf))) break;
                MFCreateSample(&outSample);
                outSample->AddBuffer(outBuf.Get());
            }

            MFT_OUTPUT_DATA_BUFFER odb{};
            odb.dwStreamID = 0;
            odb.pSample = outSample.Get();
            DWORD status = 0;
            HRESULT hr = decoder->ProcessOutput(0, 1, &odb, &status);
            if (odb.pEvents) odb.pEvents->Release();

            if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
                NegotiateNv12Output();
                continue;
            }
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT || FAILED(hr)) {
                break;
            }

            IMFSample* readySample = odb.pSample ? odb.pSample : outSample.Get();
            if (readySample) {
                UploadSampleAndRenderLocked(readySample);
                if ((osi.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) && odb.pSample) {
                    odb.pSample->Release();
                }
            }
        }
    }

    void UploadSampleAndRenderLocked(IMFSample* sample) {
        ComPtr<IMFMediaBuffer> buf;
        if (FAILED(sample->ConvertToContiguousBuffer(&buf))) return;
        BYTE* raw = nullptr;
        DWORD curLen = 0;
        if (FAILED(buf->Lock(&raw, nullptr, &curLen))) return;

        EnsureFrameTexture(visibleW, visibleH);
        uint32_t absStride = static_cast<uint32_t>(std::abs(nv12Stride));
        uint32_t effPlaneH = (curLen >= absStride * planeH * 3 / 2) ? planeH : visibleH;

        if (frameTex && curLen >= absStride * visibleH) {
            latestBgra.resize(static_cast<size_t>(visibleW) * visibleH * 4);
            ConvertNv12ToBgra(raw, nv12Stride, visibleW, visibleH, effPlaneH, latestBgra.data(), visibleW * 4);

            D3D11_MAPPED_SUBRESOURCE mapped{};
            if (SUCCEEDED(context->Map(frameTex.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) {
                for (uint32_t y = 0; y < visibleH; ++y) {
                    memcpy(
                        static_cast<uint8_t*>(mapped.pData) + y * mapped.RowPitch,
                        latestBgra.data() + y * visibleW * 4,
                        visibleW * 4);
                }
                context->Unmap(frameTex.Get(), 0);
            }
        }
        buf->Unlock();
        RenderCurrentTextureLocked();
    }

    void RenderCurrentTextureLocked() {
        if (!swapChain || !context || !rtv) return;
        const float clearColor[4] = { 0.039f, 0.043f, 0.055f, 1.0f }; // Sleek dark #0A0B0E backdrop
        context->ClearRenderTargetView(rtv.Get(), clearColor);

        if (frameSrv && vs && ps && sampler) {
            float vpX, vpY, vpW, vpH;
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
            ID3D11ShaderResourceView* srvs[] = { frameSrv.Get() };
            context->PSSetShaderResources(0, 1, srvs);
            ID3D11SamplerState* samps[] = { sampler.Get() };
            context->PSSetSamplers(0, 1, samps);
            context->Draw(3, 0);

            ID3D11ShaderResourceView* nullSrv[] = { nullptr };
            context->PSSetShaderResources(0, 1, nullSrv);
        }
        swapChain->Present(0, 0);
    }

    void ResizeViewport(int w, int h) {
        std::lock_guard<std::mutex> lk(mtx);
        int nw = std::max(64, w);
        int nh = std::max(64, h);
        if (nw == viewW && nh == viewH) return;
        viewW = nw;
        viewH = nh;
        if (swapChain && context) {
            context->OMSetRenderTargets(0, nullptr, nullptr);
            rtv.Reset();
            if (SUCCEEDED(swapChain->ResizeBuffers(2, viewW, viewH, DXGI_FORMAT_B8G8R8A8_UNORM, 0))) {
                RebuildRenderTargetView();
                RenderCurrentTextureLocked();
            }
        }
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
            // Prevent WPF HwndHost from stealing Arrows, Tab, Enter, Space, or character keys!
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
                {
                    std::lock_guard<std::mutex> lk(surf->mtx);
                    surf->RenderCurrentTextureLocked();
                }
                EndPaint(hwnd, &ps);
                return 0;
            }
            break;

        case WM_LBUTTONDOWN:
        case WM_LBUTTONDBLCLK:
            SetFocus(hwnd);
            if (surf && surf->eventCb) {
                SetCapture(hwnd);
                surf->pointerDown = true;
                float ax = 0, ay = 0;
                bool nearLeft = false;
                surf->MapClientPointToAndroid(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam), ax, ay, nearLeft);
                surf->predictiveBack = nearLeft;
                surf->eventCb(
                    OM_SURFACE_EVENT_FAST_INPUT,
                    nearLeft ? 4 : 0, // kind: 4 = PredictiveBack, 0 = Touch
                    0, 1,
                    nearLeft ? 2.0f : ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
            }
            return 0;

        case WM_MOUSEMOVE:
            if (surf && surf->pointerDown && surf->eventCb) {
                float ax = 0, ay = 0;
                bool nearLeft = false;
                surf->MapClientPointToAndroid(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam), ax, ay, nearLeft);
                surf->eventCb(
                    OM_SURFACE_EVENT_FAST_INPUT,
                    surf->predictiveBack ? 4 : 0,
                    2, 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
            }
            return 0;

        case WM_LBUTTONUP:
            if (surf && surf->pointerDown) {
                ReleaseCapture();
                surf->pointerDown = false;
                if (surf->eventCb) {
                    float ax = 0, ay = 0;
                    bool nearLeft = false;
                    surf->MapClientPointToAndroid(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam), ax, ay, nearLeft);
                    surf->eventCb(
                        OM_SURFACE_EVENT_FAST_INPUT,
                        surf->predictiveBack ? 4 : 0,
                        1, 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                }
                surf->predictiveBack = false;
            }
            return 0;

        case WM_RBUTTONDOWN:
            SetFocus(hwnd);
            if (surf && surf->eventCb) {
                // Right-click -> Android BACK (keycode 4)
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, 4, 0, nullptr);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, 4, 0, nullptr);
            }
            return 0;

        case WM_MBUTTONDOWN:
            SetFocus(hwnd);
            if (surf && surf->eventCb) {
                // Middle-click -> Android HOME (keycode 3)
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, nullptr);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, 3, 0, nullptr);
            }
            return 0;

        case WM_XBUTTONDOWN:
            SetFocus(hwnd);
            if (surf && surf->eventCb) {
                int kc = (GET_XBUTTON_WPARAM(wParam) == XBUTTON1) ? 4 : 187;
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, kc, 0, nullptr);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, kc, 0, nullptr);
            }
            return TRUE;

        case WM_MOUSEWHEEL:
        case WM_MOUSEHWHEEL:
            if (surf && surf->eventCb) {
                POINT pt{ GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam) };
                ScreenToClient(hwnd, &pt);
                float ax = 0, ay = 0;
                bool nearLeft = false;
                surf->MapClientPointToAndroid(pt.x, pt.y, ax, ay, nearLeft);
                short delta = GET_WHEEL_DELTA_WPARAM(wParam);

                if (msg == WM_MOUSEWHEEL && (GET_KEYSTATE_WPARAM(wParam) & MK_CONTROL) != 0) {
                    // Ctrl + Wheel / Trackpad Pinch -> 2-finger pinch-to-zoom
                    float baseSpan = 120.0f;
                    surf->pinchSpan = std::clamp(baseSpan + (delta > 0 ? 46.0f : -46.0f), 36.0f, 320.0f);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 3, 0, 2, ax - baseSpan, ay, ax + baseSpan, ay, 0, 0, 0, 0, nullptr);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 3, 2, 2, ax - surf->pinchSpan, ay, ax + surf->pinchSpan, ay, 0, 0, 0, 0, nullptr);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 3, 1, 2, ax - surf->pinchSpan, ay, ax + surf->pinchSpan, ay, 0, 0, 0, 0, nullptr);
                } else if (msg == WM_MOUSEWHEEL) {
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 1, 2, 1, ax, ay, 0, 0, 0.0f, delta / 120.0f, 0, 0, nullptr);
                } else {
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 1, 2, 1, ax, ay, 0, 0, -delta / 120.0f, 0.0f, 0, 0, nullptr);
                }
            }
            return 0;

        case WM_IME_STARTCOMPOSITION:
            if (surf) surf->SyncImeWindowToAndroidCaret();
            return DefWindowProcW(hwnd, msg, wParam, lParam);

        case WM_IME_COMPOSITION:
            if (surf && surf->eventCb) {
                surf->SyncImeWindowToAndroidCaret();
                HIMC himc = ImmGetContext(hwnd);
                if (himc) {
                    if ((lParam & GCS_COMPSTR) != 0) {
                        std::wstring comp = ReadImmCompositionWString(himc, GCS_COMPSTR);
                        surf->eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, comp.c_str());
                    }
                    if ((lParam & GCS_RESULTSTR) != 0) {
                        std::wstring res = ReadImmCompositionWString(himc, GCS_RESULTSTR);
                        ImmReleaseContext(hwnd, himc);
                        if (!res.empty()) {
                            surf->eventCb(OM_SURFACE_EVENT_IME_COMMIT, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, res.c_str());
                        }
                        // Return 0 so DefWindowProcW does NOT emit duplicate WM_IME_CHAR/WM_CHAR!
                        return 0;
                    }
                    ImmReleaseContext(hwnd, himc);
                }
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);

        case WM_IME_ENDCOMPOSITION:
            if (surf && surf->eventCb) {
                surf->eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, L"");
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);

        case WM_KEYDOWN:
        case WM_SYSKEYDOWN: {
            if (!surf || !surf->eventCb) break;
            bool ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool alt  = (GetKeyState(VK_MENU) & 0x8000) != 0;
            if (ctrl && !alt && wParam == 'V') {
                surf->eventCb(OM_SURFACE_EVENT_PASTE_REQUEST, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, nullptr);
                return 0;
            }
            int32_t ak = MapWin32VkToAndroidKeycode(wParam, ctrl && !alt);
            if (ak > 0) {
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, ak, CurrentAndroidMetaState(), nullptr);
                return 0;
            }
            break;
        }

        case WM_KEYUP:
        case WM_SYSKEYUP: {
            if (!surf || !surf->eventCb) break;
            bool ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool alt  = (GetKeyState(VK_MENU) & 0x8000) != 0;
            if (ctrl && !alt && wParam == 'V') return 0;
            int32_t ak = MapWin32VkToAndroidKeycode(wParam, ctrl && !alt);
            if (ak > 0) {
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, ak, CurrentAndroidMetaState(), nullptr);
                return 0;
            }
            break;
        }

        case WM_CHAR: {
            if (!surf || !surf->eventCb) break;
            bool ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool alt  = (GetKeyState(VK_MENU) & 0x8000) != 0;
            if (ctrl && !alt) return 0; // Ctrl+key already handled in WM_KEYDOWN

            wchar_t ch = static_cast<wchar_t>(wParam);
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

    int w = std::max(64, initial_width);
    int h = std::max(64, initial_height);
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

OM_API void om_surface_resize(void* handle, int view_width, int view_height) {
    if (handle) static_cast<OmStreamSurface*>(handle)->ResizeViewport(view_width, view_height);
}

OM_API void om_surface_set_android_caret(void* handle, float android_x, float android_y, float android_h) {
    if (!handle) return;
    auto* s = static_cast<OmStreamSurface*>(handle);
    {
        std::lock_guard<std::mutex> lk(s->mtx);
        s->androidCaretX = android_x;
        s->androidCaretY = android_y;
        s->androidCaretH = android_h;
    }
    s->SyncImeWindowToAndroidCaret();
}

OM_API int om_surface_capture_bgra(void* handle, uint8_t* out_bgra, uint32_t capacity, int32_t* out_w, int32_t* out_h) {
    if (!handle || !out_w || !out_h) return -1;
    auto* s = static_cast<OmStreamSurface*>(handle);
    std::lock_guard<std::mutex> lk(s->mtx);
    if (s->latestBgra.empty() || s->visibleW == 0 || s->visibleH == 0) return -1;
    *out_w = static_cast<int32_t>(s->visibleW);
    *out_h = static_cast<int32_t>(s->visibleH);
    uint32_t needed = static_cast<uint32_t>(s->latestBgra.size());
    if (!out_bgra) return static_cast<int>(needed);
    if (capacity < needed) return -1;
    memcpy(out_bgra, s->latestBgra.data(), needed);
    return static_cast<int>(needed);
}

OM_API void om_surface_destroy(void* handle) {
    if (!handle) return;
    auto* s = static_cast<OmStreamSurface*>(handle);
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
