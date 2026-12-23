using LawHive.Llm;

namespace LawHive.Llm.Tests;

public class JsonOutputTests
{
    [Fact]
    public void ExtractJson_ReturnsPlainObject()
    {
        Assert.Equal("{\"a\":1}", JsonOutput.ExtractJson("{\"a\":1}"));
    }

    [Fact]
    public void ExtractJson_StripsCodeFencesAndProse()
    {
        var raw = "Sure! Here is the result:\n```json\n{\"facts\": [{\"value\": \"x\"}]}\n```\nLet me know.";
        Assert.Equal("{\"facts\": [{\"value\": \"x\"}]}", JsonOutput.ExtractJson(raw));
    }

    [Fact]
    public void ExtractJson_IgnoresBracesInsideStrings()
    {
        var raw = "{\"evidence\": \"clause {7} says \\\"pay\\\" }\", \"n\": 2}";
        Assert.Equal(raw, JsonOutput.ExtractJson(raw));
    }

    [Fact]
    public void ExtractJson_SkipsThinkingBlock()
    {
        var raw = "<think>maybe {\"wrong\": true}</think>{\"right\": true}";
        Assert.Equal("{\"right\": true}", JsonOutput.ExtractJson(raw));
    }

    [Fact]
    public void ExtractJson_ReturnsNullWhenNoJson()
    {
        Assert.Null(JsonOutput.ExtractJson("I cannot help with that."));
        Assert.Null(JsonOutput.ExtractJson("{ broken"));
    }

    [Fact]
    public void StripThinking_RemovesUnterminatedBlock()
    {
        Assert.Equal("Answer", JsonOutput.StripThinking("Answer<think>still reasoning"));
    }

    private sealed record Sample(string Kind, int Page, List<string> Items);

    [Fact]
    public void TryDeserialize_IsCaseInsensitiveAndTolerant()
    {
        var ok = JsonOutput.TryDeserialize<Sample>("{\"KIND\": \"Party\", \"page\": \"3\", \"items\": [\"a\",],}", out var value, out var error);
        Assert.True(ok, error);
        Assert.Equal("Party", value!.Kind);
        Assert.Equal(3, value.Page);
        Assert.Single(value.Items);
    }
}
