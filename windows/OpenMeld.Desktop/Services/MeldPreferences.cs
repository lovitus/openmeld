using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenMeld.Desktop.Services;

public enum CompatibilityScope
{
    Off = 0,
    CurrentApp = 1,
    AllApps = 2
}

public sealed record SavedSizeDip(double Width, double Height);

public sealed record DeviceHistoryEntry(string Serial, string Model, string TransportType, long LastSeenUnixMs);

public sealed class MeldPreferencesData
{
    public Dictionary<string, double> PhoneHeights { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, SavedSizeDip> FusionSizes { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, double> FusionZooms { get; set; } = new(StringComparer.Ordinal);
    public CompatibilityScope CompatibilityScope { get; set; } = CompatibilityScope.Off;
    public Dictionary<string, bool> CompatibilityAppOverrides { get; set; } = new(StringComparer.Ordinal);
    public List<string> PinnedApps { get; set; } = new();
    public Dictionary<string, string> DeviceNicknames { get; set; } = new(StringComparer.Ordinal);
    public List<DeviceHistoryEntry> DeviceHistory { get; set; } = new();
    public bool FusionModeEnabled { get; set; } = true;
    public int RightClickMode { get; set; } = 0; // 0 = 600ms Long-Press, 1 = Back
    public bool IgnoreSystemFiles { get; set; } = true;
    public bool PhoneCallsEnabled { get; set; } = true;
    public bool AudioHeadphoneYield { get; set; } = true;
    public bool FusionOpenLinksOnPc { get; set; } = true;
    public bool CallRecordingConsentAccepted { get; set; } = false;
    public bool ClipboardAutoSync { get; set; } = true;
    public List<string> MutedNotificationPackages { get; set; } = new();
    public Dictionary<string, string> NavigationShortcuts { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, GameControlsProfile> GameControlProfiles { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Thread-safe JSON preference store persisted at %LOCALAPPDATA%\OpenMeld\preferences.json.
/// Uses dirty-checked 600ms debounced writes so redundant updates perform ZERO disk I/O,
/// with synchronous FlushIfDirty() on Application.Exit / Dispose.
/// </summary>
public sealed class MeldPreferences : IDisposable
{
    public const int DefaultSaveDebounceMs = 600;
    public const int MaxDeviceHistoryEntries = 32;
    public const long DeviceHistoryChurnGuardWindowMs = 300_000L;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, WeakReference<MeldPreferences>> ActiveStoresByPath =
        new(StringComparer.OrdinalIgnoreCase);

    public static MeldPreferences Instance { get; } = new(
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenMeld",
            "preferences.json"));

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly string _normalizedPath;
    private readonly int _debounceMs;
    private readonly Timer _saveDebounceTimer;
    private MeldPreferencesData _data = new();
    private string _lastSavedJson = "";
    private bool _isDirty;
    private long _diskWriteCount;

    public event Action? Changed;
    public event Action<int>? RightClickModeChanged;
    public event Action? CompatibilityChanged;

    public MeldPreferences(string filePath, int debounceMs = DefaultSaveDebounceMs)
    {
        _filePath = filePath;
        _normalizedPath = Path.GetFullPath(filePath);
        _debounceMs = Math.Max(0, debounceMs);
        _saveDebounceTimer = new Timer(_ => FlushIfDirty(), null, Timeout.Infinite, Timeout.Infinite);

        if (ActiveStoresByPath.TryGetValue(_normalizedPath, out var existingRef)
            && existingRef.TryGetTarget(out var existingStore)
            && !ReferenceEquals(existingStore, this))
        {
            existingStore.FlushIfDirty();
        }

        Load();
        ActiveStoresByPath[_normalizedPath] = new WeakReference<MeldPreferences>(this);
    }

    public string FilePath => _filePath;
    public long DiskWriteCount => Interlocked.Read(ref _diskWriteCount);

    public bool HasPendingChanges
    {
        get { lock (_gate) return _isDirty; }
    }

    public void Load()
    {
        lock (_gate)
        {
            _isDirty = false;
            _saveDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            try
            {
                if (File.Exists(_filePath))
                {
                    string json = File.ReadAllText(_filePath);
                    var parsed = JsonSerializer.Deserialize<MeldPreferencesData>(json, JsonOpts);
                    if (parsed != null)
                    {
                        parsed.DeviceHistory ??= new();
                        _data = parsed;
                        _lastSavedJson = JsonSerializer.Serialize(_data, JsonOpts);
                        return;
                    }
                }
            }
            catch
            {
            }
            _data = new MeldPreferencesData();
            _lastSavedJson = JsonSerializer.Serialize(_data, JsonOpts);
        }
    }

    public void Save()
    {
        bool changedOnMutation;
        bool flushImmediately = _debounceMs == 0;
        lock (_gate)
        {
            string currentJson = JsonSerializer.Serialize(_data, JsonOpts);
            if (string.Equals(currentJson, _lastSavedJson, StringComparison.Ordinal))
            {
                _isDirty = false;
                _saveDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                changedOnMutation = false;
            }
            else
            {
                _isDirty = true;
                if (!flushImmediately)
                {
                    _saveDebounceTimer.Change(_debounceMs, Timeout.Infinite);
                }
                changedOnMutation = true;
            }
        }

        if (flushImmediately && changedOnMutation)
        {
            FlushIfDirty();
        }
        if (changedOnMutation)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Synchronously writes preferences.json to disk ONLY if the current serialized JSON differs from _lastSavedJson.
    /// Returns true if a disk write actually occurred.
    /// </summary>
    public bool FlushIfDirty()
    {
        lock (_gate)
        {
            _saveDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            if (!_isDirty) return false;

            string currentJson = JsonSerializer.Serialize(_data, JsonOpts);
            if (string.Equals(currentJson, _lastSavedJson, StringComparison.Ordinal))
            {
                _isDirty = false;
                return false;
            }

            try
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string tmp = _filePath + ".tmp";
                File.WriteAllText(tmp, currentJson);
                File.Move(tmp, _filePath, overwrite: true);
                _lastSavedJson = currentJson;
                _isDirty = false;
                Interlocked.Increment(ref _diskWriteCount);
                return true;
            }
            catch
            {
                // Best-effort persistence in read-only or sandboxed environments
                _isDirty = false;
                return false;
            }
        }
    }

    public void Dispose()
    {
        FlushIfDirty();
        _saveDebounceTimer.Dispose();
    }

    public static string PhoneHeightKey(string serial, bool landscape) =>
        $"phoneHeight.{serial}.{(landscape ? "Landscape" : "Portrait")}";

    public double? GetPhoneVideoHeight(string serial, bool landscape)
    {
        lock (_gate)
        {
            string key = PhoneHeightKey(serial, landscape);
            return _data.PhoneHeights.TryGetValue(key, out double h) && h > 100.0 ? h : null;
        }
    }

    public void SetPhoneVideoHeight(string serial, bool landscape, double heightDip)
    {
        if (string.IsNullOrWhiteSpace(serial) || heightDip <= 100.0) return;
        lock (_gate)
        {
            _data.PhoneHeights[PhoneHeightKey(serial, landscape)] = Math.Round(heightDip, 1);
        }
        Save();
    }

    public (double Width, double Height)? GetFusionSize(string appKey)
    {
        lock (_gate)
        {
            if (_data.FusionSizes.TryGetValue(appKey, out var sz) && sz.Width >= 200.0 && sz.Height >= 200.0)
            {
                return (sz.Width, sz.Height);
            }
            return null;
        }
    }

    public void SetFusionSize(string appKey, double widthDip, double heightDip)
    {
        if (string.IsNullOrWhiteSpace(appKey) || widthDip < 200.0 || heightDip < 200.0) return;
        lock (_gate)
        {
            _data.FusionSizes[appKey] = new SavedSizeDip(Math.Round(widthDip, 2), Math.Round(heightDip, 2));
        }
        Save();
    }

    public double GetFusionZoom(string appKey)
    {
        lock (_gate)
        {
            if (_data.FusionZooms.TryGetValue(appKey, out double z))
            {
                return Math.Round(Math.Clamp(z, 0.5, 1.5), 1);
            }
            return 1.0;
        }
    }

    public void SetFusionZoom(string appKey, double zoom)
    {
        if (string.IsNullOrWhiteSpace(appKey)) return;
        lock (_gate)
        {
            _data.FusionZooms[appKey] = Math.Round(Math.Clamp(zoom, 0.5, 1.5), 1);
        }
        Save();
    }

    public CompatibilityScope CompatibilityScope
    {
        get { lock (_gate) return _data.CompatibilityScope; }
        set
        {
            lock (_gate) _data.CompatibilityScope = value;
            Save();
            CompatibilityChanged?.Invoke();
        }
    }

    public bool IsCompatibilityEnabledForApp(string appKey)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(appKey) && _data.CompatibilityAppOverrides.TryGetValue(appKey, out bool ov))
            {
                return ov;
            }
            return _data.CompatibilityScope == CompatibilityScope.AllApps;
        }
    }

    public CompatibilityScope GetAppCompatibilityChoice(string appKey)
    {
        lock (_gate)
        {
            if (_data.CompatibilityScope == CompatibilityScope.AllApps)
            {
                if (!string.IsNullOrEmpty(appKey) && _data.CompatibilityAppOverrides.TryGetValue(appKey, out bool ov) && !ov)
                {
                    return CompatibilityScope.Off;
                }
                return CompatibilityScope.AllApps;
            }
            if (!string.IsNullOrEmpty(appKey) && _data.CompatibilityAppOverrides.TryGetValue(appKey, out bool appOn) && appOn)
            {
                return CompatibilityScope.CurrentApp;
            }
            return CompatibilityScope.Off;
        }
    }

    public void SetAppCompatibilityChoice(string appKey, CompatibilityScope choice)
    {
        lock (_gate)
        {
            switch (choice)
            {
                case CompatibilityScope.Off:
                    if (_data.CompatibilityScope == CompatibilityScope.AllApps && !string.IsNullOrEmpty(appKey))
                    {
                        _data.CompatibilityAppOverrides[appKey] = false;
                    }
                    else
                    {
                        _data.CompatibilityScope = CompatibilityScope.Off;
                        if (!string.IsNullOrEmpty(appKey))
                        {
                            _data.CompatibilityAppOverrides.Remove(appKey);
                        }
                    }
                    break;
                case CompatibilityScope.CurrentApp:
                    if (_data.CompatibilityScope == CompatibilityScope.Off)
                    {
                        _data.CompatibilityScope = CompatibilityScope.CurrentApp;
                    }
                    if (!string.IsNullOrEmpty(appKey))
                    {
                        _data.CompatibilityAppOverrides[appKey] = true;
                    }
                    break;
                case CompatibilityScope.AllApps:
                    _data.CompatibilityScope = CompatibilityScope.AllApps;
                    if (!string.IsNullOrEmpty(appKey))
                    {
                        _data.CompatibilityAppOverrides.Remove(appKey);
                    }
                    break;
            }
        }
        Save();
        CompatibilityChanged?.Invoke();
    }

    public IReadOnlyList<string> PinnedApps
    {
        get { lock (_gate) return _data.PinnedApps.ToArray(); }
    }

    public bool IsPinned(string packageName, int userId = 0)
    {
        string slotKey = WorkProfileAppIdentity.AppSlotKey(packageName, userId);
        lock (_gate) return _data.PinnedApps.Contains(slotKey, StringComparer.Ordinal);
    }

    public bool TogglePinned(string packageName, int userId = 0)
    {
        string slotKey = WorkProfileAppIdentity.AppSlotKey(packageName, userId);
        if (string.IsNullOrWhiteSpace(slotKey)) return false;
        bool nowPinned;
        lock (_gate)
        {
            int idx = _data.PinnedApps.FindIndex(p => string.Equals(p, slotKey, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _data.PinnedApps.RemoveAt(idx);
                nowPinned = false;
            }
            else
            {
                _data.PinnedApps.Add(slotKey);
                nowPinned = true;
            }
        }
        Save();
        return nowPinned;
    }

    public string GetDeviceDisplayName(string serial, string? fallbackModel = null)
    {
        lock (_gate)
        {
            if (_data.DeviceNicknames.TryGetValue(serial, out string? name) && !string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }
        return !string.IsNullOrWhiteSpace(fallbackModel) ? fallbackModel : serial;
    }

    public void SetDeviceNickname(string serial, string? nickname)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(nickname))
            {
                _data.DeviceNicknames.Remove(serial);
            }
            else
            {
                _data.DeviceNicknames[serial] = nickname.Trim();
            }
        }
        Save();
    }

