using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenMeld.Desktop.Interop;

namespace OpenMeld.Desktop.Services;

public sealed class VideoPacket
{
    public int DisplayId { get; init; }
    public long PtsUs { get; init; }
    public bool IsKeyframe { get; init; }
    public bool IsConfig { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[] NalBytes { get; init; } = Array.Empty<byte>();
}

public sealed class ConnectedDeviceInfo
{
    public string Serial { get; init; } = "";
    public string Manufacturer { get; set; } = "";
    public string Model { get; set; } = "";
    public string AndroidRelease { get; set; } = "";
    public int SdkInt { get; set; } = 34;
    public string RomFlavor { get; set; } = "";
    public int PhysicalWidth { get; set; } = 1080;
    public int PhysicalHeight { get; set; } = 2400;
    public int PhysicalDpi { get; set; } = 420;
    public int PhoneDensityDpi { get; set; } = 420;
    public int CornerRadiusPx { get; set; } = 0;
    public bool SupportsMultiDisplay { get; set; } = true;
    public bool SupportsTelephony { get; set; } = true;
    public bool SupportsPstnCallAudio { get; set; } = true;
    public string TransportType { get; set; } = "usb";
}

public sealed class DeviceClipboardSnapshot
{
    public ClipboardContent Content { get; init; } = ClipboardContent.FromText("");
    public BitmapSource? ImageBitmap { get; init; }
    public string? TempPngPath { get; init; }
    public DateTimeOffset ReceivedAt { get; init; } = DateTimeOffset.Now;
}

public sealed class McpStepRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string TaskName { get; init; } = "Android Use AI 任务";
    public string Command { get; init; } = "observe";
    public string State { get; set; } = "completed";
    public string Summary { get; init; } = "";
    public string PackageName { get; init; } = "";
    public int? RefId { get; init; }
    public Rect? ElementBoundsPx { get; init; }
    public Point? TapPx { get; init; }
    public Point? SwipeEndPx { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
}

public sealed class MeldClientController : IDisposable
{
    public static MeldClientController Instance { get; } = new();

    private IntPtr _engine = IntPtr.Zero;
    private readonly object _mountGate = new();
    private IntPtr _audioPlayer = IntPtr.Zero;
    private IntPtr _vcamHandle = IntPtr.Zero;
    private float _currentAudioVolume = 0.02f; // Mandatory 2% safe default volume

    // Rooted unmanaged callback delegates for 24/7 GC safety
    private NativeMethods.OnControlJsonCallback? _onControlDelegate;
    private NativeMethods.OnBinaryFrameCallback? _onBinaryDelegate;
    private readonly ConcurrentDictionary<string, NativeMethods.OmFetchRangeCallback> _cfFetchDataDelegates = new();
    private readonly ConcurrentDictionary<string, NativeMethods.OmFetchDirEntriesCallback> _cfFetchDirDelegates = new();
    private readonly ConcurrentDictionary<string, IntPtr> _cfMountHandles = new();
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _syncWatchers = new();
    private readonly ConcurrentDictionary<string, string> _mountedPaths = new();
    private readonly ConcurrentDictionary<string, BitmapSource> _iconCache = new();
    private readonly ConcurrentDictionary<string, ConnectedDeviceInfo> _connectedDevices = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _pendingExplorerWrites = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DeviceClipboardSnapshot> _latestDeviceClipboards = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string PackageName, string Label)> _latestForegroundApps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, JsonArray> _cachedAppsByDevice = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<McpStepRecord>> _mcpStepsByDevice = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _mcpPausedByDevice = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Window, string> _openMirrorWindows = new();

    private readonly ConcurrentDictionary<(string Serial, int DisplayId), Action<VideoPacket>> _videoSinks = new();
    private readonly ConcurrentDictionary<(string Serial, int DisplayId), VideoPacket> _cachedSpsPps = new();
    private readonly ConcurrentDictionary<(string Serial, int DisplayId), VideoPacket> _cachedKeyframes = new();
    private readonly ConcurrentDictionary<int, Action<int, int, byte[]>> _widgetSinks = new();
    public Action<bool, int, int, byte[]>? CameraFrameSink { get; set; }

    public BluetoothPhoneCallService CallAudio { get; } = new();
    public DirectPhoneCallService DirectCalls { get; }
    public ClipboardLedger ClipboardLedger { get; } = new();

    public event Action<string, JsonNode>? ControlMessageReceived;
    public event Action<string, string, string>? DesktopToastRequested;
    public event Action<string, int, int, int, byte[]>? UnboundWidgetFrameReceived;
    public event Action<string>? LogAppended;
    public event Action? ConnectedDevicesChanged;
    public event Action<string>? DeviceClipboardChanged;
    public event Action<string>? McpActivityChanged;
    public event Action<string, string, long, long, bool>? FileTransferProgressChanged;
    public event Action<string, string, string, ImageSource?, Window?>? OpenFusionAppRequested;

    public string PayloadDir => Path.Combine(AppContext.BaseDirectory, "Payload");
    public string DexPath => Path.Combine(PayloadDir, "openmeld-server.dex");
    public string ApkPath => Path.Combine(PayloadDir, "openmeld-helper.apk");
    public string WebDir => Path.Combine(AppContext.BaseDirectory, "web");
    public string AppDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenMeld");
    public string IconCacheDir => Path.Combine(AppDataDir, "IconCache");
    public string ClipboardTempDir => Path.Combine(AppDataDir, "ClipboardTemp");

    private MeldClientController()
    {
        DirectCalls = new DirectPhoneCallService(SendCallAudioUplink, SendControl);
    }

    public void Initialize()
    {
        if (_engine != IntPtr.Zero) return;
        Directory.CreateDirectory(IconCacheDir);
        Directory.CreateDirectory(ClipboardTempDir);
        _engine = NativeMethods.meld_engine_create(27183);
        _onControlDelegate = OnNativeControlJson;
        _onBinaryDelegate = OnNativeBinaryFrame;
        NativeMethods.meld_register_callbacks(_engine, IntPtr.Zero, _onControlDelegate, _onBinaryDelegate);
        Log("OpenMeld 原生核心引擎已启动 (IPC 端口 27183, 零 WebView 常驻架构)");
    }

    public void Log(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        LogAppended?.Invoke(line);
    }

    public IReadOnlyCollection<ConnectedDeviceInfo> GetConnectedDevices() =>
        _connectedDevices.Values.ToArray();

    public ConnectedDeviceInfo? GetDeviceInfo(string serial) =>
        !string.IsNullOrEmpty(serial) && _connectedDevices.TryGetValue(serial, out var info) ? info : null;

    public DeviceClipboardSnapshot? GetLatestDeviceClipboard(string serial) =>
        !string.IsNullOrEmpty(serial) && _latestDeviceClipboards.TryGetValue(serial, out var snap) ? snap : null;

    public (string PackageName, string Label)? GetLatestForegroundApp(string serial) =>
        !string.IsNullOrEmpty(serial) && _latestForegroundApps.TryGetValue(serial, out var fg) ? fg : null;

    public JsonArray GetCachedApps(string serial) =>
        !string.IsNullOrEmpty(serial) && _cachedAppsByDevice.TryGetValue(serial, out var arr) ? arr : new JsonArray();

    public void RegisterOpenMirrorWindow(Window window, string serial)
    {
        if (!string.IsNullOrEmpty(serial)) _openMirrorWindows[window] = serial;
    }

    public void UnregisterOpenMirrorWindow(Window window) =>
        _openMirrorWindows.TryRemove(window, out _);

    public bool HasActiveOrVisibleMirrorWindow(string serial) =>
        _openMirrorWindows.Any(kv => string.Equals(kv.Value, serial, StringComparison.Ordinal) && kv.Key.IsVisible);

    public void RequestOpenFusionApp(string serial, string packageName, string label, ImageSource? icon = null, Window? besideWindow = null) =>
        OpenFusionAppRequested?.Invoke(serial, packageName, label, icon, besideWindow);

    public IReadOnlyList<McpStepRecord> GetMcpSteps(string serial)
    {
        if (string.IsNullOrEmpty(serial) || !_mcpStepsByDevice.TryGetValue(serial, out var list))
        {
            return Array.Empty<McpStepRecord>();
        }
        lock (list) return list.ToArray();
    }

    public bool IsMcpPaused(string serial) =>
        !string.IsNullOrEmpty(serial) && _mcpPausedByDevice.TryGetValue(serial, out bool paused) && paused;

