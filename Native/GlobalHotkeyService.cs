using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace QTranslateAI.Native;

public sealed partial class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    private const uint VkQ = 0x51;
    private const uint VkS = 0x53;

    private const int HotkeyToggleTrayId = 9001;
    private const int HotkeyCaptureOcrId = 9002;

    private HwndSource? _hwndSource;
    private IntPtr _windowHandle;

    public event EventHandler? ToggleTrayRequested;
    public event EventHandler? CaptureOcrRequested;

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(IntPtr hWnd, int id);

    public void Attach(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _windowHandle = helper.Handle != IntPtr.Zero ? helper.Handle : helper.EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(_windowHandle);
        _hwndSource?.AddHook(WndProc);

        RegisterHotKey(_windowHandle, HotkeyToggleTrayId, ModControl | ModNoRepeat, VkQ);
        RegisterHotKey(_windowHandle, HotkeyCaptureOcrId, ModControl | ModShift | ModNoRepeat, VkS);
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
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_windowHandle != IntPtr.Zero)
        {
            UnregisterHotKey(_windowHandle, HotkeyToggleTrayId);
            UnregisterHotKey(_windowHandle, HotkeyCaptureOcrId);
        }

        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        _windowHandle = IntPtr.Zero;
    }
}