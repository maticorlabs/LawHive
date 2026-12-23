using System.Text.Json.Nodes;
using LawHive.Agents.Api.Rules;
using LawHive.Contracts;
using LawHive.Llm;
using Microsoft.Extensions.Options;

namespace LawHive.Agents.Api.Agents;

/// <summary>Intake agent: identifies document type, date, parties and a short factual summary.</summary>
public sealed class ClassifierAgent(ILlmClient llm, IOptions<AgentsOptions> options)
{
    public const string Name = "Classifier";

    internal static readonly string[] DocumentTypes =
    [
        "Contract / Agreement", "Lease / Tenancy", "Deed / Conveyance", "Will / Testament", "Power of Attorney",
        "Court Pleading (complaint, plaint, petition, claim)", "Court Order / Judgment", "Affidavit / Witness Statement",
        "Legal Notice / Demand", "Correspondence (letter)", "Email", "Invoice / Financial Record", "Police Report / FIR",
        "Medical Record", "Corporate Record", "Statute / Regulation", "Identity / Certificate", "Other"
    ];

    private static readonly JsonNode Schema = JsonNode.Parse(
        """
        {
          "type": "object",
          "properties": {
            "documentType": { "type": "string" },
            "documentDate": { "type": ["string", "null"] },
            "parties": { "type": "array", "items": { "type": "string" } },
            "summary": { "type": "string" },
            "language": { "type": "string" }
          },
          "required": ["documentType", "documentDate", "parties", "summary", "language"]
        }
        """)!;

    private sealed record Output(string? DocumentType, string? DocumentDate, List<string>? Parties, string? Summary, string? Language);

    public async Task<(DocumentProfile Profile, AgentTrace Trace)> RunAsync(IntakeRequest request, CancellationToken ct)
    {
        var tier = options.Value.ClassifierTier;
        var all = string.Join("\n", request.Pages.Select(p => $"=== Page {p.PageNumber} ===\n{p.Text}"));
        // Openings identify the instrument; endings carry signatures and execution dates.
        var excerpt = all.Length <= 7000 ? all : all[..5500] + "\n[...]\n" + all[^1500..];

        var system =
            $"""
            You are a legal document intake clerk. Classify the document and summarise it factually.
            - documentType: choose the closest of: {string.Join("; ", DocumentTypes)}.
            - documentDate: the date the document was made/signed/sent, copied exactly as written, or null if not stated.
            - parties: names of people/organisations with their role in brackets, e.g. "Ravi Kumar (Tenant)". Only names that appear in the text.
            - summary: 2-3 factual sentences: what the document is, who it involves, and its key terms or allegations. No opinions.
            - language: the document's language.
            Respond with JSON only.
            """;

        var (result, trace) = await AgentTracing.RunAsync(Name, llm.DescribeModel(tier), async () =>
        {
            var response = await llm.CompleteJsonAsync<Output>(new LlmRequest
            {
                Tier = tier,
                JsonSchema = Schema,
                MaxTokens = 700,
                Messages = [LlmMessage.System(system), LlmMessage.User($"Document file name: {request.DocumentName}\n\n{excerpt}")]
            }, ct);
            return response.Value;
        }, r => r.DocumentType);

        var profile = new DocumentProfile(
            string.IsNullOrWhiteSpace(result.DocumentType) ? "Other" : result.DocumentType.Trim(),
            string.IsNullOrWhiteSpace(result.DocumentDate) ? null : result.DocumentDate.Trim(),
            (result.Parties ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct().Take(20).ToList(),
            result.Summary?.Trim() ?? "",
            string.IsNullOrWhiteSpace(result.Language) ? "Unknown" : result.Language.Trim());
        return (profile, trace);
    }

    /// <summary>Fallback profile when the LLM is unavailable — built only from deterministic signals.</summary>
    public static DocumentProfile Fallback(IntakeRequest request, IReadOnlyList<ExtractedFact> ruleFacts)
    {
        var firstDate = ruleFacts.FirstOrDefault(f => f.Kind == FactKind.Date);
        var firstLine = request.Pages.FirstOrDefault()?.Text.Split('\n').FirstOrDefault(l => l.Trim().Length > 3)?.Trim() ?? "";
        return new DocumentProfile("Unclassified", firstDate?.Value, [],
            firstLine.Length > 160 ? firstLine[..160] + "…" : firstLine, "Unknown");
    }
}
