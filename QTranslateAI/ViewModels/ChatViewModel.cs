using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QTranslateAI.Models;
using QTranslateAI.Services;
using Win32OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Win32SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using WpfApplication = System.Windows.Application;
using WpfClipboard = System.Windows.Clipboard;

namespace QTranslateAI.ViewModels;

public partial class ChatViewModel : ObservableObject
{
    private readonly IAiInferenceService _aiService;
    private readonly DocumentParserService _docParser;
    private readonly SettingsService _settingsService;
    private readonly LocalizationService _loc;
    private CancellationTokenSource? _streamCts;

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private bool _isGenerating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorBanner))]
    private string _errorBanner = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusBanner))]
    private string _statusBanner = string.Empty;

    [ObservableProperty]
    private PendingAttachment? _pendingImage;

    public ObservableCollection<ChatMessageItem> Messages { get; } = [];
    public ObservableCollection<PendingAttachment> PendingDocuments { get; } = [];

    public bool HasPendingImage => PendingImage is not null;
    public bool HasPendingDocuments => PendingDocuments.Count > 0;
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);
    public bool HasStatusBanner => !string.IsNullOrWhiteSpace(StatusBanner);

    public ChatViewModel(
        IAiInferenceService aiService,
        DocumentParserService docParser,
        SettingsService settingsService,
        LocalizationService loc)
    {
        _aiService = aiService;
        _docParser = docParser;
        _settingsService = settingsService;
        _loc = loc;
    }

    partial void OnPendingImageChanged(PendingAttachment? value)
    {
        OnPropertyChanged(nameof(HasPendingImage));
    }

    [RelayCommand]
    private async Task AttachImageAsync()
    {
        var dlg = new Win32OpenFileDialog
        {
            Title = _loc["Chat_DlgImageTitle"],
            Filter = "Images (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp"
        };

        if (dlg.ShowDialog() == true)
        {
            await AttachFileFromPathAsync(dlg.FileName);
        }
    }

    [RelayCommand]
    private async Task AttachDocumentAsync()
    {
        var dlg = new Win32OpenFileDialog
        {
            Title = _loc["Chat_DlgDocTitle"],
            Filter = "Documents (*.txt;*.md;*.pdf;*.docx;*.cs;*.json;*.csv)|*.txt;*.md;*.pdf;*.docx;*.cs;*.json;*.csv|All (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            await AttachFileFromPathAsync(dlg.FileName);
        }
    }

    public async Task AttachFileFromPathAsync(string filePath)
    {
        ErrorBanner = string.Empty;
        StatusBanner = string.Empty;
        try
        {
            var attachment = await _docParser.ParseFileAsync(filePath);
            if (attachment.Kind == AttachmentKind.Image)
            {
                PendingImage = attachment;
            }
            else
            {
                PendingDocuments.Add(attachment);
                OnPropertyChanged(nameof(HasPendingDocuments));
            }
        }
        catch (Exception ex)
        {
            ErrorBanner = $"{_loc["Chat_AttachErr"]}: {ex.Message}";
        }
    }

    public bool TryAttachClipboardImage()
    {
        if (!WpfClipboard.ContainsImage())
        {
            return false;
        }

        BitmapSource? img = WpfClipboard.GetImage();
        if (img is null)
        {
            return false;
        }

        var pngBytes = DocumentParserService.BitmapSourceToPngBytes(img);
        PendingImage = new PendingAttachment
        {
            Kind = AttachmentKind.Image,
            FileName = $"clipboard_{DateTime.Now:HHmmss}.png",
            MimeType = "image/png",
            ImageBytes = pngBytes
        };

        return true;
    }

    [RelayCommand]
    private void RemovePendingImage()
    {
        PendingImage = null;
    }

    [RelayCommand]
    private void RemovePendingDocument(Guid attachmentId)
    {
        var target = PendingDocuments.FirstOrDefault(d => d.Id == attachmentId);
        if (target is not null)
        {
            PendingDocuments.Remove(target);
            OnPropertyChanged(nameof(HasPendingDocuments));
        }
    }

    [RelayCommand]
    private async Task SendMessageAsync()
    {
        if (IsGenerating)
        {
            return;
        }

        var promptText = InputText.Trim();
        if (string.IsNullOrEmpty(promptText) && PendingImage is null && PendingDocuments.Count == 0)
        {
            return;
        }

        ErrorBanner = string.Empty;
        StatusBanner = string.Empty;
        var imageAttachment = PendingImage;
        var docs = PendingDocuments.ToList();

        var fullUserPrompt = BuildUserPromptWithDocs(promptText, docs);
        var displayUserMsg = new ChatMessageItem
        {
            Role = "user",
            Content = string.IsNullOrEmpty(promptText) ? _loc["Chat_AttachmentsTag"] : promptText,
            PreviewImageBytes = imageAttachment?.ImageBytes
        };

        foreach (var d in docs)
        {
            displayUserMsg.AttachmentLabels.Add(d.SummaryLabel);
        }

        // Формируем историю до добавления текущего вопроса
        var history = Messages
            .TakeLast(10)
            .Select(m => new AiChatTurn(m.Role, m.Content))
            .ToList();

        Messages.Add(displayUserMsg);
        InputText = string.Empty;
        PendingImage = null;
        PendingDocuments.Clear();
        OnPropertyChanged(nameof(HasPendingDocuments));

        var assistantMsg = new ChatMessageItem
        {
            Role = "assistant",
            Content = string.Empty,
            IsStreaming = true
        };
        Messages.Add(assistantMsg);

        IsGenerating = true;
        _streamCts = new CancellationTokenSource();

        try
        {
            var req = new AiChatRequest(
                SystemPrompt: "Ты умный мультимодальный ассистент-переводчик QTranslate AI. Отвечай чётко, используй Markdown при необходимости.",
                History: history,
                UserPrompt: fullUserPrompt,
                Images: imageAttachment?.ImageBytes is not null ? [imageAttachment.ImageBytes] : null);

            var acc = new StringBuilder();
            await foreach (var token in _aiService.StreamChatAsync(req, _settingsService.Current, _streamCts.Token))
            {
                acc.Append(token);
                var snapshot = acc.ToString();
                WpfApplication.Current?.Dispatcher.Invoke(() => assistantMsg.Content = snapshot);
            }
        }
        catch (OperationCanceledException)
        {
            WpfApplication.Current?.Dispatcher.Invoke(() =>
            {
                assistantMsg.Content += $"\n\n{_loc["Chat_GenStopped"]}";
            });
        }
        catch (Exception ex)
        {
            WpfApplication.Current?.Dispatcher.Invoke(() =>
            {
                ErrorBanner = ex.Message;
                if (string.IsNullOrWhiteSpace(assistantMsg.Content))
                {
                    assistantMsg.Content = $"{_loc["Chat_ErrorPrefix"]}: {ex.Message}";
                }
            });
        }
        finally
        {
            WpfApplication.Current?.Dispatcher.Invoke(() =>
            {
                assistantMsg.IsStreaming = false;
                IsGenerating = false;
            });
            _streamCts?.Dispose();
            _streamCts = null;
        }
    }

    [RelayCommand]
    private void StopGeneration()
    {
        _streamCts?.Cancel();
    }

    [RelayCommand]
    private void CopyMessage(ChatMessageItem? item)
    {
        if (item is not null && !string.IsNullOrEmpty(item.Content))
        {
            SetClipboardTextSafe(item.Content);
        }
    }

    [RelayCommand]
    private async Task SaveMessageAsync(ChatMessageItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Content))
        {
            return;
        }

        await SaveContentWithDialogAsync(
            item.Content,
            $"translation_{DateTime.Now:yyyyMMdd_HHmmss}");
    }

    [RelayCommand]
    private void CopyErrorBanner()
    {
        if (!string.IsNullOrWhiteSpace(ErrorBanner))
        {
            SetClipboardTextSafe(ErrorBanner);
        }
    }

    [RelayCommand]
    private void DismissErrorBanner()
    {
        ErrorBanner = string.Empty;
    }

    [RelayCommand]
    private void DismissStatusBanner()
    {
        StatusBanner = string.Empty;
    }

    [RelayCommand]
    private void CopyAllChat()
    {
        var fullText = BuildFullChatText();
        if (!string.IsNullOrEmpty(fullText))
        {
            SetClipboardTextSafe(fullText);
        }
    }

    [RelayCommand]
    private async Task SaveAllChatAsync()
    {
        var fullText = BuildFullChatText();
        if (string.IsNullOrWhiteSpace(fullText))
        {
            return;
        }

        await SaveContentWithDialogAsync(
            fullText,
            $"chat_translation_{DateTime.Now:yyyyMMdd_HHmmss}");
    }

    private string BuildFullChatText()
    {
        var sb = new StringBuilder();
        foreach (var msg in Messages)
        {
            if (string.IsNullOrWhiteSpace(msg.Content))
            {
                continue;
            }

            sb.AppendLine(msg.IsUser ? _loc["Chat_CopyUserHeader"] : _loc["Chat_CopyAssistantHeader"]);
            sb.AppendLine(msg.Content);
            sb.AppendLine();
        }

        if (HasErrorBanner)
        {
            sb.AppendLine(_loc["Chat_CopyErrorHeader"]);
            sb.AppendLine(ErrorBanner);
        }

        return sb.ToString().Trim();
    }

    private async Task SaveContentWithDialogAsync(string content, string defaultFileName)
    {
        var dlg = new Win32SaveFileDialog
        {
            Title = _loc["Chat_DlgSaveTitle"],
            Filter = "Markdown (*.md)|*.md|Text (*.txt)|*.txt|Word Document (*.docx)|*.docx|All (*.*)|*.*",
            DefaultExt = ".md",
            AddExtension = true,
            FileName = defaultFileName
        };

        if (dlg.ShowDialog() != true)
        {
            return;
        }

        ErrorBanner = string.Empty;
        StatusBanner = string.Empty;
        try
        {
            await _docParser.SaveTextAsync(dlg.FileName, content);
            StatusBanner = $"{_loc["Chat_SavedOk"]}: {Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            ErrorBanner = ex.Message;
        }
    }

    private static void SetClipboardTextSafe(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            WpfClipboard.SetDataObject(text, true);
        }
        catch
        {
            try
            {
                WpfClipboard.SetText(text);
            }
            catch
            {
                // Буфер обмена временно занят
            }
        }
    }

    [RelayCommand]
    private void ClearChat()
    {
        _streamCts?.Cancel();
        Messages.Clear();
        ErrorBanner = string.Empty;
        StatusBanner = string.Empty;
    }

    private static string BuildUserPromptWithDocs(string userText, IReadOnlyList<PendingAttachment> docs)
    {
        if (docs.Count == 0)
        {
            return string.IsNullOrWhiteSpace(userText) ? "Опиши прикреплённое изображение." : userText;
        }

        var sb = new StringBuilder();
        foreach (var doc in docs)
        {
            sb.AppendLine($"=== Документ: {doc.FileName} ===");
            sb.AppendLine(doc.ExtractedText);
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(userText))
        {
            sb.AppendLine("=== Запрос пользователя ===");
            sb.AppendLine(userText);
        }
        else
        {
            sb.AppendLine("Проанализируй и переведи содержимое прикреплённого документа.");
        }

        return sb.ToString();
    }
}