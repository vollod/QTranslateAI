using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LLama;
using LLama.Batched;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;
using QTranslateAI.Models;

namespace QTranslateAI.Services;

public sealed class LocalLLamaSharpService : IDisposable
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _inferLock = new(1, 1);

    private LLamaWeights? _weights;
    private MtmdWeights? _clipWeights;
    private ModelParams? _modelParams;
    private string _mediaMarker = "<__media__>";
    private string _loadedModelName = string.Empty;
    private string _modelLoadLogsSummary = "нет данных";
    private string _loadLogsSummary = "нет данных загрузки";
    private double _estimatedModelVramMb;
    private bool _isCpuFallbackActive;
    private bool? _clipHasAudioEncoder;
    private bool? _clipHasVisionEncoder;
    private string _loadedMmprojName = string.Empty;
    private bool _mmprojLoadedOnGpu;

    public event EventHandler? CpuFallbackActivated;

    public bool IsLoaded => _weights is not null && _modelParams is not null;
    public bool HasProjectorLoaded => _clipWeights is not null;
    public bool IsCpuFallbackActive => _isCpuFallbackActive;
    public string LoadedModelName => _loadedModelName;
    public double EstimatedModelVramMb => _estimatedModelVramMb;

    public async Task LoadAsync(AppSettings settings, IProgress<string>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.ModelPath) || !File.Exists(settings.ModelPath))
        {
            throw new FileNotFoundException("Файл основной модели (.gguf) не найден.", settings.ModelPath);
        }

        if (!string.IsNullOrWhiteSpace(settings.MmprojPath) && !File.Exists(settings.MmprojPath))
        {
            throw new FileNotFoundException("Файл мультимодального проектора (mmproj-*.gguf) не найден.", settings.MmprojPath);
        }

        await _inferLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await LoadCoreAsync(
                    settings,
                    forceCpu: settings.LlamaBackend == LlamaBackendType.Cpu,
                    forceDisableFlashAttention: !settings.FlashAttention,
                    progress,
                    ct).ConfigureAwait(false);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }
        finally
        {
            _inferLock.Release();
        }
    }

    private async Task LoadCoreAsync(
        AppSettings settings,
        bool forceCpu,
        bool forceDisableFlashAttention,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        UnloadInternal();
        _isCpuFallbackActive = forceCpu && settings.LlamaBackend != LlamaBackendType.Cpu;

        EnsureNativeBackendConfigured(forceCpu ? LlamaBackendType.Cpu : settings.LlamaBackend);
        ClearRecentNativeLogs();

        progress?.Report(forceCpu
            ? "Перезагрузка модели в безопасном CPU-режиме..."
            : "Инициализация параметров LLamaSharp 0.30.0...");

        var configuredGpuLayers = forceCpu || settings.LlamaBackend == LlamaBackendType.Cpu
            ? 0
            : ResolveEffectiveGpuLayerCount(settings.ModelPath, settings.MmprojPath, settings.GpuLayerCount, settings.ContextSize);

        bool? flashAttnPolicy = forceDisableFlashAttention ? false : null;
        var batchSize = (uint)Math.Clamp(settings.BatchSize > 0 ? settings.BatchSize : 512, 32, 4096);
        // Ограничиваем UBatchSize <= 512 (стандарт llama.cpp) для стабильной работы M-RoPE (Qwen2.5-VL) и CUDA-графов
        var uBatchSize = forceCpu
            ? (uint)Math.Min((int)batchSize, 128)
            : (uint)Math.Min((int)batchSize, 512);

        var loadMode = NativeApi.llama_supports_mmap()
            ? LLamaLoadMode.MemoryMap
            : LLamaLoadMode.None;

        var ctxSize = Math.Clamp(settings.ContextSize > 0 ? settings.ContextSize : 4096, 512, 131072);

        var modelParams = new ModelParams(settings.ModelPath)
        {
            ContextSize = (uint)ctxSize,
            GpuLayerCount = configuredGpuLayers,
            BatchSize = batchSize,
            UBatchSize = uBatchSize,
            FlashAttention = flashAttnPolicy,
            NoKqvOffload = forceCpu,
            OpOffload = forceCpu ? false : null,
            KVUnified = false,
            LoadMode = loadMode,
            YarnExtrapolationFactor = -1f,
            YarnAttentionFactor = -1f,
            YarnBetaFast = -1f,
            YarnBetaSlow = -1f,
            Threads = Math.Max(2, Environment.ProcessorCount / 2)
        };

        progress?.Report("Загрузка весов GGUF...");
        WriteLoadBreadcrumb($"[Load] Start model='{Path.GetFileName(settings.ModelPath)}', mmproj='{Path.GetFileName(settings.MmprojPath)}', ctx={ctxSize}, gpuLayers={configuredGpuLayers}, forceCpu={forceCpu}, fa={flashAttnPolicy?.ToString() ?? "Auto"}");

        _weights = await LLamaWeights.LoadFromFileAsync(modelParams, ct).ConfigureAwait(false);
        WriteLoadBreadcrumb("[Load] Main GGUF weights loaded.");

        var mmprojUseGpu = false;
        _mmprojLoadedOnGpu = false;
        if (!string.IsNullOrWhiteSpace(settings.MmprojPath))
        {
            _loadedMmprojName = Path.GetFileName(settings.MmprojPath);
            if (GgufMetadataReader.TryRead(settings.MmprojPath, out var mmMeta))
            {
                if (!string.IsNullOrWhiteSpace(mmMeta.Architecture) &&
                    !mmMeta.Architecture.Equals("clip", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Выбранный файл проектора имеет архитектуру '{mmMeta.Architecture}' вместо 'clip'. Укажите корректный файл mmproj-*.gguf.");
                }

                _clipHasAudioEncoder = mmMeta.HasAudioEncoder;
                _clipHasVisionEncoder = mmMeta.HasVisionEncoder;
                WriteLoadBreadcrumb($"[Load] mmproj meta: arch='{mmMeta.Architecture}', hasVision={mmMeta.HasVisionEncoder?.ToString() ?? "unknown"}, hasAudio={mmMeta.HasAudioEncoder?.ToString() ?? "unknown"}");
            }

            double totalMb = new FileInfo(settings.ModelPath).Length / (1024.0 * 1024.0) +
                             new FileInfo(settings.MmprojPath).Length / (1024.0 * 1024.0) +
                             ctxSize * 0.14 + 400.0;
            // Аудио-проектор (Whisper/Omni encoder в F16) на CPU работает ~70с и несовместим с разделением графов CUDA/mtmd в LLamaSharp 0.30.0 (DecodeFailed),
            // поэтому для аудио-проекторов держим его на GPU в пределах 6500 МБ; для чисто VLM-проекторов — в пределах 5600 МБ.
            var maxMmprojBudgetMb = _clipHasAudioEncoder == true ? 6500.0 : 5600.0;
            mmprojUseGpu = !forceCpu &&
                           settings.LlamaBackend != LlamaBackendType.Cpu &&
                           configuredGpuLayers > 0 &&
                           totalMb <= maxMmprojBudgetMb;
            _mmprojLoadedOnGpu = mmprojUseGpu;

            progress?.Report(mmprojUseGpu
                ? "Загрузка проектора VLM/Audio (GPU)..."
                : "Загрузка проектора VLM/Audio (CPU для экономии VRAM)...");

            var mtmdParams = MtmdContextParams.Default();
            mtmdParams.NThreads = Math.Max(2, Environment.ProcessorCount / 2);
            mtmdParams.UseGpu = mmprojUseGpu;
            mtmdParams.FlashAttentionType = forceDisableFlashAttention
                ? LLamaFlashAttentionType.LLAMA_FLASH_ATTENTION_TYPE_DISABLED
                : LLamaFlashAttentionType.LLAMA_FLASH_ATTENTION_TYPE_AUTO;

            WriteLoadBreadcrumb($"[Load] Loading mmproj UseGpu={mtmdUseGpuLabel(mmprojUseGpu)}, totalEstMb={totalMb:0.0}...");
            _clipWeights = await MtmdWeights.LoadFromFileAsync(settings.MmprojPath, _weights, mtmdParams, ct).ConfigureAwait(false);
            _mediaMarker = mtmdParams.MediaMarker ?? NativeApi.MtmdDefaultMarker() ?? "<__media__>";
            WriteLoadBreadcrumb($"[Load] mmproj loaded. marker='{_mediaMarker}'");
        }

        _modelLoadLogsSummary = GetRecentNativeLogsSummary(14);
        ClearRecentNativeLogs();

        progress?.Report("Проверка создания контекста инференса...");
        WriteLoadBreadcrumb("[Load] Creating warmup context...");
        using (var warmupContext = _weights.CreateContext(modelParams))
        {
            // Проверяем аллокацию KV-кэша сразу при загрузке
        }
        WriteLoadBreadcrumb("[Load] Warmup context OK.");

        _loadLogsSummary = GetRecentNativeLogsSummary(10);
        _modelParams = modelParams;
        _loadedModelName = Path.GetFileName(settings.ModelPath);
        if (_clipWeights is not null)
        {
            if (_clipHasAudioEncoder == true && _clipHasVisionEncoder == true)
            {
                _loadedModelName += " + Omni(VLM/Audio)";
            }
            else if (_clipHasAudioEncoder == true)
            {
                _loadedModelName += " + Audio";
            }
            else if (_clipHasAudioEncoder == false)
            {
                _loadedModelName += " + VLM (без Audio)";
            }
            else
            {
                _loadedModelName += settings.IsAudioModelProfile ? " + Audio" : " + VLM";
            }
        }
        if (_isCpuFallbackActive)
        {
            _loadedModelName += " [CPU]";
        }

        _estimatedModelVramMb = EstimateModelMemoryMb(settings.ModelPath, mmprojUseGpu ? settings.MmprojPath : null, ctxSize, configuredGpuLayers);
        progress?.Report(_isCpuFallbackActive
            ? "Модель переключена в CPU-режим."
            : "Модель готова к работе.");
    }

    private static string mtmdUseGpuLabel(bool useGpu) => useGpu ? "true" : "false";

    private static void WriteLoadBreadcrumb(string line)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "qtranslate_load.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {line}{Environment.NewLine}");
        }
        catch
        {
            // Игнорируем ошибки записи лога
        }
    }

    public static int ResolveEffectiveGpuLayerCount(string modelPath, string? mmprojPath, int configuredLayers, int contextSize)
    {
        if (configuredLayers >= 0)
        {
            return configuredLayers;
        }

        // Оставляем запас ~2.4 ГБ под Windows DWM, браузер (YouTube) и compute-буферы на 8 ГБ GPU
        const double vramBudgetMb = 5600.0;
        var ctx = contextSize > 0 ? contextSize : 4096;
        var kvAndComputeMb = ctx * 0.14 + 380.0;

        double fileMb = File.Exists(modelPath) ? new FileInfo(modelPath).Length / (1024.0 * 1024.0) : 0;
        if (!string.IsNullOrWhiteSpace(mmprojPath) && File.Exists(mmprojPath))
        {
            fileMb += new FileInfo(mmprojPath).Length / (1024.0 * 1024.0);
        }

        if (fileMb <= 0 || fileMb + kvAndComputeMb <= vramBudgetMb)
        {
            return 999;
        }

        var blockCount = 36;
        if (GgufMetadataReader.TryRead(modelPath, out var meta) && meta.BlockCount > 0)
        {
            blockCount = meta.BlockCount;
        }

        var availWeightMb = Math.Max(512.0, vramBudgetMb - kvAndComputeMb);
        var ratio = Math.Clamp(availWeightMb / fileMb, 0.15, 1.0);
        return Math.Max(1, (int)Math.Floor(blockCount * ratio));
    }

    public async Task UnloadAsync()
    {
        await _inferLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                UnloadInternal();
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }
        finally
        {
            _inferLock.Release();
        }
    }

    public async Task UnloadProjectorAsync()
    {
        await _inferLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                UnloadProjectorInternal();
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }
        finally
        {
            _inferLock.Release();
        }
    }

    private void UnloadProjectorInternal()
    {
        if (_clipWeights is null && string.IsNullOrEmpty(_loadedMmprojName))
        {
            return;
        }

        _clipWeights?.ClearMedia();
        _clipWeights?.Dispose();
        _clipWeights = null;
        _clipHasAudioEncoder = null;
        _clipHasVisionEncoder = null;
        _loadedMmprojName = string.Empty;
        _mmprojLoadedOnGpu = false;

        if (_weights is not null && _modelParams is not null)
        {
            _loadedModelName = Path.GetFileName(_modelParams.ModelPath);
            if (_isCpuFallbackActive)
            {
                _loadedModelName += " [CPU]";
            }

            _estimatedModelVramMb = EstimateModelMemoryMb(
                _modelParams.ModelPath,
                null,
                (int)(_modelParams.ContextSize ?? 4096u),
                _modelParams.GpuLayerCount);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        WriteLoadBreadcrumb("[Unload] Projector mmproj unloaded from memory.");
    }

    private void UnloadInternal()
    {
        _clipWeights?.ClearMedia();
        _clipWeights?.Dispose();
        _clipWeights = null;
        _weights?.Dispose();
        _weights = null;
        _modelParams = null;
        _loadedModelName = string.Empty;
        _modelLoadLogsSummary = "нет данных";
        _loadLogsSummary = "нет данных загрузки";
        _estimatedModelVramMb = 0;
        _isCpuFallbackActive = false;
        _clipHasAudioEncoder = null;
        _clipHasVisionEncoder = null;
        _loadedMmprojName = string.Empty;
        _mmprojLoadedOnGpu = false;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static readonly object NativeInitSync = new();
    private static bool _resolverRegistered;
    private static bool _logHooked;
    private static LlamaBackendType _preferredBackend = LlamaBackendType.Cuda12;
    private static readonly Dictionary<string, IntPtr> LoadedNativeHandles = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> LoadedNativePaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> RecentNativeLogs = new();
    private static readonly object NativeLogSync = new();
    private static NativeLogCallback? _pinnedLogCallback;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeLogCallback(int level, IntPtr messagePtr, IntPtr userData);

    [DllImport("llama", CallingConvention = CallingConvention.Cdecl, EntryPoint = "llama_log_set")]
    private static extern void llama_log_set_raw(IntPtr callback, IntPtr userData);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDllDirectory(string? lpPathName);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct RawLlamaBatch
    {
        public int n_tokens;
        public int* token;
        public float* embd;
        public int* pos;
        public int* n_seq_id;
        public int** seq_id;
        public sbyte* logits;
    }

    [DllImport("llama", CallingConvention = CallingConvention.Cdecl, EntryPoint = "llama_decode")]
    private static extern int llama_decode_raw(IntPtr ctx, RawLlamaBatch batch);

    public static void EnsureNativeBackendConfigured(LlamaBackendType backend)
    {
        lock (NativeInitSync)
        {
            _preferredBackend = backend;
            if (!_resolverRegistered)
            {
                try
                {
                    // На net9.0 NuGet подключает netstandard2.0-сборку LLamaSharp 0.30.0 без встроенного DllImportResolver,
                    // поэтому регистрируем собственный резолвер для выбора runtimes/win-x64/native/cuda12 или avx2/avx/noavx.
                    System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(
                        typeof(NativeApi).Assembly,
                        ResolveLLamaNativeLibrary);
                    System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(
                        typeof(LocalLLamaSharpService).Assembly,
                        ResolveLLamaNativeLibrary);
                    _resolverRegistered = true;
                }
                catch
                {
                    // Резолвер уже мог быть зарегистрирован ранее
                }
            }
        }

        // Форсируем загрузку llama.dll / ggml-*.dll ДО LoadFromFileAsync и сразу ставим хук нативного логгера,
        // чтобы не терять логи ggml_cuda_init, offload слоёв и аллокации KV-буферов.
        try
        {
            NativeApi.llama_empty_call();
        }
        catch
        {
            // Игнорируем — резолвер также сработает при первой P/Invoke-операции
        }

        EnsureNativeLogHooked();
    }

    private static void EnsureNativeLogHooked()
    {
        lock (NativeInitSync)
        {
            if (_logHooked)
            {
                return;
            }

            try
            {
                _pinnedLogCallback = OnNativeLog;
                var fnPtr = Marshal.GetFunctionPointerForDelegate(_pinnedLogCallback);
                llama_log_set_raw(fnPtr, IntPtr.Zero);
                _logHooked = true;
            }
            catch
            {
                // Игнорируем, если экспортированная сигнатура недоступна
            }
        }
    }

    private static void OnNativeLog(int level, IntPtr messagePtr, IntPtr userData)
    {
        if (messagePtr == IntPtr.Zero)
        {
            return;
        }

        var msg = Marshal.PtrToStringUTF8(messagePtr)?.Trim();
        if (string.IsNullOrWhiteSpace(msg) || msg.Trim('.').Length == 0)
        {
            return;
        }

        lock (NativeLogSync)
        {
            var isImportantWarningOrError = level >= 3 ||
                msg.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("warn", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("nan", StringComparison.OrdinalIgnoreCase);

            var isSchedSpam = !isImportantWarningOrError &&
                (msg.Contains("sched_reserve", StringComparison.OrdinalIgnoreCase) ||
                 msg.Contains("compute buffer size", StringComparison.OrdinalIgnoreCase));

            if (isSchedSpam)
            {
                return;
            }

            if (level >= 2 ||
                isImportantWarningOrError ||
                msg.Contains("cuda", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("flash", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("offload", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("device", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("layer", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("kv", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("qwen", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("rope", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("mtmd", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("clip", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("tensor", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("loader", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("print_info", StringComparison.OrdinalIgnoreCase))
            {
                RecentNativeLogs.Enqueue(msg);
                while (RecentNativeLogs.Count > 128)
                {
                    RecentNativeLogs.Dequeue();
                }
            }
        }
    }

    private static void ClearRecentNativeLogs()
    {
        lock (NativeLogSync)
        {
            RecentNativeLogs.Clear();
        }
    }

    private static string GetRecentNativeLogsSummary(int maxLines = 12)
    {
        lock (NativeLogSync)
        {
            if (RecentNativeLogs.Count == 0)
            {
                return "нет сообщений";
            }

            return string.Join(" | ", RecentNativeLogs.TakeLast(maxLines));
        }
    }

    private static IntPtr ResolveLLamaNativeLibrary(
        string libraryName,
        System.Reflection.Assembly assembly,
        DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, "llama", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(libraryName, "mtmd", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(libraryName, "ggml", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(libraryName, "ggml-base", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(libraryName, "ggml-cpu", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(libraryName, "ggml-cuda", StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        lock (NativeInitSync)
        {
            if (LoadedNativeHandles.TryGetValue(libraryName, out var cached) && cached != IntPtr.Zero)
            {
                return cached;
            }

            var candidateDirs = GetNativeCandidateDirectories(_preferredBackend);
            EnsureNativeDependenciesLoaded(candidateDirs, _preferredBackend);

            if (LoadedNativeHandles.TryGetValue(libraryName, out var depHandle) && depHandle != IntPtr.Zero)
            {
                return depHandle;
            }

            var fileName = libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? libraryName
                : libraryName + ".dll";

            foreach (var dir in candidateDirs)
            {
                var fullPath = Path.Combine(dir, fileName);
                if (File.Exists(fullPath) && TryLoadLibraryWithDirectory(fullPath, dir, out var handle))
                {
                    LoadedNativeHandles[libraryName] = handle;
                    LoadedNativePaths[libraryName] = fullPath;
                    return handle;
                }
            }

            return IntPtr.Zero;
        }
    }

    private static List<string> GetNativeCandidateDirectories(LlamaBackendType backend)
    {
        var baseDir = AppContext.BaseDirectory;
        var nativeRoot = Path.Combine(baseDir, "runtimes", "win-x64", "native");
        var avxOrder = new List<string>();

        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
        {
            avxOrder.Add(Path.Combine(nativeRoot, "avx2"));
        }
        if (System.Runtime.Intrinsics.X86.Avx.IsSupported)
        {
            avxOrder.Add(Path.Combine(nativeRoot, "avx"));
        }
        avxOrder.Add(Path.Combine(nativeRoot, "noavx"));

        var dirs = new List<string>();
        if (backend == LlamaBackendType.Cuda12)
        {
            dirs.Add(Path.Combine(nativeRoot, "cuda12"));
        }

        dirs.AddRange(avxOrder);
        dirs.Add(nativeRoot);
        dirs.Add(baseDir);

        return dirs.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void EnsureNativeDependenciesLoaded(List<string> candidateDirs, LlamaBackendType backend)
    {
        var deps = new List<string> { "ggml-base", "ggml-cpu" };
        if (backend == LlamaBackendType.Cuda12)
        {
            deps.Add("ggml-cuda");
        }
        deps.Add("ggml");

        foreach (var dep in deps)
        {
            if (LoadedNativeHandles.ContainsKey(dep))
            {
                continue;
            }

            var fileName = dep + ".dll";
            foreach (var dir in candidateDirs)
            {
                var fullPath = Path.Combine(dir, fileName);
                if (File.Exists(fullPath) && TryLoadLibraryWithDirectory(fullPath, dir, out var handle))
                {
                    LoadedNativeHandles[dep] = handle;
                    LoadedNativePaths[dep] = fullPath;
                    break;
                }
            }
        }
    }

    private static bool TryLoadLibraryWithDirectory(string fullPath, string dir, out IntPtr handle)
    {
        var changedDir = false;
        try
        {
            if (OperatingSystem.IsWindows() && Directory.Exists(dir))
            {
                changedDir = SetDllDirectory(dir);
            }

            return System.Runtime.InteropServices.NativeLibrary.TryLoad(fullPath, out handle);
        }
        finally
        {
            if (changedDir)
            {
                SetDllDirectory(null);
            }
        }
    }

    public async IAsyncEnumerable<string> StreamInferAsync(
        AiChatRequest request,
        AppSettings settings,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await _inferLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_weights is null || _modelParams is null)
            {
                throw new InvalidOperationException("Локальная модель LLamaSharp не загружена. Откройте «Настройки модели» и нажмите «Загрузить модель».");
            }

            var passDiagnostics = new List<string>();
            var emittedAny = false;
            var isTextOnly = (request.Images is not { Count: > 0 }) && (request.AudioWavClips is not { Count: > 0 });
            var isLiveAudioChunk = request.AudioWavClips is { Count: > 0 };

            // Проход 1: для текстовых запросов сразу идём через прямой контекст (с корректной M-RoPE позицией n_pos_per_embd),
            // для мультимодальных (VLM / Audio) — через MtmdWeights + BatchedExecutor.
            var primaryStream = isTextOnly
                ? RunDirectContextTextPassAsync(_weights, _modelParams, "direct-ctx", request, settings, ct)
                : RunSingleInferencePassAsync(_weights, _modelParams, _clipWeights, "primary", request, settings, ct);
            await foreach (var chunk in primaryStream.ConfigureAwait(false))
            {
                emittedAny = true;
                yield return chunk;
            }
            if (!emittedAny && !string.IsNullOrWhiteSpace(_lastEmptyDiagnostic))
            {
                passDiagnostics.Add(_lastEmptyDiagnostic);
            }

            // Для Audio-LLM при валидных логитах пустой/EOG/пробельный ответ означает тишину/шум — не тратим десятки секунд на медленные повторные проходы с отключённым KQV-offload
            if (!emittedAny && isLiveAudioChunk && (_lastPassWasCleanEog || !_lastPassHadCorruptLogits))
            {
                yield break;
            }

            // Проход 2: отключаем FlashAttention (если был Auto/True)
            if (!emittedAny && !ct.IsCancellationRequested && _modelParams.FlashAttention != false)
            {
                var noFaParams = _modelParams with { FlashAttention = false };
                var passStream = isTextOnly
                    ? RunDirectContextTextPassAsync(_weights, noFaParams, "no-fa", request, settings, ct)
                    : RunSingleInferencePassAsync(_weights, noFaParams, _clipWeights, "no-fa", request, settings, ct);
                await foreach (var chunk in passStream.ConfigureAwait(false))
                {
                    emittedAny = true;
                    yield return chunk;
                }
                if (!emittedAny && !string.IsNullOrWhiteSpace(_lastEmptyDiagnostic))
                {
                    passDiagnostics.Add(_lastEmptyDiagnostic);
                }
            }

            if (!emittedAny && isLiveAudioChunk && _lastPassWasCleanEog)
            {
                yield break;
            }

            // Проход 3: отключаем KQV offload и OpOffload + уменьшаем UBatchSize <= 128
            if (!emittedAny && !ct.IsCancellationRequested && _modelParams.GpuLayerCount > 0)
            {
                var safeGpuParams = _modelParams with
                {
                    FlashAttention = false,
                    NoKqvOffload = true,
                    OpOffload = false,
                    UBatchSize = (uint)Math.Min((int)_modelParams.BatchSize, 128)
                };
                var passStream = isTextOnly
                    ? RunDirectContextTextPassAsync(_weights, safeGpuParams, "no-kqv-offload", request, settings, ct)
                    : RunSingleInferencePassAsync(_weights, safeGpuParams, _clipWeights, "no-kqv-offload", request, settings, ct);
                await foreach (var chunk in passStream.ConfigureAwait(false))
                {
                    emittedAny = true;
                    yield return chunk;
                }
                if (!emittedAny && !string.IsNullOrWhiteSpace(_lastEmptyDiagnostic))
                {
                    passDiagnostics.Add(_lastEmptyDiagnostic);
                }
            }

            if (!emittedAny && isLiveAudioChunk && _lastPassWasCleanEog)
            {
                yield break;
            }

            // Проход 4: автоматическая перезагрузка на чистый CPU (GpuLayerCount=0)
            // Для потокового аудиоперевода пропускаем полную перезагрузку на CPU, чтобы не замораживать поток на минуты
            if (!emittedAny && !isLiveAudioChunk && !ct.IsCancellationRequested && _modelParams.GpuLayerCount > 0)
            {
                var switchedToCpu = await TrySwitchToCpuFallbackAsync(settings, ct).ConfigureAwait(false);
                if (switchedToCpu && _weights is not null && _modelParams is not null)
                {
                    CpuFallbackActivated?.Invoke(this, EventArgs.Empty);
                    var passStream = isTextOnly
                        ? RunDirectContextTextPassAsync(_weights, _modelParams, "cpu-fallback", request, settings, ct)
                        : RunSingleInferencePassAsync(_weights, _modelParams, _clipWeights, "cpu-fallback", request, settings, ct);
                    await foreach (var chunk in passStream.ConfigureAwait(false))
                    {
                        emittedAny = true;
                        yield return chunk;
                    }
                    if (!emittedAny && !string.IsNullOrWhiteSpace(_lastEmptyDiagnostic))
                    {
                        passDiagnostics.Add(_lastEmptyDiagnostic);
                    }
                }
            }

            if (!emittedAny && !ct.IsCancellationRequested)
            {
                var summary = passDiagnostics.Count > 0
                    ? string.Join(" || ", passDiagnostics)
                    : $"Модель не сгенерировала текст. ModelLog: {_modelLoadLogsSummary} | CtxLog: {_loadLogsSummary} | InferLog: {GetRecentNativeLogsSummary(10)}";
                throw new InvalidOperationException(summary);
            }
        }
        finally
        {
            _inferLock.Release();
        }
    }

    private async Task<bool> TrySwitchToCpuFallbackAsync(AppSettings settings, CancellationToken ct)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await LoadCoreAsync(
                settings,
                forceCpu: true,
                forceDisableFlashAttention: true,
                progress: null,
                ct).ConfigureAwait(false);
            return _weights is not null && _modelParams is not null;
        }
        catch
        {
            return false;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private string? _lastEmptyDiagnostic;
    private bool _lastPassWasCleanEog;
    private bool _lastPassHadCorruptLogits;

    private async IAsyncEnumerable<string> RunSingleInferencePassAsync(
        LLamaWeights weights,
        ModelParams runParams,
        MtmdWeights? clipWeights,
        string passLabel,
        AiChatRequest request,
        AppSettings settings,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var loadedEmbeds = new List<SafeMtmdEmbed>();
        _lastEmptyDiagnostic = null;
        _lastPassWasCleanEog = false;
        _lastPassHadCorruptLogits = false;

        try
        {
            ClearRecentNativeLogs();
            var attachedMedia = new List<byte[]>();
            if (request.Images is { Count: > 0 })
            {
                attachedMedia.AddRange(request.Images);
            }
            if (request.AudioWavClips is { Count: > 0 })
            {
                attachedMedia.AddRange(request.AudioWavClips);
            }

            if (attachedMedia.Count > 0 && clipWeights is null)
            {
                throw new InvalidOperationException("Для обработки изображений или аудио укажите файл проектора mmproj-*.gguf и перезагрузите модель.");
            }

            if (request.AudioWavClips is { Count: > 0 } && _clipHasAudioEncoder == false)
            {
                var projLabel = string.IsNullOrEmpty(_loadedMmprojName) ? "mmproj" : _loadedMmprojName;
                throw new InvalidOperationException(
                    $"Загруженный проектор '{projLabel}' не содержит аудио-энкодера (clip.has_audio_encoder=false). Выберите аудио-проектор вручную в «Настройках модели» и перезагрузите модель.");
            }

            // Для чисто текстовых запросов передаём null в clipWeights,
            // чтобы полностью изолировать текстовый граф от MtmdWeights.
            var activeClip = attachedMedia.Count > 0 ? clipWeights : null;
            activeClip?.ClearMedia();

            // Для живых аудиочанков ограничиваем сверхбольшой контекст (8192+) до 3072 токенов,
            // сохраняя достаточно места под аудио-эмбеддинги (до 750–1500 токенов в mtmd) без DecodeFailed.
            var execParams = request.AudioWavClips is { Count: > 0 }
                ? runParams with { ContextSize = Math.Min(runParams.ContextSize ?? 4096u, 3072u) }
                : runParams;

            var trackAudioTiming = request.AudioWavClips is { Count: > 0 };
            var phaseSw = trackAudioTiming ? Stopwatch.StartNew() : null;
            long execInitMs = 0;
            long mediaLoadMs = 0;
            long firstInferMs = 0;

            using var executor = new BatchedExecutor(weights, execParams, activeClip);
            var conversation = executor.Create();
            var vocab = executor.Context.NativeHandle.ModelHandle.Vocab;
            var addBos = vocab.ShouldAddBOS;
            var promptTokenCount = 0;
            var promptTail = string.Empty;
            if (phaseSw is not null)
            {
                execInitMs = phaseSw.ElapsedMilliseconds;
                phaseSw.Restart();
            }

            if (attachedMedia.Count > 0 && activeClip is not null)
            {
                foreach (var media in attachedMedia)
                {
                    var embed = activeClip.LoadMedia(media)
                        ?? throw new InvalidOperationException("Не удалось декодировать медиапоток (изображение/аудио) в проекторе MTMD.");
                    loadedEmbeds.Add(embed);
                }

                var marker = NativeApi.MtmdDefaultMarker() ?? _mediaMarker;
                var prompt = FormatPrompt(weights, request, attachedMedia.Count, marker);
                promptTokenCount = -1;
                promptTail = $"multimodal(media={attachedMedia.Count})";
                conversation.Prompt(prompt, loadedEmbeds.ToArray(), addBos: addBos);
                if (phaseSw is not null)
                {
                    mediaLoadMs = phaseSw.ElapsedMilliseconds;
                    phaseSw.Restart();
                }
            }
            else
            {
                var tokens = PrepareTextTokensFittedToContext(weights, executor.Context, request, addBos);
                promptTokenCount = tokens.Length;
                promptTail = FormatTokenPreview(tokens, vocab);
                conversation.Prompt(tokens);
            }

            using var sampler = new DefaultSamplingPipeline
            {
                Temperature = Math.Max(0.01f, request.OverrideTemperature ?? (settings.Temperature > 0f ? settings.Temperature : 0.3f)),
                TopP = settings.TopP > 0f ? settings.TopP : 0.9f,
                TopK = settings.TopK > 0 ? settings.TopK : 40,
                RepeatPenalty = settings.RepeatPenalty > 0f ? settings.RepeatPenalty : 1.1f
            };

            var decoder = new StreamingTokenDecoder(executor.Context)
            {
                DecodeSpecialTokens = false
            };

            var antiPrompts = new AntipromptProcessor(["<|im_end|>", "<|eot_id|>", "<end_of_turn>", "<|audio_eos|>", "<|endoftext|>", "</s>"]);
            var requestedMax = request.OverrideMaxTokens ?? Math.Clamp(settings.MaxTokens > 0 ? settings.MaxTokens : 1024, 64, 16384);
            var remaining = Math.Max(32, Math.Min(requestedMax, Math.Max(64, (int)executor.Context.ContextSize - 64)));

            var sampledCount = 0;
            var emittedChars = 0;
            var emittedAlnumChars = 0;
            var consecutiveEmptyTokens = 0;
            var consecutiveNonAlnumTokens = 0;
            int? firstTokenId = null;
            var firstTokenRaw = string.Empty;
            var firstWasEog = false;
            var firstLogitSummary = string.Empty;
            var hasCorruptLogits = false;
            var stopReason = "MaxTokens";

            var nPosPerEmbd = GetModelPosPerEmbd(weights);
            var useRawDecodeLoop = false;
            int? mropePastPos = null;

            while (remaining > 0 && !ct.IsCancellationRequested)
            {
                if (!useRawDecodeLoop)
                {
                    var decodeResult = await executor.Infer(ct).ConfigureAwait(false);
                    if (decodeResult == DecodeResult.NoKvSlot)
                    {
                        throw new InvalidOperationException("Недостаточно места в KV-кэше. Увеличьте ContextSize в настройках модели или сократите объём текста.");
                    }

                    if (decodeResult != DecodeResult.Ok)
                    {
                        var nativeErr = GetRecentNativeLogsSummary(10);
                        WriteLoadBreadcrumb($"[Infer:{passLabel}] decodeResult={decodeResult}, ctx={execParams.ContextSize}, ngl={execParams.GpuLayerCount}, mmprojGpu={_mmprojLoadedOnGpu}, media={attachedMedia.Count} | {nativeErr}");
                        throw new InvalidOperationException(
                            $"Ошибка декодирования llama.cpp ({decodeResult}) [ctx={execParams.ContextSize}, ngl={execParams.GpuLayerCount}, mmprojGpu={_mmprojLoadedOnGpu}]. Проверьте модель, mmproj и размер контекста. Native: {nativeErr}");
                    }

                    if (!conversation.RequiresSampling)
                    {
                        continue;
                    }

                    if (firstTokenId is null && phaseSw is not null)
                    {
                        firstInferMs = phaseSw.ElapsedMilliseconds;
                        phaseSw.Restart();
                    }

                    if (firstTokenId is null)
                    {
                        try
                        {
                            var rawLogits = conversation.Sample();
                            firstLogitSummary = InspectFirstTokenLogits(rawLogits, vocab, out hasCorruptLogits);
                        }
                        catch (Exception ex)
                        {
                            firstLogitSummary = $"logitsErr={ex.Message}";
                        }
                    }
                }

                var token = useRawDecodeLoop
                    ? sampler.Sample(executor.Context.NativeHandle, 0)
                    : conversation.Sample(sampler);
                sampledCount++;
                var isEog = token.IsEndOfGeneration(vocab);

                if (firstTokenId is null)
                {
                    firstTokenId = (int)token;
                    firstWasEog = isEog;
                    firstTokenRaw = EscapeControlChars(vocab.LLamaTokenToString(token, isSpecialToken: true) ?? $"id:{(int)token}");
                }

                if (isEog)
                {
                    stopReason = "EOG";
                    break;
                }

                decoder.Add(token);
                var delta = decoder.Read();
                var emittedThisStep = false;
                if (!string.IsNullOrEmpty(delta))
                {
                    if (delta.Contains("<|im_end|>", StringComparison.Ordinal) ||
                        delta.Contains("<|eot_id|>", StringComparison.Ordinal) ||
                        delta.Contains("<end_of_turn>", StringComparison.Ordinal) ||
                        delta.Contains("<|audio_eos|>", StringComparison.Ordinal) ||
                        delta.Contains("<|endoftext|>", StringComparison.Ordinal) ||
                        antiPrompts.Add(delta))
                    {
                        stopReason = "Antiprompt";
                        break;
                    }

                    var cleanDelta = StripInvalidControlChars(delta);
                    if (!string.IsNullOrEmpty(cleanDelta))
                    {
                        emittedThisStep = true;
                        consecutiveEmptyTokens = 0;
                        emittedChars += cleanDelta.Length;

                        var hasAlnum = cleanDelta.Any(char.IsLetterOrDigit);
                        if (hasAlnum)
                        {
                            emittedAlnumChars += cleanDelta.Length;
                            consecutiveNonAlnumTokens = 0;
                        }
                        else
                        {
                            consecutiveNonAlnumTokens++;
                        }

                        yield return cleanDelta;

                        if (request.AudioWavClips is { Count: > 0 } && emittedAlnumChars == 0 && consecutiveNonAlnumTokens >= 14)
                        {
                            stopReason = "NoContentLoop";
                            break;
                        }
                    }
                }

                if (!emittedThisStep)
                {
                    consecutiveEmptyTokens++;
                    consecutiveNonAlnumTokens++;
                    if (emittedChars == 0 && consecutiveEmptyTokens >= 8)
                    {
                        stopReason = "EmptyTokenLoop";
                        break;
                    }
                }

                if (nPosPerEmbd > 1)
                {
                    if (mropePastPos is null &&
                        TryGetSeqPosMax(executor.Context, (int)conversation.ConversationId, out var seqPosMax) &&
                        seqPosMax >= 0)
                    {
                        mropePastPos = seqPosMax + 1;
                    }

                    var stepStartPast = mropePastPos is { } p ? p : (int?)null;
                    if (mropePastPos is not null)
                    {
                        mropePastPos = mropePastPos.Value + 1;
                    }

                    // Для M-RoPE моделей (Qwen2.5-VL) после mtmd_helper_eval_chunks передаём явный nPast (если доступен seq_pos_max)
                    // или pos=null с корректным seqId.
                    var rc = await DecodeRawBatchAsync(
                        executor.Context,
                        [(int)token],
                        offset: 0,
                        count: 1,
                        startPastPos: stepStartPast,
                        seqId: (int)conversation.ConversationId,
                        nPosPerEmbd,
                        outputLastLogit: true,
                        ct).ConfigureAwait(false);
                    if (rc == 1)
                    {
                        throw new InvalidOperationException("Недостаточно места в KV-кэше. Увеличьте ContextSize в настройках модели или сократите объём текста.");
                    }
                    if (rc != 0)
                    {
                        stopReason = $"Decode({rc})";
                        break;
                    }
                    useRawDecodeLoop = true;
                }
                else
                {
                    conversation.Prompt(token);
                }

                remaining--;
            }

            if (ct.IsCancellationRequested)
            {
                stopReason = "Cancelled";
            }

            if (phaseSw is not null)
            {
                var genMs = phaseSw.ElapsedMilliseconds;
                WriteLoadBreadcrumb($"[AudioTiming:{passLabel}] ctxInit={execInitMs}ms, loadMedia={mediaLoadMs}ms, firstInfer={firstInferMs}ms, gen={genMs}ms, sampled={sampledCount}, outChars={emittedChars}, stop={stopReason}");
            }

            _lastPassHadCorruptLogits = hasCorruptLogits;
            if (emittedChars == 0 && !ct.IsCancellationRequested)
            {
                _lastPassWasCleanEog = firstWasEog && !hasCorruptLogits;
                _lastEmptyDiagnostic = BuildEmptyDiagnostic(
                    passLabel,
                    promptTokenCount,
                    promptTail,
                    sampledCount,
                    firstTokenId,
                    firstTokenRaw,
                    firstWasEog,
                    stopReason,
                    hasCorruptLogits,
                    settings,
                    execParams,
                    weights,
                    vocab,
                    firstLogitSummary);
            }
        }
        finally
        {
            foreach (var embed in loadedEmbeds)
            {
                embed.Dispose();
            }
            loadedEmbeds.Clear();
            clipWeights?.ClearMedia();
        }
    }

    private async IAsyncEnumerable<string> RunDirectContextTextPassAsync(
        LLamaWeights weights,
        ModelParams runParams,
        string passLabel,
        AiChatRequest request,
        AppSettings settings,
        [EnumeratorCancellation] CancellationToken ct)
    {
        _lastEmptyDiagnostic = null;
        _lastPassWasCleanEog = false;
        _lastPassHadCorruptLogits = false;
        ClearRecentNativeLogs();

        var effectiveParams = runParams;
        if (request.History.Count == 0 &&
            (request.UserPrompt?.Length ?? 0) <= 800 &&
            (request.SystemPrompt?.Length ?? 0) <= 600 &&
            (request.OverrideMaxTokens ?? int.MaxValue) <= 256)
        {
            effectiveParams = runParams with
            {
                ContextSize = Math.Min(runParams.ContextSize ?? 4096u, 768u)
            };
        }

        using var context = weights.CreateContext(effectiveParams);
        var vocab = context.NativeHandle.ModelHandle.Vocab;
        var addBos = vocab.ShouldAddBOS;
        var tokens = PrepareTextTokensFittedToContext(weights, context, request, addBos);
        var tokenIds = Array.ConvertAll(tokens, t => (int)t);
        var promptTokenCount = tokens.Length;
        var promptPreview = FormatTokenPreview(tokens, vocab);

        var nPosPerEmbd = GetModelPosPerEmbd(weights);
        var maxBatch = Math.Max(1, checked((int)context.BatchSize));
        var nPast = 0;
        var lastOutputBatchIndex = 0;

        for (var offset = 0; offset < tokenIds.Length; offset += maxBatch)
        {
            var chunkLen = Math.Min(maxBatch, tokenIds.Length - offset);
            var isFinalChunk = (offset + chunkLen) >= tokenIds.Length;
            var rc = await DecodeRawBatchAsync(
                context,
                tokenIds,
                offset,
                chunkLen,
                startPastPos: nPast,
                seqId: 0,
                nPosPerEmbd,
                outputLastLogit: isFinalChunk,
                ct).ConfigureAwait(false);

            if (rc == 1)
            {
                throw new InvalidOperationException("Недостаточно места в KV-кэше. Увеличьте ContextSize в настройках модели или сократите объём текста.");
            }
            if (rc != 0)
            {
                throw new InvalidOperationException($"Ошибка декодирования llama.cpp (rc={rc}).");
            }

            nPast += chunkLen;
            if (isFinalChunk)
            {
                lastOutputBatchIndex = chunkLen - 1;
            }
        }

        using var sampler = new DefaultSamplingPipeline
        {
            Temperature = Math.Max(0.01f, request.OverrideTemperature ?? (settings.Temperature > 0f ? settings.Temperature : 0.3f)),
            TopP = settings.TopP > 0f ? settings.TopP : 0.9f,
            TopK = settings.TopK > 0 ? settings.TopK : 40,
            RepeatPenalty = settings.RepeatPenalty > 0f ? settings.RepeatPenalty : 1.1f
        };

        var decoder = new StreamingTokenDecoder(context)
        {
            DecodeSpecialTokens = false
        };

        var antiPrompts = new AntipromptProcessor(["<|im_end|>", "<|eot_id|>", "<end_of_turn>", "<|audio_eos|>", "<|endoftext|>", "</s>"]);
        var requestedMax = request.OverrideMaxTokens ?? Math.Clamp(settings.MaxTokens > 0 ? settings.MaxTokens : 1024, 64, 16384);
        var remaining = Math.Max(32, Math.Min(requestedMax, Math.Max(64, (int)context.ContextSize - tokens.Length - 16)));

        var sampledCount = 0;
        var emittedChars = 0;
        int? firstTokenId = null;
        var firstTokenRaw = string.Empty;
        var firstWasEog = false;
        var firstLogitSummary = string.Empty;
        var hasCorruptLogits = false;
        var stopReason = "MaxTokens";
        var sampleIndex = lastOutputBatchIndex;
        var oneTokenBuf = new int[1];

        while (remaining > 0 && !ct.IsCancellationRequested)
        {
            if (firstTokenId is null)
            {
                try
                {
                    var rawLogits = context.NativeHandle.GetLogitsIth(sampleIndex);
                    firstLogitSummary = InspectFirstTokenLogits(rawLogits, vocab, out hasCorruptLogits);
                }
                catch (Exception ex)
                {
                    firstLogitSummary = $"logitsErr={ex.Message}";
                }
            }

            var token = sampler.Sample(context.NativeHandle, sampleIndex);
            sampledCount++;
            var isEog = token.IsEndOfGeneration(vocab);

            if (firstTokenId is null)
            {
                firstTokenId = (int)token;
                firstWasEog = isEog;
                firstTokenRaw = EscapeControlChars(vocab.LLamaTokenToString(token, isSpecialToken: true) ?? $"id:{(int)token}");
            }

            if (isEog)
            {
                stopReason = "EOG";
                break;
            }

            decoder.Add(token);
            var delta = decoder.Read();
            if (!string.IsNullOrEmpty(delta))
            {
                if (delta.Contains("<|im_end|>", StringComparison.Ordinal) ||
                    delta.Contains("<|eot_id|>", StringComparison.Ordinal) ||
                    delta.Contains("<end_of_turn>", StringComparison.Ordinal) ||
                    delta.Contains("<|audio_eos|>", StringComparison.Ordinal) ||
                    delta.Contains("<|endoftext|>", StringComparison.Ordinal) ||
                    antiPrompts.Add(delta))
                {
                    stopReason = "Antiprompt";
                    break;
                }

                var cleanDelta = StripInvalidControlChars(delta);
                if (!string.IsNullOrEmpty(cleanDelta))
                {
                    emittedChars += cleanDelta.Length;
                    yield return cleanDelta;
                }
            }

            oneTokenBuf[0] = (int)token;
            var stepRc = await DecodeRawBatchAsync(
                context,
                oneTokenBuf,
                offset: 0,
                count: 1,
                startPastPos: nPast++,
                seqId: 0,
                nPosPerEmbd,
                outputLastLogit: true,
                ct).ConfigureAwait(false);
            if (stepRc == 1)
            {
                stopReason = "NoKvSlot";
                break;
            }
            if (stepRc != 0)
            {
                stopReason = $"Decode({stepRc})";
                break;
            }

            sampleIndex = 0;
            remaining--;
        }

        if (ct.IsCancellationRequested)
        {
            stopReason = "Cancelled";
        }

        _lastPassHadCorruptLogits = hasCorruptLogits;
        if (emittedChars == 0 && !ct.IsCancellationRequested)
        {
            _lastPassWasCleanEog = firstWasEog && !hasCorruptLogits;
            _lastEmptyDiagnostic = BuildEmptyDiagnostic(
                passLabel,
                promptTokenCount,
                promptPreview,
                sampledCount,
                firstTokenId,
                firstTokenRaw,
                firstWasEog,
                stopReason,
                hasCorruptLogits,
                settings,
                effectiveParams,
                weights,
                vocab,
                firstLogitSummary);
        }
    }

    private static string StripInvalidControlChars(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var buffer = new char[text.Length];
        var written = 0;
        foreach (var ch in text)
        {
            if (ch != '\0' && (ch == '\n' || ch == '\r' || ch == '\t' || !char.IsControl(ch)))
            {
                buffer[written++] = ch;
            }
        }

        return written == text.Length ? text : new string(buffer, 0, written);
    }

    private static bool TryGetLoadedLlamaHandle(out IntPtr llamaHandle)
    {
        lock (NativeInitSync)
        {
            if (LoadedNativeHandles.TryGetValue("llama", out llamaHandle) && llamaHandle != IntPtr.Zero)
            {
                return true;
            }
        }

        return System.Runtime.InteropServices.NativeLibrary.TryLoad("llama", out llamaHandle) && llamaHandle != IntPtr.Zero;
    }

    private static int GetModelPosPerEmbd(LLamaWeights weights)
    {
        try
        {
            if (TryGetLoadedLlamaHandle(out var llamaHandle) &&
                System.Runtime.InteropServices.NativeLibrary.TryGetExport(llamaHandle, "llama_model_n_pos_per_embd", out var fnPtr) &&
                fnPtr != IntPtr.Zero)
            {
                var handle = weights.NativeHandle;
                var addedRef = false;
                handle.DangerousAddRef(ref addedRef);
                try
                {
                    unsafe
                    {
                        var fn = (delegate* unmanaged[Cdecl]<IntPtr, int>)fnPtr;
                        var n = fn(handle.DangerousGetHandle());
                        if (n > 0)
                        {
                            return n;
                        }
                    }
                }
                finally
                {
                    if (addedRef)
                    {
                        handle.DangerousRelease();
                    }
                }
            }
        }
        catch
        {
            // Fallback по типу RoPE ниже
        }

        var ropeType = (int)weights.NativeHandle.RopeType;
        return ropeType is 8 or 40 ? 4 : 1;
    }

    private static bool TryGetSeqPosMax(LLamaContext context, int seqId, out int seqPosMax)
    {
        seqPosMax = -1;
        try
        {
            if (!TryGetLoadedLlamaHandle(out var llamaHandle))
            {
                return false;
            }

            var handle = context.NativeHandle;
            var addedRef = false;
            handle.DangerousAddRef(ref addedRef);
            try
            {
                var ctxPtr = handle.DangerousGetHandle();
                unsafe
                {
                    if (System.Runtime.InteropServices.NativeLibrary.TryGetExport(llamaHandle, "llama_get_memory", out var getMemPtr) &&
                        System.Runtime.InteropServices.NativeLibrary.TryGetExport(llamaHandle, "llama_memory_seq_pos_max", out var memSeqMaxPtr))
                    {
                        var getMem = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)getMemPtr;
                        var memSeqMax = (delegate* unmanaged[Cdecl]<IntPtr, int, int>)memSeqMaxPtr;
                        var memPtr = getMem(ctxPtr);
                        if (memPtr != IntPtr.Zero)
                        {
                            seqPosMax = memSeqMax(memPtr, seqId);
                            return seqPosMax >= 0;
                        }
                    }

                    if (System.Runtime.InteropServices.NativeLibrary.TryGetExport(llamaHandle, "llama_kv_self_seq_pos_max", out var kvSeqMaxPtr))
                    {
                        var kvSeqMax = (delegate* unmanaged[Cdecl]<IntPtr, int, int>)kvSeqMaxPtr;
                        seqPosMax = kvSeqMax(ctxPtr, seqId);
                        return seqPosMax >= 0;
                    }
                }
            }
            finally
            {
                if (addedRef)
                {
                    handle.DangerousRelease();
                }
            }
        }
        catch
        {
            // Игнорируем — останется fallback на pos=null
        }

        return false;
    }

    private static Task<int> DecodeRawBatchAsync(
        LLamaContext context,
        int[] tokens,
        int offset,
        int count,
        int? startPastPos,
        int seqId,
        int nPosPerEmbd,
        bool outputLastLogit,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var tokenSlice = new int[count];
            Array.Copy(tokens, offset, tokenSlice, 0, count);

            int[]? posArray = null;
            if (startPastPos is { } basePast)
            {
                posArray = new int[count * nPosPerEmbd];
                if (nPosPerEmbd <= 1)
                {
                    for (var i = 0; i < count; i++)
                    {
                        posArray[i] = basePast + i;
                    }
                }
                else
                {
                    // Section-major M-RoPE layout в llama.cpp: pos[j * n_tokens + i]
                    for (var j = 0; j < nPosPerEmbd; j++)
                    {
                        for (var i = 0; i < count; i++)
                        {
                            posArray[j * count + i] = j < 3 ? (basePast + i) : 0;
                        }
                    }
                }
            }

            var nSeqIdArray = new int[count];
            Array.Fill(nSeqIdArray, 1);

            var logitsArray = new sbyte[count];
            if (outputLastLogit && count > 0)
            {
                logitsArray[count - 1] = 1;
            }

            var handle = context.NativeHandle;
            var addedRef = false;
            handle.DangerousAddRef(ref addedRef);
            try
            {
                unsafe
                {
                    var localSeqId = seqId;
                    var seqPtrs = new nint[count];
                    fixed (int* pTokens = tokenSlice)
                    fixed (int* pPos = posArray)
                    fixed (int* pNSeqId = nSeqIdArray)
                    fixed (sbyte* pLogits = logitsArray)
                    {
                        var pSeq = &localSeqId;
                        for (var i = 0; i < count; i++)
                        {
                            seqPtrs[i] = (nint)pSeq;
                        }

                        fixed (nint* pSeqIds = seqPtrs)
                        {
                            var batch = new RawLlamaBatch
                            {
                                n_tokens = count,
                                token = pTokens,
                                embd = null,
                                pos = pPos,
                                n_seq_id = pNSeqId,
                                seq_id = (int**)pSeqIds,
                                logits = pLogits
                            };

                            return llama_decode_raw(handle.DangerousGetHandle(), batch);
                        }
                    }
                }
            }
            finally
            {
                if (addedRef)
                {
                    handle.DangerousRelease();
                }
            }
        }, ct);
    }

    private string BuildEmptyDiagnostic(
        string passLabel,
        int promptTokenCount,
        string promptPreview,
        int sampledCount,
        int? firstTokenId,
        string firstTokenRaw,
        bool firstWasEog,
        string stopReason,
        bool hasCorruptLogits,
        AppSettings settings,
        ModelParams runParams,
        LLamaWeights weights,
        SafeLlamaModelHandle.Vocabulary vocab,
        string firstLogitSummary)
    {
        string dllInfo;
        lock (NativeInitSync)
        {
            dllInfo = string.Join(";", LoadedNativePaths.Select(kv => $"{kv.Key}={Path.GetFileName(Path.GetDirectoryName(kv.Value))}"));
        }
        if (string.IsNullOrEmpty(dllInfo))
        {
            dllInfo = "unknown";
        }

        var bosText = vocab.BOS is { } bos ? ((int)bos).ToString() : "null";
        var eosText = vocab.EOS is { } eos ? ((int)eos).ToString() : "null";
        var eotText = vocab.EOT is { } eot ? ((int)eot).ToString() : "null";
        var nPosPerEmbd = GetModelPosPerEmbd(weights);
        var vocabMeta = $"vocab(n={vocab.Count}, bos={bosText}, eos={eosText}, eot={eotText}, addBos={vocab.ShouldAddBOS}, rope={weights.NativeHandle.RopeType}, nPosPerEmbd={nPosPerEmbd})";

        return $"[{passLabel}] 0 симв. (promptTokens={promptTokenCount}, tokens=[{promptPreview}], sampled={sampledCount}, " +
               $"first={firstTokenId?.ToString() ?? "none"} '{firstTokenRaw}', EOG={firstWasEog}, stop={stopReason}, corruptLogits={hasCorruptLogits}, " +
               $"backend={settings.LlamaBackend} [{dllInfo}], gpuLayers={runParams.GpuLayerCount}, fa={runParams.FlashAttention?.ToString() ?? "Auto"}, " +
               $"noKqv={runParams.NoKqvOffload}, kvUnified={runParams.KVUnified}, loadMode={runParams.LoadMode}, ubatch={runParams.UBatchSize}, " +
               $"{vocabMeta}, {firstLogitSummary}). ModelLog: {_modelLoadLogsSummary} | CtxLog: {_loadLogsSummary} | InferLog: {GetRecentNativeLogsSummary(8)}";
    }

    private static string InspectFirstTokenLogits(
        Span<float> logits,
        SafeLlamaModelHandle.Vocabulary vocab,
        out bool hasCorruptLogits)
    {
        var n = logits.Length;
        var nanCount = 0;
        var infCount = 0;
        var nonZeroCount = 0;

        var topIds = new int[5] { -1, -1, -1, -1, -1 };
        var topVals = new float[5]
        {
            float.NegativeInfinity,
            float.NegativeInfinity,
            float.NegativeInfinity,
            float.NegativeInfinity,
            float.NegativeInfinity
        };

        for (var i = 0; i < n; i++)
        {
            var v = logits[i];
            if (float.IsNaN(v))
            {
                nanCount++;
                continue;
            }
            if (float.IsInfinity(v))
            {
                infCount++;
                if (v > 0) nonZeroCount++;
                continue;
            }
            if (v != 0f)
            {
                nonZeroCount++;
            }

            if (v > topVals[4])
            {
                var insertAt = 4;
                while (insertAt > 0 && v > topVals[insertAt - 1])
                {
                    topVals[insertAt] = topVals[insertAt - 1];
                    topIds[insertAt] = topIds[insertAt - 1];
                    insertAt--;
                }
                topVals[insertAt] = v;
                topIds[insertAt] = i;
            }
        }

        hasCorruptLogits = nanCount > 0 || infCount > 0 || nonZeroCount == 0;

        var topParts = new List<string>(5);
        for (var k = 0; k < 5; k++)
        {
            if (topIds[k] < 0) continue;
            var piece = EscapeControlChars(vocab.LLamaTokenToString((LLamaToken)topIds[k], isSpecialToken: true) ?? $"id:{topIds[k]}");
            topParts.Add($"{topIds[k]} '{piece}':{topVals[k]:F2}");
        }

        var eosInfo = vocab.EOS is { } eos && (int)eos >= 0 && (int)eos < n
            ? $", eosLogit({(int)eos})={logits[(int)eos]:F2}"
            : string.Empty;

        return $"logits(n={n}, nan={nanCount}, inf={infCount}, nz={nonZeroCount}{eosInfo}, top5=[{string.Join(", ", topParts)}])";
    }

    private static string FormatTokenPreview(LLamaToken[] tokens, SafeLlamaModelHandle.Vocabulary vocab)
    {
        if (tokens.Length == 0)
        {
            return "empty";
        }

        const int maxTokensToShow = 64;
        var limit = Math.Min(tokens.Length, maxTokensToShow);
        var parts = new List<string>(limit + 1);
        for (var i = 0; i < limit; i++)
        {
            var raw = EscapeControlChars(vocab.LLamaTokenToString(tokens[i], isSpecialToken: true) ?? "?");
            parts.Add($"{i}:{(int)tokens[i]}:'{raw}'");
        }

        if (tokens.Length > maxTokensToShow)
        {
            parts.Add($"...(+{tokens.Length - maxTokensToShow} more)");
        }

        return string.Join(",", parts);
    }

    private static string EscapeControlChars(string text)
        => text.Replace("\r", "\\r", StringComparison.Ordinal)
               .Replace("\n", "\\n", StringComparison.Ordinal);

    private static LLamaToken[] PrepareTextTokensFittedToContext(
        LLamaWeights weights,
        LLamaContext context,
        AiChatRequest request,
        bool addBos)
    {
        var maxPromptTokens = Math.Max(256, (int)context.ContextSize - 256);
        var prompt = FormatPrompt(weights, request, 0, "<__media__>");
        var tokens = context.Tokenize(prompt, addBos, special: true);
        if (tokens.Length <= maxPromptTokens)
        {
            return tokens;
        }

        // 1. Сначала сбрасываем историю диалога, сохраняя текущий документ/вопрос
        var noHistoryReq = request with { History = [] };
        prompt = FormatPrompt(weights, noHistoryReq, 0, "<__media__>");
        tokens = context.Tokenize(prompt, addBos, special: true);
        if (tokens.Length <= maxPromptTokens)
        {
            return tokens;
        }

        // 2. Если даже один документ длиннее ContextSize — аккуратно усекаем UserPrompt с сохранением закрытия шаблона
        var ratio = (double)maxPromptTokens / tokens.Length * 0.85;
        var keepChars = Math.Max(200, (int)(noHistoryReq.UserPrompt.Length * ratio));
        if (keepChars < noHistoryReq.UserPrompt.Length)
        {
            var truncatedPrompt = noHistoryReq.UserPrompt[..keepChars] +
                                  "\n\n[... текст документа усечён под текущий ContextSize модели ...]";
            var fittedReq = noHistoryReq with { UserPrompt = truncatedPrompt };
            prompt = FormatPrompt(weights, fittedReq, 0, "<__media__>");
            tokens = context.Tokenize(prompt, addBos, special: true);
        }

        if (tokens.Length > maxPromptTokens)
        {
            return tokens.Take(maxPromptTokens).ToArray();
        }

        return tokens;
    }

    private static string FormatPrompt(LLamaWeights weights, AiChatRequest request, int imageCount, string mediaMarker)
    {
        var rawTemplate = weights.NativeHandle.GetTemplate(null, strict: false);
        var supportsThinkingTag = !string.IsNullOrWhiteSpace(rawTemplate) &&
                                  rawTemplate.Contains("<think>", StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(rawTemplate) &&
            rawTemplate.Contains("<|im_start|>", StringComparison.Ordinal))
        {
            return BuildChatMlPrompt(request, imageCount, mediaMarker, request.SuppressThinking && supportsThinkingTag);
        }

        var userBuilder = new StringBuilder();
        for (var i = 0; i < imageCount; i++)
        {
            userBuilder.Append(mediaMarker).Append('\n');
        }
        userBuilder.Append(request.UserPrompt.Trim());
        var finalUserPrompt = userBuilder.ToString();

        try
        {
            var template = new LLamaTemplate(weights.NativeHandle, strict: false)
            {
                AddAssistant = true
            };

            if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            {
                template.Add("system", request.SystemPrompt.Trim());
            }

            foreach (var turn in request.History)
            {
                if (string.IsNullOrWhiteSpace(turn.Text))
                {
                    continue;
                }

                var role = turn.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase)
                    ? "assistant"
                    : "user";
                template.Add(role, turn.Text);
            }

            template.Add("user", finalUserPrompt);
            var formatted = LLamaTemplate.Encoding.GetString(template.Apply()).TrimEnd('\0');
            if (!string.IsNullOrWhiteSpace(formatted))
            {
                if (request.SuppressThinking && supportsThinkingTag && !formatted.Contains("<think>", StringComparison.Ordinal))
                {
                    formatted += "<think>\n\n</think>\n\n";
                }
                return formatted;
            }
        }
        catch
        {
            // Fallback к ChatML, если в GGUF отсутствует встроенный chat_template или Jinja2 не распознан llama_chat_apply_template
        }

        return BuildChatMlPrompt(request, imageCount, mediaMarker, request.SuppressThinking && supportsThinkingTag);
    }

    private static string BuildChatMlPrompt(AiChatRequest request, int imageCount, string mediaMarker, bool injectNoThinkPrefill)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            sb.Append("<|im_start|>system\n");
            sb.Append(request.SystemPrompt.Trim());
            sb.Append("<|im_end|>\n");
        }

        foreach (var turn in request.History)
        {
            if (string.IsNullOrWhiteSpace(turn.Text))
            {
                continue;
            }
            var role = turn.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
            sb.Append($"<|im_start|>{role}\n{turn.Text}<|im_end|>\n");
        }

        sb.Append("<|im_start|>user\n");
        for (var i = 0; i < imageCount; i++)
        {
            sb.Append(mediaMarker).Append("\n");
        }
        sb.Append(request.UserPrompt.Trim());
        sb.Append("<|im_end|>\n<|im_start|>assistant\n");
        if (injectNoThinkPrefill)
        {
            sb.Append("<think>\n\n</think>\n\n");
        }
        return sb.ToString();
    }

    private static double EstimateModelMemoryMb(string modelPath, string? mmprojPath, int contextSize, int gpuLayers)
    {
        double fileMb = new FileInfo(modelPath).Length / (1024.0 * 1024.0);
        if (!string.IsNullOrWhiteSpace(mmprojPath) && File.Exists(mmprojPath))
        {
            fileMb += new FileInfo(mmprojPath).Length / (1024.0 * 1024.0);
        }

        double kvMb = contextSize * 0.14;
        if (gpuLayers == 0)
        {
            return 0;
        }

        return Math.Round(fileMb * 1.08 + kvMb, 1);
    }

    public static double GetCurrentProcessRamMb()
    {
        using var proc = Process.GetCurrentProcess();
        return Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
    }

    public void Dispose()
    {
        UnloadInternal();
        _lifecycleLock.Dispose();
        _inferLock.Dispose();
    }
}