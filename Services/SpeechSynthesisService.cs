using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Speech.Synthesis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LLama;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;
using QTranslateAI.Models;
using QTranslateAI.Native;

namespace QTranslateAI.Services;

public sealed class AudioDeviceInfo : System.ComponentModel.INotifyPropertyChanged
{
    public int DeviceIndex { get; }
    public string Name { get; }
    public string? LocalizationKey { get; }

    public string DisplayName => string.IsNullOrEmpty(LocalizationKey)
        ? Name
        : LocalizationService.Instance[LocalizationKey];

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public AudioDeviceInfo(int deviceIndex, string name, string? localizationKey = null)
    {
        DeviceIndex = deviceIndex;
        Name = name;
        LocalizationKey = localizationKey;
        if (!string.IsNullOrEmpty(localizationKey))
        {
            LocalizationService.Instance.LanguageChanged += (_, _) =>
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DisplayName)));
        }
    }

    public override string ToString() => DisplayName;
}

public sealed class SpeechSynthesisService : IDisposable
{
    private const int OrpheusCustomTokenBase = 128266; // <custom_token_10>
    private const int OrpheusStopTokenId = 128258;     // <custom_token_2>
    private const int SnacCodebookSize = 4096;
    private const int SnacSampleRate = 24000;

    private static readonly Regex CustomTokenRegex = new(@"<custom_token_(\d+)>", RegexOptions.Compiled);

    private readonly SemaphoreSlim _speakLock = new(1, 1);
    private readonly SemaphoreSlim _sileroLock = new(1, 1);
    private readonly SemaphoreSlim _orpheusLock = new(1, 1);
    private readonly CoreAudioDuckingService _duckingService;
    private readonly ExternalServerInferenceService _externalInference;

    private WaveOutEvent? _activeWaveOut;
    private volatile bool _isPlayingAudio;
    private long _lastPlaybackEndedTicks;

    // Silero ONNX (CPU) state
    private InferenceSession? _sileroSession;
    private string _loadedSileroPath = string.Empty;
    private string _loadedSileroVocabPath = string.Empty;
    private Dictionary<string, int> _sileroVocab = BuildDefaultSileroVocab();

    // Orpheus-3B-TTS + SNAC ONNX state
    private LLamaWeights? _orpheusWeights;
    private ModelParams? _orpheusParams;
    private InferenceSession? _snacSession;
    private string _loadedOrpheusModelPath = string.Empty;
    private string _loadedSnacPath = string.Empty;
    private bool _orpheusExternalActive;
    private string _loadedOrpheusExternalLabel = string.Empty;

    public bool IsSileroLoaded => _sileroSession is not null;
    public string LoadedSileroName => string.IsNullOrEmpty(_loadedSileroPath) ? string.Empty : Path.GetFileName(_loadedSileroPath);

    public bool IsOrpheusLoaded => (_orpheusWeights is not null || _orpheusExternalActive) && _snacSession is not null;
    public string LoadedOrpheusName => _orpheusExternalActive
        ? _loadedOrpheusExternalLabel
        : (string.IsNullOrEmpty(_loadedOrpheusModelPath) ? string.Empty : Path.GetFileName(_loadedOrpheusModelPath));

    public event EventHandler? TtsStateChanged;

    public bool IsEchoSuppressionActive(int tailMs = 300)
    {
        if (_isPlayingAudio)
        {
            return true;
        }

        var endedTicks = Interlocked.Read(ref _lastPlaybackEndedTicks);
        if (endedTicks == 0)
        {
            return false;
        }

        return (DateTime.UtcNow.Ticks - endedTicks) < TimeSpan.FromMilliseconds(tailMs).Ticks;
    }

    public static IReadOnlyList<string> SileroSpeakers { get; } = ["aidar", "baya", "kseniya", "xenia", "eugene"];
    public static int[] SileroSampleRates { get; } = [24000, 48000];
    public static IReadOnlyList<string> OrpheusSpeakers { get; } =
    [
        "tara", "leah", "jess", "leo", "dan", "mia", "zac", "zoe",
        "pierre", "amelie", "lucas", "jana", "thomas", "max", "maria", "carlos"
    ];
    public static IReadOnlyList<string> OrpheusLanguages { get; } = ["ru", "en", "de", "fr", "es", "zh", "ko", "ja"];

    public SpeechSynthesisService(
        CoreAudioDuckingService duckingService,
        ExternalServerInferenceService externalInference)
    {
        _duckingService = duckingService;
        _externalInference = externalInference;
    }

    public static IReadOnlyList<AudioDeviceInfo> GetOutputDevices()
    {
        var list = new List<AudioDeviceInfo>
        {
            new(-1, "Default Output Device", "Audio_DefaultOutput")
        };

        for (var i = 0; i < WaveOut.DeviceCount; i++)
        {
            var caps = WaveOut.GetCapabilities(i);
            list.Add(new AudioDeviceInfo(i, caps.ProductName));
        }

        return list;
    }

    public static bool IsPiperReady(AppSettings settings)
    {
        return !string.IsNullOrWhiteSpace(settings.PiperVoiceModelPath) &&
               File.Exists(settings.PiperVoiceModelPath) &&
               !string.IsNullOrWhiteSpace(settings.PiperExecutablePath) &&
               File.Exists(settings.PiperExecutablePath);
    }

