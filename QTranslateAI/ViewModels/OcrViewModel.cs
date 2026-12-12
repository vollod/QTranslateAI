using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QTranslateAI.Models;
using QTranslateAI.Services;
using WpfApplication = System.Windows.Application;
using WpfClipboard = System.Windows.Clipboard;

namespace QTranslateAI.ViewModels;

public partial class OcrViewModel : ObservableObject
{
    private readonly OcrTranslationService _ocrService;
    private readonly SpeechSynthesisService _speechService;
    private readonly SettingsService _settingsService;
    private readonly LocalizationService _loc;
    private CancellationTokenSource? _ocrCts;

    public event EventHandler? RequestScreenCapture;

    [ObservableProperty]
    private byte[]? _capturedImageBytes;

    [ObservableProperty]
    private LanguageOption _selectedSourceLanguage;

    [ObservableProperty]
    private LanguageOption _selectedTargetLanguage;

    [ObservableProperty]
    private OcrRecognitionMode _recognitionMode;

    [ObservableProperty]
    private string _recognizedOriginal = string.Empty;

    [ObservableProperty]
    private string _translatedText = string.Empty;

    [ObservableProperty]
    private bool _isProcessing;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public IReadOnlyList<LanguageOption> Languages => LanguageCatalog.OcrLanguages;
    public OcrRecognitionMode[] RecognitionModes { get; } = Enum.GetValues<OcrRecognitionMode>();

    public OcrViewModel(
        OcrTranslationService ocrService,
        SpeechSynthesisService speechService,
        SettingsService settingsService,
        LocalizationService loc)
    {
        _ocrService = ocrService;
        _speechService = speechService;
        _settingsService = settingsService;
        _loc = loc;

        var s = _settingsService.Current;
        _selectedSourceLanguage = Languages.FirstOrDefault(l => l.DisplayName == s.OcrSourceLanguage) ?? Languages[1];
        _selectedTargetLanguage = Languages.FirstOrDefault(l => l.DisplayName == s.OcrTargetLanguage) ?? Languages[0];
        _recognitionMode = s.OcrMode;
        _statusMessage = _loc["Ocr_StatusHint"];

        _loc.LanguageChanged += (_, _) =>
        {
            WpfApplication.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (!IsProcessing && string.IsNullOrEmpty(RecognizedOriginal) && string.IsNullOrEmpty(TranslatedText))
                {
                    StatusMessage = _loc["Ocr_StatusHint"];
                }
            });
        };
    }

    partial void OnSelectedSourceLanguageChanged(LanguageOption value)
    {
        _settingsService.Current.OcrSourceLanguage = value.DisplayName;
        _settingsService.Save();
    }

    partial void OnSelectedTargetLanguageChanged(LanguageOption value)
    {
        _settingsService.Current.OcrTargetLanguage = value.DisplayName;
        _settingsService.Save();
    }

    partial void OnRecognitionModeChanged(OcrRecognitionMode value)
    {
        _settingsService.Current.OcrMode = value;
        _settingsService.Save();
    }

    [RelayCommand]
    private void StartScreenCapture()
    {
        RequestScreenCapture?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetCapturedImageAndProcessAsync(byte[] pngBytes)
    {
        CapturedImageBytes = pngBytes;
        await RecognizeAndTranslateAsync();
    }

    [RelayCommand]
    private async Task RecognizeAndTranslateAsync()
    {
        if (IsProcessing || CapturedImageBytes is null || CapturedImageBytes.Length == 0)
        {
            return;
        }

        _ocrCts?.Cancel();
        _ocrCts = new CancellationTokenSource();
        IsProcessing = true;
        StatusMessage = RecognitionMode == OcrRecognitionMode.VlmDirect
            ? _loc["Ocr_StatusVlm"]
            : _loc["Ocr_StatusHybrid"];

        try
        {
            var result = await _ocrService.ProcessImageAsync(
                CapturedImageBytes,
                SelectedSourceLanguage,
                SelectedTargetLanguage,
                RecognitionMode,
                _settingsService.Current,
                _ocrCts.Token);

            RecognizedOriginal = result.RecognizedOriginal;
            TranslatedText = result.TranslatedText;
            StatusMessage = $"{_loc["Status_Ready"]} ({DateTime.Now:HH:mm:ss})";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = _loc["Ocr_StatusCanceled"];
        }
        catch (Exception ex)
        {
            StatusMessage = $"{_loc["Ocr_StatusError"]}: {ex.Message}";
        }
        finally
        {
            IsProcessing = false;
        }
    }

    [RelayCommand]
    private void CopyOriginal()
    {
        if (!string.IsNullOrWhiteSpace(RecognizedOriginal))
        {
            WpfClipboard.SetText(RecognizedOriginal);
        }
    }

    [RelayCommand]
    private void CopyTranslation()
    {
        if (!string.IsNullOrWhiteSpace(TranslatedText))
        {
            WpfClipboard.SetText(TranslatedText);
        }
    }

    [RelayCommand]
    private async Task SpeakOriginalAsync()
    {
        if (!string.IsNullOrWhiteSpace(RecognizedOriginal))
        {
            await _speechService.SpeakAsync(RecognizedOriginal, _settingsService.Current);
        }
    }

    [RelayCommand]
    private async Task SpeakTranslationAsync()
    {
        if (!string.IsNullOrWhiteSpace(TranslatedText))
        {
            await _speechService.SpeakAsync(TranslatedText, _settingsService.Current);
        }
    }
}