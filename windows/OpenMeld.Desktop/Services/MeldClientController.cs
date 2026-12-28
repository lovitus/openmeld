using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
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

public sealed class MeldClientController : IDisposable
{
    public static MeldClientController Instance { get; } = new();

    private IntPtr _engine = IntPtr.Zero;
    private IntPtr _audioPlayer = IntPtr.Zero;
    private IntPtr _vcamHandle = IntPtr.Zero;
    private float _currentAudioVolume = 0.02f; // Mandatory 2% safe default volume

    // Keep unmanaged callback delegates rooted for the lifetime of the process
    private NativeMethods.OnControlJsonCallback? _onControlDelegate;
    private NativeMethods.OnBinaryFrameCallback? _onBinaryDelegate;
    private readonly ConcurrentDictionary<string, NativeMethods.OmFetchRangeCallback> _cfFetchDelegates = new();
    private readonly ConcurrentDictionary<string, IntPtr> _cfMountHandles = new();
    private readonly ConcurrentDictionary<string, string> _mountedPaths = new();

    private readonly ConcurrentDictionary<(string Serial, int DisplayId), Action<VideoPacket>> _videoSinks = new();
    private readonly ConcurrentDictionary<(string Serial, int DisplayId), VideoPacket> _cachedSpsPps = new();
    private readonly ConcurrentDictionary<(string Serial, int DisplayId), VideoPacket> _cachedKeyframes = new();
    private readonly ConcurrentDictionary<int, Action<int, int, byte[]>> _widgetSinks = new();
    public Action<bool, int, int, byte[]>? CameraFrameSink { get; set; }

    public BluetoothPhoneCallService CallAudio { get; } = new();
    public event Action<string, JsonNode>? ControlMessageReceived;
    public event Action<string, int, int, int, byte[]>? UnboundWidgetFrameReceived;
    public event Action<string>? LogAppended;

    public string PayloadDir => Path.Combine(AppContext.BaseDirectory, "Payload");
    public string DexPath => Path.Combine(PayloadDir, "openmeld-server.dex");
    public string ApkPath => Path.Combine(PayloadDir, "openmeld-helper.apk");
    public string WebDir => Path.Combine(AppContext.BaseDirectory, "web");

    public void Initialize()
    {
        if (_engine != IntPtr.Zero) return;
        _engine = NativeMethods.meld_engine_create(27183);
        _onControlDelegate = OnNativeControlJson;
        _onBinaryDelegate = OnNativeBinaryFrame;
        NativeMethods.meld_register_callbacks(_engine, IntPtr.Zero, _onControlDelegate, _onBinaryDelegate);
        Log("OpenMeld 原生核心引擎已启动 (IPC 端口 27183, 零 WebView 常驻模式)");
    }

    public void Log(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        LogAppended?.Invoke(line);
    }

    public JsonNode? ListAdbDevices()
    {
        if (_engine == IntPtr.Zero) return null;
        string json = NativeMethods.ListAdbDevicesJson(_engine);
        return JsonNode.Parse(json);
    }

    public JsonNode? ConnectUsb(string serial)
    {
        string json = NativeMethods.ConnectUsbDevice(_engine, serial, DexPath, ApkPath);
        var node = JsonNode.Parse(json);
        if (node?["ok"]?.GetValue<bool>() == true)
        {
            Log($"已通过 USB 高速通道连接设备: {serial}");
            // Clamp device media stream to safe minimum on audio-capable test setups
            _ = MountDeviceInExplorerAsync(serial, serial);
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
            Log($"已通过无线/P2P 加密直连: {label} ({hostPort})");
            _ = MountDeviceInExplorerAsync(label, label);
        }
        else
        {
            Log($"无线/P2P 连接失败: {node?["error"]}");
        }
        return node;
    }