    public void SetMcpPaused(string serial, bool paused, string? reason = null)
    {
        if (string.IsNullOrEmpty(serial)) return;
        _mcpPausedByDevice[serial] = paused;
        SendControl(serial, new { type = "mcp_set_paused", paused });
        if (!string.IsNullOrEmpty(reason))
        {
            RecordMcpStep(serial, new McpStepRecord
            {
                Command = paused ? "pause" : "resume",
                State = paused ? "waitingForUser" : "started",
                Summary = reason
            });
        }
        else
        {
            McpActivityChanged?.Invoke(serial);
        }
    }

    public void ClearMcpSteps(string serial)
    {
        if (string.IsNullOrEmpty(serial)) return;
        if (_mcpStepsByDevice.TryGetValue(serial, out var list))
        {
            lock (list) list.Clear();
        }
        McpActivityChanged?.Invoke(serial);
    }

    public void RecordMcpStep(string serial, McpStepRecord step)
    {
        if (string.IsNullOrEmpty(serial)) return;
        var list = _mcpStepsByDevice.GetOrAdd(serial, _ => new List<McpStepRecord>());
        lock (list)
        {
            int existingIdx = list.FindIndex(x => x.Id == step.Id);
            if (existingIdx >= 0) list[existingIdx] = step;
            else list.Add(step);
            while (list.Count > 200) list.RemoveAt(0);
        }
        McpActivityChanged?.Invoke(serial);
    }

    public async Task<(int FileCount, long FreedBytes)> ReleaseLocalCloudCacheAsync(string serial)
    {
        string? mountRoot = GetMountedPath(serial);
        if (string.IsNullOrEmpty(mountRoot) || !Directory.Exists(mountRoot))
        {
            return (0, 0L);
        }

        return await Task.Run(() =>
        {
            int dehydratedFiles = 0;
            long freedBytes = 0;
            const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
            const FileAttributes Pinned = (FileAttributes)0x00080000;

            try
            {
                foreach (string file in Directory.EnumerateFiles(mountRoot, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        var attrs = fi.Attributes;
                        bool isHydratedPlaceholder = (attrs & FileAttributes.ReparsePoint) != 0
                            && (attrs & RecallOnDataAccess) == 0
                            && (attrs & Pinned) == 0;
                        if (!isHydratedPlaceholder) continue;

                        long len = fi.Length;
                        if (NativeMethods.DehydratePlaceholderSafe(file) == 0)
                        {
                            dehydratedFiles++;
                            freedBytes += len;
                        }
                    }
                    catch { }
                }
            }
            catch { }

            Log($"已释放本地云同步缓存：{dehydratedFiles} 个文件 ({freedBytes / (1024.0 * 1024.0):F2} MB)");
            return (dehydratedFiles, freedBytes);
        });
    }

    public int GetDevicePhoneDensityDpi(string serial)
    {
        if (!string.IsNullOrEmpty(serial) && _connectedDevices.TryGetValue(serial, out var info) && info.PhoneDensityDpi > 0)
        {
            return info.PhoneDensityDpi;
        }
        return 420;
    }

    public JsonNode? ListAdbDevices()
    {
        if (_engine == IntPtr.Zero) return null;
        return JsonNode.Parse(NativeMethods.ListAdbDevicesJson(_engine));
    }

    public JsonNode? ConnectUsb(string serial)
    {
        string json = NativeMethods.ConnectUsbDevice(_engine, serial, DexPath, ApkPath);
        var node = JsonNode.Parse(json);
        if (node?["ok"]?.GetValue<bool>() == true)
        {
            var info = _connectedDevices.GetOrAdd(serial, s => new ConnectedDeviceInfo { Serial = s, Model = s });
            info.TransportType = "usb";
            ConnectedDevicesChanged?.Invoke();
            Log($"已通过 USB 高速通道连接设备: {serial}");
            _ = MountDeviceInExplorerAsync(serial, MeldPreferences.Instance.GetDeviceDisplayName(serial, info.Model));
        }
        else
        {
            Log($"连接失败 ({serial}): {node?["error"]}");
        }
        return node;
    }

    public JsonNode? ConnectWirelessOrP2p(string label, string hostPort)
    {
        string json = NativeMethods.ConnectTcpEndpoint(_engine, label, hostPort);
        var node = JsonNode.Parse(json);
        if (node?["ok"]?.GetValue<bool>() == true)
        {
            var info = _connectedDevices.GetOrAdd(label, s => new ConnectedDeviceInfo { Serial = s, Model = s });
            info.TransportType = "wifi";
            ConnectedDevicesChanged?.Invoke();
            Log($"已通过无线/P2P 加密直连: {label} ({hostPort})");
            _ = MountDeviceInExplorerAsync(label, MeldPreferences.Instance.GetDeviceDisplayName(label, info.Model));
        }
        else
        {
            Log($"无线/P2P 连接失败: {node?["error"]}");
        }
        return node;
    }

    public JsonNode? PairWirelessAdb(string hostPort, string code) =>
        JsonNode.Parse(NativeMethods.PairWirelessAdb(_engine, hostPort, code));

    public JsonNode? GenerateWirelessAdbQr()
    {
        if (_engine == IntPtr.Zero) return null;
        try
        {
            return JsonNode.Parse(NativeMethods.GenerateWirelessAdbQrJson(_engine));
        }
        catch
        {
            string randId = Guid.NewGuid().ToString("N")[..8];
            string randPwd = Guid.NewGuid().ToString("N")[..12];
            string ssid = $"studio-{randId}";
            string qr = $"WIFI:T:ADB;S:{ssid};P:{randPwd};;";
            return JsonNode.Parse(JsonSerializer.Serialize(new
            {
                ok = true,
                data = new { ssid, password = randPwd, qr_payload = qr }
            }));
        }
    }

    public JsonNode? GenerateConnectCode(ushort versionCode = 1)
    {
        try
        {
            return JsonNode.Parse(NativeMethods.GenerateConnectCodeJson(versionCode));
        }
        catch
        {
            return null;
        }
    }

    public void SendControl(string serial, object payload)
    {
        if (_engine == IntPtr.Zero || string.IsNullOrEmpty(serial)) return;
        string json = JsonSerializer.Serialize(payload);
        NativeMethods.SendControlJson(_engine, serial, json);
    }

    public void SendFastInput(
        string serial, byte kind, int displayId, byte action, byte pointers,
        float x1, float y1, float x2 = 0, float y2 = 0,
        float scrollX = 0, float scrollY = 0, int keycode = 0, int meta = 0)
    {
        SendFastInputTimed(serial, kind, displayId, action, pointers, x1, y1, x2, y2, scrollX, scrollY, keycode, meta, 0u);
    }

    public void SendFastInputTimed(
        string serial, byte kind, int displayId, byte action, byte pointers,
        float x1, float y1, float x2, float y2,
        float scrollX, float scrollY, int keycode, int meta, uint timingUs)
    {
        if (_engine == IntPtr.Zero || string.IsNullOrEmpty(serial)) return;
        byte[] serialUtf8 = NativeMethods.Utf8Z(serial);
        try
        {
            NativeMethods.meld_send_fast_input_timed(
                _engine, serialUtf8, kind, displayId, action, pointers,
                x1, y1, x2, y2, scrollX, scrollY, keycode, meta, timingUs);
        }
        catch (EntryPointNotFoundException)
        {
            NativeMethods.meld_send_fast_input(
                _engine, serialUtf8, kind, displayId, action, pointers,
                x1, y1, x2, y2, scrollX, scrollY, keycode, meta);
        }
    }

    public void SendCallAudioUplink(string serial, IntPtr pcm16lePtr, uint byteLen)
    {
        if (_engine == IntPtr.Zero || string.IsNullOrEmpty(serial) || pcm16lePtr == IntPtr.Zero || byteLen == 0) return;
        try
        {
            NativeMethods.meld_send_call_audio_uplink(_engine, NativeMethods.Utf8Z(serial), pcm16lePtr, (UIntPtr)byteLen);
        }
        catch { }
    }

    public void SetAudioForwarding(string serial, bool enabled, float safeVolume0To1 = 0.02f)
    {
        _currentAudioVolume = Math.Clamp(safeVolume0To1, 0.0f, 1.0f);
        if (enabled)
        {
            NativeMethods.EnforceSafeMinVolume(_engine, serial);
            if (_audioPlayer == IntPtr.Zero)
            {
                _audioPlayer = NativeMethods.om_audio_player_create(48000, 2, _currentAudioVolume);
            }
            else
            {
                NativeMethods.om_audio_player_set_volume(_audioPlayer, _currentAudioVolume);
            }
            Log($"已开启音频转发（当前安全保护音量：{(int)(_currentAudioVolume * 100)}%）");
        }
        else if (_audioPlayer != IntPtr.Zero)
        {
            NativeMethods.om_audio_player_destroy(_audioPlayer);
            _audioPlayer = IntPtr.Zero;
            Log("已关闭音频转发");
        }
        SendControl(serial, new { type = "set_audio_enabled", enabled });
    }

