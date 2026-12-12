using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using QTranslateAI.Models;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace QTranslateAI.Services;

public sealed class AudioTranslationService : IDisposable
{
    private const int TargetSampleRate = 16000;
    private const int BytesPerSample16Bit = 2;
    private const float VadRmsThreshold = 0.014f;
    private const int PreRollBytes = TargetSampleRate * BytesPerSample16Bit * 300 / 1000;

    private readonly IAiInferenceService _aiService;
    private readonly SpeechSynthesisService _speechService;
    private readonly SettingsService _settingsService;

    private readonly SemaphoreSlim _whisperLifecycleLock = new(1, 1);

    private readonly record struct QueuedAudioSegment(DateTime CreatedUtc, byte[] WavBytes);

    private IWaveIn? _captureDevice;
    private BufferedWaveProvider? _resampleInputBuffer;
    private IWaveProvider? _pcm16WaveProvider;
    private WhisperFactory? _whisperFactory;
    private WhisperProcessor? _whisperProcessor;
    private string _loadedWhisperPath = string.Empty;
    private Channel<QueuedAudioSegment>? _segmentQueue;
    private Channel<string>? _ttsQueue;
    private CancellationTokenSource? _pipelineCts;
    private Task? _workerTask;
    private Task? _ttsWorkerTask;
    private SpeechPipelineMode _activePipelineMode = SpeechPipelineMode.ClassicThreeStage;
    private AudioCaptureSourceType _activeCaptureSource = AudioCaptureSourceType.SystemLoopback;
    private readonly object _ttsEchoLock = new();
    private readonly Queue<(DateTime Utc, string Normalized)> _recentTtsEchoes = new();

    // Состояние VAD-буфера (защищено _vadLock)
    private readonly object _vadLock = new();
    private readonly Queue<byte> _preRoll = new();
    private readonly MemoryStream _activeSpeechStream = new();
    private DateTime _speechStartedUtc;
    private DateTime _lastVoiceDetectedUtc;
    private bool _inSpeech;

    public bool IsListening { get; private set; }
    public bool IsWhisperLoaded => _whisperFactory is not null;
    public string LoadedWhisperModelName => string.IsNullOrEmpty(_loadedWhisperPath) ? string.Empty : Path.GetFileName(_loadedWhisperPath);
    public double EstimatedWhisperRamMb { get; private set; }

    public event EventHandler<double>? LevelChanged;
    public event EventHandler<SubtitleItem>? SubtitleProduced;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<string>? ErrorOccurred;
    public event EventHandler? WhisperStateChanged;

    public AudioTranslationService(
        IAiInferenceService aiService,
        SpeechSynthesisService speechService,
        SettingsService settingsService)
    {
        _aiService = aiService;
        _speechService = speechService;
        _settingsService = settingsService;
    }

    public static IReadOnlyList<AudioDeviceInfo> GetMicrophoneDevices()
    {
        var list = new List<AudioDeviceInfo>();
        for (var i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            var caps = WaveInEvent.GetCapabilities(i);
            list.Add(new AudioDeviceInfo(i, caps.ProductName));
        }

        if (list.Count == 0)
        {
            list.Add(new AudioDeviceInfo(0, "No Microphone Detected", "Audio_NoMic"));
        }

        return list;
    }

    public async Task LoadWhisperModelAsync(string modelPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            throw new FileNotFoundException("Укажите корректный файл звуковой модели Whisper (ggml-*.bin).", modelPath);
        }

        if (IsListening && !string.Equals(_loadedWhisperPath, modelPath, StringComparison.OrdinalIgnoreCase))
        {
            await StopAsync().ConfigureAwait(false);
        }

