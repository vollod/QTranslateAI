using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using QTranslateAI.Models;
using QTranslateAI.Native;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using DrawingImaging = System.Drawing.Imaging;

namespace QTranslateAI.Services;

public sealed record OcrProcessResult(
    string RecognizedOriginal,
    string TranslatedText);

public sealed class OcrTranslationService
{
    private static readonly Regex ClosedThinkRegex = new(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CodeFenceRegex = new(@"`{3}[a-zA-Z0-9_-]*", RegexOptions.Compiled);
    private static readonly Regex TranslationMarkerLineRegex = new(@"(?:^|\n)\s*(?:\*{0,2})(?:Перевод|Translation|Ответ|Result)\s*(?:\*{0,2})\s*:\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LeadingLabelRegex = new(@"^(?:\*{0,2})(?:Перевод|Translation|Текст|Text|Original|Оригинал|Ответ)\s*(?:\*{0,2})\s*:\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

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

        var recognized = await RecognizeWithWindowsOcrAsync(pngBytes, sourceLanguage, upscaleIfSmall: false, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(recognized))
        {
            return new OcrProcessResult(
                string.Empty,
                "Windows.Media.Ocr не обнаружил текст на выделенном фрагменте. Попробуйте режим VLM.");
        }

        var translated = await TranslateExtractedTextAsync(
            recognized,
            sourceLanguage,
            targetLanguage,
            isGameOcr: false,
            preserveRegionTags: false,
            settings,
            ct).ConfigureAwait(false);

        return new OcrProcessResult(recognized.Trim(), translated);
    }

    public async Task<OcrProcessResult> ProcessMultipleRegionsAsync(
        IReadOnlyList<(int Index, byte[] PngBytes)> captures,
        LanguageOption sourceLanguage,
        LanguageOption targetLanguage,
        OcrRecognitionMode mode,
        string regionWord,
        AppSettings settings,
        CancellationToken ct)
    {
        if (captures.Count == 0)
        {
            return new OcrProcessResult(string.Empty, string.Empty);
        }

        if (mode == OcrRecognitionMode.VlmDirect)
        {
            var imageForVlm = captures.Count == 1
                ? captures[0].PngBytes
                : ScreenCaptureOverlay.StitchRegionsToPng(captures);

            var vlmPrompt = captures.Count == 1
                ? $"""
                  Read all dialogue/text shown in this game image (language: {sourceLanguage.DisplayName}) and translate it into {targetLanguage.DisplayName} concisely and naturally.
                  Do NOT output <think> or explanations. Reply strictly in this format:
                  [ORIGINAL]
                  extracted source text
                  [TRANSLATION]
                  translated text in {targetLanguage.DisplayName}
                  """
                : $"""
                  The image contains {captures.Count} screen regions labeled [1], [2], [3] (language: {sourceLanguage.DisplayName}).
                  Read visible text in each non-empty region and translate into {targetLanguage.DisplayName} naturally, keeping [1], [2], [3] labels.
                  Do NOT output <think> or explanations. Reply strictly in this format:
                  [ORIGINAL]
                  extracted source text with labels
                  [TRANSLATION]
                  translated text in {targetLanguage.DisplayName} with labels
                  """;

            var req = new AiChatRequest(
                SystemPrompt: $"You are a game OCR translator. Output ONLY [ORIGINAL] and [TRANSLATION] in {targetLanguage.DisplayName}. Never output <think>, reasoning, notes, or markdown.",
                History: [],
                UserPrompt: vlmPrompt,
                Images: [imageForVlm],
                OverrideTemperature: 0.05f,
                SuppressThinking: true);

            var raw = await _aiService.CompleteAsync(req, settings, ct).ConfigureAwait(false);
            return await FinalizeVlmResultAsync(
                raw,
                sourceLanguage,
                targetLanguage,
                isGameOcr: true,
                preserveRegionTags: captures.Count > 1,
                settings,
                ct).ConfigureAwait(false);
        }

        var parts = new List<(int Index, string Text)>();
        foreach (var (index, pngBytes) in captures)
        {
            ct.ThrowIfCancellationRequested();
            var text = await RecognizeWithWindowsOcrAsync(pngBytes, sourceLanguage, upscaleIfSmall: true, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text))
            {
                parts.Add((index, text.Trim()));
            }
        }

        if (parts.Count == 0)
        {
            return new OcrProcessResult(string.Empty, string.Empty);
        }

        var originalCombined = parts.Count == 1 && captures.Count == 1
            ? parts[0].Text
            : string.Join("\n", parts.Select(p => $"[{regionWord} {p.Index}] {p.Text}"));

        var promptInput = parts.Count == 1
            ? parts[0].Text
            : string.Join("\n\n", parts.Select(p => $"[{p.Index}] {p.Text}"));

        var translated = await TranslateExtractedTextAsync(
            promptInput,
            sourceLanguage,
            targetLanguage,
            isGameOcr: true,
            preserveRegionTags: parts.Count > 1,
            settings,
            ct).ConfigureAwait(false);

        return new OcrProcessResult(originalCombined.Trim(), translated);
    }

