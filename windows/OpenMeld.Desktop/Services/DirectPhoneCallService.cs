using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using OpenMeld.Desktop.Interop;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace OpenMeld.Desktop.Services;

/// <summary>
/// Mixes 16 kHz mono PCM16 downlink + uplink with 1-second skew tolerance and 56-bar amplitude envelope.
/// </summary>
public sealed class CallRecordingMixer
{
    public const int EnvelopeBars = 56;
    private const int InitialStride = 800;
    private const int MaximumLead = 16000;

    private readonly object _gate = new();
    private readonly Action<short[]> _mixedSink;
    private readonly Queue<short> _downlink = new();
    private readonly Queue<short> _uplink = new();
    private readonly double[] _envelope = new double[EnvelopeBars];
    private int _cursor;
    private int _fill;
    private int _stride = InitialStride;
    private bool _finished;

    public CallRecordingMixer(Action<short[]> mixedSink)
    {
        _mixedSink = mixedSink;
    }

    public void AppendDownlink(ReadOnlySpan<byte> pcm) => Append(_downlink, pcm);

    public void AppendUplink(ReadOnlySpan<byte> pcm) => Append(_uplink, pcm);

    public float[] Finish()
    {
        lock (_gate)
        {
            Drain(padding: true);
            _finished = true;
            return ResampledEnvelope();
        }
    }

    private void Append(Queue<short> queue, ReadOnlySpan<byte> pcm)
    {
        lock (_gate)
        {
            if (_finished) return;
            for (int i = 0; i + 1 < pcm.Length; i += 2)
            {
                queue.Enqueue(BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(i)));
            }
            Drain(padding: false);
        }
    }

    private void Drain(bool padding)
    {
        int maxCount = Math.Max(_downlink.Count, _uplink.Count);
        int count = padding
            ? maxCount
            : Math.Max(Math.Min(_downlink.Count, _uplink.Count), maxCount - MaximumLead);
        if (count <= 0) return;

        short[] mixed = new short[count];
        for (int i = 0; i < count; i++)
        {
            int d = _downlink.Count > 0 ? _downlink.Dequeue() : 0;
            int u = _uplink.Count > 0 ? _uplink.Dequeue() : 0;
            mixed[i] = (short)Math.Clamp(d + u, -32768, 32767);
            Accumulate(mixed[i]);
        }
        _mixedSink(mixed);
    }

    private void Accumulate(short sample)
    {
        _envelope[_cursor] += Math.Abs((int)sample) / 32767.0;
        if (++_fill < _stride) return;
        _envelope[_cursor] /= _stride;
        _fill = 0;
        if (++_cursor >= EnvelopeBars)
        {
            for (int i = 0; i < EnvelopeBars / 2; i++)
            {
                _envelope[i] = (_envelope[i * 2] + _envelope[i * 2 + 1]) / 2.0;
            }
            Array.Clear(_envelope, EnvelopeBars / 2, EnvelopeBars / 2);
            _cursor = EnvelopeBars / 2;
            _stride *= 2;
        }
    }

    private float[] ResampledEnvelope()
    {
        var values = _envelope.Take(_cursor).ToList();
        var spans = Enumerable.Repeat(_stride, _cursor).ToList();
        if (_fill > 0)
        {
            values.Add(_envelope[_cursor] / _fill);
            spans.Add(_fill);
        }
        long total = spans.Sum(s => (long)s);
        if (total < EnvelopeBars) return Array.Empty<float>();

        double[] sums = new double[EnvelopeBars];
        long pos = 0;
        for (int i = 0; i < spans.Count; i++)
        {
            long next = pos + spans[i];
            for (long bar = pos * EnvelopeBars / total; bar <= (next - 1) * EnvelopeBars / total; bar++)
            {
                long overlap = Math.Min(next, (bar + 1) * total / EnvelopeBars) - Math.Max(pos, bar * total / EnvelopeBars);
                sums[bar] += values[i] * overlap;
            }
            pos = next;
        }
        return Enumerable.Range(0, EnvelopeBars)
            .Select(bar => (float)(sums[bar] / ((bar + 1) * total / EnvelopeBars - bar * total / EnvelopeBars)))
            .ToArray();
    }
}

