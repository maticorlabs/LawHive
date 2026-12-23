using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace LawHive.Llm.Providers;

/// <summary>
/// Local inference through Ollama's native API (/api/chat, /api/embed). Uses constrained JSON decoding
/// when a schema is supplied, keeps models warm via keep_alive and throttles concurrent generations.
/// </summary>
public sealed class OllamaProvider : ILlmProvider, IEmbeddingProvider
{
    public const string HttpClientName = "ollama";
    private readonly HttpClient _http;
    private readonly OllamaOptions _options;
    private readonly SemaphoreSlim _gate;

    public OllamaProvider(IHttpClientFactory factory, IOptions<LlmOptions> options)
    {
        _http = factory.CreateClient(HttpClientName);
        _options = options.Value.Ollama;
        _gate = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentRequests));
    }

    public string Name => "Ollama";
    public bool IsEnabled => !string.IsNullOrWhiteSpace(_options.BaseUrl);
    public bool IsLocal => true;
    public string Model => _options.EmbeddingModel;

    public string ModelFor(ModelTier tier) => tier switch
    {
        ModelTier.Reasoning => _options.ReasoningModel,
        ModelTier.Vision => _options.VisionModel,
        _ => _options.FastModel
    };

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken)
    {
        var model = ModelFor(request.Tier);
        var body = BuildChatBody(request, model, _options);

        await _gate.WaitAsync(cancellationToken);
        var sw = Stopwatch.StartNew();
        try
        {
            using var response = await _http.PostAsJsonAsync("api/chat", body, cancellationToken);
            var payload = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Ollama {(int)response.StatusCode} for model '{model}': {Truncate(payload)}", null, response.StatusCode);
            }

            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var content = root.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var c)
                ? c.GetString() ?? ""
                : "";
            int? promptTokens = root.TryGetProperty("prompt_eval_count", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : null;
            int? evalTokens = root.TryGetProperty("eval_count", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt32() : null;
            return new LlmResponse(content, Name, model, sw.ElapsedMilliseconds, promptTokens, evalTokens);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static JsonObject BuildChatBody(LlmRequest request, string model, OllamaOptions options)
    {
        var messages = new JsonArray();
        foreach (var m in request.Messages)
        {
            var node = new JsonObject { ["role"] = m.Role, ["content"] = m.Content };
            if (m.Images is { Count: > 0 })
            {
                node["images"] = new JsonArray(m.Images.Select(i => (JsonNode)JsonValue.Create(Convert.ToBase64String(i))!).ToArray());
            }
            messages.Add(node);
        }

        var opts = new JsonObject
        {
            ["temperature"] = request.Temperature,
            ["num_ctx"] = options.NumCtx
        };
        if (request.MaxTokens is { } max) opts["num_predict"] = max;
        var structured = request.JsonMode || request.JsonSchema is not null;
        if (!structured && options.RepeatPenalty is { } penalty) opts["repeat_penalty"] = penalty;

        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = messages,
            ["stream"] = false,
            ["keep_alive"] = options.KeepAlive,
            ["options"] = opts
        };
        if (request.JsonSchema is not null) body["format"] = request.JsonSchema.DeepClone();
        else if (request.JsonMode) body["format"] = "json";
        if (options.Think is { } think) body["think"] = think;
        return body;
    }

    public async Task<float[][]> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken)
    {
        if (inputs.Count == 0) return [];
        var body = new JsonObject
        {
            ["model"] = _options.EmbeddingModel,
            ["input"] = new JsonArray(inputs.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
            ["keep_alive"] = _options.KeepAlive,
            ["truncate"] = true
        };
        using var response = await _http.PostAsJsonAsync("api/embed", body, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Ollama embed {(int)response.StatusCode}: {Truncate(payload)}", null, response.StatusCode);
        }
        using var doc = JsonDocument.Parse(payload);
        var embeddings = doc.RootElement.GetProperty("embeddings");
        var result = new float[embeddings.GetArrayLength()][];
        var i = 0;
        foreach (var vector in embeddings.EnumerateArray())
        {
            var arr = new float[vector.GetArrayLength()];
            var j = 0;
            foreach (var v in vector.EnumerateArray()) arr[j++] = v.GetSingle();
            result[i++] = arr;
        }
        if (result.Length != inputs.Count)
        {
            throw new InvalidOperationException($"Ollama returned {result.Length} embeddings for {inputs.Count} inputs.");
        }
        return result;
    }

    /// <summary>Lists locally installed model names (used by health checks).</summary>
    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync("api/tags", cancellationToken);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return doc.RootElement.GetProperty("models").EnumerateArray()
            .Select(m => m.GetProperty("name").GetString() ?? "")
            .Where(n => n.Length > 0)
            .ToList();
    }

    private static string Truncate(string s) => s.Length > 400 ? s[..400] + "…" : s;
}
