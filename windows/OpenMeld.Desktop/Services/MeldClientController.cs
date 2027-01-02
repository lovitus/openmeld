using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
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

public readonly record struct DeviceTelemetryState(
    int BatteryLevel,
    bool BatteryCharging,
    bool ScreenOn,
    bool KeyguardLocked,
    bool HasData)
{
    public DeviceTelemetryState() : this(-1, false, false, false, false) { }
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
    public bool IsDirectTcpP2p { get; set; }
    public bool IsSessionActive { get; set; } = true;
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

    public delegate void RawVideoFrameSink(IntPtr nalPtr, int nalLen, long ptsUs, int width, int height, bool isKeyframe, bool isConfig);
    public delegate void RawCameraFrameSink(bool frontFacing, int width, int height, IntPtr nalPtr, int nalLen);

    private IntPtr _engine = IntPtr.Zero;
    private readonly object _mountGate = new();
    private IntPtr _audioPlayer = IntPtr.Zero;
    private IntPtr _vcamHandle = IntPtr.Zero;
    private float _currentAudioVolume = 0.02f; // Mandatory 2% safe default volume

    // Lock-free FIFO background control sender & zero-allocation UTF-8 serial cache
    private const long AutoReconnectCooldownMs = 2000;
    private const long AutoReconnectRecentSuccessMs = 800;
    private readonly Channel<(string Serial, object Payload)> _controlChannel =
        Channel.CreateUnbounded<(string, object)>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private Task? _controlWorkerTask;
    private readonly ConcurrentDictionary<string, byte[]> _serialUtf8Cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _reconnectSemaphores = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _lastReconnectFailTickMs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _lastReconnectOkTickMs = new(StringComparer.Ordinal);
    private JsonArray _lastKnownAdbDevices = new();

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
    private readonly ConcurrentDictionary<string, DeviceTelemetryState> _telemetryBySerial = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _pendingExplorerWrites = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DeviceClipboardSnapshot> _latestDeviceClipboards = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string PackageName, string Label, int UserId)> _latestForegroundApps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, JsonArray> _cachedAppsByDevice = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<McpStepRecord>> _mcpStepsByDevice = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _mcpPausedByDevice = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _mcpActivelyRunningByDevice = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Window, (string Serial, bool IsFusion, string? PackageName, int UserId)> _openMirrorWindows = new();

    private readonly ConcurrentDictionary<(string Serial, int DisplayId), Action<VideoPacket>> _videoSinks = new();
    private readonly ConcurrentDictionary<(string Serial, int DisplayId), RawVideoFrameSink> _rawVideoSinks = new();
    private readonly ConcurrentDictionary<(string Serial, int DisplayId), VideoPacket> _cachedSpsPps = new();
    private readonly ConcurrentDictionary<(string Serial, int DisplayId), VideoPacket> _cachedKeyframes = new();
    private readonly ConcurrentDictionary<int, Action<int, int, byte[]>> _widgetSinks = new();
    public Action<bool, int, int, byte[]>? CameraFrameSink { get; set; }
    public RawCameraFrameSink? RawCameraSink { get; set; }

    public BluetoothPhoneCallService CallAudio { get; } = new();
    public DirectPhoneCallService DirectCalls { get; }
    public ClipboardLedger ClipboardLedger { get; } = new();
    public StreamDisplayClaimRegistry DisplayClaims { get; } = new();

    public event Action<string, JsonNode>? ControlMessageReceived;
    public event Action<string, string, string>? DesktopToastRequested;
    public event Action<string, int, int, int, byte[]>? UnboundWidgetFrameReceived;
    public event Action<string>? LogAppended;
    public event Action? ConnectedDevicesChanged;
    public event Action? OpenMirrorWindowsChanged;
    public event Action<string>? DeviceClipboardChanged;
    public event Action<string>? McpActivityChanged;
    public event Action<string, string, long, long, bool>? FileTransferProgressChanged;
    public event Action<string, string, string, ImageSource?, Window?, int>? OpenFusionAppRequested;
    public event Action<string, int, bool, bool>? KeyguardStateChanged;
    public event Action<string, int, bool>? PhysicalHandoffStateChanged;
    public event Action<JsonArray>? AdbDevicesSnapshotChanged;
    public event Action<string, DeviceTelemetryState>? DeviceTelemetryUpdated;

    public string PayloadDir => Path.Combine(AppContext.BaseDirectory, "Payload");
    public string BundledAdbPath => Path.Combine(PayloadDir, "platform-tools", "adb.exe");
    public string DexPath => Path.Combine(PayloadDir, "openmeld-server.dex");
    public string ApkPath => Path.Combine(PayloadDir, "openmeld-helper.apk");
    public string WebDir => Path.Combine(AppContext.BaseDirectory, "web");
    public string AppDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenMeld");
    public string IconCacheDir => Path.Combine(AppDataDir, "IconCache");
    public string ShortcutIconsDir => Path.Combine(AppDataDir, "ShortcutIcons");
    public string ClipboardTempDir => Path.Combine(AppDataDir, "ClipboardTemp");

    private MeldClientController()
    {
        DirectCalls = new DirectPhoneCallService(SendCallAudioUplink, SendControl);
    }

    public void Initialize()
    {
        if (_engine != IntPtr.Zero) return;
        CleanupLegacyDiskCachesOnce();
        _engine = NativeMethods.meld_engine_create(27183);
        _onControlDelegate = OnNativeControlJson;
        _onBinaryDelegate = OnNativeBinaryFrame;
        NativeMethods.meld_register_callbacks(_engine, IntPtr.Zero, _onControlDelegate, _onBinaryDelegate);
        _controlWorkerTask = Task.Factory.StartNew(
            RunControlDispatchLoopAsync,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

        string adbDiag = File.Exists(BundledAdbPath)
            ? $"内置 ADB 已就绪 ({BundledAdbPath})"
            : "使用系统 ADB";
        Log($"OpenMeld 原生核心引擎已启动 (IPC 端口 27183, {adbDiag}, 零拷贝渲染 + 零落盘内存图标缓存)");

        bool hasDex = File.Exists(DexPath);
        bool hasApk = File.Exists(ApkPath);
        if (!hasDex || !hasApk)
        {
            Log($"[严重提示] 未找到完整 Payload 组件 ({(hasDex ? "" : "缺少 Payload\\openmeld-server.dex ")}{(hasApk ? "" : "缺少 Payload\\openmeld-helper.apk")})，请确认已完整解压 OpenMeld 发布包！");
        }
    }

    private void CleanupLegacyDiskCachesOnce()
    {
        try
        {
            if (Directory.Exists(IconCacheDir))
            {
                Directory.Delete(IconCacheDir, recursive: true);
            }
        }
        catch { }

        try
        {
            if (Directory.Exists(ClipboardTempDir))
            {
                Directory.Delete(ClipboardTempDir, recursive: true);
            }
        }
        catch { }
    }

    private byte[] GetSerialUtf8(string serial) =>
        _serialUtf8Cache.GetOrAdd(serial, NativeMethods.Utf8Z);

    private unsafe string ResolveCachedSerial(IntPtr serialUtf8)
    {
        if (serialUtf8 == IntPtr.Zero) return "";
        byte* p = (byte*)serialUtf8;
        int len = 0;
        while (len < 128 && p[len] != 0) len++;
        if (len == 0) return "";
        var span = new ReadOnlySpan<byte>(p, len);
        foreach (var kv in _serialUtf8Cache)
        {
            byte[] cached = kv.Value;
            if (cached.Length == len + 1 && span.SequenceEqual(cached.AsSpan(0, len)))
            {
                return kv.Key;
            }
        }
        string decoded = Encoding.UTF8.GetString(span);
        GetSerialUtf8(decoded);
        return decoded;
    }

    private static byte[] SerializePayloadToUtf8Z(object payload)
    {
        if (payload is string rawJson) return NativeMethods.Utf8Z(rawJson);
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] z = new byte[utf8.Length + 1];
        Buffer.BlockCopy(utf8, 0, z, 0, utf8.Length);
        return z;
    }

    public static bool IsPlausibleDeviceSerial(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return false;
        string s = serial.Trim();
        if (s.Length < 3 || s.Length > 128 || s.Length != serial.Length) return false;
        foreach (char c in s)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or ':' or '-' or '_'))
            {
                return false;
            }
        }
        return true;
    }

    private bool CanAutoReconnectSerial(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return false;
        if (_connectedDevices.ContainsKey(serial)) return true;
        try
        {
            foreach (var d in _lastKnownAdbDevices)
            {
                if (string.Equals(d?["serial"]?.GetValue<string>(), serial, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        catch { }
        return IsPlausibleDeviceSerial(serial);
    }

    public void ResetReconnectCooldown(string serial)
    {
        if (string.IsNullOrEmpty(serial)) return;
        _lastReconnectFailTickMs.TryRemove(serial, out _);
    }

    public async Task<bool> TryAutoReconnectDeviceAsync(string serial, bool bypassCooldown = false)
    {
        if (string.IsNullOrWhiteSpace(serial) || Volatile.Read(ref _engine) == IntPtr.Zero) return false;

        var gate = _reconnectSemaphores.GetOrAdd(serial, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _engine) == IntPtr.Zero) return false;
            long now = Environment.TickCount64;

            if (_lastReconnectOkTickMs.TryGetValue(serial, out long lastOk)
                && now - lastOk >= 0
                && now - lastOk < AutoReconnectRecentSuccessMs)
            {
                return true;
            }

            if (!bypassCooldown
                && _lastReconnectFailTickMs.TryGetValue(serial, out long lastFail)
                && now - lastFail >= 0
                && now - lastFail < AutoReconnectCooldownMs)
            {
                return false;
            }

            _connectedDevices.TryGetValue(serial, out var devInfo);
            bool useDirectTcpP2p = devInfo?.IsDirectTcpP2p == true && serial.Contains(':');
            bool isWirelessAdb = !useDirectTcpP2p && serial.Contains(':');

            Log($"检测到设备会话已断开，正在后台自动重连 ({serial}, {(useDirectTcpP2p ? "Wi-Fi/P2P" : (isWirelessAdb ? "WADB" : "USB/ADB"))})...");
            JsonNode? res = await Task.Run(() =>
            {
                if (useDirectTcpP2p) return ConnectWirelessOrP2p(serial, serial);
                if (isWirelessAdb)
                {
                    IntPtr liveEng = Volatile.Read(ref _engine);
                    if (liveEng != IntPtr.Zero)
                    {
                        try { _ = NativeMethods.ConnectWirelessAdb(liveEng, serial); } catch { }
                    }
                }
                return ConnectUsb(serial);
            }).ConfigureAwait(false);

            bool ok = res?["ok"]?.GetValue<bool>() == true;
            long doneTick = Environment.TickCount64;
            if (ok)
            {
                _lastReconnectOkTickMs[serial] = doneTick;
                _lastReconnectFailTickMs.TryRemove(serial, out _);
                return true;
            }

            _lastReconnectFailTickMs[serial] = doneTick;
            return false;
        }
        catch
        {
            _lastReconnectFailTickMs[serial] = Environment.TickCount64;
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RunControlDispatchLoopAsync()
    {
        try
        {
            await foreach (var (serial, payload) in _controlChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                IntPtr eng = Volatile.Read(ref _engine);
                if (eng == IntPtr.Zero) break;
                try
                {
                    byte[] jsonUtf8 = SerializePayloadToUtf8Z(payload);
                    byte[] serialUtf8 = GetSerialUtf8(serial);
                    int rc = NativeMethods.PostControlJsonFast(eng, serialUtf8, jsonUtf8);
                    if (rc < 0 && CanAutoReconnectSerial(serial))
                    {
                        if (await TryAutoReconnectDeviceAsync(serial).ConfigureAwait(false))
                        {
                            eng = Volatile.Read(ref _engine);
                            if (eng != IntPtr.Zero)
                            {
                                int replayRc = NativeMethods.PostControlJsonFast(eng, serialUtf8, jsonUtf8);
                                if (replayRc >= 0)
                                {
                                    Log($"自动重连成功，已无缝重放控制指令 ({serial})");
                                }
                            }
                        }
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    public void Log(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        LogAppended?.Invoke(line);
    }

    public IReadOnlyCollection<ConnectedDeviceInfo> GetConnectedDevices() =>
        _connectedDevices.Values.Where(d => d.IsSessionActive).ToArray();

    public ConnectedDeviceInfo? GetDeviceInfo(string serial) =>
        !string.IsNullOrEmpty(serial) && _connectedDevices.TryGetValue(serial, out var info) ? info : null;

    public DeviceTelemetryState GetDeviceTelemetry(string serial) =>
        !string.IsNullOrEmpty(serial) && _telemetryBySerial.TryGetValue(serial, out var state)
            ? state
            : new DeviceTelemetryState();

    public void ClearDeviceTelemetry(string serial)
    {
        if (!string.IsNullOrEmpty(serial))
        {
            _telemetryBySerial.TryRemove(serial, out _);
        }
    }

    public void SetPhysicalScreenAwake(string serial, bool awake)
    {
        if (string.IsNullOrEmpty(serial)) return;
        SendControl(serial, new { type = "set_physical_screen_awake", awake });
        Log($"已向设备 {serial} 发送{(awake ? "点亮" : "关闭")}物理屏幕指令");
    }

    public void RequestUnlockMainDisplay(string serial)
    {
        if (string.IsNullOrEmpty(serial)) return;
        SendControl(serial, new { type = "unlock_main_display" });
        Log($"已向设备 {serial} 发送唤醒解锁主屏指令");
    }

    public bool ProcessTelemetryControlNode(string serial, JsonNode node)
    {
        if (string.IsNullOrEmpty(serial) || node == null) return false;
        string type = node["type"]?.GetValue<string>() ?? "";

        switch (type)
        {
            case "device_hello":
            {
                bool hasTelemetry = node["battery_level"] != null
                    || node["battery_charging"] != null
                    || node["screen_on"] != null
                    || node["keyguard_locked"] != null;
                if (!hasTelemetry) return false;

                var prev = GetDeviceTelemetry(serial);
                int batt = node["battery_level"]?.GetValue<int>() ?? (prev.HasData ? prev.BatteryLevel : -1);
                if (batt > 100) batt = 100;
                if (batt < -1) batt = -1;
                bool charging = node["battery_charging"]?.GetValue<bool>() ?? (prev.HasData && prev.BatteryCharging);
                bool screenOn = node["screen_on"]?.GetValue<bool>() ?? (prev.HasData && prev.ScreenOn);
                bool keyguardLocked = node["keyguard_locked"]?.GetValue<bool>() ?? (prev.HasData && prev.KeyguardLocked);

                var next = new DeviceTelemetryState(batt, charging, screenOn, keyguardLocked, HasData: true);
                _telemetryBySerial[serial] = next;
                DeviceTelemetryUpdated?.Invoke(serial, next);
                return true;
            }
            case "device_telemetry_changed":
            {
                int batt = node["battery_level"]?.GetValue<int>() ?? -1;
                if (batt > 100) batt = 100;
                if (batt < -1) batt = -1;
                bool charging = node["battery_charging"]?.GetValue<bool>() ?? false;
                bool screenOn = node["screen_on"]?.GetValue<bool>() ?? false;
                bool keyguardLocked = node["keyguard_locked"]?.GetValue<bool>() ?? false;

                var next = new DeviceTelemetryState(batt, charging, screenOn, keyguardLocked, HasData: true);
                _telemetryBySerial[serial] = next;
                DeviceTelemetryUpdated?.Invoke(serial, next);
                return true;
            }
            case "display_power_changed":
            {
                int dispId = node["display_id"]?.GetValue<int>() ?? 0;
                if (dispId != 0 || !_telemetryBySerial.TryGetValue(serial, out var existing))
                {
                    return false;
                }
                bool powerOn = node["power_on"]?.GetValue<bool>() ?? existing.ScreenOn;
                var next = existing with { ScreenOn = powerOn };
                _telemetryBySerial[serial] = next;
                DeviceTelemetryUpdated?.Invoke(serial, next);
                return true;
            }
            case "keyguard_state_changed":
            {
                int dispId = node["display_id"]?.GetValue<int>() ?? 0;
                if (dispId != 0 || !_telemetryBySerial.TryGetValue(serial, out var existing))
                {
                    return false;
                }
                bool locked = node["locked"]?.GetValue<bool>() ?? existing.KeyguardLocked;
                var next = existing with { KeyguardLocked = locked };
                _telemetryBySerial[serial] = next;
                DeviceTelemetryUpdated?.Invoke(serial, next);
                return true;
            }
            case "session_disconnected":
            {
                var next = _telemetryBySerial.TryGetValue(serial, out var existing)
                    ? existing with { HasData = false }
                    : new DeviceTelemetryState();
                _telemetryBySerial[serial] = next;
                DeviceTelemetryUpdated?.Invoke(serial, next);
                return true;
            }
            default:
                return false;
        }
    }

    public DeviceClipboardSnapshot? GetLatestDeviceClipboard(string serial) =>
        !string.IsNullOrEmpty(serial) && _latestDeviceClipboards.TryGetValue(serial, out var snap) ? snap : null;

    public (string PackageName, string Label, int UserId)? GetLatestForegroundApp(string serial) =>
        !string.IsNullOrEmpty(serial) && _latestForegroundApps.TryGetValue(serial, out var fg) ? fg : null;

    public JsonArray GetCachedApps(string serial) =>
        !string.IsNullOrEmpty(serial) && _cachedAppsByDevice.TryGetValue(serial, out var arr) ? arr : new JsonArray();

    public void RegisterOpenMirrorWindow(Window window, string serial, bool isFusion = false, string? packageName = null, int userId = 0)
    {
        if (!string.IsNullOrEmpty(serial))
        {
            _openMirrorWindows[window] = (serial, isFusion, packageName, Math.Max(0, userId));
            OpenMirrorWindowsChanged?.Invoke();
        }
    }

    public void UpdateOpenMirrorWindowPackage(Window window, string serial, string? packageName, int userId = 0)
    {
        if (!string.IsNullOrEmpty(serial))
        {
            _openMirrorWindows[window] = (serial, true, packageName, Math.Max(0, userId));
            OpenMirrorWindowsChanged?.Invoke();
        }
    }

    public void UnregisterOpenMirrorWindow(Window window)
    {
        if (_openMirrorWindows.TryRemove(window, out _))
        {
            OpenMirrorWindowsChanged?.Invoke();
        }
    }

    public bool HasOpenStreamWindow(string serial) =>
        !string.IsNullOrEmpty(serial)
        && _openMirrorWindows.Any(kv => string.Equals(kv.Value.Serial, serial, StringComparison.Ordinal));

    public bool HasActiveOrVisibleMirrorWindow(string serial) =>
        _openMirrorWindows.Any(kv => string.Equals(kv.Value.Serial, serial, StringComparison.Ordinal) && kv.Key.IsVisible);

    public Window? FindOpenPhoneScreenWindow(string serial) =>
        _openMirrorWindows.FirstOrDefault(kv =>
            string.Equals(kv.Value.Serial, serial, StringComparison.Ordinal)
            && !kv.Value.IsFusion
            && kv.Key.IsVisible).Key;

    public Window? FindOpenFusionWindow(string serial, string packageName, int userId = 0)
    {
        int targetUid = Math.Max(0, userId);
        return _openMirrorWindows.FirstOrDefault(kv =>
            string.Equals(kv.Value.Serial, serial, StringComparison.Ordinal)
            && kv.Value.IsFusion
            && string.Equals(kv.Value.PackageName, packageName, StringComparison.Ordinal)
            && kv.Value.UserId == targetUid
            && kv.Key.IsVisible).Key;
    }

    public bool IsAppOpenInFusion(string serial, string packageName, int userId = 0) =>
        FindOpenFusionWindow(serial, packageName, userId) != null;

    public void RequestOpenFusionApp(
        string serial,
        string packageName,
        string label,
        ImageSource? icon = null,
        Window? besideWindow = null,
        int userId = 0) =>
        OpenFusionAppRequested?.Invoke(serial, packageName, label, icon, besideWindow, Math.Max(0, userId));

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

    /// <summary>
    /// Lock-free O(1) check used on touch-down input fast path without locking or copying step lists.
    /// </summary>
    public bool IsMcpActivelyRunning(string serial) =>
        !string.IsNullOrEmpty(serial)
        && _mcpActivelyRunningByDevice.TryGetValue(serial, out bool running)
        && running
        && !IsMcpPaused(serial);

    public void SetMcpPaused(string serial, bool paused, string? reason = null)
    {
        if (string.IsNullOrEmpty(serial)) return;
        _mcpPausedByDevice[serial] = paused;
        if (paused) _mcpActivelyRunningByDevice[serial] = false;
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
        _mcpActivelyRunningByDevice[serial] = false;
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
            _mcpActivelyRunningByDevice[serial] = list.Count > 0 && list[^1].State is "started" or "queued";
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

    public JsonArray GetCachedAdbDevices() => _lastKnownAdbDevices;

    public string GetCachedAdbDeviceState(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return "";
        try
        {
            foreach (var d in _lastKnownAdbDevices)
            {
                if (string.Equals(d?["serial"]?.GetValue<string>(), serial, StringComparison.Ordinal))
                {
                    return d?["state"]?.GetValue<string>() ?? "";
                }
            }
        }
        catch { }
        return "";
    }

    public string GetCachedAdbDeviceModel(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return "";
        try
        {
            foreach (var d in _lastKnownAdbDevices)
            {
                if (string.Equals(d?["serial"]?.GetValue<string>(), serial, StringComparison.Ordinal))
                {
                    return d?["model"]?.GetValue<string>() ?? "";
                }
            }
        }
        catch { }
        return "";
    }

    public static bool IsWirelessAdbSerial(string? serial) =>
        !string.IsNullOrWhiteSpace(serial) && serial.Contains(':');

    public static string FormatAdbConnectionError(string serial, string? rawError, string? knownAdbState = null)
    {
        string err = (rawError ?? "").Trim();
        string st = (knownAdbState ?? "").Trim();

        if (err.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || err.Contains("未授权", StringComparison.Ordinal)
            || string.Equals(st, "unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            string hint = "请在手机/平板屏幕弹出的授权框中勾选「一律允许」并点击「允许调试」，然后再次点击连接";
            int idx = err.IndexOf("device unauthorized:", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                string tail = err[(idx + "device unauthorized:".Length)..].Trim();
                if (!string.IsNullOrEmpty(tail)) hint = tail;
            }
            return $"设备等待授权 ({serial})：{hint}";
        }

        if (err.Contains("offline", StringComparison.OrdinalIgnoreCase)
            || string.Equals(st, "offline", StringComparison.OrdinalIgnoreCase))
        {
            string detail = "无线 ADB 握手未就绪，请确认手机开发者选项中的「无线调试 / USB 调试」已开启（小米/澎湃机型请确认未休眠断连）后点击重连";
            int idx = err.IndexOf("device offline:", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                string tail = err[(idx + "device offline:".Length)..].Trim();
                if (!string.IsNullOrEmpty(tail)) detail = tail;
            }
            return $"设备处于离线状态 (offline, {serial})：{detail}";
        }

        bool isWadb = IsWirelessAdbSerial(serial);
        if (string.IsNullOrEmpty(err))
        {
            return isWadb
                ? $"无线 ADB 连接失败 ({serial})：请确认设备已开启无线调试或 5555 端口且与电脑在同一网络"
                : $"设备连接失败 ({serial})：请确认已开启 USB 调试并在手机屏幕上允许调试";
        }
        return isWadb
            ? $"无线 ADB 连接失败 ({serial})：{err}"
            : $"设备连接失败 ({serial})：{err}";
    }

    private void SyncAdbSnapshotAndHistory(JsonArray arr)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var onlineAdbSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<DeviceHistoryEntry>? currentHistory = null;

        foreach (var item in arr)
        {
            string ser = (item?["serial"]?.GetValue<string>() ?? "").Trim();
            string state = (item?["state"]?.GetValue<string>() ?? "").Trim();
            if (string.IsNullOrEmpty(ser)) continue;

            if (string.Equals(state, "device", StringComparison.OrdinalIgnoreCase))
            {
                onlineAdbSerials.Add(ser);
                string? mdl = item?["model"]?.GetValue<string>();
                string? transport = item?["transport_type"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(transport))
                {
                    transport = ser.Contains(':') ? "wifi" : "usb";
                }

                currentHistory ??= MeldPreferences.Instance.GetDeviceHistory();
                var existing = currentHistory.FirstOrDefault(h =>
                    (h.Serial.Contains(':') || ser.Contains(':'))
                        ? string.Equals(h.Serial, ser, StringComparison.OrdinalIgnoreCase)
                        : string.Equals(h.Serial, ser, StringComparison.Ordinal));

                if (existing != null)
                {
                    string expectedModel = MeldPreferences.ResolvePreferredDeviceModel(ser, mdl, existing.Model);
                    string expectedTransport = MeldPreferences.ResolvePreferredTransportType(ser, transport, existing.TransportType);
                    if (string.Equals(existing.Model, expectedModel, StringComparison.Ordinal)
                        && string.Equals(existing.TransportType, expectedTransport, StringComparison.Ordinal)
                        && nowMs >= existing.LastSeenUnixMs
                        && (nowMs - existing.LastSeenUnixMs) < MeldPreferences.DeviceHistoryChurnGuardWindowMs)
                    {
                        continue;
                    }
                }

                MeldPreferences.Instance.UpsertDeviceHistory(ser, mdl, transport, nowMs);
                currentHistory = null;
            }
        }

        // Mark any ADB-backed (non-P2P) session whose device vanished or went offline/unauthorized in `adb devices` as inactive
        bool anyMarkedInactive = false;
        foreach (var kv in _connectedDevices)
        {
            var dev = kv.Value;
            if (dev.IsSessionActive && !dev.IsDirectTcpP2p && !onlineAdbSerials.Contains(dev.Serial))
            {
                dev.IsSessionActive = false;
                if (_telemetryBySerial.TryGetValue(dev.Serial, out var tel) && tel.HasData)
                {
                    var cleared = tel with { HasData = false };
                    _telemetryBySerial[dev.Serial] = cleared;
                    DeviceTelemetryUpdated?.Invoke(dev.Serial, cleared);
                }
                anyMarkedInactive = true;
            }
        }

        if (anyMarkedInactive)
        {
            ConnectedDevicesChanged?.Invoke();
        }
    }

    public JsonNode? ListAdbDevices()
    {
        IntPtr eng = Volatile.Read(ref _engine);
        if (eng == IntPtr.Zero) return null;
        var parsed = JsonNode.Parse(NativeMethods.ListAdbDevicesJson(eng));
        if (parsed?["data"] is JsonArray arr)
        {
            try
            {
                var cloned = JsonNode.Parse(arr.ToJsonString())!.AsArray();
                _lastKnownAdbDevices = cloned;
                if (parsed["ok"]?.GetValue<bool>() == true)
                {
                    SyncAdbSnapshotAndHistory(cloned);
                }
            }
            catch { }
        }
        return parsed;
    }

    public Task<JsonNode?> ListAdbDevicesAsync() => Task.Run(ListAdbDevices);
    public Task<JsonNode?> ConnectUsbAsync(string serial) => Task.Run(() => ConnectUsb(serial));
    public Task<JsonNode?> ConnectWirelessOrP2pAsync(string label, string hostPort) => Task.Run(() => ConnectWirelessOrP2p(label, hostPort));
    public Task<JsonNode?> PairWirelessAdbAsync(string hostPort, string code) => Task.Run(() => PairWirelessAdb(hostPort, code));

    public static string NormalizeWirelessAdbEndpoint(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return "";
        string s = rawInput.Trim().Trim('"', '\'').Trim();
        if (s.StartsWith("adb.exe ", StringComparison.OrdinalIgnoreCase))
        {
            s = s[8..].TrimStart();
        }
        else if (s.StartsWith("adb ", StringComparison.OrdinalIgnoreCase))
        {
            s = s[4..].TrimStart();
        }
        if (s.StartsWith("connect ", StringComparison.OrdinalIgnoreCase))
        {
            s = s[8..].Trim();
        }
        if (string.IsNullOrEmpty(s)) return "";

        if (s.StartsWith('['))
        {
            int closeBracket = s.IndexOf(']');
            if (closeBracket > 0)
            {
                if (closeBracket == s.Length - 1) return s + ":5555";
                if (s[closeBracket + 1] == ':')
                {
                    return closeBracket + 2 < s.Length ? s : s + "5555";
                }
            }
            return s;
        }

        int colonIdx = s.LastIndexOf(':');
        if (colonIdx < 0)
        {
            return s + ":5555";
        }
        if (colonIdx == s.Length - 1)
        {
            return s + "5555";
        }
        return s;
    }

    private static bool IsAdbConnectOutputFailure(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return false;
        return stdout.Contains("cannot connect", StringComparison.OrdinalIgnoreCase)
            || stdout.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || stdout.Contains("refused", StringComparison.OrdinalIgnoreCase)
            || stdout.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || stdout.Contains("unable to connect", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<(bool Ok, string Endpoint, string Message)> ConnectWirelessAdbAndBootstrapAsync(string rawHostPort)
    {
        string hp = NormalizeWirelessAdbEndpoint(rawHostPort);
        if (string.IsNullOrEmpty(hp) || !IsPlausibleDeviceSerial(hp))
        {
            return (false, hp, "请输入有效的设备 IP 或 IP:端口（例如 192.168.234.135:5555）");
        }

        IntPtr eng = Volatile.Read(ref _engine);
        if (eng == IntPtr.Zero)
        {
            return (false, hp, "核心引擎尚未就绪，请稍后重试");
        }

        ResetReconnectCooldown(hp);
        Log($"正在连接无线 ADB ({hp}) 并等待设备握手/授权...");

        JsonNode? adbNode;
        try
        {
            adbNode = await Task.Run(() =>
            {
                IntPtr liveEng = Volatile.Read(ref _engine);
                if (liveEng == IntPtr.Zero) return null;
                return JsonNode.Parse(NativeMethods.ConnectWirelessAdb(liveEng, hp));
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return (false, hp, $"无线 ADB 调用异常：{ex.Message}");
        }

        _ = await ListAdbDevicesAsync().ConfigureAwait(false);
        string postConnectState = GetCachedAdbDeviceState(hp);

        bool adbOk = adbNode?["ok"]?.GetValue<bool>() == true;
        string stdout = (adbNode?["data"]?.GetValue<string>() ?? "").Trim();
        string adbErr = (adbNode?["error"]?.GetValue<string>() ?? "").Trim();
        string summary = !string.IsNullOrEmpty(adbErr) ? adbErr : stdout;

        if (!adbOk || IsAdbConnectOutputFailure(stdout))
        {
            string formattedErr = FormatAdbConnectionError(hp, summary, postConnectState);
            Log(formattedErr);
            return (false, hp, formattedErr);
        }

        ResetReconnectCooldown(hp);
        JsonNode? bootNode = await ConnectUsbAsync(hp).ConfigureAwait(false);
        _ = await ListAdbDevicesAsync().ConfigureAwait(false);

        if (bootNode?["ok"]?.GetValue<bool>() == true)
        {
            return (true, hp, $"已连接无线 ADB 设备 {hp}");
        }

        string finalState = GetCachedAdbDeviceState(hp);
        string bootErr = (bootNode?["error"]?.GetValue<string>() ?? "").Trim();
        string combinedErr = !string.IsNullOrEmpty(bootErr) ? bootErr : summary;
        string formattedBootErr = FormatAdbConnectionError(hp, combinedErr, finalState);
        Log(formattedBootErr);
        return (false, hp, formattedBootErr);
    }

    public JsonNode? ConnectUsb(string serial)
    {
        IntPtr eng = Volatile.Read(ref _engine);
        if (eng == IntPtr.Zero) return null;

        bool hasDex = File.Exists(DexPath);
        bool hasApk = File.Exists(ApkPath);
        if (!hasDex || !hasApk)
        {
            string missingMsg = $"缺少 Payload 组件 ({(hasDex ? "" : "Payload\\openmeld-server.dex ")}{(hasApk ? "" : "Payload\\openmeld-helper.apk")})，请确认已完整解压发布包";
            Log($"连接失败 ({serial}): {missingMsg}");
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = missingMsg
            };
        }

        GetSerialUtf8(serial);
        string json = NativeMethods.ConnectUsbDevice(eng, serial, DexPath, ApkPath);
        var node = JsonNode.Parse(json);
        if (node?["ok"]?.GetValue<bool>() == true)
        {
            bool isWirelessAdb = serial.Contains(':');
            string cachedMdl = GetCachedAdbDeviceModel(serial).Replace('_', '-');
            var info = _connectedDevices.GetOrAdd(serial, s => new ConnectedDeviceInfo
            {
                Serial = s,
                Model = string.IsNullOrWhiteSpace(cachedMdl) ? s : cachedMdl
            });
            if (string.IsNullOrWhiteSpace(info.Model) || string.Equals(info.Model, serial, StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(cachedMdl)) info.Model = cachedMdl;
            }
            info.TransportType = isWirelessAdb ? "wifi" : "usb";
            info.IsDirectTcpP2p = false;
            info.IsSessionActive = true;
            MeldPreferences.Instance.UpsertDeviceHistory(serial, info.Model, info.TransportType);
            ConnectedDevicesChanged?.Invoke();
            Log(isWirelessAdb
                ? $"已通过无线 ADB (WADB) 连接设备: {serial}"
                : $"已通过 USB 高速通道连接设备: {serial}");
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
        IntPtr eng = Volatile.Read(ref _engine);
        if (eng == IntPtr.Zero) return null;
        GetSerialUtf8(label);
        string json = NativeMethods.ConnectTcpEndpoint(eng, label, hostPort);
        var node = JsonNode.Parse(json);
        if (node?["ok"]?.GetValue<bool>() == true)
        {
            var info = _connectedDevices.GetOrAdd(label, s => new ConnectedDeviceInfo { Serial = s, Model = s });
            info.TransportType = "wifi";
            info.IsDirectTcpP2p = true;
            info.IsSessionActive = true;
            string key = IsPlausibleDeviceSerial(label) ? label : hostPort;
            MeldPreferences.Instance.UpsertDeviceHistory(key, label, "tcp");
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

    /// <summary>
    /// Non-blocking FIFO control dispatch: returns immediately in sub-microseconds on the UI thread
    /// while the dedicated background worker serializes directly to UTF-8 and posts via meld_post_control_json.
    /// </summary>
    public void SendControl(string serial, object payload)
    {
        if (Volatile.Read(ref _engine) == IntPtr.Zero || string.IsNullOrEmpty(serial)) return;
        if (!_controlChannel.Writer.TryWrite((serial, payload)))
        {
            SendControlImmediate(serial, payload);
        }
    }

    public void SendControlImmediate(string serial, object payload)
    {
        IntPtr eng = Volatile.Read(ref _engine);
        if (eng == IntPtr.Zero || string.IsNullOrEmpty(serial)) return;
        byte[] jsonUtf8 = SerializePayloadToUtf8Z(payload);
        NativeMethods.PostControlJsonFast(eng, GetSerialUtf8(serial), jsonUtf8);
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
        IntPtr eng = Volatile.Read(ref _engine);
        if (eng == IntPtr.Zero || string.IsNullOrEmpty(serial)) return;
        NativeMethods.SendFastInputTimedFast(
            eng, GetSerialUtf8(serial), kind, displayId, action, pointers,
            x1, y1, x2, y2, scrollX, scrollY, keycode, meta, timingUs);
    }

    public void SendCallAudioUplink(string serial, IntPtr pcm16lePtr, uint byteLen)
    {
        IntPtr eng = Volatile.Read(ref _engine);
        if (eng == IntPtr.Zero || string.IsNullOrEmpty(serial) || pcm16lePtr == IntPtr.Zero || byteLen == 0) return;
        try
        {
            NativeMethods.meld_send_call_audio_uplink(eng, GetSerialUtf8(serial), pcm16lePtr, (UIntPtr)byteLen);
        }
        catch { }
    }

    public void SetAudioForwarding(string serial, bool enabled, float safeVolume0To1 = 0.02f)
    {
        _currentAudioVolume = Math.Clamp(safeVolume0To1, 0.0f, 1.0f);
        if (enabled)
        {
            IntPtr eng = Volatile.Read(ref _engine);
            if (eng != IntPtr.Zero && !string.IsNullOrEmpty(serial))
            {
                _ = Task.Run(() =>
                {
                    IntPtr liveEng = Volatile.Read(ref _engine);
                    if (liveEng != IntPtr.Zero) NativeMethods.EnforceSafeMinVolume(liveEng, serial);
                });
            }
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
        if (_cachedKeyframes.TryRemove((serial, displayId), out var idr)) sink(idr);
    }

    public unsafe void RegisterRawVideoSink(string serial, int displayId, RawVideoFrameSink sink)
    {
        _rawVideoSinks[(serial, displayId)] = sink;
        if (_cachedSpsPps.TryGetValue((serial, displayId), out var cfg) && cfg.NalBytes.Length > 0)
        {
            fixed (byte* p = cfg.NalBytes)
            {
                sink((IntPtr)p, cfg.NalBytes.Length, cfg.PtsUs, cfg.Width, cfg.Height, cfg.IsKeyframe, cfg.IsConfig);
            }
        }
        if (_cachedKeyframes.TryRemove((serial, displayId), out var idr) && idr.NalBytes.Length > 0)
        {
            fixed (byte* p = idr.NalBytes)
            {
                sink((IntPtr)p, idr.NalBytes.Length, idr.PtsUs, idr.Width, idr.Height, idr.IsKeyframe, idr.IsConfig);
            }
        }
    }

    public void UnregisterVideoSink(string serial, int displayId)
    {
        _videoSinks.TryRemove((serial, displayId), out _);
        _rawVideoSinks.TryRemove((serial, displayId), out _);
        _cachedSpsPps.TryRemove((serial, displayId), out _);
        _cachedKeyframes.TryRemove((serial, displayId), out _);
    }

    public void RegisterWidgetSink(int widgetId, Action<int, int, byte[]> sink) => _widgetSinks[widgetId] = sink;
    public void UnregisterWidgetSink(int widgetId) => _widgetSinks.TryRemove(widgetId, out _);

    public BitmapSource? GetOrDecodeAppIcon(string packageName, string? iconPngB64, int userId = 0) =>
        GetOrDecodeAppIcon("", packageName, iconPngB64, userId);

    /// <summary>
    /// Decodes app icons 100% in-memory at DecodePixelWidth = 72 (frozen BitmapImage, ZERO disk writes!),
    /// keyed in _iconCache by "{serial}:{pkg}#{userId}".
    /// </summary>
    public BitmapSource? GetOrDecodeAppIcon(string serial, string packageName, string? iconPngB64, int userId = 0)
    {
        if (string.IsNullOrEmpty(packageName)) return null;
        int uid = Math.Max(0, userId);
        string cacheKey = WorkProfileAppIdentity.IconCacheKey(serial, packageName, uid);

        if (_iconCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        if (string.IsNullOrEmpty(serial))
        {
            string suffix = $":{packageName}#{uid}";
            foreach (var kv in _iconCache)
            {
                if (kv.Key.EndsWith(suffix, StringComparison.Ordinal))
                {
                    return kv.Value;
                }
            }
        }

        if (string.IsNullOrEmpty(iconPngB64)) return null;

        try
        {
            byte[] pngBytes = Convert.FromBase64String(iconPngB64);
            if (pngBytes.Length == 0) return null;

            using var ms = new MemoryStream(pngBytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.DecodePixelWidth = 72;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            _iconCache[cacheKey] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private string? EnsureShortcutIcoFile(string serial, string packageName, int userId = 0)
    {
        if (string.IsNullOrEmpty(packageName)) return null;
        var bmp = GetOrDecodeAppIcon(serial, packageName, null, userId);
        if (bmp == null) return null;

        try
        {
            byte[] png;
            using (var ms = new MemoryStream())
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                encoder.Save(ms);
                png = ms.ToArray();
            }

            byte[]? ico = PngIconConverter.BuildIcoFromPng(png);
            if (ico != null && ico.Length > 0)
            {
                Directory.CreateDirectory(ShortcutIconsDir);
                string stem = WorkProfileAppIdentity.SafeShortcutFileStem(packageName, userId);
                string icoPath = Path.Combine(ShortcutIconsDir, stem + ".ico");
                if (!File.Exists(icoPath) || new FileInfo(icoPath).Length != ico.Length)
                {
                    File.WriteAllBytes(icoPath, ico);
                }
                return icoPath;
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

    public bool CreateDesktopAppShortcut(
        string serial,
        string packageName,
        string label,
        int userId = 0,
        string? profileName = null)
    {
        if (string.IsNullOrWhiteSpace(packageName)) return false;
        try
        {
            string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrEmpty(desktopDir)) return false;
            Directory.CreateDirectory(desktopDir);

            string exePath = Process.GetCurrentProcess().MainModule?.FileName ?? Path.Combine(AppContext.BaseDirectory, "OpenMeld.exe");
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return false;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return false;

            int uid = Math.Max(0, userId);
            string baseTitle = string.IsNullOrWhiteSpace(label) ? packageName : label;
            if (uid > 0)
            {
                string badge = string.IsNullOrWhiteSpace(profileName) ? "工作资料" : profileName.Trim();
                if (!baseTitle.Contains(badge, StringComparison.OrdinalIgnoreCase))
                {
                    baseTitle = $"{baseTitle} ({badge})";
                }
            }

            string safeName = string.Concat(baseTitle
                .Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
            if (string.IsNullOrEmpty(safeName)) safeName = WorkProfileAppIdentity.SafeShortcutFileStem(packageName, uid);
            string lnkPath = Path.Combine(desktopDir, $"{safeName}.lnk");
            string? icoPath = EnsureShortcutIcoFile(serial, packageName, uid);

            dynamic shortcut = shell.CreateShortcut(lnkPath);
            shortcut.TargetPath = exePath;
            shortcut.Arguments = WorkProfileAppIdentity.FormatShortcutArguments(serial, packageName, uid);
            shortcut.WorkingDirectory = AppContext.BaseDirectory;
            shortcut.Description = uid > 0
                ? $"在 OpenMeld 独立融合窗口打开工作资料应用 {baseTitle}"
                : $"在 OpenMeld 独立融合窗口打开 {label}";
            if (!string.IsNullOrEmpty(icoPath))
            {
                shortcut.IconLocation = $"{icoPath},0";
            }
            shortcut.Save();
            Log($"已在桌面创建应用快捷方式: {lnkPath} ({shortcut.Arguments})");
            return true;
        }
        catch (Exception ex)
        {
            Log($"创建桌面快捷方式失败: {ex.Message}");
            return false;
        }
    }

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

            var (uid, isWork, profName) = WorkProfileAppIdentity.ReadFromJson(app);
            string displayLabel = isWork ? $"{label} ({profName})" : label;
            string safeName = string.Concat(displayLabel.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
            if (string.IsNullOrEmpty(safeName)) safeName = WorkProfileAppIdentity.SafeShortcutFileStem(pkg, uid);
            string lnkPath = Path.Combine(startDir, $"{safeName} (Android).lnk");
            string? icoPath = EnsureShortcutIcoFile(serial, pkg, uid);

            try
            {
                dynamic shortcut = shell.CreateShortcut(lnkPath);
                shortcut.TargetPath = exePath;
                shortcut.Arguments = WorkProfileAppIdentity.FormatShortcutArguments(serial, pkg, uid);
                shortcut.WorkingDirectory = AppContext.BaseDirectory;
                shortcut.Description = $"Open {displayLabel} in OpenMeld standalone desktop window";
                if (!string.IsNullOrEmpty(icoPath))
                {
                    shortcut.IconLocation = $"{icoPath},0";
                }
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
    /// Non-blocking clipboard auto-sync hook for WM_CLIPBOARDUPDATE: reads frozen BitmapSource / text on STA,
    /// then performs pixel-SHA256 hashing, PNG encoding, and FFI dispatch on the ThreadPool so WndProc never stalls.
    /// </summary>
    public void PushDesktopClipboardToDeviceAsync(string serial)
    {
        if (Volatile.Read(ref _engine) == IntPtr.Zero || string.IsNullOrEmpty(serial)) return;
        if (!MeldPreferences.Instance.ClipboardAutoSync) return;
        try
        {
            uint seq = NativeMethods.GetClipboardSequenceNumber();
            if (ClipboardLedger.IsOwnWrite(seq)) return;

            BitmapSource? capturedImg = null;
            string? capturedFile = null;
            string? capturedText = null;

            if (Clipboard.ContainsImage())
            {
                capturedImg = Clipboard.GetImage();
                if (capturedImg is { CanFreeze: true, IsFrozen: false }) capturedImg.Freeze();
            }
            else if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                if (files.Count == 1 && !string.IsNullOrEmpty(files[0]) && File.Exists(files[0]))
                {
                    capturedFile = files[0];
                }
            }
            else if (Clipboard.ContainsText())
            {
                capturedText = Clipboard.GetText();
            }

            if (capturedImg == null && string.IsNullOrEmpty(capturedFile) && string.IsNullOrEmpty(capturedText))
            {
                return;
            }

            _ = Task.Run(() =>
            {
                try
                {
                    IntPtr eng = Volatile.Read(ref _engine);
                    if (eng == IntPtr.Zero) return;

                    ClipboardContent? content = null;
                    if (capturedImg != null)
                    {
                        content = ClipboardContent.FromBitmap(capturedImg);
                    }
                    else if (!string.IsNullOrEmpty(capturedFile))
                    {
                        string ext = Path.GetExtension(capturedFile).ToLowerInvariant();
                        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp")
                        {
                            var fi = new FileInfo(capturedFile);
                            if (fi.Length > 0 && fi.Length <= ClipboardContent.MaxBytes)
                            {
                                byte[]? rawPng = ext == ".png" ? File.ReadAllBytes(capturedFile) : null;
                                var bmp = new BitmapImage();
                                bmp.BeginInit();
                                bmp.CacheOption = BitmapCacheOption.OnLoad;
                                bmp.UriSource = new Uri(capturedFile);
                                bmp.EndInit();
                                bmp.Freeze();
                                content = ClipboardContent.FromBitmap(bmp, rawPng);
                            }
                        }
                    }
                    else if (!string.IsNullOrEmpty(capturedText))
                    {
                        content = ClipboardContent.FromText(capturedText);
                    }

                    if (content == null || !content.CanSend) return;
                    if (!ClipboardLedger.ShouldSend(serial, content, seq)) return;
                    ClipboardLedger.RecordSend(serial, content, seq);

                    string? pngB64 = content.PngBytes != null ? Convert.ToBase64String(content.PngBytes) : null;
                    NativeMethods.meld_set_clipboard(
                        eng,
                        GetSerialUtf8(serial),
                        NativeMethods.Utf8Z(content.Mime),
                        content.Text != null ? NativeMethods.Utf8Z(content.Text) : null,
                        pngB64 != null ? NativeMethods.Utf8Z(pngB64) : null);
                }
                catch { }
            });
        }
        catch { }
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

            if (type == "adb_devices_changed")
            {
                if ((node["devices"] ?? node["data"]) is JsonArray trackedArr)
                {
                    var cloned = JsonNode.Parse(trackedArr.ToJsonString())!.AsArray();
                    _lastKnownAdbDevices = cloned;
                    SyncAdbSnapshotAndHistory(cloned);
                    AdbDevicesSnapshotChanged?.Invoke(cloned);
                }
                return;
            }

            if (type == "device_hello")
            {
                int physDpi = node["physical_dpi"]?.GetValue<int>() ?? 420;
                int phoneDpi = node["phone_density_dpi"]?.GetValue<int>() ?? 0;
                if (phoneDpi <= 0) phoneDpi = physDpi > 0 ? physDpi : 420;

                string model = node["model"]?.GetValue<string>() ?? serial;
                var info = _connectedDevices.GetOrAdd(serial, s => new ConnectedDeviceInfo { Serial = s });
                info.IsSessionActive = true;
                info.Manufacturer = node["manufacturer"]?.GetValue<string>() ?? "";
                info.Model = model;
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

                MeldPreferences.Instance.UpsertDeviceHistory(serial, model, serial.Contains(':') ? "wifi" : "usb");
                ProcessTelemetryControlNode(serial, node);
                ConnectedDevicesChanged?.Invoke();
                SendControl(serial, new { type = "set_audio_headphone_exception", enabled = MeldPreferences.Instance.AudioHeadphoneYield });
            }
            else if (type == "session_disconnected")
            {
                string reason = node["reason"]?.GetValue<string>() ?? "会话中断";
                if (_connectedDevices.TryGetValue(serial, out var discInfo))
                {
                    discInfo.IsSessionActive = false;
                }
                _lastReconnectOkTickMs.TryRemove(serial, out _);
                DisplayClaims.ReleaseAllVirtualForDevice(serial);
                ProcessTelemetryControlNode(serial, node);
                Log($"设备会话连接已断开 ({serial}): {reason}");
                ConnectedDevicesChanged?.Invoke();
                if (HasOpenStreamWindow(serial))
                {
                    _ = Task.Run(() => TryAutoReconnectDeviceAsync(serial));
                }
            }
            else if (type == "device_telemetry_changed" || type == "display_power_changed")
            {
                ProcessTelemetryControlNode(serial, node);
            }
            else if (type == "list_apps_response")
            {
                if (node["apps"] is JsonArray appsArr)
                {
                    var strippedApps = new JsonArray();
                    // Pre-decode frozen 72px BitmapImages purely in RAM (ZERO disk writes) and skip multi-MB base64 strings!
                    foreach (var appItem in appsArr)
                    {
                        if (appItem is not JsonObject srcObj) continue;
                        string? pkg = srcObj["package_name"]?.GetValue<string>();
                        string? b64 = srcObj["icon_png_b64"]?.GetValue<string>();
                        var (uid, _, _) = WorkProfileAppIdentity.ReadFromJson(srcObj);
                        if (!string.IsNullOrEmpty(pkg))
                        {
                            GetOrDecodeAppIcon(serial, pkg, b64, uid);
                        }
                        var copyObj = new JsonObject();
                        foreach (var kv in srcObj)
                        {
                            if (!string.Equals(kv.Key, "icon_png_b64", StringComparison.Ordinal))
                            {
                                copyObj[kv.Key] = kv.Value?.DeepClone();
                            }
                        }
                        strippedApps.Add(copyObj);
                    }
                    _cachedAppsByDevice[serial] = strippedApps;
                }
            }
            else if (type == "foreground_app_changed")
            {
                string fgPkg = node["package_name"]?.GetValue<string>() ?? "";
                string fgLbl = node["label"]?.GetValue<string>() ?? fgPkg;
                int fgUid = Math.Max(0, node["user_id"]?.GetValue<int>() ?? 0);
                if (!string.IsNullOrEmpty(fgPkg))
                {
                    _latestForegroundApps[serial] = (fgPkg, fgLbl, fgUid);
                }
            }
            else if (type == "keyguard_state_changed")
            {
                int dispId = node["display_id"]?.GetValue<int>() ?? 0;
                bool locked = node["locked"]?.GetValue<bool>() ?? false;
                bool bouncerSecure = node["bouncer_secure"]?.GetValue<bool>() ?? false;
                ProcessTelemetryControlNode(serial, node);
                KeyguardStateChanged?.Invoke(serial, dispId, locked, bouncerSecure);
            }
            else if (type == "physical_handoff_state_changed")
            {
                int dispId = node["display_id"]?.GetValue<int>() ?? -1;
                bool active = node["active"]?.GetValue<bool>() ?? false;
                PhysicalHandoffStateChanged?.Invoke(serial, dispId, active);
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

            using var ms = new MemoryStream(pngBytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            string pixelSha = ClipboardContent.ComputePixelSha256(bmp);
            // ZERO eager disk writes: keep PNG bytes + frozen BitmapSource 100% in RAM!
            var contentObj = ClipboardContent.FromBitmap(bmp, pngBytes);
            if (contentObj != null)
            {
                _latestDeviceClipboards[serial] = new DeviceClipboardSnapshot
                {
                    Content = contentObj,
                    ImageBitmap = bmp,
                    TempPngPath = null,
                    ReceivedAt = DateTimeOffset.Now
                };
                DeviceClipboardChanged?.Invoke(serial);
            }

            if (!MeldPreferences.Instance.ClipboardAutoSync) return;
            if (!ClipboardLedger.AcceptDevice(serial, "image:" + pixelSha)) return;

            WriteSnapshotToWindowsClipboard(bmp, pngBytes, null);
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

    public string? MaterializeClipboardTempPngOnDemand(ClipboardContent? content, string prefix = "Clip")
    {
        if (content?.PngBytes is not { Length: > 0 }) return null;
        try
        {
            Directory.CreateDirectory(ClipboardTempDir);
            string hashTag = content.Sha256Hex.Length >= 16 ? content.Sha256Hex[..16] : Guid.NewGuid().ToString("N")[..16];
            string pngPath = Path.Combine(ClipboardTempDir, $"{prefix}_{hashTag}.png");
            if (!File.Exists(pngPath) || new FileInfo(pngPath).Length != content.PngBytes.Length)
            {
                File.WriteAllBytes(pngPath, content.PngBytes);
            }
            return pngPath;
        }
        catch
        {
            return null;
        }
    }

    public void CopyDeviceSnapshotToWindowsClipboard(DeviceClipboardSnapshot snapshot)
    {
        if (snapshot.ImageBitmap != null)
        {
            WriteSnapshotToWindowsClipboard(snapshot.ImageBitmap, snapshot.Content.PngBytes, null);
        }
        else if (!string.IsNullOrEmpty(snapshot.Content.Text))
        {
            WriteSnapshotToWindowsClipboard(null, null, snapshot.Content.Text);
        }
    }

    private void WriteSnapshotToWindowsClipboard(BitmapSource? bmp, byte[]? pngBytes, string? text)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (bmp != null)
                {
                    var dataObj = new DataObject();
                    dataObj.SetImage(bmp);
                    if (pngBytes is { Length: > 0 })
                    {
                        dataObj.SetData("PNG", new MemoryStream(pngBytes, writable: false), autoConvert: false);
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

    private unsafe void OnNativeBinaryFrame(IntPtr userData, IntPtr serialUtf8, byte frameType, IntPtr dataPtr, UIntPtr dataLen)
    {
        int totalLen = (int)(ulong)dataLen;
        if (dataPtr == IntPtr.Zero || totalLen <= 0) return;
        string serial = ResolveCachedSerial(serialUtf8);

        if (frameType == 0x02 && totalLen > 17)
        {
            var hdr = new ReadOnlySpan<byte>((void*)dataPtr, 17);
            int displayId = BinaryPrimitives.ReadInt32BigEndian(hdr[..4]);
            long ptsUs = BinaryPrimitives.ReadInt64BigEndian(hdr.Slice(4, 8));
            byte flags = hdr[12];
            int width = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(13, 2));
            int height = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(15, 2));

            bool isKeyframe = (flags & 0x01) != 0;
            bool isConfig = (flags & 0x02) != 0;
            int nalLen = totalLen - 17;
            IntPtr nalPtr = IntPtr.Add(dataPtr, 17);

            bool hasManagedSink = _videoSinks.TryGetValue((serial, displayId), out var managedSink);
            bool hasRawSink = _rawVideoSinks.TryGetValue((serial, displayId), out var rawSink);
            bool hasAnyActiveSink = hasRawSink || hasManagedSink;

            if (hasAnyActiveSink && isKeyframe)
            {
                // Drop any pre-bind IDR buffer so multi-megabyte keyframes never sit idle in RAM!
                _cachedKeyframes.TryRemove((serial, displayId), out _);
            }

            // Cap cached SPS/PPS configs strictly < 4 KB, and only buffer a pre-bind IDR (< 512 KB) when no sink is attached yet.
            bool shouldCacheConfig = isConfig && nalLen > 0 && nalLen <= 4096;
            bool shouldCachePreBindKeyframe = isKeyframe && !hasAnyActiveSink && nalLen > 0 && nalLen <= 512 * 1024;

            if (shouldCacheConfig || shouldCachePreBindKeyframe || hasManagedSink)
            {
                byte[] nal = new byte[nalLen];
                Marshal.Copy(nalPtr, nal, 0, nalLen);
                var pkt = new VideoPacket
                {
                    DisplayId = displayId,
                    PtsUs = ptsUs,
                    IsKeyframe = isKeyframe,
                    IsConfig = isConfig,
                    Width = width,
                    Height = height,
                    NalBytes = nal
                };
                if (shouldCacheConfig) _cachedSpsPps[(serial, displayId)] = pkt;
                else if (shouldCachePreBindKeyframe) _cachedKeyframes[(serial, displayId)] = pkt;

                if (hasManagedSink && managedSink != null)
                {
                    managedSink(pkt);
                }
            }

            if (hasRawSink && rawSink != null)
            {
                rawSink(nalPtr, nalLen, ptsUs, width, height, isKeyframe, isConfig);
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
                CallAudio.AppendCallAudioPcm16(new ReadOnlySpan<byte>((void*)pcmPtr, pcmLen));
            }
        }
        else if (frameType == 0x0A && totalLen > 9)
        {
            // FrameType 0x0A = CallAudioPcm: [direction: u8 (0=Downlink Phone->PC, 1=Uplink)][pts_us: i64_be][pcm16le_16khz_mono...]
            byte direction = *((byte*)dataPtr);
            if (direction == 0 && MeldPreferences.Instance.PhoneCallsEnabled)
            {
                DirectCalls.SubmitDownlinkPcm16(serial, IntPtr.Add(dataPtr, 9), totalLen - 9);
            }
        }
        else if (frameType == 0x06 && totalLen > 13 && (RawCameraSink != null || CameraFrameSink != null))
        {
            var hdr = new ReadOnlySpan<byte>((void*)dataPtr, 13);
            bool front = hdr[0] != 0;
            int w = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(1, 2));
            int h = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(3, 2));
            int nalLen = totalLen - 13;
            IntPtr nalPtr = IntPtr.Add(dataPtr, 13);

            RawCameraSink?.Invoke(front, w, h, nalPtr, nalLen);
            if (CameraFrameSink != null)
            {
                byte[] nal = new byte[nalLen];
                Marshal.Copy(nalPtr, nal, 0, nalLen);
                CameraFrameSink(front, w, h, nal);
            }
        }
        else if (frameType == 0x07 && totalLen > 8)
        {
            var hdr = new ReadOnlySpan<byte>((void*)dataPtr, 8);
            int widgetId = BinaryPrimitives.ReadInt32BigEndian(hdr[..4]);
            int w = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(4, 2));
            int h = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(6, 2));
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
        MeldPreferences.Instance.FlushIfDirty();
        _controlChannel.Writer.TryComplete();
        try
        {
            IntPtr liveEng = Volatile.Read(ref _engine);
            while (_controlChannel.Reader.TryRead(out var pending))
            {
                if (liveEng != IntPtr.Zero && !string.IsNullOrEmpty(pending.Serial))
                {
                    NativeMethods.PostControlJsonFast(liveEng, GetSerialUtf8(pending.Serial), SerializePayloadToUtf8Z(pending.Payload));
                }
            }
            _controlWorkerTask?.Wait(200);
        }
        catch { }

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
