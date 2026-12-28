#include "openmeld_shell.h"
#include <d3d11.h>
#include <dxgi1_2.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <codecapi.h>
#include <wrl/client.h>
#include <mutex>
#include <vector>
#include <algorithm>

using Microsoft::WRL::ComPtr;

namespace {

// CLSID_CMSH264DecoderMFT {62CE7E72-4C71-4D20-B15D-452831A87D9D}
static const GUID kClsidCmsH264DecoderMFT = {
    0x62ce7e72, 0x4c71, 0x4d20, { 0xb1, 0x5d, 0x45, 0x28, 0x31, 0xa8, 0x7d, 0x9d }
};

static std::once_flag g_mfInitOnce;

void EnsureMfStarted() {
    std::call_once(g_mfInitOnce, []() {
        CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        MFStartup(MF_VERSION, MFSTARTUP_LITE);
    });
}

inline uint8_t ClampByte(int v) {
    return static_cast<uint8_t>(v < 0 ? 0 : (v > 255 ? 255 : v));
}

// Fast NV12 -> BGRA conversion into mapped staging/backbuffer when D3D11 VideoProcessor varies across GPUs
void ConvertNv12ToBgra(
    const uint8_t* nv12,
    uint32_t stride,
    uint32_t width,
    uint32_t height,
    uint32_t alignedH,
    uint8_t* dstBgra,
    uint32_t dstPitch)
{
    const uint8_t* yPlane = nv12;
    const uint8_t* uvPlane = nv12 + (stride * alignedH);

    for (uint32_t y = 0; y < height; ++y) {
        const uint8_t* yRow = yPlane + y * stride;
        const uint8_t* uvRow = uvPlane + (y / 2) * stride;
        uint8_t* outRow = dstBgra + y * dstPitch;

        for (uint32_t x = 0; x < width; ++x) {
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

struct D3d11MfVideoRenderer {
    HWND hwnd = nullptr;
    std::mutex mtx;
    int viewW = 960;
    int viewH = 1280;
    uint32_t decodedW = 960;
    uint32_t decodedH = 1280;
    uint32_t decodedStride = 960;
    uint32_t decodedAlignedH = 1280;

    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDXGISwapChain1> swapChain;
    ComPtr<ID3D11Texture2D> frameTex;
    ComPtr<IMFTransform> decoder;
    DWORD outSampleSize = 0;

    bool Init(HWND targetHwnd, int w, int h) {
        EnsureMfStarted();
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
        scd.Scaling = DXGI_SCALING_STRETCH;
        scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        scd.AlphaMode = DXGI_ALPHA_MODE_IGNORE;

        hr = factory->CreateSwapChainForHwnd(device.Get(), hwnd, &scd, nullptr, nullptr, &swapChain);
        if (FAILED(hr)) return false;

        return InitH264Decoder(viewW, viewH);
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
                        decodedW = fw;
                        decodedH = fh;
                        decodedAlignedH = (fh + 15u) & ~15u;
                        UINT32 st = 0;
                        if (SUCCEEDED(avail->GetUINT32(MF_MT_DEFAULT_STRIDE, &st)) && st > 0) {
                            decodedStride = st;
                        } else {
                            decodedStride = fw;
                        }
                    }
                    MFT_OUTPUT_STREAM_INFO osi{};
                    decoder->GetOutputStreamInfo(0, &osi);
                    outSampleSize = std::max<DWORD>(osi.cbSize, decodedStride * decodedAlignedH * 3 / 2);
                    EnsureFrameTexture(decodedW, decodedH);
                    return true;
                }
            }
        }
        return false;
    }

    void EnsureFrameTexture(uint32_t w, uint32_t h) {
        if (w == 0 || h == 0 || !device) return;
        if (frameTex) {
            D3D11_TEXTURE2D_DESC existing{};
            frameTex->GetDesc(&existing);
            if (existing.Width == w && existing.Height == h) return;
        }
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
        device->CreateTexture2D(&td, nullptr, &frameTex);
    }