    public static bool IsSileroConfigured(AppSettings settings)
    {
        return !string.IsNullOrWhiteSpace(settings.SileroModelPath) &&
               File.Exists(settings.SileroModelPath);
    }

    public static bool IsOrpheusConfigured(AppSettings settings)
    {
        var hasSnac = !string.IsNullOrWhiteSpace(settings.OrpheusSnacOnnxPath) &&
                      File.Exists(settings.OrpheusSnacOnnxPath);
        if (!hasSnac)
        {
            return false;
        }

        return settings.OrpheusUseExternalApi
            ? !string.IsNullOrWhiteSpace(settings.OrpheusExternalBaseUrl) &&
              !string.IsNullOrWhiteSpace(settings.OrpheusExternalModelName)
            : !string.IsNullOrWhiteSpace(settings.OrpheusModelPath) &&
              File.Exists(settings.OrpheusModelPath);
    }

    public static string GetTtsStatusSummary(AppSettings settings, LocalizationService? loc = null)
    {
        loc ??= LocalizationService.Instance;

        switch (settings.TtsEngine)
        {
            case TtsEngineType.Silero:
                if (IsSileroConfigured(settings))
                {
                    return $"{loc["Audio_SileroConnected"]}: {Path.GetFileName(settings.SileroModelPath)} ({settings.SileroSpeaker}, {settings.SileroSampleRate} Hz)";
                }
                return loc["Audio_SileroMissingModel"];

            case TtsEngineType.Orpheus3B:
                if (IsOrpheusConfigured(settings))
                {
                    var modelLabel = settings.OrpheusUseExternalApi
                        ? $"API: {settings.OrpheusExternalModelName}"
                        : Path.GetFileName(settings.OrpheusModelPath);
                    return $"{loc["Audio_OrpheusConnected"]}: {modelLabel} ({settings.OrpheusSpeaker})";
                }
                return loc["Audio_OrpheusMissingModel"];

            case TtsEngineType.Piper:
            default:
                var hasVoice = !string.IsNullOrWhiteSpace(settings.PiperVoiceModelPath) && File.Exists(settings.PiperVoiceModelPath);
                var hasExe = !string.IsNullOrWhiteSpace(settings.PiperExecutablePath) && File.Exists(settings.PiperExecutablePath);

                if (hasVoice && hasExe)
                {
                    var voiceName = Path.GetFileName(settings.PiperVoiceModelPath);
                    var jsonCfg = settings.PiperVoiceModelPath + ".json";
                    return File.Exists(jsonCfg)
                        ? $"{loc["Audio_PiperConnected"]}: {voiceName}"
                        : $"Piper ONNX ({voiceName}) — {loc["Audio_PiperMissingJson"]}: {Path.GetFileName(jsonCfg)}";
                }

                if (hasVoice && !hasExe)
                {
                    return $"{loc["Audio_PiperMissingExe"]} ({Path.GetFileName(settings.PiperVoiceModelPath)})";
                }

                if (!hasVoice && hasExe)
                {
                    return loc["Audio_PiperMissingVoice"];
                }

                return loc["Status_SystemSpeech"];
        }
    }

    public async Task LoadSileroModelAsync(string modelPath, string? vocabPath = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            throw new FileNotFoundException("Укажите файл ONNX-модели Silero TTS (*.onnx).", modelPath);
        }

        var resolvedVocab = ResolveSileroVocabPath(modelPath, vocabPath);

