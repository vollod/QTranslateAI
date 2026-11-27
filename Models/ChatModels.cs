using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace QTranslateAI.Models;

public enum AttachmentKind
{
    Image,
    Document
}

public sealed class PendingAttachment
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required AttachmentKind Kind { get; init; }
    public required string FileName { get; init; }
    public string? MimeType { get; init; }
    public byte[]? ImageBytes { get; init; }
    public string? ExtractedText { get; init; }
    public string SummaryLabel => Kind == AttachmentKind.Image
        ? $"{Services.LocalizationService.Instance["Chat_SummaryImage"]}: {FileName} ({(ImageBytes?.Length ?? 0) / 1024} KB)"
        : $"{Services.LocalizationService.Instance["Chat_SummaryDoc"]}: {FileName} ({ExtractedText?.Length ?? 0})";
}

public partial class ChatMessageItem : ObservableObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Role { get; init; } // "user" | "assistant"
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public bool IsUser => Role == "user";
    public bool IsAssistant => Role == "assistant";

    [ObservableProperty]
    private string _content = string.Empty;

    [ObservableProperty]
    private bool _isStreaming;

    public ObservableCollection<string> AttachmentLabels { get; } = [];
    public byte[]? PreviewImageBytes { get; init; }
}

public sealed record SubtitleItem(
    string TimeLabel,
    string SourceText,
    string TranslatedText)
{
    public string FormattedLine => $"[{TimeLabel}] {SourceText} -> {TranslatedText}";
}