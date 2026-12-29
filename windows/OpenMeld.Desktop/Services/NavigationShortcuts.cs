using System.Globalization;
using System.Windows.Input;

namespace OpenMeld.Desktop.Services;

public enum NavigationAction
{
    Back = 0,
    Home = 1,
    Recents = 2
}

public enum ShortcutMouseButton
{
    Right = 1,
    Middle = 2,
    X1 = 3,
    X2 = 4
}

/// <summary>
/// Represents a user-customizable keyboard or mouse-button binding for Android Back / Home / Recents.
/// </summary>
public sealed record NavigationShortcut(Key Key, ModifierKeys Modifiers, ShortcutMouseButton? Mouse = null)
{
    public string Label
    {
        get
        {
            var parts = new List<string>(4);
            if ((Modifiers & ModifierKeys.Control) != 0) parts.Add("Ctrl");
            if ((Modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
            if ((Modifiers & ModifierKeys.Shift) != 0) parts.Add("Shift");

            string trigger = Mouse switch
            {
                ShortcutMouseButton.Right => "鼠标右键",
                ShortcutMouseButton.Middle => "鼠标中键",
                ShortcutMouseButton.X1 => "鼠标侧键 4",
                ShortcutMouseButton.X2 => "鼠标侧键 5",
                _ => FormatKeyName(Key)
            };
            parts.Add(trigger);
            return string.Join("+", parts);
        }
    }

    public string Encode() =>
        Mouse.HasValue
            ? $"mouse:{Mouse.Value}:{(int)Modifiers}"
            : $"key:{(int)Key}:{(int)Modifiers}";

    public static NavigationShortcut? Decode(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded)) return null;
        string[] parts = encoded.Split(':');
        if (parts.Length == 2 && parts[0] == "mouse" && Enum.TryParse<ShortcutMouseButton>(parts[1], out var mbOnly))
        {
            return new NavigationShortcut(Key.None, ModifierKeys.None, mbOnly);
        }
        if (parts.Length == 3)
        {
            if (parts[0] == "mouse"
                && Enum.TryParse<ShortcutMouseButton>(parts[1], out var mb)
                && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mMods))
            {
                return new NavigationShortcut(Key.None, (ModifierKeys)mMods, mb);
            }
            if (parts[0] == "key"
                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int keyVal)
                && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int kMods))
            {
                return new NavigationShortcut((Key)keyVal, (ModifierKeys)kMods, null);
            }
        }
        return null;
    }

    private static string FormatKeyName(Key key) =>
        key switch
        {
            Key.Escape => "Esc",
            Key.Back => "Backspace",
            Key.Return => "Enter",
            Key.Delete => "Del",
            Key.Space => "Space",
            Key.Left => "Left",
            Key.Right => "Right",
            Key.Up => "Up",
            Key.Down => "Down",
            >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            _ => key.ToString()
        };
}

public static class NavigationShortcuts
{
    public static event Action? Changed;

    public static int KeyCode(NavigationAction action) =>
        action switch
        {
            NavigationAction.Back => 4,
            NavigationAction.Home => 3,
            _ => 187
        };

    public static string ActionDisplayName(NavigationAction action) =>
        action switch
        {
            NavigationAction.Back => "返回 (Back)",
            NavigationAction.Home => "主桌面 (Home)",
            _ => "多任务切换 (Recents)"
        };

    public static NavigationShortcut Default(NavigationAction action) =>
        action switch
        {
            NavigationAction.Back => new NavigationShortcut(Key.Escape, ModifierKeys.None),
            NavigationAction.Home => new NavigationShortcut(Key.H, ModifierKeys.Control | ModifierKeys.Shift),
            _ => new NavigationShortcut(Key.R, ModifierKeys.Control | ModifierKeys.Shift)
        };

    public static NavigationShortcut Get(NavigationAction action, MeldPreferences? prefs = null)
    {
        var store = prefs ?? MeldPreferences.Instance;
        return NavigationShortcut.Decode(store.GetNavigationShortcutRaw(action)) ?? Default(action);
    }

    public static void Set(NavigationAction action, NavigationShortcut? shortcut, MeldPreferences? prefs = null)
    {
        var store = prefs ?? MeldPreferences.Instance;
        if (shortcut != null)
        {
            foreach (NavigationAction other in Enum.GetValues<NavigationAction>())
            {
                if (other == action) continue;
                if (NavigationShortcut.Decode(store.GetNavigationShortcutRaw(other)) == shortcut)
                {
                    store.SetNavigationShortcutRaw(other, null);
                }
            }
        }
        string? encoded = (shortcut == null || shortcut == Default(action)) ? null : shortcut.Encode();
        store.SetNavigationShortcutRaw(action, encoded);

        // Keep native surface right-click mode synchronized if Right-click without modifiers is bound to Back
        var back = Get(NavigationAction.Back, store);
        if (back.Mouse == ShortcutMouseButton.Right && back.Modifiers == ModifierKeys.None)
        {
            store.RightClickMode = 1;
        }
        else if (store.RightClickMode == 1 && shortcut?.Mouse != ShortcutMouseButton.Right)
        {
            // Preserve user's explicit RightClickMode unless they unbound Right-click here
        }

        Changed?.Invoke();
    }

    public static NavigationAction? Match(Key key, ModifierKeys modifiers, MeldPreferences? prefs = null)
    {
        if (key == Key.None) return null;
        foreach (NavigationAction action in Enum.GetValues<NavigationAction>())
        {
            var bound = Get(action, prefs);
            if (!bound.Mouse.HasValue && bound.Key == key && bound.Modifiers == modifiers)
            {
                return action;
            }
        }
        return null;
    }

    public static NavigationAction? Match(ShortcutMouseButton button, ModifierKeys modifiers, MeldPreferences? prefs = null)
    {
        foreach (NavigationAction action in Enum.GetValues<NavigationAction>())
        {
            var bound = Get(action, prefs);
            if (bound.Mouse == button && bound.Modifiers == modifiers)
            {
                return action;
            }
        }
        return null;
    }
}

/// <summary>
/// Persisted per-app Game Controls Keymapper profile (WASD virtual D-Pad + custom touch tap markers).
/// Coordinates are normalized [0.0 .. 1.0] relative to the video frame so bindings survive window resizing.
/// </summary>
public sealed class GameTapKeyBinding
{
    public Key Key { get; set; } = Key.Space;
    public string Label { get; set; } = "Space";
    public double NormX { get; set; } = 0.82;
    public double NormY { get; set; } = 0.72;
}

public sealed class GameControlsProfile
{
    public bool Enabled { get; set; }
    public bool WasdStickEnabled { get; set; } = true;
    public double StickCenterX { get; set; } = 0.18;
    public double StickCenterY { get; set; } = 0.72;
    public double StickRadiusNorm { get; set; } = 0.10;
    public List<GameTapKeyBinding> TapKeys { get; set; } = new()
    {
        new GameTapKeyBinding { Key = Key.J, Label = "J", NormX = 0.80, NormY = 0.74 },
        new GameTapKeyBinding { Key = Key.K, Label = "K", NormX = 0.88, NormY = 0.62 },
        new GameTapKeyBinding { Key = Key.Space, Label = "Space", NormX = 0.72, NormY = 0.82 }
    };
}
