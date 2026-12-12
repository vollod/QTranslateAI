using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace QTranslateAI.Native;

public sealed partial class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    private const uint VkQ = 0x51;
    private const uint VkS = 0x53;

    private const int HotkeyToggleTrayId = 9001;
    private const int HotkeyCaptureOcrId = 9002;
    private const int HotkeyGameOcrId = 9003;

    private HwndSource? _hwndSource;
    private IntPtr _windowHandle;
    private string _pendingGamePreset = "F8";

    public static IReadOnlyList<string> GameHotkeyPresets { get; } =
    [
        "F8",
        "F9",
        "F10",
        "F11",
        "Alt+1",
        "Alt+Z",
        "Alt+X",
        "Ctrl+Shift+G",
        "Off"
    ];

    public bool IsGameHotkeyRegistered { get; private set; }

    public event EventHandler? ToggleTrayRequested;
    public event EventHandler? CaptureOcrRequested;
    public event EventHandler? GameOcrRequested;

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(IntPtr hWnd, int id);

    public void Attach(Window window, string? gameOcrHotkey = null)
    {
        var helper = new WindowInteropHelper(window);
        _windowHandle = helper.Handle != IntPtr.Zero ? helper.Handle : helper.EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(_windowHandle);
        _hwndSource?.AddHook(WndProc);

        RegisterHotKey(_windowHandle, HotkeyToggleTrayId, ModControl | ModNoRepeat, VkQ);
        RegisterHotKey(_windowHandle, HotkeyCaptureOcrId, ModControl | ModShift | ModNoRepeat, VkS);

        if (!string.IsNullOrWhiteSpace(gameOcrHotkey))
        {
            _pendingGamePreset = gameOcrHotkey;
        }
        RegisterGameOcrHotkey(_pendingGamePreset);
    }

    public bool RegisterGameOcrHotkey(string? preset)
    {
        _pendingGamePreset = string.IsNullOrWhiteSpace(preset) ? "F8" : preset.Trim();
        if (_windowHandle == IntPtr.Zero)
        {
            return true;
        }

        UnregisterHotKey(_windowHandle, HotkeyGameOcrId);
        IsGameHotkeyRegistered = false;

        if (string.Equals(_pendingGamePreset, "Off", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!TryParseHotkeyPreset(_pendingGamePreset, out var modifiers, out var vk))
        {
            return false;
        }

        IsGameHotkeyRegistered = RegisterHotKey(_windowHandle, HotkeyGameOcrId, modifiers | ModNoRepeat, vk);
        return IsGameHotkeyRegistered;
    }

    private static bool TryParseHotkeyPreset(string preset, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;

        switch (preset.Trim().ToUpperInvariant())
        {
            case "F8": vk = 0x77; return true;
            case "F9": vk = 0x78; return true;
            case "F10": vk = 0x79; return true;
            case "F11": vk = 0x7A; return true;
            case "ALT+1": modifiers = ModAlt; vk = 0x31; return true;
            case "ALT+Z": modifiers = ModAlt; vk = 0x5A; return true;
            case "ALT+X": modifiers = ModAlt; vk = 0x58; return true;
            case "CTRL+SHIFT+G": modifiers = ModControl | ModShift; vk = 0x47; return true;
            default: return false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            var id = wParam.ToInt32();
            if (id == HotkeyToggleTrayId)
            {
                handled = true;
                ToggleTrayRequested?.Invoke(this, EventArgs.Empty);
            }
            else if (id == HotkeyCaptureOcrId)
            {
                handled = true;
                CaptureOcrRequested?.Invoke(this, EventArgs.Empty);
            }
            else if (id == HotkeyGameOcrId)
            {
                handled = true;
                GameOcrRequested?.Invoke(this, EventArgs.Empty);
            }
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_windowHandle != IntPtr.Zero)
        {
            UnregisterHotKey(_windowHandle, HotkeyToggleTrayId);
            UnregisterHotKey(_windowHandle, HotkeyCaptureOcrId);
            UnregisterHotKey(_windowHandle, HotkeyGameOcrId);
        }

        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        _windowHandle = IntPtr.Zero;
    }
}