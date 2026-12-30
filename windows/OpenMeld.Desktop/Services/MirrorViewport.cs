using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using OpenMeld.Desktop.Interop;

namespace OpenMeld.Desktop.Services;

/// <summary>
/// Computes adaptive VirtualDisplay dimensions and densityDpi for Fusion windows
/// as well as pinned-density Compatibility Resolution viewports.
/// </summary>
public readonly record struct MirrorViewport(int Width, int Height, int DensityDpi)
{
    public const double TypographyMultiplier = 0.8;
    public const double MinimumZoom = 0.5;
    public const double MaximumZoom = 1.5;
    public const double ZoomStep = 0.1;
    public const int DefaultSessionMaxSize = 1920;
    public const int PinnedDensityMaxSize = 2400;

    private const double CompatibleShortSideDp = 392.0;
    private const int MinimumSide = 240;

    public static MirrorViewport ForWindow(
        double widthPixels,
        double heightPixels,
        double rasterizationScale,
        double zoom = 1.0,
        int sessionMaxSize = DefaultSessionMaxSize)
    {
        double rs = rasterizationScale > 0.1 ? rasterizationScale : 1.0;
        double z = zoom > 0.1 ? zoom : 1.0;
        int maxCap = sessionMaxSize > 0 ? sessionMaxSize : DefaultSessionMaxSize;
        int baseDpi = Math.Clamp(
            (int)Math.Round(160.0 * rs * TypographyMultiplier * z, MidpointRounding.AwayFromZero),
            96,
            640);
        int w = (int)Math.Round(widthPixels, MidpointRounding.AwayFromZero);
        int h = (int)Math.Round(heightPixels, MidpointRounding.AwayFromZero);
        int maxDim = Math.Max(w, h);
        double scale = (maxDim > maxCap) ? ((double)maxCap / (double)maxDim) : 1.0;
        return new MirrorViewport(
            Side(w, scale),
            Side(h, scale),
            baseDpi);
    }

    public static MirrorViewport Compatible(
        double widthPixels,
        double heightPixels,
        int phoneDensityDpi,
        double zoom = 1.0)
    {
        int effectiveDensity = phoneDensityDpi > 0 ? phoneDensityDpi : 420;
        double shortPx = CompatibleShortSideDp / (zoom * TypographyMultiplier) * (double)effectiveDensity / 160.0;
        double aspect = Math.Max(widthPixels, heightPixels) / Math.Max(Math.Min(widthPixels, heightPixels), 1.0);
        double longPx = shortPx * aspect;
        if (longPx > (double)PinnedDensityMaxSize)
        {
            shortPx *= (double)PinnedDensityMaxSize / longPx;
            longPx = PinnedDensityMaxSize;
        }
        if (shortPx < (double)MinimumSide)
        {
            longPx *= (double)MinimumSide / shortPx;
            shortPx = MinimumSide;
        }
        bool landscape = widthPixels >= heightPixels;
        return new MirrorViewport(
            Even(landscape ? longPx : shortPx),
            Even(landscape ? shortPx : longPx),
            effectiveDensity);
    }

    private static int Side(int side, double scale) =>
        Math.Max(MinimumSide, (int)Math.Round(side * scale, MidpointRounding.AwayFromZero)) & -2;

    private static int Even(double side) =>
        Math.Max((int)Math.Round(side, MidpointRounding.AwayFromZero), MinimumSide) & -2;
}

/// <summary>
/// PhoneScreenWindow sizing &amp; WM_SIZING aspect-ratio lock math.
/// </summary>
public static class PhoneScreenSizing
{
    public const double DefaultPortraitVideoHeightDip = 600.0;
    public const double DefaultLandscapeVideoHeightDip = 400.0;
    public const double MinimumPortraitVideoHeightDip = 580.0;
    public const double MinimumLandscapeVideoHeightDip = 305.0;
    public const double WorkAreaMarginDip = 96.0;
    public const double FallbackPortraitAspect = 6.0 / 13.0;

    public static double MinimumVideoHeight(bool landscape) =>
        landscape ? MinimumLandscapeVideoHeightDip : MinimumPortraitVideoHeightDip;