    private static bool DeviceSerialMatches(string a, string b) =>
        (a.Contains(':') || b.Contains(':'))
            ? string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            : string.Equals(a, b, StringComparison.Ordinal);

    internal static string ResolvePreferredDeviceModel(string serial, string? candidateModel, string? existingModel)
    {
        string normalized = (candidateModel ?? "").Trim().Replace('_', '-');
        string prev = (existingModel ?? "").Trim();

        if (string.IsNullOrWhiteSpace(normalized) || string.Equals(normalized, serial, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(prev) ? prev : serial;
        }

        // Keep space-separated Build.MODEL (e.g. "Mi MIX 2S") when adb devices -l later reports underscored/hyphenated "Mi-MIX-2S"
        if (!string.IsNullOrWhiteSpace(prev)
            && prev.Contains(' ')
            && string.Equals(prev.Replace(' ', '-'), normalized, StringComparison.OrdinalIgnoreCase))
        {
            return prev;
        }

        return normalized;
    }

    internal static string ResolvePreferredTransportType(string serial, string? candidateTransport, string? existingTransport)
    {
        string normalized = (candidateTransport ?? "").Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            return normalized;
        }
        if (!string.IsNullOrWhiteSpace(existingTransport))
        {
            return existingTransport.Trim().ToLowerInvariant();
        }
        return serial.Contains(':') ? "wifi" : "usb";
    }

