using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LawHive.Llm;
using LawHive.Llm.Providers;
using Microsoft.Extensions.Options;

namespace LawHive.Llm.Tests;

public class OllamaProviderTests
{
    private static OllamaProvider Create(RecordingHandler handler, Action<OllamaOptions>? configure = null)
    {
        var options = new LlmOptions();
        configure?.Invoke(options.Ollama);
        return new OllamaProvider(new StubHttpClientFactory(handler, "http://localhost:11434/"), Options.Create(options));
    }

    [Fact]
    public async Task CompleteAsync_SendsSchemaImagesAndOptions_AndParsesResponse()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(
            """{"message":{"role":"assistant","content":"{\"ok\":true}"},"prompt_eval_count":120,"eval_count":7}"""));
        var provider = Create(handler, o => { o.FastModel = "tiny"; o.NumCtx = 8192; o.Think = false; });

        var response = await provider.CompleteAsync(new LlmRequest
        {
            Tier = ModelTier.Fast,
            Temperature = 0,
            MaxTokens = 50,
            JsonSchema = JsonNode.Parse("""{"type":"object"}"""),
            Messages = [LlmMessage.System("sys"), LlmMessage.User("look", [new byte[] { 1, 2, 3 }])]
        }, CancellationToken.None);

        Assert.Equal("{\"ok\":true}", response.Content);
        Assert.Equal("tiny", response.Model);
        Assert.Equal(120, response.PromptTokens);
        Assert.Equal(7, response.CompletionTokens);

        var (request, body) = Assert.Single(handler.Requests);
        Assert.EndsWith("/api/chat", request.RequestUri!.AbsolutePath);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        Assert.Equal("tiny", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal("object", root.GetProperty("format").GetProperty("type").GetString());
        Assert.False(root.GetProperty("think").GetBoolean());
        Assert.Equal(8192, root.GetProperty("options").GetProperty("num_ctx").GetInt32());
        Assert.Equal(50, root.GetProperty("options").GetProperty("num_predict").GetInt32());
        Assert.Equal("AQID", root.GetProperty("messages")[1].GetProperty("images")[0].GetString());
        Assert.False(root.GetProperty("options").TryGetProperty("repeat_penalty", out _)); // never on structured output
    }

    [Fact]
    public void FreeTextRequestsGetRepeatPenalty()
    {
        var body = OllamaProvider.BuildChatBody(new LlmRequest { Messages = [LlmMessage.User("draft")] }, "m", new OllamaOptions { RepeatPenalty = 1.15 });
        Assert.Equal(1.15, body["options"]!["repeat_penalty"]!.GetValue<double>());
        var json = OllamaProvider.BuildChatBody(new LlmRequest { Messages = [LlmMessage.User("x")], JsonMode = true }, "m", new OllamaOptions());
        Assert.Null(json["options"]!["repeat_penalty"]);
    }

    [Fact]
    public async Task CompleteAsync_UsesTierModels()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json("""{"message":{"content":"x"}}"""));
        var provider = Create(handler, o => { o.ReasoningModel = "big"; o.VisionModel = "eyes"; });

        Assert.Equal("big", (await provider.CompleteAsync(new LlmRequest { Tier = ModelTier.Reasoning, Messages = [LlmMessage.User("q")] }, default)).Model);
        Assert.Equal("eyes", (await provider.CompleteAsync(new LlmRequest { Tier = ModelTier.Vision, Messages = [LlmMessage.User("q")] }, default)).Model);
    }

    [Fact]
    public async Task CompleteAsync_ThrowsWithStatusOnError()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json("""{"error":"model not found"}""", HttpStatusCode.NotFound));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Create(handler).CompleteAsync(new LlmRequest { Messages = [LlmMessage.User("q")] }, default));
        Assert.Contains("model not found", ex.Message);
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task EmbedAsync_ParsesVectorsInOrder()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json("""{"embeddings":[[0.1,0.2],[0.3,0.4]]}"""));
        var vectors = await Create(handler).EmbedAsync(["a", "b"], default);
        Assert.Equal(2, vectors.Length);
        Assert.Equal(0.3f, vectors[1][0], 3);
        Assert.Contains("\"input\":[\"a\",\"b\"]", handler.Requests[0].Body);
    }

    [Fact]
    public async Task EmbedAsync_RejectsCountMismatch()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json("""{"embeddings":[[0.1]]}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create(handler).EmbedAsync(["a", "b"], default));
    }

    [Theory]
    [InlineData("nomic-embed-text:latest", "nomic-embed-text", true)]
    [InlineData("qwen2.5:3b", "qwen2.5:3b", true)]
    [InlineData("qwen2.5:7b", "qwen2.5:3b", false)]
    public void HealthCheck_ModelMatching(string installed, string required, bool expected)
    {
        Assert.Equal(expected, OllamaHealthCheck.ModelMatches(installed, required));
    }
}

public class CloudProviderTests
{
    [Fact]
    public void Gemini_BuildsSystemInstructionRolesAndJsonMime()
    {
        var body = GeminiProvider.BuildBody(new LlmRequest
        {
            JsonMode = true,
            MaxTokens = 100,
            Messages = [LlmMessage.System("rules"), LlmMessage.User("hi", [new byte[] { 0x89, 0x50, 0x4E, 0x47 }]), LlmMessage.Assistant("prev")]
        });

        Assert.Equal("rules", body["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("user", body["contents"]![0]!["role"]!.GetValue<string>());
        Assert.Equal("image/png", body["contents"]![0]!["parts"]![1]!["inline_data"]!["mime_type"]!.GetValue<string>());
        Assert.Equal("model", body["contents"]![1]!["role"]!.GetValue<string>());
        Assert.Equal("application/json", body["generationConfig"]!["responseMimeType"]!.GetValue<string>());
        Assert.Equal(100, body["generationConfig"]!["maxOutputTokens"]!.GetValue<int>());
    }

    [Fact]
    public void OpenAiCompatible_UsesDataUrlsForImagesAndJsonFormat()
    {
        var body = OpenAiCompatibleProvider.BuildBody(new LlmRequest
        {
            JsonMode = true,
            Messages = [LlmMessage.User("read", [new byte[] { 0xFF, 0xD8, 0x00 }])]
        }, "grok-4");

        Assert.Equal("grok-4", body["model"]!.GetValue<string>());
        var url = body["messages"]![0]!["content"]![1]!["image_url"]!["url"]!.GetValue<string>();
        Assert.StartsWith("data:image/jpeg;base64,", url);
        Assert.Equal("json_object", body["response_format"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task OpenAiCompatible_SendsBearerTokenAndParsesChoice()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(
            """{"choices":[{"message":{"content":"hello"}}],"usage":{"prompt_tokens":3,"completion_tokens":1}}"""));
        var provider = new OpenAiCompatibleProvider("Grok",
            new CloudProviderOptions { Enabled = true, ApiKey = "test-key", BaseUrl = "https://api.example.test/v1", FastModel = "m" },
            new StubHttpClientFactory(handler));

        var response = await provider.CompleteAsync(new LlmRequest { Messages = [LlmMessage.User("q")] }, default);

        Assert.Equal("hello", response.Content);
        Assert.Equal("Bearer", handler.Requests[0].Request.Headers.Authorization!.Scheme);
        Assert.Equal("https://api.example.test/v1/chat/completions", handler.Requests[0].Request.RequestUri!.ToString());
    }

    [Fact]
    public void CloudProvider_IsDisabledWithoutKey()
    {
        var provider = new OpenAiCompatibleProvider("Grok", new CloudProviderOptions { Enabled = true, BaseUrl = "https://x" }, new StubHttpClientFactory(new RecordingHandler((_, _) => new HttpResponseMessage())));
        Assert.False(provider.IsEnabled);
    }
}
