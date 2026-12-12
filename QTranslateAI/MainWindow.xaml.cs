using System.ComponentModel;
using System.Windows;
using QTranslateAI.Models;
using QTranslateAI.Native;
using QTranslateAI.Services;
using QTranslateAI.ViewModels;
using WpfApplication = System.Windows.Application;

namespace QTranslateAI;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly TrayService _trayService;
    private GameTranslationOverlay? _gameOverlay;
    private bool _isExplicitExit;

    public MainWindow(
        MainViewModel viewModel,
        GlobalHotkeyService hotkeyService,
        TrayService trayService)
    {
        InitializeComponent();
        Icon = AppIconHelper.CreateWpfWindowIcon();
        _viewModel = viewModel;
        _hotkeyService = hotkeyService;
        _trayService = trayService;
        DataContext = _viewModel;

        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _trayService.Initialize();
        _trayService.CaptureOcrRequested += async (_, _) => await RunScreenCaptureFlowAsync();
        _trayService.ExitRequested += (_, _) =>
        {
            _isExplicitExit = true;
            WpfApplication.Current.Shutdown();
        };

        _hotkeyService.Attach(this, _viewModel.Speech.GameOcrHotkey);
        _hotkeyService.ToggleTrayRequested += (_, _) => _trayService.ToggleWindowVisibility();
        _hotkeyService.CaptureOcrRequested += async (_, _) => await RunScreenCaptureFlowAsync();
        _hotkeyService.GameOcrRequested += async (_, _) =>
            await _viewModel.Speech.TriggerGameOcrCommand.ExecuteAsync(null);

        _viewModel.Ocr.RequestScreenCapture += async (_, _) => await RunScreenCaptureFlowAsync();
        _viewModel.Speech.RequestMarkGameOcrRegions += async (_, count) => await RunMarkGameOcrRegionsFlowAsync(count);
        _viewModel.Speech.GameOcrOverlayUpdated += OnGameOcrOverlayUpdated;
        _viewModel.Speech.RequestResetGameOcrOverlayPosition += (_, atBottom) =>
            Dispatcher.BeginInvoke(() => _gameOverlay?.ClearCustomPositionAndRecenter(atBottom));
    }

    private GameTranslationOverlay EnsureGameOverlay()
    {
        if (_gameOverlay is not null)
        {
            return _gameOverlay;
        }

        _gameOverlay = new GameTranslationOverlay();
        _gameOverlay.PositionChanged += (_, pos) =>
            _viewModel.Speech.SaveGameOcrOverlayPosition(pos.Left, pos.Top);
        _gameOverlay.PositionResetRequested += (_, _) =>
            _viewModel.Speech.ResetGameOcrOverlayPositionCommand.Execute(null);
        return _gameOverlay;
    }

    private void OnGameOcrOverlayUpdated(object? sender, GameOcrOverlayUpdate update)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var overlay = EnsureGameOverlay();
            if (update.IsScanning)
            {
                overlay.ShowScanning(
                    update.TranslatedText,
                    update.OverlayWidth,
                    update.FontSize,
                    update.AtBottom,
                    update.CustomLeft,
                    update.CustomTop);
            }
            else
            {
                overlay.ShowTranslation(
                    update.OriginalText,
                    update.TranslatedText,
                    update.HeaderInfo,
                    update.OverlayWidth,
                    update.FontSize,
                    update.DurationSeconds,
                    update.ShowOriginal,
                    update.AtBottom,
                    update.CustomLeft,
                    update.CustomTop,
                    update.IsNotice);
            }
        });
    }

    private async Task RunMarkGameOcrRegionsFlowAsync(int count)
    {
        var total = Math.Clamp(count, 1, 3);
        var wasVisible = IsVisible && WindowState != WindowState.Minimized;
        if (wasVisible)
        {
            Hide();
            await Task.Delay(180);
        }

        var marked = new List<(int Index, ScreenRegion Region)>();
        var canceled = false;

        try
        {
            for (int i = 1; i <= total; i++)
            {
                var hint = string.Format(LocalizationService.Instance["Capture_HintRegion"], i, total);
                var overlay = new ScreenCaptureOverlay(hint);
                if (overlay.ShowDialog() != true || overlay.SelectedRegionPx is null)
                {
                    canceled = true;
                    break;
                }

                marked.Add((i, overlay.SelectedRegionPx));
                if (i < total)
                {
                    await Task.Delay(90);
                }
            }
        }
        finally
        {
            _trayService.ShowMainWindow();
        }

        _viewModel.Speech.ApplyMarkedGameOcrRegions(marked, canceled);
    }

    private async Task RunScreenCaptureFlowAsync()
    {
        var wasVisible = IsVisible && WindowState != WindowState.Minimized;
        if (wasVisible)
        {
            Hide();
            await Task.Delay(180);
        }

        byte[]? captured = null;
        var overlay = new ScreenCaptureOverlay();
        if (overlay.ShowDialog() == true)
        {
            captured = overlay.CapturedPngBytes;
        }

        _trayService.ShowMainWindow();
        if (captured is { Length: > 0 })
        {
            _viewModel.ActiveTab = AppTab.Ocr;
            await _viewModel.Ocr.SetCapturedImageAndProcessAsync(captured);
        }
    }

    private void OnHideToTrayClick(object sender, RoutedEventArgs e)
        => _trayService.HideMainWindow();

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        _isExplicitExit = true;
        Close();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_isExplicitExit)
        {
            e.Cancel = true;
            _trayService.HideMainWindow();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _gameOverlay?.Close();
        _gameOverlay = null;
    }
}