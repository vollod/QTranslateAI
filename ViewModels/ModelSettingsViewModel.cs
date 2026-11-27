using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QTranslateAI.Models;
using QTranslateAI.Services;
using Win32OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace QTranslateAI.ViewModels;

public partial class ModelSettingsViewModel : ObservableObject
{
    private readonly IAiInferenceService _aiService;
    private readonly AudioTranslationService _audioService;
    private readonly SpeechSynthesisService _speechService;
    private readonly SettingsService _settingsService;
    private readonly LocalizationService _loc;

    [ObservableProperty]
    private AiProviderMode _providerMode;

    [ObservableProperty]
    private string _modelPath = string.Empty;

    [ObservableProperty]
    private string _mmprojPath = string.Empty;

    [ObservableProperty]
    private string _whisperModelPath = string.Empty;

    [ObservableProperty]
    private string _piperVoiceModelPath = string.Empty;

    [ObservableProperty]
    private string _piperExecutablePath = string.Empty;

    [ObservableProperty]
    private AudioDeviceInfo? _selectedOutputDevice;

    [ObservableProperty]
    private bool _isAudioModelLoaded;

    [ObservableProperty]
    private string _audioModelStatusText = "Не загружена";

    [ObservableProperty]
    private string _ttsModelStatusText = "Системный голос Windows (System.Speech)";

    [ObservableProperty]
    private LlamaBackendType _llamaBackend;

    [ObservableProperty]
    private int _gpuLayerCount;

    [ObservableProperty]
    private int _contextSize;

    [ObservableProperty]
    private float _temperature;

    [ObservableProperty]
    private float _topP;

    [ObservableProperty]
    private float _repeatPenalty;

    [ObservableProperty]
    private int _topK;

    [ObservableProperty]
    private int _maxTokens;

    [ObservableProperty]
    private int _batchSize;

    [ObservableProperty]
    private bool _flashAttention;

    [ObservableProperty]
    private bool _isAudioModelProfile;

    [ObservableProperty]
    private SpeechPipelineMode _speechPipelineMode;

    [ObservableProperty]
    private TtsEngineType _ttsEngine;

    // Silero TTS (ONNX CPU)
    [ObservableProperty]
    private string _sileroModelPath = string.Empty;

    [ObservableProperty]
    private string _sileroVocabPath = string.Empty;

    [ObservableProperty]
    private string _sileroSpeaker = "xenia";

    [ObservableProperty]
    private int _sileroSampleRate = 48000;

    [ObservableProperty]
    private bool _isSileroLoaded;

    [ObservableProperty]
    private string _sileroStatusText = "Не загружена";

    // Orpheus-3B-TTS (GGUF + SNAC ONNX)
    [ObservableProperty]
    private bool _orpheusUseExternalApi;

    [ObservableProperty]
    private string _orpheusModelPath = string.Empty;

    [ObservableProperty]
    private string _orpheusSnacOnnxPath = string.Empty;

    [ObservableProperty]
    private string _orpheusSpeaker = "tara";

    [ObservableProperty]
    private string _orpheusLanguage = "ru";

    [ObservableProperty]
    private int _orpheusGpuLayerCount = -1;

    [ObservableProperty]
    private string _orpheusExternalBaseUrl = "http://localhost:1234/v1";

    [ObservableProperty]
    private string _orpheusExternalModelName = string.Empty;

    [ObservableProperty]
    private bool _isOrpheusLoaded;

    [ObservableProperty]
    private string _orpheusStatusText = "Не загружена";

    [ObservableProperty]
    private string _baseUrl = string.Empty;

    [ObservableProperty]
    private string _externalModelName = string.Empty;

    [ObservableProperty]
    private ExternalImageFormat _externalImageFormat;

    [ObservableProperty]
    private string _externalApiKey = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = "Готово";

    [ObservableProperty]
    private double _processRamMb;

    [ObservableProperty]
    private double _estimatedModelVramMb;

    [ObservableProperty]
    private bool _isModelLoaded;

    [ObservableProperty]
    private UiLanguageOption _selectedUiLanguage;

    public ObservableCollection<string> AvailableExternalModels { get; } = [];
    public ObservableCollection<AudioDeviceInfo> OutputDevices { get; } = [];
    public IReadOnlyList<UiLanguageOption> AvailableUiLanguages => _loc.AvailableLanguages;

    public bool IsLocalMode => ProviderMode == AiProviderMode.LocalLLamaSharp;
    public bool IsExternalMode => !IsLocalMode;
    public bool IsOrpheusLocalMode => !OrpheusUseExternalApi;

