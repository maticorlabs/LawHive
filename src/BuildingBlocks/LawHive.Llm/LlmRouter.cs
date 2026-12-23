using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LawHive.Llm;

/// <summary>
/// Routes requests to the primary provider (local Ollama by default) and falls back through the
/// configured secondary providers. Cloud providers are skipped unless explicitly enabled, and always
/// skipped for <see cref="LlmRequest.LocalOnly"/> requests.
/// </summary>
public sealed class LlmRouter : ILlmClient
{
    private readonly IReadOnlyList<ILlmProvider> _ordered;
    private readonly ILogger<LlmRouter> _logger;

    public LlmRouter(IEnumerable<ILlmProvider> providers, IOptions<LlmOptions> options, ILogger<LlmRouter> logger)
    {
        _logger = logger;
        var all = providers.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var order = new[] { options.Value.Primary }.Concat(options.Value.Fallbacks)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        _ordered = order.Where(all.ContainsKey).Select(n => all[n]).ToList();
        if (_ordered.Count == 0)
        {
            throw new InvalidOperationException($"No LLM provider matches Llm:Primary '{options.Value.Primary}'.");
        }
    }

    public IReadOnlyList<ILlmProvider> Providers => _ordered;

    public string DescribeModel(ModelTier tier)
    {
        var p = _ordered.FirstOrDefault(p => p.IsEnabled) ?? _ordered[0];
        return $"{p.Name}/{p.ModelFor(tier)}";
    }

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        var errors = new List<Exception>();
        foreach (var provider in _ordered)
        {
            if (!provider.IsEnabled) continue;
            if (request.LocalOnly && !provider.IsLocal) continue;
            if (string.IsNullOrWhiteSpace(provider.ModelFor(request.Tier))) continue;

            try
            {
                var response = await provider.CompleteAsync(request, cancellationToken);
                _logger.LogInformation("LLM {Provider}/{Model} {Tier} completed in {Elapsed} ms (in {In} / out {Out} tokens)",
                    response.Provider, response.Model, request.Tier, response.ElapsedMs, response.PromptTokens, response.CompletionTokens);
                return response with { Content = JsonOutput.StripThinking(response.Content) };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "LLM provider {Provider} failed for tier {Tier}; trying next provider", provider.Name, request.Tier);
                errors.Add(ex);
            }
        }
        throw new LlmUnavailableException($"No LLM provider could complete the {request.Tier} request", errors);
    }

    public async Task<LlmJsonResult<T>> CompleteJsonAsync<T>(LlmRequest request, CancellationToken cancellationToken = default)
    {
        var jsonRequest = request with { JsonMode = true };
        var response = await CompleteAsync(jsonRequest, cancellationToken);
        if (JsonOutput.TryDeserialize<T>(response.Content, out var value, out var error))
        {
            return new LlmJsonResult<T>(value!, response);
        }

        _logger.LogWarning("Model returned invalid JSON ({Error}); asking it to repair once", error);
        var repair = jsonRequest with
        {
            Messages =
            [
                .. request.Messages,
                LlmMessage.Assistant(response.Content),
                LlmMessage.User($"Your previous reply was not valid JSON ({error}). Reply again with ONLY the corrected JSON object, no prose.")
            ]
        };
        var second = await CompleteAsync(repair, cancellationToken);
        if (JsonOutput.TryDeserialize<T>(second.Content, out value, out error))
        {
            return new LlmJsonResult<T>(value!, second with { ElapsedMs = second.ElapsedMs + response.ElapsedMs });
        }
        throw new LlmOutputException($"Model output could not be parsed as {typeof(T).Name}: {error}", second.Content);
    }
}
