using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace LawHive.Llm.Providers;

/// <summary>Google Gemini (generateContent REST API). Secondary, opt-in provider.</summary>
public sealed class GeminiProvider(IHttpClientFactory factory, IOptions<LlmOptions> options) : ILlmProvider
{
    public const string HttpClientName = "gemini";
    private readonly CloudProviderOptions _options = options.Value.Gemini;

    public string Name => "Gemini";
    public bool IsEnabled => _options.IsUsable;
    public bool IsLocal => false;
    public string ModelFor(ModelTier tier) => _options.ModelFor(tier);

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken)
    {
        var model = ModelFor(request.Tier);
        var http = factory.CreateClient(HttpClientName);
        var body = BuildBody(request);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{_options.BaseUrl.TrimEnd('/')}/models/{model}:generateContent")
        {
            Content = JsonContent.Create(body)
        };
        message.Headers.TryAddWithoutValidation("x-goog-api-key", _options.ApiKey);

        var sw = Stopwatch.StartNew();
        using var response = await http.SendAsync(message, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Gemini {(int)response.StatusCode}: {payload[..Math.Min(400, payload.Length)]}", null, response.StatusCode);
        }

        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var sb = new StringBuilder();
        if (root.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0 &&
            candidates[0].TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts))
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var t)) sb.Append(t.GetString());
            }
        }
        int? promptTokens = null, outTokens = null;
        if (root.TryGetProperty("usageMetadata", out var usage))
        {
            if (usage.TryGetProperty("promptTokenCount", out var pt)) promptTokens = pt.GetInt32();
            if (usage.TryGetProperty("candidatesTokenCount", out var ct)) outTokens = ct.GetInt32();
        }
        return new LlmResponse(sb.ToString(), Name, model, sw.ElapsedMilliseconds, promptTokens, outTokens);
    }

    internal static JsonObject BuildBody(LlmRequest request)
    {
        var system = string.Join("\n\n", request.Messages.Where(m => m.Role == "system").Select(m => m.Content));
        var contents = new JsonArray();
        foreach (var m in request.Messages.Where(m => m.Role != "system"))
        {
            var parts = new JsonArray { new JsonObject { ["text"] = m.Content } };
            foreach (var image in m.Images ?? [])
            {
                parts.Add(new JsonObject
                {
                    ["inline_data"] = new JsonObject { ["mime_type"] = ImageMime.Detect(image), ["data"] = Convert.ToBase64String(image) }
                });
            }
            contents.Add(new JsonObject { ["role"] = m.Role == "assistant" ? "model" : "user", ["parts"] = parts });
        }

        var generation = new JsonObject { ["temperature"] = request.Temperature };
        if (request.MaxTokens is { } max) generation["maxOutputTokens"] = max;
        if (request.JsonMode || request.JsonSchema is not null) generation["responseMimeType"] = "application/json";

        var body = new JsonObject { ["contents"] = contents, ["generationConfig"] = generation };
        if (system.Length > 0)
        {
            body["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray { new JsonObject { ["text"] = system } } };
        }
        return body;
    }
}

internal static class ImageMime
{
    public static string Detect(byte[] bytes) => bytes switch
    {
        [0x89, 0x50, 0x4E, 0x47, ..] => "image/png",
        [0xFF, 0xD8, ..] => "image/jpeg",
        [0x47, 0x49, 0x46, ..] => "image/gif",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "image/webp",
        _ => "image/png"
    };
}
