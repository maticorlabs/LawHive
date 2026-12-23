using System.Net;
using System.Text;
using LawHive.Llm;

namespace LawHive.Llm.Tests;

/// <summary>Captures outgoing requests and returns scripted responses.</summary>
public sealed class RecordingHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        return respond(request, body);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public sealed class StubHttpClientFactory(HttpMessageHandler handler, string? baseAddress = null) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) =>
        new(handler, disposeHandler: false) { BaseAddress = baseAddress is null ? null : new Uri(baseAddress) };
}

public sealed class FakeProvider(string name, bool enabled = true, bool local = true, Func<LlmRequest, string>? respond = null, Exception? fail = null) : ILlmProvider
{
    public int Calls { get; private set; }
    public string Name { get; } = name;
    public bool IsEnabled { get; } = enabled;
    public bool IsLocal { get; } = local;
    public string ModelFor(ModelTier tier) => $"{Name.ToLowerInvariant()}-{tier.ToString().ToLowerInvariant()}";

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken)
    {
        Calls++;
        if (fail is not null) throw fail;
        return Task.FromResult(new LlmResponse(respond?.Invoke(request) ?? "ok", Name, ModelFor(request.Tier), 5));
    }
}
