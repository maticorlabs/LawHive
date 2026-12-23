using System.Text.RegularExpressions;
using LawHive.Contracts;

namespace LawHive.Index.Api.Search;

public sealed record SearchTuning(int CandidatePool = 60, int RrfK = 60, double K1 = 1.2, double B = 0.75);

/// <summary>
/// Hybrid retrieval: BM25 (exact names, case numbers, amounts) fused with dense vectors (meaning, paraphrase)
/// by reciprocal-rank fusion, then boosted for verbatim identifier and quoted-phrase matches.
/// Legal questions hinge on exact tokens, so lexical evidence is never drowned out by semantics.
/// </summary>
public static partial class HybridSearcher
{
    [GeneratedRegex("\"([^\"]{3,})\"")]
    private static partial Regex QuotedPhrase();

    public static (IReadOnlyList<SearchHit> Hits, string Mode) Search(
        CaseSnapshot snapshot,
        string query,
        float[]? queryVector,
        int topK,
        IReadOnlySet<Guid>? documentFilter,
        SearchTuning tuning)
    {
        if (snapshot.Chunks.Count == 0 || string.IsNullOrWhiteSpace(query)) return ([], "empty");
        bool Allowed(int i) => documentFilter is null || documentFilter.Count == 0 || documentFilter.Contains(snapshot.Chunks[i].DocumentId);

        var lexical = Bm25(snapshot, query, tuning, Allowed);
        var vector = queryVector is not null && snapshot.HasVectors ? Dense(snapshot, queryVector, tuning, Allowed) : new Dictionary<int, double>();
        var mode = vector.Count > 0 ? (lexical.Count > 0 ? "hybrid" : "vector") : "lexical";

        var fused = new Dictionary<int, double>();
        AddRanks(fused, lexical, tuning);
        AddRanks(fused, vector, tuning);

        // Verbatim boosts: identifiers (with digits/§) and quoted phrases must surface the chunk that contains them.
        var identifiers = Tokenizer.Identifiers(query).ToList();
        var phrases = QuotedPhrase().Matches(query).Select(m => m.Groups[1].Value).ToList();
        if (identifiers.Count > 0 || phrases.Count > 0)
        {
            var bonus = 1.0 / (tuning.RrfK + 1);
            foreach (var index in fused.Keys.ToList())
            {
                var text = snapshot.Chunks[index].Text;
                var matches = identifiers.Count(id => text.Contains(id, StringComparison.OrdinalIgnoreCase))
                            + 2 * phrases.Count(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
                if (matches > 0) fused[index] += bonus * matches;
            }
        }

        var top = fused.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(Math.Max(1, topK)).ToList();
        var max = top.Count > 0 ? top[0].Value : 1;
        var hits = top.Select(kv =>
        {
            var c = snapshot.Chunks[kv.Key];
            return new SearchHit(c.Id, c.DocumentId, c.DocumentName, c.PageNumber, c.Text,
                Math.Round(kv.Value / max, 4),
                Math.Round(lexical.GetValueOrDefault(kv.Key), 4),
                Math.Round(vector.GetValueOrDefault(kv.Key), 4),
                c.Confidence);
        }).ToList();
        return (hits, mode);
    }

    internal static Dictionary<int, double> Bm25(CaseSnapshot snapshot, string query, SearchTuning tuning, Func<int, bool> allowed)
    {
        var scores = new Dictionary<int, double>();
        var n = snapshot.Chunks.Count;
        var avg = Math.Max(1, snapshot.AverageLength);
        foreach (var term in Tokenizer.Tokenize(query).Distinct())
        {
            if (!snapshot.Postings.TryGetValue(term, out var postings)) continue;
            var df = postings.Count;
            var idf = Math.Log(1 + (n - df + 0.5) / (df + 0.5));
            foreach (var (index, tf) in postings)
            {
                if (!allowed(index)) continue;
                var len = snapshot.Chunks[index].Length;
                var score = idf * (tf * (tuning.K1 + 1)) / (tf + tuning.K1 * (1 - tuning.B + tuning.B * len / avg));
                scores[index] = scores.GetValueOrDefault(index) + score;
            }
        }
        return Top(scores, tuning.CandidatePool);
    }

    internal static Dictionary<int, double> Dense(CaseSnapshot snapshot, float[] queryVector, SearchTuning tuning, Func<int, bool> allowed)
    {
        var scores = new Dictionary<int, double>();
        for (var i = 0; i < snapshot.Chunks.Count; i++)
        {
            var v = snapshot.Chunks[i].Vector;
            if (v is null || !allowed(i)) continue;
            scores[i] = VectorMath.Dot(v, queryVector);
        }
        return Top(scores, tuning.CandidatePool);
    }

    private static Dictionary<int, double> Top(Dictionary<int, double> scores, int count) =>
        scores.OrderByDescending(kv => kv.Value).Take(count).ToDictionary(kv => kv.Key, kv => kv.Value);

    private static void AddRanks(Dictionary<int, double> fused, Dictionary<int, double> scores, SearchTuning tuning)
    {
        var rank = 0;
        foreach (var (index, _) in scores.OrderByDescending(kv => kv.Value))
        {
            rank++;
            fused[index] = fused.GetValueOrDefault(index) + 1.0 / (tuning.RrfK + rank);
        }
    }
}
