using System.IO;
using System.Text;
using QTranslateAI.Models;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace QTranslateAI.Services;

public sealed record OcrProcessResult(
    string RecognizedOriginal,
    string TranslatedText);

public sealed class OcrTranslationService
{
    private readonly IAiInferenceService _aiService;

    public OcrTranslationService(IAiInferenceService aiService)
    {
        _aiService = aiService;
    }

    public async Task<OcrProcessResult> ProcessImageAsync(
        byte[] pngBytes,
        LanguageOption sourceLanguage,
        LanguageOption targetLanguage,
        OcrRecognitionMode mode,
        AppSettings settings,
        CancellationToken ct)
    {
        if (mode == OcrRecognitionMode.VlmDirect)
        {
            return await ProcessWithVlmAsync(pngBytes, sourceLanguage, targetLanguage, settings, ct).ConfigureAwait(false);
        }

        var recognized = await RecognizeWithWindowsOcrAsync(pngBytes, sourceLanguage, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(recognized))
        {
            return new OcrProcessResult(
                string.Empty,
                "Windows.Media.Ocr не обнаружил текст на выделенном фрагменте. Попробуйте режим VLM.");
        }

        var translateReq = new AiChatRequest(
            SystemPrompt: $"Ты профессиональный переводчик. Переведи текст с языка '{sourceLanguage.DisplayName}' на язык '{targetLanguage.DisplayName}'. Сохраняй структуру абзацев и строк. Выведи только перевод без лишних комментариев.",
            History: [],
            UserPrompt: recognized);

        var translated = await _aiService.CompleteAsync(translateReq, settings, ct).ConfigureAwait(false);
        return new OcrProcessResult(recognized, translated);
    }

    private async Task<OcrProcessResult> ProcessWithVlmAsync(
        byte[] pngBytes,
        LanguageOption sourceLanguage,
        LanguageOption targetLanguage,
        AppSettings settings,
        CancellationToken ct)
    {
        var prompt = $"""
                      Внимательно прочитай весь текст, который реально виден на изображении (основной язык: {sourceLanguage.DisplayName}, но сохраняй любые русские, английские слова, пути к файлам и числа точно символ в символ, не заменяй кириллицу на похожую латиницу и не выдумывай отсутствующие строки).
                      Затем переведи распознанный текст на {targetLanguage.DisplayName} с сохранением структуры.
                      Верни ответ строго в следующем формате:
                      [ОРИГИНАЛ]
                      <точно распознанный текст>
                      [ПЕРЕВОД]
                      <переведённый текст>
                      """;

        var req = new AiChatRequest(
            SystemPrompt: "Ты точный VLM-OCR сканер и переводчик интерфейсов, логов и документов. Всегда переписывай видимый текст буквально, без искажения алфавита.",
            History: [],
            UserPrompt: prompt,
            Images: [pngBytes],
            OverrideTemperature: 0.05f);

        var raw = await _aiService.CompleteAsync(req, settings, ct).ConfigureAwait(false);
        return ParseVlmOcrResponse(raw);
    }

    private static OcrProcessResult ParseVlmOcrResponse(string raw)
    {
        const string origMarker = "[ОРИГИНАЛ]";
        const string transMarker = "[ПЕРЕВОД]";

        var origIdx = raw.IndexOf(origMarker, StringComparison.OrdinalIgnoreCase);
        var transIdx = raw.IndexOf(transMarker, StringComparison.OrdinalIgnoreCase);

        if (origIdx >= 0 && transIdx > origIdx)
        {
            var original = raw[(origIdx + origMarker.Length)..transIdx].Trim();
            var translated = raw[(transIdx + transMarker.Length)..].Trim();
            return new OcrProcessResult(original, translated);
        }

        return new OcrProcessResult("(VLM прямой перевод)", raw.Trim());
    }

    private static async Task<string> RecognizeWithWindowsOcrAsync(
        byte[] pngBytes,
        LanguageOption sourceLanguage,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var ms = new MemoryStream(pngBytes);
        using var ras = ms.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(ras);
        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied);

        OcrEngine? engine = null;
        if (!string.IsNullOrWhiteSpace(sourceLanguage.WinOcrTag))
        {
            var lang = new Language(sourceLanguage.WinOcrTag);
            if (OcrEngine.IsLanguageSupported(lang))
            {
                engine = OcrEngine.TryCreateFromLanguage(lang);
            }
        }

        engine ??= OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null)
        {
            throw new InvalidOperationException(
                $"В Windows не найден языковой пакет OCR для '{sourceLanguage.DisplayName}'. Установите пакет в параметрах Windows или переключитесь на режим VLM.");
        }

        var result = await engine.RecognizeAsync(softwareBitmap);
        var sb = new StringBuilder();
        foreach (var line in result.Lines)
        {
            sb.AppendLine(line.Text);
        }

        return sb.ToString().Trim();
    }
}