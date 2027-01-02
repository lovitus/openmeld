using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;
using OpenMeld.Desktop.Windows;
using Xunit;

namespace OpenMeld.Tests;

public class CoreTests
{
    [Fact]
    public void Utf8Z_AlwaysAppendsNullTerminator()
    {
        byte[] encoded = NativeMethods.Utf8Z("OpenMeld中文测试");
        Assert.Equal(0, encoded[^1]);
        string roundtrip = Encoding.UTF8.GetString(encoded, 0, encoded.Length - 1);
        Assert.Equal("OpenMeld中文测试", roundtrip);
    }

    [Fact]
    public void BluetoothPhoneCallRecorder_WritesValidWavRiffHeader()
    {
        using var svc = new BluetoothPhoneCallService();
        svc.StartCallRecording("13800138000", 48000, 2);
        byte[] sampleSilence = new byte[3840];
        svc.AppendCallAudioPcm16(sampleSilence);
        string? wavPath = svc.StopCallRecording();

        Assert.NotNull(wavPath);
        Assert.True(File.Exists(wavPath));
        byte[] bytes = File.ReadAllBytes(wavPath!);
        Assert.Equal(44 + 3840, bytes.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(bytes, 8, 4));
        File.Delete(wavPath!);
    }

    [Fact]
    public void MirrorViewport_ForWindow_MatchesAdaptiveFormulaAndCapsDimensionsWithoutMutatingDpi()
    {
        // Default 323.08 x 700 DIP @ 125% DPI scale -> 403.85 x 875 physical px
        var vp1 = MirrorViewport.ForWindow(403.85, 875.0, rasterizationScale: 1.25, zoom: 1.0);
        Assert.Equal(404, vp1.Width);
        Assert.Equal(874, vp1.Height); // 875 & -2 == 874 (even macroblock-friendly)
        Assert.Equal(160, vp1.DensityDpi); // 160 * 1.25 * 0.8 * 1.0 = 160

        // Oversized window 2400 x 1500 @ 150% scale -> downscales pixels to sessionMaxSize while keeping DensityDpi = baseDpi (192) invariant!
        var vp2 = MirrorViewport.ForWindow(2400.0, 1500.0, rasterizationScale: 1.5, zoom: 1.0, sessionMaxSize: 1600);
        Assert.Equal(1600, vp2.Width);
        Assert.Equal(1000, vp2.Height);
        Assert.Equal(192, vp2.DensityDpi);

        // Fallback when sessionMaxSize <= 0 defaults to 2400 and keeps DensityDpi = baseDpi
        var vpFallback = MirrorViewport.ForWindow(3000.0, 1500.0, rasterizationScale: 1.5, zoom: 1.0, sessionMaxSize: 0);
        Assert.Equal(2400, vpFallback.Width);
        Assert.Equal(1200, vpFallback.Height);
        Assert.Equal(192, vpFallback.DensityDpi);

        // Tiny window clamps to MinimumSide = 240 (even) and baseDpi clamps >= 96
        var vpMin = MirrorViewport.ForWindow(100.0, 120.0, rasterizationScale: 1.0, zoom: 0.5);
        Assert.Equal(240, vpMin.Width);
        Assert.Equal(240, vpMin.Height);
        Assert.Equal(96, vpMin.DensityDpi);
    }

    [Fact]
    public void MirrorViewport_Compatible_PinsPhoneDensityAndCapsAt2400()
    {
        // Portrait 323 x 700 (aspect = 700/323 = 2.16718), phoneDensityDpi = 450, zoom = 1.0:
        // raw shortPx = 392 / 0.8 * 450 / 160 = 1378.125; raw longPx = 2986.65 > 2400 -> capped to 2400, shortPx scaled to 1107.43 -> Even = 1106
        var compatPortrait = MirrorViewport.Compatible(323.0, 700.0, phoneDensityDpi: 450, zoom: 1.0);
        Assert.Equal(450, compatPortrait.DensityDpi);
        Assert.Equal(2400, compatPortrait.Height);
        Assert.Equal(1106, compatPortrait.Width);
        Assert.Equal(0, compatPortrait.Width % 2);
        Assert.Equal(0, compatPortrait.Height % 2);

        // Landscape 1200 x 800 (aspect = 1.5), phoneDensityDpi = 320, zoom = 1.0:
        // shortPx = 392 / 0.8 * 320 / 160 = 980; longPx = 1470 <= 2400
        var compatLandscape = MirrorViewport.Compatible(1200.0, 800.0, phoneDensityDpi: 320, zoom: 1.0);
        Assert.Equal(1470, compatLandscape.Width);
        Assert.Equal(980, compatLandscape.Height);
        Assert.Equal(320, compatLandscape.DensityDpi);
    }

    [Fact]
    public void PhoneScreenSizing_Constrain_LocksAspectAndAnchorsTopAndLeftEdgesWithoutDrift()
    {
        var workArea = new NativeMethods.Win32Rect { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        const double aspect = 0.5; // 1000 x 2000 portrait
        const double chromeW = 16.0;
        const double chromeH = 80.0;
        const double scale = 1.0;

        // Current window: videoH = 600 -> width = 316, height = 680 at (500, 200)..(816, 880)
        int curW = 316;
        int curH = 680;

        // Drag TopLeft corner predominantly horizontally (|dW| = 50 >= |dH| = 10):
        // proposed Left moved left by 50 -> width = 366 -> videoW = 350 -> videoH = 700 -> totalW = 366, totalH = 780.
        // Anchors Right (816) AND Bottom (880) -> Top MUST be 880 - 780 = 100!
        var proposedTopLeft = new NativeMethods.Win32Rect { Left = 450, Top = 190, Right = 816, Bottom = 880 };
        var resTopLeft = PhoneScreenSizing.Constrain(
            proposedTopLeft, curW, curH, NativeMethods.WMSZ_TOPLEFT,
            aspect, chromeW, chromeH, scale, workArea, landscape: false);

        Assert.Equal(816, resTopLeft.Right);
        Assert.Equal(880, resTopLeft.Bottom);
        Assert.Equal(450, resTopLeft.Left);
        Assert.Equal(100, resTopLeft.Top);

        // Drag Top edge down too far (shrinking below MinimumPortraitVideoHeightDip = 580):
        // Clamps videoH to 580 -> totalH = 660, totalW = 306, anchored at Bottom = 880 -> Top = 220!
        var proposedTooSmallTop = new NativeMethods.Win32Rect { Left = 500, Top = 450, Right = 816, Bottom = 880 };
        var resClamped = PhoneScreenSizing.Constrain(
            proposedTooSmallTop, curW, curH, NativeMethods.WMSZ_TOP,
            aspect, chromeW, chromeH, scale, workArea, landscape: false);

        Assert.Equal(880, resClamped.Bottom);
        Assert.Equal(220, resClamped.Top);
        Assert.Equal(306, resClamped.Width);
    }

    [Fact]
    public void FusionLaunchRecovery_AutoRelaunchesOnceWithin4SecondWindow()
    {
        var recovery = new FusionLaunchRecovery();
        var t0 = DateTimeOffset.UtcNow;

        recovery.BeginLaunch(displayId: 3, packageName: "com.tencent.mm");
        Assert.Equal(
            FusionLaunchEvent.Confirmed,
            recovery.OnDisplayTaskState(3, MirrorDisplayTask.App, "com.tencent.mm", t0.AddMilliseconds(400)));

        // Drops back to Home within 4 seconds -> triggers AutoRelaunch once
        Assert.Equal(
            FusionLaunchEvent.AutoRelaunch,
            recovery.OnDisplayTaskState(3, MirrorDisplayTask.Home, "com.android.launcher3", t0.AddSeconds(2)));

        // Second immediate failure of same target does NOT infinite-loop
        recovery.BeginLaunch(displayId: 3, packageName: "com.tencent.mm");
        recovery.OnDisplayTaskState(3, MirrorDisplayTask.App, "com.tencent.mm", t0.AddSeconds(3));
        Assert.Equal(
            FusionLaunchEvent.None,
            recovery.OnDisplayTaskState(3, MirrorDisplayTask.Empty, "", t0.AddSeconds(4)));
    }

    [Fact]
    public void VerificationCodeExtractor_ExtractsOtpWhileIgnoringSizesAndPercentages()
    {
        var codes1 = VerificationCodeExtractor.ExtractCodes("短信验证码", "您的登录验证码为 839204，5分钟内有效，已下载 1024MB (100%)。");
        Assert.Single(codes1);
        Assert.Equal("839204", codes1[0]);

        // Media category never extracts track numbers as OTPs
        var mediaCodes = VerificationCodeExtractor.ExtractCodes("Track 1989", "2026 Remaster", category: "media");
        Assert.Empty(mediaCodes);
    }

    [Fact]
    public void OpenContent_Plan_ClassifiesUrlsPhonesAndEmailsAccurately()
    {
        var web = OpenContent.Plan("openmeld.org/docs");
        Assert.NotNull(web);
        Assert.Equal(OpenContentKind.Link, web!.Kind);
        Assert.Equal("https://openmeld.org/docs", web.Uri);

        var phone = OpenContent.Plan("+86 (138) 0013-8000");
        Assert.NotNull(phone);
        Assert.Equal(OpenContentKind.PhoneNumber, phone!.Kind);
        Assert.Equal("tel:+8613800138000", phone.Uri);
        Assert.Equal("smsto:+8613800138000", phone.TextMessageCounterpart?.Uri);

        var mail = OpenContent.Plan("dev@openmeld.org");
        Assert.NotNull(mail);
        Assert.Equal(OpenContentKind.Email, mail!.Kind);
    }

    [Fact]
    public void MeldPreferences_PersistsOrientationHeightsFusionZoomAndCompatibilityScope()
    {
        string tempPref = Path.Combine(Path.GetTempPath(), $"openmeld_prefs_{Guid.NewGuid():N}.json");
        try
        {
            var prefs = new MeldPreferences(tempPref);
            prefs.SetPhoneVideoHeight("SER123", landscape: false, 642.5);
            prefs.SetPhoneVideoHeight("SER123", landscape: true, 418.0);
            prefs.SetFusionSize("SER123/org.openmeld.helper", 420.0, 760.0);
            prefs.SetFusionZoom("SER123/org.openmeld.helper", 1.2);
            prefs.SetAppCompatibilityChoice("SER123/org.openmeld.helper", CompatibilityScope.CurrentApp);
            prefs.RightClickMode = 1;

            var reloaded = new MeldPreferences(tempPref);
            Assert.Equal(642.5, reloaded.GetPhoneVideoHeight("SER123", landscape: false));
            Assert.Equal(418.0, reloaded.GetPhoneVideoHeight("SER123", landscape: true));
            Assert.Equal((420.0, 760.0), reloaded.GetFusionSize("SER123/org.openmeld.helper"));
            Assert.Equal(1.2, reloaded.GetFusionZoom("SER123/org.openmeld.helper"));
            Assert.True(reloaded.IsCompatibilityEnabledForApp("SER123/org.openmeld.helper"));
            Assert.False(reloaded.IsCompatibilityEnabledForApp("SER123/other.app"));
            Assert.Equal(1, reloaded.RightClickMode);
        }
        finally
        {
            if (File.Exists(tempPref)) File.Delete(tempPref);
        }
    }

    [Fact]
    public void ClipboardLedger_PreventsBidirectionalEchoLoops()
    {
        var ledger = new ClipboardLedger();
        var content = ClipboardContent.FromText("Hello OpenMeld");

        Assert.True(ledger.ShouldSend("DEV1", content, sequence: 10));
        ledger.RecordSend("DEV1", content, sequence: 10);
        Assert.False(ledger.ShouldSend("DEV1", content, sequence: 10));

        // Echo coming back from Android with identical identity is rejected
        Assert.False(ledger.AcceptDevice("DEV1", content.Identity));

        // Brand-new text from Android is accepted
        Assert.True(ledger.AcceptDevice("DEV1", "text:FromPhone"));
    }

    [Fact]
    public void SquarifiedTreemap_And_QrGenerator_ProduceValidGeometry()
    {
        var cells = SquarifiedTreemap.Layout(new[]
        {
            new TreemapInput("Videos", "4 GB", 4000, Colors.DodgerBlue),
            new TreemapInput("Photos", "2 GB", 2000, Colors.MediumPurple),
            new TreemapInput("Audio", "1 GB", 1000, Colors.Orange)
        }, 300, 200);

        Assert.Equal(3, cells.Count);
        double totalArea = cells.Sum(c => c.Bounds.Width * c.Bounds.Height);
        Assert.InRange(totalArea, 59900, 60100);

        bool[,] qr = QrCodeBitmapGenerator.EncodeMatrix("WIFI:T:ADB;S:studio-12345678;P:secret987654;;");
        Assert.Equal(37, qr.GetLength(0));
        Assert.Equal(37, qr.GetLength(1));
        Assert.True(qr[0, 0]);   // Top-left finder outer corner
        Assert.True(qr[3, 3]);   // Top-left finder center
        Assert.False(qr[1, 1]);  // Top-left finder inner white ring
    }

    [Fact]
    public async Task DirectPhoneCallService_MixesAndUpsamples16kTo48kM4aOrWav()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"openmeld_callrec_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var svc = new DirectPhoneCallService((_, _, _) => { }, (_, _) => { });
            svc.StartRecording("+8613800138000", tempDir);

            // Feed 100ms (1600 samples = 3200 bytes) of 16 kHz downlink + uplink sine/tone
            byte[] down = new byte[3200];
            byte[] up = new byte[3200];
            for (int i = 0; i < 1600; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(down.AsSpan(i * 2, 2), (short)(Math.Sin(i * 0.15) * 6000));
                BinaryPrimitives.WriteInt16LittleEndian(up.AsSpan(i * 2, 2), (short)(Math.Sin(i * 0.09) * 4000));
            }
            svc.AppendSimulatedDownlinkForTest(down);
            svc.AppendSimulatedUplinkForTest(up);

            string? saved = await svc.StopRecordingAsync();
            Assert.NotNull(saved);
            Assert.True(File.Exists(saved!));
            string ext = Path.GetExtension(saved!).ToLowerInvariant();
            Assert.True(ext is ".m4a" or ".wav");
            Assert.True(new FileInfo(saved!).Length > 100);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CallRecordingUpsampler_ProducesExact3xOutputAndDcUnityGain()
    {
        var upsampler = new CallRecordingUpsampler();
        short[] frame1 = Enumerable.Repeat((short)12000, 320).ToArray();
        short[] frame2 = Enumerable.Repeat((short)12000, 320).ToArray();

        short[] out1 = upsampler.Process(frame1);
        short[] out2 = upsampler.Process(frame2);

        Assert.Equal(320 * CallRecordingUpsampler.Factor, out1.Length);
        Assert.Equal(320 * CallRecordingUpsampler.Factor, out2.Length);

        // After 15-sample FIR history warmup in frame1, every polyphase branch in frame2 must preserve DC unity gain
        foreach (short sample in out2)
        {
            Assert.InRange(sample, (short)11999, (short)12001);
        }
    }

    [Fact]
    public void Mp4MetadataWriter_InjectsIlstAtomsAndShiftsStcoAndCo64Offsets()
    {
        static byte[] MakeBox(string fourCc, params byte[][] parts)
        {
            int bodyLen = parts.Sum(p => p.Length);
            byte[] buf = new byte[8 + bodyLen];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)buf.Length);
            Encoding.Latin1.GetBytes(fourCc).CopyTo(buf, 4);
            int pos = 8;
            foreach (byte[] part in parts)
            {
                part.CopyTo(buf, pos);
                pos += part.Length;
            }
            return buf;
        }

