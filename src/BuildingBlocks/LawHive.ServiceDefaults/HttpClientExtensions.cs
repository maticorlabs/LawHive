using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;

namespace LawHive.ServiceDefaults;

public static class HttpClientExtensions
{
    /// <summary>
    /// Registers a typed client for service-to-service calls with retries, circuit breaking and a
    /// per-attempt timeout sized for the work behind the endpoint (LLM-backed endpoints can take minutes).
    /// </summary>
    public static IHttpClientBuilder AddServiceClient<TClient, TImplementation>(
        this IServiceCollection services,
        Func<ServiceEndpoints, string> baseUrl,
        TimeSpan attemptTimeout,
        int maxRetries = 2)
        where TClient : class
        where TImplementation : class, TClient
    {
        var builder = services
            .AddHttpClient<TClient, TImplementation>((sp, client) =>
            {
                var endpoints = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ServiceEndpoints>>().Value;
                client.BaseAddress = new Uri(baseUrl(endpoints).TrimEnd('/') + "/");
                // With retries, timeouts are owned by the resilience pipeline; long-running (non-retried) calls use a plain timeout.
                client.Timeout = maxRetries > 0 ? Timeout.InfiniteTimeSpan : attemptTimeout;
            })
            .AddHttpMessageHandler<CorrelationIdHandler>()
            .AddHttpMessageHandler<ServiceTokenHandler>();

        // Long LLM/OCR operations are not retried: re-running a 10-minute job on timeout only doubles the wait.
        return maxRetries > 0 ? builder.AddLawHiveResilience(attemptTimeout, maxRetries) : builder;
    }

    public static IHttpClientBuilder AddLawHiveResilience(this IHttpClientBuilder builder, TimeSpan attemptTimeout, int maxRetries)
    {
        builder.AddStandardResilienceHandler(o =>
        {
            o.AttemptTimeout.Timeout = attemptTimeout;
            o.Retry.MaxRetryAttempts = Math.Max(1, maxRetries);
            o.Retry.Delay = TimeSpan.FromMilliseconds(500);
            o.TotalRequestTimeout.Timeout = attemptTimeout * (o.Retry.MaxRetryAttempts + 1) + TimeSpan.FromSeconds(30);
            o.CircuitBreaker.SamplingDuration = attemptTimeout * 2 + TimeSpan.FromSeconds(1);
        });
        return builder;
    }
}

/// <summary>Propagates the inbound correlation id to downstream services.</summary>
public sealed class CorrelationIdHandler(IHttpContextAccessor accessor) : DelegatingHandler
{
    public const string Header = "X-Correlation-Id";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var id = accessor.HttpContext?.TraceIdentifier ?? CorrelationContext.Current;
        if (!string.IsNullOrEmpty(id) && !request.Headers.Contains(Header))
        {
            request.Headers.TryAddWithoutValidation(Header, id);
        }
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>Correlation id for background work that has no HttpContext.</summary>
public static class CorrelationContext
{
    private static readonly AsyncLocal<string?> CurrentId = new();
    public static string? Current { get => CurrentId.Value; set => CurrentId.Value = value; }
}

public sealed class CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue(CorrelationIdHandler.Header, out var incoming) && !string.IsNullOrWhiteSpace(incoming))
        {
            context.TraceIdentifier = incoming.ToString();
        }
        context.Response.Headers[CorrelationIdHandler.Header] = context.TraceIdentifier;
        using (logger.BeginScope("cid:{CorrelationId}", context.TraceIdentifier))
        {
            await next(context);
        }
    }
}
