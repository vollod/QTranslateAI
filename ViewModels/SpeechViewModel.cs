using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QTranslateAI.Models;
using QTranslateAI.Services;
using Win32SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using WpfApplication = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;

namespace QTranslateAI.ViewModels;

public partial class SpeechViewModel : ObservableObject
{
    private readonly AudioTranslationService _audioService;
    private readonly IAiInferenceService _aiService;
    private readonly SettingsService _settingsService;
    private readonly LocalizationService _loc;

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

    public bool IsMicrophoneMode => AudioSourceType == AudioCaptureSourceType.Microphone;
    public bool IsDirectAudioMode => PipelineMode == SpeechPipelineMode.DirectAudioLlm;
    public bool IsClassicMode => !IsDirectAudioMode;

    private bool _isLoadingSettings;
    private bool _isSyncingSettings;

    public SpeechViewModel(
        AudioTranslationService audioService,
        IAiInferenceService aiService,
        SettingsService settingsService,
        LocalizationService loc)
    {
        _audioService = audioService;
        _aiService = aiService;
        _settingsService = settingsService;
        _loc = loc;

        _loc.LanguageChanged += (_, _) =>
        {
            WpfApplication.Current?.Dispatcher.BeginInvoke(() =>
            {
                RefreshPipelineStatus();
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
        }
        finally
        {
            _isLoadingSettings = false;
        }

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