    public AiProviderMode[] ProviderModes { get; } = Enum.GetValues<AiProviderMode>();
    public LlamaBackendType[] BackendTypes { get; } = Enum.GetValues<LlamaBackendType>();
    public ExternalImageFormat[] ImageFormats { get; } = Enum.GetValues<ExternalImageFormat>();
    public SpeechPipelineMode[] PipelineModes { get; } = Enum.GetValues<SpeechPipelineMode>();
    public TtsEngineType[] TtsEngines { get; } = Enum.GetValues<TtsEngineType>();
    public IReadOnlyList<string> SileroSpeakers => SpeechSynthesisService.SileroSpeakers;
    public int[] SileroSampleRates => SpeechSynthesisService.SileroSampleRates;
    public IReadOnlyList<string> OrpheusSpeakers => SpeechSynthesisService.OrpheusSpeakers;
    public IReadOnlyList<string> OrpheusLanguages => SpeechSynthesisService.OrpheusLanguages;

    private bool _isLoadingSettings;
    private bool _isSyncingSettings;

    public ModelSettingsViewModel(
        IAiInferenceService aiService,
        AudioTranslationService audioService,
        SpeechSynthesisService speechService,
        SettingsService settingsService,
        LocalizationService loc)
    {
        _aiService = aiService;
        _audioService = audioService;
        _speechService = speechService;
        _settingsService = settingsService;
        _loc = loc;
        _selectedUiLanguage = _loc.CurrentLanguage;

        _loc.LanguageChanged += (_, _) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_selectedUiLanguage.Code != _loc.CurrentLanguageCode)
                {
                    _isSyncingSettings = true;
                    try
                    {
                        SelectedUiLanguage = _loc.CurrentLanguage;
                    }
                    finally
                    {
                        _isSyncingSettings = false;
                    }
                }
                UpdateAudioStatus();
                UpdateTtsStatus();
                StatusMessage = _loc["Status_Ready"];
            });
        };

        RefreshOutputDevices();
        LoadFromSettings();

        _aiService.StatusChanged += (_, status) =>
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(() => ApplyMemoryStatus(status));
        };

        _audioService.WhisperStateChanged += (_, _) =>
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                UpdateAudioStatus();
                ProcessRamMb = LocalLLamaSharpService.GetCurrentProcessRamMb();
            });
        };

        _speechService.TtsStateChanged += (_, _) =>
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                UpdateTtsStatus();
                ProcessRamMb = LocalLLamaSharpService.GetCurrentProcessRamMb();
            });
        };

        _settingsService.SettingsSaved += (_, _) =>
        {
            if (_isSyncingSettings)
            {
                return;
            }

            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                _isSyncingSettings = true;
                try
                {
                    var cur = _settingsService.Current;
                    if (!string.Equals(WhisperModelPath, cur.WhisperModelPath, StringComparison.Ordinal))
                    {
                        WhisperModelPath = cur.WhisperModelPath;
                    }
                    if (!string.Equals(PiperVoiceModelPath, cur.PiperVoiceModelPath, StringComparison.Ordinal))
                    {
                        PiperVoiceModelPath = cur.PiperVoiceModelPath;
                    }
                    if (!string.Equals(PiperExecutablePath, cur.PiperExecutablePath, StringComparison.Ordinal))
                    {
                        PiperExecutablePath = cur.PiperExecutablePath;
                    }
                    if (SpeechPipelineMode != cur.SpeechPipelineMode)
                    {
                        SpeechPipelineMode = cur.SpeechPipelineMode;
                    }
                    if (TtsEngine != cur.TtsEngine)
                    {
                        TtsEngine = cur.TtsEngine;
                    }
                    if (SelectedOutputDevice?.DeviceIndex != cur.OutputDeviceIndex)
                    {
                        SelectedOutputDevice = OutputDevices.FirstOrDefault(d => d.DeviceIndex == cur.OutputDeviceIndex)
                                               ?? OutputDevices.FirstOrDefault();
                    }
                    UpdateTtsStatus();
                }
                finally
                {
                    _isSyncingSettings = false;
                }
            });
        };

        StatusMessage = _loc["Status_Ready"];
        UpdateAudioStatus();
        UpdateTtsStatus();
        ApplyMemoryStatus(_aiService.RefreshMemorySnapshot(_settingsService.Current));
    }

    partial void OnSelectedUiLanguageChanged(UiLanguageOption value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings && value is not null)
        {
            _loc.SetLanguage(value.Code);
            StatusMessage = _loc["Status_Saved"];
        }
    }

    partial void OnWhisperModelPathChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings)
        {
            SaveToSettings();
        }
    }

    partial void OnPiperVoiceModelPathChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings)
        {
            SaveToSettings();
            UpdateTtsStatus();
        }
    }

    partial void OnPiperExecutablePathChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings)
        {
            SaveToSettings();
            UpdateTtsStatus();
        }
    }

    partial void OnSelectedOutputDeviceChanged(AudioDeviceInfo? value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings)
        {
            SaveToSettings();
        }
    }

    partial void OnSpeechPipelineModeChanged(SpeechPipelineMode value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveToSettings();
    }

    partial void OnTtsEngineChanged(TtsEngineType value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings)
        {
            SaveToSettings();
            UpdateTtsStatus();
        }
    }

    partial void OnSileroModelPathChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) { SaveToSettings(); UpdateTtsStatus(); }
    }

    partial void OnSileroVocabPathChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) { SaveToSettings(); UpdateTtsStatus(); }
    }

    partial void OnSileroSpeakerChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) { SaveToSettings(); UpdateTtsStatus(); }
    }

    partial void OnSileroSampleRateChanged(int value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) { SaveToSettings(); UpdateTtsStatus(); }
    }

    partial void OnOrpheusUseExternalApiChanged(bool value)
    {
        OnPropertyChanged(nameof(IsOrpheusLocalMode));
        if (!_isLoadingSettings && !_isSyncingSettings) { SaveToSettings(); UpdateTtsStatus(); }
    }

    partial void OnOrpheusModelPathChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) { SaveToSettings(); UpdateTtsStatus(); }
    }

    partial void OnOrpheusSnacOnnxPathChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) { SaveToSettings(); UpdateTtsStatus(); }
    }

    partial void OnOrpheusSpeakerChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) { SaveToSettings(); UpdateTtsStatus(); }
    }

    partial void OnOrpheusLanguageChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) { SaveToSettings(); UpdateTtsStatus(); }
    }

    partial void OnOrpheusGpuLayerCountChanged(int value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) SaveToSettings();
    }

    partial void OnOrpheusExternalBaseUrlChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) { SaveToSettings(); UpdateTtsStatus(); }
    }

    partial void OnOrpheusExternalModelNameChanged(string value)
    {
        if (!_isLoadingSettings && !_isSyncingSettings) { SaveToSettings(); UpdateTtsStatus(); }
    }

    partial void OnProviderModeChanged(AiProviderMode value)
    {
        OnPropertyChanged(nameof(IsLocalMode));
        OnPropertyChanged(nameof(IsExternalMode));

        if (_isLoadingSettings)
        {
            return;
        }

        _settingsService.Current.ProviderMode = value;
        BaseUrl = _settingsService.Current.GetActiveBaseUrl();

        if (value == AiProviderMode.Ollama && ExternalImageFormat == ExternalImageFormat.OpenAiVisionBase64)
        {
            ExternalImageFormat = ExternalImageFormat.OllamaNativeImages;
        }
        else if (value != AiProviderMode.Ollama && ExternalImageFormat == ExternalImageFormat.OllamaNativeImages)
        {
            ExternalImageFormat = ExternalImageFormat.OpenAiVisionBase64;
        }

        SaveToSettings();
        _aiService.RefreshMemorySnapshot(_settingsService.Current);
    }

    private void LoadFromSettings()
    {
        _isLoadingSettings = true;
        try
        {
            var s = _settingsService.Current;
            s.SanitizeDefaults();

            ProviderMode = s.ProviderMode;
            ModelPath = s.ModelPath;
            MmprojPath = s.MmprojPath;
            WhisperModelPath = s.WhisperModelPath;
            PiperVoiceModelPath = s.PiperVoiceModelPath;
            PiperExecutablePath = s.PiperExecutablePath;
            SelectedOutputDevice = OutputDevices.FirstOrDefault(d => d.DeviceIndex == s.OutputDeviceIndex)
                                   ?? OutputDevices.FirstOrDefault();
            LlamaBackend = s.LlamaBackend;
            GpuLayerCount = s.GpuLayerCount;
            ContextSize = s.ContextSize > 0 ? s.ContextSize : 4096;
            Temperature = s.Temperature > 0f && !float.IsNaN(s.Temperature) ? s.Temperature : 0.3f;
            TopP = s.TopP > 0f && !float.IsNaN(s.TopP) ? s.TopP : 0.9f;
            RepeatPenalty = s.RepeatPenalty > 0f && !float.IsNaN(s.RepeatPenalty) ? s.RepeatPenalty : 1.1f;
            TopK = s.TopK > 0 ? s.TopK : 40;
            MaxTokens = s.MaxTokens > 0 ? s.MaxTokens : 1024;
            BatchSize = s.BatchSize > 0 ? s.BatchSize : 512;
            FlashAttention = s.FlashAttention;
            IsAudioModelProfile = s.IsAudioModelProfile;

            SpeechPipelineMode = s.SpeechPipelineMode;
            TtsEngine = s.TtsEngine;

            SileroModelPath = s.SileroModelPath;
            SileroVocabPath = s.SileroVocabPath;
            SileroSpeaker = string.IsNullOrWhiteSpace(s.SileroSpeaker) ? "xenia" : s.SileroSpeaker;
            SileroSampleRate = s.SileroSampleRate is 24000 or 48000 ? s.SileroSampleRate : 48000;

            OrpheusUseExternalApi = s.OrpheusUseExternalApi;
            OrpheusModelPath = s.OrpheusModelPath;
            OrpheusSnacOnnxPath = s.OrpheusSnacOnnxPath;
            OrpheusSpeaker = string.IsNullOrWhiteSpace(s.OrpheusSpeaker) ? "tara" : s.OrpheusSpeaker;
            OrpheusLanguage = string.IsNullOrWhiteSpace(s.OrpheusLanguage) ? "ru" : s.OrpheusLanguage;
            OrpheusGpuLayerCount = s.OrpheusGpuLayerCount;
            OrpheusExternalBaseUrl = string.IsNullOrWhiteSpace(s.OrpheusExternalBaseUrl) ? "http://localhost:1234/v1" : s.OrpheusExternalBaseUrl;
            OrpheusExternalModelName = s.OrpheusExternalModelName;
            OnPropertyChanged(nameof(IsOrpheusLocalMode));

            BaseUrl = s.GetActiveBaseUrl();
            ExternalModelName = s.ExternalModelName;
            ExternalImageFormat = s.ExternalImageFormat;
            ExternalApiKey = s.ExternalApiKey;
        }
        finally
        {
            _isLoadingSettings = false;
        }
    }

    public void SaveToSettings()
    {
        var s = _settingsService.Current;
        s.ProviderMode = ProviderMode;
        s.ModelPath = ModelPath;
        s.MmprojPath = MmprojPath;
        s.WhisperModelPath = WhisperModelPath;
        s.PiperVoiceModelPath = PiperVoiceModelPath;
        s.PiperExecutablePath = PiperExecutablePath;
        s.OutputDeviceIndex = SelectedOutputDevice?.DeviceIndex ?? -1;
        s.LlamaBackend = LlamaBackend;
        s.GpuLayerCount = GpuLayerCount;
        s.ContextSize = ContextSize > 0 ? ContextSize : 4096;
        s.Temperature = Temperature > 0f && !float.IsNaN(Temperature) ? Temperature : 0.3f;
        s.TopP = TopP > 0f && !float.IsNaN(TopP) ? TopP : 0.9f;
        s.RepeatPenalty = RepeatPenalty > 0f && !float.IsNaN(RepeatPenalty) ? RepeatPenalty : 1.1f;
        s.TopK = TopK > 0 ? TopK : 40;
        s.MaxTokens = MaxTokens > 0 ? MaxTokens : 1024;
        s.BatchSize = BatchSize > 0 ? BatchSize : 512;
        s.FlashAttention = FlashAttention;
        s.IsAudioModelProfile = IsAudioModelProfile;

        s.SpeechPipelineMode = SpeechPipelineMode;
        s.TtsEngine = TtsEngine;

        s.SileroModelPath = SileroModelPath;
        s.SileroVocabPath = SileroVocabPath;
        s.SileroSpeaker = SileroSpeaker;
        s.SileroSampleRate = SileroSampleRate;

        s.OrpheusUseExternalApi = OrpheusUseExternalApi;
        s.OrpheusModelPath = OrpheusModelPath;
        s.OrpheusSnacOnnxPath = OrpheusSnacOnnxPath;
        s.OrpheusSpeaker = OrpheusSpeaker;
        s.OrpheusLanguage = OrpheusLanguage;
        s.OrpheusGpuLayerCount = OrpheusGpuLayerCount;
        s.OrpheusExternalBaseUrl = OrpheusExternalBaseUrl;
        s.OrpheusExternalModelName = OrpheusExternalModelName;

        s.SetActiveBaseUrl(BaseUrl);
        s.ExternalModelName = ExternalModelName;
        s.ExternalImageFormat = ExternalImageFormat;
        s.ExternalApiKey = ExternalApiKey;

        s.SanitizeDefaults();

        _isSyncingSettings = true;
        try
        {
            _settingsService.Save();
        }
        finally
        {
            _isSyncingSettings = false;
        }

        UpdateTtsStatus();
    }

    private void UpdateAudioStatus()
    {
        IsAudioModelLoaded = _audioService.IsWhisperLoaded;
        AudioModelStatusText = _audioService.IsWhisperLoaded
            ? $"{_audioService.LoadedWhisperModelName} (~{_audioService.EstimatedWhisperRamMb:0.0} MB)"
            : _loc["Status_NotLoaded"];
    }

    private void UpdateTtsStatus()
    {
        TtsModelStatusText = SpeechSynthesisService.GetTtsStatusSummary(_settingsService.Current, _loc);
        IsSileroLoaded = _speechService.IsSileroLoaded;
        SileroStatusText = _speechService.IsSileroLoaded
            ? _speechService.LoadedSileroName
            : _loc["Status_NotLoaded"];

        IsOrpheusLoaded = _speechService.IsOrpheusLoaded;
        OrpheusStatusText = _speechService.IsOrpheusLoaded
            ? _speechService.LoadedOrpheusName
            : _loc["Status_NotLoaded"];
    }

    private void ApplyMemoryStatus(AiMemoryStatus status)
    {
        ProcessRamMb = status.ProcessRamMb;
        EstimatedModelVramMb = status.EstimatedModelVramMb;
        IsModelLoaded = status.IsLoaded;
    }

    public void AutoConfigureModelParameters(string modelPathOrName)
    {
        // Гарантируем валидные базовые значения (устранение нулей)
        var targetCtx = 4096;
        var targetMaxTokens = 1024;
        var targetTemp = 0.3f;
        var targetTopP = 0.9f;
        var targetRepeat = 1.1f;
        var targetGpuLayers = -1;
        var targetBatch = 512;
        var targetTopK = 40;
        var isAudioProfile = false;

        var cleanInput = (modelPathOrName ?? string.Empty).Trim();
        var nameLower = Path.GetFileNameWithoutExtension(cleanInput).ToLowerInvariant();
        if (string.IsNullOrEmpty(nameLower))
        {
            nameLower = cleanInput.ToLowerInvariant();
        }

        var isAudioName = nameLower.Contains("audio") || nameLower.Contains("omni") || nameLower.Contains("ultravox");
        var isVisionName = !isAudioName && (nameLower.Contains("-vl") || nameLower.Contains("_vl") || nameLower.Contains("vision") || nameLower.EndsWith("vl"));
        var isOrpheusName = nameLower.Contains("orpheus");

        if (!string.IsNullOrWhiteSpace(cleanInput) && File.Exists(cleanInput))
        {
            if (GgufMetadataReader.TryRead(cleanInput, out var meta))
            {
                if (meta.ContextLength > 0)
                {
                    // Ограничиваем контекст 4096–8192 (для VLM/Audio <= 4096, чтобы не переполнить 8 ГБ VRAM при просмотре видео)
                    var maxAutoCtx = (isAudioName || isVisionName) ? 4096 : 8192;
                    var clamped = Math.Clamp(meta.ContextLength, 4096, maxAutoCtx);
                    targetCtx = (clamped / 512) * 512;
                }
            }

            var effectiveLayers = LocalLLamaSharpService.ResolveEffectiveGpuLayerCount(cleanInput, MmprojPath, -1, targetCtx);
            targetGpuLayers = effectiveLayers >= 999 ? -1 : effectiveLayers;
        }

        if (isAudioName)
        {
            isAudioProfile = true;
            targetTemp = 0.2f;
            targetTopP = 0.9f;
            targetRepeat = 1.1f;
        }
        else if (isOrpheusName)
        {
            targetTemp = 0.6f;
            targetTopP = 0.95f;
            targetRepeat = 1.15f;
        }
        else if (isVisionName)
        {
            targetTemp = 0.25f;
            targetTopP = 0.9f;
            targetRepeat = 1.1f;
        }

        ContextSize = targetCtx;
        MaxTokens = targetMaxTokens;
        Temperature = targetTemp;
        TopP = targetTopP;
        RepeatPenalty = targetRepeat;
        GpuLayerCount = targetGpuLayers;
        BatchSize = targetBatch;
        TopK = targetTopK;
        IsAudioModelProfile = isAudioProfile;

        SaveToSettings();

        if (!string.IsNullOrWhiteSpace(cleanInput))
        {
            StatusMessage = $"{_loc["Settings_AutoConfigured"]}: {Path.GetFileName(cleanInput)}";
        }
        else
        {
            StatusMessage = _loc["Settings_AutoConfigured"];
        }
    }

    [RelayCommand]
    private void AutoConfigureParameters()
    {
        var target = IsLocalMode ? ModelPath : ExternalModelName;
        AutoConfigureModelParameters(target);
    }

    [RelayCommand]
    private void RefreshOutputDevices()
    {
        var prevIndex = SelectedOutputDevice?.DeviceIndex ?? _settingsService.Current.OutputDeviceIndex;
        OutputDevices.Clear();
        foreach (var dev in SpeechSynthesisService.GetOutputDevices())
        {
            OutputDevices.Add(dev);
        }
        SelectedOutputDevice = OutputDevices.FirstOrDefault(d => d.DeviceIndex == prevIndex)
                               ?? OutputDevices.FirstOrDefault();
    }

    [RelayCommand]
    private void BrowseModel()
    {
        var dlg = new Win32OpenFileDialog
        {
            Title = _loc["Settings_DlgModelTitle"],
            Filter = "GGUF (*.gguf)|*.gguf|All (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            ModelPath = dlg.FileName;
            AutoConfigureModelParameters(dlg.FileName);
        }
    }

    [RelayCommand]
    private async Task BrowseMmprojAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var initialDir = Path.GetDirectoryName(MmprojPath);
        if (string.IsNullOrWhiteSpace(initialDir) || !Directory.Exists(initialDir))
        {
            initialDir = Path.GetDirectoryName(ModelPath);
        }

        var dlg = new Win32OpenFileDialog
        {
            Title = _loc["Settings_DlgMmprojTitle"],
            Filter = "MMProj GGUF (*.gguf)|*.gguf|All (*.*)|*.*"
        };

        if (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir))
        {
            dlg.InitialDirectory = initialDir;
        }

        if (dlg.ShowDialog() == true)
        {
            var changed = !string.Equals(MmprojPath, dlg.FileName, StringComparison.OrdinalIgnoreCase);
            MmprojPath = dlg.FileName;
            SaveToSettings();

            if (changed && IsModelLoaded)
            {
                await _aiService.UnloadProjectorAsync();
                ApplyMemoryStatus(_aiService.RefreshMemorySnapshot(_settingsService.Current));
            }

            var fileName = Path.GetFileName(dlg.FileName);
            if (GgufMetadataReader.TryRead(dlg.FileName, out var meta))
            {
                var vis = meta.HasVisionEncoder is true ? "Да" : meta.HasVisionEncoder is false ? "Нет" : "?";
                var aud = meta.HasAudioEncoder is true ? "Да" : meta.HasAudioEncoder is false ? "Нет" : "?";
                StatusMessage = $"Проектор выбран: {fileName} (Vision: {vis}, Audio: {aud}). Нажмите «Загрузить модель».";
            }
            else
            {
                StatusMessage = $"Проектор выбран: {fileName}. Нажмите «Загрузить модель».";
            }
        }
    }

    [RelayCommand]
    private async Task UnloadProjectorAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _aiService.UnloadProjectorAsync();
            ApplyMemoryStatus(_aiService.RefreshMemorySnapshot(_settingsService.Current));
            StatusMessage = _loc["Settings_StatusProjectorUnloaded"];
        }
        catch (Exception ex)
        {
            StatusMessage = $"{_loc["Settings_StatusModelErr"]}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ClearMmprojAsync()
    {
        if (IsBusy)
        {
            return;
        }

        MmprojPath = string.Empty;
        SaveToSettings();

        IsBusy = true;
        try
        {
            await _aiService.UnloadProjectorAsync();
            ApplyMemoryStatus(_aiService.RefreshMemorySnapshot(_settingsService.Current));
            StatusMessage = _loc["Settings_StatusProjectorUnloaded"];
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void BrowseWhisperModel()
    {
        var dlg = new Win32OpenFileDialog
        {
            Title = _loc["Settings_DlgWhisperTitle"],
            Filter = "Whisper GGML (*.bin)|*.bin|All (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            WhisperModelPath = dlg.FileName;
            SaveToSettings();
        }
    }

    [RelayCommand]
    private void ClearWhisperModel()
    {
        WhisperModelPath = string.Empty;
        SaveToSettings();
    }

    [RelayCommand]
    private void BrowsePiperVoice()
    {
        var dlg = new Win32OpenFileDialog
        {
            Title = _loc["Settings_DlgPiperVoiceTitle"],
            Filter = "Piper (*.onnx;piper.exe)|*.onnx;piper.exe|ONNX (*.onnx)|*.onnx|All (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            ApplyPickedPiperFile(dlg.FileName);
        }
    }

    [RelayCommand]
    private void ClearPiperVoice()
    {
        PiperVoiceModelPath = string.Empty;
        SaveToSettings();
    }

    [RelayCommand]
    private void BrowsePiperExe()
    {
        var dlg = new Win32OpenFileDialog
        {
            Title = _loc["Settings_DlgPiperExeTitle"],
            Filter = "Piper (piper.exe;*.onnx)|piper.exe;*.onnx|piper.exe|piper.exe|All (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            ApplyPickedPiperFile(dlg.FileName);
        }
    }

    [RelayCommand]
    private void ClearPiperExe()
    {
        PiperExecutablePath = string.Empty;
        SaveToSettings();
    }

    private void ApplyPickedPiperFile(string selectedPath)
    {
        var ext = Path.GetExtension(selectedPath);
        var dir = Path.GetDirectoryName(selectedPath);

        if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            PiperExecutablePath = selectedPath;
            if ((string.IsNullOrWhiteSpace(PiperVoiceModelPath) || !File.Exists(PiperVoiceModelPath)) && !string.IsNullOrEmpty(dir))
            {
                var foundOnnx = Directory.EnumerateFiles(dir, "*.onnx", SearchOption.TopDirectoryOnly).FirstOrDefault()
                                ?? Directory.EnumerateFiles(dir, "*.onnx", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(foundOnnx))
                {
                    PiperVoiceModelPath = foundOnnx;
                }
            }
        }
        else
        {
            PiperVoiceModelPath = selectedPath;
            if ((string.IsNullOrWhiteSpace(PiperExecutablePath) || !File.Exists(PiperExecutablePath)) && !string.IsNullOrEmpty(dir))
            {
                var sameDirExe = Path.Combine(dir, "piper.exe");
                var parentDir = Directory.GetParent(dir)?.FullName;
                var parentExe = parentDir is not null ? Path.Combine(parentDir, "piper.exe") : string.Empty;

                if (File.Exists(sameDirExe))
                {
                    PiperExecutablePath = sameDirExe;
                }
                else if (!string.IsNullOrEmpty(parentExe) && File.Exists(parentExe))
                {
                    PiperExecutablePath = parentExe;
                }
            }
        }

        SaveToSettings();
        StatusMessage = SpeechSynthesisService.GetTtsStatusSummary(_settingsService.Current, _loc);
    }

    [RelayCommand]
    private void BrowseSileroModel()
    {
        var dlg = new Win32OpenFileDialog
        {
            Title = _loc["Settings_DlgSileroTitle"],
            Filter = "Silero ONNX (*.onnx)|*.onnx|All (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            SileroModelPath = dlg.FileName;
            SaveToSettings();
        }
    }

    [RelayCommand]
    private void ClearSileroModel()
    {
        SileroModelPath = string.Empty;
        _speechService.UnloadSilero();
        SaveToSettings();
    }

    [RelayCommand]
    private void BrowseSileroVocab()
    {
        var dlg = new Win32OpenFileDialog
        {
            Title = _loc["Settings_DlgSileroVocabTitle"],
            Filter = "Vocab (*.json;*.txt)|*.json;*.txt|All (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            SileroVocabPath = dlg.FileName;
            SaveToSettings();
        }
    }

    [RelayCommand]
    private void ClearSileroVocab()
    {
        SileroVocabPath = string.Empty;
        SaveToSettings();
    }

    [RelayCommand]
    private async Task LoadAndTestSileroAsync()
    {
        if (IsBusy)
        {
            return;
        }

        TtsEngine = TtsEngineType.Silero;
        SaveToSettings();
        IsBusy = true;
        StatusMessage = _loc["Settings_StatusTestingVoice"];
        try
        {
            await _speechService.LoadSileroModelAsync(SileroModelPath, SileroVocabPath);
            await _speechService.TestEngineAsync(_loc["Settings_TestVoicePhrase"], _settingsService.Current);
            UpdateTtsStatus();
            StatusMessage = $"{_loc["Settings_StatusVoiceOk"]} ({TtsModelStatusText}).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"{_loc["Settings_StatusVoiceErr"]}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void BrowseOrpheusModel()
    {
        var dlg = new Win32OpenFileDialog
        {
            Title = _loc["Settings_DlgOrpheusModelTitle"],
            Filter = "GGUF (*.gguf)|*.gguf|All (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            OrpheusModelPath = dlg.FileName;
            var dir = Path.GetDirectoryName(dlg.FileName);
            if ((string.IsNullOrWhiteSpace(OrpheusSnacOnnxPath) || !File.Exists(OrpheusSnacOnnxPath)) && !string.IsNullOrEmpty(dir))
            {
                var snac = Directory.EnumerateFiles(dir, "*snac*.onnx", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(snac))
                {
                    OrpheusSnacOnnxPath = snac;
                }
            }
            SaveToSettings();
        }
    }

    [RelayCommand]
    private void ClearOrpheusModel()
    {
        OrpheusModelPath = string.Empty;
        SaveToSettings();
    }

    [RelayCommand]
    private void BrowseOrpheusSnac()
    {
        var dlg = new Win32OpenFileDialog
        {
            Title = _loc["Settings_DlgOrpheusSnacTitle"],
            Filter = "SNAC ONNX (*.onnx)|*.onnx|All (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            OrpheusSnacOnnxPath = dlg.FileName;
            SaveToSettings();
        }
    }

    [RelayCommand]
    private void ClearOrpheusSnac()
    {
        OrpheusSnacOnnxPath = string.Empty;
        SaveToSettings();
    }

    [RelayCommand]
    private async Task LoadOrpheusAsync()
    {
        if (IsBusy)
        {
            return;
        }

        TtsEngine = TtsEngineType.Orpheus3B;
        SaveToSettings();
        IsBusy = true;
        try
        {
            await _speechService.LoadOrpheusAsync(_settingsService.Current);
            UpdateTtsStatus();
            ApplyMemoryStatus(_aiService.RefreshMemorySnapshot(_settingsService.Current));
            StatusMessage = $"{_loc["Audio_OrpheusConnected"]}: {_speechService.LoadedOrpheusName}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"{_loc["Settings_StatusVoiceErr"]}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UnloadOrpheusAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _speechService.UnloadOrpheusAsync();
            UpdateTtsStatus();
            ApplyMemoryStatus(_aiService.RefreshMemorySnapshot(_settingsService.Current));
            StatusMessage = _loc["Settings_StatusModelUnloaded"];
        }
        catch
        {
            UpdateTtsStatus();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestOrpheusAsync()
    {
        if (IsBusy)
        {
            return;
        }

        TtsEngine = TtsEngineType.Orpheus3B;
        SaveToSettings();
        IsBusy = true;
        StatusMessage = _loc["Settings_StatusTestingVoice"];
        try
        {
            await _speechService.TestEngineAsync(_loc["Settings_TestVoicePhrase"], _settingsService.Current);
            UpdateTtsStatus();
            StatusMessage = $"{_loc["Settings_StatusVoiceOk"]} ({TtsModelStatusText}).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"{_loc["Settings_StatusVoiceErr"]}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestTtsVoiceAsync()
    {
        if (IsBusy)
        {
            return;
        }

        SaveToSettings();
        IsBusy = true;
        StatusMessage = _loc["Settings_StatusTestingVoice"];
        try
        {
            await _speechService.TestEngineAsync(_loc["Settings_TestVoicePhrase"], _settingsService.Current);
            UpdateTtsStatus();
            StatusMessage = $"{_loc["Settings_StatusVoiceOk"]} ({TtsModelStatusText}).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"{_loc["Settings_StatusVoiceErr"]}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LoadAudioModelAsync()
    {
        if (IsBusy)
        {
            return;
        }

        SaveToSettings();
        IsBusy = true;
        StatusMessage = _loc["Settings_StatusWhisperLoading"];
        try
        {
            await _audioService.LoadWhisperModelAsync(WhisperModelPath);
            UpdateAudioStatus();
            ApplyMemoryStatus(_aiService.RefreshMemorySnapshot(_settingsService.Current));
            StatusMessage = $"{_loc["Settings_StatusWhisperLoaded"]}: {_audioService.LoadedWhisperModelName}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"{_loc["Settings_StatusWhisperErr"]}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UnloadAudioModelAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _audioService.UnloadWhisperModelAsync();
            UpdateAudioStatus();
            ApplyMemoryStatus(_aiService.RefreshMemorySnapshot(_settingsService.Current));
            StatusMessage = _loc["Settings_StatusWhisperUnloaded"];
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LoadModelAsync()
    {
        if (IsBusy)
        {
            return;
        }

        SaveToSettings();
        IsBusy = true;
        try
        {
            var progress = new Progress<string>(msg => StatusMessage = msg);
            await _aiService.LoadModelAsync(_settingsService.Current, progress);

            ApplyMemoryStatus(_aiService.RefreshMemorySnapshot(_settingsService.Current));
            StatusMessage = _loc["Settings_StatusModelLoaded"];
        }
        catch (Exception ex)
        {
            StatusMessage = $"{_loc["Settings_StatusModelErr"]}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UnloadModelAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _aiService.UnloadModelAsync();
            ApplyMemoryStatus(_aiService.RefreshMemorySnapshot(_settingsService.Current));
            StatusMessage = _loc["Settings_StatusModelUnloaded"];
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshExternalModelsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        SaveToSettings();
        IsBusy = true;
        StatusMessage = _loc["Settings_StatusFetchingModels"];
        try
        {
            var models = await _aiService.GetAvailableModelsAsync(_settingsService.Current);
            AvailableExternalModels.Clear();
            foreach (var m in models)
            {
                AvailableExternalModels.Add(m);
            }

            if (models.Count > 0 && (string.IsNullOrWhiteSpace(ExternalModelName) || !models.Contains(ExternalModelName)))
            {
                ExternalModelName = models[0];
                AutoConfigureModelParameters(ExternalModelName);
            }
            else if (!string.IsNullOrWhiteSpace(ExternalModelName))
            {
                AutoConfigureModelParameters(ExternalModelName);
            }

            _aiService.RefreshMemorySnapshot(_settingsService.Current);
            StatusMessage = models.Count > 0
                ? $"{_loc["Settings_StatusModelsCount"]}: {models.Count}"
                : _loc["Settings_StatusModelsEmpty"];
        }
        catch (Exception ex)
        {
            StatusMessage = $"{_loc["Settings_StatusConnErr"]}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ApplyDefaultUrl()
    {
        BaseUrl = ProviderMode switch
        {
            AiProviderMode.LmStudio => "http://localhost:1234/v1",
            AiProviderMode.Ollama => "http://localhost:11434",
            AiProviderMode.LlamaServer => "http://localhost:8080/v1",
            _ => BaseUrl
        };
        SaveToSettings();
    }

    [RelayCommand]
    private void SaveSettings()
    {
        SaveToSettings();
        _aiService.RefreshMemorySnapshot(_settingsService.Current);
        StatusMessage = $"{_loc["Status_Saved"]} ({DateTime.Now:HH:mm:ss})";
    }
}