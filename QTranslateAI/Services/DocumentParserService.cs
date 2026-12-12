using System.IO;
using System.Text;
using System.Windows.Media.Imaging;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using QTranslateAI.Models;
using UglyToad.PdfPig;

namespace QTranslateAI.Services;

public sealed class DocumentParserService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".csv", ".cs", ".xml", ".xaml", ".yaml", ".yml", ".log"
    };

    public bool IsSupportedFile(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return ImageExtensions.Contains(ext) ||
               TextExtensions.Contains(ext) ||
               ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".docx", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsImageFile(string filePath)
        => ImageExtensions.Contains(Path.GetExtension(filePath));

    public async Task<PendingAttachment> ParseFileAsync(string filePath, CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("Файл не найден.", filePath);
        }

        var fileName = Path.GetFileName(filePath);
        var ext = Path.GetExtension(filePath);

        if (ImageExtensions.Contains(ext))
        {
            var pngBytes = await Task.Run(() => NormalizeImageToPngBytes(filePath), ct).ConfigureAwait(false);
            return new PendingAttachment
            {
                Kind = AttachmentKind.Image,
                FileName = fileName,
                MimeType = "image/png",
                ImageBytes = pngBytes
            };
        }

        var extractedText = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            if (TextExtensions.Contains(ext))
            {
                return File.ReadAllText(filePath, Encoding.UTF8);
            }

            if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                return ExtractPdfText(filePath, ct);
            }

            if (ext.Equals(".docx", StringComparison.OrdinalIgnoreCase))
            {
                return ExtractDocxText(filePath);
            }

            throw new NotSupportedException($"Формат файла '{ext}' не поддерживается.");
        }, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(extractedText))
        {
            extractedText = "[Документ не содержит извлекаемого текстового слоя — возможно, это скан. Сделайте скриншот страницы и отправьте как изображение.]";
        }

        const int maxChars = 40000;
        if (extractedText.Length > maxChars)
        {
            extractedText = extractedText[..maxChars] + "\n\n[... текст документа усечён до 40 000 символов ...]";
        }

        return new PendingAttachment
        {
            Kind = AttachmentKind.Document,
            FileName = fileName,
            ExtractedText = extractedText
        };
    }

    public static byte[] BitmapSourceToPngBytes(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static byte[] NormalizeImageToPngBytes(string filePath)
    {
        var raw = File.ReadAllBytes(filePath);
        if (Path.GetExtension(filePath).Equals(".png", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }

        var decoder = BitmapDecoder.Create(
            new MemoryStream(raw),
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);

        var frame = decoder.Frames[0];
        return BitmapSourceToPngBytes(frame);
    }

    private static string ExtractPdfText(string filePath, CancellationToken ct)
    {
        var sb = new StringBuilder();
        using var pdf = PdfDocument.Open(filePath);
        foreach (var page in pdf.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(page.Text))
            {
                sb.AppendLine($"--- Стр. {page.Number} ---");
                sb.AppendLine(page.Text);
                sb.AppendLine();
            }
        }

        return sb.ToString().Trim();
    }

    private static string ExtractDocxText(string filePath)
    {
        var sb = new StringBuilder();
        using var doc = WordprocessingDocument.Open(filePath, false);
        var body = doc.MainDocumentPart?.Document.Body;
        if (body is null)
        {
            return string.Empty;
        }

        foreach (var para in body.Descendants<Paragraph>())
        {
            var line = para.InnerText;
            if (!string.IsNullOrWhiteSpace(line))
            {
                sb.AppendLine(line);
            }
        }

        return sb.ToString().Trim();
    }

    public async Task SaveTextAsync(string filePath, string content, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(filePath);
        if (ext.Equals(".docx", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = WordprocessingDocument.Create(
                    filePath,
                    DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
                var mainPart = doc.AddMainDocumentPart();
                var body = new Body();
                var normalized = (content ?? string.Empty).Replace("\r\n", "\n");
                foreach (var line in normalized.Split('\n'))
                {
                    ct.ThrowIfCancellationRequested();
                    var run = new Run(new Text(line)
                    {
                        Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve
                    });
                    body.AppendChild(new Paragraph(run));
                }
                mainPart.Document = new Document(body);
                mainPart.Document.Save();
            }, ct).ConfigureAwait(false);
            return;
        }

        await File.WriteAllTextAsync(
            filePath,
            content ?? string.Empty,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            ct).ConfigureAwait(false);
    }
}