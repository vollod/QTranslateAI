using QTranslateAI.Models;

namespace QTranslateAI.Services;

public sealed record AiChatTurn(
    string Role,
    string Text,
    IReadOnlyList<byte[]>? Images = null);

public sealed record AiChatRequest(
    string SystemPrompt,
    IReadOnlyList<AiChatTurn> History,
    string UserPrompt,
    IReadOnlyList<byte[]>? Images = null,
    int? OverrideMaxTokens = null,
    float? OverrideTemperature = null,
    IReadOnlyList<byte[]>? AudioWavClips = null,
    bool SuppressThinking = false);

public sealed record AiMemoryStatus(
    bool IsLoaded,
    string ProviderLabel,
    string ActiveModelLabel,
    double ProcessRamMb,
    double EstimatedModelVramMb,
    string StatusText);

public interface IAiInferenceService : IDisposable
{
    event EventHandler<AiMemoryStatus>? StatusChanged;

    AiMemoryStatus CurrentStatus { get; }

    Task LoadModelAsync(AppSettings settings, IProgress<string>? progress = null, CancellationToken ct = default);

    Task UnloadModelAsync();

    Task UnloadProjectorAsync();

    Task<IReadOnlyList<string>> GetAvailableModelsAsync(AppSettings settings, CancellationToken ct = default);

    IAsyncEnumerable<string> StreamChatAsync(AiChatRequest request, AppSettings settings, CancellationToken ct = default);

    Task<string> CompleteAsync(AiChatRequest request, AppSettings settings, CancellationToken ct = default);

    AiMemoryStatus RefreshMemorySnapshot(AppSettings settings);
}