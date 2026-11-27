using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QTranslateAI.Models;

namespace QTranslateAI.Services;

public sealed class ExternalServerInferenceService : IDisposable
{
    private readonly HttpClient _http;

    public ExternalServerInferenceService()
    {
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    public async Task<IReadOnlyList<string>> FetchModelsAsync(AppSettings settings, CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(settings.GetActiveBaseUrl());
        ApplyAuthHeader(settings.ExternalApiKey);

        if (settings.ProviderMode == AiProviderMode.Ollama &&
            !baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return await FetchOllamaTagsAsync(baseUrl, ct).ConfigureAwait(false);
        }

        try
        {
            var openAiUrl = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? $"{baseUrl}/models"
                : $"{baseUrl}/v1/models";

            using var resp = await _http.GetAsync(openAiUrl, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var list = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var idProp))
                    {
                        var id = idProp.GetString();
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            list.Add(id);
                        }
                    }
                }
            }

            return list;
        }
        catch when (settings.ProviderMode == AiProviderMode.Ollama)
        {
            return await FetchOllamaTagsAsync(StripV1Suffix(baseUrl), ct).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<string>> FetchOllamaTagsAsync(string baseUrl, CancellationToken ct)
    {
        var rootUrl = StripV1Suffix(baseUrl);
        using var resp = await _http.GetAsync($"{rootUrl}/api/tags", ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var list = new List<string>();
        if (doc.RootElement.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in models.EnumerateArray())
            {
                if (m.TryGetProperty("name", out var nameProp))
                {
                    var name = nameProp.GetString();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        list.Add(name);
                    }
                }
            }
        }

        return list;
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        AiChatRequest request,
        AppSettings settings,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.ExternalModelName))
        {
            throw new InvalidOperationException("Не указано имя модели для внешнего сервера.");
        }

        ApplyAuthHeader(settings.ExternalApiKey);
        var hasAudioClips = request.AudioWavClips is { Count: > 0 };
        var useOllamaNative = !hasAudioClips &&
                              (settings.ExternalImageFormat == ExternalImageFormat.OllamaNativeImages ||
                               (settings.ProviderMode == AiProviderMode.Ollama &&
                                !NormalizeBaseUrl(settings.GetActiveBaseUrl()).EndsWith("/v1", StringComparison.OrdinalIgnoreCase) &&
                                settings.ExternalImageFormat == ExternalImageFormat.OllamaNativeImages));

        if (useOllamaNative)
        {
            await foreach (var token in StreamOllamaNativeAsync(request, settings, ct).ConfigureAwait(false))
            {
                yield return token;
            }
        }
        else
        {
            await foreach (var token in StreamOpenAiCompatibleAsync(request, settings, ct).ConfigureAwait(false))
            {
                yield return token;
            }
        }
    }

    private async IAsyncEnumerable<string> StreamOpenAiCompatibleAsync(
        AiChatRequest request,
        AppSettings settings,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(settings.GetActiveBaseUrl());
        var endpoint = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{baseUrl}/chat/completions"
            : $"{baseUrl}/v1/chat/completions";

        var messages = new JsonArray();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new JsonObject
            {
                ["role"] = "system",
                ["content"] = request.SystemPrompt
            });
        }

        foreach (var turn in request.History)
        {
            messages.Add(new JsonObject
            {
                ["role"] = turn.Role,
                ["content"] = turn.Text
            });
        }

        if (request.Images is { Count: > 0 } || request.AudioWavClips is { Count: > 0 })
        {
            var contentArr = new JsonArray();
            if (!string.IsNullOrWhiteSpace(request.UserPrompt))
            {
                contentArr.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = request.UserPrompt
                });
            }

            if (request.Images is { Count: > 0 })
            {
                foreach (var img in request.Images)
                {
                    var base64 = Convert.ToBase64String(img);
                    contentArr.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = $"data:image/png;base64,{base64}"
                        }
                    });
                }
            }

            if (request.AudioWavClips is { Count: > 0 })
            {
                foreach (var wav in request.AudioWavClips)
                {
                    var audioBase64 = Convert.ToBase64String(wav);
                    contentArr.Add(new JsonObject
                    {
                        ["type"] = "input_audio",
                        ["input_audio"] = new JsonObject
                        {
                            ["data"] = audioBase64,
                            ["format"] = "wav"
                        }
                    });
                }
            }

            messages.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = contentArr
            });
        }
        else
        {
            messages.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = request.UserPrompt
            });
        }

        var safeTemp = request.OverrideTemperature ?? (settings.Temperature > 0f ? settings.Temperature : 0.3f);
        var safeTopP = settings.TopP > 0f ? settings.TopP : 0.9f;
        var safeMaxTokens = request.OverrideMaxTokens ?? (settings.MaxTokens > 0 ? settings.MaxTokens : 1024);
        var safeRepeatPenalty = settings.RepeatPenalty > 0f ? settings.RepeatPenalty : 1.1f;

        var payload = new JsonObject
        {
            ["model"] = settings.ExternalModelName,
            ["messages"] = messages,
            ["stream"] = true,
            ["temperature"] = safeTemp,
            ["top_p"] = safeTopP,
            ["repeat_penalty"] = safeRepeatPenalty,
            ["max_tokens"] = safeMaxTokens
        };

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };

        using var resp = await _http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"Ошибка API ({(int)resp.StatusCode}): {errBody}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!reader.EndOfStream && !ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line["data:".Length..].Trim();
            if (data == "[DONE]")
            {
                yield break;
            }

            string? deltaText = null;
            try
            {
                using var doc = JsonDocument.Parse(data);
                if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                    choices.GetArrayLength() > 0)
                {
                    var first = choices[0];
                    if (first.TryGetProperty("delta", out var delta) &&
                        delta.TryGetProperty("content", out var contentProp) &&
                        contentProp.ValueKind == JsonValueKind.String)
                    {
                        deltaText = contentProp.GetString();
                    }
                }
            }
            catch
            {
                // Пропускаем некорректные промежуточные чанки SSE
            }

            if (!string.IsNullOrEmpty(deltaText))
            {
                yield return deltaText;
            }
        }
    }

    private async IAsyncEnumerable<string> StreamOllamaNativeAsync(
        AiChatRequest request,
        AppSettings settings,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var baseUrl = StripV1Suffix(NormalizeBaseUrl(settings.GetActiveBaseUrl()));
        var endpoint = $"{baseUrl}/api/chat";

        var messages = new JsonArray();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new JsonObject
            {
                ["role"] = "system",
                ["content"] = request.SystemPrompt
            });
        }

        foreach (var turn in request.History)
        {
            messages.Add(new JsonObject
            {
                ["role"] = turn.Role,
                ["content"] = turn.Text
            });
        }

        var userMsg = new JsonObject
        {
            ["role"] = "user",
            ["content"] = request.UserPrompt
        };

        if (request.Images is { Count: > 0 })
        {
            var imagesArr = new JsonArray();
            foreach (var img in request.Images)
            {
                imagesArr.Add(Convert.ToBase64String(img));
            }
            userMsg["images"] = imagesArr;
        }

        messages.Add(userMsg);

        var payload = new JsonObject
        {
            ["model"] = settings.ExternalModelName,
            ["messages"] = messages,
            ["stream"] = true,
            ["options"] = new JsonObject
            {
                ["temperature"] = request.OverrideTemperature ?? settings.Temperature,
                ["top_p"] = settings.TopP,
                ["top_k"] = settings.TopK,
                ["num_ctx"] = settings.ContextSize,
                ["num_predict"] = request.OverrideMaxTokens ?? settings.MaxTokens
            }
        };

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };

        using var resp = await _http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"Ошибка Ollama API ({(int)resp.StatusCode}): {errBody}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!reader.EndOfStream && !ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string? chunkText = null;
            var isDone = false;

            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var contentProp) &&
                    contentProp.ValueKind == JsonValueKind.String)
                {
                    chunkText = contentProp.GetString();
                }

                if (doc.RootElement.TryGetProperty("done", out var doneProp) &&
                    doneProp.ValueKind == JsonValueKind.True)
                {
                    isDone = true;
                }
            }
            catch
            {
                // Пропускаем неполную строку NDJSON
            }

            if (!string.IsNullOrEmpty(chunkText))
            {
                yield return chunkText;
            }

            if (isDone)
            {
                yield break;
            }
        }
    }

    private void ApplyAuthHeader(string apiKey)
    {
        _http.DefaultRequestHeaders.Authorization = string.IsNullOrWhiteSpace(apiKey)
            ? null
            : new AuthenticationHeaderValue("Bearer", apiKey.Trim());
    }

    private static string NormalizeBaseUrl(string url) => url.Trim().TrimEnd('/');

    private static string StripV1Suffix(string url)
    {
        var trimmed = NormalizeBaseUrl(url);
        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^3]
            : trimmed;
    }

    public async Task<string> CompleteRawPromptAsync(
        string baseUrl,
        string modelName,
        string apiKey,
        string prompt,
        int maxTokens,
        float temperature,
        float topP,
        float repeatPenalty,
        CancellationToken ct)
    {
        ApplyAuthHeader(apiKey);
        var normalized = NormalizeBaseUrl(baseUrl);
        var completionsEndpoint = normalized.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{normalized}/completions"
            : $"{normalized}/v1/completions";

        var compPayload = new JsonObject
        {
            ["model"] = modelName,
            ["prompt"] = prompt,
            ["max_tokens"] = maxTokens > 0 ? maxTokens : 1200,
            ["temperature"] = temperature > 0f ? temperature : 0.6f,
            ["top_p"] = topP > 0f ? topP : 0.95f,
            ["repeat_penalty"] = repeatPenalty > 0f ? repeatPenalty : 1.15f,
            ["stream"] = false,
            ["stop"] = new JsonArray("<custom_token_2>", "<|eot_id|>", "</s>")
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, completionsEndpoint)
        {
            Content = new StringContent(compPayload.ToJsonString(), Encoding.UTF8, "application/json")
        };

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
            {
                if (choices[0].TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                {
                    return textProp.GetString() ?? string.Empty;
                }
            }
        }

        // Fallback к /v1/chat/completions
        var chatEndpoint = normalized.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{normalized}/chat/completions"
            : $"{normalized}/v1/chat/completions";

        var chatPayload = new JsonObject
        {
            ["model"] = modelName,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = prompt
                }
            },
            ["max_tokens"] = maxTokens > 0 ? maxTokens : 1200,
            ["temperature"] = temperature > 0f ? temperature : 0.6f,
            ["top_p"] = topP > 0f ? topP : 0.95f,
            ["repeat_penalty"] = repeatPenalty > 0f ? repeatPenalty : 1.15f,
            ["stream"] = false
        };

        using var chatReq = new HttpRequestMessage(HttpMethod.Post, chatEndpoint)
        {
            Content = new StringContent(chatPayload.ToJsonString(), Encoding.UTF8, "application/json")
        };

        using var chatResp = await _http.SendAsync(chatReq, ct).ConfigureAwait(false);
        var chatBody = await chatResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!chatResp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Ошибка Orpheus API ({(int)chatResp.StatusCode}): {chatBody}");
        }

        using var chatDoc = JsonDocument.Parse(chatBody);
        if (chatDoc.RootElement.TryGetProperty("choices", out var chatChoices) && chatChoices.GetArrayLength() > 0)
        {
            var msg = chatChoices[0].GetProperty("message");
            if (msg.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
            {
                return contentProp.GetString() ?? string.Empty;
            }
        }

        return string.Empty;
    }

    public void Dispose() => _http.Dispose();
}