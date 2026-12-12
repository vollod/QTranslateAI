using System.ComponentModel;

namespace QTranslateAI.Models;

public enum AppTab
{
    Chat,
    Ocr,
    Speech,
    ModelSettings
}

public enum AiProviderMode
{
    LocalLLamaSharp,
    LmStudio,
    Ollama,
    LlamaServer
}

public enum LlamaBackendType
{
    Cuda12,
    Cpu
}

public enum ExternalImageFormat
{
    OpenAiVisionBase64,
    OllamaNativeImages
}

public enum OcrRecognitionMode
{
    VlmDirect,
    HybridWindowsOcr
}

public enum AudioCaptureSourceType
{
    SystemLoopback,
    Microphone
}

public enum TtsEngineType
{
    Piper,
    Silero,
    Orpheus3B
}

public enum SpeechPipelineMode
{
    ClassicThreeStage,
    DirectAudioLlm
}

public sealed class LanguageOption : INotifyPropertyChanged
{
    public string DisplayName { get; }
    public string WinOcrTag { get; }
    public string WhisperCode { get; }
    public string LocalizationKey { get; }

    public string LocalizedName => Services.LocalizationService.Instance[LocalizationKey];

    public event PropertyChangedEventHandler? PropertyChanged;

    public LanguageOption(string displayName, string winOcrTag, string whisperCode, string localizationKey)
    {
        DisplayName = displayName;
        WinOcrTag = winOcrTag;
        WhisperCode = whisperCode;
        LocalizationKey = localizationKey;

        Services.LocalizationService.Instance.LanguageChanged += (_, _) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LocalizedName)));
    }

    public override string ToString() => LocalizedName;
}

public static class LanguageCatalog
{
    public static IReadOnlyList<LanguageOption> OcrLanguages { get; } =
    [
        new("Русский", "ru", "ru", "Lang_ru"),
        new("Английский", "en-US", "en", "Lang_en"),
        new("Китайский (упрощ.)", "zh-Hans-CN", "zh", "Lang_zh_Hans"),
        new("Китайский (трад.)", "zh-Hant-TW", "zh", "Lang_zh_Hant"),
        new("Корейский", "ko", "ko", "Lang_ko"),
        new("Японский", "ja", "ja", "Lang_ja"),
        new("Немецкий", "de", "de", "Lang_de"),
        new("Французский", "fr", "fr", "Lang_fr"),
        new("Испанский", "es", "es", "Lang_es")
    ];

    public static IReadOnlyList<LanguageOption> SpeechSourceLanguages { get; } =
    [
        new("Автоопределение (Auto)", "auto", "auto", "Lang_auto"),
        new("Английский (EN)", "en-US", "en", "Lang_stt_en"),
        new("Русский (RU)", "ru", "ru", "Lang_stt_ru"),
        new("Китайский (ZH)", "zh-Hans-CN", "zh", "Lang_stt_zh"),
        new("Корейский (KO)", "ko", "ko", "Lang_stt_ko"),
        new("Японский (JA)", "ja", "ja", "Lang_stt_ja")
    ];
}