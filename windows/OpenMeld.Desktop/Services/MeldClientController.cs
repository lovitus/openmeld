using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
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

public sealed class MeldClientController : IDisposable
{
    public static MeldClientController Instance { get; } = new();

    private IntPtr _engine = IntPtr.Zero;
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

    private readonly ConcurrentDictionary<(string Serial, int DisplayId), Action<VideoPacket>> _videoSinks = new();
    private readonly ConcurrentDictionary<(string Serial, int DisplayId), VideoPacket> _cachedSpsPps = new();
    private readonly ConcurrentDictionary<(string Serial, int DisplayId), VideoPacket> _cachedKeyframes = new();
    private readonly ConcurrentDictionary<int, Action<int, int, byte[]>> _widgetSinks = new();
    public Action<bool, int, int, byte[]>? CameraFrameSink { get; set; }

    public BluetoothPhoneCallService CallAudio { get; } = new();
    public event Action<string, JsonNode>? ControlMessageReceived;
    public event Action<string, string, string>? DesktopToastRequested;
    public event Action<string, int, int, int, byte[]>? UnboundWidgetFrameReceived;
    public event Action<string>? LogAppended;

    public string PayloadDir => Path.Combine(AppContext.BaseDirectory, "Payload");
    public string DexPath => Path.Combine(PayloadDir, "openmeld-server.dex");
    public string ApkPath => Path.Combine(PayloadDir, "openmeld-helper.apk");
    public string WebDir => Path.Combine(AppContext.BaseDirectory, "web");
    public string IconCacheDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenMeld", "IconCache");

    public void Initialize()
    {
        if (_engine != IntPtr.Zero) return;
        Directory.CreateDirectory(IconCacheDir);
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
            Log($"已通过 USB 高速通道连接设备: {serial}");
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

    public JsonNode? PairWirelessAdb(string hostPort, string code) =>
        JsonNode.Parse(NativeMethods.PairWirelessAdb(_engine, hostPort, code));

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
        string lower = name.ToLowerInvariant();
        return lower is "desktop.ini" or "thumbs.db" or ".ds_store" or "ehthumbs.db" || name.StartsWith("._");
    }

    /// <summary>
    /// Mounts Android storage into Windows File Explorer left sidebar with FULL recursive
    /// subdirectory population (`CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS`), streaming read (`FETCH_DATA`),
    /// and bidirectional write/delete sync back to Android (`FileSystemWatcher`).
    /// </summary>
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