    public static double DefaultVideoHeight(bool landscape) =>
        landscape ? DefaultLandscapeVideoHeightDip : DefaultPortraitVideoHeightDip;

    public static (double WidthDip, double HeightDip) ContentSize(
        double videoHeightDip,
        double aspect,
        double chromeWidthDip,
        double chromeHeightDip)
    {
        double safeAspect = aspect > 0.05 ? aspect : FallbackPortraitAspect;
        double videoWidthDip = videoHeightDip * safeAspect;
        return (videoWidthDip + chromeWidthDip, videoHeightDip + chromeHeightDip);
    }

    public static double PreferredVideoHeight(
        double? savedVideoHeightDip,
        bool landscape,
        double aspect,
        double chromeWidthDip,
        double chromeHeightDip,
        double scale,
        NativeMethods.Win32Rect workAreaPx)
    {
        double safeScale = scale > 0.1 ? scale : 1.0;
        double safeAspect = aspect > 0.05 ? aspect : FallbackPortraitAspect;
        double maxFit = Math.Min(
            (double)workAreaPx.Height / safeScale - WorkAreaMarginDip - chromeHeightDip,
            ((double)workAreaPx.Width / safeScale - WorkAreaMarginDip - chromeWidthDip) / safeAspect);
        maxFit = Math.Max(maxFit, 120.0);

        double desired = savedVideoHeightDip ?? DefaultVideoHeight(landscape);
        double minH = MinimumVideoHeight(landscape);
        return Math.Max(Math.Min(desired, maxFit), Math.Min(minH, maxFit));
    }

    /// <summary>
    /// Ports PhoneScreenWindow.Constrain (WM_SIZING):
    /// - Left/Right edges are width-driven; Top/Bottom edges are height-driven;
    /// - Corners pick widthDriven vs heightDriven via |dW| >= |dH|;
    /// - Clamps to MinimumVideoHeight (580 portrait / 305 landscape) and WorkArea from anchored opposite edges;
    /// - Anchors Right for Left/TopLeft/BottomLeft and Bottom (rc.Top = rc.Bottom - totalH) for Top/TopLeft/TopRight.
    /// </summary>
    public static NativeMethods.Win32Rect Constrain(
        NativeMethods.Win32Rect proposed,
        int currentWidthPx,
        int currentHeightPx,
        int wmszEdge,
        double aspect,
        double chromeWidthDip,
        double chromeHeightDip,
        double scale,
        NativeMethods.Win32Rect workAreaPx,
        bool landscape)
    {
        double safeScale = scale > 0.1 ? scale : 1.0;
        double safeAspect = aspect > 0.05 ? aspect : FallbackPortraitAspect;

        bool widthDriven = wmszEdge switch
        {
            NativeMethods.WMSZ_LEFT or NativeMethods.WMSZ_RIGHT => true,
            NativeMethods.WMSZ_TOP or NativeMethods.WMSZ_BOTTOM => false,
            _ => Math.Abs(proposed.Width - currentWidthPx) >= Math.Abs(proposed.Height - currentHeightPx)
        };

        double videoH = widthDriven
            ? (((double)proposed.Width / safeScale - chromeWidthDip) / safeAspect)
            : ((double)proposed.Height / safeScale - chromeHeightDip);

        bool anchorsRight = wmszEdge is NativeMethods.WMSZ_LEFT
            or NativeMethods.WMSZ_TOPLEFT
            or NativeMethods.WMSZ_BOTTOMLEFT;
        bool anchorsBottom = wmszEdge is NativeMethods.WMSZ_TOP
            or NativeMethods.WMSZ_TOPLEFT
            or NativeMethods.WMSZ_TOPRIGHT;

        int availWidthPx = anchorsRight
            ? (proposed.Right - workAreaPx.Left)
            : (workAreaPx.Right - proposed.Left);
        int availHeightPx = anchorsBottom
            ? (proposed.Bottom - workAreaPx.Top)
            : (workAreaPx.Bottom - proposed.Top);

        double maxAvailH = Math.Min(
            (double)availHeightPx / safeScale - chromeHeightDip,
            ((double)availWidthPx / safeScale - chromeWidthDip) / safeAspect);

        double minVideoH = MinimumVideoHeight(landscape);
        videoH = Math.Clamp(videoH, Math.Min(minVideoH, maxAvailH), Math.Max(maxAvailH, 1.0));

        var (contentWidthDip, contentHeightDip) = ContentSize(videoH, safeAspect, chromeWidthDip, chromeHeightDip);
        int totalW = (int)Math.Round(contentWidthDip * safeScale);
        int totalH = (int)Math.Round(contentHeightDip * safeScale);

        NativeMethods.Win32Rect result = proposed;
        if (anchorsRight)
        {
            result.Left = proposed.Right - totalW;
        }
        else
        {
            result.Right = proposed.Left + totalW;
        }

        if (anchorsBottom)
        {
            result.Top = proposed.Bottom - totalH;
        }
        else
        {
            result.Bottom = proposed.Top + totalH;
        }

        return result;
    }
}