        byte[] ftyp = MakeBox("ftyp", Encoding.ASCII.GetBytes("M4A \0\0\0\0"));
        byte[] samplePayload1 = Encoding.ASCII.GetBytes("AAC_CHUNK_ONE___");
        byte[] samplePayload2 = Encoding.ASCII.GetBytes("AAC_CHUNK_TWO___");
        byte[] mdat = MakeBox("mdat", samplePayload1, samplePayload2);

        // Build stco (1 32-bit offset) + co64 (1 64-bit offset) inside moov/trak/mdia/minf/stbl
        byte[] stcoBody = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(stcoBody.AsSpan(4, 4), 1u);
        byte[] co64Body = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(co64Body.AsSpan(4, 4), 1u);

        // Placeholder pass to compute initial mdat start offset when ftyp -> moov -> mdat
        byte[] mvhd = MakeBox("mvhd", new byte[16]);
        byte[] dummyMoov = MakeBox("moov", mvhd, MakeBox("trak", MakeBox("mdia", MakeBox("minf", MakeBox("stbl", MakeBox("stco", stcoBody), MakeBox("co64", co64Body))))));
        uint initialChunk1Offset = (uint)(ftyp.Length + dummyMoov.Length + 8);
        ulong initialChunk2Offset = initialChunk1Offset + (ulong)samplePayload1.Length;

        BinaryPrimitives.WriteUInt32BigEndian(stcoBody.AsSpan(8, 4), initialChunk1Offset);
        BinaryPrimitives.WriteUInt64BigEndian(co64Body.AsSpan(8, 8), initialChunk2Offset);

        byte[] moov = MakeBox("moov", mvhd, MakeBox("trak", MakeBox("mdia", MakeBox("minf", MakeBox("stbl", MakeBox("stco", stcoBody), MakeBox("co64", co64Body))))));
        byte[] mp4MoovFirst = ftyp.Concat(moov).Concat(mdat).ToArray();

        Assert.Equal("AAC_CHUNK_ONE___", Encoding.ASCII.GetString(mp4MoovFirst, (int)initialChunk1Offset, 16));
        Assert.Equal("AAC_CHUNK_TWO___", Encoding.ASCII.GetString(mp4MoovFirst, (int)initialChunk2Offset, 16));

        byte[] coverPng = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
        byte[] tagged = Mp4MetadataWriter.With(mp4MoovFirst, "Call +8613800138000", "OpenMeld Device", coverPng);

        Assert.Equal("Call +8613800138000", Encoding.UTF8.GetString(Mp4MetadataWriter.ReadItem(tagged, "nam")!));
        Assert.Equal("OpenMeld Device", Encoding.UTF8.GetString(Mp4MetadataWriter.ReadItem(tagged, "ART")!));
        Assert.Equal(coverPng, Mp4MetadataWriter.ReadItem(tagged, "covr"));

        int delta = tagged.Length - mp4MoovFirst.Length;
        Assert.True(delta > 0);

        // Locate stco and co64 in tagged MP4 and verify chunk offsets shifted by exact delta
        int stcoIdx = IndexOfFourCc(tagged, "stco");
        int co64Idx = IndexOfFourCc(tagged, "co64");
        Assert.True(stcoIdx >= 4);
        Assert.True(co64Idx >= 4);

        uint shiftedChunk1 = BinaryPrimitives.ReadUInt32BigEndian(tagged.AsSpan(stcoIdx + 12, 4));
        ulong shiftedChunk2 = BinaryPrimitives.ReadUInt64BigEndian(tagged.AsSpan(co64Idx + 12, 8));

        Assert.Equal(initialChunk1Offset + (uint)delta, shiftedChunk1);
        Assert.Equal(initialChunk2Offset + (ulong)delta, shiftedChunk2);
        Assert.Equal("AAC_CHUNK_ONE___", Encoding.ASCII.GetString(tagged, (int)shiftedChunk1, 16));
        Assert.Equal("AAC_CHUNK_TWO___", Encoding.ASCII.GetString(tagged, (int)shiftedChunk2, 16));

