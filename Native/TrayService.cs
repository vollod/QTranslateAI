using QTranslateAI.Services;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;
using WpfWindowState = System.Windows.WindowState;

namespace QTranslateAI.Native;

public sealed class TrayService : IDisposable
{
    private Forms.NotifyIcon? _notifyIcon;
    private Drawing.Icon? _customTrayIcon;
    private Forms.ToolStripMenuItem? _toggleItem;
    private Forms.ToolStripMenuItem? _ocrItem;
    private Forms.ToolStripMenuItem? _exitItem;

    public event EventHandler? CaptureOcrRequested;
    public event EventHandler? ExitRequested;

    public void Initialize()
    {
        if (_notifyIcon is not null)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        _toggleItem = new Forms.ToolStripMenuItem(loc["Tray_Toggle"], null, (_, _) => ToggleWindowVisibility());
        _ocrItem = new Forms.ToolStripMenuItem(loc["Tray_Ocr"], null, (_, _) => CaptureOcrRequested?.Invoke(this, EventArgs.Empty));
        _exitItem = new Forms.ToolStripMenuItem(loc["Tray_Exit"], null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_toggleItem);
        menu.Items.Add(_ocrItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_exitItem);

        _customTrayIcon = AppIconHelper.CreateTrayIcon();
        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _customTrayIcon,
            Text = "QTranslate AI",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.DoubleClick += (_, _) => ShowMainWindow();
        loc.LanguageChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        var loc = LocalizationService.Instance;
        if (_toggleItem is not null) _toggleItem.Text = loc["Tray_Toggle"];
        if (_ocrItem is not null) _ocrItem.Text = loc["Tray_Ocr"];
        if (_exitItem is not null) _exitItem.Text = loc["Tray_Exit"];
    }

    public void ToggleWindowVisibility()
    {
        var window = WpfApplication.Current?.MainWindow;
        if (window is null)
        {
            return;
        }

        if (window.IsVisible && window.WindowState != WpfWindowState.Minimized)
        {
            window.Hide();
        }
        else
        {
            ShowMainWindow();
        }
    }

    public void HideMainWindow()
    {
        WpfApplication.Current?.MainWindow?.Hide();
    }

    public void ShowMainWindow()
    {
        var window = WpfApplication.Current?.MainWindow;
        if (window is null)
        {
            return;
        }

        window.Show();
        if (window.WindowState == WpfWindowState.Minimized)
        {
            window.WindowState = WpfWindowState.Normal;
        }
        window.Activate();
    }

    public void Dispose()
    {
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        _customTrayIcon?.Dispose();
        _customTrayIcon = null;
    }
}