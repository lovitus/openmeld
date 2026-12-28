using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows.Media;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;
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
    public void MirrorViewport_ForWindow_MatchesAndroMeldFormulaAndCapsAt1600()
    {
        // Default 323.08 x 700 DIP @ 125% DPI scale -> 403.85 x 875 physical px
        var vp1 = MirrorViewport.ForWindow(403.85, 875.0, rasterizationScale: 1.25, zoom: 1.0, sessionMaxSize: 1600);
        Assert.Equal(404, vp1.Width);
        Assert.Equal(874, vp1.Height); // 875 & -2 == 874 (even macroblock-friendly)
        Assert.Equal(160, vp1.DensityDpi); // 160 * 1.25 * 0.8 * 1.0 = 160

        // Oversized window 2400 x 1500 @ 150% scale -> scales both pixels & DPI proportionally so dp geometry stays invariant
        var vp2 = MirrorViewport.ForWindow(2400.0, 1500.0, rasterizationScale: 1.5, zoom: 1.0, sessionMaxSize: 1600);
        Assert.Equal(1600, vp2.Width);
        Assert.Equal(1000, vp2.Height);
        // baseDpi = 160 * 1.5 * 0.8 = 192; scaled by 1600/2400 (2/3) = 128
        Assert.Equal(128, vp2.DensityDpi);

        // Tiny window clamps to MinimumSide = 240 (even) and baseDpi clamps >= 120
        var vpMin = MirrorViewport.ForWindow(100.0, 120.0, rasterizationScale: 1.0, zoom: 0.5, sessionMaxSize: 1600);
        Assert.Equal(240, vpMin.Width);
        Assert.Equal(240, vpMin.Height);
        Assert.Equal(120, vpMin.DensityDpi);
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
}
