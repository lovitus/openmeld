#include "openmeld_shell.h"
#include <windowsx.h>
#include <imm.h>
#include <oaidl.h>
#include <d3d11.h>
#include <d3d11_1.h>
#include <d3d11_4.h>
#include <dxgi1_2.h>
#include <dxgi1_3.h>
#include <dxgi1_5.h>
#include <d3dcompiler.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfobjects.h>
#include <mftransform.h>
#include <mferror.h>
#include <icodecapi.h>
#include <codecapi.h>
#include <wrl/client.h>
#include <array>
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

// CODECAPI_AVLowLatencyMode {9C27891A-ED7A-40E1-88E8-B22727A024EE} (exact Windows SDK codecapi.h & H264Decoder.cs GUID!)
static const GUID kCodecApiAvLowLatencyMode = {
    0x9c27891a, 0xed7a, 0x40e1, { 0x88, 0xe8, 0xb2, 0x27, 0x27, 0xa0, 0x24, 0xee }
};

// CODECAPI_AVDecVideoFastDecodeMode {6B529F7D-D3B1-49C6-A999-9EC6911BEDBF}
static const GUID kCodecApiAvDecVideoFastDecodeMode = {
    0x6b529f7d, 0xd3b1, 0x49c6, { 0xa9, 0x99, 0x9e, 0xc6, 0x91, 0x1b, 0xed, 0xbf }
};

static constexpr DWORD kNv12FourCC = 0x3231564Eu; // 'NV12' (842094158)
static constexpr UINT_PTR kTimerLongPress = 1001u;
static constexpr UINT_PTR kTimerPinchEnd  = 1002u;
static constexpr UINT kMsgApplyImeMode    = WM_APP + 0x4Du;
static constexpr UINT kMsgSyncImeCaret    = WM_APP + 0x4Eu;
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

// ============================================================================
// Standards-Compliant ITU-T H.264 SPS VUI Zero-Reorder Injector
// Guarantees bitstream_restriction_flag = 1, max_num_reorder_frames = 0 so
// CMSH264DecoderMFT outputs every decoded frame on the EXACT same ProcessInput
// turn with ZERO 1-to-16 frame DPB reorder delay (even on single static clicks).
// Falls back cleanly to original SPS bytes if any syntax is unexpected.
// ============================================================================
class H264BitReader {
public:
    H264BitReader(const uint8_t* bytes, size_t totalBits) noexcept
        : data_(bytes), totalBits_(totalBits) {}

    size_t BitPos() const noexcept { return bitPos_; }
    size_t TotalBits() const noexcept { return totalBits_; }
    bool AtEnd() const noexcept { return bitPos_ == totalBits_; }

    uint32_t GetBitAt(size_t idx) const noexcept {
        return (data_[idx >> 3] >> (7u - (idx & 7u))) & 1u;
    }

    bool ReadBit(uint32_t& out) noexcept {
        if (bitPos_ >= totalBits_) return false;
        out = GetBitAt(bitPos_++);
        return true;
    }

    bool ReadBits(int count, uint32_t& out) noexcept {
        if (count < 0 || count > 32) return false;
        if (bitPos_ + static_cast<size_t>(count) > totalBits_) return false;
        uint32_t v = 0;
        for (int i = 0; i < count; ++i) {
            v = (v << 1) | GetBitAt(bitPos_++);
        }
        out = v;
        return true;
    }

    bool ReadUe(uint32_t& out) noexcept {
        int leadingZeros = 0;
        uint32_t bit = 0;
        while (true) {
            if (!ReadBit(bit)) return false;
            if (bit == 1u) break;
            if (++leadingZeros > 31) return false;
        }
        if (leadingZeros == 0) {
            out = 0u;
            return true;
        }
        uint32_t suffix = 0;
        if (!ReadBits(leadingZeros, suffix)) return false;
        if (leadingZeros == 31 && suffix == 0x7FFFFFFFu) return false;
        out = ((1u << leadingZeros) - 1u) + suffix;
        return true;
    }

    bool ReadSe(int32_t& out) noexcept {
        uint32_t codeNum = 0;
        if (!ReadUe(codeNum)) return false;
        uint32_t mag = (codeNum >> 1) + (codeNum & 1u);
        if (codeNum & 1u) {
            out = static_cast<int32_t>(mag);
        } else {
            out = -static_cast<int32_t>(mag);
        }
        return true;
    }

private:
    const uint8_t* data_ = nullptr;
    size_t totalBits_ = 0;
    size_t bitPos_ = 0;
};

class H264BitWriter {
public:
    void ReserveBytes(size_t n) { bytes_.reserve(n); }

    void WriteBit(uint32_t bit) {
        if ((bitCount_ & 7u) == 0u) {
            bytes_.push_back(0u);
        }
        if (bit & 1u) {
            bytes_.back() |= static_cast<uint8_t>(1u << (7u - (bitCount_ & 7u)));
        }
        ++bitCount_;
    }

    void WriteBits(uint32_t val, int count) {
        for (int i = count - 1; i >= 0; --i) {
            WriteBit((val >> i) & 1u);
        }
    }

    void WriteUe(uint32_t val) {
        uint64_t code = static_cast<uint64_t>(val) + 1ULL;
        int lz = 0;
        while ((code >> (lz + 1)) != 0ULL) {
            ++lz;
        }
        for (int i = 0; i < lz; ++i) {
            WriteBit(0u);
        }
        WriteBit(1u);
        for (int i = lz - 1; i >= 0; --i) {
            WriteBit(static_cast<uint32_t>((code >> i) & 1ULL));
        }
    }

    void CopyBits(const H264BitReader& src, size_t fromBit, size_t toBit) {
        for (size_t i = fromBit; i < toBit; ++i) {
            WriteBit(src.GetBitAt(i));
        }
    }

    std::vector<uint8_t> FinishToAnnexB(uint8_t nalHeader) {
        WriteBit(1u);
        while ((bitCount_ & 7u) != 0u) {
            WriteBit(0u);
        }
        std::vector<uint8_t> out;
        out.reserve(5u + bytes_.size() + 8u);
        out.push_back(0x00u);
        out.push_back(0x00u);
        out.push_back(0x00u);
        out.push_back(0x01u);
        out.push_back(nalHeader);

        int zeroCount = 0;
        for (uint8_t b : bytes_) {
            if (zeroCount >= 2 && b <= 0x03u) {
                out.push_back(0x03u);
                zeroCount = 0;
            }
            out.push_back(b);
            if (b == 0x00u) ++zeroCount;
            else zeroCount = 0;
        }
        return out;
    }

private:
    std::vector<uint8_t> bytes_;
    size_t bitCount_ = 0;
};

bool SkipHrdParameters(H264BitReader& br) noexcept {
    uint32_t cpbCntMinus1 = 0, tmp = 0;
    if (!br.ReadUe(cpbCntMinus1) || cpbCntMinus1 > 31u) return false;
    if (!br.ReadBits(8, tmp)) return false;
    for (uint32_t i = 0; i <= cpbCntMinus1; ++i) {
        if (!br.ReadUe(tmp) || !br.ReadUe(tmp) || !br.ReadBit(tmp)) return false;
    }
    if (!br.ReadBits(20, tmp)) return false;
    return true;
}

bool IsHighChromaProfileIdc(uint32_t profileIdc) noexcept {
    switch (profileIdc) {
        case 100u: case 110u: case 122u: case 244u: case 44u:
        case 83u:  case 86u:  case 118u: case 128u: case 138u:
        case 139u: case 134u: case 135u:
            return true;
        default:
            return false;
    }
}

