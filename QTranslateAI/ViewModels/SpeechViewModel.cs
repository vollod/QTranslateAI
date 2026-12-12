using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QTranslateAI.Models;
using QTranslateAI.Native;
using QTranslateAI.Services;
using Win32SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using WpfApplication = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;

namespace QTranslateAI.ViewModels;

public sealed record GameOcrOverlayUpdate(
    bool IsScanning,
    string OriginalText,
    string TranslatedText,
    string HeaderInfo,
    int OverlayWidth,
    int FontSize,
    int DurationSeconds,
    bool ShowOriginal,
    bool AtBottom,
    double? CustomLeft,
    double? CustomTop,
    bool IsNotice = false);

public partial class SpeechViewModel : ObservableObject
{
    private readonly AudioTranslationService _audioService;
    private readonly IAiInferenceService _aiService;
    private readonly OcrTranslationService _ocrService;
    private readonly SpeechSynthesisService _speechService;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly SettingsService _settingsService;
    private readonly LocalizationService _loc;

    public event EventHandler<int>? RequestMarkGameOcrRegions;
    public event EventHandler<GameOcrOverlayUpdate>? GameOcrOverlayUpdated;
    public event EventHandler<bool>? RequestResetGameOcrOverlayPosition;

    [ObservableProperty]
    private SpeechPipelineMode _pipelineMode;

    [ObservableProperty]
    private AudioCaptureSourceType _audioSourceType;

    [ObservableProperty]
    private AudioDeviceInfo? _selectedMicrophone;

    [ObservableProperty]
    private AudioDeviceInfo? _selectedOutputDevice;

    [ObservableProperty]
    private LanguageOption _selectedSpeechLanguage;

    [ObservableProperty]
    private LanguageOption _selectedTargetLanguage;

    [ObservableProperty]
    private bool _enableTtsOutput;

    [ObservableProperty]
    private float _ttsSpeed;

    [ObservableProperty]
    private float _ttsVolume;

    [ObservableProperty]
    private bool _autoDucking;

    [ObservableProperty]
    private int _gameOcrRegionCount = 1;

    [ObservableProperty]
    private string _gameOcrHotkey = "F8";

    [ObservableProperty]
    private LanguageOption _selectedGameOcrSourceLanguage;

    [ObservableProperty]
    private OcrRecognitionMode _gameOcrMode;

    [ObservableProperty]
    private bool _gameOcrShowOverlay = true;

    [ObservableProperty]
    private bool _gameOcrSpeakResult;

    [ObservableProperty]
    private int _gameOcrOverlayWidth = 780;

    [ObservableProperty]
    private int _gameOcrOverlayFontSize = 16;

    [ObservableProperty]
    private int _gameOcrOverlayDurationSec = 11;

    [ObservableProperty]
    private bool _gameOcrOverlayShowOriginal = true;

    [ObservableProperty]
    private bool _gameOcrOverlayAtBottom;

    [ObservableProperty]
    private string _gameOcrRegionsSummary = string.Empty;

    [ObservableProperty]
    private bool _isListening;

    [ObservableProperty]
    private double _inputLevel;

    [ObservableProperty]
    private string _statusMessage = "Ожидание запуска прослушивания.";

    [ObservableProperty]
    private string _sttPipelineStatus = "Не указана";

    [ObservableProperty]
    private string _llmPipelineStatus = "Не загружена";

    [ObservableProperty]
    private string _ttsPipelineStatus = "Системный голос Windows";

    public ObservableCollection<AudioDeviceInfo> MicrophoneDevices { get; } = [];
    public ObservableCollection<AudioDeviceInfo> OutputDevices { get; } = [];
    public ObservableCollection<SubtitleItem> Subtitles { get; } = [];