    private async Task<OcrProcessResult> ProcessWithVlmAsync(
        byte[] pngBytes,
        LanguageOption sourceLanguage,
        LanguageOption targetLanguage,
        AppSettings settings,
        CancellationToken ct)
    {
        var prompt = $"""
                      Read all text visible in this image verbatim (source language: {sourceLanguage.DisplayName}), keeping any filenames, numbers, Cyrillic or Latin words exact.
                      Then translate the extracted text into {targetLanguage.DisplayName}.
                      Do NOT output <think> or commentary. Reply strictly in this format:
                      [ORIGINAL]
                      exact recognized text
                      [TRANSLATION]
                      translation in {targetLanguage.DisplayName}
                      """;

        var req = new AiChatRequest(
            SystemPrompt: $"You are an accurate VLM-OCR scanner and translator. Output ONLY [ORIGINAL] and [TRANSLATION] in {targetLanguage.DisplayName}. Never output <think> or explanations.",
            History: [],
            UserPrompt: prompt,
            Images: [pngBytes],
            OverrideTemperature: 0.05f,
            SuppressThinking: true);

        var raw = await _aiService.CompleteAsync(req, settings, ct).ConfigureAwait(false);
        return await FinalizeVlmResultAsync(
            raw,
            sourceLanguage,
            targetLanguage,
            isGameOcr: false,
            preserveRegionTags: false,
            settings,
            ct).ConfigureAwait(false);
    }

    private async Task<OcrProcessResult> FinalizeVlmResultAsync(
        string raw,
        LanguageOption sourceLanguage,
        LanguageOption targetLanguage,
        bool isGameOcr,
        bool preserveRegionTags,
        AppSettings settings,
        CancellationToken ct)
    {
        var parsed = ParseVlmOcrResponse(raw);
        if (parsed.HasExplicitTranslation &&
            !string.IsNullOrWhiteSpace(parsed.Translated) &&
            !LooksUntranslated(parsed.Original, parsed.Translated, targetLanguage))
        {
            return new OcrProcessResult(parsed.Original, parsed.Translated);
        }

        // Если VLM-модель (например, 4B) просто распознала исходный текст без блока перевода —
        // сразу допереводим распознанный текст быстрым текстовым запросом через LLM.
        var candidateOriginal = !string.IsNullOrWhiteSpace(parsed.Original)
            ? parsed.Original
            : CleanOriginalText(raw);

        if (string.IsNullOrWhiteSpace(candidateOriginal))
        {
            return new OcrProcessResult(string.Empty, CleanTranslationOutput(raw));
        }

        if (IsLikelyTargetLanguageText(candidateOriginal, targetLanguage) &&
            !IsLikelySameLanguage(sourceLanguage, targetLanguage))
        {
            return new OcrProcessResult(string.Empty, CleanTranslationOutput(candidateOriginal));
        }

        var translated = await TranslateExtractedTextAsync(
            candidateOriginal,
            sourceLanguage,
            targetLanguage,
            isGameOcr,
            preserveRegionTags,
            settings,
            ct).ConfigureAwait(false);

        return new OcrProcessResult(candidateOriginal, translated);
    }

