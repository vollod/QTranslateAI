using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using QTranslateAI.Models;
using QTranslateAI.Native;
using QTranslateAI.Services;
using QTranslateAI.ViewModels;
using WpfApplication = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;

namespace QTranslateAI;

public partial class App : WpfApplication
{
    private ServiceProvider? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        base.OnStartup(e);

        var collection = new ServiceCollection();

        // Конфигурация и нативные сервисы
        collection.AddSingleton<SettingsService>();
        collection.AddSingleton<LocalizationService>();
        collection.AddSingleton<GlobalHotkeyService>();
        collection.AddSingleton<TrayService>();
        collection.AddSingleton<CoreAudioDuckingService>();

        // ИИ-бэкенды (Шаг 1)
        collection.AddSingleton<LocalLLamaSharpService>();
        collection.AddSingleton<ExternalServerInferenceService>();
        collection.AddSingleton<IAiInferenceService, CompositeAiInferenceService>();

        // Документы, OCR и Аудио/Речь (Шаги 2–4)
        collection.AddSingleton<DocumentParserService>();
        collection.AddSingleton<OcrTranslationService>();
        collection.AddSingleton<SpeechSynthesisService>();
        collection.AddSingleton<AudioTranslationService>();

        // ViewModels
        collection.AddSingleton<ModelSettingsViewModel>();
        collection.AddSingleton<ChatViewModel>();
        collection.AddSingleton<OcrViewModel>();
        collection.AddSingleton<SpeechViewModel>();
        collection.AddSingleton<MainViewModel>();

        // Главное окно
        collection.AddSingleton<MainWindow>();

        _services = collection.BuildServiceProvider();
        _services.GetRequiredService<LocalizationService>();

        var mainWindow = _services.GetRequiredService<MainWindow>();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog("DispatcherUnhandledException", e.Exception);
        WpfMessageBox.Show(
            $"Непредвиденная ошибка интерфейса: {e.Exception.Message}\n\nПодробности записаны в qtranslate_crash.log.",
            "QTranslate AI",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            WriteCrashLog("AppDomain.UnhandledException", ex);
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private static void WriteCrashLog(string source, Exception ex)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "qtranslate_crash.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Игнорируем ошибку записи файла лога
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }
}