        await _sileroLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_sileroSession is not null &&
                string.Equals(_loadedSileroPath, modelPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_loadedSileroVocabPath, resolvedVocab, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _sileroSession?.Dispose();
            _sileroSession = null;

            var (session, vocab) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var opts = CreateCpuOnnxOptions();
                var sess = new InferenceSession(modelPath, opts);
                var map = LoadSileroVocab(resolvedVocab);
                return (sess, map);
            }, ct).ConfigureAwait(false);

            _sileroSession = session;
            _sileroVocab = vocab;
            _loadedSileroPath = modelPath;
            _loadedSileroVocabPath = resolvedVocab;
            TtsStateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _sileroLock.Release();
        }
    }

    public void UnloadSilero()
    {
        _sileroLock.Wait();
        try
        {
            _sileroSession?.Dispose();
            _sileroSession = null;
            _loadedSileroPath = string.Empty;
            _loadedSileroVocabPath = string.Empty;
            TtsStateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _sileroLock.Release();
        }
    }

    public async Task LoadOrpheusAsync(AppSettings settings, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(settings.OrpheusSnacOnnxPath) || !File.Exists(settings.OrpheusSnacOnnxPath))
        {
            throw new FileNotFoundException("Укажите файл ONNX-декодера SNAC (snac_24khz.onnx).", settings.OrpheusSnacOnnxPath);
        }

        if (settings.OrpheusUseExternalApi)
        {
            if (string.IsNullOrWhiteSpace(settings.OrpheusExternalBaseUrl) ||
                string.IsNullOrWhiteSpace(settings.OrpheusExternalModelName))
            {
                throw new InvalidOperationException("Укажите URL и имя модели Orpheus-3B-TTS для внешнего API.");
            }
        }
        else if (string.IsNullOrWhiteSpace(settings.OrpheusModelPath) || !File.Exists(settings.OrpheusModelPath))
        {
            throw new FileNotFoundException("Укажите файл модели Orpheus-3B-TTS (*.gguf).", settings.OrpheusModelPath);
        }

        await _orpheusLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_snacSession is null || !string.Equals(_loadedSnacPath, settings.OrpheusSnacOnnxPath, StringComparison.OrdinalIgnoreCase))
            {
                _snacSession?.Dispose();
                _snacSession = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    return new InferenceSession(settings.OrpheusSnacOnnxPath, CreateCpuOnnxOptions());
                }, ct).ConfigureAwait(false);
                _loadedSnacPath = settings.OrpheusSnacOnnxPath;
            }

            if (settings.OrpheusUseExternalApi)
            {
                _orpheusWeights?.Dispose();
                _orpheusWeights = null;
                _orpheusParams = null;
                _loadedOrpheusModelPath = string.Empty;
                _orpheusExternalActive = true;
                _loadedOrpheusExternalLabel = settings.OrpheusExternalModelName.Trim();
            }
            else
            {
                _orpheusExternalActive = false;
                _loadedOrpheusExternalLabel = string.Empty;

                var effectiveLayers = settings.LlamaBackend == LlamaBackendType.Cpu
                    ? 0
                    : LocalLLamaSharpService.ResolveEffectiveGpuLayerCount(
                        settings.OrpheusModelPath,
                        null,
                        settings.OrpheusGpuLayerCount,
                        2048);

                var needsReload = _orpheusWeights is null ||
                                  _orpheusParams is null ||
                                  !string.Equals(_loadedOrpheusModelPath, settings.OrpheusModelPath, StringComparison.OrdinalIgnoreCase) ||
                                  _orpheusParams.GpuLayerCount != effectiveLayers;

                if (needsReload)
                {
                    _orpheusWeights?.Dispose();
                    _orpheusWeights = null;
                    _orpheusParams = null;

                    var backendToUse = effectiveLayers > 0 ? LlamaBackendType.Cuda12 : LlamaBackendType.Cpu;
                    LocalLLamaSharpService.EnsureNativeBackendConfigured(backendToUse);

                    var loadMode = NativeApi.llama_supports_mmap()
                        ? LLamaLoadMode.MemoryMap
                        : LLamaLoadMode.None;

                    var modelParams = new ModelParams(settings.OrpheusModelPath)
                    {
                        ContextSize = 2048,
                        GpuLayerCount = effectiveLayers,
                        BatchSize = 256,
                        UBatchSize = 256,
                        FlashAttention = false,
                        NoKqvOffload = effectiveLayers == 0,
                        OpOffload = effectiveLayers == 0 ? false : null,
                        KVUnified = false,
                        LoadMode = loadMode,
                        Threads = Math.Max(2, Environment.ProcessorCount / 2)
                    };

                    _orpheusWeights = await LLamaWeights.LoadFromFileAsync(modelParams, ct).ConfigureAwait(false);
                    _orpheusParams = modelParams;
                    _loadedOrpheusModelPath = settings.OrpheusModelPath;
                }
            }

            TtsStateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _orpheusLock.Release();
        }
    }

    public async Task UnloadOrpheusAsync()
    {
        await _orpheusLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _orpheusWeights?.Dispose();
            _orpheusWeights = null;
            _orpheusParams = null;
            _snacSession?.Dispose();
            _snacSession = null;
            _loadedOrpheusModelPath = string.Empty;
            _loadedSnacPath = string.Empty;
            _orpheusExternalActive = false;
            _loadedOrpheusExternalLabel = string.Empty;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            TtsStateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _orpheusLock.Release();
        }
    }

    public async Task SpeakAsync(string text, AppSettings settings, CancellationToken ct = default)
    {
        await SpeakInternalAsync(text, settings, strictSelectedEngine: false, ct).ConfigureAwait(false);
    }

    public async Task TestEngineAsync(string text, AppSettings settings, CancellationToken ct = default)
    {
        await SpeakInternalAsync(text, settings, strictSelectedEngine: true, ct).ConfigureAwait(false);
    }

    private async Task SpeakInternalAsync(string text, AppSettings settings, bool strictSelectedEngine, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        await _speakLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            byte[] wavBytes;

            switch (settings.TtsEngine)
            {
                case TtsEngineType.Silero:
                    if (IsSileroConfigured(settings))
                    {
                        try
                        {
                            wavBytes = await SynthesizeWithSileroAsync(text, settings, ct).ConfigureAwait(false);
                        }
                        catch when (!strictSelectedEngine)
                        {
                            wavBytes = await SynthesizeWithSystemSpeechAsync(text, settings.TtsSpeed, ct).ConfigureAwait(false);
                        }
                    }
                    else if (strictSelectedEngine)
                    {
                        throw new FileNotFoundException("Выберите файл модели Silero ONNX (*.onnx).");
                    }
                    else
                    {
                        wavBytes = await SynthesizeWithSystemSpeechAsync(text, settings.TtsSpeed, ct).ConfigureAwait(false);
                    }
                    break;

                case TtsEngineType.Orpheus3B:
                    if (IsOrpheusConfigured(settings))
                    {
                        try
                        {
                            wavBytes = await SynthesizeWithOrpheusAsync(text, settings, ct).ConfigureAwait(false);
                        }
                        catch when (!strictSelectedEngine)
                        {
                            wavBytes = await SynthesizeWithSystemSpeechAsync(text, settings.TtsSpeed, ct).ConfigureAwait(false);
                        }
                    }
                    else if (strictSelectedEngine)
                    {
                        throw new InvalidOperationException("Укажите модель Orpheus (.gguf или внешний API) и ONNX-декодер snac_24khz.onnx.");
                    }
                    else
                    {
                        wavBytes = await SynthesizeWithSystemSpeechAsync(text, settings.TtsSpeed, ct).ConfigureAwait(false);
                    }
                    break;

                case TtsEngineType.Piper:
                default:
                    if (IsPiperReady(settings))
                    {
                        try
                        {
                            wavBytes = await SynthesizeWithPiperAsync(
                                text,
                                settings.PiperExecutablePath,
                                settings.PiperVoiceModelPath,
                                settings.TtsSpeed,
                                ct).ConfigureAwait(false);
                        }
                        catch when (!strictSelectedEngine)
                        {
                            wavBytes = await SynthesizeWithSystemSpeechAsync(text, settings.TtsSpeed, ct).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        wavBytes = await SynthesizeWithSystemSpeechAsync(text, settings.TtsSpeed, ct).ConfigureAwait(false);
                    }
                    break;
            }

            if (wavBytes.Length <= 44)
            {
                return;
            }

            if (settings.AutoDucking)
            {
                _duckingService.BeginDuck();
            }

            try
            {
                await PlayWavBytesAsync(wavBytes, settings.OutputDeviceIndex, settings.TtsVolume, ct).ConfigureAwait(false);
            }
            finally
            {
                if (settings.AutoDucking)
                {
                    _duckingService.EndDuck();
                }
            }
        }
        finally
        {
            _speakLock.Release();
        }
    }

    public void StopCurrentPlayback()
    {
        try
        {
            _activeWaveOut?.Stop();
        }
        catch
        {
            // Игнорируем остановку уже завершённого потока
        }
    }

    private async Task<byte[]> SynthesizeWithSileroAsync(string text, AppSettings settings, CancellationToken ct)
    {
        await LoadSileroModelAsync(settings.SileroModelPath, settings.SileroVocabPath, ct).ConfigureAwait(false);

        await _sileroLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = _sileroSession
                ?? throw new InvalidOperationException("ONNX-сессия Silero не инициализирована.");

            var sampleRate = settings.SileroSampleRate is 24000 or 48000 ? settings.SileroSampleRate : 48000;
            var speakerName = string.IsNullOrWhiteSpace(settings.SileroSpeaker) ? "xenia" : settings.SileroSpeaker.Trim();
            var speakerIndex = Array.FindIndex(SileroSpeakers.ToArray(), s => string.Equals(s, speakerName, StringComparison.OrdinalIgnoreCase));
            if (speakerIndex < 0)
            {
                speakerIndex = 3; // xenia fallback
            }

            var pcm = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var tokenIds = TokenizeForSilero(text, _sileroVocab);
                var inputs = BuildSileroOnnxInputs(session, tokenIds, speakerName, speakerIndex, sampleRate);

                using var results = session.Run(inputs);
                var firstOutput = results.FirstOrDefault()
                    ?? throw new InvalidOperationException("Модель Silero ONNX вернула пустой результат.");

                var rawAudio = firstOutput.AsEnumerable<float>().ToArray();
                if (rawAudio.Length == 0)
                {
                    return Array.Empty<float>();
                }

                var speed = Math.Clamp(settings.TtsSpeed, 0.05f, 2.0f);
                return MathF.Abs(speed - 1.0f) < 0.01f
                    ? rawAudio
                    : ResampleBySpeed(rawAudio, speed);
            }, ct).ConfigureAwait(false);

            return WrapFloatPcmAsWav(pcm, sampleRate);
        }
        finally
        {
            _sileroLock.Release();
        }
    }

    private async Task<byte[]> SynthesizeWithOrpheusAsync(string text, AppSettings settings, CancellationToken ct)
    {
        await LoadOrpheusAsync(settings, ct).ConfigureAwait(false);

        var speaker = string.IsNullOrWhiteSpace(settings.OrpheusSpeaker) ? "tara" : settings.OrpheusSpeaker.Trim();
        var cleanText = text.ReplaceLineEndings(" ").Trim();
        var prompt = $"<custom_token_3>{speaker}: {cleanText}<custom_token_4><custom_token_5>";

        List<int> snacCodes;
        if (settings.OrpheusUseExternalApi)
        {
            var rawOutput = await _externalInference.CompleteRawPromptAsync(
                settings.OrpheusExternalBaseUrl,
                settings.OrpheusExternalModelName,
                settings.ExternalApiKey,
                prompt,
                maxTokens: 1200,
                temperature: 0.6f,
                topP: 0.95f,
                repeatPenalty: 1.15f,
                ct).ConfigureAwait(false);

            snacCodes = ParseSnacCodesFromText(rawOutput);
        }
        else
        {
            snacCodes = await RunLocalOrpheusAsync(prompt, ct).ConfigureAwait(false);
        }

        if (snacCodes.Count < 7)
        {
            throw new InvalidOperationException("Orpheus-3B-TTS не сгенерировал корректные SNAC-токены аудио.");
        }

        await _orpheusLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snacSession = _snacSession
                ?? throw new InvalidOperationException("SNAC ONNX декодер не загружен.");

            var pcm = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var rawAudio = DecodeSnacToFloatPcm(snacSession, snacCodes);
                if (rawAudio.Length == 0)
                {
                    return Array.Empty<float>();
                }

                var speed = Math.Clamp(settings.TtsSpeed, 0.05f, 2.0f);
                return MathF.Abs(speed - 1.0f) < 0.01f
                    ? rawAudio
                    : ResampleBySpeed(rawAudio, speed);
            }, ct).ConfigureAwait(false);

            return WrapFloatPcmAsWav(pcm, SnacSampleRate);
        }
        finally
        {
            _orpheusLock.Release();
        }
    }

    private async Task<List<int>> RunLocalOrpheusAsync(string prompt, CancellationToken ct)
    {
        await _orpheusLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_orpheusWeights is null || _orpheusParams is null)
            {
                throw new InvalidOperationException("Локальная модель Orpheus-3B-TTS не загружена.");
            }

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var context = _orpheusWeights.CreateContext(_orpheusParams);
                var vocab = context.NativeHandle.ModelHandle.Vocab;

                var tokens = context.Tokenize(prompt, addBos: true, special: true);

                var batch = new LLamaBatch();
                for (var i = 0; i < tokens.Length; i++)
                {
                    batch.Add(tokens[i], i, LLamaSeqId.Zero, i == tokens.Length - 1);
                }

                var decodeRc = context.Decode(batch);
                if (decodeRc != DecodeResult.Ok)
                {
                    throw new InvalidOperationException($"Ошибка декодирования Orpheus prompt (rc={decodeRc}).");
                }

                using var sampler = new DefaultSamplingPipeline
                {
                    Temperature = 0.6f,
                    TopP = 0.95f,
                    TopK = 50,
                    RepeatPenalty = 1.15f
                };

                var codes = new List<int>(512);
                var nPast = tokens.Length;
                var maxGen = Math.Min(1400, (int)context.ContextSize - tokens.Length - 8);
                var sampleIndex = tokens.Length - 1;

                for (var step = 0; step < maxGen && !ct.IsCancellationRequested; step++)
                {
                    var tok = sampler.Sample(context.NativeHandle, sampleIndex);
                    var tokenId = (int)tok;
                    if (tok.IsEndOfGeneration(vocab) || tokenId == OrpheusStopTokenId)
                    {
                        break;
                    }

                    if (tokenId >= OrpheusCustomTokenBase)
                    {
                        var offset = tokenId - OrpheusCustomTokenBase;
                        if (offset < 7 * SnacCodebookSize)
                        {
                            codes.Add(offset);
                        }
                    }
                    else
                    {
                        var rawPiece = vocab.LLamaTokenToString(tok, isSpecialToken: true);
                        if (!string.IsNullOrEmpty(rawPiece))
                        {
                            if (rawPiece.Contains("<custom_token_2>", StringComparison.Ordinal))
                            {
                                break;
                            }

                            var m = CustomTokenRegex.Match(rawPiece);
                            if (m.Success && int.TryParse(m.Groups[1].Value, out var customIdx) && customIdx >= 10)
                            {
                                var offset = customIdx - 10;
                                if (offset < 7 * SnacCodebookSize)
                                {
                                    codes.Add(offset);
                                }
                            }
                        }
                    }

                    var nextBatch = new LLamaBatch();
                    nextBatch.Add(tok, nPast++, LLamaSeqId.Zero, true);
                    if (context.Decode(nextBatch) != DecodeResult.Ok)
                    {
                        break;
                    }

                    sampleIndex = 0;
                }

                return codes;
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _orpheusLock.Release();
        }
    }

    private static List<int> ParseSnacCodesFromText(string text)
    {
        var list = new List<int>();
        foreach (Match match in CustomTokenRegex.Matches(text))
        {
            if (int.TryParse(match.Groups[1].Value, out var idx) && idx >= 10)
            {
                var offset = idx - 10;
                if (offset < 7 * SnacCodebookSize)
                {
                    list.Add(offset);
                }
            }
        }
        return list;
    }

    private static float[] DecodeSnacToFloatPcm(InferenceSession snacSession, List<int> codes)
    {
        var frameCount = codes.Count / 7;
        if (frameCount == 0)
        {
            return Array.Empty<float>();
        }

        var l0 = new DenseTensor<long>(new[] { 1, frameCount });
        var l1 = new DenseTensor<long>(new[] { 1, frameCount * 2 });
        var l2 = new DenseTensor<long>(new[] { 1, frameCount * 4 });

        for (var f = 0; f < frameCount; f++)
        {
            var b = f * 7;
            // Нормализуем код внутри каждого codebook [0..4095], поддерживая оба формата (сдвинутый на band*4096 и без сдвига)
            l0[0, f] = NormalizeSnacCode(codes[b], 0);
            l1[0, 2 * f] = NormalizeSnacCode(codes[b + 1], 1);
            l2[0, 4 * f] = NormalizeSnacCode(codes[b + 2], 2);
            l2[0, 4 * f + 1] = NormalizeSnacCode(codes[b + 3], 3);
            l1[0, 2 * f + 1] = NormalizeSnacCode(codes[b + 4], 4);
            l2[0, 4 * f + 2] = NormalizeSnacCode(codes[b + 5], 5);
            l2[0, 4 * f + 3] = NormalizeSnacCode(codes[b + 6], 6);
        }

        var inputNames = snacSession.InputMetadata.Keys.ToList();
        if (inputNames.Count < 3)
        {
            throw new InvalidOperationException($"Ожидалось 3 входных тензора SNAC ONNX, получено {inputNames.Count}.");
        }

        string name0 = inputNames.FirstOrDefault(n => n.Contains('0')) ?? inputNames[0];
        string name1 = inputNames.FirstOrDefault(n => n.Contains('1')) ?? inputNames[1];
        string name2 = inputNames.FirstOrDefault(n => n.Contains('2')) ?? inputNames[2];

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(name0, l0),
            NamedOnnxValue.CreateFromTensor(name1, l1),
            NamedOnnxValue.CreateFromTensor(name2, l2)
        };

        using var outputs = snacSession.Run(inputs);
        var audioOut = outputs.FirstOrDefault()
            ?? throw new InvalidOperationException("Декодер SNAC ONNX вернул пустой аудиопоток.");

        return audioOut.AsEnumerable<float>().ToArray();
    }

    private static long NormalizeSnacCode(int offset, int bandIndex)
    {
        var bandBase = bandIndex * SnacCodebookSize;
        var val = offset >= bandBase ? offset - bandBase : offset;
        return Math.Clamp(val % SnacCodebookSize, 0, SnacCodebookSize - 1);
    }

    private static List<NamedOnnxValue> BuildSileroOnnxInputs(
        InferenceSession session,
        long[] tokenIds,
        string speakerName,
        int speakerIndex,
        int sampleRate)
    {
        var inputs = new List<NamedOnnxValue>();
        foreach (var kv in session.InputMetadata)
        {
            var name = kv.Key;
            var meta = kv.Value;
            var lower = name.ToLowerInvariant();

            if (lower is "sr" or "sample_rate" || lower.Contains("rate"))
            {
                if (meta.ElementDataType == TensorElementType.Int32)
                {
                    var t = new DenseTensor<int>(new[] { 1 });
                    t[0] = sampleRate;
                    inputs.Add(NamedOnnxValue.CreateFromTensor(name, t));
                }
                else
                {
                    var t = new DenseTensor<long>(new[] { 1 });
                    t[0] = sampleRate;
                    inputs.Add(NamedOnnxValue.CreateFromTensor(name, t));
                }
            }
            else if (lower.Contains("speaker") || lower is "sid")
            {
                if (meta.ElementDataType == TensorElementType.String)
                {
                    var t = new DenseTensor<string>(new[] { 1 });
                    t[0] = speakerName;
                    inputs.Add(NamedOnnxValue.CreateFromTensor(name, t));
                }
                else if (meta.ElementDataType == TensorElementType.Int32)
                {
                    var t = new DenseTensor<int>(new[] { 1 });
                    t[0] = speakerIndex;
                    inputs.Add(NamedOnnxValue.CreateFromTensor(name, t));
                }
                else
                {
                    var t = new DenseTensor<long>(new[] { 1 });
                    t[0] = speakerIndex;
                    inputs.Add(NamedOnnxValue.CreateFromTensor(name, t));
                }
            }
            else if (lower.Contains("length"))
            {
                if (meta.ElementDataType == TensorElementType.Int32)
                {
                    var t = new DenseTensor<int>(new[] { 1 });
                    t[0] = tokenIds.Length;
                    inputs.Add(NamedOnnxValue.CreateFromTensor(name, t));
                }
                else
                {
                    var t = new DenseTensor<long>(new[] { 1 });
                    t[0] = tokenIds.Length;
                    inputs.Add(NamedOnnxValue.CreateFromTensor(name, t));
                }
            }
            else if (lower.Contains("scale"))
            {
                var t = new DenseTensor<float>(new[] { 3 });
                t[0] = 0.667f;
                t[1] = 1.0f;
                t[2] = 0.8f;
                inputs.Add(NamedOnnxValue.CreateFromTensor(name, t));
            }
            else
            {
                // Основной вход токенов / символов
                if (meta.ElementDataType == TensorElementType.Int32)
                {
                    var t = new DenseTensor<int>(new[] { 1, tokenIds.Length });
                    for (var i = 0; i < tokenIds.Length; i++) t[0, i] = (int)tokenIds[i];
                    inputs.Add(NamedOnnxValue.CreateFromTensor(name, t));
                }
                else
                {
                    var t = new DenseTensor<long>(new[] { 1, tokenIds.Length });
                    for (var i = 0; i < tokenIds.Length; i++) t[0, i] = tokenIds[i];
                    inputs.Add(NamedOnnxValue.CreateFromTensor(name, t));
                }
            }
        }

        return inputs;
    }

    private static string ResolveSileroVocabPath(string modelPath, string? explicitVocabPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitVocabPath) && File.Exists(explicitVocabPath))
        {
            return explicitVocabPath;
        }

        var dir = Path.GetDirectoryName(modelPath);
        if (string.IsNullOrEmpty(dir))
        {
            return string.Empty;
        }

        var stem = Path.GetFileNameWithoutExtension(modelPath);
        string[] candidates =
        [
            Path.Combine(dir, stem + ".json"),
            Path.Combine(dir, stem + "_vocab.json"),
            Path.Combine(dir, "vocab.json"),
            Path.Combine(dir, "symbols.json"),
            Path.Combine(dir, "tokens.txt"),
            Path.Combine(dir, "vocab.txt")
        ];

        return candidates.FirstOrDefault(File.Exists) ?? string.Empty;
    }

    private static Dictionary<string, int> LoadSileroVocab(string vocabPath)
    {
        if (string.IsNullOrWhiteSpace(vocabPath) || !File.Exists(vocabPath))
        {
            return BuildDefaultSileroVocab();
        }

        try
        {
            var raw = File.ReadAllText(vocabPath, Encoding.UTF8);
            if (vocabPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var doc = JsonDocument.Parse(raw);
                var map = new Dictionary<string, int>(StringComparer.Ordinal);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var sourceObj = doc.RootElement;
                    if (sourceObj.TryGetProperty("symbols", out var symProp) && symProp.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    {
                        sourceObj = symProp;
                    }
                    else if (sourceObj.TryGetProperty("vocab", out var vocabProp) && vocabProp.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    {
                        sourceObj = vocabProp;
                    }

                    if (sourceObj.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in sourceObj.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var id))
                            {
                                map[prop.Name] = id;
                            }
                        }
                    }
                    else if (sourceObj.ValueKind == JsonValueKind.Array)
                    {
                        var idx = 0;
                        foreach (var el in sourceObj.EnumerateArray())
                        {
                            var s = el.GetString();
                            if (!string.IsNullOrEmpty(s))
                            {
                                map[s] = idx;
                            }
                            idx++;
                        }
                    }
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var idx = 0;
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var s = el.GetString();
                        if (!string.IsNullOrEmpty(s))
                        {
                            map[s] = idx;
                        }
                        idx++;
                    }
                }

                if (map.Count > 10)
                {
                    return map;
                }
            }
            else
            {
                var map = new Dictionary<string, int>(StringComparer.Ordinal);
                var lines = File.ReadAllLines(vocabPath, Encoding.UTF8);
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (string.IsNullOrEmpty(line)) continue;
                    var parts = line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && int.TryParse(parts[^1], out var parsedId))
                    {
                        map[parts[0]] = parsedId;
                    }
                    else
                    {
                        map[line] = i;
                    }
                }

                if (map.Count > 10)
                {
                    return map;
                }
            }
        }
        catch
        {
            // При некорректном файле словаря возвращаем встроенный словарь Silero
        }

        return BuildDefaultSileroVocab();
    }

    private static Dictionary<string, int> BuildDefaultSileroVocab()
    {
        const string symbols = "_~абвгдеёжзийклмнопрстуфхцчшщъыьэюяabcdefghijklmnopqrstuvwxyz0123456789 .,!?-:;\"()";
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < symbols.Length; i++)
        {
            map[symbols[i].ToString()] = i;
        }
        map[" "] = map.GetValueOrDefault(" ", 1);
        return map;
    }

    private static long[] TokenizeForSilero(string text, Dictionary<string, int> vocab)
    {
        var normalized = text.Trim().ToLowerInvariant();
        var ids = new List<long>(normalized.Length + 4);
        var spaceId = vocab.GetValueOrDefault(" ", 1);
        var padId = vocab.GetValueOrDefault("_", 0);

        ids.Add(padId);
        foreach (var ch in normalized)
        {
            var key = ch.ToString();
            if (vocab.TryGetValue(key, out var id))
            {
                ids.Add(id);
            }
            else if (char.IsWhiteSpace(ch))
            {
                ids.Add(spaceId);
            }
        }
        ids.Add(padId);
        return ids.ToArray();
    }

    private static SessionOptions CreateCpuOnnxOptions()
    {
        return new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            InterOpNumThreads = 1,
            IntraOpNumThreads = Math.Max(2, Environment.ProcessorCount / 2)
        };
    }

    private static float[] ResampleBySpeed(float[] input, float speed)
    {
        if (input.Length < 2 || MathF.Abs(speed - 1.0f) < 0.01f)
        {
            return input;
        }

        var outLen = Math.Max(1, (int)Math.Round(input.Length / speed));
        var output = new float[outLen];
        for (var i = 0; i < outLen; i++)
        {
            var srcPos = i * speed;
            var idx0 = Math.Min(input.Length - 1, (int)srcPos);
            var idx1 = Math.Min(input.Length - 1, idx0 + 1);
            var frac = srcPos - idx0;
            output[i] = input[idx0] * (1f - frac) + input[idx1] * frac;
        }
        return output;
    }

    private static byte[] WrapFloatPcmAsWav(float[] samples, int sampleRate)
    {
        using var ms = new MemoryStream(44 + samples.Length * 2);
        using var writer = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        var dataBytes = samples.Length * 2;
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);

        for (var i = 0; i < samples.Length; i++)
        {
            var clamped = Math.Clamp(samples[i], -1.0f, 1.0f);
            writer.Write((short)Math.Round(clamped * 32767.0f));
        }

        return ms.ToArray();
    }

    private static async Task<byte[]> SynthesizeWithPiperAsync(
        string text,
        string piperExe,
        string onnxModelPath,
        float speed,
        CancellationToken ct)
    {
        var tempWav = Path.Combine(Path.GetTempPath(), $"qtranslate_piper_{Guid.NewGuid():N}.wav");
        try
        {
            var clampedSpeed = Math.Clamp(speed, 0.05f, 2.0f);
            var lengthScale = (1.0f / clampedSpeed).ToString("0.00", CultureInfo.InvariantCulture);
            var psi = new ProcessStartInfo
            {
                FileName = piperExe,
                Arguments = $"--model \"{onnxModelPath}\" --length_scale {lengthScale} --output_file \"{tempWav}\"",
                RedirectStandardInput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Не удалось запустить процесс piper.exe.");

            await proc.StandardInput.WriteLineAsync(text.ReplaceLineEndings(" ")).ConfigureAwait(false);
            proc.StandardInput.Close();

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode != 0 || !File.Exists(tempWav))
            {
                throw new InvalidOperationException("Piper TTS завершился с ошибкой.");
            }

            return await File.ReadAllBytesAsync(tempWav, ct).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempWav))
            {
                try { File.Delete(tempWav); } catch { }
            }
        }
    }

    private static Task<byte[]> SynthesizeWithSystemSpeechAsync(string text, float speed, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                using var synth = new SpeechSynthesizer();
                using var ms = new MemoryStream();

                var clampedSpeed = Math.Clamp(speed, 0.05f, 2.0f);
                var rate = clampedSpeed >= 1.0f
                    ? (int)Math.Clamp(Math.Round((clampedSpeed - 1.0f) * 10.0f), 0, 10)
                    : (int)Math.Clamp(Math.Round((clampedSpeed - 1.0f) / 0.95f * 10.0f), -10, 0);

                synth.Rate = rate;
                synth.Volume = 100;
                synth.SetOutputToWaveStream(ms);
                synth.Speak(text);
                tcs.TrySetResult(ms.ToArray());
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        return tcs.Task;
    }

    private async Task PlayWavBytesAsync(byte[] wavBytes, int outputDeviceIndex, float volume, CancellationToken ct)
    {
        await using var ms = new MemoryStream(wavBytes);
        using var reader = new WaveFileReader(ms);
        var gain = Math.Clamp(volume, 0.0f, 2.0f);
        var sampleProvider = new GainLimiterSampleProvider(reader.ToSampleProvider(), gain);

        using var waveOut = new WaveOutEvent
        {
            DeviceNumber = outputDeviceIndex,
            Volume = 1.0f
        };

        _activeWaveOut = waveOut;
        var playbackTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        waveOut.PlaybackStopped += (_, _) => playbackTcs.TrySetResult();

        using var reg = ct.Register(() => waveOut.Stop());
        waveOut.Init(sampleProvider);
        _isPlayingAudio = true;
        waveOut.Play();

        try
        {
            await playbackTcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _isPlayingAudio = false;
            Interlocked.Exchange(ref _lastPlaybackEndedTicks, DateTime.UtcNow.Ticks);
            if (ReferenceEquals(_activeWaveOut, waveOut))
            {
                _activeWaveOut = null;
            }
        }
    }

    private sealed class GainLimiterSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly float _gain;

        public GainLimiterSampleProvider(ISampleProvider source, float gain)
        {
            _source = source;
            _gain = gain;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var read = _source.Read(buffer, offset, count);
            if (_gain == 1.0f)
            {
                return read;
            }

            const float knee = 0.92f;
            const float headroom = 0.08f;

            for (var i = 0; i < read; i++)
            {
                var s = buffer[offset + i] * _gain;
                var abs = MathF.Abs(s);
                if (abs > knee)
                {
                    s = MathF.Sign(s) * (knee + headroom * MathF.Tanh((abs - knee) / headroom));
                }

                buffer[offset + i] = Math.Clamp(s, -1.0f, 1.0f);
            }

            return read;
        }
    }

    public void Dispose()
    {
        StopCurrentPlayback();
        _duckingService.EndDuck();
        _sileroSession?.Dispose();
        _snacSession?.Dispose();
        _orpheusWeights?.Dispose();
        _speakLock.Dispose();
        _sileroLock.Dispose();
        _orpheusLock.Dispose();
    }
}