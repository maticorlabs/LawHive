using System.Text.Json.Nodes;
using LawHive.Agents.Api.Drafting;
using LawHive.Contracts;
using LawHive.Llm;
using Microsoft.Extensions.Options;

namespace LawHive.Agents.Api.Agents;

/// <summary>Case analyst: summary, issues, strengths, risks and gaps — every point cited.</summary>
public sealed class CaseAnalystAgent(ILlmClient llm, IOptions<AgentsOptions> options)
{
    public const string Name = "CaseAnalyst";

    private static readonly JsonNode Schema = JsonNode.Parse(
        """
        {
          "type": "object",
          "properties": {
            "summary": { "type": "string" },
            "keyIssues": { "type": "array", "items": { "type": "string" } },
            "strengths": { "type": "array", "items": { "type": "string" } },
            "risks": { "type": "array", "items": { "type": "string" } },
            "missingInformation": { "type": "array", "items": { "type": "string" } }
          },
          "required": ["summary", "keyIssues", "strengths", "risks", "missingInformation"]
        }
        """)!;

    public sealed record Output(string? Summary, List<string>? KeyIssues, List<string>? Strengths, List<string>? Risks, List<string>? MissingInformation);

    public async Task<(Output Result, AgentTrace Trace)> RunAsync(CaseContext context, string? focus, CancellationToken ct)
    {
        var tier = options.Value.AnalysisTier;
        var system =
            $"""
            You are a senior litigation associate preparing an internal case assessment for the supervising lawyer.
            {GroundingRules.Text}
            Produce JSON with:
            - summary: one concise paragraph — who the parties are, what happened, what is in dispute. Cite every fact.
            - keyIssues: the legal and factual questions that will decide the matter, each specific and cited.
            - strengths: points in the client's favour, each cited.
            - risks: weaknesses, limitation/deadline exposure, evidential gaps, contradictions between documents — each cited.
            - missingInformation: specific documents or facts the lawyer should obtain (no citation needed).
            """;
        var user = $"{context.Render()}\n\nTASK: Assess this matter.{(string.IsNullOrWhiteSpace(focus) ? "" : $" Focus on: {focus}")}";

        return await AgentTracing.RunAsync(Name, llm.DescribeModel(tier), async () =>
            (await llm.CompleteJsonAsync<Output>(new LlmRequest
            {
                Tier = tier,
                JsonSchema = Schema,
                MaxTokens = 2500,
                Temperature = 0.1,
                Messages = [LlmMessage.System(system), LlmMessage.User(user)]
            }, ct)).Value);
    }
}

/// <summary>Answers a lawyer's question about the case strictly from the documents.</summary>
public sealed class AnswerAgent(ILlmClient llm, IOptions<AgentsOptions> options)
{
    public const string Name = "Answerer";
    public const string NotEstablished = "The documents provided do not establish this.";

    public async Task<(string Answer, AgentTrace Trace)> RunAsync(CaseContext context, string question, CancellationToken ct)
    {
        var tier = options.Value.AnalysisTier;
        var system =
            $"""
            You answer questions about a legal matter for the lawyer handling it.
            {GroundingRules.Text}
            Answer directly in the first sentence, then give the supporting detail. Quote short exact phrases from the
            sources where wording matters. If the sources do not answer the question, reply exactly:
            "{NotEstablished}" and then state what document or information would answer it.
            """;
        return await AgentTracing.RunAsync(Name, llm.DescribeModel(tier), async () =>
            (await llm.CompleteAsync(new LlmRequest
            {
                Tier = tier,
                MaxTokens = 1200,
                Temperature = 0.1,
                Messages = [LlmMessage.System(system), LlmMessage.User($"{context.Render()}\n\nQUESTION: {question}")]
            }, ct)).Content.Trim());
    }
}

/// <summary>Drafting agent: produces a structured, fully cited draft and can revise it from verifier feedback.</summary>
public sealed class DraftingAgent(ILlmClient llm, IOptions<AgentsOptions> options)
{
    public const string Name = "Drafter";

    public async Task<(string Draft, AgentTrace Trace)> DraftAsync(CaseContext context, DraftTemplate template, DraftRequest request, CancellationToken ct)
    {
        var tier = options.Value.DraftingTier;
        var system =
            $"""
            You are an experienced lawyer drafting a {template.Title}.
            {GroundingRules.Text}
            Format: Markdown. Follow this structure:
            {template.Structure}
            Keep citation tags in the draft — the lawyer reviews them before removing. Use [[MISSING: ...]] for every
            detail the documents do not give (addresses, dates, amounts, names, signatory). Tone: {request.Tone ?? template.DefaultTone}.
            {(string.IsNullOrWhiteSpace(request.Jurisdiction) ? "" : $"Jurisdiction: {request.Jurisdiction}. Use its conventions, but do not invent statutes or cases.")}
            """;
        var user = $"{context.Render()}\n\nDRAFTING INSTRUCTIONS FROM THE LAWYER:\n{(string.IsNullOrWhiteSpace(request.Instructions) ? "(none beyond the template)" : request.Instructions)}";

        return await AgentTracing.RunAsync(Name, llm.DescribeModel(tier), async () =>
            (await llm.CompleteAsync(new LlmRequest
            {
                Tier = tier,
                MaxTokens = 3500,
                Temperature = 0.2,
                Messages = [LlmMessage.System(system), LlmMessage.User(user)]
            }, ct)).Content.Trim());
    }

    public async Task<(string Draft, AgentTrace Trace)> ReviseAsync(CaseContext context, string draft, VerificationReport report, CancellationToken ct)
    {
        var tier = options.Value.DraftingTier;
        var problems = string.Join("\n", report.Issues
            .Where(i => i.Severity is "High" or "Medium")
            .Take(25)
            .Select(i => $"- [{i.Severity}] \"{i.Sentence}\" → {i.Problem}"));
        var system =
            $"""
            You are revising a legal draft after an automated citation check.
            {GroundingRules.Text}
            Fix ONLY the listed problems: correct values to match the cited source, cite the right source, or replace
            unsupported details with [[MISSING: ...]]. Keep everything else unchanged. Return the full revised draft in Markdown.
            """;
        var user = $"{context.Render()}\n\nCURRENT DRAFT:\n{draft}\n\nPROBLEMS FOUND:\n{problems}";

        return await AgentTracing.RunAsync(Name + ".Revise", llm.DescribeModel(tier), async () =>
            (await llm.CompleteAsync(new LlmRequest
            {
                Tier = tier,
                MaxTokens = 3500,
                Temperature = 0.1,
                Messages = [LlmMessage.System(system), LlmMessage.User(user)]
            }, ct)).Content.Trim());
    }
}