    private async Task<string> TranslateExtractedTextAsync(
        string sourceText,
        LanguageOption sourceLanguage,
        LanguageOption targetLanguage,
        bool isGameOcr,
        bool preserveRegionTags,
        AppSettings settings,
        CancellationToken ct)
    {
        var sysPrompt = isGameOcr
            ? (preserveRegionTags
                ? $"Ты переводчик видеоигр. Переведи все блоки ([1], [2], [3]) с языка '{sourceLanguage.DisplayName}' на язык '{targetLanguage.DisplayName}' естественно и лаконично, сохраняя метки [1], [2], [3]. Выведи ТОЛЬКО готовый перевод без тегов <think>, без рассуждений, без пояснений и без префиксов."
                : $"Ты переводчик видеоигр. Переведи текст с языка '{sourceLanguage.DisplayName}' на язык '{targetLanguage.DisplayName}' естественно и лаконично. Выведи ТОЛЬКО готовый перевод без тегов <think>, без рассуждений, без пояснений, без кавычек и без слова 'Перевод:'.")
            : $"Ты профессиональный переводчик. Переведи текст с языка '{sourceLanguage.DisplayName}' на язык '{targetLanguage.DisplayName}'. Сохраняй структуру абзацев и строк. Выведи ТОЛЬКО готовый перевод без тегов <think>, без рассуждений и без лишних комментариев.";

        var translateReq = new AiChatRequest(
            SystemPrompt: sysPrompt,
            History: [],
            UserPrompt: sourceText,
            OverrideTemperature: 0.1f,
            SuppressThinking: true);

        var translatedRaw = await _aiService.CompleteAsync(translateReq, settings, ct).ConfigureAwait(false);
        return CleanTranslationOutput(translatedRaw);
    }

    private static (string Original, string Translated, bool HasExplicitTranslation) ParseVlmOcrResponse(string raw)
    {
        var cleanedRaw = StripThinkBlocks(raw);
        string[] origMarkers = ["[ОРИГИНАЛ]", "[ORIGINAL]"];
        string[] transMarkers = ["[ПЕРЕВОД]", "[TRANSLATION]"];

        var (origIdx, origLen) = FindFirstMarker(cleanedRaw, origMarkers);
        var (transIdx, transLen) = FindFirstMarker(cleanedRaw, transMarkers);

        if (origIdx >= 0 && transIdx > origIdx)
        {
            var original = CleanOriginalText(cleanedRaw[(origIdx + origLen)..transIdx]);
            var translated = CleanTranslationOutput(cleanedRaw[(transIdx + transLen)..]);
            return (original, translated, !string.IsNullOrWhiteSpace(translated));
        }

        if (transIdx >= 0)
        {
            var before = origIdx >= 0 ? string.Empty : CleanOriginalText(cleanedRaw[..transIdx]);
            var translated = CleanTranslationOutput(cleanedRaw[(transIdx + transLen)..]);
            return (before, translated, !string.IsNullOrWhiteSpace(translated));
        }

        var lineTransMatch = TranslationMarkerLineRegex.Match(cleanedRaw);
        if (lineTransMatch.Success)
        {
            var before = CleanOriginalText(cleanedRaw[..lineTransMatch.Index]);
            var after = CleanTranslationOutput(cleanedRaw[(lineTransMatch.Index + lineTransMatch.Length)..]);
            return (before, after, !string.IsNullOrWhiteSpace(after));
        }

        var stripped = CleanOriginalText(cleanedRaw);
        return (stripped, string.Empty, false);
    }