/// <summary>
/// 3x polyphase FIR upsampler (16,000 Hz -> 48,000 Hz) with 48-tap Blackman-windowed sinc filter.
/// </summary>
public sealed class CallRecordingUpsampler
{
    public const int Factor = 3;
    public const int OutputRate = 48000;
    private const int TapsPerPhase = 16;

    private static readonly float[][] Phases = BuildPhases();
    private readonly float[] _history = new float[15];

    private static float[][] BuildPhases()
    {
        double[] proto = new double[48];
        const double center = 23.5;
        for (int i = 0; i < 48; i++)
        {
            double x = (i - center) / 3.0;
            double sinc = Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
            double blackman = 0.42 - 0.5 * Math.Cos(2.0 * Math.PI * i / 47.0) + 0.08 * Math.Cos(4.0 * Math.PI * i / 47.0);
            proto[i] = sinc * blackman;
        }

        float[][] phases = new float[Factor][];
        for (int p = 0; p < Factor; p++)
        {
            phases[p] = new float[TapsPerPhase];
            double sum = 0.0;
            for (int k = 0; k < TapsPerPhase; k++) sum += proto[k * Factor + p];
            for (int k = 0; k < TapsPerPhase; k++) phases[p][k] = (float)(proto[k * Factor + p] / sum);
        }
        return phases;
    }

    public short[] Process(ReadOnlySpan<short> input)
    {
        short[] output = new short[input.Length * Factor];
        float[] padded = new float[_history.Length + input.Length];
        _history.CopyTo(padded, 0);
        for (int i = 0; i < input.Length; i++)
        {
            padded[_history.Length + i] = input[i];
        }

        for (int j = 0; j < input.Length; j++)
        {
            for (int p = 0; p < Factor; p++)
            {
                float[] taps = Phases[p];
                float acc = 0f;
                for (int l = 0; l < TapsPerPhase; l++)
                {
                    acc += taps[l] * padded[j + _history.Length - l];
                }
                output[j * Factor + p] = (short)Math.Clamp(MathF.Round(acc), -32768f, 32767f);
            }
        }
        Array.Copy(padded, padded.Length - _history.Length, _history, 0, _history.Length);
        return output;
    }
}

/// <summary>
/// Full-duplex 16 kHz direct transport Phone Call Audio service (zero Bluetooth dependency)
/// with 2% mandatory initial safe WASAPI volume and MediaFoundation AAC .m4a (with Win10 N .wav fallback) recorder.
/// </summary>
public sealed class DirectPhoneCallService : IDisposable
{
    public const float MandatoryInitialSafeVolume = 0.02f;

    private readonly object _gate = new();
    private readonly Action<string, IntPtr, uint> _sendUplinkFn;
    private readonly Action<string, object> _sendControlFn;
    private readonly NativeMethods.OmCallUplinkCallback _pinnedUplinkCb;

    private IntPtr _callAudioHandle = IntPtr.Zero;
    private string _activeSerial = "";
    private float _volume = MandatoryInitialSafeVolume;
    private bool _isMuted;
    private bool _isAudioOnHost;

    // Live call recorder state
    private CallRecordingMixer? _mixer;
    private CallRecordingUpsampler? _upsampler;
    private FileStream? _wavStagingStream;
    private BinaryWriter? _wavWriter;
    private uint _wavDataBytes;
    private string? _stagingWavPath;
    private string? _targetM4aPath;
    private string _recordingCallerTitle = "";
    private string _recordingDeviceArtist = "";
    private byte[]? _recordingAvatarPng;
    private DateTimeOffset _recordingStartedAt;

    public bool IsAudioOnHost => _isAudioOnHost;
    public bool IsMuted => _isMuted;
    public bool IsRecording { get; private set; }
    public string? LastSavedRecordingPath { get; private set; }
    public float[] LastRecordingEnvelope { get; private set; } = Array.Empty<float>();

    public event Action? StateChanged;
    public event Action<string>? RecordingSaved;

    public DirectPhoneCallService(
        Action<string, IntPtr, uint> sendUplinkFn,
        Action<string, object> sendControlFn)
    {
        _sendUplinkFn = sendUplinkFn;
        _sendControlFn = sendControlFn;
        _pinnedUplinkCb = OnNativeMicUplinkFrame;
    }

    public string RecordingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OpenMeld", "CallRecordings");