std::vector<uint8_t> RewriteSpsForZeroLatency(const uint8_t* nalPayload, size_t nalLen) {
    auto makeOriginalAnnexB = [&]() -> std::vector<uint8_t> {
        std::vector<uint8_t> orig;
        orig.reserve(4u + nalLen);
        orig.insert(orig.end(), { 0x00u, 0x00u, 0x00u, 0x01u });
        orig.insert(orig.end(), nalPayload, nalPayload + nalLen);
        return orig;
    };

    if (!nalPayload || nalLen < 4u || (nalPayload[0] & 0x1Fu) != 7u) {
        return makeOriginalAnnexB();
    }
    const uint8_t nalHeader = nalPayload[0];

    size_t trimmedLen = nalLen;
    while (trimmedLen > 1u && nalPayload[trimmedLen - 1u] == 0x00u) {
        --trimmedLen;
    }
    if (trimmedLen < 4u) {
        return makeOriginalAnnexB();
    }

    std::vector<uint8_t> rbsp;
    rbsp.reserve(trimmedLen);
    int zeroCount = 0;
    for (size_t i = 1u; i < trimmedLen; ++i) {
        uint8_t b = nalPayload[i];
        if (zeroCount >= 2 && b == 0x03u) {
            if (i + 1u < trimmedLen && nalPayload[i + 1u] > 0x03u) {
                return makeOriginalAnnexB();
            }
            zeroCount = 0;
            continue;
        }
        rbsp.push_back(b);
        if (b == 0x00u) ++zeroCount;
        else zeroCount = 0;
    }

    size_t lastNonZero = rbsp.size();
    while (lastNonZero > 0u && rbsp[lastNonZero - 1u] == 0x00u) {
        --lastNonZero;
    }
    if (lastNonZero < 3u) {
        return makeOriginalAnnexB();
    }

    uint8_t tailByte = rbsp[lastNonZero - 1u];
    int stopBitFromLsb = 0;
    while (((tailByte >> stopBitFromLsb) & 1u) == 0u) {
        ++stopBitFromLsb;
    }
    size_t payloadBits = (lastNonZero - 1u) * 8u + static_cast<size_t>(7 - stopBitFromLsb);

    H264BitReader br(rbsp.data(), payloadBits);
    uint32_t profileIdc = 0, constraintFlags = 0, levelIdc = 0, spsId = 0;
    if (!br.ReadBits(8, profileIdc)
        || !br.ReadBits(8, constraintFlags)
        || !br.ReadBits(8, levelIdc)
        || !br.ReadUe(spsId) || spsId > 31u) {
        return makeOriginalAnnexB();
    }

    if (IsHighChromaProfileIdc(profileIdc)) {
        uint32_t chromaFormatIdc = 0, bitDepthLuma = 0, bitDepthChroma = 0, tmp = 0, scalingMatrixPresent = 0;
        if (!br.ReadUe(chromaFormatIdc) || chromaFormatIdc > 3u) return makeOriginalAnnexB();
        if (chromaFormatIdc == 3u && !br.ReadBit(tmp)) return makeOriginalAnnexB();
        if (!br.ReadUe(bitDepthLuma) || bitDepthLuma > 6u) return makeOriginalAnnexB();
        if (!br.ReadUe(bitDepthChroma) || bitDepthChroma > 6u) return makeOriginalAnnexB();
        if (!br.ReadBit(tmp)) return makeOriginalAnnexB();
        if (!br.ReadBit(scalingMatrixPresent)) return makeOriginalAnnexB();
        if (scalingMatrixPresent != 0u) {
            int listCount = (chromaFormatIdc != 3u) ? 8 : 12;
            for (int i = 0; i < listCount; ++i) {
                uint32_t listPresent = 0;
                if (!br.ReadBit(listPresent)) return makeOriginalAnnexB();
                if (listPresent != 0u) {
                    int listSize = (i < 6) ? 16 : 64;
                    int lastScale = 8, nextScale = 8;
                    for (int j = 0; j < listSize; ++j) {
                        if (nextScale != 0) {
                            int32_t deltaScale = 0;
                            if (!br.ReadSe(deltaScale)) return makeOriginalAnnexB();
                            nextScale = ((lastScale + deltaScale) % 256 + 256) % 256;
                        }
                        lastScale = (nextScale == 0) ? lastScale : nextScale;
                    }
                }
            }
        }
    }

    uint32_t log2MaxFrameNum = 0, pocType = 0;
    if (!br.ReadUe(log2MaxFrameNum) || log2MaxFrameNum > 12u) return makeOriginalAnnexB();
    if (!br.ReadUe(pocType) || pocType > 2u) return makeOriginalAnnexB();
    if (pocType == 0u) {
        uint32_t log2MaxPocLsb = 0;
        if (!br.ReadUe(log2MaxPocLsb) || log2MaxPocLsb > 12u) return makeOriginalAnnexB();
    } else if (pocType == 1u) {
        uint32_t deltaAlwaysZero = 0, numRefInCycle = 0;
        int32_t stmp = 0;
        if (!br.ReadBit(deltaAlwaysZero)
            || !br.ReadSe(stmp)
            || !br.ReadSe(stmp)
            || !br.ReadUe(numRefInCycle) || numRefInCycle > 255u) {
            return makeOriginalAnnexB();
        }
        for (uint32_t i = 0; i < numRefInCycle; ++i) {
            if (!br.ReadSe(stmp)) return makeOriginalAnnexB();
        }
    }

    uint32_t maxNumRefFrames = 0, tmpBit = 0, tmpUe = 0, frameMbsOnly = 0, frameCropping = 0;
    if (!br.ReadUe(maxNumRefFrames) || maxNumRefFrames > 16u) return makeOriginalAnnexB();
    if (!br.ReadBit(tmpBit)) return makeOriginalAnnexB();
    if (!br.ReadUe(tmpUe)) return makeOriginalAnnexB();
    if (!br.ReadUe(tmpUe)) return makeOriginalAnnexB();
    if (!br.ReadBit(frameMbsOnly)) return makeOriginalAnnexB();
    if (frameMbsOnly == 0u && !br.ReadBit(tmpBit)) return makeOriginalAnnexB();
    if (!br.ReadBit(tmpBit)) return makeOriginalAnnexB();
    if (!br.ReadBit(frameCropping)) return makeOriginalAnnexB();
    if (frameCropping != 0u) {
        for (int i = 0; i < 4; ++i) {
            if (!br.ReadUe(tmpUe)) return makeOriginalAnnexB();
        }
    }

    const size_t vuiPresentBitPos = br.BitPos();
    uint32_t vuiPresent = 0;
    if (!br.ReadBit(vuiPresent)) return makeOriginalAnnexB();

    const uint32_t targetDecFrameBuffering = (std::max)(1u, maxNumRefFrames);

    auto writeBitstreamRestrictionFields = [&](H264BitWriter& bw) {
        bw.WriteBit(1u);
        bw.WriteUe(0u);
        bw.WriteUe(0u);
        bw.WriteUe(15u);
        bw.WriteUe(15u);
        bw.WriteUe(0u);
        bw.WriteUe(targetDecFrameBuffering);
    };

    if (vuiPresent == 0u) {
        if (!br.AtEnd()) {
            return makeOriginalAnnexB();
        }
        H264BitWriter bw;
        bw.ReserveBytes(rbsp.size() + 8u);
        bw.CopyBits(br, 0u, vuiPresentBitPos);
        bw.WriteBit(1u);
        bw.WriteBits(0u, 8);
        bw.WriteBit(1u);
        writeBitstreamRestrictionFields(bw);
        return bw.FinishToAnnexB(nalHeader);
    }

    uint32_t flag = 0, val = 0;
    if (!br.ReadBit(flag)) return makeOriginalAnnexB();
    if (flag != 0u) {
        if (!br.ReadBits(8, val)) return makeOriginalAnnexB();
        if (val == 255u && !br.ReadBits(32, val)) return makeOriginalAnnexB();
    }
    if (!br.ReadBit(flag)) return makeOriginalAnnexB();
    if (flag != 0u && !br.ReadBit(val)) return makeOriginalAnnexB();

    if (!br.ReadBit(flag)) return makeOriginalAnnexB();
    if (flag != 0u) {
        uint32_t colourDesc = 0;
        if (!br.ReadBits(4, val) || !br.ReadBit(colourDesc)) return makeOriginalAnnexB();
        if (colourDesc != 0u && !br.ReadBits(24, val)) return makeOriginalAnnexB();
    }
    if (!br.ReadBit(flag)) return makeOriginalAnnexB();
    if (flag != 0u) {
        if (!br.ReadUe(val) || !br.ReadUe(val)) return makeOriginalAnnexB();
    }
    if (!br.ReadBit(flag)) return makeOriginalAnnexB();
    if (flag != 0u) {
        if (!br.ReadBits(32, val) || !br.ReadBits(32, val) || !br.ReadBit(val)) return makeOriginalAnnexB();
    }
    uint32_t nalHrd = 0, vclHrd = 0;
    if (!br.ReadBit(nalHrd)) return makeOriginalAnnexB();
    if (nalHrd != 0u && !SkipHrdParameters(br)) return makeOriginalAnnexB();
    if (!br.ReadBit(vclHrd)) return makeOriginalAnnexB();
    if (vclHrd != 0u && !SkipHrdParameters(br)) return makeOriginalAnnexB();
    if ((nalHrd != 0u || vclHrd != 0u) && !br.ReadBit(val)) return makeOriginalAnnexB();
    if (!br.ReadBit(val)) return makeOriginalAnnexB();

    const size_t restrictionFlagBitPos = br.BitPos();
    uint32_t restrictionFlag = 0;
    if (!br.ReadBit(restrictionFlag)) return makeOriginalAnnexB();

    if (restrictionFlag == 0u) {
        if (!br.AtEnd()) return makeOriginalAnnexB();
        H264BitWriter bw;
        bw.ReserveBytes(rbsp.size() + 8u);
        bw.CopyBits(br, 0u, restrictionFlagBitPos);
        bw.WriteBit(1u);
        writeBitstreamRestrictionFields(bw);
        return bw.FinishToAnnexB(nalHeader);
    }

    uint32_t mvOverPic = 0, maxBytesDenom = 0, maxBitsDenom = 0, log2MvH = 0, log2MvV = 0;
    if (!br.ReadBit(mvOverPic)
        || !br.ReadUe(maxBytesDenom)
        || !br.ReadUe(maxBitsDenom)
        || !br.ReadUe(log2MvH)
        || !br.ReadUe(log2MvV)) {
        return makeOriginalAnnexB();
    }
    const size_t reorderBitPos = br.BitPos();
    uint32_t existingReorder = 0, existingBuffering = 0;
    if (!br.ReadUe(existingReorder) || !br.ReadUe(existingBuffering)) {
        return makeOriginalAnnexB();
    }
    if (existingReorder == 0u) {
        return makeOriginalAnnexB();
    }
    if (!br.AtEnd()) {
        return makeOriginalAnnexB();
    }

    H264BitWriter bw;
    bw.ReserveBytes(rbsp.size() + 8u);
    bw.CopyBits(br, 0u, reorderBitPos);
    bw.WriteUe(0u);
    bw.WriteUe((std::max)(targetDecFrameBuffering, (std::min)(existingBuffering, 16u)));
    return bw.FinishToAnnexB(nalHeader);
}

struct AnnexBScanResult {
    bool hasSps = false;
    bool hasPps = false;
    bool hasIdr = false;
    bool hasNonIdrSlice = false;
    std::vector<uint8_t> spsNal;
    std::vector<uint8_t> ppsNal;
    std::vector<uint8_t> rewrittenStream;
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