public enum MirrorDisplayTask
{
    Unknown = 0,
    App = 1,
    Home = 2,
    Empty = 3
}

public enum FusionLaunchEvent
{
    None = 0,
    Confirmed = 1,
    AutoRelaunch = 2
}

public readonly record struct FusionLaunchTarget(int DisplayId, string PackageName, int UserId);

/// <summary>
/// Automatically relaunches an app once if its VirtualDisplay task drops back to Home/Empty within 4 seconds.
/// </summary>
public sealed class FusionLaunchRecovery
{
    public static readonly TimeSpan ImmediateDeathWindow = TimeSpan.FromSeconds(4);

    private FusionLaunchTarget? _active;
    private bool _activeObservedHome;
    private FusionLaunchTarget? _lastCompleted;
    private DateTimeOffset? _lastCompletedAt;
    private (string PackageName, int UserId)? _autoRelaunchedSlot;

    public bool IsLaunchInFlight => _active.HasValue;

    public void ResetSession()
    {
        _active = null;
        _activeObservedHome = false;
        _lastCompleted = null;
        _lastCompletedAt = null;
        _autoRelaunchedSlot = null;
    }

    public void BeginLaunch(int displayId, string packageName, int userId = 0)
    {
        string trimmed = (packageName ?? "").Trim();
        if (displayId > 0 && trimmed.Length > 0)
        {
            _active = new FusionLaunchTarget(displayId, trimmed, userId);
            _activeObservedHome = false;
            _lastCompleted = null;
            _lastCompletedAt = null;
        }
    }

    public static MirrorDisplayTask ParseTaskState(string? raw) =>
        (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "app" => MirrorDisplayTask.App,
            "home" => MirrorDisplayTask.Home,
            "empty" => MirrorDisplayTask.Empty,
            _ => MirrorDisplayTask.Unknown
        };

    public FusionLaunchEvent OnDisplayTaskState(
        int displayId,
        MirrorDisplayTask state,
        string? packageName,
        DateTimeOffset now,
        int userId = -1)
    {
        if (_active.HasValue)
        {
            FusionLaunchTarget active = _active.Value;
            if (displayId != active.DisplayId)
            {
                return FusionLaunchEvent.None;
            }
            if (state == MirrorDisplayTask.App
                && string.Equals(packageName?.Trim(), active.PackageName, StringComparison.Ordinal)
                && (userId < 0 || userId == active.UserId))
            {
                _active = null;
                _activeObservedHome = false;
                _lastCompleted = active;
                _lastCompletedAt = now;
                return FusionLaunchEvent.Confirmed;
            }
            if (state is MirrorDisplayTask.Home or MirrorDisplayTask.Empty)
            {
                _activeObservedHome = true;
            }
            return FusionLaunchEvent.None;
        }

        if (_lastCompleted.HasValue && _lastCompletedAt.HasValue)
        {
            FusionLaunchTarget completed = _lastCompleted.Value;
            DateTimeOffset completedAt = _lastCompletedAt.Value;
            if (displayId == completed.DisplayId)
            {
                if (state == MirrorDisplayTask.App
                    && (!string.Equals(packageName?.Trim(), completed.PackageName, StringComparison.Ordinal)
                        || (userId >= 0 && userId != completed.UserId)))
                {
                    _lastCompleted = null;
                    _lastCompletedAt = null;
                    return FusionLaunchEvent.None;
                }
                if (state is MirrorDisplayTask.Home or MirrorDisplayTask.Empty)
                {
                    _lastCompleted = null;
                    _lastCompletedAt = null;
                    if (now - completedAt <= ImmediateDeathWindow && TryConsumeAutoRelaunch(completed))
                    {
                        return FusionLaunchEvent.AutoRelaunch;
                    }
                }
            }
        }
        return FusionLaunchEvent.None;
    }