    public SpeechPipelineMode[] PipelineModes { get; } = Enum.GetValues<SpeechPipelineMode>();
    public AudioCaptureSourceType[] CaptureSources { get; } = Enum.GetValues<AudioCaptureSourceType>();
    public IReadOnlyList<LanguageOption> SpeechSourceLanguages => LanguageCatalog.SpeechSourceLanguages;
    public IReadOnlyList<LanguageOption> TargetLanguages => LanguageCatalog.OcrLanguages;
    public IReadOnlyList<LanguageOption> GameOcrSourceLanguages => LanguageCatalog.OcrLanguages;
    public OcrRecognitionMode[] GameOcrModes { get; } = Enum.GetValues<OcrRecognitionMode>();
    public IReadOnlyList<string> GameOcrHotkeyPresets => GlobalHotkeyService.GameHotkeyPresets;

    public bool IsMicrophoneMode => AudioSourceType == AudioCaptureSourceType.Microphone;
    public bool IsDirectAudioMode => PipelineMode == SpeechPipelineMode.DirectAudioLlm;
    public bool IsClassicMode => !IsDirectAudioMode;

    private bool _isLoadingSettings;
    private bool _isSyncingSettings;
    private bool _isGameOcrProcessing;

    public SpeechViewModel(
        AudioTranslationService audioService,
        IAiInferenceService aiService,
        OcrTranslationService ocrService,
        SpeechSynthesisService speechService,
        GlobalHotkeyService hotkeyService,
        SettingsService settingsService,
        LocalizationService loc)
    {
        _audioService = audioService;
        _aiService = aiService;
        _ocrService = ocrService;
        _speechService = speechService;
        _hotkeyService = hotkeyService;
        _settingsService = settingsService;
        _loc = loc;

        _loc.LanguageChanged += (_, _) =>
        {
            WpfApplication.Current?.Dispatcher.BeginInvoke(() =>
            {
                RefreshPipelineStatus();
                RefreshGameOcrRegionsSummary();
                if (!IsListening)
                {
                    StatusMessage = _loc["Status_Ready"];
                }
            });
        };

        _isLoadingSettings = true;
        try
        {
            RefreshDevices();
            var s = _settingsService.Current;
            _pipelineMode = s.SpeechPipelineMode;
            _audioSourceType = s.AudioSourceType;
            _enableTtsOutput = s.EnableTtsOutput;
            _ttsSpeed = Math.Clamp(s.TtsSpeed, 0.05f, 2.0f);
            _ttsVolume = Math.Clamp(s.TtsVolume, 0.0f, 2.0f);
            _autoDucking = s.AutoDucking;

            _selectedSpeechLanguage = SpeechSourceLanguages.FirstOrDefault(l => l.WhisperCode == s.SpeechSourceLanguageCode)
                                      ?? SpeechSourceLanguages[0];
            _selectedTargetLanguage = TargetLanguages.FirstOrDefault(l => l.DisplayName == s.SpeechTargetLanguage)
                                      ?? TargetLanguages[0];

            _selectedMicrophone = MicrophoneDevices.FirstOrDefault(d => d.DeviceIndex == s.MicrophoneDeviceIndex)
                                  ?? MicrophoneDevices.FirstOrDefault();
            _selectedOutputDevice = OutputDevices.FirstOrDefault(d => d.DeviceIndex == s.OutputDeviceIndex)
                                    ?? OutputDevices.FirstOrDefault();

            _gameOcrRegionCount = Math.Clamp(s.GameOcrRegionCount, 1, 3);
            _gameOcrHotkey = GameOcrHotkeyPresets.Contains(s.GameOcrHotkey) ? s.GameOcrHotkey : "F8";
            _selectedGameOcrSourceLanguage = GameOcrSourceLanguages.FirstOrDefault(l => l.DisplayName == s.GameOcrSourceLanguage)
                                             ?? GameOcrSourceLanguages[1];
            _gameOcrMode = s.GameOcrMode;
            _gameOcrShowOverlay = s.GameOcrShowOverlay;
            _gameOcrSpeakResult = s.GameOcrSpeakResult;
            _gameOcrOverlayWidth = Math.Clamp(s.GameOcrOverlayWidth, 420, 1600);
            _gameOcrOverlayFontSize = Math.Clamp(s.GameOcrOverlayFontSize, 11, 32);
            _gameOcrOverlayDurationSec = Math.Clamp(s.GameOcrOverlayDurationSec, 2, 60);
            _gameOcrOverlayShowOriginal = s.GameOcrOverlayShowOriginal;
            _gameOcrOverlayAtBottom = s.GameOcrOverlayAtBottom;
        }
        finally
        {
            _isLoadingSettings = false;
        }

        RefreshGameOcrRegionsSummary();

        _audioService.LevelChanged += (_, lvl) =>
        {
            WpfApplication.Current?.Dispatcher.BeginInvoke(() => InputLevel = lvl * 100.0);
        };

        _audioService.SubtitleProduced += (_, item) =>
        {
            WpfApplication.Current?.Dispatcher.BeginInvoke(() =>
            {
                Subtitles.Insert(0, item);
                while (Subtitles.Count > 200)
                {
                    Subtitles.RemoveAt(Subtitles.Count - 1);
                }
            });
        };

        _audioService.StatusChanged += (_, msg) =>
        {
            WpfApplication.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (IsListening && !string.IsNullOrWhiteSpace(msg))
                {
                    StatusMessage = msg;
                }
            });
        };

        _audioService.ErrorOccurred += (_, err) =>
        {
            WpfApplication.Current?.Dispatcher.BeginInvoke(() => StatusMessage = $"{_loc["Speech_StatusAudioErr"]}: {err}");
        };

        _audioService.WhisperStateChanged += (_, _) =>
        {
            WpfApplication.Current?.Dispatcher.BeginInvoke(RefreshPipelineStatus);
        };

        _aiService.StatusChanged += (_, _) =>
        {
            WpfApplication.Current?.Dispatcher.BeginInvoke(RefreshPipelineStatus);
        };

        _settingsService.SettingsSaved += (_, _) =>
        {
            if (_isSyncingSettings)
            {
                return;
            }

            WpfApplication.Current?.Dispatcher.BeginInvoke(() =>
            {
                _isSyncingSettings = true;
                try
                {
                    var cur = _settingsService.Current;
                    if (PipelineMode != cur.SpeechPipelineMode)
                    {
                        PipelineMode = cur.SpeechPipelineMode;
                    }
                    if (SelectedOutputDevice?.DeviceIndex != cur.OutputDeviceIndex)
                    {
                        SelectedOutputDevice = OutputDevices.FirstOrDefault(d => d.DeviceIndex == cur.OutputDeviceIndex)
                                               ?? OutputDevices.FirstOrDefault();
                    }
                    RefreshPipelineStatus();
                }
                finally
                {
                    _isSyncingSettings = false;
                }
            });
        };

        StatusMessage = _loc["Status_Ready"];
        RefreshPipelineStatus();
    }

    private void RefreshPipelineStatus()
    {
        var s = _settingsService.Current;
        var ai = _aiService.CurrentStatus;
        LlmPipelineStatus = ai.IsLoaded
            ? $"{ai.ProviderLabel}: {ai.ActiveModelLabel}"
            : $"{ai.ProviderLabel}: {_loc["Status_NotLoaded"]}";

        if (PipelineMode == SpeechPipelineMode.DirectAudioLlm)
        {
            SttPipelineStatus = LlmPipelineStatus;
        }
        else if (_audioService.IsWhisperLoaded)
        {
            SttPipelineStatus = _audioService.LoadedWhisperModelName;
        }
        else if (!string.IsNullOrWhiteSpace(s.WhisperModelPath) && File.Exists(s.WhisperModelPath))
        {
            SttPipelineStatus = Path.GetFileName(s.WhisperModelPath);
        }
        else
        {
            SttPipelineStatus = _loc["Status_NotLoaded"];
        }

        TtsPipelineStatus = SpeechSynthesisService.GetTtsStatusSummary(s, _loc);
    }

    partial void OnPipelineModeChanged(SpeechPipelineMode value)
    {
        OnPropertyChanged(nameof(IsDirectAudioMode));
        OnPropertyChanged(nameof(IsClassicMode));
        if (!_isLoadingSettings && !_isSyncingSettings)
        {
            SaveSettings();
        }
        RefreshPipelineStatus();
    }

    partial void OnAudioSourceTypeChanged(AudioCaptureSourceType value)
    {
        OnPropertyChanged(nameof(IsMicrophoneMode));
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnSelectedMicrophoneChanged(AudioDeviceInfo? value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnSelectedOutputDeviceChanged(AudioDeviceInfo? value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnSelectedSpeechLanguageChanged(LanguageOption value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnSelectedTargetLanguageChanged(LanguageOption value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnEnableTtsOutputChanged(bool value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnTtsSpeedChanged(float value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnTtsVolumeChanged(float value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnAutoDuckingChanged(bool value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnGameOcrRegionCountChanged(int value)
    {
        RefreshGameOcrRegionsSummary();
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnGameOcrHotkeyChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings)
        {
            SaveSettings();
            var ok = _hotkeyService.RegisterGameOcrHotkey(value);
            if (!ok && !string.Equals(value, "Off", StringComparison.OrdinalIgnoreCase))
            {
                StatusMessage = $"{_loc["Speech_GameOcrHotkeyTaken"]} ({value})";
            }
        }
    }

    partial void OnSelectedGameOcrSourceLanguageChanged(LanguageOption value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnGameOcrModeChanged(OcrRecognitionMode value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnGameOcrShowOverlayChanged(bool value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnGameOcrSpeakResultChanged(bool value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnGameOcrOverlayWidthChanged(int value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnGameOcrOverlayFontSizeChanged(int value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnGameOcrOverlayDurationSecChanged(int value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnGameOcrOverlayShowOriginalChanged(bool value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveSettings();
    }

    partial void OnGameOcrOverlayAtBottomChanged(bool value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings)
        {
            _settingsService.Current.GameOcrOverlayLeft = null;
            _settingsService.Current.GameOcrOverlayTop = null;
            SaveSettings();
            RequestResetGameOcrOverlayPosition?.Invoke(this, value);
        }
    }

    private void SaveSettings()
    {
        var s = _settingsService.Current;
        s.SpeechPipelineMode = PipelineMode;
        s.AudioSourceType = AudioSourceType;
        s.MicrophoneDeviceIndex = SelectedMicrophone?.DeviceIndex ?? 0;
        s.OutputDeviceIndex = SelectedOutputDevice?.DeviceIndex ?? -1;
        s.SpeechSourceLanguageCode = SelectedSpeechLanguage.WhisperCode;
        s.SpeechTargetLanguage = SelectedTargetLanguage.DisplayName;
        s.EnableTtsOutput = EnableTtsOutput;
        s.TtsSpeed = Math.Clamp(TtsSpeed, 0.05f, 2.0f);
        s.TtsVolume = Math.Clamp(TtsVolume, 0.0f, 2.0f);
        s.AutoDucking = AutoDucking;

        s.GameOcrRegionCount = Math.Clamp(GameOcrRegionCount, 1, 3);
        s.GameOcrHotkey = string.IsNullOrWhiteSpace(GameOcrHotkey) ? "F8" : GameOcrHotkey;
        s.GameOcrSourceLanguage = SelectedGameOcrSourceLanguage.DisplayName;
        s.GameOcrMode = GameOcrMode;
        s.GameOcrShowOverlay = GameOcrShowOverlay;
        s.GameOcrSpeakResult = GameOcrSpeakResult;
        s.GameOcrOverlayWidth = Math.Clamp(GameOcrOverlayWidth, 420, 1600);
        s.GameOcrOverlayFontSize = Math.Clamp(GameOcrOverlayFontSize, 11, 32);
        s.GameOcrOverlayDurationSec = Math.Clamp(GameOcrOverlayDurationSec, 2, 60);
        s.GameOcrOverlayShowOriginal = GameOcrOverlayShowOriginal;
        s.GameOcrOverlayAtBottom = GameOcrOverlayAtBottom;

        _isSyncingSettings = true;
        try
        {
            _settingsService.Save();
        }
        finally
        {
            _isSyncingSettings = false;
        }
    }

    public void RefreshGameOcrRegionsSummary()
    {
        var s = _settingsService.Current;
        var count = Math.Clamp(GameOcrRegionCount, 1, 3);
        var parts = new List<string>();
        for (int i = 1; i <= count; i++)
        {
            var r = s.GetGameOcrRegion(i);
            if (r is not null && r.IsValid)
            {
                parts.Add($"{_loc["Speech_GameOcrRegionLabel"]} {i}: {r.ToShortLabel()}");
            }
        }

        GameOcrRegionsSummary = parts.Count == 0
            ? _loc["Speech_GameOcrNotMarked"]
            : string.Join(" · ", parts);
    }

    public void ApplyMarkedGameOcrRegions(IReadOnlyList<(int Index, ScreenRegion Region)> regions, bool canceled)
    {
        if (canceled || regions.Count == 0)
        {
            StatusMessage = _loc["Speech_GameOcrCanceled"];
            RefreshGameOcrRegionsSummary();
            return;
        }

        var s = _settingsService.Current;
        foreach (var (index, region) in regions)
        {
            s.SetGameOcrRegion(index, region);
        }

        SaveSettings();
        RefreshGameOcrRegionsSummary();
        StatusMessage = $"{_loc["Speech_GameOcrMarkedOk"]}: {regions.Count}";
    }

    [RelayCommand]
    private void MarkGameOcrRegions()
    {
        RequestMarkGameOcrRegions?.Invoke(this, Math.Clamp(GameOcrRegionCount, 1, 3));
    }

    [RelayCommand]
    private void ClearGameOcrRegions()
    {
        var s = _settingsService.Current;
        s.GameOcrRegion1 = null;
        s.GameOcrRegion2 = null;
        s.GameOcrRegion3 = null;
        SaveSettings();
        RefreshGameOcrRegionsSummary();
        StatusMessage = _loc["Speech_GameOcrNotMarked"];
    }

    public void SaveGameOcrOverlayPosition(double left, double top)
    {
        if (double.IsNaN(left) || double.IsInfinity(left) || double.IsNaN(top) || double.IsInfinity(top))
        {
            return;
        }

        _settingsService.Current.GameOcrOverlayLeft = Math.Round(left, 1);
        _settingsService.Current.GameOcrOverlayTop = Math.Round(top, 1);
        SaveSettings();
    }

    [RelayCommand]
    private void ResetGameOcrOverlayPosition()
    {
        _settingsService.Current.GameOcrOverlayLeft = null;
        _settingsService.Current.GameOcrOverlayTop = null;
        SaveSettings();
        RequestResetGameOcrOverlayPosition?.Invoke(this, GameOcrOverlayAtBottom);
    }

    [RelayCommand]
    private async Task TriggerGameOcrAsync()
    {
        if (_isGameOcrProcessing)
        {
            return;
        }

        var s = _settingsService.Current;
        var count = Math.Clamp(GameOcrRegionCount, 1, 3);
        var activeRegions = new List<(int Index, ScreenRegion Region)>();
        for (int i = 1; i <= count; i++)
        {
            var r = s.GetGameOcrRegion(i);
            if (r is not null && r.IsValid)
            {
                activeRegions.Add((i, r));
            }
        }

        if (activeRegions.Count == 0)
        {
            var msg = _loc["Speech_GameOcrNeedMark"];
            StatusMessage = msg;
            if (GameOcrShowOverlay)
            {
                EmitOverlay(isScanning: false, string.Empty, msg, GameOcrHotkey, isNotice: true);
            }
            return;
        }

        _isGameOcrProcessing = true;
        try
        {
            StatusMessage = _loc["Speech_GameOcrScanning"];
            var headerTag = $"{GameOcrHotkey} · {activeRegions.Count}x";
            if (GameOcrShowOverlay)
            {
                EmitOverlay(isScanning: true, string.Empty, _loc["Speech_GameOcrScanning"], headerTag, isNotice: true);
            }

            var captures = await Task.Run(() =>
            {
                var list = new List<(int Index, byte[] PngBytes)>(activeRegions.Count);
                foreach (var (index, region) in activeRegions)
                {
                    list.Add((index, ScreenCaptureOverlay.CaptureRegionPng(region)));
                }
                return list;
            });

            SaveSettings();
            var result = await _ocrService.ProcessMultipleRegionsAsync(
                captures,
                SelectedGameOcrSourceLanguage,
                SelectedTargetLanguage,
                GameOcrMode,
                _loc["Speech_GameOcrRegionLabel"],
                _settingsService.Current,
                CancellationToken.None);

            if (string.IsNullOrWhiteSpace(result.RecognizedOriginal) && string.IsNullOrWhiteSpace(result.TranslatedText))
            {
                var noText = _loc["Speech_GameOcrNoText"];
                StatusMessage = noText;
                if (GameOcrShowOverlay)
                {
                    EmitOverlay(isScanning: false, string.Empty, noText, headerTag, isNotice: true);
                }
                return;
            }

            Subtitles.Insert(0, new SubtitleItem(
                $"{DateTime.Now:HH:mm:ss} OCR",
                string.IsNullOrWhiteSpace(result.RecognizedOriginal) ? "[OCR]" : result.RecognizedOriginal,
                result.TranslatedText));
            while (Subtitles.Count > 200)
            {
                Subtitles.RemoveAt(Subtitles.Count - 1);
            }

            StatusMessage = $"{_loc["Status_Ready"]} ({DateTime.Now:HH:mm:ss})";

            if (GameOcrShowOverlay)
            {
                EmitOverlay(isScanning: false, result.RecognizedOriginal, result.TranslatedText, headerTag, isNotice: false);
            }

            if (GameOcrSpeakResult && !string.IsNullOrWhiteSpace(result.TranslatedText))
            {
                await _speechService.SpeakAsync(result.TranslatedText, _settingsService.Current);
            }
        }
        catch (Exception ex)
        {
            var err = $"{_loc["Ocr_StatusError"]}: {ex.Message}";
            StatusMessage = err;
            if (GameOcrShowOverlay)
            {
                EmitOverlay(isScanning: false, string.Empty, err, GameOcrHotkey, isNotice: true);
            }
        }
        finally
        {
            _isGameOcrProcessing = false;
        }
    }

    private void EmitOverlay(bool isScanning, string originalText, string translatedText, string headerInfo, bool isNotice = false)
    {
        var s = _settingsService.Current;
        GameOcrOverlayUpdated?.Invoke(this, new GameOcrOverlayUpdate(
            isScanning,
            originalText,
            translatedText,
            headerInfo,
            Math.Clamp(GameOcrOverlayWidth, 420, 1600),
            Math.Clamp(GameOcrOverlayFontSize, 11, 32),
            Math.Clamp(GameOcrOverlayDurationSec, 2, 60),
            GameOcrOverlayShowOriginal,
            GameOcrOverlayAtBottom,
            s.GameOcrOverlayLeft,
            s.GameOcrOverlayTop,
            isNotice));
    }

    [RelayCommand]
    private void RefreshDevices()
    {
        var prevMic = SelectedMicrophone?.DeviceIndex ?? _settingsService.Current.MicrophoneDeviceIndex;
        var prevOut = SelectedOutputDevice?.DeviceIndex ?? _settingsService.Current.OutputDeviceIndex;

        MicrophoneDevices.Clear();
        foreach (var mic in AudioTranslationService.GetMicrophoneDevices())
        {
            MicrophoneDevices.Add(mic);
        }
        SelectedMicrophone = MicrophoneDevices.FirstOrDefault(d => d.DeviceIndex == prevMic)
                             ?? MicrophoneDevices.FirstOrDefault();

        OutputDevices.Clear();
        foreach (var outDev in SpeechSynthesisService.GetOutputDevices())
        {
            OutputDevices.Add(outDev);
        }
        SelectedOutputDevice = OutputDevices.FirstOrDefault(d => d.DeviceIndex == prevOut)
                               ?? OutputDevices.FirstOrDefault();
    }

    [RelayCommand]
    private async Task ToggleListeningAsync()
    {
        SaveSettings();
        if (IsListening)
        {
            await _audioService.StopAsync();
            IsListening = false;
            StatusMessage = _loc["Speech_StatusStopped"];
            return;
        }

        var settings = _settingsService.Current;
        if (settings.SpeechPipelineMode == SpeechPipelineMode.ClassicThreeStage)
        {
            if (string.IsNullOrWhiteSpace(settings.WhisperModelPath) || !File.Exists(settings.WhisperModelPath))
            {
                StatusMessage = _loc["Speech_WarnNoWhisper"].Replace("\n\n", " ");
                WpfMessageBox.Show(
                    _loc["Speech_WarnNoWhisper"],
                    _loc["Speech_WarnTitle"],
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                return;
            }
        }
        else if (settings.ProviderMode == AiProviderMode.LocalLLamaSharp &&
                 (string.IsNullOrWhiteSpace(settings.MmprojPath) || !File.Exists(settings.MmprojPath)))
        {
            StatusMessage = _loc["Speech_WarnNoAudioLlm"];
            WpfMessageBox.Show(
                _loc["Speech_WarnNoAudioLlm"],
                _loc["Speech_WarnTitle"],
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            return;
        }

        if (settings.ProviderMode == AiProviderMode.LocalLLamaSharp && !_aiService.CurrentStatus.IsLoaded)
        {
            StatusMessage = _loc["Speech_WarnNoLlm"].Replace("\n\n", " ");
            WpfMessageBox.Show(
                _loc["Speech_WarnNoLlm"],
                _loc["Speech_WarnTitle"],
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            return;
        }

        try
        {
            await _audioService.StartAsync(settings);
            IsListening = true;
            RefreshPipelineStatus();
            if (settings.SpeechPipelineMode == SpeechPipelineMode.DirectAudioLlm)
            {
                StatusMessage = _loc["Speech_StatusListeningDirect"];
            }
            else
            {
                StatusMessage = AudioSourceType == AudioCaptureSourceType.SystemLoopback
                    ? _loc["Speech_StatusListeningLoopback"]
                    : $"{_loc["Speech_StatusListeningMic"]}: {SelectedMicrophone?.DisplayName}";
            }
        }
        catch (Exception ex)
        {
            IsListening = false;
            StatusMessage = $"{_loc["Speech_StatusStartErr"]}: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ExportSubtitles()
    {
        if (Subtitles.Count == 0)
        {
            StatusMessage = _loc["Speech_StatusExportEmpty"];
            return;
        }

        var dlg = new Win32SaveFileDialog
        {
            Title = _loc["Speech_DlgExportTitle"],
            Filter = "Text (*.txt)|*.txt|All (*.*)|*.*",
            FileName = $"subtitles_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };

        if (dlg.ShowDialog() == true)
        {
            var sb = new StringBuilder();
            foreach (var item in Subtitles.Reverse())
            {
                sb.AppendLine($"[{item.TimeLabel}] {item.SourceText}");
                sb.AppendLine($"-> {item.TranslatedText}");
                sb.AppendLine();
            }

            File.WriteAllText(dlg.FileName, sb.ToString(), Encoding.UTF8);
            StatusMessage = $"{_loc["Speech_StatusExported"]}: {Subtitles.Count} ({Path.GetFileName(dlg.FileName)}).";
        }
    }

    [RelayCommand]
    private void ClearSubtitles()
    {
        Subtitles.Clear();
    }
}