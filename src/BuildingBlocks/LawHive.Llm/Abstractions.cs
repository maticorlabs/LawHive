using System.Text.Json.Nodes;

namespace LawHive.Llm;

public enum ModelTier
{
    Fast,
    Reasoning,
    Vision
}

public sealed record LlmMessage(string Role, string Content, IReadOnlyList<byte[]>? Images = null)
{
    public static LlmMessage System(string content) => new("system", content);
    public static LlmMessage User(string content, IReadOnlyList<byte[]>? images = null) => new("user", content, images);
    public static LlmMessage Assistant(string content) => new("assistant", content);
}

public sealed record LlmRequest
{
    public required IReadOnlyList<LlmMessage> Messages { get; init; }
    public ModelTier Tier { get; init; } = ModelTier.Fast;
    public double Temperature { get; init; } = 0.0;
    /// <summary>Ask the provider for a JSON object response.</summary>
    public bool JsonMode { get; init; }
    /// <summary>Optional JSON schema for structured output (Ollama enforces it with constrained decoding).</summary>
    public JsonNode? JsonSchema { get; init; }
    public int? MaxTokens { get; init; }
    /// <summary>Restrict the call to local providers only (e.g. for privileged material).</summary>
    public bool LocalOnly { get; init; }
}

public sealed record LlmResponse(
    string Content,
    string Provider,
    string Model,
    long ElapsedMs,
    int? PromptTokens = null,
    int? CompletionTokens = null);

public interface ILlmProvider
{
    string Name { get; }
    bool IsEnabled { get; }
    bool IsLocal { get; }
    string ModelFor(ModelTier tier);
    Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken);
}

public interface IEmbeddingProvider
{
    string Model { get; }
    Task<float[][]> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken);
}

/// <summary>High-level LLM client used by agents. Routes across providers with fallback.</summary>
public interface ILlmClient
{
    Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default);

    /// <summary>Completes and deserialises a JSON response, repairing once if the model returns invalid JSON.</summary>
    Task<LlmJsonResult<T>> CompleteJsonAsync<T>(LlmRequest request, CancellationToken cancellationToken = default);

    string DescribeModel(ModelTier tier);
}

public sealed record LlmJsonResult<T>(T Value, LlmResponse Response);

public sealed class LlmUnavailableException(string message, IReadOnlyList<Exception> errors)
    : Exception(message + (errors.Count > 0 ? ": " + string.Join(" | ", errors.Select(e => e.Message)) : ""), errors.FirstOrDefault())
{
    public IReadOnlyList<Exception> Errors { get; } = errors;
}

public sealed class LlmOutputException(string message, string rawOutput) : Exception(message)
{
    public string RawOutput { get; } = rawOutput;
}
