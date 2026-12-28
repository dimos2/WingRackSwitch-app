using System.Runtime.InteropServices;
using System.Windows.Interop;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Core;

/// <summary>What a computer hotkey does; its name is the key in AppConfig.Hotkeys.</summary>
public enum HotkeyAction
{
    PrevSnapshot,
    NextSnapshot,
    StoreSnapshot,
    SaveSession,
}

/// <summary>A system-wide key combination: a virtual key and RegisterHotKey modifiers, with its text for people.</summary>
public sealed class Hotkey
{
    public const int ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModWin = 0x8;
    const int VkF1 = 0x70, VkF24 = 0x87;

    public int Key { get; set; }
    public int Modifiers { get; set; }
    public string Text { get; set; } = "";

    public bool SameKeys(Hotkey other) => Key == other.Key && Modifiers == other.Modifiers;

    public static string Title(HotkeyAction action) => action switch
    {
        HotkeyAction.PrevSnapshot => L("Предыдущий снапшот", "Previous snapshot"),
        HotkeyAction.NextSnapshot => L("Следующий снапшот", "Next snapshot"),
        HotkeyAction.StoreSnapshot => L("Сохранить снапшот", "Store snapshot"),
        HotkeyAction.SaveSession => L("Сохранить сессию", "Save session"),
        _ => "",
    };

    /// <summary>
    /// The combination pressed, or null when it may not be a hotkey: a key that types (a letter, a
    /// digit, Space) needs Ctrl, Alt or Win, so it keeps typing in every other program; F1–F24 may go alone.
    /// </summary>
    public static Hotkey? Make(int vk, string keyName, bool control, bool alt, bool shift, bool win)
    {
        bool function = vk is >= VkF1 and <= VkF24;
        if (!function && !control && !alt && !win) return null;
        if (keyName.Length == 0) return null;
        int m = 0;
        string text = "";
        if (control) { m |= ModControl; text += "Ctrl+"; }
        if (alt) { m |= ModAlt; text += "Alt+"; }
        if (shift) { m |= ModShift; text += "Shift+"; }
        if (win) { m |= ModWin; text += "Win+"; }
        return new Hotkey { Key = vk, Modifiers = m, Text = text + keyName };
    }
}

/// <summary>
/// Registers hotkeys with Windows (RegisterHotKey) on a hidden message-only window, so they keep
/// working while the main window is closed to the tray. Presses arrive on the UI thread.
/// </summary>
public sealed class HotkeyCenter : IDisposable
{
    const int WmHotkey = 0x0312;
    const int ModNoRepeat = 0x4000;

    readonly HwndSource _window;
    readonly List<int> _ids = new();

    public event Action<int>? Pressed;

    public HotkeyCenter()
    {
        // HWND_MESSAGE: a window that only receives messages.
        _window = new HwndSource(new HwndSourceParameters("WingRackSwitch hotkeys") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
        _window.AddHook(Hook);
    }

    /// <summary>Replaces the registered hotkeys; returns the ids Windows refused (taken by another program).</summary>
    public List<int> Register(IEnumerable<(int Id, Hotkey Key)> keys)
    {
        UnregisterAll();
        var refused = new List<int>();
        foreach (var (id, key) in keys)
        {
            if (RegisterHotKey(_window.Handle, id, (uint)(key.Modifiers | ModNoRepeat), (uint)key.Key)) _ids.Add(id);
            else refused.Add(id);
        }
        return refused;
    }

    public void UnregisterAll()
    {
        foreach (int id in _ids) UnregisterHotKey(_window.Handle, id);
        _ids.Clear();
    }

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey) return IntPtr.Zero;
        Pressed?.Invoke(wParam.ToInt32());
        handled = true;
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        _window.RemoveHook(Hook);
        _window.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