    private static (int Index, int Length) FindFirstMarker(string text, string[] markers)
    {
        var bestIdx = -1;
        var bestLen = 0;
        foreach (var marker in markers)
        {
            var idx = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && (bestIdx < 0 || idx < bestIdx))
            {
                bestIdx = idx;
                bestLen = marker.Length;
            }
        }
        return (bestIdx, bestLen);
    }

    private static string StripThinkBlocks(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = ClosedThinkRegex.Replace(raw, string.Empty);

        // Если модель (например, Qwen3/3.8 через LM Studio) не закрыла <think>, но выдала в конце "Перевод: ..."
        var openIdx = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (openIdx >= 0)
        {
            var beforeThink = text[..openIdx].Trim();
            var tail = text[(openIdx + "<think>".Length)..];

            var matches = TranslationMarkerLineRegex.Matches(tail);
            if (matches.Count > 0)
            {
                var last = matches[^1];
                var extracted = tail[(last.Index + last.Length)..].Trim();
                text = string.IsNullOrEmpty(beforeThink)
                    ? extracted
                    : $"{beforeThink}\n{extracted}";
            }
            else if (!string.IsNullOrEmpty(beforeThink))
            {
                text = beforeThink;
            }
            else
            {
                text = tail.Replace("</think>", string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }

        text = text.Replace("<think>", string.Empty, StringComparison.OrdinalIgnoreCase)
                   .Replace("</think>", string.Empty, StringComparison.OrdinalIgnoreCase);
        return text.Trim();
    }

    private static string CleanOriginalText(string? raw)
    {
        var text = StripThinkBlocks(raw);
        text = CodeFenceRegex.Replace(text, " ").Replace("`", string.Empty, StringComparison.Ordinal).Trim();
        text = LeadingLabelRegex.Replace(text, string.Empty).Trim();
        text = TrimMatchingOuterQuotes(text);
        return text;
    }

    private static string CleanTranslationOutput(string? raw)
    {
        var text = StripThinkBlocks(raw);
        text = CodeFenceRegex.Replace(text, " ").Replace("`", string.Empty, StringComparison.Ordinal).Trim();

        // Если модель без <think> вывела "Текст: ... / Перевод: ..." — берём блок после последнего "Перевод:"
        var markerMatches = TranslationMarkerLineRegex.Matches(text);
        if (markerMatches.Count > 0)
        {
            var last = markerMatches[^1];
            var after = text[(last.Index + last.Length)..].Trim();
            if (!string.IsNullOrWhiteSpace(after))
            {
                text = after;
            }
        }

        text = LeadingLabelRegex.Replace(text, string.Empty).Trim();
        text = TrimMatchingOuterQuotes(text);
        return text;
    }

    private static string TrimMatchingOuterQuotes(string text)
    {
        if (text.Length < 2)
        {
            return text;
        }

        if ((text[0] == '"' && text[^1] == '"') ||
            (text[0] == '«' && text[^1] == '»') ||
            (text[0] == '“' && text[^1] == '”'))
        {
            var inner = text[1..^1].Trim();
            if (!inner.Contains(text[0]))
            {
                return inner;
            }
        }

        return text;
    }

    private static bool LooksUntranslated(string original, string translated, LanguageOption targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(translated))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(original) &&
            string.Equals(NormalizeForCompare(original), NormalizeForCompare(translated), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !IsLikelyTargetLanguageText(translated, targetLanguage);
    }

    private static bool IsLikelyTargetLanguageText(string text, LanguageOption targetLanguage)
    {
        var tag = targetLanguage.WinOcrTag.ToLowerInvariant();
        if (tag.StartsWith("ru"))
        {
            return CountScriptChars(text, ch => ch is >= '\u0400' and <= '\u04FF') > 0;
        }
        if (tag.StartsWith("zh"))
        {
            return CountScriptChars(text, ch => ch is >= '\u4E00' and <= '\u9FFF') > 0;
        }
        if (tag.StartsWith("ja"))
        {
            return CountScriptChars(text, ch => ch is (>= '\u3040' and <= '\u30FF') or (>= '\u4E00' and <= '\u9FFF')) > 0;
        }
        if (tag.StartsWith("ko"))
        {
            return CountScriptChars(text, ch => ch is >= '\uAC00' and <= '\uD7AF') > 0;
        }

        return true;
    }

    private static bool IsLikelySameLanguage(LanguageOption a, LanguageOption b)
        => string.Equals(a.WhisperCode, b.WhisperCode, StringComparison.OrdinalIgnoreCase);

    private static int CountScriptChars(string text, Func<char, bool> predicate)
    {
        var count = 0;
        foreach (var ch in text)
        {
            if (predicate(ch))
            {
                count++;
            }
        }
        return count;
    }

    private static string NormalizeForCompare(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }
        return sb.ToString();
    }

    private static async Task<string> RecognizeWithWindowsOcrAsync(
        byte[] pngBytes,
        LanguageOption sourceLanguage,
        bool upscaleIfSmall,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var inputBytes = upscaleIfSmall ? UpscaleSmallCropIfNeeded(pngBytes) : pngBytes;

        using var ms = new MemoryStream(inputBytes);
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

    private static byte[] UpscaleSmallCropIfNeeded(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes);
        using var src = new Drawing.Bitmap(ms);
        if (src.Height >= 220 && src.Width >= 400)
        {
            return pngBytes;
        }

        var newW = Math.Clamp(src.Width * 2, 1, 3840);
        var newH = Math.Clamp(src.Height * 2, 1, 2160);
        using var scaled = new Drawing.Bitmap(newW, newH, DrawingImaging.PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(scaled))
        {
            g.InterpolationMode = Drawing2D.InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = Drawing2D.SmoothingMode.HighQuality;
            g.DrawImage(src, 0, 0, newW, newH);
        }

        using var outMs = new MemoryStream();
        scaled.Save(outMs, DrawingImaging.ImageFormat.Png);
        return outMs.ToArray();
    }
}