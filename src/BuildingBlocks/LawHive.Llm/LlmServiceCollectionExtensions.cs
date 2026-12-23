using LawHive.Llm.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace LawHive.Llm;

public static class LlmServiceCollectionExtensions
{
    /// <summary>
    /// Registers local Ollama (chat + embeddings) plus opt-in Gemini / Grok / OpenAI fallbacks behind <see cref="ILlmClient"/>.
    /// </summary>
    public static IServiceCollection AddLawHiveLlm(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<LlmOptions>(configuration.GetSection(LlmOptions.Section));

        services.AddHttpClient(OllamaProvider.HttpClientName, (sp, client) =>
        {
            var o = sp.GetRequiredService<IOptions<LlmOptions>>().Value.Ollama;
            client.BaseAddress = new Uri(o.BaseUrl.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(o.TimeoutSeconds);
        });
        services.AddHttpClient(GeminiProvider.HttpClientName, (sp, client) =>
            client.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<LlmOptions>>().Value.Gemini.TimeoutSeconds));
        services.AddHttpClient("grok", (sp, client) =>
            client.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<LlmOptions>>().Value.Grok.TimeoutSeconds));
        services.AddHttpClient("openai", (sp, client) =>
            client.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<LlmOptions>>().Value.OpenAI.TimeoutSeconds));

        services.AddSingleton<OllamaProvider>();
        services.AddSingleton<ILlmProvider>(sp => sp.GetRequiredService<OllamaProvider>());
        services.AddSingleton<IEmbeddingProvider>(sp => sp.GetRequiredService<OllamaProvider>());
        services.AddSingleton<ILlmProvider, GeminiProvider>();
        services.AddSingleton<ILlmProvider>(sp => new OpenAiCompatibleProvider(
            "Grok", sp.GetRequiredService<IOptions<LlmOptions>>().Value.Grok, sp.GetRequiredService<IHttpClientFactory>()));
        services.AddSingleton<ILlmProvider>(sp => new OpenAiCompatibleProvider(
            "OpenAI", sp.GetRequiredService<IOptions<LlmOptions>>().Value.OpenAI, sp.GetRequiredService<IHttpClientFactory>()));

        services.AddSingleton<ILlmClient, LlmRouter>();
        return services;
    }

    public static IHealthChecksBuilder AddOllamaHealthCheck(this IHealthChecksBuilder builder, params ModelTier[] requiredTiers) =>
        builder.Add(new HealthCheckRegistration(
            "ollama",
            sp => new OllamaHealthCheck(sp.GetRequiredService<OllamaProvider>(), sp.GetRequiredService<IOptions<LlmOptions>>(), requiredTiers),
            HealthStatus.Degraded,
            ["ready"],
            TimeSpan.FromSeconds(10)));
}

public sealed class OllamaHealthCheck(OllamaProvider ollama, IOptions<LlmOptions> options, ModelTier[] requiredTiers) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var installed = await ollama.ListModelsAsync(cancellationToken);
            var o = options.Value.Ollama;
            var required = requiredTiers.Select(ollama.ModelFor).Append(o.EmbeddingModel).Distinct().ToList();
            var missing = required.Where(r => !installed.Any(i => ModelMatches(i, r))).ToList();
            var data = new Dictionary<string, object>
            {
                ["baseUrl"] = o.BaseUrl,
                ["installed"] = installed,
                ["missing"] = missing
            };
            return missing.Count == 0
                ? HealthCheckResult.Healthy("Ollama reachable; all models installed", data)
                : HealthCheckResult.Degraded($"Missing models: {string.Join(", ", missing)} (run: ollama pull <model>)", data: data);
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Degraded($"Ollama unreachable at {options.Value.Ollama.BaseUrl}: {ex.Message}");
        }
    }

    internal static bool ModelMatches(string installed, string required) =>
        string.Equals(installed, required, StringComparison.OrdinalIgnoreCase) ||
        (!required.Contains(':') && string.Equals(installed, required + ":latest", StringComparison.OrdinalIgnoreCase));
}