    public void UpdateAudioVolume(float volume0To1)
    {
        _currentAudioVolume = Math.Clamp(volume0To1, 0.0f, 1.0f);
        if (_audioPlayer != IntPtr.Zero)
        {
            NativeMethods.om_audio_player_set_volume(_audioPlayer, _currentAudioVolume);
        }
    }

    public void RegisterVideoSink(string serial, int displayId, Action<VideoPacket> sink)
    {
        _videoSinks[(serial, displayId)] = sink;
        if (_cachedSpsPps.TryGetValue((serial, displayId), out var cfg)) sink(cfg);
        if (_cachedKeyframes.TryGetValue((serial, displayId), out var idr)) sink(idr);
    }

    public void UnregisterVideoSink(string serial, int displayId)
    {
        _videoSinks.TryRemove((serial, displayId), out _);
        _cachedSpsPps.TryRemove((serial, displayId), out _);
        _cachedKeyframes.TryRemove((serial, displayId), out _);
    }

    public void RegisterWidgetSink(int widgetId, Action<int, int, byte[]> sink) => _widgetSinks[widgetId] = sink;
    public void UnregisterWidgetSink(int widgetId) => _widgetSinks.TryRemove(widgetId, out _);

    public BitmapSource? GetOrDecodeAppIcon(string packageName, string? iconPngB64)
    {
        if (_iconCache.TryGetValue(packageName, out var cached)) return cached;
        string safePkg = string.Concat(packageName.Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '_'));
        string diskPath = Path.Combine(IconCacheDir, safePkg + ".png");

        try
        {
            byte[]? pngBytes = null;
            if (!string.IsNullOrEmpty(iconPngB64))
            {
                pngBytes = Convert.FromBase64String(iconPngB64);
                File.WriteAllBytes(diskPath, pngBytes);
            }
            else if (File.Exists(diskPath))
            {
                pngBytes = File.ReadAllBytes(diskPath);
            }

            if (pngBytes != null && pngBytes.Length > 0)
            {
                using var ms = new MemoryStream(pngBytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                _iconCache[packageName] = bmp;
                return bmp;
            }
        }
        catch { }
        return null;
    }

    private static bool IsJunkFileName(string name)
    {
        if (!MeldPreferences.Instance.IgnoreSystemFiles) return false;
        string lower = name.ToLowerInvariant();
        return lower is "desktop.ini" or "thumbs.db" or ".ds_store" or "ehthumbs.db"
            || name.StartsWith("._", StringComparison.Ordinal)
            || name.StartsWith(".openmeld-upload-", StringComparison.OrdinalIgnoreCase);
    }

    public void EnableExplorerDirPopulation(string localDirPath)
    {
        if (string.IsNullOrEmpty(localDirPath) || !Directory.Exists(localDirPath)) return;
        try
        {
            NativeMethods.om_cf_enable_dir_population(localDirPath);
        }
        catch { }
    }

    /// <summary>
    /// Mounts Android storage into Windows File Explorer left sidebar with FULL recursive
    /// subdirectory population (`CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS`), 2s `om_cf_enable_dir_population`
    /// live F5 re-enumeration hook, streaming read (`FETCH_DATA`), and zero-OOM memory-mapped write sync.
    /// </summary>
    public async Task<string?> MountDeviceInExplorerAsync(string serial, string modelName)
    {
        return await Task.Run(() =>
        {
            lock (_mountGate)
            {
                if (Volatile.Read(ref _engine) == IntPtr.Zero) return null;
                if (_cfMountHandles.ContainsKey(serial))
                {
                    return _mountedPaths.GetValueOrDefault(serial);
                }
                string safeFolder = string.Concat(serial.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-'));
                string mountRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "OpenMeld",
                    safeFolder);
                Directory.CreateDirectory(mountRoot);

                NativeMethods.OmFetchRangeCallback fetchDataCb = (string relPath, ulong offset, uint length, IntPtr outBuf, out uint outRead) =>
                {
                    outRead = 0;
                    IntPtr eng = Volatile.Read(ref _engine);
                    if (eng == IntPtr.Zero) return -1;
                    string normalized = NormalizeRelativeSyncPath(relPath, safeFolder);
                    string remotePath = "/storage/emulated/0/" + normalized;
                    int rc = NativeMethods.meld_fs_read_range(
                        eng,
                        NativeMethods.Utf8Z(serial),
                        NativeMethods.Utf8Z(remotePath),
                        offset,
                        length,
                        out IntPtr rustBuf,
                        out UIntPtr rustLen);
                    if (rc != 0 || rustBuf == IntPtr.Zero) return -1;
                    try
                    {
                        uint copyBytes = (uint)Math.Min((ulong)rustLen, length);
                        if (copyBytes > 0)
                        {
                            unsafe
                            {
                                Buffer.MemoryCopy((void*)rustBuf, (void*)outBuf, length, copyBytes);
                            }
                            FileTransferProgressChanged?.Invoke(serial, Path.GetFileName(normalized), (long)(offset + copyBytes), (long)(offset + copyBytes), copyBytes < length);
                        }
                        outRead = copyBytes;
                        return 0;
                    }
                    finally
                    {
                        NativeMethods.meld_buffer_free(rustBuf, rustLen);
                    }
                };

                NativeMethods.OmFetchDirEntriesCallback fetchDirCb = (string relDirPath, IntPtr outTableUtf16, uint maxChars) =>
                {
                    try
                    {
                        IntPtr eng = Volatile.Read(ref _engine);
                        if (eng == IntPtr.Zero) return -1;
                        string normalized = NormalizeRelativeSyncPath(relDirPath, safeFolder);
                        string remoteDir = string.IsNullOrEmpty(normalized)
                            ? "/storage/emulated/0"
                            : ("/storage/emulated/0/" + normalized);

                        var node = JsonNode.Parse(NativeMethods.FsListDirJson(eng, serial, remoteDir));
                        if (node?["ok"]?.GetValue<bool>() != true) return -1;

                        var sb = new StringBuilder();
                        if (node["data"] is JsonArray arr)
                        {
                            foreach (var item in arr)
                            {
                                string name = item?["name"]?.GetValue<string>() ?? "";
                                if (string.IsNullOrEmpty(name) || name.StartsWith('.') || IsJunkFileName(name)) continue;
                                bool isDir = item?["is_dir"]?.GetValue<bool>() ?? false;
                                ulong size = item?["size"]?.GetValue<ulong>() ?? 0;
                                long modMs = item?["modified_ms"]?.GetValue<long>() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                sb.Append(name).Append('\t')
                                  .Append(isDir ? '1' : '0').Append('\t')
                                  .Append(size).Append('\t')
                                  .Append(modMs).Append('\n');
                            }
                        }
                        string table = sb.ToString();
                        if (table.Length + 1 >= maxChars)
                        {
                            table = table[..(int)(maxChars - 2)];
                        }
                        char[] chars = (table + "\0").ToCharArray();
                        Marshal.Copy(chars, 0, outTableUtf16, chars.Length);

                        // 2-second ListingReuse hook: re-enable CF_UPDATE_FLAG_ENABLE_ON_DEMAND_POPULATION so Explorer F5 live-refreshes!
                        string localSubDir = string.IsNullOrEmpty(normalized)
                            ? mountRoot
                            : Path.Combine(mountRoot, normalized.Replace('/', Path.DirectorySeparatorChar));
                        _ = Task.Delay(2000).ContinueWith(_ => EnableExplorerDirPopulation(localSubDir));
                        return 0;
                    }
                    catch
                    {
                        return -1;
                    }
                };

                _cfFetchDataDelegates[serial] = fetchDataCb;
                _cfFetchDirDelegates[serial] = fetchDirCb;

                string displayLabel = $"OpenMeld - {modelName}";
                IntPtr hMount = NativeMethods.om_cf_mount_device_v2(serial, displayLabel, mountRoot, fetchDataCb, fetchDirCb);
                if (hMount != IntPtr.Zero)
                {
                    _cfMountHandles[serial] = hMount;
                    _mountedPaths[serial] = mountRoot;
                    IntPtr eng = Volatile.Read(ref _engine);
                    if (eng != IntPtr.Zero)
                    {
                        NativeMethods.meld_set_mounted_sync_root(eng, NativeMethods.Utf8Z(serial), NativeMethods.Utf8Z(mountRoot));
                    }
                    PopulateExplorerRootPlaceholders(serial, mountRoot, "/storage/emulated/0");
                    StartBidirectionalExplorerWatcher(serial, mountRoot);
                    Log($"已挂载至 Windows 资源管理器左侧栏 (支持任意子目录实时刷新与零内存峰值写入): {displayLabel}");
                    return mountRoot;
                }
                return null;
            }
        });
    }

