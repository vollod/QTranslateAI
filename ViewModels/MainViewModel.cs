using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QTranslateAI.Models;
using QTranslateAI.Services;
using WpfApplication = System.Windows.Application;

namespace QTranslateAI.ViewModels;

public partial class MainViewModel : ObservableObject
{
    [ObservableProperty]
    private AppTab _activeTab = AppTab.Chat;

    [ObservableProperty]
    private string _footerProviderLabel = "LLamaSharp";

    [ObservableProperty]
    private string _footerModelLabel = "Не загружена";

    [ObservableProperty]
    private string _footerMemoryLabel = "RAM: 0 МБ | VRAM: 0 МБ";

    [ObservableProperty]
    private UiLanguageOption _selectedUiLanguage;

    private readonly AudioTranslationService _audioService;
    private readonly LocalizationService _loc;
    private AiMemoryStatus _lastAiStatus;
    private bool _isSyncingLang;

    public ChatViewModel Chat { get; }
    public OcrViewModel Ocr { get; }
    public SpeechViewModel Speech { get; }
    public ModelSettingsViewModel ModelSettings { get; }
    public IReadOnlyList<UiLanguageOption> AvailableUiLanguages => _loc.AvailableLanguages;

    public MainViewModel(
        ChatViewModel chat,
        OcrViewModel ocr,
        SpeechViewModel speech,
        ModelSettingsViewModel modelSettings,
        IAiInferenceService aiService,
        AudioTranslationService audioService,
        SettingsService settingsService,
        LocalizationService loc)
    {
        Chat = chat;
        Ocr = ocr;
        Speech = speech;
        ModelSettings = modelSettings;
        _audioService = audioService;
        _loc = loc;
        _selectedUiLanguage = _loc.CurrentLanguage;
        _lastAiStatus = aiService.RefreshMemorySnapshot(settingsService.Current);

        _loc.LanguageChanged += (_, _) =>
        {
            WpfApplication.Current?.Dispatcher.Invoke(() =>
            {
                if (_selectedUiLanguage.Code != _loc.CurrentLanguageCode)
                {
                    _isSyncingLang = true;
                    try
                    {
                        SelectedUiLanguage = _loc.CurrentLanguage;
                    }
                    finally
                    {
                        _isSyncingLang = false;
                    }
                }
                ApplyStatus(_lastAiStatus);
            });
        };

        aiService.StatusChanged += (_, status) =>
        {
            _lastAiStatus = status;
            WpfApplication.Current?.Dispatcher.Invoke(() => ApplyStatus(_lastAiStatus));
        };

        _audioService.WhisperStateChanged += (_, _) =>
        {
            WpfApplication.Current?.Dispatcher.Invoke(() => ApplyStatus(_lastAiStatus));
        };

        ApplyStatus(_lastAiStatus);
    }

    partial void OnSelectedUiLanguageChanged(UiLanguageOption value)
    {
        if (!_isSyncingLang && value is not null)
        {
            _loc.SetLanguage(value.Code);
        }
    }

    private void ApplyStatus(AiMemoryStatus status)
    {
        FooterProviderLabel = status.ProviderLabel;
        var modelText = status.IsLoaded ? status.ActiveModelLabel : _loc["Status_NotLoaded"];
        FooterModelLabel = _audioService.IsWhisperLoaded
            ? $"{modelText} + Whisper ({_audioService.LoadedWhisperModelName})"
            : modelText;

        var ramMb = LocalLLamaSharpService.GetCurrentProcessRamMb();
        FooterMemoryLabel = $"RAM: {ramMb:0.0} MB | VRAM: {status.EstimatedModelVramMb:0.0} MB";
    }

    [RelayCommand]
    private void SelectTab(AppTab tab)
    {
        ActiveTab = tab;
    }
}