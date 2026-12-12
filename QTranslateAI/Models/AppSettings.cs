using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QTranslateAI.Models;

public sealed class ScreenRegion
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    [JsonIgnore]
    public bool IsValid => Width >= 6 && Height >= 6;

    public string ToShortLabel() => $"{Width}×{Height} ({X},{Y})";
}

public sealed class AppSettings
{
    public string UiLanguage { get; set; } = "ru";
    public AiProviderMode ProviderMode { get; set; } = AiProviderMode.LocalLLamaSharp;

    // Локальный режим LLamaSharp
    public string ModelPath { get; set; } = string.Empty;
    public string MmprojPath { get; set; } = string.Empty;
    public LlamaBackendType LlamaBackend { get; set; } = LlamaBackendType.Cuda12;
    public int GpuLayerCount { get; set; } = -1;
    public int ContextSize { get; set; } = 4096;
    public float Temperature { get; set; } = 0.3f;
    public float TopP { get; set; } = 0.9f;
    public float RepeatPenalty { get; set; } = 1.1f;
    public int TopK { get; set; } = 40;
    public int MaxTokens { get; set; } = 1024;
    public int BatchSize { get; set; } = 512;
    public bool FlashAttention { get; set; } = false;
    public bool IsAudioModelProfile { get; set; } = false;

    // Внешний сервер (LM Studio / Ollama / llama-server)
    public string LmStudioBaseUrl { get; set; } = "http://localhost:1234/v1";
    public string OllamaBaseUrl { get; set; } = "http://localhost:11434";
    public string LlamaServerBaseUrl { get; set; } = "http://localhost:8080/v1";
    public string ExternalModelName { get; set; } = string.Empty;
    public ExternalImageFormat ExternalImageFormat { get; set; } = ExternalImageFormat.OpenAiVisionBase64;
    public string ExternalApiKey { get; set; } = string.Empty;

    // Настройки OCR и игрового OCR по областям (1–3 зоны)
    public string OcrSourceLanguage { get; set; } = "Английский";
    public string OcrTargetLanguage { get; set; } = "Русский";
    public OcrRecognitionMode OcrMode { get; set; } = OcrRecognitionMode.HybridWindowsOcr;

    public int GameOcrRegionCount { get; set; } = 1;
    public ScreenRegion? GameOcrRegion1 { get; set; }
    public ScreenRegion? GameOcrRegion2 { get; set; }
    public ScreenRegion? GameOcrRegion3 { get; set; }
    public string GameOcrHotkey { get; set; } = "F8";
    public bool GameOcrShowOverlay { get; set; } = true;
    public bool GameOcrSpeakResult { get; set; } = false;
    public int GameOcrOverlayWidth { get; set; } = 780;
    public int GameOcrOverlayFontSize { get; set; } = 16;
    public int GameOcrOverlayDurationSec { get; set; } = 11;
    public bool GameOcrOverlayShowOriginal { get; set; } = true;
    public bool GameOcrOverlayAtBottom { get; set; } = false;
    public double? GameOcrOverlayLeft { get; set; }
    public double? GameOcrOverlayTop { get; set; }
    public string GameOcrSourceLanguage { get; set; } = "Английский";
    public OcrRecognitionMode GameOcrMode { get; set; } = OcrRecognitionMode.HybridWindowsOcr;

    // Настройки аудио и речи
    public SpeechPipelineMode SpeechPipelineMode { get; set; } = SpeechPipelineMode.ClassicThreeStage;
    public AudioCaptureSourceType AudioSourceType { get; set; } = AudioCaptureSourceType.SystemLoopback;
    public int MicrophoneDeviceIndex { get; set; } = 0;
    public int OutputDeviceIndex { get; set; } = -1;
    public string WhisperModelPath { get; set; } = string.Empty;
    public string SpeechSourceLanguageCode { get; set; } = "auto";
    public string SpeechTargetLanguage { get; set; } = "Русский";

    // Движок озвучки (Piper / Silero / Orpheus-3B-TTS)
    public TtsEngineType TtsEngine { get; set; } = TtsEngineType.Piper;
    public string PiperExecutablePath { get; set; } = string.Empty;
    public string PiperVoiceModelPath { get; set; } = string.Empty;

    // Silero TTS (ONNX CPU)
    public string SileroModelPath { get; set; } = string.Empty;
    public string SileroVocabPath { get; set; } = string.Empty;
    public string SileroSpeaker { get; set; } = "xenia";
    public int SileroSampleRate { get; set; } = 48000;

    // Orpheus-3B-TTS (GGUF + SNAC ONNX)
    public bool OrpheusUseExternalApi { get; set; } = false;
    public string OrpheusModelPath { get; set; } = string.Empty;
    public string OrpheusSnacOnnxPath { get; set; } = string.Empty;
    public string OrpheusSpeaker { get; set; } = "tara";
    public string OrpheusLanguage { get; set; } = "ru";
    public int OrpheusGpuLayerCount { get; set; } = -1;
    public string OrpheusExternalBaseUrl { get; set; } = "http://localhost:1234/v1";
    public string OrpheusExternalModelName { get; set; } = string.Empty;