    public bool OnLaunchTimeout(int displayId, string packageName, int userId = 0)
    {
        if (!_active.HasValue) return false;
        FusionLaunchTarget active = _active.Value;
        var expected = new FusionLaunchTarget(displayId, (packageName ?? "").Trim(), userId);
        if (active != expected) return false;

        bool observedHome = _activeObservedHome;
        _active = null;
        _activeObservedHome = false;
        return observedHome && TryConsumeAutoRelaunch(active);
    }

    private bool TryConsumeAutoRelaunch(FusionLaunchTarget target)
    {
        var slot = (target.PackageName, target.UserId);
        if (_autoRelaunchedSlot == slot) return false;
        _autoRelaunchedSlot = slot;
        return true;
    }
}

/// <summary>
/// Thread-safe ownership registry ensuring each active Android displayId on a device is claimed by at most
/// one stream window at a time (preventing multi-slot Fusion windows of the same package/userId from stealing
/// each other's VirtualDisplay on concurrent open or live resize).
/// </summary>
public sealed class StreamDisplayClaimRegistry
{
    private readonly ConcurrentDictionary<(string Serial, int DisplayId), object> _claims = new();

    public bool TryClaim(string serial, int displayId, object owner)
    {
        if (string.IsNullOrEmpty(serial) || displayId < 0 || owner == null) return false;
        var key = (serial, displayId);
        while (true)
        {
            if (_claims.TryGetValue(key, out var existing))
            {
                return ReferenceEquals(existing, owner);
            }
            if (_claims.TryAdd(key, owner))
            {
                return true;
            }
        }
    }

    public bool IsClaimedByOther(string serial, int displayId, object owner) =>
        !string.IsNullOrEmpty(serial)
        && displayId >= 0
        && _claims.TryGetValue((serial, displayId), out var existing)
        && !ReferenceEquals(existing, owner);

    public object? GetOwner(string serial, int displayId) =>
        !string.IsNullOrEmpty(serial) && displayId >= 0 && _claims.TryGetValue((serial, displayId), out var owner)
            ? owner
            : null;

    public void Release(string serial, int displayId, object owner)
    {
        if (string.IsNullOrEmpty(serial) || displayId < 0 || owner == null) return;
        _claims.TryRemove(new KeyValuePair<(string, int), object>((serial, displayId), owner));
    }

    public void ReleaseAllVirtualForDevice(string serial)
    {
        if (string.IsNullOrEmpty(serial)) return;
        foreach (var kv in _claims.ToArray())
        {
            if (kv.Key.DisplayId > 0 && string.Equals(kv.Key.Serial, serial, StringComparison.Ordinal))
            {
                _claims.TryRemove(kv);
            }
        }
    }
}

public enum DisplayOpenedMatchKind
{
    None = 0,
    ClaimedNewVirtualDisplay = 1,
    UpdatedBoundDisplay = 2
}

public readonly record struct DisplayOpenedMatch(
    DisplayOpenedMatchKind Kind,
    int DisplayId,
    int Width,
    int Height,
    int Dpi);

