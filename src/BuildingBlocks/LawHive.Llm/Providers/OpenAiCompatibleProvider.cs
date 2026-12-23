using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LawHive.Llm.Providers;

/// <summary>
/// Any OpenAI-compatible /chat/completions endpoint: xAI Grok, OpenAI, Groq, LM Studio, vLLM...
/// </summary>
public sealed class OpenAiCompatibleProvider(string name, CloudProviderOptions options, IHttpClientFactory factory, bool isLocal = false) : ILlmProvider
{
    public string Name { get; } = name;
    public bool IsEnabled => options.IsUsable;
    public bool IsLocal { get; } = isLocal;
    public string ModelFor(ModelTier tier) => options.ModelFor(tier);

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken)
    {
        var model = ModelFor(request.Tier);
        var http = factory.CreateClient(Name.ToLowerInvariant());
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{options.BaseUrl.TrimEnd('/')}/chat/completions")
        {
            Content = JsonContent.Create(BuildBody(request, model))
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);

        var sw = Stopwatch.StartNew();
        using var response = await http.SendAsync(message, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"{Name} {(int)response.StatusCode}: {payload[..Math.Min(400, payload.Length)]}", null, response.StatusCode);
        }
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var content = root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        int? pt = null, ct = null;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("prompt_tokens", out var p)) pt = p.GetInt32();
            if (usage.TryGetProperty("completion_tokens", out var c)) ct = c.GetInt32();
        }
        return new LlmResponse(content, Name, model, sw.ElapsedMilliseconds, pt, ct);
    }

    internal static JsonObject BuildBody(LlmRequest request, string model)
    {
        var messages = new JsonArray();
        foreach (var m in request.Messages)
        {
            if (m.Images is { Count: > 0 })
            {
                var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = m.Content } };
                foreach (var image in m.Images)
                {
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = $"data:{ImageMime.Detect(image)};base64,{Convert.ToBase64String(image)}" }
                    });
                }
                messages.Add(new JsonObject { ["role"] = m.Role, ["content"] = parts });
            }
            else
            {
                messages.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Content });
            }
        }
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = messages,
            ["temperature"] = request.Temperature
        };
        if (request.MaxTokens is { } max) body["max_tokens"] = max;
        if (request.JsonMode || request.JsonSchema is not null) body["response_format"] = new JsonObject { ["type"] = "json_object" };
        return body;
    }
}
