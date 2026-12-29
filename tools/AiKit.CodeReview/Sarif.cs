using System.Text.Json;

namespace AiKit.CodeReview;

public sealed record SarifResult(string File, int Line, string Rule, string Message);

/// <summary>Lê os achados do CodeQL (SARIF 2.1). Aqui não há IA: a regra, o arquivo e a linha vêm prontos.</summary>
public static class SarifReader
{
    public static List<SarifResult> Parse(string json)
    {
        var list = new List<SarifResult>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("runs", out var runs)) return list;
        foreach (var run in runs.EnumerateArray())
        {
            if (!run.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) continue;
            foreach (var r in results.EnumerateArray())
            {
                // Dispensado no GitHub (falso positivo, aceito): não volta aqui
                if (r.TryGetProperty("suppressions", out var s) && s.ValueKind == JsonValueKind.Array && s.GetArrayLength() > 0) continue;
                if (!r.TryGetProperty("locations", out var locations) || locations.GetArrayLength() == 0) continue;
                if (!locations[0].TryGetProperty("physicalLocation", out var p)
                    || !p.TryGetProperty("artifactLocation", out var a) || !a.TryGetProperty("uri", out var uri)
                    || !p.TryGetProperty("region", out var region) || !region.TryGetProperty("startLine", out var line)) continue;
                list.Add(new(Uri.UnescapeDataString(uri.GetString() ?? ""), line.GetInt32(),
                    r.TryGetProperty("ruleId", out var rule) ? rule.GetString() ?? "?" : "?",
                    r.TryGetProperty("message", out var m) && m.TryGetProperty("text", out var t) ? t.GetString() ?? "" : ""));
            }
        }
        return list;
    }

    /// <summary>Só os achados em linhas novas do PR: o resto já existia e aparece em Security > Code scanning.</summary>
    public static List<SarifResult> InDiff(IEnumerable<SarifResult> results, IReadOnlyList<Hunk> hunks)
    {
        var added = hunks.SelectMany(h => h.Added.Select(l => (h.File, l.Number))).ToHashSet();
        return results.Where(r => added.Contains((r.File, r.Line))).DistinctBy(r => (r.File, r.Line, r.Rule)).ToList();
    }
}
