using System.IO;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace OpenMeld.Desktop.Services;

/// <summary>
/// Manages Windows 10 (2004+) & Windows 11 native Bluetooth Hands-Free Profile (HFP) / A2DP
/// voice call routing via WinRT AudioPlaybackConnection (same underlying mechanism as Microsoft Phone Link),
/// plus optional local WAV call recording.
/// </summary>
public sealed class BluetoothPhoneCallService : IDisposable
{
    private readonly Dictionary<string, AudioPlaybackConnection> _openConnections = new();
    private FileStream? _recordingStream;
    private BinaryWriter? _recordingWriter;
    private uint _recordedBytes;
    private readonly object _recLock = new();

    public string ActiveBluetoothDeviceName { get; private set; } = "未连接蓝牙语音网关";
    public bool IsBluetoothAudioConnected => _openConnections.Values.Any(c => c.State == AudioPlaybackConnectionState.Opened);
    public bool IsRecordingCall { get; private set; }
    public string? LastSavedRecordingPath { get; private set; }

    public async Task<List<(string Id, string Name)>> ListPairedBluetoothPhonesAsync()
    {
        var list = new List<(string Id, string Name)>();
        try
        {
            string selector = AudioPlaybackConnection.GetDeviceSelector();
            DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(selector);
            foreach (var dev in devices)
            {
                list.Add((dev.Id, string.IsNullOrWhiteSpace(dev.Name) ? dev.Id : dev.Name));
            }
        }
        catch
        {
            // Bluetooth radio off or absent on workstation
        }
        return list;
    }

    public async Task<(bool Ok, string Message)> ConnectBluetoothHandsFreeAsync(string? preferredNameFilter = null)
    {
        try
        {
            var devices = await ListPairedBluetoothPhonesAsync();
            if (devices.Count == 0)
            {
                return (false, "未找到已配对的蓝牙手机。请先在 Windows 设置 -> 蓝牙和其他设备中与手机配对一次，即可启用电脑双向通话语音。");
            }

            var chosen = devices.FirstOrDefault(d =>
                !string.IsNullOrEmpty(preferredNameFilter) &&
                d.Name.Contains(preferredNameFilter, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(chosen.Id))
            {
                chosen = devices[0];
            }

            if (!_openConnections.TryGetValue(chosen.Id, out var conn))
            {
                conn = AudioPlaybackConnection.TryCreateFromId(chosen.Id);
                if (conn == null)
                {
                    return (false, $"系统拒绝为 {chosen.Name} 创建蓝牙音频网关连接。");
                }
                await conn.StartAsync();
                _openConnections[chosen.Id] = conn;
            }

            var openRes = await conn.OpenAsync();
            if (openRes.Status == AudioPlaybackConnectionOpenResultStatus.Success)
            {
                ActiveBluetoothDeviceName = chosen.Name;
                return (true, $"已连通蓝牙语音网关：{chosen.Name}（通话声音已接管至电脑麦克风/扬声器）");
            }

            return (false, $"蓝牙音频网关打开状态：{openRes.Status}（请确认手机蓝牙处于开启状态）");
        }
        catch (Exception ex)
        {
            return (false, $"蓝牙语音连接异常：{ex.Message}");
        }
    }

    public void StartCallRecording(string phoneNumber, uint sampleRate = 48000, ushort channels = 2)
    {
        lock (_recLock)
        {
            StopCallRecording();
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "OpenMeld",
                "CallRecordings");
            Directory.CreateDirectory(dir);
            string safeNum = string.Concat((phoneNumber ?? "call").Where(char.IsLetterOrDigit));
            if (string.IsNullOrEmpty(safeNum)) safeNum = "unknown";
            string file = Path.Combine(dir, $"Call_{safeNum}_{DateTime.Now:yyyyMMdd_HHmmss}.wav");

            _recordingStream = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read);
            _recordingWriter = new BinaryWriter(_recordingStream);
            _recordedBytes = 0;

            // Write 44-byte RIFF WAV header placeholder
            WriteWavHeader(_recordingWriter, sampleRate, channels, 0);
            IsRecordingCall = true;
            LastSavedRecordingPath = file;
        }
    }

    public void AppendCallAudioPcm16(ReadOnlySpan<byte> pcm)
    {
        lock (_recLock)
        {
            if (!IsRecordingCall || _recordingWriter == null) return;
            _recordingWriter.Write(pcm);
            _recordedBytes += (uint)pcm.Length;
        }
    }

    public string? StopCallRecording()
    {
        lock (_recLock)
        {
            if (!IsRecordingCall || _recordingStream == null || _recordingWriter == null)
            {
                IsRecordingCall = false;
                return null;
            }
            try
            {
                _recordingStream.Seek(0, SeekOrigin.Begin);
                WriteWavHeader(_recordingWriter, 48000, 2, _recordedBytes);
                _recordingWriter.Flush();
                _recordingWriter.Dispose();
                _recordingStream.Dispose();
            }
            catch { }
            _recordingWriter = null;
            _recordingStream = null;
            IsRecordingCall = false;
            return LastSavedRecordingPath;
        }
    }

    private static void WriteWavHeader(BinaryWriter bw, uint sampleRate, ushort channels, uint dataSize)
    {
        ushort bitsPerSample = 16;
        uint byteRate = sampleRate * channels * (bitsPerSample / 8u);
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8u));

        bw.Write("RIFF"u8);
        bw.Write(36u + dataSize);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16u);
        bw.Write((ushort)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write("data"u8);
        bw.Write(dataSize);
    }

    public void Dispose()
    {
        StopCallRecording();
        foreach (var c in _openConnections.Values)
        {
            try { c.Dispose(); } catch { }
        }
        _openConnections.Clear();
    }
}