    public void SetHostAudioActive(string serial, bool enabled, bool notifyAndroid = true)
    {
        lock (_gate)
        {
            _activeSerial = serial;
            _isAudioOnHost = enabled;
            if (enabled)
            {
                EnsureNativeAudioOpenLocked();
            }
            else
            {
                CloseNativeAudioLocked();
            }
        }
        if (notifyAndroid && !string.IsNullOrEmpty(serial))
        {
            _sendControlFn(serial, new { type = "set_call_audio_on_host", enabled });
        }
        StateChanged?.Invoke();
    }

    public void SetMute(string serial, bool muted)
    {
        lock (_gate)
        {
            _isMuted = muted;
            if (_callAudioHandle != IntPtr.Zero)
            {
                try { NativeMethods.om_call_audio_set_mute(_callAudioHandle, muted ? 1 : 0); } catch { }
            }
        }
        if (!string.IsNullOrEmpty(serial))
        {
            _sendControlFn(serial, new { type = "call_command", action = "set_mute", argument = muted ? "true" : "false" });
        }
        StateChanged?.Invoke();
    }

    public void SetVolume(float volume0To1)
    {
        lock (_gate)
        {
            _volume = Math.Clamp(volume0To1, 0.0f, 1.0f);
            if (_callAudioHandle != IntPtr.Zero)
            {
                try { NativeMethods.om_call_audio_set_volume(_callAudioHandle, _volume); } catch { }
            }
        }
    }