        // When mdat precedes moov (ftyp -> mdat -> moov), stco offsets must NOT shift
        uint mdatFirstOffset = (uint)(ftyp.Length + 8);
        BinaryPrimitives.WriteUInt32BigEndian(stcoBody.AsSpan(8, 4), mdatFirstOffset);
        byte[] moovAfter = MakeBox("moov", mvhd, MakeBox("trak", MakeBox("stbl", MakeBox("stco", stcoBody))));
        byte[] mp4MdatFirst = ftyp.Concat(mdat).Concat(moovAfter).ToArray();
        byte[] taggedMdatFirst = Mp4MetadataWriter.With(mp4MdatFirst, "Title2", "Artist2", null);
        int stcoAfterIdx = IndexOfFourCc(taggedMdatFirst, "stco");
        uint unshiftedOffset = BinaryPrimitives.ReadUInt32BigEndian(taggedMdatFirst.AsSpan(stcoAfterIdx + 12, 4));
        Assert.Equal(mdatFirstOffset, unshiftedOffset);
    }

    private static int IndexOfFourCc(ReadOnlySpan<byte> data, string fourCc)
    {
        byte[] target = Encoding.Latin1.GetBytes(fourCc);
        return data.IndexOf(target);
    }

    [Fact]
    public void ClipboardLedger_ImagePixelHash_PreventsEchoLoopsAcrossPngReencode()
    {
        // 4x4 opaque BGRA image
        byte[] bgra = new byte[4 * 4 * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 200;     // B
            bgra[i + 1] = 120; // G
            bgra[i + 2] = 60;  // R
            bgra[i + 3] = 255; // A
        }
        var bmpOriginal = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, bgra, 16);
        var content1 = ClipboardContent.FromBitmap(bmpOriginal);
        Assert.NotNull(content1);
        Assert.StartsWith("image:", content1!.Identity);

        var ledger = new ClipboardLedger();
        Assert.True(ledger.ShouldSend("DEV_IMG", content1, sequence: 42));
        ledger.RecordSend("DEV_IMG", content1, sequence: 42);

        // Decode PNG bytes back into a fresh BitmapSource (simulating Android round-trip PNG re-encode)
        using var ms = new MemoryStream(content1.PngBytes!);
        var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource decodedBmp = decoder.Frames[0];
        string roundtripHash = ClipboardContent.ComputePixelSha256(decodedBmp);

        Assert.Equal(content1.Sha256Hex, roundtripHash);
        Assert.False(ledger.AcceptDevice("DEV_IMG", "image:" + roundtripHash));

        // Modifying a single pixel produces a distinct identity that IS accepted
        bgra[0] = 45;
        var bmpModified = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, bgra, 16);
        string modifiedHash = ClipboardContent.ComputePixelSha256(bmpModified);
        Assert.NotEqual(roundtripHash, modifiedHash);
        Assert.True(ledger.AcceptDevice("DEV_IMG", "image:" + modifiedHash));
    }

    [Fact]
    public void DragOutFileNames_SanitizesDosReservedIllegalCharsSurrogateBoundariesAndDuplicates()
    {
        // 1. 239 ASCII 'a' + 1 supplementary astral char (2 UTF-16 code units = 241 total) -> truncates cleanly to 239 without dangling high surrogate
        string surrogateBoundaryInput = new string('a', 239) + "\U0001F600";
        Assert.Equal(241, surrogateBoundaryInput.Length);

        string[] sanitized = DragOutFileNames.SanitizeBatch(new[]
        {
            "CON.txt",
            "aux",
            "com9.log",
            "LPT1.doc",
            "a<b>c:d\"e/f\\g|h?i*.png . ",
            "   ...   ",
            surrogateBoundaryInput,
            "Photo.jpg",
            "photo.JPG",
            "Photo.jpg"
        });

        Assert.Equal("_CON.txt", sanitized[0]);
        Assert.Equal("_aux", sanitized[1]);
        Assert.Equal("_com9.log", sanitized[2]);
        Assert.Equal("_LPT1.doc", sanitized[3]);
        Assert.Equal("a_b_c_d_e_f_g_h_i_.png", sanitized[4]);
        Assert.Equal("file", sanitized[5]);

        Assert.Equal(239, sanitized[6].Length);
        Assert.False(char.IsHighSurrogate(sanitized[6][^1]));
        Assert.DoesNotContain(sanitized[6], char.IsSurrogate);

        Assert.Equal("Photo.jpg", sanitized[7]);
        Assert.Equal("photo (2).JPG", sanitized[8]);
        Assert.Equal("Photo (3).jpg", sanitized[9]);
    }

    [Fact]
    public void PackagePreviewData_WritesApk2Magic_And_NavigationShortcuts_Roundtrip()
    {
        var preview = new PackagePreviewData(
            Name: "OpenMeld Notes",
            Version: "v2.4.0",
            Package: "org.openmeld.notes",
            PermissionsTitle: "Permissions",
            PermissionsEmpty: "None",
            PermissionsMore: "",
            DetailsTitle: "Details",
            SignatureTitle: "Signature",
            SignatureEmpty: "Unsigned",
            SignerLabel: "Signer",
            Warnings: "",
            Permissions: new[] { ("Camera", "android.permission.CAMERA") },
            Details: new[] { ("16 KB Pages", "Yes") },
            Signers: new[] { new PackageSignerInfo("CN=OpenMeld", "AA:BB:CC", "11:22:33") });

        using var ms = new MemoryStream();
        byte[] iconBytes = { 1, 2, 3, 4, 5 };
        preview.Write(ms, iconBytes);
        byte[] raw = ms.ToArray();

        Assert.Equal(PackagePreviewData.MagicApk2, BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(0, 4)));
        Assert.Equal("APK2", Encoding.ASCII.GetString(raw, 0, 4));

        string tempPref = Path.Combine(Path.GetTempPath(), $"openmeld_nav_{Guid.NewGuid():N}.json");
        try
        {
            var prefs = new MeldPreferences(tempPref);
            var mouseBinding = new NavigationShortcut(Key.None, ModifierKeys.None, ShortcutMouseButton.X1);
            NavigationShortcuts.Set(NavigationAction.Back, mouseBinding, prefs);
            Assert.Equal(NavigationAction.Back, NavigationShortcuts.Match(ShortcutMouseButton.X1, ModifierKeys.None, prefs));

            // Binding Recents to the same shortcut automatically clears Back back to default Esc
            NavigationShortcuts.Set(NavigationAction.Recents, mouseBinding, prefs);
            Assert.Equal(NavigationAction.Recents, NavigationShortcuts.Match(ShortcutMouseButton.X1, ModifierKeys.None, prefs));
            Assert.Equal(NavigationAction.Back, NavigationShortcuts.Match(Key.Escape, ModifierKeys.None, prefs));
        }
        finally
        {
            if (File.Exists(tempPref)) File.Delete(tempPref);
        }
    }

    [Fact]
    public void AppSearchMatcher_MatchesInitialsCompactLatinDiacriticsPackageAndCjk()
    {
        Assert.True(AppSearchMatcher.Matches("Samsung Notes", "com.samsung.android.app.notes", "sn"));
        Assert.True(AppSearchMatcher.Matches("Clash Meta for Android", "com.github.metacubex.clash.meta", "cmfa"));
        Assert.True(AppSearchMatcher.Matches("Clash Meta", "com.github.metacubex.clash.meta", "clashmeta"));
        Assert.True(AppSearchMatcher.Matches("Café Reader", "org.openmeld.cafe", "cafe"));
        Assert.True(AppSearchMatcher.Matches("计算器", "com.sec.android.app.popupcalculator", "calculator"));
        Assert.True(AppSearchMatcher.Matches("微信", "com.tencent.mm", "微"));
        Assert.False(AppSearchMatcher.Matches("Calculator", "com.android.calculator2", "zzz_nonexistent"));

        // If Windows icu.dll Any-Latin transliteration is active (Win10 1903+ / Win11), verify Pinyin & initials too
        string translit = AppSearchMatcher.TransliterateToLatin("微信");
        if (!string.Equals(translit, "微信", StringComparison.Ordinal))
        {
            Assert.True(AppSearchMatcher.Matches("微信", "com.tencent.mm", "weixin"));
            Assert.True(AppSearchMatcher.Matches("微信", "com.tencent.mm", "wx"));
        }
    }

    [Fact]
    public void PngIconConverter_BuildIcoFromPng_ProducesValid32BppPngEmbeddedIco()
    {
        byte[] bgra64 = new byte[64 * 64 * 4];
        Array.Fill(bgra64, (byte)200);
        var bmp64 = BitmapSource.Create(64, 64, 96, 96, PixelFormats.Bgra32, null, bgra64, 64 * 4);
        byte[] png64;
        using (var ms = new MemoryStream())
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp64));
            enc.Save(ms);
            png64 = ms.ToArray();
        }

        byte[]? ico64 = PngIconConverter.BuildIcoFromPng(png64);
        Assert.NotNull(ico64);
        Assert.Equal(22 + png64.Length, ico64!.Length);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(ico64.AsSpan(0, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(ico64.AsSpan(2, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(ico64.AsSpan(4, 2)));
        Assert.Equal(64, ico64[6]);
        Assert.Equal(64, ico64[7]);
        Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(ico64.AsSpan(12, 2)));
        Assert.Equal(png64.Length, BinaryPrimitives.ReadInt32LittleEndian(ico64.AsSpan(14, 4)));
        Assert.Equal(22, BinaryPrimitives.ReadInt32LittleEndian(ico64.AsSpan(18, 4)));
        Assert.Equal(png64, ico64.Skip(22).ToArray());

        // 256x256 PNG maps width/height bytes to 0 per Windows ICO specification
        byte[] bgra256 = new byte[256 * 256 * 4];
        var bmp256 = BitmapSource.Create(256, 256, 96, 96, PixelFormats.Bgra32, null, bgra256, 256 * 4);
        byte[] png256;
        using (var ms = new MemoryStream())
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp256));
            enc.Save(ms);
            png256 = ms.ToArray();
        }
        byte[]? ico256 = PngIconConverter.BuildIcoFromPng(png256);
        Assert.NotNull(ico256);
        Assert.Equal(0, ico256![6]);
        Assert.Equal(0, ico256[7]);

        // Rejects invalid/truncated payloads
        Assert.Null(PngIconConverter.BuildIcoFromPng(new byte[] { 1, 2, 3, 4 }));
    }

    [Fact]
    public void RelativeTimeFormatter_And_Fusion2400DpiInvariantSupersampling_BehaveDeterministically()
    {
        var now = new DateTimeOffset(2026, 12, 29, 14, 30, 0, TimeSpan.FromHours(8));
        Assert.Equal("刚刚", RelativeTimeFormatter.FormatZh(now.AddSeconds(-15), now));
        Assert.Equal("12 分钟前", RelativeTimeFormatter.FormatZh(now.AddMinutes(-12), now));
        Assert.Equal("3 小时前", RelativeTimeFormatter.FormatZh(now.AddHours(-3), now));
        Assert.StartsWith("昨天 ", RelativeTimeFormatter.FormatZh(now.AddDays(-1), now));

        // 1.5x supersampled Fusion window (360 x 740 DIP @ 100% scale -> 540 x 1110 @ 1.5 effective scale) stays crisp at 192 DPI
        var vpNormal = MirrorViewport.ForWindow(540, 1110, rasterizationScale: 1.5, zoom: 1.0, sessionMaxSize: 2400);
        Assert.Equal(540, vpNormal.Width);
        Assert.Equal(1110, vpNormal.Height);
        Assert.Equal(192, vpNormal.DensityDpi);

        // Maximized 1920 x 1040 @ 1.5x supersampling (2880 x 1560) caps dimensions cleanly to 2400 x 1300 while keeping DensityDpi = 192 invariant (0 CONFIG_DENSITY relaunches!)
        var vpMax = MirrorViewport.ForWindow(2880, 1560, rasterizationScale: 1.5, zoom: 1.0, sessionMaxSize: 2400);
        Assert.Equal(2400, vpMax.Width);
        Assert.Equal(1300, vpMax.Height);
        Assert.Equal(192, vpMax.DensityDpi);

        // Single-step resize to 687 x 1083 @ 1.5x effective scale rounds cleanly to even 686 x 1082 with identical DensityDpi = 192
        var vpStep = MirrorViewport.ForWindow(458 * 1.5, 722 * 1.5, rasterizationScale: 1.5, zoom: 1.0, sessionMaxSize: 2400);
        Assert.Equal(686, vpStep.Width);
        Assert.Equal(1082, vpStep.Height);
        Assert.Equal(192, vpStep.DensityDpi);
    }

    [Fact]
    public void MirrorViewport_ForWindow_KeepsDensityDpi100PercentInvariantAcrossWindowResizeAndSupersampleScales()
    {
        Assert.Equal(2400, MirrorViewport.DefaultSessionMaxSize);
        Assert.Equal(1.5, AndroidStreamWindow.ComputeFusionSuperSample(1.0), precision: 6);
        Assert.Equal(1.2, AndroidStreamWindow.ComputeFusionSuperSample(1.25), precision: 6);
        Assert.Equal(1.0, AndroidStreamWindow.ComputeFusionSuperSample(1.5), precision: 6);

        const double zoom = 1.0;
        var windowSizes = new (int WidthPx, int HeightPx)[]
        {
            (360, 640),
            (540, 1110),
            (900, 1400),
            (1600, 1000),
            (2560, 1440)
        };

        // 1. Raw MirrorViewport.ForWindow at constant rasterizationScale = 1.25 caps at 2400 with invariant 160 DPI
        foreach (var (rawW, rawH) in windowSizes)
        {
            var vpDefault = MirrorViewport.ForWindow(rawW, rawH, rasterizationScale: 1.25, zoom: zoom);
            var vpFallback = MirrorViewport.ForWindow(rawW, rawH, rasterizationScale: 1.25, zoom: zoom, sessionMaxSize: 0);
            Assert.Equal(vpDefault, vpFallback);
            Assert.Equal(160, vpDefault.DensityDpi);
            Assert.Equal(0, vpDefault.Width % 2);
            Assert.Equal(0, vpDefault.Height % 2);
            Assert.True(Math.Max(vpDefault.Width, vpDefault.Height) <= 2400);
        }
        var vpQhdRaw = MirrorViewport.ForWindow(2560, 1440, rasterizationScale: 1.25, zoom: zoom);
        Assert.Equal(2400, vpQhdRaw.Width);
        Assert.Equal(1350, vpQhdRaw.Height);
        Assert.Equal(160, vpQhdRaw.DensityDpi);

        // 2. Fusion superSample pipeline across 100% (1.5x), 125% (1.2x), and 150% (1.0x) monitors locks DensityDpi = 192 across all window sizes
        foreach (double scaleX in new[] { 1.0, 1.25, 1.5 })
        {
            double superSample = AndroidStreamWindow.ComputeFusionSuperSample(scaleX);
            foreach (var (rawW, rawH) in windowSizes)
            {
                var vp = MirrorViewport.ForWindow(
                    (int)Math.Round(rawW * superSample, MidpointRounding.AwayFromZero),
                    (int)Math.Round(rawH * superSample, MidpointRounding.AwayFromZero),
                    scaleX * superSample,
                    zoom,
                    MirrorViewport.DefaultSessionMaxSize);

                Assert.Equal(192, vp.DensityDpi);
                Assert.Equal(0, vp.Width % 2);
                Assert.Equal(0, vp.Height % 2);
                Assert.True(Math.Max(vp.Width, vp.Height) <= 2400);

                // Aspect ratio preserved within <= 2px even-alignment rounding (0px black bars!)
                double expectedWidthFromHeight = vp.Height * ((double)rawW / rawH);
                double expectedHeightFromWidth = vp.Width * ((double)rawH / rawW);
                Assert.True(
                    Math.Abs(vp.Width - expectedWidthFromHeight) <= 2.0,
                    $"scaleX={scaleX}, ({rawW}x{rawH}) -> ({vp.Width}x{vp.Height}), |W - H*(rawW/rawH)| = {Math.Abs(vp.Width - expectedWidthFromHeight):F3}");
                Assert.True(
                    Math.Abs(vp.Height - expectedHeightFromWidth) <= 2.0,
                    $"scaleX={scaleX}, ({rawW}x{rawH}) -> ({vp.Width}x{vp.Height}), |H - W*(rawH/rawW)| = {Math.Abs(vp.Height - expectedHeightFromWidth):F3}");
            }
        }

        // Verify WPF post-IME Escape guard suppresses Escape->Back while composing or within 500ms of IME activity
        var t0 = new DateTime(2026, 12, 30, 2, 15, 0, DateTimeKind.Utc);
        Assert.True(AndroidStreamWindow.ShouldSuppressEscapeAfterIme(isLocalImeComposing: true, DateTime.MinValue, t0));
        Assert.True(AndroidStreamWindow.ShouldSuppressEscapeAfterIme(isLocalImeComposing: false, t0, t0.AddMilliseconds(120)));
        Assert.True(AndroidStreamWindow.ShouldSuppressEscapeAfterIme(isLocalImeComposing: false, t0, t0.AddMilliseconds(499)));
        Assert.False(AndroidStreamWindow.ShouldSuppressEscapeAfterIme(isLocalImeComposing: false, t0, t0.AddMilliseconds(500)));
        Assert.False(AndroidStreamWindow.ShouldSuppressEscapeAfterIme(isLocalImeComposing: false, DateTime.MinValue, t0));
    }

    [Fact]
    public void WorkProfileAppIdentity_CompositeSlotShortcutAndFusionRecovery_NeverCollapsesWorkAndPersonal()
    {
        // Composite slot keys keep Personal (user 0) and Work Profile (user 10) distinct
        Assert.Equal("com.tencent.mm", WorkProfileAppIdentity.AppSlotKey("com.tencent.mm", 0));
        Assert.Equal("com.tencent.mm@u10", WorkProfileAppIdentity.AppSlotKey("com.tencent.mm", 10));
        Assert.NotEqual(
            WorkProfileAppIdentity.AppSlotKey("com.tencent.mm", 0),
            WorkProfileAppIdentity.AppSlotKey("com.tencent.mm", 10));

        Assert.Equal(("com.tencent.mm", 0), WorkProfileAppIdentity.ParseSlotKey("com.tencent.mm"));
        Assert.Equal(("com.tencent.mm", 10), WorkProfileAppIdentity.ParseSlotKey("com.tencent.mm@u10"));

        // Independent Fusion window geometry/zoom AppKeys & in-memory icon cache keys
        Assert.Equal("R9TX405TZDP/com.tencent.mm", WorkProfileAppIdentity.FusionAppKey("R9TX405TZDP", "com.tencent.mm", 0));
        Assert.Equal("R9TX405TZDP/com.tencent.mm@u10", WorkProfileAppIdentity.FusionAppKey("R9TX405TZDP", "com.tencent.mm", 10));
        Assert.Equal("R9TX405TZDP:com.tencent.mm#0", WorkProfileAppIdentity.IconCacheKey("R9TX405TZDP", "com.tencent.mm", 0));
        Assert.Equal("R9TX405TZDP:com.tencent.mm#10", WorkProfileAppIdentity.IconCacheKey("R9TX405TZDP", "com.tencent.mm", 10));

        // JSON list_apps_response Work Profile metadata parsing
        var workNode = JsonNode.Parse("""{"package_name":"com.tencent.mm","user_id":10,"is_work_profile":true,"profile_name":"壶中界"}""");
        var (workUid, isWork, profName) = WorkProfileAppIdentity.ReadFromJson(workNode);
        Assert.Equal(10, workUid);
        Assert.True(isWork);
        Assert.Equal("壶中界", profName);

        var personalNode = JsonNode.Parse("""{"package_name":"com.tencent.mm"}""");
        var (pUid, pIsWork, pProfName) = WorkProfileAppIdentity.ReadFromJson(personalNode);
        Assert.Equal(0, pUid);
        Assert.False(pIsWork);
        Assert.Equal("", pProfName);

        // Desktop & Start Menu .lnk CLI shortcut arguments round-trip (--launch-app <serial> <pkg> --user <userId>)
        string workArgs = WorkProfileAppIdentity.FormatShortcutArguments("R9TX405TZDP", "com.tencent.mm", 10);
        Assert.Equal("--launch-app R9TX405TZDP com.tencent.mm --user 10", workArgs);
        Assert.True(WorkProfileAppIdentity.TryParseLaunchArguments(
            workArgs.Split(' '),
            out string? parsedSerial,
            out string? parsedPkg,
            out int parsedUid));
        Assert.Equal("R9TX405TZDP", parsedSerial);
        Assert.Equal("com.tencent.mm", parsedPkg);
        Assert.Equal(10, parsedUid);

        // Legacy --launch-meld fallback also parses --user cleanly
        Assert.True(WorkProfileAppIdentity.TryParseLaunchArguments(
            new[] { "--launch-meld", "com.tencent.wework", "--user", "10" },
            out string? legacySerial,
            out string? legacyPkg,
            out int legacyUid));
        Assert.Null(legacySerial);
        Assert.Equal("com.tencent.wework", legacyPkg);
        Assert.Equal(10, legacyUid);

        // FusionLaunchRecovery distinguishes user_id on target confirmation
        var recovery = new FusionLaunchRecovery();
        var t0 = DateTimeOffset.UtcNow;
        recovery.BeginLaunch(displayId: 5, packageName: "com.tencent.mm", userId: 10);
        Assert.Equal(
            FusionLaunchEvent.None,
            recovery.OnDisplayTaskState(5, MirrorDisplayTask.App, "com.tencent.mm", t0.AddMilliseconds(200), userId: 0));
        Assert.Equal(
            FusionLaunchEvent.Confirmed,
            recovery.OnDisplayTaskState(5, MirrorDisplayTask.App, "com.tencent.mm", t0.AddMilliseconds(350), userId: 10));

        // Regression: AutoRelaunch fires at most ONCE per (packageName, userId) even across new displayIds (never loops 170 -> 172 -> 173)
        Assert.Equal(
            FusionLaunchEvent.AutoRelaunch,
            recovery.OnDisplayTaskState(5, MirrorDisplayTask.Home, "com.sec.android.app.launcher", t0.AddMilliseconds(600), userId: 0));
        recovery.BeginLaunch(displayId: 6, packageName: "com.tencent.mm", userId: 10);
        Assert.Equal(
            FusionLaunchEvent.Confirmed,
            recovery.OnDisplayTaskState(6, MirrorDisplayTask.App, "com.tencent.mm", t0.AddMilliseconds(900), userId: 10));
        Assert.Equal(
            FusionLaunchEvent.None,
            recovery.OnDisplayTaskState(6, MirrorDisplayTask.Home, "com.sec.android.app.launcher", t0.AddMilliseconds(1100), userId: 0));

        // Explicit user relaunch (ResetSession) re-enables one-shot recovery
        recovery.ResetSession();
        recovery.BeginLaunch(displayId: 6, packageName: "com.tencent.mm", userId: 10);
        Assert.Equal(
            FusionLaunchEvent.Confirmed,
            recovery.OnDisplayTaskState(6, MirrorDisplayTask.App, "com.tencent.mm", t0.AddMilliseconds(1400), userId: 10));
        Assert.Equal(
            FusionLaunchEvent.AutoRelaunch,
            recovery.OnDisplayTaskState(6, MirrorDisplayTask.Home, "com.sec.android.app.launcher", t0.AddMilliseconds(1600), userId: 0));
    }

    [Fact]
    public void AppSearchMatcher_MatchesWorkProfileKeywordsChineseProfileNameAndPinyin()
    {
        // Work Profile app matches "工作", "work", "壶中界", full Pinyin "huzhongjie", and initials "hzj"
        Assert.True(AppSearchMatcher.Matches("微信", "com.tencent.mm", "工作", isWorkProfile: true, profileName: "壶中界"));
        Assert.True(AppSearchMatcher.Matches("微信", "com.tencent.mm", "work", isWorkProfile: true, profileName: "壶中界"));
        Assert.True(AppSearchMatcher.Matches("微信", "com.tencent.mm", "壶中界", isWorkProfile: true, profileName: "壶中界"));
        Assert.True(AppSearchMatcher.Matches("微信", "com.tencent.mm", "huzhongjie", isWorkProfile: true, profileName: "壶中界"));
        Assert.True(AppSearchMatcher.Matches("微信", "com.tencent.mm", "hzj", isWorkProfile: true, profileName: "壶中界"));

        // Personal counterpart of the same app does NOT falsely match Work Profile queries
        Assert.False(AppSearchMatcher.Matches("微信", "com.tencent.mm", "工作", isWorkProfile: false, profileName: ""));
        Assert.False(AppSearchMatcher.Matches("微信", "com.tencent.mm", "壶中界", isWorkProfile: false, profileName: ""));
        Assert.False(AppSearchMatcher.Matches("微信", "com.tencent.mm", "hzj", isWorkProfile: false, profileName: ""));
    }

    [Fact]
    public void MeldPreferences_DirtyCheckedDebouncedSave_EliminatesRedundantDiskWritesAndIsolatesPinnedProfiles()
    {
        string tempPref = Path.Combine(Path.GetTempPath(), $"openmeld_dirty_{Guid.NewGuid():N}.json");
        try
        {
            using var prefs = new MeldPreferences(tempPref, debounceMs: 5000);

            // 1. Untouched defaults and no-op writes to identical values perform ZERO disk writes
            Assert.Equal(0, prefs.DiskWriteCount);
            Assert.False(File.Exists(tempPref));
            prefs.RightClickMode = 0; // Already 0 by default
            prefs.FusionModeEnabled = true; // Already true by default
            Assert.False(prefs.HasPendingChanges);
            Assert.False(prefs.FlushIfDirty());
            Assert.Equal(0, prefs.DiskWriteCount);
            Assert.False(File.Exists(tempPref));

            // 2. Mutating then reverting back to original value cancels pending dirty flag -> ZERO disk writes
            prefs.RightClickMode = 1;
            Assert.True(prefs.HasPendingChanges);
            prefs.RightClickMode = 0;
            Assert.False(prefs.HasPendingChanges);
            Assert.False(prefs.FlushIfDirty());
            Assert.Equal(0, prefs.DiskWriteCount);

            // 3. Burst of multiple distinct mutations coalesces into ONE single disk write on flush
            prefs.SetFusionSize("SER/com.tencent.mm", 380, 740);
            prefs.SetFusionSize("SER/com.tencent.mm@u10", 460, 820);
            prefs.SetFusionZoom("SER/com.tencent.mm@u10", 1.1);
            prefs.TogglePinned("com.tencent.mm", userId: 10);
            Assert.Equal(0, prefs.DiskWriteCount); // Still debounced in memory!

            Assert.True(prefs.FlushIfDirty());
            Assert.Equal(1, prefs.DiskWriteCount);
            Assert.False(prefs.FlushIfDirty()); // Calling FlushIfDirty again when clean performs 0 writes
            Assert.Equal(1, prefs.DiskWriteCount);

            // 4. Setting identical values after save performs 0 additional disk writes
            prefs.SetFusionZoom("SER/com.tencent.mm@u10", 1.1);
            Assert.False(prefs.FlushIfDirty());
            Assert.Equal(1, prefs.DiskWriteCount);

            // 5. Personal vs Work Profile pinned state and Fusion sizes stay completely isolated
            using var reloaded = new MeldPreferences(tempPref, debounceMs: 5000);
            Assert.False(reloaded.IsPinned("com.tencent.mm", userId: 0));
            Assert.True(reloaded.IsPinned("com.tencent.mm", userId: 10));
            Assert.Equal((380.0, 740.0), reloaded.GetFusionSize("SER/com.tencent.mm"));
            Assert.Equal((460.0, 820.0), reloaded.GetFusionSize("SER/com.tencent.mm@u10"));
            Assert.Equal(1.1, reloaded.GetFusionZoom("SER/com.tencent.mm@u10"));
        }
        finally
        {
            if (File.Exists(tempPref)) File.Delete(tempPref);
        }
    }

    [Fact]
    public void InMemoryAppIconCache_And_BrandAppIcon_StayFrozenWithZeroIconCacheDiskWrites()
    {
        // Create two 96x96 test PNGs (Personal vs Work Profile) and verify DecodePixelWidth = 72 + 0 IconCache disk writes
        static string MakeSolidPngBase64(byte b, byte g, byte r)
        {
            byte[] px = new byte[96 * 96 * 4];
            for (int i = 0; i < px.Length; i += 4)
            {
                px[i] = b;
                px[i + 1] = g;
                px[i + 2] = r;
                px[i + 3] = 255;
            }
            var src = BitmapSource.Create(96, 96, 96, 96, PixelFormats.Bgra32, null, px, 96 * 4);
            using var ms = new MemoryStream();
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(src));
            enc.Save(ms);
            return Convert.ToBase64String(ms.ToArray());
        }

        string testPkg = $"org.openmeld.unit_{Guid.NewGuid():N}";
        string b64Personal = MakeSolidPngBase64(240, 130, 59);
        string b64Work = MakeSolidPngBase64(105, 180, 16);

        var iconPersonal = MeldClientController.Instance.GetOrDecodeAppIcon("TEST_SER", testPkg, b64Personal, userId: 0);
        var iconWork = MeldClientController.Instance.GetOrDecodeAppIcon("TEST_SER", testPkg, b64Work, userId: 10);

        Assert.NotNull(iconPersonal);
        Assert.NotNull(iconWork);
        Assert.True(iconPersonal!.IsFrozen);
        Assert.True(iconWork!.IsFrozen);
        Assert.Equal(72, iconPersonal.PixelWidth);
        Assert.Equal(72, iconWork.PixelWidth);
        Assert.NotSame(iconPersonal, iconWork);

        // No .png file written into IconCacheDir
        string legacyDiskFile = Path.Combine(MeldClientController.Instance.IconCacheDir, testPkg + ".png");
        Assert.False(File.Exists(legacyDiskFile));

        // Cached BrandAppIconImageSource is non-null and frozen
        var brandIcon = FluentTheme.BrandAppIconImageSource;
        Assert.NotNull(brandIcon);
        Assert.True(brandIcon.IsFrozen);
    }

    [Fact]
    public void StreamWindowEventMatcher_ConcurrentMultiSlotAndWorkProfileDisplayOpened_ClaimsAtomicallyWithoutTheft()
    {
        var registry = new StreamDisplayClaimRegistry();
        const string serial = "R9TX405TZDP";

        object coolApkWorkSlot1 = new();
        object coolApkWorkSlot2 = new();
        object coolApkPersonalWin = new();
        object calendarPersonalWin = new();
        object phoneScreenWin = new();

        // 1. Two concurrent multi-instance slots of CoolApk (壶中界 user 10) + Personal CoolApk (user 0) + Calendar (user 0)
        var openedCoolApkWorkId4 = JsonNode.Parse(
            """{"type":"display_opened","display_id":4,"is_virtual":true,"package_name":"com.coolapk.market","user_id":10,"width":540,"height":1110,"dpi":192}""")!;

        // Personal CoolApk (user 0), Calendar (user 0), and PhoneScreen (Main Display) must ALL ignore user 10's VirtualDisplay
        Assert.Equal(
            DisplayOpenedMatchKind.None,
            StreamWindowEventMatcher.EvaluateDisplayOpened(serial, true, -1, "com.coolapk.market", 0, coolApkPersonalWin, serial, openedCoolApkWorkId4, registry).Kind);
        Assert.Equal(
            DisplayOpenedMatchKind.None,
            StreamWindowEventMatcher.EvaluateDisplayOpened(serial, true, -1, "com.samsung.android.calendar", 0, calendarPersonalWin, serial, openedCoolApkWorkId4, registry).Kind);
        Assert.Equal(
            DisplayOpenedMatchKind.None,
            StreamWindowEventMatcher.EvaluateDisplayOpened(serial, false, 0, null, 0, phoneScreenWin, serial, openedCoolApkWorkId4, registry).Kind);

        // Slot 1 of (com.coolapk.market, user 10) claims display_id = 4
        var matchSlot1 = StreamWindowEventMatcher.EvaluateDisplayOpened(
            serial, true, -1, "com.coolapk.market", 10, coolApkWorkSlot1, serial, openedCoolApkWorkId4, registry);
        Assert.Equal(DisplayOpenedMatchKind.ClaimedNewVirtualDisplay, matchSlot1.Kind);
        Assert.Equal(4, matchSlot1.DisplayId);
        Assert.Same(coolApkWorkSlot1, registry.GetOwner(serial, 4));

        // Slot 2 of the SAME (com.coolapk.market, user 10) seeing the same display_opened(4) MUST NOT steal display_id = 4!
        var matchSlot2On4 = StreamWindowEventMatcher.EvaluateDisplayOpened(
            serial, true, -1, "com.coolapk.market", 10, coolApkWorkSlot2, serial, openedCoolApkWorkId4, registry);
        Assert.Equal(DisplayOpenedMatchKind.None, matchSlot2On4.Kind);
        Assert.Same(coolApkWorkSlot1, registry.GetOwner(serial, 4));

        // Even if Slot 1 live-resizes (emitting another display_opened for display_id = 4), unbound Slot 2 still cannot steal 4,
        // while bound Slot 1 (currentDisplayId = 4) receives UpdatedBoundDisplay.
        var resizedId4 = JsonNode.Parse(
            """{"type":"display_opened","display_id":4,"is_virtual":true,"package_name":"com.coolapk.market","user_id":10,"width":720,"height":1080,"dpi":192}""")!;
        Assert.Equal(
            DisplayOpenedMatchKind.None,
            StreamWindowEventMatcher.EvaluateDisplayOpened(serial, true, -1, "com.coolapk.market", 10, coolApkWorkSlot2, serial, resizedId4, registry).Kind);
        var resizeUpdateSlot1 = StreamWindowEventMatcher.EvaluateDisplayOpened(
            serial, true, 4, "com.coolapk.market", 10, coolApkWorkSlot1, serial, resizedId4, registry);
        Assert.Equal(DisplayOpenedMatchKind.UpdatedBoundDisplay, resizeUpdateSlot1.Kind);
        Assert.Equal(720, resizeUpdateSlot1.Width);

        // When Android opens the second VirtualDisplay (display_id = 5) for Slot 2, Slot 1 (bound to 4) ignores it and Slot 2 claims 5 cleanly!
        var openedCoolApkWorkId5 = JsonNode.Parse(
            """{"type":"display_opened","display_id":5,"is_virtual":true,"package_name":"com.coolapk.market","user_id":10,"width":540,"height":1110,"dpi":192}""")!;
        Assert.Equal(
            DisplayOpenedMatchKind.None,
            StreamWindowEventMatcher.EvaluateDisplayOpened(serial, true, 4, "com.coolapk.market", 10, coolApkWorkSlot1, serial, openedCoolApkWorkId5, registry).Kind);
        var matchSlot2On5 = StreamWindowEventMatcher.EvaluateDisplayOpened(
            serial, true, -1, "com.coolapk.market", 10, coolApkWorkSlot2, serial, openedCoolApkWorkId5, registry);
        Assert.Equal(DisplayOpenedMatchKind.ClaimedNewVirtualDisplay, matchSlot2On5.Kind);
        Assert.Equal(5, matchSlot2On5.DisplayId);

        // Back-to-back Calendar (user 0) and Main Display (id 0) bind independently
        var openedCalendarId6 = JsonNode.Parse(
            """{"type":"display_opened","display_id":6,"is_virtual":true,"package_name":"com.samsung.android.calendar","user_id":0,"width":600,"height":980,"dpi":192}""")!;
        Assert.Equal(
            DisplayOpenedMatchKind.ClaimedNewVirtualDisplay,
            StreamWindowEventMatcher.EvaluateDisplayOpened(serial, true, -1, "com.samsung.android.calendar", 0, calendarPersonalWin, serial, openedCalendarId6, registry).Kind);

        var openedMainDisplay0 = JsonNode.Parse(
            """{"type":"display_opened","display_id":0,"is_virtual":false,"width":1200,"height":1920,"dpi":240}""")!;
        Assert.Equal(
            DisplayOpenedMatchKind.UpdatedBoundDisplay,
            StreamWindowEventMatcher.EvaluateDisplayOpened(serial, false, 0, null, 0, phoneScreenWin, serial, openedMainDisplay0, registry).Kind);

        // Session disconnect clears virtual display claims (>0) so recycled server displayIds never collide after reconnect
        registry.ReleaseAllVirtualForDevice(serial);
        Assert.Null(registry.GetOwner(serial, 4));
        Assert.Null(registry.GetOwner(serial, 5));
        Assert.Null(registry.GetOwner(serial, 6));
        Assert.Same(phoneScreenWin, registry.GetOwner(serial, 0));
    }

    [Fact]
    public void StreamWindowEventMatcher_DisplayOpenFailed_IsolatesWorkProfileMultiSlotsAndMainDisplay()
    {
        const string serial = "R9TX405TZDP";

        // 1. Work Profile Fusion failure (com.coolapk.market, user 10)
        var workFailedNode = JsonNode.Parse(
            """{"type":"display_open_failed","package_name":"com.coolapk.market","user_id":10,"is_virtual":true,"error":"Work profile locked"}""")!;

        // Matches launching Work Profile CoolApk window (user 10, unbound)
        var (matchedWork, workErr) = StreamWindowEventMatcher.EvaluateDisplayOpenFailed(
            serial, isMeldVirtualApp: true, currentDisplayId: -1, hasReceivedFirstFrame: false, "com.coolapk.market", 10, serial, workFailedNode);
        Assert.True(matchedWork);
        Assert.Equal("Work profile locked", workErr);

        // Does NOT match Personal CoolApk (user 0), Calendar (user 0), PhoneScreen (!isMeldVirtualApp), different serial, or an already-streaming Slot 1
        Assert.False(StreamWindowEventMatcher.EvaluateDisplayOpenFailed(
            serial, true, -1, false, "com.coolapk.market", 0, serial, workFailedNode).Matched);
        Assert.False(StreamWindowEventMatcher.EvaluateDisplayOpenFailed(
            serial, true, -1, false, "com.samsung.android.calendar", 0, serial, workFailedNode).Matched);
        Assert.False(StreamWindowEventMatcher.EvaluateDisplayOpenFailed(
            serial, false, 0, false, null, 0, serial, workFailedNode).Matched);
        Assert.False(StreamWindowEventMatcher.EvaluateDisplayOpenFailed(
            "OTHER_DEV", true, -1, false, "com.coolapk.market", 10, serial, workFailedNode).Matched);
        Assert.False(StreamWindowEventMatcher.EvaluateDisplayOpenFailed(
            serial, true, currentDisplayId: 4, hasReceivedFirstFrame: true, "com.coolapk.market", 10, serial, workFailedNode).Matched);

        // 2. Main Display failure (is_virtual = false) matches PhoneScreenWindow only
        var mainFailedNode = JsonNode.Parse(
            """{"type":"display_open_failed","package_name":"","user_id":0,"is_virtual":false,"error":"SurfaceControl unavailable"}""")!;
        var (matchedMain, mainErr) = StreamWindowEventMatcher.EvaluateDisplayOpenFailed(
            serial, isMeldVirtualApp: false, currentDisplayId: 0, hasReceivedFirstFrame: false, null, 0, serial, mainFailedNode);
        Assert.True(matchedMain);
        Assert.Equal("SurfaceControl unavailable", mainErr);
        Assert.False(StreamWindowEventMatcher.EvaluateDisplayOpenFailed(
            serial, isMeldVirtualApp: true, currentDisplayId: -1, hasReceivedFirstFrame: false, "com.coolapk.market", 0, serial, mainFailedNode).Matched);

        // 3. Plausible serial validation for auto-reconnect guard
        Assert.True(MeldClientController.IsPlausibleDeviceSerial("R9TX405TZDP"));
        Assert.True(MeldClientController.IsPlausibleDeviceSerial("192.168.1.50:5555"));
        Assert.True(MeldClientController.IsPlausibleDeviceSerial("adb-R9TX405TZDP._adb-tls-connect._tcp"));
        Assert.False(MeldClientController.IsPlausibleDeviceSerial(""));
        Assert.False(MeldClientController.IsPlausibleDeviceSerial("bad serial with spaces"));
    }

    [Fact]
    public void ResolveEffectivePcKeyboardMode_DetachesPhoneScreenLockscreenWhilePreservingFusionIme_AndVersionIs074()
    {
        // 1. PhoneScreen (!isVirtualApp) while deviceKeyguardLocked == true ALWAYS forces raw hardware key mode (false)
        //    so 0-9, Numpad 0-9, Backspace, and Enter unlock scrcpy-style even when PC is in Chinese Pinyin IME!
        Assert.False(AndroidStreamWindow.ResolveEffectivePcKeyboardMode(
            userImeBridgeEnabled: true, isVirtualApp: false, deviceKeyguardLocked: true));
        Assert.False(AndroidStreamWindow.ResolveEffectivePcKeyboardMode(
            userImeBridgeEnabled: false, isVirtualApp: false, deviceKeyguardLocked: true));

        // 2. PhoneScreen (!isVirtualApp) once unlocked (deviceKeyguardLocked == false) restores user preference
        Assert.True(AndroidStreamWindow.ResolveEffectivePcKeyboardMode(
            userImeBridgeEnabled: true, isVirtualApp: false, deviceKeyguardLocked: false));
        Assert.False(AndroidStreamWindow.ResolveEffectivePcKeyboardMode(
            userImeBridgeEnabled: false, isVirtualApp: false, deviceKeyguardLocked: false));

        // 3. FusionWindow (isVirtualApp == true) keeps CJK PC IME preference intact even when device Display 0 is locked
        Assert.True(AndroidStreamWindow.ResolveEffectivePcKeyboardMode(
            userImeBridgeEnabled: true, isVirtualApp: true, deviceKeyguardLocked: true));
        Assert.False(AndroidStreamWindow.ResolveEffectivePcKeyboardMode(
            userImeBridgeEnabled: false, isVirtualApp: true, deviceKeyguardLocked: true));
        Assert.True(AndroidStreamWindow.ResolveEffectivePcKeyboardMode(
            userImeBridgeEnabled: true, isVirtualApp: true, deviceKeyguardLocked: false));
        Assert.False(AndroidStreamWindow.ResolveEffectivePcKeyboardMode(
            userImeBridgeEnabled: false, isVirtualApp: true, deviceKeyguardLocked: false));

        // 4. Desktop assembly version is 0.7.4
        Assert.Equal(new Version(0, 7, 4, 0), typeof(AndroidStreamWindow).Assembly.GetName().Version);
        string? infoVer = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(AndroidStreamWindow).Assembly)
            ?.InformationalVersion;
        Assert.NotNull(infoVer);
        Assert.StartsWith("0.7.4", infoVer, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveCloseDisplayMode_CoversMainMirrorDefaultRemoveMinimizeAndPhysicalHandoff()
    {
        // 1. Main screen mirror (!isMeldVirtualApp) or unbound/zero displayId (displayId <= 0) -> null (plain close_display)
        Assert.Null(AndroidStreamWindow.ResolveCloseDisplayMode(
            isMeldVirtualApp: false, displayId: 0, handedOffToPhysicalDisplay: false, FusionCloseDisposition.RemoveTaskDefault));
        Assert.Null(AndroidStreamWindow.ResolveCloseDisplayMode(
            isMeldVirtualApp: false, displayId: 0, handedOffToPhysicalDisplay: false, FusionCloseDisposition.MinimizeKeepState));
        Assert.Null(AndroidStreamWindow.ResolveCloseDisplayMode(
            isMeldVirtualApp: false, displayId: 4, handedOffToPhysicalDisplay: false, FusionCloseDisposition.RemoveTaskDefault));
        Assert.Null(AndroidStreamWindow.ResolveCloseDisplayMode(
            isMeldVirtualApp: true, displayId: 0, handedOffToPhysicalDisplay: false, FusionCloseDisposition.RemoveTaskDefault));
        Assert.Null(AndroidStreamWindow.ResolveCloseDisplayMode(
            isMeldVirtualApp: true, displayId: -1, handedOffToPhysicalDisplay: false, FusionCloseDisposition.MinimizeKeepState));

        // 2. Normal Fusion close (✕ / Alt+F4 / taskbar close) -> "remove_task"
        Assert.Equal("remove_task", AndroidStreamWindow.ResolveCloseDisplayMode(
            isMeldVirtualApp: true, displayId: 4, handedOffToPhysicalDisplay: false, FusionCloseDisposition.RemoveTaskDefault));

        // 3. ⋯ Menu "关闭窗口并最小化程序（保留后台现场）" -> "minimize"
        Assert.Equal("minimize", AndroidStreamWindow.ResolveCloseDisplayMode(
            isMeldVirtualApp: true, displayId: 4, handedOffToPhysicalDisplay: false, FusionCloseDisposition.MinimizeKeepState));

        // 4. Physical screen handoff active -> "keep_handoff" (leaves handed-off app untouched on physical Display 0)
        Assert.Equal("keep_handoff", AndroidStreamWindow.ResolveCloseDisplayMode(
            isMeldVirtualApp: true, displayId: 4, handedOffToPhysicalDisplay: true, FusionCloseDisposition.RemoveTaskDefault));
        Assert.Equal("keep_handoff", AndroidStreamWindow.ResolveCloseDisplayMode(
            isMeldVirtualApp: true, displayId: 4, handedOffToPhysicalDisplay: true, FusionCloseDisposition.MinimizeKeepState));
    }

    [Fact]
    public void NormalizeWirelessAdbEndpoint_TrimsPrefixesAndAppendsDefaultPort5555()
    {
        Assert.Equal("192.168.234.135:5555", MeldClientController.NormalizeWirelessAdbEndpoint("192.168.234.135"));
        Assert.Equal("192.168.234.135:5555", MeldClientController.NormalizeWirelessAdbEndpoint("  192.168.234.135:5555  "));
        Assert.Equal("192.168.234.135:41923", MeldClientController.NormalizeWirelessAdbEndpoint("192.168.234.135:41923"));
        Assert.Equal("192.168.234.135:5555", MeldClientController.NormalizeWirelessAdbEndpoint("adb connect 192.168.234.135"));
        Assert.Equal("192.168.234.135:5555", MeldClientController.NormalizeWirelessAdbEndpoint("ADB CONNECT   192.168.234.135:5555"));
        Assert.Equal("10.0.0.88:5555", MeldClientController.NormalizeWirelessAdbEndpoint("adb.exe connect 10.0.0.88"));
        Assert.Equal("192.168.234.135:5555", MeldClientController.NormalizeWirelessAdbEndpoint("192.168.234.135:"));
        Assert.Equal("[fd00::1]:5555", MeldClientController.NormalizeWirelessAdbEndpoint("[fd00::1]"));
        Assert.Equal("[fd00::1]:5555", MeldClientController.NormalizeWirelessAdbEndpoint("[fd00::1]:5555"));
        Assert.Equal("", MeldClientController.NormalizeWirelessAdbEndpoint(""));
        Assert.Equal("", MeldClientController.NormalizeWirelessAdbEndpoint("   "));
    }

    [Fact]
    public void WadbHandshakeUx_DeviceCardReconnectLabels_AndPhysicalPowerRailButton_MatchV064Spec()
    {
        // 1. Exact WADB in-progress handshake status prompt
        Assert.Equal(
            "正在连接并完成 ADB 握手（首次连接请留意手机屏幕弹出的「允许调试」授权框）...",
            MainWindow.WadbConnectingHandshakeStatusText);

        // 2. Wireless ADB serial detection & device card button labels
        Assert.True(MeldClientController.IsWirelessAdbSerial("192.168.234.135:5555"));
        Assert.True(MeldClientController.IsWirelessAdbSerial("[fd00::1]:5555"));
        Assert.False(MeldClientController.IsWirelessAdbSerial("R9TX405TZDP"));
        Assert.Equal("重连设备", MainWindow.ResolveDeviceCardConnectButtonLabel("offline"));
        Assert.Equal("重连设备", MainWindow.ResolveDeviceCardConnectButtonLabel("unauthorized"));
        Assert.Equal("连接设备", MainWindow.ResolveDeviceCardConnectButtonLabel("device"));

        // 3. Unauthorized & offline error formatting surfaces clear Chinese guidance
        string unauthMsg = MeldClientController.FormatAdbConnectionError(
            "192.168.234.135:5555",
            "device unauthorized: 请在手机/平板屏幕上勾选「一律允许」并点击「允许调试」，然后再次点击连接");
        Assert.Contains("192.168.234.135:5555", unauthMsg);
        Assert.Contains("允许调试", unauthMsg);
        Assert.DoesNotContain("device unauthorized:", unauthMsg);

        string offlineFromState = MeldClientController.FormatAdbConnectionError(
            "192.168.234.189:5555",
            "wireless ADB reconnect failed for 192.168.234.189:5555",
            knownAdbState: "offline");
        Assert.Contains("offline", offlineFromState);
        Assert.Contains("192.168.234.189:5555", offlineFromState);

        // 4. Physical OLED screen power rail button follows current-state convention (Sun when ON, highlighted Moon when OFF)
        var screenOnState = AndroidStreamWindow.ResolvePhysicalPowerButtonState(phoneDisplayPowerOff: false);
        Assert.Equal(FluentIconKind.Sun, screenOnState.Icon);
        Assert.False(screenOnState.IsHighlighted);
        Assert.Equal("当前：手机物理屏幕保持亮屏（点击关闭物理屏幕省电防窥）", screenOnState.ToolTip);

        var screenOffState = AndroidStreamWindow.ResolvePhysicalPowerButtonState(phoneDisplayPowerOff: true);
        Assert.Equal(FluentIconKind.Moon, screenOffState.Icon);
        Assert.True(screenOffState.IsHighlighted);
        Assert.Equal("当前：物理屏幕已黑屏防窥（点击重新点亮手机屏幕，关窗自动恢复）", screenOffState.ToolTip);

        // 5. Lock Main Screen icon geometry & rail button state convention
        var lockGeo = Geometry.Parse(FluentTheme.GetIconGeometryData(FluentIconKind.Lock));
        Assert.NotNull(lockGeo);
        Assert.False(lockGeo.Bounds.IsEmpty);

        var unlockedRailState = AndroidStreamWindow.ResolveMainScreenLockButtonState(deviceKeyguardLocked: false);
        Assert.Equal(FluentIconKind.Lock, unlockedRailState.Icon);
        Assert.False(unlockedRailState.IsHighlighted);
        Assert.Equal("立即锁定手机物理主屏幕（不影响融合应用窗口继续使用）", unlockedRailState.ToolTip);

        var lockedRailState = AndroidStreamWindow.ResolveMainScreenLockButtonState(deviceKeyguardLocked: true);
        Assert.Equal(FluentIconKind.Lock, lockedRailState.Icon);
        Assert.True(lockedRailState.IsHighlighted);
        Assert.Equal("当前：手机主屏幕已锁定（上滑并键盘输入密码可解锁）", lockedRailState.ToolTip);
    }

    [Fact]
    public void MultiDeviceSelection_HeaderStatusDot_AutoConnect_AndFirstPageEmptyState_PreventCrossDevicePollution()
    {
        // 1. Device-scoped control message gating strictly rejects background device events
        Assert.True(MainWindow.ShouldApplyDeviceScopedUiEvent("R9TX405TZDP", "R9TX405TZDP"));
        Assert.False(MainWindow.ShouldApplyDeviceScopedUiEvent("R9TX405TZDP", "192.168.234.135:5555"));
        Assert.False(MainWindow.ShouldApplyDeviceScopedUiEvent("", "192.168.234.135:5555"));

        // 2. Header status dot always reflects SelectedSerial's nickname & connection state
        var smxConnected = MainWindow.ResolveHeaderStatusDotState(
            selectedSerial: "R9TX405TZDP",
            resolvedNickname: "SM-X210",
            isSessionActive: true,
            isDirectTcpP2p: false,
            adbState: "device",
            isScanning: false,
            isConnecting: false,
            isAutoReconnecting: false,
            failureMessage: null,
            totalKnownDeviceCount: 2,
            hasCompletedScanWithZeroDevices: false);
        Assert.Equal("● SM-X210", smxConnected.Text);
        Assert.Equal(HeaderStatusTone.Connected, smxConnected.Tone);
        Assert.Contains("SM-X210", smxConnected.ToolTip);

        var m21Connected = MainWindow.ResolveHeaderStatusDotState(
            selectedSerial: "192.168.234.135:5555",
            resolvedNickname: "M2101K9G",
            isSessionActive: true,
            isDirectTcpP2p: false,
            adbState: "device",
            isScanning: false,
            isConnecting: false,
            isAutoReconnecting: false,
            failureMessage: null,
            totalKnownDeviceCount: 2,
            hasCompletedScanWithZeroDevices: false);
        Assert.Equal("● M2101K9G", m21Connected.Text);
        Assert.Equal(HeaderStatusTone.Connected, m21Connected.Tone);

        var pendingSwitch = MainWindow.ResolveHeaderStatusDotState(
            selectedSerial: "192.168.234.135:5555",
            resolvedNickname: "M2101K9G",
            isSessionActive: false,
            isDirectTcpP2p: false,
            adbState: "device",
            isScanning: false,
            isConnecting: false,
            isAutoReconnecting: false,
            failureMessage: null,
            totalKnownDeviceCount: 2,
            hasCompletedScanWithZeroDevices: false);
        Assert.Equal("● 待连接", pendingSwitch.Text);
        Assert.Equal(HeaderStatusTone.Muted, pendingSwitch.Tone);

        var scanningDot = MainWindow.ResolveHeaderStatusDotState(
            selectedSerial: "",
            resolvedNickname: "",
            isSessionActive: false,
            isDirectTcpP2p: false,
            adbState: "",
            isScanning: true,
            isConnecting: false,
            isAutoReconnecting: false,
            failureMessage: null,
            totalKnownDeviceCount: 0,
            hasCompletedScanWithZeroDevices: false);
        Assert.Equal("● 正在扫描...", scanningDot.Text);
        Assert.Equal(HeaderStatusTone.Progress, scanningDot.Tone);

        var zeroDetectedDot = MainWindow.ResolveHeaderStatusDotState(
            selectedSerial: "",
            resolvedNickname: "",
            isSessionActive: false,
            isDirectTcpP2p: false,
            adbState: "",
            isScanning: false,
            isConnecting: false,
            isAutoReconnecting: false,
            failureMessage: null,
            totalKnownDeviceCount: 0,
            hasCompletedScanWithZeroDevices: true);
        Assert.Equal("● 未检测到设备", zeroDetectedDot.Text);
        Assert.Equal(HeaderStatusTone.Muted, zeroDetectedDot.Tone);

        var unauthDot = MainWindow.ResolveHeaderStatusDotState(
            selectedSerial: "R9TX405TZDP",
            resolvedNickname: "SM-X210",
            isSessionActive: false,
            isDirectTcpP2p: false,
            adbState: "unauthorized",
            isScanning: false,
            isConnecting: false,
            isAutoReconnecting: false,
            failureMessage: null,
            totalKnownDeviceCount: 1,
            hasCompletedScanWithZeroDevices: false);
        Assert.Equal("● 等待手机授权", unauthDot.Text);
        Assert.Equal(HeaderStatusTone.Warning, unauthDot.Tone);

        // 3. Auto-connect on dropdown switch connects online USB & wireless devices while skipping active/offline/unauthorized
        Assert.True(MainWindow.ShouldAutoConnectSelectedDevice("R9TX405TZDP", isSessionActive: false, isConnecting: false, adbState: "device", hasActiveFailureStatus: false));
        Assert.True(MainWindow.ShouldAutoConnectSelectedDevice("192.168.234.135:5555", isSessionActive: false, isConnecting: false, adbState: "", hasActiveFailureStatus: false));
        Assert.False(MainWindow.ShouldAutoConnectSelectedDevice("192.168.234.135:5555", isSessionActive: false, isConnecting: false, adbState: "", hasActiveFailureStatus: true));
        Assert.False(MainWindow.ShouldAutoConnectSelectedDevice("R9TX405TZDP", isSessionActive: true, isConnecting: false, adbState: "device", hasActiveFailureStatus: false));
        Assert.False(MainWindow.ShouldAutoConnectSelectedDevice("R9TX405TZDP", isSessionActive: false, isConnecting: false, adbState: "unauthorized", hasActiveFailureStatus: false));
        Assert.False(MainWindow.ShouldAutoConnectSelectedDevice("192.168.234.135:5555", isSessionActive: false, isConnecting: false, adbState: "offline", hasActiveFailureStatus: false));

        // 4. First-page empty/loading card states
        Assert.Equal(
            AppsEmptyStateKind.Hidden,
            MainWindow.ResolveAppsEmptyStateKind(80, "R9TX405TZDP", isSelectedSessionActive: true, isSelectedAppsLoading: false, searchQuery: ""));
        Assert.Equal(
            AppsEmptyStateKind.LoadingApps,
            MainWindow.ResolveAppsEmptyStateKind(0, "192.168.234.135:5555", isSelectedSessionActive: true, isSelectedAppsLoading: true, searchQuery: ""));
        Assert.Equal(
            AppsEmptyStateKind.DisconnectedGuide,
            MainWindow.ResolveAppsEmptyStateKind(0, "", isSelectedSessionActive: false, isSelectedAppsLoading: false, searchQuery: ""));
        Assert.Equal(
            AppsEmptyStateKind.DisconnectedGuide,
            MainWindow.ResolveAppsEmptyStateKind(0, "R9TX405TZDP", isSelectedSessionActive: false, isSelectedAppsLoading: false, searchQuery: ""));
        Assert.Equal(
            AppsEmptyStateKind.NoSearchMatch,
            MainWindow.ResolveAppsEmptyStateKind(0, "R9TX405TZDP", isSelectedSessionActive: true, isSelectedAppsLoading: false, searchQuery: "nonexistent_query"));

        // 5. Search input clear ("✕") button & watermark toggle on STA thread
        Exception? staEx = null;
        var staThread = new Thread(() =>
        {
            try
            {
                var box = new System.Windows.Controls.TextBox();
                var grid = FluentTheme.CreateSearchInputBox(box, "搜索应用...");
                var clearBtn = grid.Children.OfType<System.Windows.Controls.Button>().Single(b => b.Name == "PART_SearchClearButton");
                var watermark = grid.Children.OfType<System.Windows.Controls.TextBlock>().Single(t => t.Name == "PART_SearchWatermark");

                Assert.Equal(System.Windows.Visibility.Collapsed, clearBtn.Visibility);
                Assert.Equal(System.Windows.Visibility.Visible, watermark.Visibility);

                box.Text = "weixin";
                Assert.Equal(System.Windows.Visibility.Visible, clearBtn.Visibility);
                Assert.Equal(System.Windows.Visibility.Collapsed, watermark.Visibility);

                clearBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Equal("", box.Text);
                Assert.Equal(System.Windows.Visibility.Collapsed, clearBtn.Visibility);
                Assert.Equal(System.Windows.Visibility.Visible, watermark.Visibility);
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();
        Assert.Null(staEx);
    }

    [Fact]
    public void DeviceTelemetryState_MultiDeviceIsolation_ControlParsing_AndFluentVectorIcons_MatchV073Spec()
    {
        // 1. Default parameterless struct constructor sets BatteryLevel = -1 and HasData = false
        var emptyState = new DeviceTelemetryState();
        Assert.Equal(-1, emptyState.BatteryLevel);
        Assert.False(emptyState.BatteryCharging);
        Assert.False(emptyState.ScreenOn);
        Assert.False(emptyState.KeyguardLocked);
        Assert.False(emptyState.HasData);

        // 2. Crisp vector geometries exist and parse cleanly for Sun, Moon, Lock, Unlock, Bolt, Battery, BatteryCharging
        foreach (var kind in new[]
        {
            FluentIconKind.Sun,
            FluentIconKind.Moon,
            FluentIconKind.Lock,
            FluentIconKind.Unlock,
            FluentIconKind.Bolt,
            FluentIconKind.Battery,
            FluentIconKind.BatteryCharging
        })
        {
            var geo = Geometry.Parse(FluentTheme.GetIconGeometryData(kind));
            Assert.NotNull(geo);
            Assert.False(geo.Bounds.IsEmpty);
        }

        // 3. Per-serial telemetry tracking in MeldClientController strictly isolates SM-X210 and M2101K9G
        string smxSerial = $"TEST_SMX210_{Guid.NewGuid():N}";
        string m21Serial = $"TEST_M2101K9G_{Guid.NewGuid():N}";
        var events = new List<(string Serial, DeviceTelemetryState State)>();
        void OnTelemetry(string ser, DeviceTelemetryState st)
        {
            if (ser == smxSerial || ser == m21Serial) events.Add((ser, st));
        }

        MeldClientController.Instance.DeviceTelemetryUpdated += OnTelemetry;
        try
        {
            // Initial lookup before any packet returns BatteryLevel = -1, HasData = false
            Assert.Equal(new DeviceTelemetryState(), MeldClientController.Instance.GetDeviceTelemetry(smxSerial));

            // device_hello WITH telemetry fields populates SM-X210
            Assert.True(MeldClientController.Instance.ProcessTelemetryControlNode(
                smxSerial,
                JsonNode.Parse("""{"type":"device_hello","model":"SM-X210","battery_level":73,"battery_charging":false,"screen_on":true,"keyguard_locked":false}""")!));
            Assert.Equal(
                new DeviceTelemetryState(73, false, true, false, true),
                MeldClientController.Instance.GetDeviceTelemetry(smxSerial));

            // device_telemetry_changed populates M2101K9G independently without mutating SM-X210
            Assert.True(MeldClientController.Instance.ProcessTelemetryControlNode(
                m21Serial,
                JsonNode.Parse("""{"type":"device_telemetry_changed","battery_level":86,"battery_charging":true,"screen_on":false,"keyguard_locked":true}""")!));
            Assert.Equal(
                new DeviceTelemetryState(86, true, false, true, true),
                MeldClientController.Instance.GetDeviceTelemetry(m21Serial));
            Assert.Equal(
                new DeviceTelemetryState(73, false, true, false, true),
                MeldClientController.Instance.GetDeviceTelemetry(smxSerial));

            // display_power_changed on display_id == 0 updates ScreenOn; display_id == 4 (Fusion VD) is ignored
            Assert.False(MeldClientController.Instance.ProcessTelemetryControlNode(
                smxSerial,
                JsonNode.Parse("""{"type":"display_power_changed","display_id":4,"power_on":false}""")!));
            Assert.True(MeldClientController.Instance.GetDeviceTelemetry(smxSerial).ScreenOn);

            Assert.True(MeldClientController.Instance.ProcessTelemetryControlNode(
                smxSerial,
                JsonNode.Parse("""{"type":"display_power_changed","display_id":0,"power_on":false}""")!));
            Assert.False(MeldClientController.Instance.GetDeviceTelemetry(smxSerial).ScreenOn);

            // keyguard_state_changed on display_id == 0 updates KeyguardLocked; display_id == 4 is ignored
            Assert.False(MeldClientController.Instance.ProcessTelemetryControlNode(
                smxSerial,
                JsonNode.Parse("""{"type":"keyguard_state_changed","display_id":4,"locked":true}""")!));
            Assert.False(MeldClientController.Instance.GetDeviceTelemetry(smxSerial).KeyguardLocked);

            Assert.True(MeldClientController.Instance.ProcessTelemetryControlNode(
                smxSerial,
                JsonNode.Parse("""{"type":"keyguard_state_changed","display_id":0,"locked":true}""")!));
            Assert.True(MeldClientController.Instance.GetDeviceTelemetry(smxSerial).KeyguardLocked);

            // M2101K9G remains untouched at (86%, charging=true, screenOn=false, locked=true)
            Assert.Equal(
                new DeviceTelemetryState(86, true, false, true, true),
                MeldClientController.Instance.GetDeviceTelemetry(m21Serial));

            // session_disconnected marks HasData = false for SM-X210 only
            Assert.True(MeldClientController.Instance.ProcessTelemetryControlNode(
                smxSerial,
                JsonNode.Parse("""{"type":"session_disconnected","reason":"USB unplugged"}""")!));
            Assert.False(MeldClientController.Instance.GetDeviceTelemetry(smxSerial).HasData);
            Assert.True(MeldClientController.Instance.GetDeviceTelemetry(m21Serial).HasData);
            Assert.Equal(5, events.Count);
        }
        finally
        {
            MeldClientController.Instance.DeviceTelemetryUpdated -= OnTelemetry;
            MeldClientController.Instance.ClearDeviceTelemetry(smxSerial);
            MeldClientController.Instance.ClearDeviceTelemetry(m21Serial);
        }
    }

    [Fact]
    public void HomepageTelemetryBarFormatting_And_ScreenLockActionRouting_CoverAllStates()
    {
        // 1. Disconnected or empty serial hides the 3-pill strip
        var hiddenNoSerial = MainWindow.ResolveDeviceTelemetryBarSpec("", isSessionActive: true, new DeviceTelemetryState(80, false, true, false, true));
        Assert.False(hiddenNoSerial.IsVisible);
        var hiddenInactive = MainWindow.ResolveDeviceTelemetryBarSpec("R9TX405TZDP", isSessionActive: false, new DeviceTelemetryState(80, false, true, false, true));
        Assert.False(hiddenInactive.IsVisible);

        // 2. Active session before battery telemetry arrives shows "电量 --%"
        var pendingTelemetry = MainWindow.ResolveDeviceTelemetryBarSpec("R9TX405TZDP", isSessionActive: true, new DeviceTelemetryState());
        Assert.True(pendingTelemetry.IsVisible);
        Assert.Equal("电量 --%", pendingTelemetry.BatteryPill.Text);
        Assert.Equal(FluentIconKind.Battery, pendingTelemetry.BatteryPill.Icon);
        Assert.Equal(TelemetryPillTone.Neutral, pendingTelemetry.BatteryPill.Tone);

        // 3. SM-X210: Screen ON + Unlocked + 73% discharging
        var smxState = new DeviceTelemetryState(BatteryLevel: 73, BatteryCharging: false, ScreenOn: true, KeyguardLocked: false, HasData: true);
        var smxBar = MainWindow.ResolveDeviceTelemetryBarSpec("R9TX405TZDP", isSessionActive: true, smxState);
        Assert.True(smxBar.IsVisible);
        Assert.Equal(FluentIconKind.Sun, smxBar.ScreenPill.Icon);
        Assert.Equal("屏幕开启", smxBar.ScreenPill.Text);
        Assert.Equal(TelemetryPillTone.ScreenAwakeAmber, smxBar.ScreenPill.Tone);
        Assert.Equal("手机物理屏幕当前已亮起 · 点击关闭物理屏幕（保护 OLED / 省电防窥）", smxBar.ScreenPill.ToolTip);

        Assert.Equal(FluentIconKind.Unlock, smxBar.LockPill.Icon);
        Assert.Equal("已解锁", smxBar.LockPill.Text);
        Assert.Equal(TelemetryPillTone.UnlockedEmerald, smxBar.LockPill.Tone);
        Assert.Equal("设备主屏幕当前已解锁 · 点击立即锁定物理主屏幕（融合应用可继续独立使用）", smxBar.LockPill.ToolTip);

        Assert.Equal(FluentIconKind.Battery, smxBar.BatteryPill.Icon);
        Assert.Equal("73% 电量", smxBar.BatteryPill.Text);
        Assert.Equal(TelemetryPillTone.Neutral, smxBar.BatteryPill.Tone);
        Assert.Equal("电池电量 73%（未充电）", smxBar.BatteryPill.ToolTip);

        // 4. M2101K9G: Screen OFF + Locked + 86% charging
        var m21State = new DeviceTelemetryState(BatteryLevel: 86, BatteryCharging: true, ScreenOn: false, KeyguardLocked: true, HasData: true);
        var m21Bar = MainWindow.ResolveDeviceTelemetryBarSpec("192.168.234.135:5555", isSessionActive: true, m21State);
        Assert.True(m21Bar.IsVisible);
        Assert.Equal(FluentIconKind.Moon, m21Bar.ScreenPill.Icon);
        Assert.Equal("屏幕已关", m21Bar.ScreenPill.Text);
        Assert.Equal(TelemetryPillTone.ScreenOffAccent, m21Bar.ScreenPill.Tone);
        Assert.Equal("手机物理屏幕当前已关闭（OLED 护屏省电中）· 点击点亮手机屏幕", m21Bar.ScreenPill.ToolTip);

        Assert.Equal(FluentIconKind.Lock, m21Bar.LockPill.Icon);
        Assert.Equal("已锁屏", m21Bar.LockPill.Text);
        Assert.Equal(TelemetryPillTone.LockedAmber, m21Bar.LockPill.Tone);
        Assert.Equal("设备主屏幕当前已锁屏 · 点击唤醒解锁（若设有锁屏密码将自动打开主屏供键盘输入密码）", m21Bar.LockPill.ToolTip);

        Assert.Equal(FluentIconKind.Bolt, m21Bar.BatteryPill.Icon);
        Assert.Equal("86% 充电", m21Bar.BatteryPill.Text);
        Assert.Equal(TelemetryPillTone.ChargingEmerald, m21Bar.BatteryPill.Tone);
        Assert.Equal("电池电量 86%（正在充电）", m21Bar.BatteryPill.ToolTip);

        // 5. Low battery (<= 20%, not charging) switches to coral-red warning tone
        var lowBattBar = MainWindow.ResolveDeviceTelemetryBarSpec(
            "R9TX405TZDP",
            isSessionActive: true,
            new DeviceTelemetryState(BatteryLevel: 18, BatteryCharging: false, ScreenOn: true, KeyguardLocked: false, HasData: true));
        Assert.Equal("18% 电量", lowBattBar.BatteryPill.Text);
        Assert.Equal(TelemetryPillTone.BatteryLowRed, lowBattBar.BatteryPill.Tone);
        Assert.Equal("电池电量 18%（未充电）", lowBattBar.BatteryPill.ToolTip);

        // 6. Screen toggle & Lock/Unlock pill action routing + 260ms secure PIN bouncer fallback
        Assert.False(MainWindow.ResolveNextScreenAwakeTarget(smxState)); // ScreenOn=true -> target awake=false
        Assert.True(MainWindow.ResolveNextScreenAwakeTarget(m21State));  // ScreenOn=false -> target awake=true

        Assert.Equal(LockPillClickAction.None, MainWindow.ResolveLockPillClickAction(isSessionActive: false, m21State));
        Assert.Equal(LockPillClickAction.LockMainDisplay, MainWindow.ResolveLockPillClickAction(isSessionActive: true, smxState));
        Assert.Equal(LockPillClickAction.UnlockMainDisplayWithBouncerFallback, MainWindow.ResolveLockPillClickAction(isSessionActive: true, m21State));

        // Still locked after 260ms on active selected device -> auto-opens PhoneScreenWindow for PIN keyboard entry
        Assert.True(MainWindow.ShouldOpenMainScreenAfterUnlockAttempt(
            "192.168.234.135:5555", "192.168.234.135:5555", isSessionActive: true, m21State));
        // Unlocked within 260ms (swipe-only / Smart Lock) -> does NOT open PhoneScreenWindow
        Assert.False(MainWindow.ShouldOpenMainScreenAfterUnlockAttempt(
            "192.168.234.135:5555", "192.168.234.135:5555", isSessionActive: true, m21State with { KeyguardLocked = false }));
        // User switched selected device during 260ms delay -> does NOT hijack focus for background device
        Assert.False(MainWindow.ShouldOpenMainScreenAfterUnlockAttempt(
            "R9TX405TZDP", "192.168.234.135:5555", isSessionActive: true, m21State));
        // Session dropped during 260ms delay -> does NOT open disconnected stream window
        Assert.False(MainWindow.ShouldOpenMainScreenAfterUnlockAttempt(
            "192.168.234.135:5555", "192.168.234.135:5555", isSessionActive: false, m21State));
    }

    [Fact]
    public void MeldPreferences_DeviceHistory_PreservesModelsEnforces5MinZeroChurnGuardAndClearsOfflineEntries()
    {
        string tempPref = Path.Combine(Path.GetTempPath(), $"openmeld_devhist_{Guid.NewGuid():N}.json");
        try
        {
            using var prefs = new MeldPreferences(tempPref, debounceMs: 5000);
            const long t0 = 1_700_000_000_000L;

            // 1. Rejects blank or implausible serials with ZERO disk writes
            prefs.UpsertDeviceHistory("", "Bad", "usb", t0);
            prefs.UpsertDeviceHistory("   ", "Bad", "usb", t0);
            prefs.UpsertDeviceHistory("bad serial with spaces", "Bad", "usb", t0);
            Assert.Empty(prefs.GetDeviceHistory());
            Assert.False(prefs.HasPendingChanges);
            Assert.Equal(0, prefs.DiskWriteCount);

            // 2. Upsert wireless Mi MIX 2S: persists cleanly in 1 flush
            prefs.UpsertDeviceHistory("192.168.234.226:5555", "Mi MIX 2S", null, t0);
            Assert.True(prefs.FlushIfDirty());
            Assert.Equal(1, prefs.DiskWriteCount);

            var h1 = prefs.GetDeviceHistory();
            Assert.Single(h1);
            Assert.Equal("192.168.234.226:5555", h1[0].Serial);
            Assert.Equal("Mi MIX 2S", h1[0].Model);
            Assert.Equal("wifi", h1[0].TransportType);
            Assert.Equal(t0, h1[0].LastSeenUnixMs);

            // 3. 5-Minute Zero-Disk-Write Churn Guard + Model-Name Preservation:
            //    Bare IP, blank model, underscored adb model, or case-varied IPv4/IPv6 within < 300_000ms perform ZERO disk writes!
            prefs.UpsertDeviceHistory("192.168.234.226:5555", null, null, t0 + 45_000L);
            prefs.UpsertDeviceHistory("192.168.234.226:5555", "192.168.234.226:5555", "wifi", t0 + 120_000L);
            prefs.UpsertDeviceHistory("192.168.234.226:5555", "Mi_MIX_2S", "WIFI", t0 + 299_999L);
            Assert.False(prefs.HasPendingChanges);
            Assert.False(prefs.FlushIfDirty());
            Assert.Equal(1, prefs.DiskWriteCount);
            Assert.Equal("Mi MIX 2S", prefs.GetDeviceHistory()[0].Model);
            Assert.Equal(t0, prefs.GetDeviceHistory()[0].LastSeenUnixMs);

            // 4. After >= 5 minutes (300_000ms), LastSeenUnixMs refreshes while still preserving real model over bare IP
            prefs.UpsertDeviceHistory("192.168.234.226:5555", "192.168.234.226:5555", null, t0 + 300_000L);
            Assert.True(prefs.HasPendingChanges);
            Assert.True(prefs.FlushIfDirty());
            Assert.Equal(2, prefs.DiskWriteCount);
            Assert.Equal("Mi MIX 2S", prefs.GetDeviceHistory()[0].Model);
            Assert.Equal(t0 + 300_000L, prefs.GetDeviceHistory()[0].LastSeenUnixMs);

            // 5. Adding USB SM_X210 & wireless M2101K9G sorts descending by LastSeenUnixMs, and reconnecting Mi MIX 2S moves it back to index 0
            prefs.UpsertDeviceHistory("R9TX405TZDP", "SM_X210", null, t0 + 310_000L);
            prefs.UpsertDeviceHistory("192.168.111.102:5555", "M2101K9G", "wifi", t0 + 320_000L);
            var h3 = prefs.GetDeviceHistory();
            Assert.Equal(3, h3.Count);
            Assert.Equal("192.168.111.102:5555", h3[0].Serial);
            Assert.Equal("R9TX405TZDP", h3[1].Serial);
            Assert.Equal("SM-X210", h3[1].Model);
            Assert.Equal("usb", h3[1].TransportType);
            Assert.Equal("192.168.234.226:5555", h3[2].Serial);

            // Re-upserting non-top entry within 5 minutes promotes it to index 0 immediately
            prefs.UpsertDeviceHistory("192.168.234.226:5555", null, null, t0 + 330_000L);
            Assert.Equal("192.168.234.226:5555", prefs.GetDeviceHistory()[0].Serial);
            Assert.Equal("Mi MIX 2S", prefs.GetDeviceHistory()[0].Model);
            Assert.True(prefs.FlushIfDirty());
            Assert.Equal(3, prefs.DiskWriteCount);

            // 6. Reload round-trip preserves exact order and metadata
            using (var reloaded = new MeldPreferences(tempPref, debounceMs: 5000))
            {
                var rh = reloaded.GetDeviceHistory();
                Assert.Equal(3, rh.Count);
                Assert.Equal("192.168.234.226:5555", rh[0].Serial);
                Assert.Equal("Mi MIX 2S", rh[0].Model);
                Assert.Equal("192.168.111.102:5555", rh[1].Serial);
                Assert.Equal("R9TX405TZDP", rh[2].Serial);
            }

            // 7. Single removal & ClearOfflineDeviceHistory
            Assert.False(prefs.RemoveDeviceHistory("NON_EXISTENT_SER"));
            Assert.False(prefs.HasPendingChanges);

            Assert.True(prefs.RemoveDeviceHistory("192.168.111.102:5555"));
            Assert.Equal(2, prefs.GetDeviceHistory().Count);

            // Keep R9TX405TZDP online, clear offline 192.168.234.226:5555
            int cleared = prefs.ClearOfflineDeviceHistory(new HashSet<string> { "R9TX405TZDP" });
            Assert.Equal(1, cleared);
            Assert.Single(prefs.GetDeviceHistory());
            Assert.Equal("R9TX405TZDP", prefs.GetDeviceHistory()[0].Serial);

            // Calling ClearOfflineDeviceHistory again when no offline entries remain performs 0 mutations
            prefs.FlushIfDirty();
            long writesBeforeNoopClear = prefs.DiskWriteCount;
            Assert.Equal(0, prefs.ClearOfflineDeviceHistory(new HashSet<string> { "R9TX405TZDP" }));
            Assert.False(prefs.FlushIfDirty());
            Assert.Equal(writesBeforeNoopClear, prefs.DiskWriteCount);

            // 8. Cap at 32 entries sorted descending by LastSeenUnixMs
            for (int i = 0; i < 40; i++)
            {
                prefs.UpsertDeviceHistory($"10.0.0.{i + 1}:5555", $"Phone-{i + 1}", "wifi", t0 + 400_000L + i * 1000L);
            }
            var capped = prefs.GetDeviceHistory();
            Assert.Equal(32, capped.Count);
            Assert.Equal("10.0.0.40:5555", capped[0].Serial);
            Assert.Equal("10.0.0.9:5555", capped[^1].Serial);
        }
        finally
        {
            if (File.Exists(tempPref)) File.Delete(tempPref);
        }
    }

    [Fact]
    public void FluentIconHistory_And_DeviceHistoryMenuLabels_RenderCleanly()
    {
        // 1. FluentIconKind.History pure-vector geometry parses cleanly with non-empty 16x16 bounds
        string historyData = FluentTheme.GetIconGeometryData(FluentIconKind.History);
        Assert.False(string.IsNullOrWhiteSpace(historyData));
        var historyGeo = Geometry.Parse(historyData);
        Assert.NotNull(historyGeo);
        Assert.False(historyGeo.Bounds.IsEmpty);

        // Render FluentTheme.Icon(FluentIconKind.History) on STA thread
        Exception? staEx = null;
        var staThread = new Thread(() =>
        {
            try
            {
                var iconElem = FluentTheme.Icon(FluentIconKind.History, 11.5);
                Assert.NotNull(iconElem);
                var labelElem = FluentTheme.IconLabel(FluentIconKind.History, "历史设备", 11.5, gap: 3.0, fontSize: 11.2);
                Assert.Equal(2, labelElem.Children.Count);
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();
        Assert.Null(staEx);

        // 2. Menu item labels & gesture texts for online, offline wireless, and offline USB entries
        var mixEntry = new DeviceHistoryEntry("192.168.234.226:5555", "Mi MIX 2S", "wifi", 1_700_000_000_000L);
        var offlineWifiLabels = MainWindow.FormatDeviceHistoryMenuLabels(mixEntry, "Mi MIX 2S", isOnline: false);
        Assert.Equal("Mi MIX 2S (192.168.234.226:5555)", offlineWifiLabels.Header);
        Assert.Equal("↻ 无线重连", offlineWifiLabels.GestureText);

        var onlineWifiLabels = MainWindow.FormatDeviceHistoryMenuLabels(mixEntry, "Mi MIX 2S", isOnline: true);
        Assert.Equal("Mi MIX 2S (192.168.234.226:5555)", onlineWifiLabels.Header);
        Assert.Equal("● 在线 · 切换", onlineWifiLabels.GestureText);

        var bareIpEntry = new DeviceHistoryEntry("192.168.111.102:5555", "192.168.111.102:5555", "wifi", 1_700_000_000_000L);
        var bareIpLabels = MainWindow.FormatDeviceHistoryMenuLabels(bareIpEntry, "192.168.111.102:5555", isOnline: false);
        Assert.Equal("192.168.111.102:5555", bareIpLabels.Header);
        Assert.Equal("↻ 无线重连", bareIpLabels.GestureText);

        var usbEntry = new DeviceHistoryEntry("R9TX405TZDP", "SM-X210", "usb", 1_700_000_000_000L);
        var offlineUsbLabels = MainWindow.FormatDeviceHistoryMenuLabels(usbEntry, "SM-X210", isOnline: false);
        Assert.Equal("SM-X210 (R9TX405TZDP)", offlineUsbLabels.Header);
        Assert.Equal("USB 离线", offlineUsbLabels.GestureText);
    }
}
