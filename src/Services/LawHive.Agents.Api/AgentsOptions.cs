using LawHive.Llm;

namespace LawHive.Agents.Api;

public sealed class AgentsOptions
{
    public const string Section = "Agents";

    /// <summary>Characters of document text sent to the fact-extraction agent per call.</summary>
    public int FactBatchChars { get; set; } = 6000;

    /// <summary>Concurrent fact-extraction batches per document.</summary>
    public int MaxParallelBatches { get; set; } = 1;

    /// <summary>
    /// Upper bound on LLM fact-extraction batches per document (≈ FactBatchChars each). Keeps a 300-page scan from
    /// queueing hundreds of LLM calls; deterministic rule extraction still covers every page. 0 = unlimited.
    /// </summary>
    public int MaxFactBatches { get; set; } = 25;

    /// <summary>Hits requested from the index per retrieval query.</summary>
    public int RetrievalTopK { get; set; } = 8;

    /// <summary>Maximum numbered sources [S#] handed to analysis/drafting agents.</summary>
    public int MaxSources { get; set; } = 12;

    /// <summary>Maximum facts [F#] handed to analysis/drafting agents.</summary>
    public int MaxFacts { get; set; } = 60;

    /// <summary>Minimum token coverage for an LLM-quoted evidence string to count as found in the source.</summary>
    public double GroundingThreshold { get; set; } = 0.80;

    /// <summary>Revise drafts whose verification finds high-severity problems.</summary>
    public int MaxRepairRounds { get; set; } = 1;

    /// <summary>Order used for ambiguous numeric dates like 04/05/2023: "DMY" (UK/IN/EU) or "MDY" (US).</summary>
    public string DateOrder { get; set; } = "DMY";

    public ModelTier ClassifierTier { get; set; } = ModelTier.Fast;
    public ModelTier ExtractionTier { get; set; } = ModelTier.Fast;
    public ModelTier PlannerTier { get; set; } = ModelTier.Fast;
    public ModelTier AnalysisTier { get; set; } = ModelTier.Reasoning;
    public ModelTier DraftingTier { get; set; } = ModelTier.Reasoning;
}