    int SubmitNal(const uint8_t* data, uint32_t len, int64_t ptsUs) {
        std::lock_guard<std::mutex> lk(mtx);
        if (!decoder || !data || len == 0) return -1;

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
        inSample->SetSampleTime(ptsUs * 10); // 100ns units

        HRESULT hr = decoder->ProcessInput(0, inSample.Get(), 0);
        if (hr == MF_E_NOTACCEPTING) {
            DrainOutputs();
            hr = decoder->ProcessInput(0, inSample.Get(), 0);
        }
        DrainOutputs();
        return SUCCEEDED(hr) ? 0 : -1;
    }

    void DrainOutputs() {
        while (true) {
            MFT_OUTPUT_STREAM_INFO osi{};
            decoder->GetOutputStreamInfo(0, &osi);

            ComPtr<IMFSample> outSample;
            if (!(osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES))) {
                DWORD allocSz = std::max<DWORD>(outSampleSize, 1920 * 1088 * 3 / 2);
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
                PresentDecodedSample(readySample);
                if ((osi.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) && odb.pSample) {
                    odb.pSample->Release();
                }
            }
        }
    }

    void PresentDecodedSample(IMFSample* sample) {
        if (!swapChain || !context) return;
        ComPtr<IMFMediaBuffer> buf;
        if (FAILED(sample->ConvertToContiguousBuffer(&buf))) return;
        BYTE* raw = nullptr;
        DWORD curLen = 0;
        if (FAILED(buf->Lock(&raw, nullptr, &curLen))) return;

        // Resize swapchain to match decoded frame dimensions so DXGI hardware stretches crisply
        ComPtr<ID3D11Texture2D> backBuf;
        if (SUCCEEDED(swapChain->GetBuffer(0, IID_PPV_ARGS(&backBuf)))) {
            D3D11_TEXTURE2D_DESC bbDesc{};
            backBuf->GetDesc(&bbDesc);
            if (bbDesc.Width != decodedW || bbDesc.Height != decodedH) {
                backBuf.Reset();
                swapChain->ResizeBuffers(2, decodedW, decodedH, DXGI_FORMAT_B8G8R8A8_UNORM, 0);
                swapChain->GetBuffer(0, IID_PPV_ARGS(&backBuf));
            }
        }

        EnsureFrameTexture(decodedW, decodedH);
        if (frameTex && backBuf && curLen >= decodedStride * decodedH) {
            uint32_t effAlignedH = (curLen >= decodedStride * decodedAlignedH * 3 / 2) ? decodedAlignedH : decodedH;
            D3D11_MAPPED_SUBRESOURCE mapped{};
            if (SUCCEEDED(context->Map(frameTex.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) {
                ConvertNv12ToBgra(
                    raw, decodedStride, decodedW, decodedH, effAlignedH,
                     static_cast<uint8_t*>(mapped.pData), mapped.RowPitch);
                context->Unmap(frameTex.Get(), 0);
                context->CopyResource(backBuf.Get(), frameTex.Get());
            }
        }
        buf->Unlock();
        swapChain->Present(0, 0);
    }

    void ResizeViewport(int w, int h) {
        std::lock_guard<std::mutex> lk(mtx);
        viewW = std::max(64, w);
        viewH = std::max(64, h);
    }
};

} // namespace

OM_API void* om_video_renderer_create(HWND target_hwnd, int initial_width, int initial_height) {
    auto* r = new D3d11MfVideoRenderer();
    if (!r->Init(target_hwnd, initial_width, initial_height)) {
        delete r;
        return nullptr;
    }
    return r;
}

OM_API int om_video_renderer_submit_h264(void* handle, const uint8_t* nal_data, uint32_t nal_len, int64_t pts_us) {
    if (!handle) return -1;
    return static_cast<D3d11MfVideoRenderer*>(handle)->SubmitNal(nal_data, nal_len, pts_us);
}

OM_API void om_video_renderer_resize(void* handle, int view_width, int view_height) {
    if (!handle) return;
    static_cast<D3d11MfVideoRenderer*>(handle)->ResizeViewport(view_width, view_height);
}

OM_API void om_video_renderer_destroy(void* handle) {
    if (!handle) return;
    delete static_cast<D3d11MfVideoRenderer*>(handle);
}