    private static string NormalizeRelativeSyncPath(string rawRel, string safeFolder)
    {
        string normalized = (rawRel ?? "").TrimStart('\\', '/').Replace('\\', '/');
        string prefix = safeFolder + "/";
        int idx = normalized.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            normalized = normalized[(idx + prefix.Length)..];
        }
        return normalized.Trim('/');
    }

    public void PopulateExplorerRootPlaceholders(string serial, string localDir, string remoteDir)
    {
        try
        {
            IntPtr eng = Volatile.Read(ref _engine);
            if (eng == IntPtr.Zero) return;
            var node = JsonNode.Parse(NativeMethods.FsListDirJson(eng, serial, remoteDir));
            var arr = node?["data"]?.AsArray();
            if (arr == null) return;

            foreach (var item in arr)
            {
                string name = item?["name"]?.GetValue<string>() ?? "";
                if (string.IsNullOrEmpty(name) || name.StartsWith('.') || IsJunkFileName(name)) continue;
                bool isDir = item?["is_dir"]?.GetValue<bool>() ?? false;
                ulong size = item?["size"]?.GetValue<ulong>() ?? 0;
                long modMs = item?["modified_ms"]?.GetValue<long>() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                NativeMethods.om_cf_create_placeholder(localDir, name, isDir ? 1 : 0, size, modMs);
            }
        }
        catch { }
    }

    /// <summary>
    /// Zero-File.ReadAllBytes streaming file upload: maps the file in OS virtual address space
    /// so Rust fs_write_file streams 256 KiB chunks directly without managed LOH allocation.
    /// </summary>
    public unsafe bool WriteLocalFileStreamingToAndroid(string serial, string localFilePath, string remotePath)
    {
        if (_engine == IntPtr.Zero || string.IsNullOrEmpty(serial) || !File.Exists(localFilePath)) return false;
        string fileName = Path.GetFileName(localFilePath);
        if (IsJunkFileName(fileName)) return true;

        var fi = new FileInfo(localFilePath);
        long length = fi.Length;
        byte[] serialUtf8 = NativeMethods.Utf8Z(serial);
        byte[] remoteUtf8 = NativeMethods.Utf8Z(remotePath);

        if (length == 0)
        {
            return NativeMethods.meld_fs_write_file_ptr(_engine, serialUtf8, remoteUtf8, IntPtr.Zero, UIntPtr.Zero) == 0;
        }

        using var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var mmf = MemoryMappedFile.CreateFromFile(fs, null, length, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
        using var accessor = mmf.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
        byte* basePtr = null;
        accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
        try
        {
            FileTransferProgressChanged?.Invoke(serial, fileName, 0, length, false);
            byte* dataPtr = basePtr + accessor.PointerOffset;
            int rc = NativeMethods.meld_fs_write_file_ptr(_engine, serialUtf8, remoteUtf8, (IntPtr)dataPtr, (UIntPtr)(ulong)length);
            FileTransferProgressChanged?.Invoke(serial, fileName, length, length, true);
            return rc == 0;
        }
        finally
        {
            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private void StartBidirectionalExplorerWatcher(string serial, string mountRoot)
    {
        if (_syncWatchers.ContainsKey(serial)) return;
        try
        {
            var watcher = new FileSystemWatcher(mountRoot)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };

            void ScheduleDebouncedWrite(string fullPath)
            {
                string name = Path.GetFileName(fullPath);
                if (string.IsNullOrEmpty(name) || IsJunkFileName(name)) return;
                DateTimeOffset stamp = DateTimeOffset.UtcNow;
                _pendingExplorerWrites[fullPath] = stamp;

                _ = Task.Delay(1000).ContinueWith(_ =>
                {
                    if (!_pendingExplorerWrites.TryGetValue(fullPath, out var latest) || latest != stamp) return;
                    _pendingExplorerWrites.TryRemove(fullPath, out DateTimeOffset _);
                    try
                    {
                        if (!File.Exists(fullPath)) return;
                        var attrs = File.GetAttributes(fullPath);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) return;

                        string rel = Path.GetRelativePath(mountRoot, fullPath).Replace('\\', '/');
                        string remotePath = "/storage/emulated/0/" + rel;
                        WriteLocalFileStreamingToAndroid(serial, fullPath, remotePath);
                    }
                    catch { }
                });
            }

            watcher.Created += (_, e) =>
            {
                if (Directory.Exists(e.FullPath))
                {
                    try
                    {
                        var attrs = File.GetAttributes(e.FullPath);
                        if ((attrs & FileAttributes.ReparsePoint) == 0)
                        {
                            string rel = Path.GetRelativePath(mountRoot, e.FullPath).Replace('\\', '/');
                            SendControl(serial, new { type = "fs_mutate_request", req_id = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), op = "mkdir", path = "/storage/emulated/0/" + rel });
                        }
                    }
                    catch { }
                }
                else
                {
                    ScheduleDebouncedWrite(e.FullPath);
                }
            };
            watcher.Changed += (_, e) =>
            {
                if (!Directory.Exists(e.FullPath))
                {
                    ScheduleDebouncedWrite(e.FullPath);
                }
            };
            watcher.Deleted += (_, e) =>
            {
                string name = Path.GetFileName(e.FullPath);
                if (IsJunkFileName(name)) return;
                string rel = Path.GetRelativePath(mountRoot, e.FullPath).Replace('\\', '/');
                SendControl(serial, new { type = "fs_mutate_request", req_id = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), op = "delete", path = "/storage/emulated/0/" + rel });
            };
            watcher.Renamed += (_, e) =>
            {
                if (IsJunkFileName(Path.GetFileName(e.FullPath))) return;
                string oldRel = Path.GetRelativePath(mountRoot, e.OldFullPath).Replace('\\', '/');
                string newRel = Path.GetRelativePath(mountRoot, e.FullPath).Replace('\\', '/');
                SendControl(serial, new
                {
                    type = "fs_mutate_request",
                    req_id = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    op = "rename",
                    path = "/storage/emulated/0/" + oldRel,
                    target_path = "/storage/emulated/0/" + newRel
                });
            };
            watcher.EnableRaisingEvents = true;
            _syncWatchers[serial] = watcher;
        }
        catch { }
    }

    public string? GetMountedPath(string serial) => _mountedPaths.GetValueOrDefault(serial);

    public int SyncStartMenuShortcuts(string serial, JsonArray apps)
    {
        string startDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Start Menu", "Programs", "OpenMeld Apps");
        Directory.CreateDirectory(startDir);
        string exePath = Process.GetCurrentProcess().MainModule?.FileName ?? Path.Combine(AppContext.BaseDirectory, "OpenMeld.exe");

        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return 0;
        dynamic? shell = Activator.CreateInstance(shellType);
        if (shell == null) return 0;

        int created = 0;
        foreach (var app in apps)
        {
            bool isSys = app?["is_system"]?.GetValue<bool>() ?? false;
            if (isSys) continue;
            string pkg = app?["package_name"]?.GetValue<string>() ?? "";
            string label = app?["label"]?.GetValue<string>() ?? pkg;
            if (string.IsNullOrWhiteSpace(pkg)) continue;

            string safeName = string.Concat(label.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
            if (string.IsNullOrEmpty(safeName)) safeName = pkg;
            string lnkPath = Path.Combine(startDir, $"{safeName} (Android).lnk");

            try
            {
                dynamic shortcut = shell.CreateShortcut(lnkPath);
                shortcut.TargetPath = exePath;
                shortcut.Arguments = $"--launch-meld {pkg}";
                shortcut.WorkingDirectory = AppContext.BaseDirectory;
                shortcut.Description = $"Open {label} in OpenMeld standalone desktop window";
                shortcut.Save();
                created++;
            }
            catch { }
        }
        Log($"已同步 {created} 个 Android 应用快捷方式至 Windows 开始菜单");
        return created;
    }

    public void ToggleVirtualCamera(string serial, bool enable, bool frontFacing)
    {
        if (enable)
        {
            if (_vcamHandle == IntPtr.Zero)
            {
                _vcamHandle = NativeMethods.om_vcam_start("OpenMeld Android Camera");
            }
            SendControl(serial, new { type = "camera_control", enable = true, front_facing = frontFacing, width = 1280, height = 720, fps = 30 });
            Log($"已启动手机摄像头推流 ({(frontFacing ? "前置" : "后置主摄")} 720p@30fps)");
        }
        else
        {
            SendControl(serial, new { type = "camera_control", enable = false, front_facing = frontFacing, width = 1280, height = 720, fps = 30 });
            if (_vcamHandle != IntPtr.Zero)
            {
                NativeMethods.om_vcam_stop(_vcamHandle);
                _vcamHandle = IntPtr.Zero;
            }
            Log("已停止手机摄像头推流");
        }
    }

    /// <summary>
    /// Synchronizes or pastes Windows Clipboard (Text, Bitmap, or single copied Image file &lt;= 10 MiB)
    /// to Android with RGBA8 pixel-SHA256 ClipboardLedger loop prevention.
    /// </summary>
    public void PushDesktopClipboardToDevice(string serial, bool pasteNow = false, int targetDisplayId = 0)
    {
        if (_engine == IntPtr.Zero || string.IsNullOrEmpty(serial)) return;
        if (!pasteNow && !MeldPreferences.Instance.ClipboardAutoSync) return;
        try
        {
            uint seq = NativeMethods.GetClipboardSequenceNumber();
            if (!pasteNow && ClipboardLedger.IsOwnWrite(seq))
            {
                return;
            }

            ClipboardContent? content = ExtractDesktopClipboardContent();
            if (content == null || !content.CanSend) return;

            if (!pasteNow && !ClipboardLedger.ShouldSend(serial, content, seq))
            {
                return;
            }

            ClipboardLedger.RecordSend(serial, content, pasteNow ? null : seq);

            string? pngB64 = content.PngBytes != null ? Convert.ToBase64String(content.PngBytes) : null;
            if (pasteNow)
            {
                SendControl(serial, new
                {
                    type = "clipboard_update",
                    mime = content.Mime,
                    text = content.Text,
                    image_png_b64 = pngB64,
                    sha256 = content.Sha256Hex,
                    paste_now = true,
                    target_display_id = targetDisplayId
                });
            }
            else
            {
                NativeMethods.meld_set_clipboard(
                    _engine,
                    NativeMethods.Utf8Z(serial),
                    NativeMethods.Utf8Z(content.Mime),
                    content.Text != null ? NativeMethods.Utf8Z(content.Text) : null,
                    pngB64 != null ? NativeMethods.Utf8Z(pngB64) : null);
            }
        }
        catch { }
    }

    public void PushExplicitTextToPhoneClipboard(string serial, string text)
    {
        if (_engine == IntPtr.Zero || string.IsNullOrEmpty(serial) || string.IsNullOrEmpty(text)) return;
        var content = ClipboardContent.FromText(text);
        ClipboardLedger.RecordSend(serial, content, null);
        NativeMethods.meld_set_clipboard(
            _engine,
            NativeMethods.Utf8Z(serial),
            NativeMethods.Utf8Z("text/plain"),
            NativeMethods.Utf8Z(text),
            null);
        Log($"已发送文本至手机剪贴板 ({text.Length} 字符)");
    }

    public static ClipboardContent? ExtractDesktopClipboardContent()
    {
        if (Clipboard.ContainsImage())
        {
            BitmapSource? img = Clipboard.GetImage();
            if (img != null)
            {
                return ClipboardContent.FromBitmap(img);
            }
        }

        if (Clipboard.ContainsFileDropList())
        {
            var files = Clipboard.GetFileDropList();
            if (files.Count == 1 && !string.IsNullOrEmpty(files[0]) && File.Exists(files[0]))
            {
                string path = files[0]!;
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp")
                {
                    var fi = new FileInfo(path);
                    if (fi.Length > 0 && fi.Length <= ClipboardContent.MaxBytes)
                    {
                        byte[]? rawPng = ext == ".png" ? File.ReadAllBytes(path) : null;
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.UriSource = new Uri(path);
                        bmp.EndInit();
                        bmp.Freeze();
                        return ClipboardContent.FromBitmap(bmp, rawPng);
                    }
                }
            }
        }

        if (Clipboard.ContainsText())
        {
            string txt = Clipboard.GetText();
            if (!string.IsNullOrEmpty(txt))
            {
                return ClipboardContent.FromText(txt);
            }
        }

        return null;
    }

    public bool UploadDroppedFileToAndroid(string serial, int displayId, string localFilePath, float dropX, float dropY)
    {
        try
        {
            if (!File.Exists(localFilePath)) return false;
            var fi = new FileInfo(localFilePath);
            string fileName = Path.GetFileName(localFilePath);
            string safeName = string.Concat(fileName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            string remotePath = $"/storage/emulated/0/Download/OpenMeld/{safeName}";

            if (WriteLocalFileStreamingToAndroid(serial, localFilePath, remotePath))
            {
                SendControl(serial, new
                {
                    type = "drag_drop_received_on_android",
                    display_id = displayId,
                    remote_path = remotePath,
                    mime = "*/*",
                    x = dropX,
                    y = dropY
                });
                Log($"已流式拖入发送文件至手机: {remotePath} ({fi.Length / 1024.0:F1} KB)");
                return true;
            }
        }
        catch (Exception ex)
        {
            Log($"文件拖入异常: {ex.Message}");
        }
        return false;
    }

    public string? DownloadAndroidFileToTemp(string serial, string remotePath)
    {
        try
        {
            string outDir = Path.Combine(Path.GetTempPath(), "OpenMeldDragOut");
            Directory.CreateDirectory(outDir);
            string safeFileName = DragOutFileNames.SanitizeSingle(Path.GetFileName(remotePath));
            string localFile = Path.Combine(outDir, safeFileName);

            const uint chunkSize = 1024 * 1024; // 1 MiB streaming chunks (zero 32 MiB single buffer allocation)
            ulong offset = 0;
            using (var fs = new FileStream(localFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] scratch = new byte[65536];
                while (offset < 256UL * 1024 * 1024)
                {
                    int rc = NativeMethods.meld_fs_read_range(
                        _engine,
                        NativeMethods.Utf8Z(serial),
                        NativeMethods.Utf8Z(remotePath),
                        offset,
                        chunkSize,
                        out IntPtr ptr,
                        out UIntPtr len);
                    if (rc != 0 || ptr == IntPtr.Zero)
                    {
                        if (offset == 0) return null;
                        break;
                    }

                    int got = (int)(ulong)len;
                    try
                    {
                        int copied = 0;
                        while (copied < got)
                        {
                            int step = Math.Min(scratch.Length, got - copied);
                            Marshal.Copy(IntPtr.Add(ptr, copied), scratch, 0, step);
                            fs.Write(scratch, 0, step);
                            copied += step;
                        }
                    }
                    finally
                    {
                        NativeMethods.meld_buffer_free(ptr, len);
                    }

                    offset += (ulong)got;
                    if ((uint)got < chunkSize) break;
                }
            }
            return localFile;
        }
        catch
        {
            return null;
        }
    }

    public JsonNode? InspectPackage(string path) => JsonNode.Parse(NativeMethods.InspectPackageJson(path));
    public JsonNode? InstallPackage(string serial, string path) => JsonNode.Parse(NativeMethods.InstallPackageJson(_engine, serial, path));
    public JsonNode? StartWebDesktop(ushort port = 27184) => JsonNode.Parse(NativeMethods.StartWebHost(_engine, port, WebDir));
    public void StopWebDesktop() => NativeMethods.meld_stop_web_host(_engine);

    private void OnNativeControlJson(IntPtr userData, IntPtr serialUtf8, IntPtr jsonUtf8)
    {
        string serial = Marshal.PtrToStringUTF8(serialUtf8) ?? "";
        string json = Marshal.PtrToStringUTF8(jsonUtf8) ?? "{}";
        try
        {
            var node = JsonNode.Parse(json);
            if (node == null) return;
            string type = node["type"]?.GetValue<string>() ?? "";

            if (type == "device_hello")
            {
                int physDpi = node["physical_dpi"]?.GetValue<int>() ?? 420;
                int phoneDpi = node["phone_density_dpi"]?.GetValue<int>() ?? 0;
                if (phoneDpi <= 0) phoneDpi = physDpi > 0 ? physDpi : 420;

                var info = _connectedDevices.GetOrAdd(serial, s => new ConnectedDeviceInfo { Serial = s });
                info.Manufacturer = node["manufacturer"]?.GetValue<string>() ?? "";
                info.Model = node["model"]?.GetValue<string>() ?? serial;
                info.AndroidRelease = node["android_release"]?.GetValue<string>() ?? "";
                info.SdkInt = node["sdk_int"]?.GetValue<int>() ?? 34;
                info.RomFlavor = node["rom_flavor"]?.GetValue<string>() ?? "";
                info.PhysicalWidth = node["physical_width"]?.GetValue<int>() ?? 1080;
                info.PhysicalHeight = node["physical_height"]?.GetValue<int>() ?? 2400;
                info.PhysicalDpi = physDpi;
                info.PhoneDensityDpi = phoneDpi;
                info.CornerRadiusPx = node["corner_radius_px"]?.GetValue<int>() ?? 0;
                info.SupportsMultiDisplay = node["supports_multi_display"]?.GetValue<bool>() ?? true;
                info.SupportsTelephony = node["supports_telephony"]?.GetValue<bool>() ?? true;
                info.SupportsPstnCallAudio = node["supports_pstn_call_audio"]?.GetValue<bool>() ?? true;

                ConnectedDevicesChanged?.Invoke();
                SendControl(serial, new { type = "set_audio_headphone_exception", enabled = MeldPreferences.Instance.AudioHeadphoneYield });
            }
            else if (type == "list_apps_response")
            {
                if (node["apps"] is JsonArray appsArr)
                {
                    _cachedAppsByDevice[serial] = JsonNode.Parse(appsArr.ToJsonString())!.AsArray();
                }
            }
            else if (type == "foreground_app_changed")
            {
                string fgPkg = node["package_name"]?.GetValue<string>() ?? "";
                string fgLbl = node["label"]?.GetValue<string>() ?? fgPkg;
                if (!string.IsNullOrEmpty(fgPkg))
                {
                    _latestForegroundApps[serial] = (fgPkg, fgLbl);
                }
            }
            else if (type == "mcp_activity_step")
            {
                HandleInboundMcpStep(serial, node);
            }
            else if (type == "clipboard_update")
            {
                HandleInboundAndroidClipboard(serial, node);
            }
            else if (type == "open_url_on_host")
            {
                HandleOpenUrlOnHost(serial, node);
            }
            else if (type == "audio_route_changed")
            {
                bool extHp = node["external_headphones"]?.GetValue<bool>() ?? false;
                bool paused = node["forwarding_paused"]?.GetValue<bool>() ?? false;
                if (extHp && paused)
                {
                    Log("检测到手机已连接耳机，音频已自动礼让至手机端播放");
                }
            }
            else if (type == "notification_posted")
            {
                string pkg = node["package_name"]?.GetValue<string>() ?? "";
                string app = node["app_name"]?.GetValue<string>() ?? "Android";
                string title = node["title"]?.GetValue<string>() ?? "";
                string body = node["body"]?.GetValue<string>() ?? "";
                string category = node["category"]?.GetValue<string>() ?? "active";
                bool isAppMuted = MeldPreferences.Instance.IsNotificationPackageMuted(pkg);
                string? otp = node["otp_code"]?.GetValue<string>();
                if (string.IsNullOrEmpty(otp))
                {
                    otp = VerificationCodeExtractor.ExtractCodes(title, body, category, 1).FirstOrDefault();
                    if (!string.IsNullOrEmpty(otp) && node is JsonObject obj)
                    {
                        obj["otp_code"] = otp;
                    }
                }
                if (category != "media" && category != "silent" && !isAppMuted)
                {
                    string toastTitle = !string.IsNullOrEmpty(otp) ? $"[验证码 {otp}] {app} · {title}" : $"{app} · {title}";
                    DesktopToastRequested?.Invoke(toastTitle, body, otp ?? "");
                }
            }
            ControlMessageReceived?.Invoke(serial, node);
        }
        catch { }
    }

    private void HandleInboundMcpStep(string serial, JsonNode node)
    {
        string id = node["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N");
        string taskName = node["task_name"]?.GetValue<string>() ?? "Android Use AI 任务";
        string cmd = node["command"]?.GetValue<string>() ?? "observe";
        string state = node["state"]?.GetValue<string>() ?? "completed";
        string summary = node["summary"]?.GetValue<string>() ?? cmd;
        string pkg = node["package_name"]?.GetValue<string>() ?? "";
        int? refId = node["ref"]?.GetValue<int>();

        Rect? bounds = null;
        if (node["bounds_left"] != null && node["bounds_top"] != null && node["bounds_right"] != null && node["bounds_bottom"] != null)
        {
            double l = node["bounds_left"]!.GetValue<double>();
            double t = node["bounds_top"]!.GetValue<double>();
            double r = node["bounds_right"]!.GetValue<double>();
            double b = node["bounds_bottom"]!.GetValue<double>();
            if (r > l && b > t) bounds = new Rect(l, t, r - l, b - t);
        }

        Point? tap = null;
        if (node["x"] != null && node["y"] != null)
        {
            tap = new Point(node["x"]!.GetValue<double>(), node["y"]!.GetValue<double>());
        }

        Point? swipeEnd = null;
        if (node["end_x"] != null && node["end_y"] != null)
        {
            swipeEnd = new Point(node["end_x"]!.GetValue<double>(), node["end_y"]!.GetValue<double>());
        }

        RecordMcpStep(serial, new McpStepRecord
        {
            Id = id,
            TaskName = taskName,
            Command = cmd,
            State = state,
            Summary = summary,
            PackageName = pkg,
            RefId = refId,
            ElementBoundsPx = bounds,
            TapPx = tap,
            SwipeEndPx = swipeEnd
        });
    }

    private void HandleInboundAndroidClipboard(string serial, JsonNode node)
    {
        string? txt = node["text"]?.GetValue<string>();
        string? imgB64 = node["image_png_b64"]?.GetValue<string>();

        if (!string.IsNullOrEmpty(imgB64))
        {
            byte[] pngBytes = Convert.FromBase64String(imgB64);
            if (pngBytes.Length == 0 || pngBytes.Length > ClipboardContent.MaxBytes) return;

            using var ms = new MemoryStream(pngBytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            string pixelSha = ClipboardContent.ComputePixelSha256(bmp);
            Directory.CreateDirectory(ClipboardTempDir);
            string pngPath = Path.Combine(ClipboardTempDir, $"Clip_{pixelSha[..16]}.png");
            File.WriteAllBytes(pngPath, pngBytes);

            var contentObj = ClipboardContent.FromBitmap(bmp, pngBytes);
            if (contentObj != null)
            {
                _latestDeviceClipboards[serial] = new DeviceClipboardSnapshot
                {
                    Content = contentObj,
                    ImageBitmap = bmp,
                    TempPngPath = pngPath,
                    ReceivedAt = DateTimeOffset.Now
                };
                DeviceClipboardChanged?.Invoke(serial);
            }

            if (!MeldPreferences.Instance.ClipboardAutoSync) return;
            if (!ClipboardLedger.AcceptDevice(serial, "image:" + pixelSha)) return;

            WriteSnapshotToWindowsClipboard(bmp, pngPath, null);
        }
        else if (!string.IsNullOrEmpty(txt))
        {
            var contentObj = ClipboardContent.FromText(txt);
            _latestDeviceClipboards[serial] = new DeviceClipboardSnapshot
            {
                Content = contentObj,
                ReceivedAt = DateTimeOffset.Now
            };
            DeviceClipboardChanged?.Invoke(serial);

            if (!MeldPreferences.Instance.ClipboardAutoSync) return;
            if (!ClipboardLedger.AcceptDevice(serial, "text:" + txt)) return;
            WriteSnapshotToWindowsClipboard(null, null, txt);
        }
    }

    public void CopyDeviceSnapshotToWindowsClipboard(DeviceClipboardSnapshot snapshot)
    {
        if (snapshot.ImageBitmap != null)
        {
            string? pngPath = snapshot.TempPngPath;
            if (string.IsNullOrEmpty(pngPath) && snapshot.Content.PngBytes is { Length: > 0 })
            {
                Directory.CreateDirectory(ClipboardTempDir);
                pngPath = Path.Combine(ClipboardTempDir, $"Clip_{snapshot.Content.Sha256Hex[..Math.Min(16, snapshot.Content.Sha256Hex.Length)]}.png");
                File.WriteAllBytes(pngPath, snapshot.Content.PngBytes);
            }
            WriteSnapshotToWindowsClipboard(snapshot.ImageBitmap, pngPath, null);
        }
        else if (!string.IsNullOrEmpty(snapshot.Content.Text))
        {
            WriteSnapshotToWindowsClipboard(null, null, snapshot.Content.Text);
        }
    }

    private void WriteSnapshotToWindowsClipboard(BitmapSource? bmp, string? pngPath, string? text)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (bmp != null)
                {
                    var dataObj = new DataObject();
                    dataObj.SetImage(bmp);
                    if (!string.IsNullOrEmpty(pngPath) && File.Exists(pngPath))
                    {
                        var dropList = new StringCollection { pngPath };
                        dataObj.SetFileDropList(dropList);
                    }
                    Clipboard.SetDataObject(dataObj, true);
                    ClipboardLedger.RecordWrite(NativeMethods.GetClipboardSequenceNumber());
                }
                else if (!string.IsNullOrEmpty(text))
                {
                    Clipboard.SetText(text);
                    ClipboardLedger.RecordWrite(NativeMethods.GetClipboardSequenceNumber());
                }
            }
            catch { }
        });
    }

    private void HandleOpenUrlOnHost(string serial, JsonNode node)
    {
        ulong reqId = node["request_id"]?.GetValue<ulong>() ?? 0;
        string url = (node["url"]?.GetValue<string>() ?? "").Trim();
        bool opened = false;

        if (MeldPreferences.Instance.FusionOpenLinksOnPc
            && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            && uri.Scheme.ToLowerInvariant() is "http" or "https" or "mailto")
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                opened = true;
                Log($"已在电脑默认浏览器打开手机链接: {uri.AbsoluteUri}");
            }
            catch { }
        }
        SendControl(serial, new { type = "open_url_result", request_id = reqId, opened });
    }

    private void OnNativeBinaryFrame(IntPtr userData, IntPtr serialUtf8, byte frameType, IntPtr dataPtr, UIntPtr dataLen)
    {
        int totalLen = (int)(ulong)dataLen;
        if (dataPtr == IntPtr.Zero || totalLen <= 0) return;
        string serial = Marshal.PtrToStringUTF8(serialUtf8) ?? "";

        if (frameType == 0x02 && totalLen > 17)
        {
            byte[] header = new byte[17];
            Marshal.Copy(dataPtr, header, 0, 17);
            int displayId = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
            long ptsUs = 0;
            for (int i = 0; i < 8; i++) ptsUs = (ptsUs << 8) | header[4 + i];
            byte flags = header[12];
            int width = (header[13] << 8) | header[14];
            int height = (header[15] << 8) | header[16];

            int nalLen = totalLen - 17;
            byte[] nal = new byte[nalLen];
            Marshal.Copy(IntPtr.Add(dataPtr, 17), nal, 0, nalLen);
            var pkt = new VideoPacket
            {
                DisplayId = displayId,
                PtsUs = ptsUs,
                IsKeyframe = (flags & 0x01) != 0,
                IsConfig = (flags & 0x02) != 0,
                Width = width,
                Height = height,
                NalBytes = nal
            };
            if (pkt.IsConfig) _cachedSpsPps[(serial, displayId)] = pkt;
            else if (pkt.IsKeyframe) _cachedKeyframes[(serial, displayId)] = pkt;

            if (_videoSinks.TryGetValue((serial, displayId), out var sink))
            {
                sink(pkt);
            }
        }
        else if (frameType == 0x03 && totalLen > 14)
        {
            int pcmLen = totalLen - 14;
            IntPtr pcmPtr = IntPtr.Add(dataPtr, 14);
            if (_audioPlayer != IntPtr.Zero)
            {
                NativeMethods.om_audio_player_submit_pcm16(_audioPlayer, pcmPtr, (uint)pcmLen);
            }
            if (CallAudio.IsRecordingCall)
            {
                byte[] pcmCopy = new byte[pcmLen];
                Marshal.Copy(pcmPtr, pcmCopy, 0, pcmLen);
                CallAudio.AppendCallAudioPcm16(pcmCopy);
            }
        }
        else if (frameType == 0x0A && totalLen > 9)
        {
            // FrameType 0x0A = CallAudioPcm: [direction: u8 (0=Downlink Phone->PC, 1=Uplink)][pts_us: i64_be][pcm16le_16khz_mono...]
            byte direction = Marshal.ReadByte(dataPtr, 0);
            if (direction == 0 && MeldPreferences.Instance.PhoneCallsEnabled)
            {
                DirectCalls.SubmitDownlinkPcm16(serial, IntPtr.Add(dataPtr, 9), totalLen - 9);
            }
        }
        else if (frameType == 0x06 && totalLen > 13 && CameraFrameSink != null)
        {
            byte[] hdr = new byte[13];
            Marshal.Copy(dataPtr, hdr, 0, 13);
            bool front = hdr[0] != 0;
            int w = (hdr[1] << 8) | hdr[2];
            int h = (hdr[3] << 8) | hdr[4];
            byte[] nal = new byte[totalLen - 13];
            Marshal.Copy(IntPtr.Add(dataPtr, 13), nal, 0, nal.Length);
            CameraFrameSink(front, w, h, nal);
        }
        else if (frameType == 0x07 && totalLen > 8)
        {
            byte[] hdr = new byte[8];
            Marshal.Copy(dataPtr, hdr, 0, 8);
            int widgetId = (hdr[0] << 24) | (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];
            int w = (hdr[4] << 8) | hdr[5];
            int h = (hdr[6] << 8) | hdr[7];
            byte[] png = new byte[totalLen - 8];
            Marshal.Copy(IntPtr.Add(dataPtr, 8), png, 0, png.Length);
            if (_widgetSinks.TryGetValue(widgetId, out var wSink)) wSink(w, h, png);
            else UnboundWidgetFrameReceived?.Invoke(serial, widgetId, w, h, png);
        }
    }

    /// <summary>
    /// Comprehensive live hardware E2E verification (--verify-device &lt;serial&gt;):
    /// 1) Minimum safe volume clamp (1/15),
    /// 2) DeviceHello with phone_density_dpi,
    /// 3) 70+ app icons decoded,
    /// 4) External-process Explorer Cloud Files Download recursive enumeration + hydration + om_cf_enable_dir_population,
    /// 5) MirrorViewport.ForWindow + MirrorViewport.Compatible live VirtualDisplay resize,
    /// 6) Real English + Chinese typing into org.openmeld.helper's EditText via input_test_echo.
    /// </summary>
    public async Task<int> RunAutomatedDeviceVerificationAsync(string serial)
    {
        Console.WriteLine($"[VERIFY-V3] Starting comprehensive OpenMeld E2E verification on {serial}...");
        var tcsHello = new TaskCompletionSource<JsonNode>();
        var tcsOpened = new TaskCompletionSource<int>();
        var tcsResizedForWindow = new TaskCompletionSource<(int W, int H)>();
        var tcsResizedCompatible = new TaskCompletionSource<(int W, int H)>();
        var tcsApps = new TaskCompletionSource<int>();
        var tcsTypedEcho = new TaskCompletionSource<string>();
        string latestInputEcho = "";

        int portraitFrames = 0;
        int landscapeFrames = 0;
        int compatibleFrames = 0;
        int currentMode = 0; // 0 = initial, 1 = ForWindow landscape, 2 = Compatible portrait

        var landscapeVp = MirrorViewport.ForWindow(1280, 720, 1.5, 1.0);
        MirrorViewport compatibleVp = default;

        ControlMessageReceived += (s, node) =>
        {
            if (s != serial) return;
            string t = node["type"]?.GetValue<string>() ?? "";
            if (t == "device_hello") tcsHello.TrySetResult(node);
            else if (t == "list_apps_response")
            {
                int withIcons = node["apps"]?.AsArray().Count(a => !string.IsNullOrEmpty(a?["icon_png_b64"]?.GetValue<string>())) ?? 0;
                tcsApps.TrySetResult(withIcons);
            }
            else if (t == "display_opened" && (node["is_virtual"]?.GetValue<bool>() ?? false))
            {
                int id = node["display_id"]?.GetValue<int>() ?? -1;
                int w = node["width"]?.GetValue<int>() ?? 0;
                int h = node["height"]?.GetValue<int>() ?? 0;
                if (!tcsOpened.Task.IsCompleted) tcsOpened.TrySetResult(id);
                else if (Volatile.Read(ref currentMode) == 1 && w == landscapeVp.Width && h == landscapeVp.Height)
                {
                    tcsResizedForWindow.TrySetResult((w, h));
                }
                else if (Volatile.Read(ref currentMode) == 2 && compatibleVp.Width > 0 && w == compatibleVp.Width && h == compatibleVp.Height)
                {
                    tcsResizedCompatible.TrySetResult((w, h));
                }
            }
            else if (t == "input_test_echo")
            {
                string echo = node["text"]?.GetValue<string>() ?? "";
                latestInputEcho = echo;
                if (echo.Contains("OpenMeld123") && echo.Contains("中文输入OK"))
                {
                    tcsTypedEcho.TrySetResult(echo);
                }
            }
        };

        NativeMethods.EnforceSafeMinVolume(_engine, serial);
        var conn = ConnectUsb(serial);
        if (conn?["ok"]?.GetValue<bool>() != true) return 2;

        var hello = await Task.WhenAny(tcsHello.Task, Task.Delay(6000)) == tcsHello.Task ? await tcsHello.Task : null;
        if (hello == null) return 3;
        int phoneDensityDpi = GetDevicePhoneDensityDpi(serial);
        Console.WriteLine($"[VERIFY-V3] DeviceHello OK: {hello["model"]} ({hello["physical_width"]}x{hello["physical_height"]}, phone_density_dpi={phoneDensityDpi})");

        // Verify app icons
        SendControl(serial, new { type = "list_apps_request", include_icons = true });
        int iconCount = await Task.WhenAny(tcsApps.Task, Task.Delay(12000)) == tcsApps.Task ? await tcsApps.Task : 0;
        Console.WriteLine($"[VERIFY-V3] App icons decoded: {iconCount}");

        // Verify recursive Explorer Cloud Files subfolder hydration & file roundtrip
        string modelLabel = hello["model"]?.GetValue<string>() ?? serial;
        string? mountPath = await MountDeviceInExplorerAsync(serial, modelLabel);
        byte[] testPayload = Encoding.UTF8.GetBytes("OpenMeld Explorer CloudFiles Hydration OK 2026");
        string remoteTestFile = "/storage/emulated/0/Download/openmeld_cf_verify.txt";
        NativeMethods.meld_fs_write_file(_engine, NativeMethods.Utf8Z(serial), NativeMethods.Utf8Z(remoteTestFile), testPayload, (UIntPtr)testPayload.Length);

        string localDownloadDir = Path.Combine(mountPath!, "Download");
        string hydratedFile = Path.Combine(localDownloadDir, "openmeld_cf_verify.txt");
        string hydratedText = "";
        int subCount = 0;
        try
        {
            var extPsi = new ProcessStartInfo("cmd.exe", $"/c dir /b \"{localDownloadDir}\" & echo ---HYDRATE--- & type \"{hydratedFile}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var extProc = Process.Start(extPsi);
            if (extProc != null && extProc.WaitForExit(8000))
            {
                string extOut = extProc.StandardOutput.ReadToEnd();
                string[] split = extOut.Split("---HYDRATE---");
                if (split.Length >= 2)
                {
                    subCount = split[0].Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
                    hydratedText = split[1].Trim();
                }
            }
            else
            {
                extProc?.Kill();
            }
        }
        catch { }
        Console.WriteLine($"[VERIFY-V3] Recursive Explorer Subfolder 'Download' entries={subCount}, HydratedText='{hydratedText}'");
        SendControl(serial, new { type = "fs_mutate_request", req_id = 777UL, op = "delete", path = remoteTestFile });
        if (!hydratedText.Contains("Hydration OK")) return 4;

        // Open Fusion VirtualDisplay using MirrorViewport.ForWindow
        var initialVp = MirrorViewport.ForWindow(720, 1080, 2.0, 1.0);
        SendControl(serial, new
        {
            type = "open_meld_app_display",
            package_name = "org.openmeld.helper",
            width = initialVp.Width,
            height = initialVp.Height,
            dpi = initialVp.DensityDpi,
            bitrate_bps = 4_000_000,
            pins_density = false
        });
        int vdId = await Task.WhenAny(tcsOpened.Task, Task.Delay(8000)) == tcsOpened.Task ? await tcsOpened.Task : -1;
        if (vdId <= 0) return 5;

        compatibleVp = MirrorViewport.Compatible(720, 1280, phoneDensityDpi, 1.0);

        RegisterVideoSink(serial, vdId, pkt =>
        {
            int mode = Volatile.Read(ref currentMode);
            if (mode == 0) Interlocked.Increment(ref portraitFrames);
            else if (mode == 1 && pkt.Width == landscapeVp.Width && pkt.Height == landscapeVp.Height) Interlocked.Increment(ref landscapeFrames);
            else if (mode == 2 && pkt.Width == compatibleVp.Width && pkt.Height == compatibleVp.Height) Interlocked.Increment(ref compatibleFrames);
        });

        for (int i = 0; i < 15 && Volatile.Read(ref portraitFrames) < 3; i++) await Task.Delay(200);
        Console.WriteLine($"[VERIFY-V3] Fusion Display {vdId} ForWindow ({initialVp.Width}x{initialVp.Height}@{initialVp.DensityDpi}dpi) frames={portraitFrames}");
        if (portraitFrames <= 0) return 6;

        // Tap EditText with timed input and commit English + Chinese text
        await Task.Delay(700);
        SendFastInputTimed(serial, 0, vdId, 0, 1, 360f, 125f, 0f, 0f, 0f, 0f, 0, 0, 0u);
        await Task.Delay(40);
        SendFastInputTimed(serial, 0, vdId, 1, 1, 360f, 125f, 0f, 0f, 0f, 0f, 0, 0, 40_000u);
        await Task.Delay(350);
        SendControl(serial, new { type = "ime_commit_text", display_id = vdId, text = "OpenMeld123" });
        await Task.Delay(250);
        SendControl(serial, new { type = "ime_commit_text", display_id = vdId, text = "中文输入OK" });
        bool echoOk = await Task.WhenAny(tcsTypedEcho.Task, Task.Delay(4500)) == tcsTypedEcho.Task;
        Console.WriteLine($"[VERIFY-V3] Real Android EditText Received Text: '{latestInputEcho}' (verified={echoOk})");
        if (!echoOk) return 8;

        // Live Resize #1: MirrorViewport.ForWindow Landscape (pins_density = false)
        Interlocked.Exchange(ref currentMode, 1);
        SendControl(serial, new
        {
            type = "resize_virtual_display",
            display_id = vdId,
            width = landscapeVp.Width,
            height = landscapeVp.Height,
            dpi = landscapeVp.DensityDpi,
            pins_density = false
        });
        bool resize1Ack = await Task.WhenAny(tcsResizedForWindow.Task, Task.Delay(6000)) == tcsResizedForWindow.Task;
        for (int i = 0; i < 15 && Volatile.Read(ref landscapeFrames) < 2; i++) await Task.Delay(200);
        Console.WriteLine($"[VERIFY-V3] Live Resize ForWindow ({landscapeVp.Width}x{landscapeVp.Height}@{landscapeVp.DensityDpi}dpi) ack={resize1Ack}, frames={landscapeFrames}");
        if (!resize1Ack || landscapeFrames <= 0)
        {
            SendControl(serial, new { type = "close_display", display_id = vdId });
            UnregisterVideoSink(serial, vdId);
            return 7;
        }

        // Live Resize #2: MirrorViewport.Compatible (pins_density = true)
        Interlocked.Exchange(ref currentMode, 2);
        SendControl(serial, new
        {
            type = "resize_virtual_display",
            display_id = vdId,
            width = compatibleVp.Width,
            height = compatibleVp.Height,
            dpi = compatibleVp.DensityDpi,
            pins_density = true
        });
        bool resize2Ack = await Task.WhenAny(tcsResizedCompatible.Task, Task.Delay(6000)) == tcsResizedCompatible.Task;
        for (int i = 0; i < 15 && Volatile.Read(ref compatibleFrames) < 2; i++) await Task.Delay(200);
        Console.WriteLine($"[VERIFY-V3] Live Resize Compatible ({compatibleVp.Width}x{compatibleVp.Height}@{compatibleVp.DensityDpi}dpi, pins_density=true) ack={resize2Ack}, frames={compatibleFrames}");

        SendControl(serial, new { type = "close_display", display_id = vdId });
        UnregisterVideoSink(serial, vdId);

        if (!resize2Ack || compatibleFrames <= 0) return 9;
        Console.WriteLine("[VERIFY-V3] ALL COMPREHENSIVE E2E HARDWARE CHECKS PASSED!");
        return 0;
    }

    public void Dispose()
    {
        DirectCalls.Dispose();
        CallAudio.Dispose();
        foreach (var w in _syncWatchers.Values)
        {
            try { w.Dispose(); } catch { }
        }
        _syncWatchers.Clear();
        if (_vcamHandle != IntPtr.Zero)
        {
            NativeMethods.om_vcam_stop(_vcamHandle);
            _vcamHandle = IntPtr.Zero;
        }
        if (_audioPlayer != IntPtr.Zero)
        {
            NativeMethods.om_audio_player_destroy(_audioPlayer);
            _audioPlayer = IntPtr.Zero;
        }
        foreach (var kv in _cfMountHandles)
        {
            NativeMethods.om_cf_unmount_device(kv.Value);
        }
        _cfMountHandles.Clear();
        IntPtr eng = Interlocked.Exchange(ref _engine, IntPtr.Zero);
        if (eng != IntPtr.Zero)
        {
            lock (_mountGate)
            {
                NativeMethods.meld_engine_destroy(eng);
            }
        }
    }
}
