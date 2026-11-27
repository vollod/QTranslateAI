using System.Runtime.CompilerServices;
using System.Text;
using QTranslateAI.Models;

namespace QTranslateAI.Services;

public sealed class CompositeAiInferenceService : IAiInferenceService
{
    private readonly LocalLLamaSharpService _localService;
    private readonly ExternalServerInferenceService _externalService;
    private readonly SettingsService _settingsService;

    public event EventHandler<AiMemoryStatus>? StatusChanged;

    public AiMemoryStatus CurrentStatus { get; private set; }

    public CompositeAiInferenceService(
        LocalLLamaSharpService localService,
        ExternalServerInferenceService externalService,
        SettingsService settingsService)
    {
        _localService = localService;
        _externalService = externalService;
        _settingsService = settingsService;
        _localService.CpuFallbackActivated += OnLocalCpuFallbackActivated;
        CurrentStatus = BuildStatus(settingsService.Current, "Готов к работе");
    }

    private void OnLocalCpuFallbackActivated(object? sender, EventArgs e)
    {
        PublishStatus(BuildStatus(_settingsService.Current, "Переключено на CPU (CUDA fallback)"));
    }

    public async Task LoadModelAsync(AppSettings settings, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (settings.ProviderMode != AiProviderMode.LocalLLamaSharp)
        {
            var status = BuildStatus(settings, $"Активен внешний сервер: {settings.ProviderMode}");
            PublishStatus(status);
            return;
        }

        await _localService.LoadAsync(settings, progress, ct).ConfigureAwait(false);
        var loadedMsg = _localService.IsCpuFallbackActive
            ? "Модель загружена (CPU)"
            : "Модель загружена";
        PublishStatus(BuildStatus(settings, loadedMsg));
    }

    public async Task UnloadModelAsync()
    {
        await _localService.UnloadAsync().ConfigureAwait(false);
        PublishStatus(BuildStatus(_settingsService.Current, "Модель выгружена из памяти"));
    }

    public async Task UnloadProjectorAsync()
    {
        await _localService.UnloadProjectorAsync().ConfigureAwait(false);
        PublishStatus(BuildStatus(_settingsService.Current, "Проектор mmproj выгружен из памяти"));
    }

    public Task<IReadOnlyList<string>> GetAvailableModelsAsync(AppSettings settings, CancellationToken ct = default)
    {
        return _externalService.FetchModelsAsync(settings, ct);
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        AiChatRequest request,
        AppSettings settings,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (settings.ProviderMode == AiProviderMode.LocalLLamaSharp)
        {
            await foreach (var token in _localService.StreamInferAsync(request, settings, ct).ConfigureAwait(false))
            {
                yield return token;
            }
        }
        else
        {
            await foreach (var token in _externalService.StreamChatAsync(request, settings, ct).ConfigureAwait(false))
            {
                yield return token;
            }
        }
    }

    public async Task<string> CompleteAsync(AiChatRequest request, AppSettings settings, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        await foreach (var token in StreamChatAsync(request, settings, ct).ConfigureAwait(false))
        {
            sb.Append(token);
        }

        return sb.ToString().Trim();
    }

    public AiMemoryStatus RefreshMemorySnapshot(AppSettings settings)
    {
        var status = BuildStatus(settings, CurrentStatus.StatusText);
        PublishStatus(status);
        return status;
    }

    private AiMemoryStatus BuildStatus(AppSettings settings, string statusText)
    {
        var ramMb = LocalLLamaSharpService.GetCurrentProcessRamMb();
        if (settings.ProviderMode == AiProviderMode.LocalLLamaSharp)
        {
            var backendLabel = _localService.IsCpuFallbackActive
                ? $"{settings.LlamaBackend} -> CPU"
                : settings.LlamaBackend.ToString();

            return new AiMemoryStatus(
                IsLoaded: _localService.IsLoaded,
                ProviderLabel: $"LLamaSharp ({backendLabel})",
                ActiveModelLabel: _localService.IsLoaded ? _localService.LoadedModelName : "Не загружена",
                ProcessRamMb: ramMb,
                EstimatedModelVramMb: _localService.EstimatedModelVramMb,
                StatusText: statusText);
        }

        var activeName = string.IsNullOrWhiteSpace(settings.ExternalModelName)
            ? "Модель не выбрана"
            : settings.ExternalModelName;

        return new AiMemoryStatus(
            IsLoaded: !string.IsNullOrWhiteSpace(settings.ExternalModelName),
            ProviderLabel: settings.ProviderMode.ToString(),
            ActiveModelLabel: activeName,
            ProcessRamMb: ramMb,
            EstimatedModelVramMb: 0,
            StatusText: statusText);
    }

    private void PublishStatus(AiMemoryStatus status)
    {
        CurrentStatus = status;
        StatusChanged?.Invoke(this, status);
    }

    public void Dispose()
    {
        _localService.CpuFallbackActivated -= OnLocalCpuFallbackActivated;
        _localService.Dispose();
        _externalService.Dispose();
    }
}