    struct NalSpan {
        uint32_t scPos;
        uint32_t payloadPos;
        uint32_t endPos;
        uint8_t nalType;
    };
    std::vector<NalSpan> spans;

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
            spans.push_back(NalSpan{ curSc, curPayload, nalEnd, nalType });
            if (nalType == 7u) {
                res.hasSps = true;
                res.spsNal = RewriteSpsForZeroLatency(data + curPayload, nalEnd - curPayload);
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

    if (res.hasSps && (res.hasIdr || res.hasNonIdrSlice || spans.size() > 1u)) {
        res.rewrittenStream.reserve(len + 24u);
        for (const auto& sp : spans) {
            if (sp.nalType == 7u) {
                std::vector<uint8_t> rewrittenSps = RewriteSpsForZeroLatency(
                    data + sp.payloadPos, sp.endPos - sp.payloadPos);
                res.rewrittenStream.insert(res.rewrittenStream.end(), rewrittenSps.begin(), rewrittenSps.end());
            } else {
                res.rewrittenStream.insert(res.rewrittenStream.end(), data + sp.scPos, data + sp.endPos);
            }
        }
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
        case VK_RETURN:       return 66;  // KEYCODE_ENTER (both main Enter and extended Numpad Enter)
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

bool ShouldSuppressTranslatedCharVk(WPARAM vk) {
    return (vk >= 'A' && vk <= 'Z')
        || (vk >= '0' && vk <= '9')
        || (vk >= VK_NUMPAD0 && vk <= VK_NUMPAD9)
        || (vk == VK_SPACE)
        || (vk == VK_BACK)
        || (vk == VK_RETURN)
        || (vk == VK_TAB)
        || (vk == VK_ESCAPE);
}

bool IsModifierOnlyVk(WPARAM vk) {
    switch (vk) {
        case VK_SHIFT:
        case VK_LSHIFT:
        case VK_RSHIFT:
        case VK_CONTROL:
        case VK_LCONTROL:
        case VK_RCONTROL:
        case VK_MENU:
        case VK_LMENU:
        case VK_RMENU:
        case VK_CAPITAL:
        case VK_NUMLOCK:
        case VK_LWIN:
        case VK_RWIN:
            return true;
        default:
            return false;
    }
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

    // Non-blocking async Luma sampling state
    ULONGLONG lastLumaSampleTickMs = 0;
    ComPtr<ID3D11Texture2D> lumaStagingTex;
    uint32_t lumaStagingW = 0;
    uint32_t lumaStagingH = 0;
    bool lumaStagingPending = false;

    // Decoupled presentation thread & rotation hold state (1:1 VideoRenderer.cs)
    std::atomic<bool> disposed{ false };
    std::atomic<bool> holdPresentation{ false };
    std::atomic<bool> frameDirty{ true };
    HANDLE presentRequestedEvent = nullptr;
    std::thread presentThread;
    int swapChainW = 640;
    int swapChainH = 960;
    UINT swapChainFlags = 0;
    bool allowTearingPresent = false;

    // 100% Lock-Free Atomic Viewport & Caret Snapshot for 0 ns Win32 Input Thread Execution
    std::atomic<uint64_t> atomicViewSize{ (static_cast<uint64_t>(640u) << 32) | 960u };
    std::atomic<uint64_t> atomicVisibleSize{ (static_cast<uint64_t>(960u) << 32) | 1280u };
    std::atomic<bool> atomicViewportDirty{ false };
    std::atomic<float> atomicCaretX{ 100.0f };
    std::atomic<float> atomicCaretY{ 200.0f };
    std::atomic<float> atomicCaretH{ 28.0f };

    // Pointer, Multi-Touch, Hover, Edge Gesture, Right-Click Long-Press, Pinch & Keyboard/IME state (UI thread exclusively)
    std::atomic<uint32_t> lastTimingUs{ 0 };
    std::atomic<int> rightClickMode{ 0 }; // 0 = 600ms Long-Press (default), 1 = Android BACK (4)
    std::atomic<int> pcImeEnabled{ 1 };   // 1 = PC IME bridge enabled (default), 0 = raw keycodes for A-Z, 0-9, Space
    int lastAppliedImmMode = -1;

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
    float lastDragAx = -1000.0f;
    float lastDragAy = -1000.0f;
    LONGLONG pointerDownQpc = 0;
    LONGLONG lastDragMoveQpc = 0;

    bool edgeGestureActive = false;
    int edgeGestureSubtype = 0; // 1 = LeftEdgeBack, 2 = BottomNav, 3 = TopNotif
    float edgeGestureLastAx = 0.0f;
    float edgeGestureLastAy = 0.0f;
    LONGLONG edgeGestureDownQpc = 0;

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
    LONGLONG pinchStartQpc = 0;

    bool imeComposing = false;
    ULONGLONG lastImeActivityTickMs = 0;
    ULONGLONG lastImeGcsResultTickMs = 0;
    bool suppressNextEscapeKeyUp = false;
    bool suppressNextCharFromRawKey = false;
    uint32_t lastSuppressedRawScanCode = 0;
    wchar_t pendingHighSurrogate = 0;
    std::unordered_map<uint32_t, std::pair<int32_t, int32_t>> pressedKeys;

    // D3D11 + VideoProcessor + MediaFoundation Hardware/Software Decode Pipeline
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11DeviceContext1> context1;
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

    // Lazy ring pool of reusable IMFSample + IMFMediaBuffer slots:
    // 0 bytes until first use, 128 KiB initial compressed-NAL allocation, grown on demand, capped at 512 KiB retained per slot.
    struct ReusableInputSlot {
        ComPtr<IMFSample> sample;
        ComPtr<IMFMediaBuffer> buffer;
        uint32_t capacity = 0;
    };
    static constexpr size_t kInputPoolSize = 8u;
    static constexpr uint32_t kInputSlotInitialCapBytes  = 128u * 1024u;
    static constexpr uint32_t kInputSlotMaxRetainedBytes = 512u * 1024u;
    std::array<ReusableInputSlot, kInputPoolSize> inputPool{};
    size_t inputPoolCursor = 0;

    static uint64_t PackSizePair(uint32_t w, uint32_t h) noexcept {
        return (static_cast<uint64_t>(w) << 32) | static_cast<uint64_t>(h);
    }

    static void UnpackSizePair(uint64_t packed, uint32_t& outW, uint32_t& outH) noexcept {
        outW = (std::max)(1u, static_cast<uint32_t>(packed >> 32));
        outH = (std::max)(1u, static_cast<uint32_t>(packed & 0xFFFFFFFFULL));
    }

    void PublishVisibleSize(uint32_t w, uint32_t h) noexcept {
        atomicVisibleSize.store(PackSizePair((std::max)(1u, w), (std::max)(1u, h)), std::memory_order_release);
    }

    void PublishViewSize(int w, int h) noexcept {
        uint32_t uw = static_cast<uint32_t>((std::max)(64, w));
        uint32_t uh = static_cast<uint32_t>((std::max)(64, h));
        atomicViewSize.store(PackSizePair(uw, uh), std::memory_order_release);
    }

    // 100% Lock-Free aspect-fitted viewport query (0 ns mutex wait from UI/WndProc/decode/present threads)
    void ComputeAspectViewport(float& vpX, float& vpY, float& vpW, float& vpH, uint32_t* outVisW = nullptr, uint32_t* outVisH = nullptr) const noexcept {
        uint32_t vwU = 640u, vhU = 960u;
        uint32_t fwU = 960u, fhU = 1280u;
        UnpackSizePair(atomicViewSize.load(std::memory_order_acquire), vwU, vhU);
        UnpackSizePair(atomicVisibleSize.load(std::memory_order_acquire), fwU, fhU);
        if (outVisW) *outVisW = fwU;
        if (outVisH) *outVisH = fhU;

        float vw = static_cast<float>(vwU);
        float vh = static_cast<float>(vhU);
        float fw = static_cast<float>(fwU);
        float fh = static_cast<float>(fhU);
        float scale = (std::min)(vw / fw, vh / fh);
        vpW = (std::max)(1.0f, fw * scale);
        vpH = (std::max)(1.0f, fh * scale);
        vpX = (vw - vpW) * 0.5f;
        vpY = (vh - vpH) * 0.5f;
    }

    // 100% Lock-Free physical client pixel (cx, cy) -> sub-pixel Android [0 .. visibleW - 1] x [0 .. visibleH - 1].
    // Preserves floating-point sub-pixel precision for silky-smooth Android VelocityTracker flings!
    bool MapClientPointToAndroid(int cx, int cy, float& outAx, float& outAy, bool clampToRect) const noexcept {
        float vpX = 0.0f, vpY = 0.0f, vpW = 1.0f, vpH = 1.0f;
        uint32_t vw = 960u, vh = 1280u;
        ComputeAspectViewport(vpX, vpY, vpW, vpH, &vw, &vh);
        float fcx = static_cast<float>(cx);
        float fcy = static_cast<float>(cy);
        bool inside = (fcx >= vpX && fcx < (vpX + vpW) && fcy >= vpY && fcy < (vpY + vpH));
        if (!inside && !clampToRect) {
            return false;
        }

        float maxX = static_cast<float>((std::max)(1u, vw) - 1u);
        float maxY = static_cast<float>((std::max)(1u, vh) - 1u);
        float normX = std::clamp((fcx - vpX) / vpW, 0.0f, 1.0f);
        float normY = std::clamp((fcy - vpY) / vpH, 0.0f, 1.0f);
        outAx = std::clamp(normX * maxX, 0.0f, maxX);
        outAy = std::clamp(normY * maxY, 0.0f, maxY);
        return true;
    }

    // Detects outer bezel swipes (18px margin just outside the aspect-fitted screen) for 4-phase
    // Android SystemEdgeGesture (1 = LeftEdgeBack, 2 = BottomNav, 3 = TopNotif) without EVER hijacking in-screen taps!
    int HitTestOuterBezelEdgeGesture(int cx, int cy, float& outAx, float& outAy) const noexcept {
        float vpX = 0.0f, vpY = 0.0f, vpW = 1.0f, vpH = 1.0f;
        uint32_t vw = 960u, vh = 1280u;
        ComputeAspectViewport(vpX, vpY, vpW, vpH, &vw, &vh);
        float fcx = static_cast<float>(cx);
        float fcy = static_cast<float>(cy);
        constexpr float kBezelBandPx = 18.0f;

        int subtype = 0;
        if (fcx >= vpX - kBezelBandPx && fcx < vpX && fcy >= vpY && fcy < vpY + vpH) {
            subtype = 1; // LeftEdgeBack
        } else if (fcy >= vpY + vpH && fcy <= vpY + vpH + kBezelBandPx && fcx >= vpX && fcx < vpX + vpW) {
            subtype = 2; // BottomNav
        } else if (fcy >= vpY - kBezelBandPx && fcy < vpY && fcx >= vpX && fcx < vpX + vpW) {
            subtype = 3; // TopNotif
        }
        if (subtype == 0) return 0;

        MapClientPointToAndroid(cx, cy, outAx, outAy, /*clampToRect=*/true);
        return subtype;
    }

    // 100% Lock-Free IMM32 caret position sync (MUST run on hwnd's owning UI thread)
    void SyncImeWindowToAndroidCaret() noexcept {
        if (!hwnd || pcImeEnabled.load(std::memory_order_acquire) == 0) return;
        float vpX = 0.0f, vpY = 0.0f, vpW = 1.0f, vpH = 1.0f;
        uint32_t visW = 960u, visH = 1280u;
        ComputeAspectViewport(vpX, vpY, vpW, vpH, &visW, &visH);
        float cx = atomicCaretX.load(std::memory_order_relaxed);
        float cy = atomicCaretY.load(std::memory_order_relaxed);
        float ch = atomicCaretH.load(std::memory_order_relaxed);
        int localX = static_cast<int>(vpX + (cx / static_cast<float>((std::max)(1u, visW))) * vpW);
        int localY = static_cast<int>(vpY + (cy / static_cast<float>((std::max)(1u, visH))) * vpH);
        int localH = (std::max)(18, static_cast<int>((ch / static_cast<float>((std::max)(1u, visH))) * vpH));
        om_ime_set_caret_pos(hwnd, localX, localY, localH);
    }

    // Caches lastAppliedImmMode so ImmAssociateContextEx is ONLY called when IME mode actually transitions
    // (eliminating 2-15ms cross-process TSF/ctfmon RPC stalls on every mouse click!)
    void ApplyImmAssociation(bool syncCaretIfEnabled = false) {
        if (!hwnd) return;
        int desiredMode = (pcImeEnabled.load(std::memory_order_acquire) != 0) ? 1 : 0;
        if (desiredMode == lastAppliedImmMode) {
            if (desiredMode != 0 && syncCaretIfEnabled) {
                SyncImeWindowToAndroidCaret();
            }
            return;
        }
        lastAppliedImmMode = desiredMode;
        if (desiredMode != 0) {
            ImmAssociateContextEx(hwnd, nullptr, IACE_DEFAULT);
            SyncImeWindowToAndroidCaret();
        } else {
            bool wasComp = imeComposing;
            imeComposing = false;
            pendingHighSurrogate = 0;
            suppressNextCharFromRawKey = false;
            lastSuppressedRawScanCode = 0;
            HIMC himc = ImmGetContext(hwnd);
            if (himc) {
                ImmNotifyIME(himc, NI_COMPOSITIONSTR, CPS_CANCEL, 0);
                ImmReleaseContext(hwnd, himc);
            }
            ImmAssociateContext(hwnd, nullptr);
            imeComposing = false;
            pendingHighSurrogate = 0;
            lastImeActivityTickMs = 0;
            lastImeGcsResultTickMs = 0;
            suppressNextEscapeKeyUp = false;
            if (wasComp && eventCb) {
                eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, L"");
            }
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

    void RequestPresent() noexcept {
        if (!disposed.load(std::memory_order_acquire) && presentRequestedEvent != nullptr) {
            frameDirty.store(true, std::memory_order_release);
            SetEvent(presentRequestedEvent);
        }
    }

    void SetHoldPresentation(bool hold) noexcept {
        bool wasHeld = holdPresentation.exchange(hold, std::memory_order_acq_rel);
        if (wasHeld && !hold) {
            RequestPresent();
        }
    }

    void ReleaseFallbackResourcesLocked() {
        fallbackBgraSrv.Reset();
        fallbackBgraTex.Reset();
        if (!fallbackBgra.empty() || fallbackBgra.capacity() > 0u) {
            std::vector<uint8_t>().swap(fallbackBgra);
        }
    }

    void TrimDxgiDeviceLocked() {
        if (context) {
            context->Flush();
        }
        if (device) {
            ComPtr<IDXGIDevice3> dxgiDev3;
            if (SUCCEEDED(device.As(&dxgiDev3)) && dxgiDev3) {
                dxgiDev3->Trim();
            }
        }
    }

    void ShutdownAndTrimGpuResources() {
        std::lock_guard<std::recursive_mutex> lk(mtx);
        if (decoder) {
            decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            decoder->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            decoder.Reset();
        }
        dxgiDeviceManager.Reset();
        dxgiResetToken = 0;
        swOutputSample.Reset();
        for (auto& slot : inputPool) {
            slot.sample.Reset();
            slot.buffer.Reset();
            slot.capacity = 0;
        }
        std::vector<uint8_t>().swap(cachedSps);
        std::vector<uint8_t>().swap(cachedPps);

        ReleasePictureSurfaceLocked();
        ReleaseFallbackResourcesLocked();
        rtv.Reset();
        sampler.Reset();
        ps.Reset();
        vs.Reset();
        swapChain.Reset();
        videoContext1.Reset();
        videoContext.Reset();
        videoDevice.Reset();

        if (context) {
            context->ClearState();
            context->Flush();
        }
        TrimDxgiDeviceLocked();
        context1.Reset();
        context.Reset();
        device.Reset();
    }

    void ShutdownPresentThread() {
        {
            std::lock_guard<std::recursive_mutex> lk(mtx);
            disposed.store(true, std::memory_order_release);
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

    void EmitHoverExitIfActive() noexcept {
        if (!hoverActive) return;
        hoverActive = false;
        float hx = static_cast<float>((std::max)(0, lastHoverAx));
        float hy = static_cast<float>((std::max)(0, lastHoverAy));
        lastHoverAx = -1;
        lastHoverAy = -1;
        if (eventCb) {
            lastTimingUs.store(ElapsedMicrosSince(hoverStartQpc), std::memory_order_release);
            eventCb(OM_SURFACE_EVENT_FAST_INPUT, 5, 3, 1, hx, hy, 0, 0, 0, 0, 0, 0, nullptr);
        }
    }

    void CancelActiveEdgeGesture() noexcept {
        if (!edgeGestureActive) return;
        int subtype = edgeGestureSubtype;
        float ax = edgeGestureLastAx;
        float ay = edgeGestureLastAy;
        uint32_t elapsed = ElapsedMicrosSince(edgeGestureDownQpc);
        edgeGestureActive = false;
        edgeGestureSubtype = 0;
        if (eventCb) {
            lastTimingUs.store(elapsed, std::memory_order_release);
            eventCb(OM_SURFACE_EVENT_FAST_INPUT, 4, 3, subtype, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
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
            lastTimingUs.store(0u, std::memory_order_release);
            for (const auto& km : toRelease) {
                eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, km.first, km.second, nullptr);
            }
        }
    }

    void FinishActivePinch() noexcept {
        if (!pinchActive) return;
        if (hwnd) KillTimer(hwnd, kTimerPinchEnd);
        pinchActive = false;
        if (eventCb) {
            uint32_t visW = 960u, visH = 1280u;
            UnpackSizePair(atomicVisibleSize.load(std::memory_order_acquire), visW, visH);
            float maxX = static_cast<float>((std::max)(1u, visW) - 1u);
            float x1 = std::clamp(pinchCenterX - pinchSpan, 0.0f, maxX);
            float x2 = std::clamp(pinchCenterX + pinchSpan, 0.0f, maxX);
            lastTimingUs.store(ElapsedMicrosSince(pinchStartQpc), std::memory_order_release);
            eventCb(OM_SURFACE_EVENT_FAST_INPUT, 3, 1, 2, x1, pinchCenterY, x2, pinchCenterY, 0, 0, 0, 0, nullptr);
        }
    }

    void FinishActiveRightPress() noexcept {
        if (!rightPressActive) return;
        if (hwnd) KillTimer(hwnd, kTimerLongPress);
        rightPressActive = false;
        rightButtonPhysicallyDown = false;
        rightPressTimerElapsed = false;
        if (eventCb) {
            lastTimingUs.store(ElapsedMicrosSince(rightPressDownQpc), std::memory_order_release);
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
        PublishViewSize(viewW, viewH);
        PublishVisibleSize(visibleW, visibleH);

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
        context.As(&context1);
        context.As(&videoContext);
        context.As(&videoContext1);

        ComPtr<IDXGIDevice> dxgiDev;
        if (FAILED(device.As(&dxgiDev))) return false;
        ComPtr<IDXGIAdapter> adapter;
        if (FAILED(dxgiDev->GetAdapter(&adapter))) return false;
        ComPtr<IDXGIFactory2> factory;
        if (FAILED(adapter->GetParent(IID_PPV_ARGS(&factory)))) return false;

        BOOL tearingSupported = FALSE;
        ComPtr<IDXGIFactory5> factory5;
        if (SUCCEEDED(factory.As(&factory5)) && factory5) {
            if (FAILED(factory5->CheckFeatureSupport(
                    DXGI_FEATURE_PRESENT_ALLOW_TEARING,
                    &tearingSupported,
                    sizeof(tearingSupported)))) {
                tearingSupported = FALSE;
            }
        }
        allowTearingPresent = (tearingSupported == TRUE);
        swapChainFlags = allowTearingPresent ? DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING : 0u;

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
        scd.Flags = swapChainFlags;

        hr = factory->CreateSwapChainForHwnd(device.Get(), hwnd, &scd, nullptr, nullptr, &swapChain);
        if (FAILED(hr)) {
            scd.Scaling = DXGI_SCALING_STRETCH;
            hr = factory->CreateSwapChainForHwnd(device.Get(), hwnd, &scd, nullptr, nullptr, &swapChain);
        }
        if (FAILED(hr)) {
            scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
            hr = factory->CreateSwapChainForHwnd(device.Get(), hwnd, &scd, nullptr, nullptr, &swapChain);
        }
        if (FAILED(hr) && swapChainFlags != 0u) {
            allowTearingPresent = false;
            swapChainFlags = 0u;
            scd.Flags = 0u;
            scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
            hr = factory->CreateSwapChainForHwnd(device.Get(), hwnd, &scd, nullptr, nullptr, &swapChain);
            if (FAILED(hr)) {
                scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
                hr = factory->CreateSwapChainForHwnd(device.Get(), hwnd, &scd, nullptr, nullptr, &swapChain);
            }
        }
        if (FAILED(hr)) return false;

        factory->MakeWindowAssociation(hwnd, DXGI_MWA_NO_ALT_ENTER | DXGI_MWA_NO_WINDOW_CHANGES);

        swapChainW = viewW;
        swapChainH = viewH;
        atomicViewportDirty.store(false, std::memory_order_release);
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
        lumaStagingPending = false;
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

                        // Guarantee 0 bytes in WARP software fallback buffers whenever hardware VideoProcessor is active
                        ReleaseFallbackResourcesLocked();
                        if (isHardwareDecoder) {
                            swOutputSample.Reset();
                        }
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

    void ApplyLowLatencyDecoderOptionsLocked() {
        if (!decoder) return;
        ComPtr<IMFAttributes> attrs;
        if (SUCCEEDED(decoder->GetAttributes(&attrs)) && attrs) {
            attrs->SetUINT32(kCodecApiAvLowLatencyMode, 1u);
            attrs->SetUINT32(kCodecApiAvDecVideoFastDecodeMode, 32u);
        }
        ComPtr<ICodecAPI> codecApi;
        if (SUCCEEDED(decoder.As(&codecApi)) && codecApi) {
            VARIANT vLow{};
            vLow.vt = VT_BOOL;
            vLow.boolVal = VARIANT_TRUE;
            if (FAILED(codecApi->SetValue(&kCodecApiAvLowLatencyMode, &vLow))) {
                VARIANT vLowUi4{};
                vLowUi4.vt = VT_UI4;
                vLowUi4.ulVal = 1u;
                codecApi->SetValue(&kCodecApiAvLowLatencyMode, &vLowUi4);
            }
            VARIANT vFast{};
            vFast.vt = VT_UI4;
            vFast.ulVal = 32u;
            codecApi->SetValue(&kCodecApiAvDecVideoFastDecodeMode, &vFast);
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

        ApplyLowLatencyDecoderOptionsLocked();

        ComPtr<IMFAttributes> attrs;
        if (SUCCEEDED(decoder->GetAttributes(&attrs)) && attrs) {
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
                            ApplyLowLatencyDecoderOptionsLocked();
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

        ApplyLowLatencyDecoderOptionsLocked();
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
                    PublishVisibleSize(visibleW, visibleH);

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

                EnsurePictureSurfaceLocked();

                // Guarantee swOutputSample and fallbackBgra allocate 0 bytes whenever hardware D3D11VA + VideoProcessor is active
                swOutputSample.Reset();
                if (isHardwareDecoder && useVideoProcessor) {
                    ReleaseFallbackResourcesLocked();
                } else if (!isHardwareDecoder
                           && (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) == 0u) {
                    ComPtr<IMFMediaBuffer> buf2d;
                    if (SUCCEEDED(MFCreate2DMediaBuffer(planeW, planeH, kNv12FourCC, FALSE, &buf2d)) && buf2d) {
                        ComPtr<IMFSample> samp;
                        if (SUCCEEDED(MFCreateSample(&samp)) && samp) {
                            samp->AddBuffer(buf2d.Get());
                            swOutputSample = samp;
                        }
                    }
                }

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

    void FillPaddingLocked() {
        if (!pictureTex || !context) return;
        LONG evenRight = (displayRect.right + 1L) & ~1L;
        if (evenRight - 2L >= displayRect.left && static_cast<UINT>(evenRight) < surfaceTexW) {
            D3D11_BOX srcBox{};
            srcBox.left   = static_cast<UINT>(evenRight - 2L);
            srcBox.top    = 0u;
            srcBox.front  = 0u;
            srcBox.right  = static_cast<UINT>(evenRight);
            srcBox.bottom = surfaceTexH;
            srcBox.back   = 1u;
            UINT limitX = (std::min)(surfaceTexW, static_cast<UINT>(evenRight) + 4u);
            for (UINT x = static_cast<UINT>(evenRight); x + 2u <= limitX; x += 2u) {
                context->CopySubresourceRegion(pictureTex.Get(), 0u, x, 0u, 0u, pictureTex.Get(), 0u, &srcBox);
            }
        }

        LONG evenBottom = (displayRect.bottom + 1L) & ~1L;
        if (evenBottom - 2L >= displayRect.top && static_cast<UINT>(evenBottom) < surfaceTexH) {
            D3D11_BOX srcBox{};
            srcBox.left   = 0u;
            srcBox.top    = static_cast<UINT>(evenBottom - 2L);
            srcBox.front  = 0u;
            srcBox.right  = surfaceTexW;
            srcBox.bottom = static_cast<UINT>(evenBottom);
            srcBox.back   = 1u;
            UINT limitY = (std::min)(surfaceTexH, static_cast<UINT>(evenBottom) + 4u);
            for (UINT y = static_cast<UINT>(evenBottom); y + 2u <= limitY; y += 2u) {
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

    // Zero-stall asynchronous top-bar Luma sampler:
    // Maps the PREVIOUSLY staged sample using D3D11_MAP_FLAG_DO_NOT_WAIT (0.00 ms GPU wait;
    // returns immediately on DXGI_ERROR_WAS_STILL_DRAWING), then stages CopySubresourceRegion for the next cycle.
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
                lumaStagingPending = false;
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

            if (lumaStagingPending) {
                D3D11_MAPPED_SUBRESOURCE mapped{};
                HRESULT hrMap = context->Map(lumaStagingTex.Get(), 0u, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
                if (hrMap == DXGI_ERROR_WAS_STILL_DRAWING) {
                    return false;
                }
                lumaStagingPending = false;
                if (SUCCEEDED(hrMap) && mapped.pData) {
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
            }

            D3D11_BOX srcBox{};
            srcBox.left   = static_cast<UINT>(boxLeft);
            srcBox.top    = static_cast<UINT>(boxTop);
            srcBox.front  = 0u;
            srcBox.right  = static_cast<UINT>(boxRight);
            srcBox.bottom = static_cast<UINT>(boxBottom);
            srcBox.back   = 1u;
            context->CopySubresourceRegion(lumaStagingTex.Get(), 0u, 0u, 0u, 0u, pictureTex.Get(), 0u, &srcBox);
            lumaStagingPending = true;
            return false;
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
        ReusableInputSlot& slot = inputPool[inputPoolCursor];
        inputPoolCursor = (inputPoolCursor + 1u) % kInputPoolSize;

        if (!slot.sample || !slot.buffer || slot.capacity < totalLen
            || (slot.capacity > kInputSlotMaxRetainedBytes && totalLen <= kInputSlotMaxRetainedBytes)) {
            slot.sample.Reset();
            slot.buffer.Reset();
            slot.capacity = 0;

            uint32_t newCap = kInputSlotInitialCapBytes;
            if (totalLen > kInputSlotMaxRetainedBytes) {
                newCap = totalLen; // Oversized IDR: allocate exact size & release immediately after decode turn
            } else if (totalLen > kInputSlotInitialCapBytes) {
                newCap = (std::min)(kInputSlotMaxRetainedBytes, (totalLen + 16383u) & ~16383u);
            }

            if (FAILED(MFCreateMemoryBuffer(newCap, &slot.buffer)) || !slot.buffer) return -1;
            if (FAILED(MFCreateSample(&slot.sample)) || !slot.sample) {
                slot.buffer.Reset();
                return -1;
            }
            if (FAILED(slot.sample->AddBuffer(slot.buffer.Get()))) {
                slot.sample.Reset();
                slot.buffer.Reset();
                return -1;
            }
            slot.capacity = newCap;
        }

        struct OversizedSlotTrimGuard {
            ReusableInputSlot& s;
            ~OversizedSlotTrimGuard() {
                if (s.capacity > kInputSlotMaxRetainedBytes) {
                    s.sample.Reset();
                    s.buffer.Reset();
                    s.capacity = 0;
                }
            }
        } trimGuard{ slot };

        BYTE* dst = nullptr;
        if (FAILED(slot.buffer->Lock(&dst, nullptr, nullptr)) || !dst) return -1;
        if (prefixLen > 0 && prefix) {
            std::memcpy(dst, prefix, prefixLen);
        }
        std::memcpy(dst + prefixLen, body, bodyLen);
        slot.buffer->Unlock();
        slot.buffer->SetCurrentLength(totalLen);

        slot.sample->SetSampleTime(ptsUs * 10);
        slot.sample->SetSampleDuration(0);
        slot.sample->SetSampleFlags(0);

        HRESULT hr = decoder->ProcessInput(0, slot.sample.Get(), 0);
        if (hr == MF_E_NOTACCEPTING) {
            DrainOutputsLocked(notify);
            hr = decoder->ProcessInput(0, slot.sample.Get(), 0);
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

            // Prepend cached zero-reorder SPS/PPS onto IDR keyframes whenever not already inline in this access unit
            std::vector<uint8_t> prefix;
            if (scan.hasIdr) {
                if (!scan.hasSps && !cachedSps.empty()) {
                    prefix.insert(prefix.end(), cachedSps.begin(), cachedSps.end());
                }
                if (!scan.hasPps && !cachedPps.empty()) {
                    prefix.insert(prefix.end(), cachedPps.begin(), cachedPps.end());
                }
            }

            const uint8_t* bodyPtr = scan.rewrittenStream.empty() ? data : scan.rewrittenStream.data();
            const uint32_t bodyLen = scan.rewrittenStream.empty() ? len  : static_cast<uint32_t>(scan.rewrittenStream.size());

            rc = FeedDecoderBufferLocked(
                prefix.empty() ? nullptr : prefix.data(),
                static_cast<uint32_t>(prefix.size()),
                bodyPtr,
                bodyLen,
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
                        bodyPtr,
                        bodyLen,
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
                    DWORD fallbackPlaneBytes = static_cast<DWORD>((std::max)(1u, planeW) * (std::max)(1u, planeH) * 3u / 2u);
                    DWORD allocSz = (std::max)(outSampleSize, fallbackPlaneBytes);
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

    // Zero-shader, zero-HWND, 0.0000%-idle-CPU Win11 6-dot lower-right resize grip (3x2x1 triangle `◢`)
    // stamped via ID3D11DeviceContext1::ClearView onto the swapchain RTV before Present.
    void StampResizeGripIfApplicableLocked() {
        if (!ownsHwnd || !hwnd || !context1 || viewW < 120 || viewH < 120 || swapChainW < 120 || swapChainH < 120) {
            return;
        }
        HWND rootHwnd = GetAncestor(hwnd, GA_ROOT);
        if (!rootHwnd || rootHwnd == hwnd) {
            return;
        }
        LONG_PTR style = GetWindowLongPtrW(rootHwnd, GWL_STYLE);
        if ((style & WS_THICKFRAME) == 0 || (style & WS_MAXIMIZE) != 0) {
            return;
        }
        if (!rtv && swapChain && device) {
            ComPtr<ID3D11Texture2D> backBuf;
            if (SUCCEEDED(swapChain->GetBuffer(0, IID_PPV_ARGS(&backBuf))) && backBuf) {
                device->CreateRenderTargetView(backBuf.Get(), nullptr, &rtv);
            }
        }
        if (!rtv) {
            return;
        }

        UINT dpi = GetDpiForWindow(rootHwnd);
        float scale = (dpi > 0u) ? (static_cast<float>(dpi) / 96.0f) : 1.0f;
        LONG dotPx     = (std::max)(2L, static_cast<LONG>(std::lround(2.0f * scale)));
        LONG shadowOff = (scale >= 1.75f) ? (std::max)(1L, static_cast<LONG>(std::lround(1.0f * scale))) : 1L;
        LONG stepPx    = dotPx * 2L;
        LONG marginPx  = (std::max)(5L, static_cast<LONG>(std::lround(5.0f * scale)));

        static constexpr int kGripDots[6][2] = {
            { 0, 0 }, { 1, 0 }, { 2, 0 },
            { 0, 1 }, { 1, 1 },
            { 0, 2 }
        };

        D3D11_RECT shadowRects[6]{};
        D3D11_RECT dotRects[6]{};
        const LONG baseRight  = static_cast<LONG>(swapChainW) - marginPx;
        const LONG baseBottom = static_cast<LONG>(swapChainH) - marginPx;

        for (int i = 0; i < 6; ++i) {
            LONG right  = baseRight  - kGripDots[i][0] * stepPx;
            LONG bottom = baseBottom - kGripDots[i][1] * stepPx;
            LONG left   = right  - dotPx;
            LONG top    = bottom - dotPx;
            if (left < 0 || top < 0 || right > static_cast<LONG>(swapChainW) || bottom > static_cast<LONG>(swapChainH)) {
                return;
            }
            dotRects[i] = D3D11_RECT{ left, top, right, bottom };
            shadowRects[i] = D3D11_RECT{
                left + shadowOff,
                top + shadowOff,
                (std::min)(static_cast<LONG>(swapChainW), right + shadowOff),
                (std::min)(static_cast<LONG>(swapChainH), bottom + shadowOff)
            };
        }

        const FLOAT shadowColor[4] = { 0.14f, 0.16f, 0.19f, 1.0f };
        const FLOAT dotColor[4]    = { 0.70f, 0.73f, 0.78f, 1.0f };
        context1->ClearView(rtv.Get(), shadowColor, shadowRects, 6u);
        context1->ClearView(rtv.Get(), dotColor, dotRects, 6u);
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
                    StampResizeGripIfApplicableLocked();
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
        StampResizeGripIfApplicableLocked();
        return true;
    }

    void PresentLoop() {
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);

        while (true) {
            DWORD waitRc = WaitForSingleObject(presentRequestedEvent, INFINITE);
            if (waitRc != WAIT_OBJECT_0 || disposed.load(std::memory_order_acquire)) {
                break;
            }

            ComPtr<IDXGISwapChain1> scToPresent;
            UINT presentFlags = 0u;
            {
                std::lock_guard<std::recursive_mutex> lk(mtx);
                if (disposed.load(std::memory_order_acquire)) {
                    break;
                }
                if (holdPresentation.load(std::memory_order_acquire)) {
                    continue;
                }
                if (!swapChain || !context) {
                    continue;
                }

                uint32_t targetW = 640u, targetH = 960u;
                UnpackSizePair(atomicViewSize.load(std::memory_order_acquire), targetW, targetH);
                viewW = static_cast<int>(targetW);
                viewH = static_cast<int>(targetH);

                bool vpDirty = atomicViewportDirty.exchange(false, std::memory_order_acq_rel);
                bool picDirty = frameDirty.exchange(false, std::memory_order_acq_rel);
                if (!vpDirty && !picDirty && viewW == swapChainW && viewH == swapChainH) {
                    continue;
                }

                if (vpDirty || viewW != swapChainW || viewH != swapChainH) {
                    context->OMSetRenderTargets(0, nullptr, nullptr);
                    rtv.Reset();
                    backBufferOutputView.Reset();
                    if (SUCCEEDED(swapChain->ResizeBuffers(
                            2,
                            static_cast<UINT>(viewW),
                            static_cast<UINT>(viewH),
                            DXGI_FORMAT_B8G8R8A8_UNORM,
                            swapChainFlags))) {
                        swapChainW = viewW;
                        swapChainH = viewH;
                    }
                    RebuildSwapChainViewsLocked();
                }

                if (PrepareBackBufferForPresentLocked()) {
                    scToPresent = swapChain;
                    presentFlags = allowTearingPresent ? DXGI_PRESENT_ALLOW_TEARING : 0u;
                }
            }

            if (scToPresent && !disposed.load(std::memory_order_acquire)) {
                HRESULT hrPres = scToPresent->Present(0u, presentFlags);
                if (FAILED(hrPres) && presentFlags != 0u) {
                    scToPresent->Present(0u, 0u);
                }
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
            stageTex.Reset();
            capView.Reset();
            rtTex.Reset();
            TrimDxgiDeviceLocked();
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
                PublishVisibleSize(visibleW, visibleH);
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
                        PublishVisibleSize(visibleW, visibleH);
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

    // 100% Lock-Free viewport resize (never blocks WM_SIZE or OnWindowPositionChanged on decode/GPU mutex!)
    void ResizeViewport(int w, int h) noexcept {
        uint32_t nw = static_cast<uint32_t>((std::max)(64, w));
        uint32_t nh = static_cast<uint32_t>((std::max)(64, h));
        uint64_t nextPacked = PackSizePair(nw, nh);
        uint64_t prevPacked = atomicViewSize.exchange(nextPacked, std::memory_order_acq_rel);
        if (prevPacked == nextPacked && !atomicViewportDirty.load(std::memory_order_relaxed)) {
            return;
        }
        atomicViewportDirty.store(true, std::memory_order_release);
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

        case WM_NCHITTEST: {
            HWND rootHwnd = GetAncestor(hwnd, GA_ROOT);
            if (rootHwnd && rootHwnd != hwnd) {
                LONG_PTR style = GetWindowLongPtrW(rootHwnd, GWL_STYLE);
                if ((style & WS_THICKFRAME) != 0 && (style & WS_MAXIMIZE) == 0) {
                    RECT winRc{};
                    if (GetWindowRect(rootHwnd, &winRc)) {
                        UINT dpi = GetDpiForWindow(rootHwnd);
                        float scale = (dpi > 0u) ? (static_cast<float>(dpi) / 96.0f) : 1.0f;
                        LONG cornerPx   = (std::max)(16L, static_cast<LONG>(std::lround(18.0f * scale)));
                        LONG blCornerPx = (std::max)(12L, static_cast<LONG>(std::lround(14.0f * scale)));
                        LONG edgePx     = (std::max)(6L,  static_cast<LONG>(std::lround(7.0f * scale)));
                        POINT pt{ GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam) };
                        if (pt.x >= winRc.left && pt.x <= winRc.right && pt.y >= winRc.top && pt.y <= winRc.bottom) {
                            const bool inBottomRight = (pt.x >= winRc.right - cornerPx) && (pt.y >= winRc.bottom - cornerPx);
                            const bool inBottomLeft  = (pt.x <  winRc.left + blCornerPx) && (pt.y >= winRc.bottom - blCornerPx);
                            const bool inEdge        = (pt.x <  winRc.left + edgePx)
                                                    || (pt.x >= winRc.right - edgePx)
                                                    || (pt.y >= winRc.bottom - edgePx);
                            if (inBottomRight || inBottomLeft || inEdge) {
                                return HTTRANSPARENT;
                            }
                        }
                    }
                }
            }
            break;
        }

        case WM_MOUSEACTIVATE:
            return MA_ACTIVATE;

        case WM_SETCURSOR:
            if (LOWORD(lParam) == HTCLIENT) {
                SetCursor(LoadCursorW(nullptr, IDC_ARROW));
                return TRUE;
            }
            break;

        case WM_SIZE:
            if (surf) {
                int w = LOWORD(lParam);
                int h = HIWORD(lParam);
                if (w > 16 && h > 16) surf->ResizeViewport(w, h);
            }
            return 0;

        case WM_ERASEBKGND:
            return 1;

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

        case kMsgSyncImeCaret:
            if (surf) {
                surf->SyncImeWindowToAndroidCaret();
            }
            return 0;

        case WM_SETFOCUS:
            if (surf) {
                surf->ApplyImmAssociation(/*syncCaretIfEnabled=*/true);
            } else {
                ImmAssociateContextEx(hwnd, nullptr, IACE_DEFAULT);
            }
            break;

        case WM_KILLFOCUS:
            if (surf) {
                bool wasComp = surf->imeComposing;
                surf->imeComposing = false;
                surf->suppressNextEscapeKeyUp = false;
                surf->suppressNextCharFromRawKey = false;
                surf->lastSuppressedRawScanCode = 0;
                surf->pendingHighSurrogate = 0;
                if (wasComp && surf->eventCb) {
                    surf->eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, L"");
                }
                surf->ReleaseAllKeys();
                surf->CancelAllTouchSlots();
                surf->CancelActiveEdgeGesture();
                surf->FinishActivePinch();
                surf->FinishActiveRightPress();
                surf->EmitHoverExitIfActive();
            }
            break;

        case WM_CAPTURECHANGED:
            if (surf && !surf->releasingCaptureSelf && reinterpret_cast<HWND>(lParam) != hwnd) {
                if (surf->pointerDown) {
                    surf->pointerDown = false;
                    surf->pointerDragging = false;
                    if (surf->eventCb) {
                        surf->lastTimingUs.store(ElapsedMicrosSince(surf->pointerDownQpc), std::memory_order_release);
                        surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 3, 1, 0, 0, 0, 0, 0, 0, 0, 0, nullptr);
                    }
                }
                surf->CancelActiveEdgeGesture();
                surf->FinishActiveRightPress();
            }
            return 0;

        case WM_MOUSELEAVE:
            if (surf) {
                surf->trackingMouseLeave = false;
                surf->EmitHoverExitIfActive();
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
                            surf->lastTimingUs.store(elapsed, std::memory_order_release);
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
                // Emit touch-down IMMEDIATELY before Win32 focus/IME work for minimum click-to-USB latency!
                surf->lastTimingUs.store(0u, std::memory_order_release);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 0, slot->slotIndex + 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);

                if (GetFocus() != hwnd) SetFocus(hwnd);
                surf->ApplyImmAssociation();
                if (slot->slotIndex == 0) {
                    surf->atomicCaretX.store(ax, std::memory_order_relaxed);
                    surf->atomicCaretY.store(ay, std::memory_order_relaxed);
                    if (surf->imeComposing) {
                        surf->SyncImeWindowToAndroidCaret();
                    }
                }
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
                    surf->lastTimingUs.store(elapsed, std::memory_order_release);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 3, slotCount, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                    return 0;
                }
                if ((pi.pointerFlags & POINTER_FLAG_INCONTACT) != 0) {
                    float ax = slot->lastAx, ay = slot->lastAy;
                    surf->MapClientPointToAndroid(clientPt.x, clientPt.y, ax, ay, /*clampToRect=*/true);
                    if (std::abs(ax - slot->lastAx) < 0.15f && std::abs(ay - slot->lastAy) < 0.15f) {
                        return 0;
                    }
                    slot->lastAx = ax;
                    slot->lastAy = ay;
                    surf->lastTimingUs.store(ElapsedMicrosSince(slot->downQpc), std::memory_order_release);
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
                surf->lastTimingUs.store(elapsed, std::memory_order_release);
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
                surf->lastTimingUs.store(elapsed, std::memory_order_release);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 3, slotCount, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                return 0;
            }
            break;
        }

        case WM_LBUTTONDOWN:
        case WM_LBUTTONDBLCLK:
            if (surf && surf->eventCb) {
                int cx = GET_X_LPARAM(lParam);
                int cy = GET_Y_LPARAM(lParam);
                float ax = 0.0f, ay = 0.0f;
                if (!surf->MapClientPointToAndroid(cx, cy, ax, ay, /*clampToRect=*/false)) {
                    float edgeAx = 0.0f, edgeAy = 0.0f;
                    int subtype = surf->HitTestOuterBezelEdgeGesture(cx, cy, edgeAx, edgeAy);
                    if (subtype != 0) {
                        surf->FinishActiveRightPress();
                        surf->CancelActiveEdgeGesture();
                        surf->hoverActive = false;
                        if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0) {
                            SetCapture(hwnd);
                        }
                        LARGE_INTEGER qpc{};
                        QueryPerformanceCounter(&qpc);
                        surf->edgeGestureActive = true;
                        surf->edgeGestureSubtype = subtype;
                        surf->edgeGestureLastAx = edgeAx;
                        surf->edgeGestureLastAy = edgeAy;
                        surf->edgeGestureDownQpc = qpc.QuadPart;
                        surf->lastTimingUs.store(0u, std::memory_order_release);
                        surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 4, 0, subtype, edgeAx, edgeAy, 0, 0, 0, 0, 0, 0, nullptr);
                        if (GetFocus() != hwnd) SetFocus(hwnd);
                        surf->ApplyImmAssociation();
                    }
                    return 0;
                }
                surf->FinishActiveRightPress();
                surf->CancelActiveEdgeGesture();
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
                surf->lastDragAx = ax;
                surf->lastDragAy = ay;
                LARGE_INTEGER qpc{};
                QueryPerformanceCounter(&qpc);
                surf->pointerDownQpc = qpc.QuadPart;
                surf->lastDragMoveQpc = qpc.QuadPart;

                // Dispatch touch-down IMMEDIATELY before Win32 focus/IME work for zero-latency tap response!
                surf->lastTimingUs.store(0u, std::memory_order_release);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 0, 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);

                if (GetFocus() != hwnd) {
                    SetFocus(hwnd);
                }
                surf->ApplyImmAssociation();
                surf->atomicCaretX.store(ax, std::memory_order_relaxed);
                surf->atomicCaretY.store(ay, std::memory_order_relaxed);
                if (surf->imeComposing) {
                    surf->SyncImeWindowToAndroidCaret();
                }
            } else {
                if (GetFocus() != hwnd) SetFocus(hwnd);
                if (surf) surf->ApplyImmAssociation();
            }
            return 0;

        case WM_MOUSEMOVE:
            if (surf && surf->eventCb) {
                int cx = GET_X_LPARAM(lParam);
                int cy = GET_Y_LPARAM(lParam);
                if (surf->edgeGestureActive) {
                    float ax = surf->edgeGestureLastAx, ay = surf->edgeGestureLastAy;
                    surf->MapClientPointToAndroid(cx, cy, ax, ay, /*clampToRect=*/true);
                    if (std::abs(ax - surf->edgeGestureLastAx) >= 0.15f || std::abs(ay - surf->edgeGestureLastAy) >= 0.15f) {
                        surf->edgeGestureLastAx = ax;
                        surf->edgeGestureLastAy = ay;
                        surf->lastTimingUs.store(ElapsedMicrosSince(surf->edgeGestureDownQpc), std::memory_order_release);
                        surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 4, 2, surf->edgeGestureSubtype, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                    }
                    return 0;
                }
                if (surf->pointerDown) {
                    float ax = 0.0f, ay = 0.0f;
                    surf->MapClientPointToAndroid(cx, cy, ax, ay, /*clampToRect=*/true);
                    if (!surf->pointerDragging) {
                        int dx = cx - surf->pointerDownClientX;
                        int dy = cy - surf->pointerDownClientY;
                        // Tight 2px micro-jitter deadzone so taps stay razor-crisp while drags/scrolls start instantaneously
                        if (dx * dx + dy * dy <= 4) {
                            return 0;
                        }
                        surf->pointerDragging = true;
                        uint32_t elapsed = ElapsedMicrosSince(surf->pointerDownQpc);
                        if (std::abs(ax - surf->pointerDownAx) > 2.0f || std::abs(ay - surf->pointerDownAy) > 2.0f) {
                            float midX = 0.5f * (surf->pointerDownAx + ax);
                            float midY = 0.5f * (surf->pointerDownAy + ay);
                            surf->lastTimingUs.store((std::max)(1u, elapsed / 2u), std::memory_order_release);
                            surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 2, 1, midX, midY, 0, 0, 0, 0, 0, 0, nullptr);
                        }
                    } else if (std::abs(ax - surf->lastDragAx) < 0.15f
                               && std::abs(ay - surf->lastDragAy) < 0.15f
                               && ElapsedMicrosSince(surf->lastDragMoveQpc) < 25000u) {
                        return 0;
                    }
                    LARGE_INTEGER moveQpc{};
                    QueryPerformanceCounter(&moveQpc);
                    surf->lastDragMoveQpc = moveQpc.QuadPart;
                    surf->lastDragAx = ax;
                    surf->lastDragAy = ay;
                    surf->lastTimingUs.store(ElapsedMicrosSince(surf->pointerDownQpc), std::memory_order_release);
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
                        int iax = static_cast<int>(std::lround(ax));
                        int iay = static_cast<int>(std::lround(ay));
                        ULONGLONG nowTick = GetTickCount64();
                        if (!surf->hoverActive) {
                            surf->hoverActive = true;
                            LARGE_INTEGER qpc{};
                            QueryPerformanceCounter(&qpc);
                            surf->hoverStartQpc = qpc.QuadPart;
                        } else if ((iax == surf->lastHoverAx && iay == surf->lastHoverAy)
                                   || (nowTick - surf->lastHoverTickMs < 12ULL)) {
                            return 0;
                        }
                        surf->lastHoverAx = iax;
                        surf->lastHoverAy = iay;
                        surf->lastHoverTickMs = nowTick;
                        surf->lastTimingUs.store(ElapsedMicrosSince(surf->hoverStartQpc), std::memory_order_release);
                        // Emit Mouse Hover (kind = 5, action = 2 -> ACTION_HOVER_MOVE / SOURCE_MOUSE)
                        surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 5, 2, 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                    } else {
                        surf->EmitHoverExitIfActive();
                    }
                }
            }
            return 0;

        case WM_LBUTTONUP:
            if (surf && surf->edgeGestureActive) {
                int subtype = surf->edgeGestureSubtype;
                float ax = surf->edgeGestureLastAx, ay = surf->edgeGestureLastAy;
                LONGLONG downQpc = surf->edgeGestureDownQpc;
                surf->edgeGestureActive = false;
                surf->edgeGestureSubtype = 0;
                if (GetCapture() == hwnd) {
                    surf->releasingCaptureSelf = true;
                    ReleaseCapture();
                    surf->releasingCaptureSelf = false;
                }
                if (surf->eventCb) {
                    surf->MapClientPointToAndroid(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam), ax, ay, /*clampToRect=*/true);
                    surf->lastTimingUs.store(ElapsedMicrosSince(downQpc), std::memory_order_release);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 4, 1, subtype, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                }
                return 0;
            }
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
                    surf->lastTimingUs.store(ElapsedMicrosSince(downQpc), std::memory_order_release);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 1, 1, ax, ay, 0, 0, 0, 0, 0, 0, nullptr);
                }
            }
            return 0;

        case WM_RBUTTONDOWN:
        case WM_RBUTTONDBLCLK:
            if (GetFocus() != hwnd) SetFocus(hwnd);
            if (surf && surf->eventCb) {
                if (surf->rightClickMode.load(std::memory_order_relaxed) == 1) {
                    // Custom mode 1: Android BACK (keycode 4)
                    surf->lastTimingUs.store(0u, std::memory_order_release);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, 4, 0, nullptr);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, 4, 0, nullptr);
                } else if (!surf->pointerDown && !surf->edgeGestureActive) {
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
                    surf->lastTimingUs.store(0u, std::memory_order_release);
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
                        surf->lastTimingUs.store(ElapsedMicrosSince(surf->rightPressDownQpc), std::memory_order_release);
                        surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 0, 1, 1,
                                      surf->rightPressAx, surf->rightPressAy, 0, 0, 0, 0, 0, 0, nullptr);
                    }
                }
                // Otherwise kTimerLongPress remains active until 600ms elapses, then emits Touch Up!
            }
            return 0;

        case WM_MBUTTONDOWN:
            if (GetFocus() != hwnd) SetFocus(hwnd);
            if (surf && surf->eventCb) {
                surf->lastTimingUs.store(0u, std::memory_order_release);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, nullptr);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, 3, 0, nullptr);
            }
            return 0;

        case WM_XBUTTONDOWN:
            if (GetFocus() != hwnd) SetFocus(hwnd);
            if (surf && surf->eventCb) {
                int kc = (GET_XBUTTON_WPARAM(wParam) == XBUTTON1) ? 4 : 187;
                surf->lastTimingUs.store(0u, std::memory_order_release);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, kc, 0, nullptr);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, kc, 0, nullptr);
            }
            return TRUE;

        case WM_MOUSEWHEEL:
        case WM_MOUSEHWHEEL:
            if (surf && surf->eventCb) {
                short delta = GET_WHEEL_DELTA_WPARAM(wParam);
                if (delta == 0) return 0;

                POINT pt{ GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam) };
                ScreenToClient(hwnd, &pt);
                float ax = 0.0f, ay = 0.0f;
                bool inside = surf->MapClientPointToAndroid(pt.x, pt.y, ax, ay, /*clampToRect=*/surf->pinchActive);
                if (!inside) return 0;

                float wheelUnits = static_cast<float>(delta) / static_cast<float>(WHEEL_DELTA);

                if (msg == WM_MOUSEWHEEL && (GET_KEYSTATE_WPARAM(wParam) & MK_CONTROL) != 0) {
                    // Lock-free resolution-proportional 2-finger pinch (Precision Touchpad pinch & Ctrl+Wheel)
                    uint32_t vw = 960u, vh = 1280u;
                    OmStreamSurface::UnpackSizePair(surf->atomicVisibleSize.load(std::memory_order_acquire), vw, vh);
                    float minDim = static_cast<float>((std::min)(vw, vh));
                    float maxX = static_cast<float>(vw - 1u);
                    float minSpan  = (std::max)(18.0f, minDim * 0.035f);
                    float baseSpan = (std::max)(48.0f, minDim * 0.22f);
                    float maxSpan  = (std::max)(baseSpan * 2.2f, minDim * 0.48f);

                    if (!surf->pinchActive) {
                        surf->pinchActive = true;
                        surf->pinchCenterX = ax;
                        surf->pinchCenterY = ay;
                        surf->pinchSpan = baseSpan;
                        LARGE_INTEGER qpc{};
                        QueryPerformanceCounter(&qpc);
                        surf->pinchStartQpc = qpc.QuadPart;
                        float bx1 = std::clamp(surf->pinchCenterX - surf->pinchSpan, 0.0f, maxX);
                        float bx2 = std::clamp(surf->pinchCenterX + surf->pinchSpan, 0.0f, maxX);
                        surf->lastTimingUs.store(0u, std::memory_order_release);
                        surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 3, 0, 2, bx1, surf->pinchCenterY, bx2, surf->pinchCenterY, 0, 0, 0, 0, nullptr);
                    }

                    float step = wheelUnits * (std::max)(24.0f, minDim * 0.045f);
                    surf->pinchSpan = std::clamp(surf->pinchSpan + step, minSpan, maxSpan);
                    float mx1 = std::clamp(surf->pinchCenterX - surf->pinchSpan, 0.0f, maxX);
                    float mx2 = std::clamp(surf->pinchCenterX + surf->pinchSpan, 0.0f, maxX);
                    surf->lastTimingUs.store(ElapsedMicrosSince(surf->pinchStartQpc), std::memory_order_release);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 3, 2, 2, mx1, surf->pinchCenterY, mx2, surf->pinchCenterY, 0, 0, 0, 0, nullptr);
                    SetTimer(hwnd, kTimerPinchEnd, 180u, nullptr);
                } else if (msg == WM_MOUSEWHEEL) {
                    surf->lastTimingUs.store(0u, std::memory_order_release);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 1, 2, 1, ax, ay, 0, 0, 0.0f, wheelUnits, 0, 0, nullptr);
                } else {
                    surf->lastTimingUs.store(0u, std::memory_order_release);
                    surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 1, 2, 1, ax, ay, 0, 0, -wheelUnits, 0.0f, 0, 0, nullptr);
                }
            }
            return 0;

        case WM_IME_STARTCOMPOSITION:
            if (surf) {
                if (surf->pcImeEnabled.load(std::memory_order_acquire) == 0) {
                    surf->imeComposing = false;
                    return 0;
                }
                surf->imeComposing = true;
                surf->lastImeActivityTickMs = GetTickCount64();
                surf->SyncImeWindowToAndroidCaret();
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);

        case WM_IME_COMPOSITION:
            if (surf) {
                if (surf->pcImeEnabled.load(std::memory_order_acquire) == 0) {
                    surf->imeComposing = false;
                    return 0;
                }
                surf->lastImeActivityTickMs = GetTickCount64();
                surf->SyncImeWindowToAndroidCaret();
                if (lParam == 0) {
                    surf->imeComposing = false;
                    if (surf->eventCb) {
                        surf->eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, L"");
                    }
                    return DefWindowProcW(hwnd, msg, wParam, lParam);
                }
                if (surf->eventCb) {
                    HIMC himc = ImmGetContext(hwnd);
                    if (himc) {
                        if ((lParam & GCS_RESULTSTR) != 0) {
                            std::wstring res = ReadImmCompositionWString(himc, GCS_RESULTSTR);
                            std::wstring comp = ((lParam & GCS_COMPSTR) != 0)
                                ? ReadImmCompositionWString(himc, GCS_COMPSTR)
                                : L"";
                            ImmReleaseContext(hwnd, himc);
                            surf->imeComposing = !comp.empty();
                            surf->lastImeGcsResultTickMs = GetTickCount64();
                            surf->lastImeActivityTickMs = surf->lastImeGcsResultTickMs;
                            if (!res.empty()) {
                                surf->eventCb(OM_SURFACE_EVENT_IME_COMMIT, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, res.c_str());
                            }
                            surf->eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, comp.c_str());
                            return 0; // Suppress duplicate WM_IME_CHAR / WM_CHAR synthesis
                        } else if ((lParam & GCS_COMPSTR) != 0) {
                            std::wstring comp = ReadImmCompositionWString(himc, GCS_COMPSTR);
                            ImmReleaseContext(hwnd, himc);
                            surf->imeComposing = !comp.empty();
                            surf->lastImeActivityTickMs = GetTickCount64();
                            surf->eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, comp.c_str());
                            return DefWindowProcW(hwnd, msg, wParam, lParam);
                        } else {
                            ImmReleaseContext(hwnd, himc);
                        }
                    }
                }
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);

        case WM_IME_CHAR: {
            if (surf && surf->eventCb) {
                if (surf->pcImeEnabled.load(std::memory_order_acquire) == 0) {
                    surf->pendingHighSurrogate = 0;
                    return 0;
                }
                surf->lastImeActivityTickMs = GetTickCount64();
                if (surf->lastImeGcsResultTickMs != 0
                    && surf->lastImeActivityTickMs >= surf->lastImeGcsResultTickMs
                    && (surf->lastImeActivityTickMs - surf->lastImeGcsResultTickMs) < 20ULL) {
                    return 0;
                }
                wchar_t ch = static_cast<wchar_t>(wParam);
                if (IS_HIGH_SURROGATE(ch)) {
                    surf->pendingHighSurrogate = ch;
                    return 0;
                }
                if (IS_LOW_SURROGATE(ch)) {
                    if (surf->pendingHighSurrogate != 0) {
                        wchar_t pair[3] = { surf->pendingHighSurrogate, ch, 0 };
                        surf->pendingHighSurrogate = 0;
                        surf->eventCb(OM_SURFACE_EVENT_IME_COMMIT, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, pair);
                    }
                    return 0;
                }
                surf->pendingHighSurrogate = 0;
                if (ch >= 0x20 && ch != 0x7F) {
                    wchar_t single[2] = { ch, 0 };
                    surf->eventCb(OM_SURFACE_EVENT_IME_COMMIT, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, single);
                }
                return 0;
            }
            break;
        }

        case WM_IME_ENDCOMPOSITION:
            if (surf) {
                if (surf->pcImeEnabled.load(std::memory_order_acquire) == 0) {
                    surf->imeComposing = false;
                    return DefWindowProcW(hwnd, msg, wParam, lParam);
                }
                surf->imeComposing = false;
                surf->lastImeActivityTickMs = GetTickCount64();
                if (surf->eventCb) {
                    surf->eventCb(OM_SURFACE_EVENT_IME_COMPOSING, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, L"");
                }
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);

        case WM_KEYDOWN:
        case WM_SYSKEYDOWN: {
            if (!surf || !surf->eventCb) break;
            bool pcIme = (surf->pcImeEnabled.load(std::memory_order_acquire) != 0);
            if ((pcIme ? 1 : 0) != surf->lastAppliedImmMode) {
                surf->ApplyImmAssociation();
            }
            if (!IsModifierOnlyVk(wParam)) {
                surf->suppressNextCharFromRawKey = false;
                surf->lastSuppressedRawScanCode = 0;
            }
            bool ctrl  = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool alt   = (GetKeyState(VK_MENU) & 0x8000) != 0;
            bool shift = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
            if (pcIme && wParam == VK_ESCAPE && !ctrl && !alt && !shift) {
                ULONGLONG nowTick = GetTickCount64();
                if (surf->imeComposing
                    || (surf->lastImeActivityTickMs != 0
                        && nowTick >= surf->lastImeActivityTickMs
                        && (nowTick - surf->lastImeActivityTickMs) < 500ULL)) {
                    surf->suppressNextEscapeKeyUp = true;
                    return 0;
                }
                surf->suppressNextEscapeKeyUp = false;
            }
            // CRITICAL: Never intercept keys while CJK IME composition is active!
            if (pcIme && (surf->imeComposing || wParam == VK_PROCESSKEY)) {
                UINT vsc = (static_cast<UINT>(lParam) >> 16) & 0xFFu;
                if (vsc != 0u && MapVirtualKeyW(vsc, MAPVK_VSC_TO_VK) == VK_ESCAPE) {
                    surf->suppressNextEscapeKeyUp = true;
                }
                break;
            }
            WPARAM effectiveVk = wParam;
            if (!pcIme && effectiveVk == VK_PROCESSKEY) {
                UINT vsc = (static_cast<UINT>(lParam) >> 16) & 0xFFu;
                if (vsc != 0u) {
                    UINT mappedVk = MapVirtualKeyW(vsc, MAPVK_VSC_TO_VK_EX);
                    if (mappedVk != 0u) {
                        effectiveVk = static_cast<WPARAM>(mappedVk);
                    }
                }
            }
            if (ctrl && !alt && !shift && effectiveVk == 'V') {
                surf->suppressNextCharFromRawKey = true;
                surf->lastSuppressedRawScanCode = (static_cast<uint32_t>(lParam) >> 16) & 0x1FFu;
                surf->eventCb(OM_SURFACE_EVENT_PASTE_REQUEST, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, nullptr);
                return 0;
            }
            if (ctrl && shift && !alt && (effectiveVk == 'H' || effectiveVk == 'R')) {
                surf->suppressNextCharFromRawKey = true;
                surf->lastSuppressedRawScanCode = (static_cast<uint32_t>(lParam) >> 16) & 0x1FFu;
                int32_t navKc = (effectiveVk == 'H') ? 3 : 187;
                uint32_t physKey = ExtractPhysicalKeyId(effectiveVk, lParam);
                surf->pressedKeys[physKey] = { navKc, 0 };
                surf->lastTimingUs.store(0u, std::memory_order_release);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 0, 0, 0, 0, 0, 0, 0, 0, navKc, 0, nullptr);
                return 0;
            }
            bool mapPrintableRaw = (ctrl && !alt) || alt || !pcIme;
            int32_t ak = (effectiveVk == VK_ESCAPE && (ctrl || alt || shift))
                ? 111
                : MapWin32VkToAndroidKeycode(effectiveVk, mapPrintableRaw);
            if (ak > 0) {
                if (ShouldSuppressTranslatedCharVk(effectiveVk)) {
                    surf->suppressNextCharFromRawKey = true;
                    surf->lastSuppressedRawScanCode = (static_cast<uint32_t>(lParam) >> 16) & 0x1FFu;
                }
                uint32_t physKey = ExtractPhysicalKeyId(effectiveVk, lParam);
                int32_t meta = (effectiveVk == VK_ESCAPE && !ctrl && !alt && !shift) ? 0 : CurrentAndroidMetaState();
                surf->pressedKeys[physKey] = { ak, meta };
                surf->lastTimingUs.store(0u, std::memory_order_release);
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
                surf->lastTimingUs.store(0u, std::memory_order_release);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, ak, meta, nullptr);
                return 0;
            }
            bool pcIme = (surf->pcImeEnabled.load(std::memory_order_acquire) != 0);
            bool ctrl  = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool alt   = (GetKeyState(VK_MENU) & 0x8000) != 0;
            bool shift = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
            if (pcIme && wParam == VK_ESCAPE && !ctrl && !alt && !shift) {
                ULONGLONG nowTick = GetTickCount64();
                if (surf->suppressNextEscapeKeyUp
                    || surf->imeComposing
                    || (surf->lastImeActivityTickMs != 0
                        && nowTick >= surf->lastImeActivityTickMs
                        && (nowTick - surf->lastImeActivityTickMs) < 500ULL)) {
                    surf->suppressNextEscapeKeyUp = false;
                    return 0;
                }
            }
            if (pcIme && (surf->imeComposing || wParam == VK_PROCESSKEY)) {
                break;
            }
            if (ctrl && !alt && !shift && wParam == 'V') return 0;
            bool mapPrintableRaw = (ctrl && !alt) || alt || !pcIme;
            int32_t ak = (wParam == VK_ESCAPE && (ctrl || alt || shift))
                ? 111
                : MapWin32VkToAndroidKeycode(wParam, mapPrintableRaw);
            if (ak > 0) {
                int32_t meta = (wParam == VK_ESCAPE && !ctrl && !alt && !shift) ? 0 : CurrentAndroidMetaState();
                surf->lastTimingUs.store(0u, std::memory_order_release);
                surf->eventCb(OM_SURFACE_EVENT_FAST_INPUT, 2, 1, 0, 0, 0, 0, 0, 0, 0, ak, meta, nullptr);
                return 0;
            }
            break;
        }

        case WM_CHAR: {
            if (!surf || !surf->eventCb) break;
            if (surf->imeComposing) break;
            uint32_t charScanExt = (static_cast<uint32_t>(lParam) >> 16) & 0x1FFu;
            if (surf->suppressNextCharFromRawKey) {
                surf->suppressNextCharFromRawKey = false;
                if (charScanExt == 0u || charScanExt == surf->lastSuppressedRawScanCode) {
                    surf->lastSuppressedRawScanCode = 0;
                }
                return 0;
            }
            if (charScanExt != 0u && charScanExt == surf->lastSuppressedRawScanCode) {
                surf->lastSuppressedRawScanCode = 0;
                return 0;
            }
            bool ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool alt  = (GetKeyState(VK_MENU) & 0x8000) != 0;
            if (ctrl && !alt) return 0; // Ctrl+key already handled in WM_KEYDOWN

            wchar_t ch = static_cast<wchar_t>(wParam);
            if (ch < 0x20 || ch == 0x7F) {
                return 0;
            }
            if (surf->pcImeEnabled.load(std::memory_order_acquire) == 0) {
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
            wchar_t single[2] = { ch, 0 };
            surf->eventCb(OM_SURFACE_EVENT_IME_COMMIT, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, single);
            return 0;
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
    s->lastAppliedImmMode = 1;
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
    s->atomicCaretX.store(android_x, std::memory_order_relaxed);
    s->atomicCaretY.store(android_y, std::memory_order_relaxed);
    s->atomicCaretH.store(android_h, std::memory_order_relaxed);
    if (s->hwnd) {
        DWORD wndTid = GetWindowThreadProcessId(s->hwnd, nullptr);
        if (wndTid == GetCurrentThreadId()) {
            s->SyncImeWindowToAndroidCaret();
        } else {
            PostMessageW(s->hwnd, kMsgSyncImeCaret, 0, 0);
        }
    }
}

OM_API int om_surface_capture_bgra(void* handle, uint8_t* out_bgra, uint32_t capacity, int32_t* out_w, int32_t* out_h) {
    if (!handle || !out_w || !out_h) return -1;
    auto* s = static_cast<OmStreamSurface*>(handle);
    std::lock_guard<std::recursive_mutex> lk(s->mtx);
    return s->CaptureBgraLocked(out_bgra, capacity, out_w, out_h);
}

OM_API uint32_t om_surface_get_last_timing_us(void* handle) {
    return handle ? static_cast<OmStreamSurface*>(handle)->lastTimingUs.load(std::memory_order_acquire) : 0u;
}

OM_API void om_surface_set_right_click_mode(void* handle, int mode) {
    if (!handle) return;
    static_cast<OmStreamSurface*>(handle)->rightClickMode.store(mode == 1 ? 1 : 0, std::memory_order_release);
}

OM_API void om_surface_get_video_rect(void* handle, float* out_x, float* out_y, float* out_w, float* out_h) {
    float vx = 0.0f, vy = 0.0f, vw = 0.0f, vh = 0.0f;
    if (handle) {
        static_cast<OmStreamSurface*>(handle)->ComputeAspectViewport(vx, vy, vw, vh);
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
    s->pcImeEnabled.store(pc_ime_enabled != 0 ? 1 : 0, std::memory_order_release);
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
    s->ShutdownAndTrimGpuResources();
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
