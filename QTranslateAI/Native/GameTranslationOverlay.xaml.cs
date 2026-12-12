using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using QTranslateAI.Services;

namespace QTranslateAI.Native;

public partial class GameTranslationOverlay : Window
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private readonly DispatcherTimer _autoHideTimer;
    private int _preferredWidth = 780;
    private int _currentDurationSec = 11;
    private bool _atBottom;
    private bool _isPointerOver;
    private double? _customLeft;
    private double? _customTop;

    public event EventHandler<(double Left, double Top)>? PositionChanged;
    public event EventHandler? PositionResetRequested;

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static partial IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static partial IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static partial int GetWindowLong32(IntPtr hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static partial int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    public GameTranslationOverlay()
    {
        InitializeComponent();
        RefreshLocalizedTooltips();
        LocalizationService.Instance.LanguageChanged += (_, _) =>
            Dispatcher.BeginInvoke(RefreshLocalizedTooltips);

        _autoHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(11)
        };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            Hide();
        };

        SizeChanged += (_, _) =>
        {
            if (IsVisible && ((_atBottom && !_customLeft.HasValue) || _customLeft.HasValue))
            {
                Reposition();
            }
        };
    }

    private void RefreshLocalizedTooltips()
    {
        var tip = LocalizationService.Instance["Overlay_ResetPosTip"];
        ResetPosButton.ToolTip = tip;
        RootBorder.ToolTip = tip;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        if (IntPtr.Size == 8)
        {
            var exStyle = GetWindowLongPtr64(hwnd, GwlExStyle).ToInt64();
            SetWindowLongPtr64(hwnd, GwlExStyle, new IntPtr(exStyle | WsExNoActivate | WsExToolWindow));
        }
        else
        {
            var exStyle = GetWindowLong32(hwnd, GwlExStyle);
            SetWindowLong32(hwnd, GwlExStyle, exStyle | WsExNoActivate | WsExToolWindow);
        }
    }

    public void ShowScanning(
        string statusText,
        int overlayWidth = 780,
        int fontSize = 16,
        bool atBottom = false,
        double? customLeft = null,
        double? customTop = null)
    {
        _autoHideTimer.Stop();
        _customLeft = customLeft;
        _customTop = customTop;
        ApplyVisualOptions(overlayWidth, fontSize, atBottom);

        HeaderLabel.Text = "QTranslate AI · Game OCR";
        OrigPrefixRun.Text = string.Empty;
        OrigBodyRun.Text = string.Empty;
        OriginalTextBlock.Visibility = Visibility.Collapsed;

        TransPrefixRun.Text = string.Empty;
        TransBodyRun.Text = statusText;
        Reposition();
        if (!IsVisible)
        {
            Show();
        }

        _currentDurationSec = 25;
        RestartAutoHideTimer();
    }

    public void ShowTranslation(
        string originalText,
        string translatedText,
        string headerInfo,
        int overlayWidth = 780,
        int fontSize = 16,
        int durationSec = 11,
        bool showOriginal = true,
        bool atBottom = false,
        double? customLeft = null,
        double? customTop = null,
        bool isNotice = false)
    {
        _autoHideTimer.Stop();
        _customLeft = customLeft;
        _customTop = customTop;
        ApplyVisualOptions(overlayWidth, fontSize, atBottom);

        HeaderLabel.Text = string.IsNullOrWhiteSpace(headerInfo)
            ? "QTranslate AI · Game OCR"
            : $"QTranslate AI · {headerInfo}";

        if (!isNotice && showOriginal && !string.IsNullOrWhiteSpace(originalText))
        {
            OrigPrefixRun.Text = LocalizationService.Instance["Overlay_OrigPrefix"];
            OrigBodyRun.Text = originalText.Trim();
            OriginalTextBlock.Visibility = Visibility.Visible;
        }
        else
        {
            OrigPrefixRun.Text = string.Empty;
            OrigBodyRun.Text = string.Empty;
            OriginalTextBlock.Visibility = Visibility.Collapsed;
        }

        if (isNotice)
        {
            TransPrefixRun.Text = string.Empty;
            TransBodyRun.Text = translatedText.Trim();
        }
        else
        {
            TransPrefixRun.Text = LocalizationService.Instance["Overlay_TransPrefix"];
            TransBodyRun.Text = string.IsNullOrWhiteSpace(translatedText)
                ? originalText.Trim()
                : translatedText.Trim();
        }

        Reposition();
        if (!IsVisible)
        {
            Show();
        }

        _currentDurationSec = Math.Clamp(durationSec, 2, 60);
        RestartAutoHideTimer();
    }

    public void ClearCustomPositionAndRecenter(bool atBottom)
    {
        _customLeft = null;
        _customTop = null;
        _atBottom = atBottom;
        if (IsVisible)
        {
            Reposition();
        }
    }

    private void ApplyVisualOptions(int overlayWidth, int fontSize, bool atBottom)
    {
        _preferredWidth = Math.Clamp(overlayWidth, 420, 1600);
        _atBottom = atBottom;

        var clampedFont = Math.Clamp(fontSize, 11, 32);
        TranslatedTextBlock.FontSize = clampedFont;
        TranslatedTextBlock.LineHeight = Math.Round(clampedFont * 1.38);
        OriginalTextBlock.FontSize = Math.Max(10, clampedFont - 3.5);
    }

    private void Reposition()
    {
        if (_customLeft.HasValue && _customTop.HasValue &&
            !double.IsNaN(_customLeft.Value) && !double.IsNaN(_customTop.Value))
        {
            var vLeft = SystemParameters.VirtualScreenLeft;
            var vTop = SystemParameters.VirtualScreenTop;
            var vRight = vLeft + SystemParameters.VirtualScreenWidth;
            var vBottom = vTop + SystemParameters.VirtualScreenHeight;

            MaxWidth = Math.Max(360, SystemParameters.VirtualScreenWidth - 32);
            Width = Math.Clamp(_preferredWidth, 360, MaxWidth);

            var h = ActualHeight > 1 ? ActualHeight : 140;
            Left = Math.Clamp(_customLeft.Value, vLeft - Width + 100, Math.Max(vLeft, vRight - 100));
            Top = Math.Clamp(_customTop.Value, vTop, Math.Max(vTop, vBottom - Math.Min(h, 80)));
            return;
        }

        var workArea = SystemParameters.WorkArea;
        MaxWidth = Math.Max(360, workArea.Width - 32);
        Width = Math.Clamp(_preferredWidth, 360, MaxWidth);
        Left = workArea.Left + Math.Max(0, (workArea.Width - Width) / 2.0);
        if (_atBottom)
        {
            var h = ActualHeight > 1 ? ActualHeight : 140;
            Top = Math.Max(workArea.Top + 12, workArea.Bottom - h - 20);
        }
        else
        {
            Top = workArea.Top + 18;
        }
    }

    private void RestartAutoHideTimer()
    {
        _autoHideTimer.Stop();
        if (_isPointerOver)
        {
            return;
        }

        _autoHideTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(_currentDurationSec, 2, 60));
        _autoHideTimer.Start();
    }

    private void OnOverlayMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isPointerOver = true;
        _autoHideTimer.Stop();
    }

    private void OnOverlayMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isPointerOver = false;
        if (IsVisible)
        {
            RestartAutoHideTimer();
        }
    }

    private void OnOverlayMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        _autoHideTimer.Stop();
        try
        {
            DragMove();

            var vLeft = SystemParameters.VirtualScreenLeft;
            var vTop = SystemParameters.VirtualScreenTop;
            var vRight = vLeft + SystemParameters.VirtualScreenWidth;
            var vBottom = vTop + SystemParameters.VirtualScreenHeight;
            var w = ActualWidth > 1 ? ActualWidth : Width;
            var h = ActualHeight > 1 ? ActualHeight : 140;

            Left = Math.Clamp(Left, vLeft - w + 100, Math.Max(vLeft, vRight - 100));
            Top = Math.Clamp(Top, vTop, Math.Max(vTop, vBottom - Math.Min(h, 80)));

            _customLeft = Left;
            _customTop = Top;
            PositionChanged?.Invoke(this, (Left, Top));
        }
        catch
        {
            // Игнорируем отмену перетаскивания при мгновенном отпускании кнопки
        }
        finally
        {
            RestartAutoHideTimer();
        }
    }

    private void OnResetPositionClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _customLeft = null;
        _customTop = null;
        Reposition();
        PositionResetRequested?.Invoke(this, EventArgs.Empty);
        RestartAutoHideTimer();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _autoHideTimer.Stop();
        Hide();
    }
}