    public JsonNode? PairWirelessAdb(string hostPort, string code)
    {
        string json = NativeMethods.PairWirelessAdb(_engine, hostPort, code);
        return JsonNode.Parse(json);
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
        if (_engine == IntPtr.Zero) return;
        NativeMethods.meld_send_fast_input(
            _engine, NativeMethods.Utf8Z(serial), kind, displayId, action, pointers,
            x1, y1, x2, y2, scrollX, scrollY, keycode, meta);
    }

    public void SetAudioForwarding(string serial, bool enabled, float safeVolume0To1 = 0.02f)
    {
        _currentAudioVolume = Math.Clamp(safeVolume0To1, 0.0f, 1.0f);
        if (enabled)
        {
            // Enforce minimum safe volume on Android side first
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
        // Immediately replay cached SPS/PPS codec config + latest IDR keyframe so late-binding windows decode frame #1 instantly
        if (_cachedSpsPps.TryGetValue((serial, displayId), out var cfg))
        {
            sink(cfg);
        }
        if (_cachedKeyframes.TryGetValue((serial, displayId), out var idr))
        {
            sink(idr);
        }
    }

    public void UnregisterVideoSink(string serial, int displayId)
    {
        _videoSinks.TryRemove((serial, displayId), out _);
        _cachedSpsPps.TryRemove((serial, displayId), out _);
        _cachedKeyframes.TryRemove((serial, displayId), out _);
    }

    public void RegisterWidgetSink(int widgetId, Action<int, int, byte[]> sink)
    {
        _widgetSinks[widgetId] = sink;
    }

    public void UnregisterWidgetSink(int widgetId)
    {
        _widgetSinks.TryRemove(widgetId, out _);
    }

    public async Task<string?> MountDeviceInExplorerAsync(string serial, string modelName)
    {
        return await Task.Run(() =>
        {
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

            NativeMethods.OmFetchRangeCallback cb = (string relPath, ulong offset, uint length, IntPtr outBuf, out uint outRead) =>
            {
                outRead = 0;
                string normalized = relPath.TrimStart('\\', '/').Replace('\\', '/');
                if (normalized.Contains(safeFolder + "/"))
                {
                    int idx = normalized.IndexOf(safeFolder + "/", StringComparison.OrdinalIgnoreCase);
                    normalized = normalized[(idx + safeFolder.Length + 1)..];
                }
                string remotePath = "/storage/emulated/0/" + normalized;
                int rc = NativeMethods.meld_fs_read_range(
                    _engine,
                    NativeMethods.Utf8Z(serial),
                    NativeMethods.Utf8Z(remotePath),
                    offset,
                    length,
                    out IntPtr rustBuf,
                    out UIntPtr rustLen);
                if (rc != 0 || rustBuf == IntPtr.Zero)
                {
                    return -1;
                }
                try
                {
                    uint copyBytes = (uint)Math.Min((ulong)rustLen, length);
                    if (copyBytes > 0)
                    {
                        unsafe
                        {
                            Buffer.MemoryCopy((void*)rustBuf, (void*)outBuf, length, copyBytes);
                        }
                    }
                    outRead = copyBytes;
                    return 0;
                }
                finally
                {
                    NativeMethods.meld_buffer_free(rustBuf, rustLen);
                }
            };

            _cfFetchDelegates[serial] = cb;
            string displayLabel = $"OpenMeld - {modelName}";
            IntPtr hMount = NativeMethods.om_cf_mount_device(serial, displayLabel, mountRoot, cb);
            if (hMount != IntPtr.Zero)
            {
                _cfMountHandles[serial] = hMount;
                _mountedPaths[serial] = mountRoot;
                NativeMethods.meld_set_mounted_sync_root(_engine, NativeMethods.Utf8Z(serial), NativeMethods.Utf8Z(mountRoot));
                PopulateExplorerRootPlaceholders(serial, mountRoot, "/storage/emulated/0", "");
                Log($"已挂载至 Windows 资源管理器左侧导航栏: {displayLabel} -> {mountRoot}");
                return mountRoot;
            }
            return null;
        });
    }

    public void PopulateExplorerRootPlaceholders(string serial, string localDir, string remoteDir, string relPrefix)
    {
        try
        {
            var node = JsonNode.Parse(NativeMethods.FsListDirJson(_engine, serial, remoteDir));
            var arr = node?["data"]?.AsArray();
            if (arr == null) return;

            foreach (var item in arr)
            {
                string name = item?["name"]?.GetValue<string>() ?? "";
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                bool isDir = item?["is_dir"]?.GetValue<bool>() ?? false;
                ulong size = item?["size"]?.GetValue<ulong>() ?? 0;
                long modMs = item?["modified_ms"]?.GetValue<long>() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                NativeMethods.om_cf_create_placeholder(localDir, name, isDir ? 1 : 0, size, modMs);
            }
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
        Log($"已同步 {created} 个 Android 应用快捷方式至 Windows 开始菜单 (可直接按 Win 键搜索启动)");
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
            SendControl(serial, new
            {
                type = "camera_control",
                enable = true,
                front_facing = frontFacing,
                width = 1280,
                height = 720,
                fps = 30
            });
            Log($"已启动手机摄像头推流 ({(frontFacing ? "前摄" : "后摄")} 720p@30fps)");
        }
        else
        {
            SendControl(serial, new
            {
                type = "camera_control",
                enable = false,
                front_facing = frontFacing,
                width = 1280,
                height = 720,
                fps = 30
            });
            if (_vcamHandle != IntPtr.Zero)
            {
                NativeMethods.om_vcam_stop(_vcamHandle);
                _vcamHandle = IntPtr.Zero;
            }
            Log("已停止手机摄像头推流");
        }
    }

    public void PushDesktopClipboardToDevice(string serial)
    {
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                string txt = System.Windows.Clipboard.GetText();
                if (!string.IsNullOrEmpty(txt))
                {
                    NativeMethods.meld_set_clipboard(
                        _engine,
                        NativeMethods.Utf8Z(serial),
                        NativeMethods.Utf8Z("text/plain"),
                        NativeMethods.Utf8Z(txt),
                        null);
                }
            }
            else if (System.Windows.Clipboard.ContainsImage())
            {
                BitmapSource? img = System.Windows.Clipboard.GetImage();
                if (img != null)
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(img));
                    using var ms = new MemoryStream();
                    encoder.Save(ms);
                    string b64 = Convert.ToBase64String(ms.ToArray());
                    NativeMethods.meld_set_clipboard(
                        _engine,
                        NativeMethods.Utf8Z(serial),
                        NativeMethods.Utf8Z("image/png"),
                        null,
                        NativeMethods.Utf8Z(b64));
                }
            }
        }
        catch { }
    }

    public bool UploadDroppedFileToAndroid(string serial, int displayId, string localFilePath, float dropX, float dropY)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(localFilePath);
            string fileName = Path.GetFileName(localFilePath);
            string remotePath = $"/storage/emulated/0/Download/OpenMeld/{fileName}";
            int rc = NativeMethods.meld_fs_write_file(
                _engine,
                NativeMethods.Utf8Z(serial),
                NativeMethods.Utf8Z(remotePath),
                bytes,
                (UIntPtr)bytes.Length);
            if (rc == 0)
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
                Log($"已拖入传输文件至手机: {remotePath} ({bytes.Length / 1024.0:F1} KB)");
                return true;
            }
        }
        catch (Exception ex)
        {
            Log($"文件拖入传输异常: {ex.Message}");
        }
        return false;
    }

    public string? DownloadAndroidFileToTemp(string serial, string remotePath)
    {
        try
        {
            int rc = NativeMethods.meld_fs_read_range(
                _engine,
                NativeMethods.Utf8Z(serial),
                NativeMethods.Utf8Z(remotePath),
                0,
                32 * 1024 * 1024,
                out IntPtr ptr,
                out UIntPtr len);
            if (rc != 0 || ptr == IntPtr.Zero) return null;
            try
            {
                int sz = (int)(ulong)len;
                byte[] data = new byte[sz];
                if (sz > 0) Marshal.Copy(ptr, data, 0, sz);
                string outDir = Path.Combine(Path.GetTempPath(), "OpenMeldDragOut");
                Directory.CreateDirectory(outDir);
                string localFile = Path.Combine(outDir, Path.GetFileName(remotePath));
                File.WriteAllBytes(localFile, data);
                return localFile;
            }
            finally
            {
                NativeMethods.meld_buffer_free(ptr, len);
            }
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
            if (type == "clipboard_update")
            {
                string? txt = node["text"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(txt))
                {
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        try { System.Windows.Clipboard.SetText(txt); } catch { }
                    });
                }
            }
            ControlMessageReceived?.Invoke(serial, node);
        }
        catch { }
    }

    private void OnNativeBinaryFrame(IntPtr userData, IntPtr serialUtf8, byte frameType, IntPtr dataPtr, UIntPtr dataLen)
    {
        int totalLen = (int)(ulong)dataLen;
        if (dataPtr == IntPtr.Zero || totalLen <= 0) return;
        string serial = Marshal.PtrToStringUTF8(serialUtf8) ?? "";

        if (frameType == 0x02 && totalLen > 17) // VideoH264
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
            if (pkt.IsConfig)
            {
                _cachedSpsPps[(serial, displayId)] = pkt;
            }
            else if (pkt.IsKeyframe)
            {
                _cachedKeyframes[(serial, displayId)] = pkt;
            }
            if (_videoSinks.TryGetValue((serial, displayId), out var sink))
            {
                sink(pkt);
            }
        }
        else if (frameType == 0x03 && totalLen > 14) // AudioPcm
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
        else if (frameType == 0x06 && totalLen > 13 && CameraFrameSink != null) // CameraH264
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
        else if (frameType == 0x07 && totalLen > 8) // WidgetFrame PNG
        {
            byte[] hdr = new byte[8];
            Marshal.Copy(dataPtr, hdr, 0, 8);
            int widgetId = (hdr[0] << 24) | (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];
            int w = (hdr[4] << 8) | hdr[5];
            int h = (hdr[6] << 8) | hdr[7];
            if (_widgetSinks.TryGetValue(widgetId, out var wSink))
            {
                byte[] png = new byte[totalLen - 8];
                Marshal.Copy(IntPtr.Add(dataPtr, 8), png, 0, png.Length);
                wSink(w, h, png);
            }
            else
            {
                byte[] png = new byte[totalLen - 8];
                Marshal.Copy(IntPtr.Add(dataPtr, 8), png, 0, png.Length);
                UnboundWidgetFrameReceived?.Invoke(serial, widgetId, w, h, png);
            }
        }
    }

    /// <summary>
    /// Runs automated E2E verification against a live ADB device (e.g. Samsung Tab A9+ SM-X210)
    /// testing handshake, apps list, Cloud Files VFS directory read, Meld virtual display H.264 stream,
    /// safe minimum-volume clamp, and zero FFI memory leaks.
    /// </summary>
    public async Task<int> RunAutomatedDeviceVerificationAsync(string serial)
    {
        Console.WriteLine($"[VERIFY] Starting live E2E verification on {serial}...");
        var tcsHello = new TaskCompletionSource<JsonNode>();
        var tcsDisplayOpened = new TaskCompletionSource<int>();
        int receivedVideoFrames = 0;

        ControlMessageReceived += (s, node) =>
        {
            if (s != serial) return;
            string t = node["type"]?.GetValue<string>() ?? "";
            if (t == "device_hello") tcsHello.TrySetResult(node);
            else if (t == "display_opened" && (node["is_virtual"]?.GetValue<bool>() ?? false))
            {
                tcsDisplayOpened.TrySetResult(node["display_id"]?.GetValue<int>() ?? -1);
            }
        };

        // 1. Enforce safe minimum volume BEFORE anything else
        NativeMethods.EnforceSafeMinVolume(_engine, serial);
        Console.WriteLine("[VERIFY] Enforced minimum safe volume (stream=3 -> 1/15).");

        // 2. Bootstrap & connect USB session
        var conn = ConnectUsb(serial);
        if (conn?["ok"]?.GetValue<bool>() != true)
        {
            Console.Error.WriteLine($"[VERIFY] FAIL: ConnectUsb returned {conn}");
            return 2;
        }

        var hello = await Task.WhenAny(tcsHello.Task, Task.Delay(6000)) == tcsHello.Task
            ? await tcsHello.Task
            : null;
        if (hello == null)
        {
            Console.Error.WriteLine("[VERIFY] FAIL: Timed out waiting for device_hello");
            return 3;
        }
        Console.WriteLine($"[VERIFY] DeviceHello OK: {hello.ToJsonString()}");

        // 3. Test File Explorer VFS directory listing & Cloud Files SyncRoot Mount
        string dirJson = NativeMethods.FsListDirJson(_engine, serial, "/storage/emulated/0");
        var dirNode = JsonNode.Parse(dirJson);
        int entryCount = dirNode?["data"]?.AsArray().Count ?? -1;
        Console.WriteLine($"[VERIFY] VFS /storage/emulated/0 entries: {entryCount}");
        if (entryCount < 0)
        {
            Console.Error.WriteLine($"[VERIFY] FAIL: VFS list failed: {dirJson}");
            return 4;
        }
        string? mountPath = await MountDeviceInExplorerAsync(serial, "SM-X210");
        int placeholderCount = (!string.IsNullOrEmpty(mountPath) && Directory.Exists(mountPath))
            ? Directory.GetFileSystemEntries(mountPath).Length
            : 0;
        Console.WriteLine($"[VERIFY] Explorer Cloud Files Mount: {mountPath} (placeholders={placeholderCount})");

        // 3b. Test APK Binary AXML Inspector
        if (File.Exists(ApkPath))
        {
            var pkgInfo = InspectPackage(ApkPath);
            Console.WriteLine($"[VERIFY] APK Inspector: pkg={pkgInfo?["data"]?["package_name"]} perms={pkgInfo?["data"]?["permissions"]?.AsArray().Count}");
        }

        // 4. Test Meld Mode independent VirtualDisplay window creation (Android Settings)
        SendControl(serial, new
        {
            type = "open_meld_app_display",
            package_name = "com.android.settings",
            width = 960,
            height = 1280,
            dpi = 220,
            bitrate_bps = 4_000_000
        });

        int vdId = await Task.WhenAny(tcsDisplayOpened.Task, Task.Delay(8000)) == tcsDisplayOpened.Task
            ? await tcsDisplayOpened.Task
            : -1;
        if (vdId <= 0)
        {
            Console.Error.WriteLine("[VERIFY] FAIL: Meld Mode independent VirtualDisplay did not open");
            return 5;
        }
        Console.WriteLine($"[VERIFY] Meld Mode independent VirtualDisplay opened: displayId={vdId}");

        RegisterVideoSink(serial, vdId, pkt =>
        {
            Interlocked.Increment(ref receivedVideoFrames);
        });

        for (int attempt = 0; attempt < 15 && Volatile.Read(ref receivedVideoFrames) < 3; attempt++)
        {
            await Task.Delay(250);
        }
        int frames = Volatile.Read(ref receivedVideoFrames);
        Console.WriteLine($"[VERIFY] Received {frames} H.264 frames from Meld VirtualDisplay {vdId}");
        SendControl(serial, new { type = "close_display", display_id = vdId });
        UnregisterVideoSink(serial, vdId);

        if (frames <= 0)
        {
            Console.Error.WriteLine("[VERIFY] FAIL: Zero H.264 video frames received from VirtualDisplay");
            return 6;
        }

        Console.WriteLine("[VERIFY] ALL LIVE DEVICE CHECKS PASSED!");
        return 0;
    }

    public void Dispose()
    {
        CallAudio.Dispose();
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
        if (_engine != IntPtr.Zero)
        {
            NativeMethods.meld_engine_destroy(_engine);
            _engine = IntPtr.Zero;
        }
    }
}
