using System.Net.Http.Headers;
using LawHive.Gateway;
using LawHive.ServiceDefaults;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Transforms;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("gateway", requireServiceAuth: false);
builder.AddGatewayAuthentication();

var maxUpload = builder.Configuration.GetValue<long?>("Gateway:MaxUploadBytes") ?? 512L * 1024 * 1024;
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = maxUpload);

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddTransforms(t => t.AddRequestTransform(ctx =>
    {
        // Never pass browser credentials downstream: the session cookie and any client-supplied Authorization header are
        // replaced by a short-lived service token naming the signed-in user.
        var headers = ctx.ProxyRequest.Headers;
        headers.Remove("Cookie");
        headers.Remove("Authorization");
        var user = UserIdentity.From(ctx.HttpContext.User)
            ?? throw new InvalidOperationException("Proxying an unauthenticated request");
        var tokens = ctx.HttpContext.RequestServices.GetRequiredService<ServiceTokenService>();
        headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.Issue(ServiceClaims.Gateway, user));
        return ValueTask.CompletedTask;
    }));
builder.Services.AddHttpClient("health", c => c.Timeout = TimeSpan.FromSeconds(15));

var app = builder.Build();
app.MapDefaultEndpoints();
app.UseGatewayAuthentication();
app.UseDefaultFiles();
app.UseStaticFiles();

// Aggregated status of every microservice (and, through them, Ollama and the OCR engine) for the UI.
app.MapGet("/api/system/health", async (IHttpClientFactory factory, IOptions<ServiceEndpoints> endpoints, CancellationToken ct) =>
{
    var e = endpoints.Value;
    var services = new Dictionary<string, string>
    {
        ["documents"] = e.Documents,
        ["extraction"] = e.Extraction,
        ["index"] = e.Index,
        ["agents"] = e.Agents
    };
    var http = factory.CreateClient("health");
    var results = await Task.WhenAll(services.Select(async kv =>
    {
        try
        {
            using var response = await http.GetAsync($"{kv.Value.TrimEnd('/')}/health", ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return new { name = kv.Key, reachable = true, detail = System.Text.Json.JsonDocument.Parse(body).RootElement.Clone() };
        }
        catch (Exception ex)
        {
            return new { name = kv.Key, reachable = false, detail = System.Text.Json.JsonSerializer.SerializeToElement(new { status = "Unreachable", error = ex.Message }) };
        }
    }));
    return Results.Ok(results);
}).WithName("SystemHealth");

app.MapAuthEndpoints();
app.MapReverseProxy();
app.MapFallbackToFile("index.html");

app.Run();

public partial class Program;