    public bool EnableTtsOutput { get; set; } = true;
    public float TtsSpeed { get; set; } = 1.0f;
    public float TtsVolume { get; set; } = 1.2f;
    public bool AutoDucking { get; set; } = true;

    public ScreenRegion? GetGameOcrRegion(int index) => index switch
    {
        1 => GameOcrRegion1,
        2 => GameOcrRegion2,
        3 => GameOcrRegion3,
        _ => null
    };

    public void SetGameOcrRegion(int index, ScreenRegion? region)
    {
        switch (index)
        {
            case 1: GameOcrRegion1 = region; break;
            case 2: GameOcrRegion2 = region; break;
            case 3: GameOcrRegion3 = region; break;
        }
    }

    public void SanitizeDefaults()
    {
        if (ContextSize <= 0) ContextSize = 4096;
        if (MaxTokens <= 0) MaxTokens = 1024;
        if (BatchSize <= 0) BatchSize = 512;
        if (TopK <= 0) TopK = 40;
        if (float.IsNaN(Temperature) || float.IsInfinity(Temperature) || Temperature <= 0f) Temperature = 0.3f;
        if (float.IsNaN(TopP) || float.IsInfinity(TopP) || TopP <= 0f || TopP > 1f) TopP = 0.9f;
        if (float.IsNaN(RepeatPenalty) || float.IsInfinity(RepeatPenalty) || RepeatPenalty <= 0f) RepeatPenalty = 1.1f;
        if (SileroSampleRate is not (24000 or 48000)) SileroSampleRate = 48000;
        if (string.IsNullOrWhiteSpace(SileroSpeaker)) SileroSpeaker = "xenia";
        if (string.IsNullOrWhiteSpace(OrpheusSpeaker)) OrpheusSpeaker = "tara";
        if (string.IsNullOrWhiteSpace(OrpheusLanguage)) OrpheusLanguage = "ru";
        if (string.IsNullOrWhiteSpace(OrpheusExternalBaseUrl)) OrpheusExternalBaseUrl = "http://localhost:1234/v1";
        if (TtsSpeed <= 0f || float.IsNaN(TtsSpeed)) TtsSpeed = 1.0f;
        if (TtsVolume < 0f || float.IsNaN(TtsVolume)) TtsVolume = 1.2f;
        GameOcrRegionCount = Math.Clamp(GameOcrRegionCount, 1, 3);
        if (string.IsNullOrWhiteSpace(GameOcrHotkey)) GameOcrHotkey = "F8";
        if (string.IsNullOrWhiteSpace(GameOcrSourceLanguage)) GameOcrSourceLanguage = "Английский";
        GameOcrOverlayWidth = Math.Clamp(GameOcrOverlayWidth <= 0 ? 780 : GameOcrOverlayWidth, 420, 1600);
        GameOcrOverlayFontSize = Math.Clamp(GameOcrOverlayFontSize <= 0 ? 16 : GameOcrOverlayFontSize, 11, 32);
        GameOcrOverlayDurationSec = Math.Clamp(GameOcrOverlayDurationSec <= 0 ? 11 : GameOcrOverlayDurationSec, 2, 60);
    }

    public string GetActiveBaseUrl() => ProviderMode switch
    {
        AiProviderMode.LmStudio => LmStudioBaseUrl,
        AiProviderMode.Ollama => OllamaBaseUrl,
        AiProviderMode.LlamaServer => LlamaServerBaseUrl,
        _ => LmStudioBaseUrl
    };

    public void SetActiveBaseUrl(string url)
    {
        switch (ProviderMode)
        {
            case AiProviderMode.LmStudio:
                LmStudioBaseUrl = url;
                break;
            case AiProviderMode.Ollama:
                OllamaBaseUrl = url;
                break;
            case AiProviderMode.LlamaServer:
                LlamaServerBaseUrl = url;
                break;
        }
    }
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _settingsPath;

    public event EventHandler? SettingsSaved;

    public AppSettings Current { get; private set; }

    public SettingsService()
    {
        var appDir = AppContext.BaseDirectory;
        _settingsPath = Path.Combine(appDir, "user_settings.json");
        Current = LoadInternal();
    }

    private AppSettings LoadInternal()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    loaded.SanitizeDefaults();
                    return loaded;
                }
            }
        }
        catch
        {
            // При повреждении конфигурации возвращаем значения по умолчанию
        }

        var defaults = new AppSettings();
        defaults.SanitizeDefaults();
        return defaults;
    }

    public void Save()
    {
        Current.SanitizeDefaults();
        var json = JsonSerializer.Serialize(Current, JsonOptions);
        File.WriteAllText(_settingsPath, json);
        SettingsSaved?.Invoke(this, EventArgs.Empty);
    }
}