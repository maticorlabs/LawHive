using LawHive.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LawHive.Llm.Tests;

public class LlmRouterTests
{
    private static LlmRouter Router(params ILlmProvider[] providers) =>
        new(providers, Options.Create(new LlmOptions { Primary = "Ollama", Fallbacks = ["Gemini", "Grok"] }), NullLogger<LlmRouter>.Instance);

    private static LlmRequest Request(bool localOnly = false) => new() { Messages = [LlmMessage.User("q")], LocalOnly = localOnly };

    [Fact]
    public async Task UsesPrimaryWhenHealthy()
    {
        var ollama = new FakeProvider("Ollama", respond: _ => "local");
        var gemini = new FakeProvider("Gemini", local: false);
        var response = await Router(ollama, gemini).CompleteAsync(Request());
        Assert.Equal("Ollama", response.Provider);
        Assert.Equal(0, gemini.Calls);
    }

    [Fact]
    public async Task FallsBackInConfiguredOrder()
    {
        var ollama = new FakeProvider("Ollama", fail: new HttpRequestException("down"));
        var gemini = new FakeProvider("Gemini", local: false, fail: new HttpRequestException("quota"));
        var grok = new FakeProvider("Grok", local: false, respond: _ => "from grok");
        var response = await Router(grok, gemini, ollama).CompleteAsync(Request());
        Assert.Equal("Grok", response.Provider);
        Assert.Equal(1, ollama.Calls);
        Assert.Equal(1, gemini.Calls);
    }

    [Fact]
    public async Task SkipsDisabledProviders()
    {
        var ollama = new FakeProvider("Ollama", fail: new HttpRequestException("down"));
        var gemini = new FakeProvider("Gemini", enabled: false, local: false);
        var ex = await Assert.ThrowsAsync<LlmUnavailableException>(() => Router(ollama, gemini).CompleteAsync(Request()));
        Assert.Equal(0, gemini.Calls);
        Assert.Single(ex.Errors);
    }

    [Fact]
    public async Task LocalOnlyRequestsNeverReachCloud()
    {
        var ollama = new FakeProvider("Ollama", fail: new HttpRequestException("down"));
        var gemini = new FakeProvider("Gemini", local: false, respond: _ => "cloud");
        await Assert.ThrowsAsync<LlmUnavailableException>(() => Router(ollama, gemini).CompleteAsync(Request(localOnly: true)));
        Assert.Equal(0, gemini.Calls);
    }

    [Fact]
    public async Task StripsThinkingFromContent()
    {
        var ollama = new FakeProvider("Ollama", respond: _ => "<think>hmm</think>Final answer");
        Assert.Equal("Final answer", (await Router(ollama).CompleteAsync(Request())).Content);
    }

    private sealed record Payload(string Name);

    [Fact]
    public async Task CompleteJsonAsync_RepairsInvalidJsonOnce()
    {
        var calls = 0;
        var ollama = new FakeProvider("Ollama", respond: r =>
        {
            calls++;
            Assert.True(r.JsonMode);
            return calls == 1 ? "name: oops" : "{\"name\": \"fixed\"}";
        });
        var result = await Router(ollama).CompleteJsonAsync<Payload>(Request());
        Assert.Equal("fixed", result.Value.Name);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CompleteJsonAsync_ThrowsAfterFailedRepair()
    {
        var ollama = new FakeProvider("Ollama", respond: _ => "still not json");
        var ex = await Assert.ThrowsAsync<LlmOutputException>(() => Router(ollama).CompleteJsonAsync<Payload>(Request()));
        Assert.Equal("still not json", ex.RawOutput);
    }

    [Fact]
    public void Constructor_RejectsUnknownPrimary()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new LlmRouter([new FakeProvider("Other")], Options.Create(new LlmOptions { Primary = "Ollama" }), NullLogger<LlmRouter>.Instance));
    }
}
