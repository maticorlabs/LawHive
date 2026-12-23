using System.Globalization;
using System.Text.RegularExpressions;

namespace LawHive.Agents.Api.Rules;

/// <summary>Finds and normalises dates (ISO yyyy-MM-dd), including archaic forms like "the 5th day of March, A.D. 1923".</summary>
public static partial class DateNormalizer
{
    private const string Month =
        @"(?<month>January|February|March|April|May|June|July|August|September|October|November|December|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sept|Sep|Oct|Nov|Dec)\.?";

    [GeneratedRegex(@"\b(?<y>1[5-9]\d{2}|20\d{2})-(?<m>0?[1-9]|1[0-2])-(?<d>0?[1-9]|[12]\d|3[01])\b")]
    public static partial Regex Iso();

    [GeneratedRegex(@"\b(?<d>[0-3]?\d)(?:st|nd|rd|th)?\s+(?:day\s+of\s+)?" + Month + @",?\s+(?:(?:in\s+the\s+year\s+)?(?:A\.?\s?D\.?\s+)?)(?<y>1[5-9]\d{2}|20\d{2})\b", RegexOptions.IgnoreCase)]
    public static partial Regex DayMonthYear();

    [GeneratedRegex(@"\b" + Month + @"\s+(?<d>[0-3]?\d)(?:st|nd|rd|th)?,?\s+(?<y>1[5-9]\d{2}|20\d{2})\b", RegexOptions.IgnoreCase)]
    public static partial Regex MonthDayYear();

    [GeneratedRegex(@"\b(?<a>[0-3]?\d)[/.\-](?<b>[0-3]?\d)[/.\-](?<y>1[5-9]\d{2}|20\d{2})\b")]
    public static partial Regex Numeric();

    public sealed record DateMatch(int Index, int Length, string Raw, string Normalized, bool Ambiguous);

    public static IReadOnlyList<DateMatch> FindAll(string text, string dateOrder = "DMY")
    {
        var matches = new List<DateMatch>();
        var taken = new List<(int Start, int End)>();

        void Add(Match m, string? normalized, bool ambiguous)
        {
            if (normalized is null) return;
            if (taken.Any(t => m.Index < t.End && m.Index + m.Length > t.Start)) return;
            taken.Add((m.Index, m.Index + m.Length));
            matches.Add(new DateMatch(m.Index, m.Length, m.Value, normalized, ambiguous));
        }

        foreach (Match m in DayMonthYear().Matches(text)) Add(m, Build(m.Groups["y"].Value, MonthNumber(m.Groups["month"].Value), m.Groups["d"].Value), false);
        foreach (Match m in MonthDayYear().Matches(text)) Add(m, Build(m.Groups["y"].Value, MonthNumber(m.Groups["month"].Value), m.Groups["d"].Value), false);
        foreach (Match m in Iso().Matches(text)) Add(m, Build(m.Groups["y"].Value, int.Parse(m.Groups["m"].Value), m.Groups["d"].Value), false);
        foreach (Match m in Numeric().Matches(text))
        {
            var a = int.Parse(m.Groups["a"].Value);
            var b = int.Parse(m.Groups["b"].Value);
            var dayFirst = !string.Equals(dateOrder, "MDY", StringComparison.OrdinalIgnoreCase);
            if (a > 12 && b <= 12) dayFirst = true;
            else if (b > 12 && a <= 12) dayFirst = false;
            var ambiguous = a <= 12 && b <= 12 && a != b;
            var (day, month) = dayFirst ? (a, b) : (b, a);
            Add(m, Build(m.Groups["y"].Value, month, day.ToString(CultureInfo.InvariantCulture)), ambiguous);
        }
        return matches.OrderBy(m => m.Index).ToList();
    }

    /// <summary>Normalises a free-form date string (as returned by an LLM) or returns null.</summary>
    public static string? TryNormalize(string? value, string dateOrder = "DMY")
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var found = FindAll(value, dateOrder);
        if (found.Count > 0) return found[0].Normalized;
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dt) && dt.Year > 1500
            ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
    }

    private static string? Build(string year, int month, string day)
    {
        if (month is < 1 or > 12) return null;
        var y = int.Parse(year, CultureInfo.InvariantCulture);
        var d = int.Parse(day, CultureInfo.InvariantCulture);
        if (d < 1 || d > DateTime.DaysInMonth(y, month)) return null;
        return new DateOnly(y, month, d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static int MonthNumber(string month) => month.ToLowerInvariant().TrimEnd('.')[..3] switch
    {
        "jan" => 1, "feb" => 2, "mar" => 3, "apr" => 4, "may" => 5, "jun" => 6,
        "jul" => 7, "aug" => 8, "sep" => 9, "oct" => 10, "nov" => 11, "dec" => 12,
        _ => 0
    };
}
