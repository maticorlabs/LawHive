using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LawHive.Llm;

/// <summary>Robust handling of model output: strips reasoning blocks and code fences and isolates the JSON payload.</summary>
public static partial class JsonOutput
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: true) }
    };

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();

    [GeneratedRegex(@"^\s*```[a-zA-Z]*\s*|\s*```\s*$", RegexOptions.Multiline)]
    private static partial Regex CodeFence();

    public static string StripThinking(string content)
    {
        if (string.IsNullOrEmpty(content)) return content;
        var stripped = ThinkBlock().Replace(content, "");
        // An unterminated <think> (truncated output) — drop everything up to the last close tag or the block start.
        var open = stripped.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (open >= 0) stripped = stripped[..open];
        return stripped.Trim();
    }

    /// <summary>Returns the first complete JSON object/array found in <paramref name="content"/>, or null.</summary>
    public static string? ExtractJson(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var text = CodeFence().Replace(StripThinking(content), "").Trim();

        for (var start = 0; start < text.Length; start++)
        {
            var c = text[start];
            if (c != '{' && c != '[') continue;
            var end = FindMatchingEnd(text, start);
            if (end < 0) continue;
            var candidate = text[start..(end + 1)];
            if (IsValidJson(candidate)) return candidate;
        }
        return null;
    }

    public static bool TryDeserialize<T>(string content, out T? value, out string? error)
    {
        value = default;
        error = null;
        var json = ExtractJson(content);
        if (json is null)
        {
            error = "No JSON object found in model output.";
            return false;
        }
        try
        {
            value = JsonSerializer.Deserialize<T>(json, Options);
            if (value is null)
            {
                error = "JSON deserialised to null.";
                return false;
            }
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static int FindMatchingEnd(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            switch (c)
            {
                case '"': inString = true; break;
                case '{' or '[': depth++; break;
                case '}' or ']':
                    depth--;
                    if (depth == 0) return i;
                    break;
            }
        }
        return -1;
    }

    private static bool IsValidJson(string candidate)
    {
        try
        {
            using var _ = JsonDocument.Parse(candidate, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