        await _whisperLifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_whisperFactory is not null &&
                string.Equals(_loadedWhisperPath, modelPath, StringComparison.OrdinalIgnoreCase))
            {
                WhisperStateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            await DisposeWhisperProcessorAsync().ConfigureAwait(false);
            _whisperFactory?.Dispose();
            _whisperFactory = null;
            _loadedWhisperPath = string.Empty;
            EstimatedWhisperRamMb = 0;

            var factory = await Task.Run(() => WhisperFactory.FromPath(modelPath), ct).ConfigureAwait(false);
            _whisperFactory = factory;
            _loadedWhisperPath = modelPath;
            EstimatedWhisperRamMb = Math.Round(new FileInfo(modelPath).Length / (1024.0 * 1024.0) * 1.15, 1);
            WritePipelineDiagnostic($"[Whisper] Loaded '{Path.GetFileName(modelPath)}' | runtime={RuntimeOptions.LoadedLibrary?.ToString() ?? "Unknown"} | info={WhisperFactory.GetRuntimeInfo()}");
            WhisperStateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _whisperLifecycleLock.Release();
        }
    }

    public async Task UnloadWhisperModelAsync()
    {
        if (IsListening)
        {
            await StopAsync().ConfigureAwait(false);
        }

        await _whisperLifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeWhisperProcessorAsync().ConfigureAwait(false);
            _whisperFactory?.Dispose();
            _whisperFactory = null;
            _loadedWhisperPath = string.Empty;
            EstimatedWhisperRamMb = 0;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            WhisperStateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _whisperLifecycleLock.Release();
        }
    }

    public async Task StartAsync(AppSettings settings)
    {
        if (IsListening)
        {
            return;
        }

        _activePipelineMode = settings.SpeechPipelineMode;
        _activeCaptureSource = settings.AudioSourceType;

        if (_activePipelineMode == SpeechPipelineMode.ClassicThreeStage)
        {
            if (string.IsNullOrWhiteSpace(settings.WhisperModelPath) || !File.Exists(settings.WhisperModelPath))
            {
                throw new FileNotFoundException("Укажите корректный файл модели Whisper (ggml-*.bin).", settings.WhisperModelPath);
            }

            await LoadWhisperModelAsync(settings.WhisperModelPath).ConfigureAwait(false);

            var threads = Math.Clamp(Environment.ProcessorCount - 2, 4, 12);
            var builder = _whisperFactory!.CreateBuilder()
                .WithThreads(threads)
                .WithNoContext()
                .WithSingleSegment()
                .WithTemperature(0.0f)
                .WithTemperatureInc(0.0f)
                .WithNoSpeechThreshold(0.55f);
            if (RuntimeOptions.LoadedLibrary is RuntimeLibrary.Cpu or RuntimeLibrary.CpuNoAvx)
            {
                // На CPU вместо 30-секундного окна (1500) кодируем окно 384 (~7.6с) — ускоряет ggml-small в ~4 раза
                builder = builder.WithAudioContextSize(384);
            }
            builder = builder.WithGreedySamplingStrategy().ParentBuilder;
            builder = string.IsNullOrWhiteSpace(settings.SpeechSourceLanguageCode) || settings.SpeechSourceLanguageCode == "auto"
                ? builder.WithLanguage("auto")
                : builder.WithLanguage(settings.SpeechSourceLanguageCode);
            _whisperProcessor = builder.Build();
        }
        else
        {
            await DisposeWhisperProcessorAsync().ConfigureAwait(false);
        }

        _pipelineCts = new CancellationTokenSource();
        var ct = _pipelineCts.Token;

        // Очередь на 1 самый свежий сегмент (DropOldest): не копит отставание в 2–3 реплики при просмотре фильмов
        _segmentQueue = Channel.CreateBounded<QueuedAudioSegment>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _ttsQueue = Channel.CreateBounded<string>(new BoundedChannelOptions(2)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        try
        {
            _captureDevice = settings.AudioSourceType == AudioCaptureSourceType.SystemLoopback
                ? await Task.Run(() => (IWaveIn)new WasapiLoopbackCapture()).ConfigureAwait(false)
                : new WaveInEvent
                {
                    DeviceNumber = Math.Clamp(settings.MicrophoneDeviceIndex, 0, Math.Max(0, WaveInEvent.DeviceCount - 1)),
                    WaveFormat = new WaveFormat(48000, 16, 1),
                    BufferMilliseconds = 50
                };

            _resampleInputBuffer = new BufferedWaveProvider(_captureDevice.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false
            };

            var sampleProvider = _resampleInputBuffer.ToSampleProvider();
            ISampleProvider monoProvider = sampleProvider.WaveFormat.Channels switch
            {
                1 => sampleProvider,
                2 => new StereoToMonoSampleProvider(sampleProvider),
                _ => new MultiChannelToMonoSampleProvider(sampleProvider)
            };
            var resampler = new WdlResamplingSampleProvider(monoProvider, TargetSampleRate);
            _pcm16WaveProvider = resampler.ToWaveProvider16();

            ResetVadState();
            _captureDevice.DataAvailable += OnAudioDataAvailable;
            _captureDevice.RecordingStopped += OnRecordingStopped;

            _captureDevice.StartRecording();
            _ttsWorkerTask = Task.Run(() => ProcessTtsQueueAsync(ct), ct);
            _workerTask = Task.Run(() => ProcessSegmentQueueAsync(ct), ct);
            IsListening = true;
        }
        catch
        {
            _segmentQueue?.Writer.TryComplete();
            _ttsQueue?.Writer.TryComplete();
            _pipelineCts?.Cancel();
            await CleanupResourcesAsync(disposeFactory: false).ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync()
    {
        if (!IsListening)
        {
            return;
        }

        IsListening = false;
        FlushVadRemainder();

        try
        {
            _captureDevice?.StopRecording();
        }
        catch
        {
            // Игнорируем повторную остановку устройства
        }

        _segmentQueue?.Writer.TryComplete();
        _ttsQueue?.Writer.TryComplete();
        _pipelineCts?.Cancel();
        _speechService.StopCurrentPlayback();

        var tasks = new List<Task>(2);
        if (_workerTask is not null) tasks.Add(_workerTask);
        if (_ttsWorkerTask is not null) tasks.Add(_ttsWorkerTask);

        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Штатное завершение прослушивания
            }
        }

        await CleanupResourcesAsync(disposeFactory: false).ConfigureAwait(false);
        LevelChanged?.Invoke(this, 0);
    }

    private void OnAudioDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_resampleInputBuffer is null || _pcm16WaveProvider is null || e.BytesRecorded <= 0)
        {
            return;
        }

        _resampleInputBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);

        var buffer = new byte[16384];
        int read;
        while ((read = _pcm16WaveProvider.Read(buffer, 0, buffer.Length)) > 0)
        {
            ProcessPcm16Frame(buffer, read);
        }
    }

    private void ProcessPcm16Frame(byte[] pcmBytes, int byteCount)
    {
        var rms = CalculatePcm16Rms(pcmBytes, byteCount);
        LevelChanged?.Invoke(this, Math.Clamp(rms * 6.0, 0.0, 1.0));

        var now = DateTime.UtcNow;

        // В режиме SystemLoopback запрещаем VAD записывать собственную озвучку TTS (исключает самозацикливание перевода)
        if (_activeCaptureSource == AudioCaptureSourceType.SystemLoopback && _speechService.IsEchoSuppressionActive(300))
        {
            lock (_vadLock)
            {
                _preRoll.Clear();
                if (_inSpeech)
                {
                    var minFlushMs = _activePipelineMode == SpeechPipelineMode.DirectAudioLlm ? 950 : 450;
                    if ((now - _speechStartedUtc).TotalMilliseconds >= minFlushMs)
                    {
                        EmitCurrentVadSegment();
                    }
                    else
                    {
                        _activeSpeechStream.SetLength(0);
                        _inSpeech = false;
                    }
                }
            }
            return;
        }

        var isVoice = rms >= VadRmsThreshold;

        // В LLamaSharp 0.30.0 (mtmd) аудио-энкодер дополняет каждый клип до 30с, поэтому в режиме DirectAudioLlm
        // собираем полные фразы (1.0–4.2с), а в режиме Whisper+LLM держим короткие быстрые чанки для минимальной задержки в фильмах.
        var pauseFlushMs = _activePipelineMode == SpeechPipelineMode.DirectAudioLlm ? 450 : 220;
        var minSpeechMs = _activePipelineMode == SpeechPipelineMode.DirectAudioLlm ? 950 : 450;
        var maxSpeechMs = _activePipelineMode == SpeechPipelineMode.DirectAudioLlm ? 4200 : 1800;

        lock (_vadLock)
        {
            if (!_inSpeech)
            {
                for (var i = 0; i < byteCount; i++)
                {
                    _preRoll.Enqueue(pcmBytes[i]);
                    while (_preRoll.Count > PreRollBytes)
                    {
                        _preRoll.Dequeue();
                    }
                }

                if (isVoice)
                {
                    _inSpeech = true;
                    _speechStartedUtc = now;
                    _lastVoiceDetectedUtc = now;

                    while (_preRoll.Count > 0)
                    {
                        _activeSpeechStream.WriteByte(_preRoll.Dequeue());
                    }
                    _activeSpeechStream.Write(pcmBytes, 0, byteCount);
                }

                return;
            }

            _activeSpeechStream.Write(pcmBytes, 0, byteCount);
            if (isVoice)
            {
                _lastVoiceDetectedUtc = now;
            }

            var speechDurationMs = (now - _speechStartedUtc).TotalMilliseconds;
            var silenceDurationMs = (now - _lastVoiceDetectedUtc).TotalMilliseconds;

            var pauseReached = silenceDurationMs >= pauseFlushMs && speechDurationMs >= minSpeechMs;
            var maxLengthReached = speechDurationMs >= maxSpeechMs;

            if (pauseReached || maxLengthReached)
            {
                EmitCurrentVadSegment();
            }
            else if (silenceDurationMs >= pauseFlushMs * 2 && speechDurationMs < minSpeechMs)
            {
                var minTailMs = _activePipelineMode == SpeechPipelineMode.DirectAudioLlm ? 700 : 400;
                if (speechDurationMs >= minTailMs)
                {
                    EmitCurrentVadSegment();
                }
                else
                {
                    // Короткий клик/шум без связной речи сбрасываем
                    _activeSpeechStream.SetLength(0);
                    _inSpeech = false;
                }
            }
        }
    }

    private void EmitCurrentVadSegment()
    {
        if (_activeSpeechStream.Length == 0)
        {
            _inSpeech = false;
            return;
        }

        var pcm = _activeSpeechStream.ToArray();
        _activeSpeechStream.SetLength(0);
        _inSpeech = false;
        _segmentQueue?.Writer.TryWrite(new QueuedAudioSegment(DateTime.UtcNow, WrapPcm16AsWav(pcm, TargetSampleRate)));
    }

    private void FlushVadRemainder()
    {
        lock (_vadLock)
        {
            var minBytes = TargetSampleRate * BytesPerSample16Bit * 450 / 1000;
            if (_inSpeech && _activeSpeechStream.Length >= minBytes)
            {
                EmitCurrentVadSegment();
            }
            else
            {
                ResetVadState();
            }
        }
    }

    private void ResetVadState()
    {
        lock (_vadLock)
        {
            _preRoll.Clear();
            _activeSpeechStream.SetLength(0);
            _inSpeech = false;
        }
    }

    private async Task ProcessSegmentQueueAsync(CancellationToken ct)
    {
        if (_segmentQueue is null)
        {
            return;
        }

        var lastLoggedError = string.Empty;

        await foreach (var segment in _segmentQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var settings = _settingsService.Current;
                if (_activePipelineMode == SpeechPipelineMode.DirectAudioLlm)
                {
                    await ProcessDirectAudioChunkAsync(segment.WavBytes, settings, ct).ConfigureAwait(false);
                }
                else
                {
                    await ProcessClassicWhisperChunkAsync(segment.WavBytes, settings, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex.Message);

                if (!string.Equals(lastLoggedError, ex.Message, StringComparison.Ordinal))
                {
                    lastLoggedError = ex.Message;
                    WritePipelineDiagnostic($"[Speech:{_activePipelineMode}] {ex.Message}");
                    SubtitleProduced?.Invoke(
                        this,
                        new SubtitleItem(
                            DateTime.Now.ToString("HH:mm:ss"),
                            _activePipelineMode == SpeechPipelineMode.DirectAudioLlm ? "[Ошибка Audio-LLM]" : "[Ошибка перевода]",
                            ex.Message));
                }

                if (ex is InvalidOperationException &&
                    (ex.Message.Contains("аудио-энкодер", StringComparison.OrdinalIgnoreCase) ||
                     ex.Message.Contains("mmproj", StringComparison.OrdinalIgnoreCase)))
                {
                    break;
                }
            }
        }
    }

    private static void WritePipelineDiagnostic(string line)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "qtranslate_load.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {line}{Environment.NewLine}");
        }
        catch
        {
            // Игнорируем ошибки записи диагностики
        }
    }

    private async Task ProcessClassicWhisperChunkAsync(byte[] wavBytes, AppSettings settings, CancellationToken ct)
    {
        if (_whisperProcessor is null)
        {
            return;
        }

        var totalSw = Stopwatch.StartNew();
        var sec = Math.Max(0.1, (wavBytes.Length - 44) / (double)(TargetSampleRate * BytesPerSample16Bit));
        StatusChanged?.Invoke(this, $"Whisper STT ({sec:0.0}s)...");

        await using var wavStream = new MemoryStream(wavBytes);
        var transcriptBuilder = new StringBuilder();

        await foreach (var segment in _whisperProcessor.ProcessAsync(wavStream, ct).ConfigureAwait(false))
        {
            var text = segment.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(text) && !IsWhisperArtifact(text))
            {
                transcriptBuilder.Append(text).Append(' ');
            }
        }
        var sttMs = totalSw.ElapsedMilliseconds;

        var original = CleanWhisperTranscript(transcriptBuilder.ToString());
        if (string.IsNullOrWhiteSpace(original))
        {
            StatusChanged?.Invoke(this, $"Whisper ({sttMs} ms): фоновый звук / тишина — ожидание...");
            return;
        }

        if (IsRecentTtsEcho(original))
        {
            StatusChanged?.Invoke(this, $"Whisper ({sttMs} ms): эхо собственной озвучки пропущено");
            return;
        }

        var targetLang = string.IsNullOrWhiteSpace(settings.SpeechTargetLanguage)
            ? "Русский"
            : settings.SpeechTargetLanguage;
        StatusChanged?.Invoke(this, $"LLM перевод ({sttMs} ms): {TruncateStatus(original, 38)}");

        var llmSw = Stopwatch.StartNew();
        var req = new AiChatRequest(
            SystemPrompt: $"Ты синхронный переводчик речи. Переведи фразу на язык '{targetLang}' кратко, естественно и точно, без вводных слов и пояснений.",
            History: [],
            UserPrompt: original,
            OverrideMaxTokens: 96,
            OverrideTemperature: 0.1f,
            SuppressThinking: true);

        var fullBuilder = new StringBuilder();
        var phraseBuffer = new StringBuilder();
        var insideThink = false;

        await foreach (var token in _aiService.StreamChatAsync(req, settings, ct).ConfigureAwait(false))
        {
            fullBuilder.Append(token);

            if (token.Contains("<think>", StringComparison.OrdinalIgnoreCase))
            {
                insideThink = true;
            }
            if (insideThink)
            {
                if (token.Contains("</think>", StringComparison.OrdinalIgnoreCase))
                {
                    insideThink = false;
                }
                continue;
            }

            phraseBuffer.Append(token);

            if (settings.EnableTtsOutput && ContainsSentenceBoundary(phraseBuffer))
            {
                var readyPhrase = StripThinkTags(phraseBuffer.ToString()).Trim();
                phraseBuffer.Clear();
                if (HasLetterOrDigit(readyPhrase) && !IsWhisperArtifact(readyPhrase))
                {
                    EnqueueTtsPhrase(readyPhrase);
                }
            }
        }

        var tailPhrase = StripThinkTags(phraseBuffer.ToString()).Trim();
        if (settings.EnableTtsOutput && HasLetterOrDigit(tailPhrase) && !IsWhisperArtifact(tailPhrase))
        {
            EnqueueTtsPhrase(tailPhrase);
        }

        var translated = StripThinkTags(fullBuilder.ToString()).Trim();
        if (!HasLetterOrDigit(translated))
        {
            StatusChanged?.Invoke(this, "LLM вернула пустой перевод.");
            return;
        }

        var llmMs = llmSw.ElapsedMilliseconds;
        var totalMs = totalSw.ElapsedMilliseconds;
        WritePipelineDiagnostic($"[Whisper+LLM] {sec:0.0}s | stt={sttMs}ms, llm={llmMs}ms, total={totalMs}ms | '{TruncateStatus(original, 40)}' -> '{TruncateStatus(translated, 40)}'");
        SubtitleProduced?.Invoke(this, new SubtitleItem(DateTime.Now.ToString("HH:mm:ss"), original, translated));
        StatusChanged?.Invoke(this, $"Переведено ({totalMs} ms) -> {TruncateStatus(translated, 36)}");
    }

    private async Task ProcessDirectAudioChunkAsync(byte[] wavBytes, AppSettings settings, CancellationToken ct)
    {
        var targetLang = string.IsNullOrWhiteSpace(settings.SpeechTargetLanguage)
            ? "Русский"
            : settings.SpeechTargetLanguage;
        var expectRussian = IsRussianTargetLanguage(targetLang);
        var promptLang = MapTargetLanguageForAudioPrompt(targetLang);

        var sec = Math.Max(0.1, (wavBytes.Length - 44) / (double)(TargetSampleRate * BytesPerSample16Bit));
        StatusChanged?.Invoke(this, $"Audio-LLM ({sec:0.0}s) -> {targetLang}...");
        var sw = Stopwatch.StartNew();
        var normalizedWav = NormalizeWavPeakForAudioLlm(wavBytes);

        var systemPrompt = $"You are a simultaneous speech translator. Listen carefully to the spoken dialogue in the audio clip and translate it directly and naturally into {promptLang}. Output ONLY the {promptLang} translation without labels, quotes, <think> tags, or explanations.";
        var userPrompt = $"Translate the spoken words in this audio clip into {promptLang}:";

        var req = new AiChatRequest(
            SystemPrompt: systemPrompt,
            History: [],
            UserPrompt: userPrompt,
            OverrideMaxTokens: 128,
            OverrideTemperature: 0.15f,
            AudioWavClips: [normalizedWav],
            SuppressThinking: true);

        var fullBuilder = new StringBuilder();
        var phraseBuffer = new StringBuilder();
        var insideThink = false;
        var streamedAnyTts = false;

        await foreach (var token in _aiService.StreamChatAsync(req, settings, ct).ConfigureAwait(false))
        {
            fullBuilder.Append(token);

            if (token.Contains("<think>", StringComparison.OrdinalIgnoreCase))
            {
                insideThink = true;
            }
            if (insideThink)
            {
                if (token.Contains("</think>", StringComparison.OrdinalIgnoreCase))
                {
                    insideThink = false;
                }
                continue;
            }

            phraseBuffer.Append(token);

            if (settings.EnableTtsOutput && ContainsSentenceBoundary(phraseBuffer))
            {
                // Если ждём русский перевод, не озвучиваем английские предложения до проверки/доперевода
                if (!expectRussian || ContainsCyrillic(phraseBuffer.ToString()))
                {
                    var readyPhrase = StripThinkTags(phraseBuffer.ToString()).Trim();
                    phraseBuffer.Clear();
                    if (HasLetterOrDigit(readyPhrase) && !IsWhisperArtifact(readyPhrase))
                    {
                        EnqueueTtsPhrase(readyPhrase);
                        streamedAnyTts = true;
                    }
                }
            }
        }

        var fullTranslation = CleanAudioLlmOutput(fullBuilder.ToString());
        if (!HasLetterOrDigit(fullTranslation) || IsWhisperArtifact(fullTranslation))
        {
            var rawPreview = fullBuilder.Length > 0
                ? $" raw='{TruncateStatus(fullBuilder.ToString().Replace("\r", "").Replace("\n", "\\n"), 60)}'"
                : string.Empty;
            WritePipelineDiagnostic($"[Audio-LLM] {sec:0.0}s -> {sw.ElapsedMilliseconds}ms | EMPTY/SILENCE{rawPreview}");
            StatusChanged?.Invoke(this, $"Audio-LLM ({sw.ElapsedMilliseconds} ms): тишина / нет речи — ждём...");
            return;
        }

        var subtitleOriginal = $"[Audio-LLM {sec:0.0}s]";
        var usedTextFallback = false;

        // Если 3B Audio-LLM вместо перевода выдала английский ASR-текст (или "Перевод: English..."),
        // мгновенно допереводим этот текст текстовым проходом без повторного аудио-энкодера.
        if (expectRussian && NeedsRussianTranslationFallback(fullTranslation))
        {
            if (!HasLetterOrDigit(fullTranslation))
            {
                WritePipelineDiagnostic($"[Audio-LLM] {sec:0.0}s -> {sw.ElapsedMilliseconds}ms | NON_TEXT_SKIP='{TruncateStatus(fullTranslation, 30)}'");
                StatusChanged?.Invoke(this, $"Audio-LLM ({sw.ElapsedMilliseconds} ms): неразборчивый фрагмент — ждём...");
                return;
            }

            StatusChanged?.Invoke(this, $"Audio-LLM -> RU ({sw.ElapsedMilliseconds} ms)...");
            var fallbackReq = new AiChatRequest(
                SystemPrompt: "Ты синхронный переводчик речи. Переведи фразу с любого языка на русский кратко и точно. Выведи ТОЛЬКО русский перевод без пояснений.",
                History: [],
                UserPrompt: fullTranslation,
                OverrideMaxTokens: 96,
                OverrideTemperature: 0.1f,
                SuppressThinking: true);

            var ruFallback = await _aiService.CompleteAsync(fallbackReq, settings, ct).ConfigureAwait(false);
            ruFallback = CleanAudioLlmOutput(ruFallback);
            if (!HasLetterOrDigit(ruFallback) || !ContainsCyrillic(ruFallback))
            {
                WritePipelineDiagnostic($"[Audio-LLM] {sec:0.0}s -> {sw.ElapsedMilliseconds}ms | FALLBACK_EMPTY src='{TruncateStatus(fullTranslation, 40)}'");
                StatusChanged?.Invoke(this, $"Audio-LLM ({sw.ElapsedMilliseconds} ms): пропуск непереведённого шума...");
                return;
            }

            subtitleOriginal = fullTranslation;
            fullTranslation = ruFallback;
            usedTextFallback = true;
        }

        if (settings.EnableTtsOutput)
        {
            if (usedTextFallback || !streamedAnyTts)
            {
                if (HasLetterOrDigit(fullTranslation) && !IsWhisperArtifact(fullTranslation))
                {
                    EnqueueTtsPhrase(fullTranslation);
                }
            }
            else
            {
                var tailPhrase = StripThinkTags(phraseBuffer.ToString()).Trim();
                if (HasLetterOrDigit(tailPhrase) && !IsWhisperArtifact(tailPhrase))
                {
                    EnqueueTtsPhrase(tailPhrase);
                }
            }
        }

        WritePipelineDiagnostic($"[Audio-LLM] {sec:0.0}s -> {sw.ElapsedMilliseconds}ms (fallback={usedTextFallback}) | '{TruncateStatus(fullTranslation, 60)}'");
        SubtitleProduced?.Invoke(this, new SubtitleItem(DateTime.Now.ToString("HH:mm:ss"), subtitleOriginal, fullTranslation));
        StatusChanged?.Invoke(this, $"Переведено ({sw.ElapsedMilliseconds} ms) -> {TruncateStatus(fullTranslation, 38)}");
    }

    private static byte[] NormalizeWavPeakForAudioLlm(byte[] wavBytes)
    {
        if (wavBytes.Length <= 46)
        {
            return wavBytes;
        }

        var maxAbs = 0;
        for (var i = 44; i + 1 < wavBytes.Length; i += 2)
        {
            var sample = (short)(wavBytes[i] | (wavBytes[i + 1] << 8));
            var abs = Math.Abs((int)sample);
            if (abs > maxAbs)
            {
                maxAbs = abs;
            }
        }

        // Если системный звук тихий (< ~60% шкалы), аккуратно подтягиваем пик до ~22000 (макс x5), не задирая полную тишину
        if (maxAbs < 350 || maxAbs >= 20000)
        {
            return wavBytes;
        }

        var gain = Math.Min(5.0, 22000.0 / maxAbs);
        var copy = (byte[])wavBytes.Clone();
        for (var i = 44; i + 1 < copy.Length; i += 2)
        {
            var sample = (short)(copy[i] | (copy[i + 1] << 8));
            var scaled = Math.Clamp((int)Math.Round(sample * gain), short.MinValue, short.MaxValue);
            copy[i] = (byte)(scaled & 0xFF);
            copy[i + 1] = (byte)((scaled >> 8) & 0xFF);
        }

        return copy;
    }

    private async Task ProcessTtsQueueAsync(CancellationToken ct)
    {
        if (_ttsQueue is null)
        {
            return;
        }

        await foreach (var phrase in _ttsQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var settings = _settingsService.Current;
                var cleanPhrase = StripThinkTags(phrase).Trim();
                if (!settings.EnableTtsOutput || !HasLetterOrDigit(cleanPhrase))
                {
                    continue;
                }

                await _speechService.SpeakAsync(cleanPhrase, settings, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, ex.Message);
            }
        }
    }

    private static bool ContainsSentenceBoundary(StringBuilder sb)
    {
        if (sb.Length < 12)
        {
            return false;
        }

        for (var i = sb.Length - 1; i >= Math.Max(0, sb.Length - 4); i--)
        {
            var ch = sb[i];
            if (ch is '.' or '!' or '?' or '\n')
            {
                return true;
            }
        }

        return false;
    }

    private void EnqueueTtsPhrase(string phrase)
    {
        var norm = NormalizeEchoText(phrase);
        if (!string.IsNullOrEmpty(norm))
        {
            lock (_ttsEchoLock)
            {
                _recentTtsEchoes.Enqueue((DateTime.UtcNow, norm));
                while (_recentTtsEchoes.Count > 6)
                {
                    _recentTtsEchoes.Dequeue();
                }
            }
        }
        _ttsQueue?.Writer.TryWrite(phrase);
    }

    private bool IsRecentTtsEcho(string candidate)
    {
        var norm = NormalizeEchoText(candidate);
        if (norm.Length < 4)
        {
            return false;
        }

        var cutoff = DateTime.UtcNow.AddSeconds(-12);
        lock (_ttsEchoLock)
        {
            while (_recentTtsEchoes.Count > 0 && _recentTtsEchoes.Peek().Utc < cutoff)
            {
                _recentTtsEchoes.Dequeue();
            }

            foreach (var (_, spoken) in _recentTtsEchoes)
            {
                if (string.Equals(norm, spoken, StringComparison.Ordinal) ||
                    (norm.Length >= 6 && (spoken.Contains(norm, StringComparison.Ordinal) || norm.Contains(spoken, StringComparison.Ordinal))))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string NormalizeEchoText(string text)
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

    private static readonly Regex StageCueRegex = new(@"(?:\[[^\]]{1,64}\]|\([^\)]{1,64}\)|\*[^\*]{1,64}\*|♪[^♪]*♪)", RegexOptions.Compiled);

    private static string CleanWhisperTranscript(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var cleaned = StageCueRegex.Replace(text, " ").Trim();
        return HasLetterOrDigit(cleaned) ? cleaned : string.Empty;
    }

    private static string MapTargetLanguageForAudioPrompt(string targetLang)
    {
        var lower = targetLang.Trim().ToLowerInvariant();
        if (lower.Contains("рус") || lower is "ru" or "russian") return "Russian";
        if (lower.Contains("англ") || lower is "en" or "english") return "English";
        if (lower.Contains("нем") || lower is "de" or "german" or "deutsch") return "German";
        if (lower.Contains("фран") || lower is "fr" or "french") return "French";
        if (lower.Contains("исп") || lower is "es" or "spanish") return "Spanish";
        if (lower.Contains("кит") || lower is "zh" or "chinese") return "Chinese";
        if (lower.Contains("яп") || lower is "ja" or "japanese") return "Japanese";
        return targetLang.Trim();
    }

    private static bool IsWhisperArtifact(string text)
    {
        var trimmed = text.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return true;
        }

        if (trimmed.Equals("[BLANK_AUDIO]", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("[SILENCE]", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("(music)", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.IsNullOrEmpty(CleanWhisperTranscript(trimmed));
    }

    private static float CalculatePcm16Rms(byte[] buffer, int bytes)
    {
        var sampleCount = bytes / 2;
        if (sampleCount == 0)
        {
            return 0f;
        }

        double sumSq = 0;
        for (var i = 0; i + 1 < bytes; i += 2)
        {
            short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
            double norm = sample / 32768.0;
            sumSq += norm * norm;
        }

        return (float)Math.Sqrt(sumSq / sampleCount);
    }

    private static byte[] WrapPcm16AsWav(byte[] pcmData, int sampleRate)
    {
        using var ms = new MemoryStream(44 + pcmData.Length);
        using var writer = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        writer.Write("RIFF"u8);
        writer.Write(36 + pcmData.Length);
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
        writer.Write(pcmData.Length);
        writer.Write(pcmData);

        return ms.ToArray();
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            ErrorOccurred?.Invoke(this, e.Exception.Message);
        }
    }

    private async Task DisposeWhisperProcessorAsync()
    {
        var proc = _whisperProcessor;
        _whisperProcessor = null;
        if (proc is null)
        {
            return;
        }

        try
        {
            await proc.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Игнорируем ошибку повторного освобождения процессора Whisper
        }
    }

    private async Task CleanupResourcesAsync(bool disposeFactory)
    {
        if (_captureDevice is not null)
        {
            _captureDevice.DataAvailable -= OnAudioDataAvailable;
            _captureDevice.RecordingStopped -= OnRecordingStopped;
            _captureDevice.Dispose();
            _captureDevice = null;
        }

        await DisposeWhisperProcessorAsync().ConfigureAwait(false);

        if (disposeFactory)
        {
            _whisperFactory?.Dispose();
            _whisperFactory = null;
            _loadedWhisperPath = string.Empty;
            EstimatedWhisperRamMb = 0;
        }

        _pipelineCts?.Dispose();
        _pipelineCts = null;
        _resampleInputBuffer = null;
        _pcm16WaveProvider = null;
    }

    private static readonly Regex ThinkTagRegex = new(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CodeFenceRegex = new(@"`{3}[a-zA-Z0-9_-]*", RegexOptions.Compiled);
    private static readonly Regex TranslationPrefixRegex = new(@"^(?:перевод|translation)\s*:\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string CleanAudioLlmOutput(string? text)
    {
        var cleaned = StripThinkTags(text ?? string.Empty);
        cleaned = CodeFenceRegex.Replace(cleaned, " ");
        cleaned = cleaned.Replace("`", string.Empty, StringComparison.Ordinal).Trim();
        cleaned = TranslationPrefixRegex.Replace(cleaned, string.Empty).Trim();
        return cleaned;
    }

    private static bool NeedsRussianTranslationFallback(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var cyrillicCount = 0;
        var latinCount = 0;
        foreach (var ch in text)
        {
            if (ch is >= '\u0400' and <= '\u04FF')
            {
                cyrillicCount++;
            }
            else if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z'))
            {
                latinCount++;
            }
        }

        return cyrillicCount == 0 || latinCount > cyrillicCount;
    }

    private static string StripThinkTags(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var withoutThink = ThinkTagRegex.Replace(text, string.Empty);
        var unclosedIdx = withoutThink.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (unclosedIdx >= 0)
        {
            var tail = withoutThink[(unclosedIdx + "<think>".Length)..];
            var markerMatch = Regex.Match(tail, @"(?:^|\n)\s*(?:Перевод|Translation)\s*:\s*", RegexOptions.IgnoreCase);
            withoutThink = markerMatch.Success
                ? tail[(markerMatch.Index + markerMatch.Length)..]
                : withoutThink[..unclosedIdx];
        }

        var sb = new StringBuilder(withoutThink.Length);
        foreach (var ch in withoutThink)
        {
            if (ch == '\0' || (char.IsControl(ch) && ch is not '\n' and not '\r' and not '\t'))
            {
                continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static bool IsRussianTargetLanguage(string? targetLang)
    {
        if (string.IsNullOrWhiteSpace(targetLang))
        {
            return true;
        }

        return targetLang.Contains("рус", StringComparison.OrdinalIgnoreCase) ||
               targetLang.Contains("rus", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsCyrillic(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (ch is >= '\u0400' and <= '\u04FF')
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsLatin(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z'))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasLetterOrDigit(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                return true;
            }
        }
        return false;
    }

    private static string TruncateStatus(string text, int maxLen)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= maxLen ? single : single[..maxLen] + "...";
    }

    private sealed class MultiChannelToMonoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _sourceBuffer = [];

        public MultiChannelToMonoSampleProvider(ISampleProvider source)
        {
            _source = source;
            _channels = Math.Max(1, source.WaveFormat.Channels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var needed = count * _channels;
            if (_sourceBuffer.Length < needed)
            {
                _sourceBuffer = new float[needed];
            }

            var read = _source.Read(_sourceBuffer, 0, needed);
            var frames = read / _channels;
            for (var f = 0; f < frames; f++)
            {
                var baseIdx = f * _channels;
                float sum = 0f;
                for (var c = 0; c < _channels; c++)
                {
                    sum += _sourceBuffer[baseIdx + c];
                }
                buffer[offset + f] = sum / _channels;
            }

            return frames;
        }
    }

    public void Dispose()
    {
        if (IsListening)
        {
            IsListening = false;
            _pipelineCts?.Cancel();
        }

        try
        {
            _workerTask?.Wait(TimeSpan.FromMilliseconds(500));
            _ttsWorkerTask?.Wait(TimeSpan.FromMilliseconds(250));
        }
        catch
        {
            // Игнорируем отмену при завершении приложения
        }

        CleanupResourcesAsync(disposeFactory: true).GetAwaiter().GetResult();
        _activeSpeechStream.Dispose();
        _whisperLifecycleLock.Dispose();
    }
}