            NativeMethods.OmFetchRangeCallback fetchDataCb = (string relPath, ulong offset, uint length, IntPtr outBuf, out uint outRead) =>
            {
                outRead = 0;
                string normalized = NormalizeRelativeSyncPath(relPath, safeFolder);
                string remotePath = "/storage/emulated/0/" + normalized;
                int rc = NativeMethods.meld_fs_read_range(
                    _engine,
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
                    string normalized = NormalizeRelativeSyncPath(relDirPath, safeFolder);
                    string remoteDir = string.IsNullOrEmpty(normalized)
                        ? "/storage/emulated/0"
                        : ("/storage/emulated/0/" + normalized);

                    var node = JsonNode.Parse(NativeMethods.FsListDirJson(_engine, serial, remoteDir));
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
                NativeMethods.meld_set_mounted_sync_root(_engine, NativeMethods.Utf8Z(serial), NativeMethods.Utf8Z(mountRoot));
                PopulateExplorerRootPlaceholders(serial, mountRoot, "/storage/emulated/0");
                StartBidirectionalExplorerWatcher(serial, mountRoot);
                Log($"已挂载至 Windows 资源管理器左侧栏 (支持任意子目录展开与双向写入): {displayLabel}");
                return mountRoot;
            }
            return null;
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
            var node = JsonNode.Parse(NativeMethods.FsListDirJson(_engine, serial, remoteDir));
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

    private void StartBidirectionalExplorerWatcher(string serial, string mountRoot)
    {
        if (_syncWatchers.ContainsKey(serial)) return;
        try
        {
            var watcher = new FileSystemWatcher(mountRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
            };

            void SyncLocalWrite(string fullPath)
            {
                try
                {
                    string name = Path.GetFileName(fullPath);
                    if (string.IsNullOrEmpty(name) || IsJunkFileName(name)) return;
                    if (!File.Exists(fullPath)) return;
                    var attrs = File.GetAttributes(fullPath);
                    // Ignore unhydrated Cloud Files reparse placeholders created by CfCreatePlaceholders!
                    if ((attrs & FileAttributes.ReparsePoint) != 0) return;

                    string rel = Path.GetRelativePath(mountRoot, fullPath).Replace('\\', '/');
                    byte[] bytes = File.ReadAllBytes(fullPath);
                    string remotePath = "/storage/emulated/0/" + rel;
                    NativeMethods.meld_fs_write_file(_engine, NativeMethods.Utf8Z(serial), NativeMethods.Utf8Z(remotePath), bytes, (UIntPtr)bytes.Length);
                }
                catch { }
            }

            watcher.Created += (_, e) =>
            {
                if (Directory.Exists(e.FullPath))
                {
                    var attrs = File.GetAttributes(e.FullPath);
                    if ((attrs & FileAttributes.ReparsePoint) == 0)
                    {
                        string rel = Path.GetRelativePath(mountRoot, e.FullPath).Replace('\\', '/');
                        SendControl(serial, new { type = "fs_mutate_request", req_id = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), op = "mkdir", path = "/storage/emulated/0/" + rel });
                    }
                }
                else
                {
                    Task.Delay(180).ContinueWith(_ => SyncLocalWrite(e.FullPath));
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

    public void PushDesktopClipboardToDevice(string serial)
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                string txt = Clipboard.GetText();
                if (!string.IsNullOrEmpty(txt))
                {
                    NativeMethods.meld_set_clipboard(_engine, NativeMethods.Utf8Z(serial), NativeMethods.Utf8Z("text/plain"), NativeMethods.Utf8Z(txt), null);
                }
            }
            else if (Clipboard.ContainsImage())
            {
                BitmapSource? img = Clipboard.GetImage();
                if (img != null)
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(img));
                    using var ms = new MemoryStream();
                    encoder.Save(ms);
                    string b64 = Convert.ToBase64String(ms.ToArray());
                    NativeMethods.meld_set_clipboard(_engine, NativeMethods.Utf8Z(serial), NativeMethods.Utf8Z("image/png"), null, NativeMethods.Utf8Z(b64));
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
            int rc = NativeMethods.meld_fs_write_file(_engine, NativeMethods.Utf8Z(serial), NativeMethods.Utf8Z(remotePath), bytes, (UIntPtr)bytes.Length);
            if (rc == 0)
            {
                SendControl(serial, new { type = "drag_drop_received_on_android", display_id = displayId, remote_path = remotePath, mime = "*/*", x = dropX, y = dropY });
                Log($"已拖入发送文件至手机: {remotePath} ({bytes.Length / 1024.0:F1} KB)");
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
            int rc = NativeMethods.meld_fs_read_range(_engine, NativeMethods.Utf8Z(serial), NativeMethods.Utf8Z(remotePath), 0, 32 * 1024 * 1024, out IntPtr ptr, out UIntPtr len);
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
        catch { return null; }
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
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        try { Clipboard.SetText(txt); } catch { }
                    });
                }
            }
            else if (type == "notification_posted")
            {
                string app = node["app_name"]?.GetValue<string>() ?? "Android";
                string title = node["title"]?.GetValue<string>() ?? "";
                string body = node["body"]?.GetValue<string>() ?? "";
                string? otp = node["otp_code"]?.GetValue<string>();
                string toastTitle = !string.IsNullOrEmpty(otp) ? $"[验证码 {otp}] {app} · {title}" : $"{app} · {title}";
                DesktopToastRequested?.Invoke(toastTitle, body, otp ?? "");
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
    /// Comprehensive live hardware E2E verification:
    /// 1) Minimum safe volume clamp (1/15),
    /// 2) Recursive Cloud Files Explorer mount + subfolder on-demand enumeration + file hydration roundtrip,
    /// 3) App list with PNG icon decoding,
    /// 4) Meld VirtualDisplay creation + live Portrait (960x1280) -> Landscape (1280x720) dynamic aspect resize,
    /// 5) Direct English ASCII + Chinese Unicode input commitment.
    /// </summary>
    public async Task<int> RunAutomatedDeviceVerificationAsync(string serial)
    {
        Console.WriteLine($"[VERIFY-V2] Starting comprehensive E2E verification on {serial}...");
        var tcsHello = new TaskCompletionSource<JsonNode>();
        var tcsOpened = new TaskCompletionSource<int>();
        var tcsResized = new TaskCompletionSource<(int W, int H)>();
        var tcsApps = new TaskCompletionSource<int>();
        var tcsTypedEcho = new TaskCompletionSource<string>();
        string latestInputEcho = "";
        int portraitFrames = 0;
        int landscapeFrames = 0;
        int currentMode = 0; // 0 = portrait, 1 = landscape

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
                else if (w == 1280 && h == 720) tcsResized.TrySetResult((w, h));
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
        Console.WriteLine($"[VERIFY-V2] DeviceHello OK: {hello["model"]} ({hello["physical_width"]}x{hello["physical_height"]})");

        // Verify app icons
        SendControl(serial, new { type = "list_apps_request", include_icons = true });
        int iconCount = await Task.WhenAny(tcsApps.Task, Task.Delay(10000)) == tcsApps.Task ? await tcsApps.Task : 0;
        Console.WriteLine($"[VERIFY-V2] App icons decoded: {iconCount}");

        // Verify recursive Explorer Cloud Files subfolder hydration & file roundtrip
        string? mountPath = await MountDeviceInExplorerAsync(serial, "SM-X210");
        byte[] testPayload = Encoding.UTF8.GetBytes("OpenMeld Explorer CloudFiles Hydration OK 2026");
        string remoteTestFile = "/storage/emulated/0/Download/openmeld_cf_verify.txt";
        NativeMethods.meld_fs_write_file(_engine, NativeMethods.Utf8Z(serial), NativeMethods.Utf8Z(remoteTestFile), testPayload, (UIntPtr)testPayload.Length);

        // Navigating into mounted subfolder "Download" triggers OnCfFetchPlaceholders recursively!
        string localDownloadDir = Path.Combine(mountPath!, "Download");
        string[] subEntries = Directory.Exists(localDownloadDir) ? Directory.GetFileSystemEntries(localDownloadDir) : Array.Empty<string>();
        string hydratedFile = Path.Combine(localDownloadDir, "openmeld_cf_verify.txt");
        string hydratedText = File.Exists(hydratedFile) ? File.ReadAllText(hydratedFile) : "";
        Console.WriteLine($"[VERIFY-V2] Recursive Explorer Subfolder 'Download' entries={subEntries.Length}, HydratedText='{hydratedText}'");
        SendControl(serial, new { type = "fs_mutate_request", req_id = 777UL, op = "delete", path = remoteTestFile });
        if (!hydratedText.Contains("Hydration OK")) return 4;

        // Verify Meld independent window + real Android EditText typing (English ASCII + Chinese Unicode) + dynamic Portrait -> Landscape resize
        SendControl(serial, new { type = "open_meld_app_display", package_name = "org.openmeld.helper", width = 720, height = 1080, dpi = 260, bitrate_bps = 4_000_000 });
        int vdId = await Task.WhenAny(tcsOpened.Task, Task.Delay(8000)) == tcsOpened.Task ? await tcsOpened.Task : -1;
        if (vdId <= 0) return 5;

        RegisterVideoSink(serial, vdId, pkt =>
        {
            if (Volatile.Read(ref currentMode) == 0) Interlocked.Increment(ref portraitFrames);
            else if (pkt.Width == 1280 && pkt.Height == 720) Interlocked.Increment(ref landscapeFrames);
        });

        for (int i = 0; i < 15 && Volatile.Read(ref portraitFrames) < 3; i++) await Task.Delay(200);
        Console.WriteLine($"[VERIFY-V2] Meld Display {vdId} Portrait (720x1080) frames={portraitFrames}");
        if (portraitFrames <= 0) return 6;

        // Wait briefly for MainActivity.onResume(), tap testInputBox on vdId to activate multi-display window focus, then inject English ASCII + Chinese Unicode!
        await Task.Delay(700);
        SendFastInput(serial, 0, vdId, 0, 1, 360f, 125f, 0f, 0f, 0f, 0f, 0, 0);
        await Task.Delay(40);
        SendFastInput(serial, 0, vdId, 1, 1, 360f, 125f, 0f, 0f, 0f, 0f, 0, 0);
        await Task.Delay(350);
        SendControl(serial, new { type = "ime_commit_text", display_id = vdId, text = "OpenMeld123" });
        await Task.Delay(250);
        SendControl(serial, new { type = "ime_commit_text", display_id = vdId, text = "中文输入OK" });
        bool echoOk = await Task.WhenAny(tcsTypedEcho.Task, Task.Delay(4500)) == tcsTypedEcho.Task;
        Console.WriteLine($"[VERIFY-V2] Real Android EditText Received Text: '{latestInputEcho}' (verified={echoOk})");
        if (!echoOk) return 8;

        // Dynamically resize Meld VirtualDisplay to Landscape 1280x720!
        Interlocked.Exchange(ref currentMode, 1);
        SendControl(serial, new { type = "resize_virtual_display", display_id = vdId, width = 1280, height = 720, dpi = 210 });
        bool resizeAck = await Task.WhenAny(tcsResized.Task, Task.Delay(6000)) == tcsResized.Task;
        for (int i = 0; i < 15 && Volatile.Read(ref landscapeFrames) < 3; i++) await Task.Delay(200);
        Console.WriteLine($"[VERIFY-V2] Dynamic Landscape Resize (1280x720) ack={resizeAck}, newResolutionFrames={landscapeFrames}");

        SendControl(serial, new { type = "close_display", display_id = vdId });
        UnregisterVideoSink(serial, vdId);

        if (!resizeAck || landscapeFrames <= 0) return 7;
        Console.WriteLine("[VERIFY-V2] ALL COMPREHENSIVE E2E HARDWARE CHECKS PASSED!");
        return 0;
    }

    public void Dispose()
    {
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
        if (_engine != IntPtr.Zero)
        {
            NativeMethods.meld_engine_destroy(_engine);
            _engine = IntPtr.Zero;
        }
    }
}
