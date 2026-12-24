using System.Text.Json;

namespace AiKit.Studio;

/// <summary>Uma rodada de avaliação lida da pasta de resultados do AiKit.Eval.</summary>
/// <param name="Kind">"revisor" (nota = F1), "assistente" (taxa de acerto), "ferramentas" (acerto do function calling), "agentes" ou "ataques".</param>
/// <param name="Suite">Arquivo de casos (ex.: "ataques/agente"). Relatórios anteriores à 0.19 não trazem: vale o tipo.</param>
/// <param name="Experiment">Rodada com opção "só desta vez" (outro modelo, parte dos casos…): aparece no Studio, mas não vira métrica.</param>
public sealed record EvalRun(
    string Kind, DateTimeOffset Date, string? Model, string? Set, double Score,
    double? Precision, double? Recall, double? MeanMs, int? Total, string File,
    string Suite = "", bool Experiment = false);

/// <summary>Lê os relatórios .json do AiKit.Eval (revisor-*.json, avaliacao-*.json, ferramentas-*…) para o Studio e a métrica aikit.eval.score.</summary>
public static class StudioEvals
{
    /// <summary>Lê uma ou mais pastas separadas por ";" (caminho relativo parte da raiz do sistema).</summary>
    public static IReadOnlyList<EvalRun> ReadAll(string? folders, string root) =>
        (folders ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(f => Read(Path.Combine(root, f)))
            .OrderBy(r => r.Date)
            .ToList();

    public static IReadOnlyList<EvalRun> Read(string? folder, int max = 200)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return [];

        var runs = new List<EvalRun>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json").OrderByDescending(f => f).Take(max))
        {
            var name = Path.GetFileName(file);
            var kind = name.StartsWith("revisor-", StringComparison.OrdinalIgnoreCase) ? "revisor"
                     : name.StartsWith("avaliacao-", StringComparison.OrdinalIgnoreCase) ? "assistente"
                     : name.StartsWith("ferramentas-", StringComparison.OrdinalIgnoreCase) ? "ferramentas"
                     : name.StartsWith("agentes-", StringComparison.OrdinalIgnoreCase) ? "agentes"
                     : name.StartsWith("ataques-", StringComparison.OrdinalIgnoreCase) ? "ataques"
                     : null;
            if (kind is null) continue;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var run = Parse(kind, doc.RootElement, name);
                if (run is not null) runs.Add(run);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // relatório quebrado ou em uso: pula
            }
        }
        return runs.OrderBy(r => r.Date).ToList();
    }

    public static EvalRun? Parse(string kind, JsonElement root, string file)
    {
        var suite = Get(root, "suite") is { ValueKind: JsonValueKind.String } s && s.GetString() is { Length: > 0 } nome ? nome : kind;
        // Relatório de ataques com a defesa desligada (inclusive os antigos): comparação, nunca a nota oficial
        var experimento = Get(root, "experimento") is { ValueKind: JsonValueKind.True } || Get(root, "defesa") is { ValueKind: JsonValueKind.False };
        return ParseScore(kind, root, file) is { } run ? run with { Suite = suite, Experiment = experimento } : null;
    }

    private static EvalRun? ParseScore(string kind, JsonElement root, string file)
    {
        var date = Get(root, "data") is { ValueKind: JsonValueKind.String } d && d.TryGetDateTimeOffset(out var dt) ? dt : (DateTimeOffset?)null;
        if (date is null) return null;

        var model = Get(root, "modelo")?.GetString();
        var set = Get(root, "conjunto")?.GetString();

        if (kind == "revisor")
        {
            var casos = Get(root, "casos");
            return new EvalRun(kind, date.Value, model, set,
                Num(root, "f1") ?? 0, Num(root, "precisao"), Num(root, "recall"), Num(root, "mediaMs"),
                casos is { ValueKind: JsonValueKind.Array } c ? c.GetArrayLength() : null, file);
        }

        if (kind is "ferramentas" or "agentes" or "ataques")
        {
            var casos = Get(root, "casos");
            return new EvalRun(kind, date.Value, model, set, Num(root, "acerto") ?? 0, null, null, Num(root, "mediaMs"),
                casos is { ValueKind: JsonValueKind.Array } c ? c.GetArrayLength() : null, file);
        }

        // assistente: a taxa pode não vir serializada; calcula pelos resultados
        var taxa = Num(root, "taxa");
        int? total = (int?)Num(root, "total");
        if (taxa is null && Get(root, "resultados") is { ValueKind: JsonValueKind.Array } res)
        {
            total = res.GetArrayLength();
            var ok = res.EnumerateArray().Count(r =>
                Get(r, "verificacoes") is { ValueKind: JsonValueKind.Array } v &&
                v.EnumerateArray().All(x => Get(x, "passou") is { ValueKind: JsonValueKind.True }));
            taxa = total == 0 ? 0 : (double)ok / total.Value;
        }
        return new EvalRun(kind, date.Value, model, set, taxa ?? 0, null, null, null, total, file);
    }

    private static JsonElement? Get(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in e.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    private static double? Num(JsonElement e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;
}
