using System.ComponentModel;
using System.Windows;
using QTranslateAI.Models;
using QTranslateAI.Native;
using QTranslateAI.ViewModels;
using WpfApplication = System.Windows.Application;

namespace QTranslateAI;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly TrayService _trayService;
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

        _hotkeyService.Attach(this);
        _hotkeyService.ToggleTrayRequested += (_, _) => _trayService.ToggleWindowVisibility();
        _hotkeyService.CaptureOcrRequested += async (_, _) => await RunScreenCaptureFlowAsync();

        _viewModel.Ocr.RequestScreenCapture += async (_, _) => await RunScreenCaptureFlowAsync();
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
}