    /// <summary>
    /// Handles inbound FrameType 0x0A (CallAudioPcm) direction == 0 (Downlink 16 kHz mono PCM16LE).
    /// </summary>
    public void SubmitDownlinkPcm16(string serial, IntPtr pcmPtr, int byteLen)
    {
        if (pcmPtr == IntPtr.Zero || byteLen <= 0) return;

        CallRecordingMixer? mixerSnap;
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(serial)) _activeSerial = serial;
            if (_isAudioOnHost)
            {
                EnsureNativeAudioOpenLocked();
                if (_callAudioHandle != IntPtr.Zero)
                {
                    try { NativeMethods.om_call_audio_submit_downlink_pcm16(_callAudioHandle, pcmPtr, (uint)byteLen); } catch { }
                }
            }
            mixerSnap = IsRecording ? _mixer : null;
        }

        if (mixerSnap != null)
        {
            unsafe
            {
                mixerSnap.AppendDownlink(new ReadOnlySpan<byte>((void*)pcmPtr, byteLen));
            }
        }
    }

    private void OnNativeMicUplinkFrame(IntPtr pcm16le640b, uint byteLen)
    {
        if (pcm16le640b == IntPtr.Zero || byteLen == 0) return;
        string serial;
        bool muted;
        bool onHost;
        CallRecordingMixer? mixerSnap;

        lock (_gate)
        {
            serial = _activeSerial;
            muted = _isMuted;
            onHost = _isAudioOnHost;
            mixerSnap = IsRecording ? _mixer : null;
        }

        if (onHost && !string.IsNullOrEmpty(serial))
        {
            if (muted)
            {
                unsafe
                {
                    int zLen = (int)Math.Min(byteLen, 1920u);
                    byte* zeros = stackalloc byte[zLen];
                    new Span<byte>(zeros, zLen).Clear();
                    _sendUplinkFn(serial, (IntPtr)zeros, (uint)zLen);
                }
            }
            else
            {
                _sendUplinkFn(serial, pcm16le640b, byteLen);
            }
        }

        if (mixerSnap != null)
        {
            if (muted)
            {
                Span<byte> silent = stackalloc byte[(int)Math.Min(byteLen, 1920u)];
                silent.Clear();
                mixerSnap.AppendUplink(silent);
            }
            else
            {
                unsafe
                {
                    mixerSnap.AppendUplink(new ReadOnlySpan<byte>((void*)pcm16le640b, (int)byteLen));
                }
            }
        }
    }

    public void StartRecording(
        string? phoneNumber,
        string? customOutputDirectory = null,
        string? callerName = null,
        string? deviceName = null,
        byte[]? avatarPng = null)
    {
        lock (_gate)
        {
            if (IsRecording) return;
            string dir = customOutputDirectory ?? RecordingsDirectory;
            Directory.CreateDirectory(dir);
            string safeNum = string.Concat((phoneNumber ?? "Call").Where(c => char.IsLetterOrDigit(c) || c == '+'));
            if (string.IsNullOrEmpty(safeNum)) safeNum = "Call";
            _recordingStartedAt = DateTimeOffset.Now;
            string stamp = _recordingStartedAt.ToString("yyyy-MM-dd_HH.mm.ss");
            string basePath = Path.Combine(dir, $"Call_{safeNum}_{stamp}");

            _recordingCallerTitle = !string.IsNullOrWhiteSpace(callerName)
                ? callerName!
                : (!string.IsNullOrWhiteSpace(phoneNumber) ? phoneNumber! : "Phone Call");
            _recordingDeviceArtist = !string.IsNullOrWhiteSpace(deviceName) ? deviceName! : "OpenMeld";
            _recordingAvatarPng = avatarPng;

            _stagingWavPath = basePath + ".wav";
            _targetM4aPath = basePath + ".m4a";
            _wavStagingStream = new FileStream(_stagingWavPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            _wavWriter = new BinaryWriter(_wavStagingStream);
            _wavDataBytes = 0;
            WriteMono48kWavHeader(_wavWriter, 0);

            _upsampler = new CallRecordingUpsampler();
            _mixer = new CallRecordingMixer(OnMixed16kSamples);
            IsRecording = true;
        }
        StateChanged?.Invoke();
    }

    public void AppendSimulatedDownlinkForTest(ReadOnlySpan<byte> pcm16kMono)
    {
        CallRecordingMixer? m;
        lock (_gate) m = _mixer;
        m?.AppendDownlink(pcm16kMono);
    }

    public void AppendSimulatedUplinkForTest(ReadOnlySpan<byte> pcm16kMono)
    {
        CallRecordingMixer? m;
        lock (_gate) m = _mixer;
        m?.AppendUplink(pcm16kMono);
    }

    private void OnMixed16kSamples(short[] mixed16k)
    {
        lock (_gate)
        {
            if (_wavWriter == null || _upsampler == null) return;
            short[] pcm48k = _upsampler.Process(mixed16k);
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(pcm48k.AsSpan());
            _wavWriter.Write(bytes);
            _wavDataBytes += (uint)bytes.Length;
        }
    }

    public async Task<string?> StopRecordingAsync()
    {
        CallRecordingMixer? mixer;
        FileStream? wavStream;
        BinaryWriter? wavWriter;
        string? wavPath;
        string? m4aPath;
        string callerTitle;
        string deviceArtist;
        byte[]? avatarPng;
        DateTimeOffset startedAt;
        uint dataBytes;

        lock (_gate)
        {
            if (!IsRecording) return null;
            IsRecording = false;
            mixer = _mixer;
            wavStream = _wavStagingStream;
            wavWriter = _wavWriter;
            wavPath = _stagingWavPath;
            m4aPath = _targetM4aPath;
            callerTitle = _recordingCallerTitle;
            deviceArtist = _recordingDeviceArtist;
            avatarPng = _recordingAvatarPng;
            startedAt = _recordingStartedAt;
            _mixer = null;
            _upsampler = null;
            _wavStagingStream = null;
            _wavWriter = null;
        }
        StateChanged?.Invoke();

        float[] envelope = mixer?.Finish() ?? Array.Empty<float>();
        LastRecordingEnvelope = envelope;

        lock (_gate)
        {
            dataBytes = _wavDataBytes;
            if (wavStream != null && wavWriter != null)
            {
                try
                {
                    wavStream.Seek(0, SeekOrigin.Begin);
                    WriteMono48kWavHeader(wavWriter, dataBytes);
                    wavWriter.Flush();
                }
                catch { }
                wavWriter.Dispose();
                wavStream.Dispose();
            }
        }

        if (string.IsNullOrEmpty(wavPath) || !File.Exists(wavPath) || dataBytes == 0)
        {
            if (!string.IsNullOrEmpty(wavPath) && File.Exists(wavPath))
            {
                try { File.Delete(wavPath); } catch { }
            }
            return null;
        }

        // Encode to .m4a (MediaFoundation AAC 48 kHz mono 96 kbps) with automatic .wav fallback on Windows 10 N
        string finalPath = wavPath;
        if (!string.IsNullOrEmpty(m4aPath))
        {
            try
            {
                StorageFile srcFile = await StorageFile.GetFileFromPathAsync(wavPath);
                string dir = Path.GetDirectoryName(m4aPath)!;
                StorageFolder dstFolder = await StorageFolder.GetFolderFromPathAsync(dir);
                StorageFile dstFile = await dstFolder.CreateFileAsync(Path.GetFileName(m4aPath), CreationCollisionOption.ReplaceExisting);

                var profile = MediaEncodingProfile.CreateM4a(AudioEncodingQuality.Medium);
                if (profile.Audio != null)
                {
                    profile.Audio.ChannelCount = 1;
                    profile.Audio.SampleRate = 48000;
                    profile.Audio.Bitrate = 96000;
                }

                var transcoder = new MediaTranscoder();
                var prep = await transcoder.PrepareFileTranscodeAsync(srcFile, dstFile, profile);
                if (prep.CanTranscode)
                {
                    await prep.TranscodeAsync();
                    var fi = new FileInfo(m4aPath);
                    if (fi.Exists && fi.Length > 0)
                    {
                        finalPath = m4aPath;
                        try { File.Delete(wavPath); } catch { }

                        // Inject 1024x1024 waveform + caller avatar PNG cover & moov/udta/meta/ilst tags
                        try
                        {
                            string subtitle = CallCoverArtRenderer.FormatTimestampSubtitle(startedAt);
                            byte[]? coverPng = CallCoverArtRenderer.RenderPng("OpenMeld", callerTitle, subtitle, avatarPng, envelope);
                            byte[] rawMp4 = await File.ReadAllBytesAsync(m4aPath);
                            byte[] taggedMp4 = Mp4MetadataWriter.With(rawMp4, $"{callerTitle} ({startedAt:yyyy-MM-dd HH:mm})", deviceArtist, coverPng);
                            string tmpTagged = m4aPath + ".meta.tmp";
                            await File.WriteAllBytesAsync(tmpTagged, taggedMp4);
                            File.Move(tmpTagged, m4aPath, overwrite: true);
                        }
                        catch
                        {
                            // Keep clean playable AAC .m4a if optional metadata rewrite is skipped
                        }
                    }
                }
                else if (File.Exists(m4aPath))
                {
                    try { File.Delete(m4aPath); } catch { }
                }
            }
            catch
            {
                // Windows 10 N (no AAC MFT) or headless environment: keep the valid 48 kHz mixed .wav fallback!
                if (File.Exists(m4aPath))
                {
                    try { File.Delete(m4aPath); } catch { }
                }
                finalPath = wavPath;
            }
        }

        LastSavedRecordingPath = finalPath;
        RecordingSaved?.Invoke(finalPath);
        return finalPath;
    }

    private static void WriteMono48kWavHeader(BinaryWriter bw, uint dataBytes)
    {
        const uint sampleRate = 48000;
        const ushort channels = 1;
        const ushort bitsPerSample = 16;
        const uint byteRate = sampleRate * channels * (bitsPerSample / 8u);
        const ushort blockAlign = channels * (bitsPerSample / 8);

        bw.Write("RIFF"u8);
        bw.Write(36u + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16u);
        bw.Write((ushort)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write("data"u8);
        bw.Write(dataBytes);
    }

    private void EnsureNativeAudioOpenLocked()
    {
        if (_callAudioHandle != IntPtr.Zero) return;
        try
        {
            _callAudioHandle = NativeMethods.om_call_audio_create(_pinnedUplinkCb, _volume);
            if (_callAudioHandle != IntPtr.Zero && _isMuted)
            {
                NativeMethods.om_call_audio_set_mute(_callAudioHandle, 1);
            }
        }
        catch
        {
            _callAudioHandle = IntPtr.Zero;
        }
    }

    private void CloseNativeAudioLocked()
    {
        if (_callAudioHandle == IntPtr.Zero) return;
        try { NativeMethods.om_call_audio_destroy(_callAudioHandle); } catch { }
        _callAudioHandle = IntPtr.Zero;
    }

    public void Dispose()
    {
        try { StopRecordingAsync().GetAwaiter().GetResult(); } catch { }
        lock (_gate)
        {
            _isAudioOnHost = false;
            CloseNativeAudioLocked();
        }
    }
}