    public IReadOnlyList<DeviceHistoryEntry> GetDeviceHistory()
    {
        lock (_gate)
        {
            if (_data.DeviceHistory.Count == 0) return Array.Empty<DeviceHistoryEntry>();
            return _data.DeviceHistory
                .OrderByDescending(e => e.LastSeenUnixMs)
                .ToArray();
        }
    }

    public void UpsertDeviceHistory(string serial, string? model = null, string? transportType = null, long? nowUnixMs = null)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        serial = serial.Trim();
        if (!MeldClientController.IsPlausibleDeviceSerial(serial)) return;

        long now = nowUnixMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_gate)
        {
            int existingIdx = _data.DeviceHistory.FindIndex(e => DeviceSerialMatches(e.Serial, serial));
            DeviceHistoryEntry? existing = existingIdx >= 0 ? _data.DeviceHistory[existingIdx] : null;

            string resolvedModel = ResolvePreferredDeviceModel(serial, model, existing?.Model);
            string resolvedTransport = ResolvePreferredTransportType(serial, transportType, existing?.TransportType);

            // Zero-Disk-Write Churn Guard: if already at index 0 with identical Model & TransportType within 5 minutes, do NOT dirty or write!
            if (existingIdx == 0
                && existing != null
                && string.Equals(existing.Model, resolvedModel, StringComparison.Ordinal)
                && string.Equals(existing.TransportType, resolvedTransport, StringComparison.Ordinal)
                && now >= existing.LastSeenUnixMs
                && (now - existing.LastSeenUnixMs) < DeviceHistoryChurnGuardWindowMs)
            {
                return;
            }

            if (existingIdx >= 0)
            {
                _data.DeviceHistory.RemoveAt(existingIdx);
            }

            _data.DeviceHistory.Insert(0, new DeviceHistoryEntry(serial, resolvedModel, resolvedTransport, now));
            _data.DeviceHistory = _data.DeviceHistory
                .OrderByDescending(e => e.LastSeenUnixMs)
                .Take(MaxDeviceHistoryEntries)
                .ToList();
        }

        Save();
    }

    public bool RemoveDeviceHistory(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return false;
        string target = serial.Trim();
        int removed;
        lock (_gate)
        {
            removed = _data.DeviceHistory.RemoveAll(e => DeviceSerialMatches(e.Serial, target));
        }
        if (removed > 0)
        {
            Save();
            return true;
        }
        return false;
    }

    public int ClearOfflineDeviceHistory(IReadOnlySet<string> onlineSerials)
    {
        int removed;
        lock (_gate)
        {
            removed = _data.DeviceHistory.RemoveAll(entry =>
                onlineSerials == null
                || (!onlineSerials.Contains(entry.Serial)
                    && !onlineSerials.Any(online => !string.IsNullOrWhiteSpace(online) && DeviceSerialMatches(online.Trim(), entry.Serial))));
        }
        if (removed > 0)
        {
            Save();
        }
        return removed;
    }

    public bool FusionModeEnabled
    {
        get { lock (_gate) return _data.FusionModeEnabled; }
        set { lock (_gate) _data.FusionModeEnabled = value; Save(); }
    }

    public int RightClickMode
    {
        get { lock (_gate) return _data.RightClickMode == 1 ? 1 : 0; }
        set
        {
            int clamped = value == 1 ? 1 : 0;
            lock (_gate) _data.RightClickMode = clamped;
            Save();
            RightClickModeChanged?.Invoke(clamped);
        }
    }

    public bool IgnoreSystemFiles
    {
        get { lock (_gate) return _data.IgnoreSystemFiles; }
        set { lock (_gate) _data.IgnoreSystemFiles = value; Save(); }
    }

    public bool PhoneCallsEnabled
    {
        get { lock (_gate) return _data.PhoneCallsEnabled; }
        set { lock (_gate) _data.PhoneCallsEnabled = value; Save(); }
    }

    public bool AudioHeadphoneYield
    {
        get { lock (_gate) return _data.AudioHeadphoneYield; }
        set { lock (_gate) _data.AudioHeadphoneYield = value; Save(); }
    }

    public bool FusionOpenLinksOnPc
    {
        get { lock (_gate) return _data.FusionOpenLinksOnPc; }
        set { lock (_gate) _data.FusionOpenLinksOnPc = value; Save(); }
    }

    public bool CallRecordingConsentAccepted
    {
        get { lock (_gate) return _data.CallRecordingConsentAccepted; }
        set { lock (_gate) _data.CallRecordingConsentAccepted = value; Save(); }
    }

    public bool ClipboardAutoSync
    {
        get { lock (_gate) return _data.ClipboardAutoSync; }
        set { lock (_gate) _data.ClipboardAutoSync = value; Save(); }
    }

    public IReadOnlyList<string> MutedNotificationPackages
    {
        get { lock (_gate) return _data.MutedNotificationPackages.ToArray(); }
    }

    public bool IsNotificationPackageMuted(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName)) return false;
        lock (_gate)
        {
            return _data.MutedNotificationPackages.Contains(packageName, StringComparer.Ordinal);
        }
    }

    public bool ToggleNotificationPackageMuted(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName)) return false;
        bool nowMuted;
        lock (_gate)
        {
            int idx = _data.MutedNotificationPackages.FindIndex(p => string.Equals(p, packageName, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _data.MutedNotificationPackages.RemoveAt(idx);
                nowMuted = false;
            }
            else
            {
                _data.MutedNotificationPackages.Add(packageName);
                nowMuted = true;
            }
        }
        Save();
        return nowMuted;
    }

    public string? GetNavigationShortcutRaw(NavigationAction action)
    {
        lock (_gate)
        {
            return _data.NavigationShortcuts.TryGetValue(action.ToString(), out string? v) ? v : null;
        }
    }

    public void SetNavigationShortcutRaw(NavigationAction action, string? encoded)
    {
        lock (_gate)
        {
            string key = action.ToString();
            if (string.IsNullOrWhiteSpace(encoded))
            {
                _data.NavigationShortcuts.Remove(key);
            }
            else
            {
                _data.NavigationShortcuts[key] = encoded;
            }
        }
        Save();
    }

    public GameControlsProfile GetGameControlsProfile(string appKey)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(appKey) && _data.GameControlProfiles.TryGetValue(appKey, out var existing))
            {
                return new GameControlsProfile
                {
                    Enabled = existing.Enabled,
                    WasdStickEnabled = existing.WasdStickEnabled,
                    StickCenterX = existing.StickCenterX,
                    StickCenterY = existing.StickCenterY,
                    StickRadiusNorm = existing.StickRadiusNorm,
                    TapKeys = existing.TapKeys.Select(t => new GameTapKeyBinding
                    {
                        Key = t.Key,
                        Label = t.Label,
                        NormX = t.NormX,
                        NormY = t.NormY
                    }).ToList()
                };
            }
        }
        return new GameControlsProfile();
    }

    public void SetGameControlsProfile(string appKey, GameControlsProfile profile)
    {
        if (string.IsNullOrWhiteSpace(appKey)) return;
        lock (_gate)
        {
            _data.GameControlProfiles[appKey] = profile;
        }
        Save();
    }
}
