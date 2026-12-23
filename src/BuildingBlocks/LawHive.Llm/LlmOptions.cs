namespace LawHive.Llm;

public sealed class LlmOptions
{
    public const string Section = "Llm";

    /// <summary>Provider tried first. Default is fully local Ollama.</summary>
    public string Primary { get; set; } = "Ollama";

    /// <summary>
    /// Providers tried, in order, when the primary fails. Cloud providers are only used when
    /// they are explicitly <c>Enabled</c> and have an API key — confidential client data never
    /// leaves the machine unless you opt in.
    /// </summary>
    public string[] Fallbacks { get; set; } = [];

    public OllamaOptions Ollama { get; set; } = new();

    public CloudProviderOptions Gemini { get; set; } = new()
    {
        BaseUrl = "https://generativelanguage.googleapis.com/v1beta",
        FastModel = "gemini-2.5-flash",
        ReasoningModel = "gemini-2.5-pro",
        VisionModel = "gemini-2.5-flash"
    };

    public CloudProviderOptions Grok { get; set; } = new()
    {
        BaseUrl = "https://api.x.ai/v1",
        FastModel = "grok-3-mini",
        ReasoningModel = "grok-4",
        VisionModel = "grok-4"
    };

    public CloudProviderOptions OpenAI { get; set; } = new()
    {
        BaseUrl = "https://api.openai.com/v1",
        FastModel = "gpt-4.1-mini",
        ReasoningModel = "gpt-4.1",
        VisionModel = "gpt-4.1-mini"
    };
}

public sealed class OllamaOptions
{
    public string BaseUrl { get; set; } = "http://localhost:11434";
    /// <summary>Small, quick model for classification / extraction / query planning.</summary>
    public string FastModel { get; set; } = "qwen2.5:3b";
    /// <summary>Larger model for case analysis and drafting.</summary>
    public string ReasoningModel { get; set; } = "qwen2.5:3b";
    /// <summary>Vision model used as an OCR fallback for degraded or handwritten pages.</summary>
    public string VisionModel { get; set; } = "qwen2.5vl:7b";
    public string EmbeddingModel { get; set; } = "nomic-embed-text";
    public int NumCtx { get; set; } = 16384;
    public string KeepAlive { get; set; } = "30m";
    public int TimeoutSeconds { get; set; } = 900;
    /// <summary>Sent as Ollama's "think" flag when set (for reasoning models). Null = don't send.</summary>
    public bool? Think { get; set; }
    /// <summary>Concurrent generation requests this process sends to Ollama. Keep 1 on CPU-only machines.</summary>
    public int MaxConcurrentRequests { get; set; } = 1;

    /// <summary>
    /// Repetition penalty for free-text generation (drafts, answers) — small models otherwise loop. Never applied to
    /// JSON/structured calls, where penalising repeated names would distort extracted values. Null disables it.
    /// </summary>
    public double? RepeatPenalty { get; set; } = 1.1;
}

public sealed class CloudProviderOptions
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "";
    public string? ApiKey { get; set; }
    public string FastModel { get; set; } = "";
    public string ReasoningModel { get; set; } = "";
    public string VisionModel { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 180;

    public bool IsUsable => Enabled && !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(BaseUrl);

    public string ModelFor(ModelTier tier) => tier switch
    {
        ModelTier.Reasoning => ReasoningModel,
        ModelTier.Vision => VisionModel,
        _ => FastModel
    };
}
