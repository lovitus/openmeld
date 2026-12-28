using System.IO;
using System.Text;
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
}
