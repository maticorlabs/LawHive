using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Scalar.AspNetCore;

namespace LawHive.ServiceDefaults;

public static class ServiceDefaultsExtensions
{
    /// <summary>
    /// Cross-cutting defaults shared by every LawHive microservice: structured logging, ProblemDetails,
    /// health checks, OpenAPI, consistent JSON and correlation-id propagation.
    /// </summary>
    /// <param name="requireServiceAuth">
    /// True for backend services: every endpoint except health probes requires a valid service token (see <see cref="ServiceTokenService"/>).
    /// The gateway passes false and authenticates people itself.
    /// </param>
    public static WebApplicationBuilder AddServiceDefaults(this WebApplicationBuilder builder, string serviceName, bool requireServiceAuth = true)
    {
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss.fff ";
            o.IncludeScopes = true;
        });

        builder.Services.AddProblemDetails(o => o.CustomizeProblemDetails = ctx =>
        {
            ctx.ProblemDetails.Extensions["service"] = serviceName;
            ctx.ProblemDetails.Extensions["correlationId"] = ctx.HttpContext.TraceIdentifier;
        });
        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(serviceName), tags: ["live"]);
        builder.Services.AddOpenApi();
        builder.Services.ConfigureHttpJsonOptions(o => ConfigureJson(o.SerializerOptions));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddTransient<CorrelationIdHandler>();
        builder.Services.Configure<ServiceEndpoints>(builder.Configuration.GetSection(ServiceEndpoints.Section));
        builder.Services.AddSingleton(new ServiceInfo(serviceName, requireServiceAuth));

        builder.Services.Configure<ServiceAuthOptions>(builder.Configuration.GetSection(ServiceAuthOptions.Section));
        builder.Services.AddSingleton<ServiceTokenService>();
        builder.Services.AddTransient<ServiceTokenHandler>();
        if (requireServiceAuth)
        {
            builder.Services.AddAuthentication(ServiceAuthenticationDefaults.Scheme)
                .AddScheme<AuthenticationSchemeOptions, ServiceAuthenticationHandler>(ServiceAuthenticationDefaults.Scheme, null);
            builder.Services.AddSingleton<IAuthorizationHandler, InternalCallerHandler>();
            builder.Services.AddAuthorizationBuilder()
                .SetFallbackPolicy(new AuthorizationPolicyBuilder(ServiceAuthenticationDefaults.Scheme).RequireAuthenticatedUser().Build())
                .AddPolicy(ServiceAuthPolicies.Internal, p => p.AddAuthenticationSchemes(ServiceAuthenticationDefaults.Scheme)
                    .RequireAuthenticatedUser().AddRequirements(new InternalCallerRequirement()));
        }
        return builder;
    }

    public static void ConfigureJson(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        if (!options.Converters.OfType<JsonStringEnumConverter>().Any())
        {
            options.Converters.Add(new JsonStringEnumConverter());
        }
    }

    public static JsonSerializerOptions JsonOptions { get; } = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        ConfigureJson(o);
        return o;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseMiddleware<CorrelationIdMiddleware>();

        // Fail fast at startup when the shared service key is missing or too short.
        app.Services.GetRequiredService<ServiceTokenService>();
        if (app.Services.GetRequiredService<ServiceInfo>().RequireServiceAuth)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }

        app.MapOpenApi();
        app.MapScalarApiReference();

        // Health probes stay anonymous so orchestrators and the start script can poll them.
        app.MapHealthChecks("/alive", new HealthCheckOptions { Predicate = r => r.Tags.Contains("live") }).AllowAnonymous();
        app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = WriteHealthJson }).AllowAnonymous();
        return app;
    }

    private static Task WriteHealthJson(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        var info = context.RequestServices.GetRequiredService<ServiceInfo>();
        var payload = new
        {
            service = info.Name,
            status = report.Status.ToString(),
            durationMs = (long)report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(e => new
            {
                name = e.Key,
                status = e.Value.Status.ToString(),
                description = e.Value.Description,
                data = e.Value.Data
            })
        };
        return context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions));
    }
}

public sealed record ServiceInfo(string Name, bool RequireServiceAuth = true);

/// <summary>Base URLs of sibling microservices (configured under "Services").</summary>
public sealed class ServiceEndpoints
{
    public const string Section = "Services";
    public string Documents { get; set; } = "http://localhost:5101";
    public string Extraction { get; set; } = "http://localhost:5102";
    public string Index { get; set; } = "http://localhost:5103";
    public string Agents { get; set; } = "http://localhost:5104";
}