/// <summary>
/// Pure, deterministic matcher for `display_opened` and `display_open_failed` control events across
/// Personal, Work Profile, multi-instance Fusion slots, and Main Display windows.
/// </summary>
public static class StreamWindowEventMatcher
{
    public static DisplayOpenedMatch EvaluateDisplayOpened(
        string windowSerial,
        bool isMeldVirtualApp,
        int currentDisplayId,
        string? targetPackageName,
        int targetUserId,
        object windowOwner,
        string eventSerial,
        JsonNode node,
        StreamDisplayClaimRegistry registry)
    {
        if (!string.Equals(windowSerial, eventSerial, StringComparison.Ordinal) || node == null || registry == null)
        {
            return default;
        }

        int id = node["display_id"]?.GetValue<int>() ?? -1;
        int w = node["width"]?.GetValue<int>() ?? 0;
        int h = node["height"]?.GetValue<int>() ?? 0;
        int dpi = node["dpi"]?.GetValue<int>() ?? 0;
        string openedPkg = (node["package_name"]?.GetValue<string>() ?? "").Trim();
        int openedUserId = Math.Max(0, node["user_id"]?.GetValue<int>() ?? 0);
        bool? isVirtualOpt = node["is_virtual"] != null ? node["is_virtual"]!.GetValue<bool>() : null;

        if (isMeldVirtualApp)
        {
            string expectedPkg = (targetPackageName ?? "").Trim();
            int expectedUid = Math.Max(0, targetUserId);

            if (currentDisplayId < 0)
            {
                if (id <= 0
                    || isVirtualOpt == false
                    || string.IsNullOrEmpty(expectedPkg)
                    || !string.Equals(openedPkg, expectedPkg, StringComparison.Ordinal)
                    || openedUserId != expectedUid)
                {
                    return default;
                }

                if (!registry.TryClaim(windowSerial, id, windowOwner))
                {
                    return default;
                }

                return new DisplayOpenedMatch(DisplayOpenedMatchKind.ClaimedNewVirtualDisplay, id, w, h, dpi);
            }

            if (id > 0 && id == currentDisplayId)
            {
                return new DisplayOpenedMatch(DisplayOpenedMatchKind.UpdatedBoundDisplay, id, w, h, dpi);
            }

            return default;
        }

        if (id == 0 && isVirtualOpt != true && (currentDisplayId == 0 || currentDisplayId < 0))
        {
            registry.TryClaim(windowSerial, 0, windowOwner);
            return new DisplayOpenedMatch(DisplayOpenedMatchKind.UpdatedBoundDisplay, 0, w, h, dpi);
        }

        return default;
    }

    public static (bool Matched, string ErrorMessage) EvaluateDisplayOpenFailed(
        string windowSerial,
        bool isMeldVirtualApp,
        int currentDisplayId,
        bool hasReceivedFirstFrame,
        string? targetPackageName,
        int targetUserId,
        string eventSerial,
        JsonNode node)
    {
        if (!string.Equals(windowSerial, eventSerial, StringComparison.Ordinal) || node == null)
        {
            return (false, "");
        }

        string failedPkg = (node["package_name"]?.GetValue<string>() ?? "").Trim();
        int failedUserId = Math.Max(0, node["user_id"]?.GetValue<int>() ?? 0);
        bool? isVirtualOpt = node["is_virtual"] != null ? node["is_virtual"]!.GetValue<bool>() : null;
        string errText = (node["error"]?.GetValue<string>() ?? "").Trim();

        if (isMeldVirtualApp)
        {
            // Never tear down an already-bound & actively streaming Fusion slot when a second slot fails to open.
            if (currentDisplayId > 0 && hasReceivedFirstFrame)
            {
                return (false, "");
            }

            string expectedPkg = (targetPackageName ?? "").Trim();
            int expectedUid = Math.Max(0, targetUserId);
            if (isVirtualOpt == false
                || string.IsNullOrEmpty(expectedPkg)
                || !string.Equals(failedPkg, expectedPkg, StringComparison.Ordinal)
                || failedUserId != expectedUid)
            {
                return (false, "");
            }

            return (true, errText);
        }

        if (isVirtualOpt == false || (isVirtualOpt == null && string.IsNullOrEmpty(failedPkg)))
        {
            return (true, errText);
        }

        return (false, "");
    }
}
