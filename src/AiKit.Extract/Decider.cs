using System.Globalization;

namespace AiKit.Extract;

/// <summary>Um campo do formulário como o código vê: id do elemento na tela, rótulo e valor já traduzido ("Via pública", não "3").</summary>
public sealed record FormValue(string Id, string Label, string? Value);

/// <summary>Um ponto para o operador conferir, com o fato e o trecho do texto que o originaram.</summary>
public sealed record ExtractFinding(string Field, string Label, string Problem, string? Suggestion, string Severity, string Fact, string? Evidence = null);

/// <summary>
/// "O código decide": compara os fatos extraídos com os campos do formulário. Sem IA: previsível, testável,
/// instantâneo. Fato não informado, campo vazio ou valor coerente não geram apontamento; no máximo um por campo.
/// Por ser instantâneo, pode rodar de novo a cada mudança nos campos sem chamar a IA outra vez.
/// </summary>
public static class Decider
{
    public static List<ExtractFinding> Decide(ExtractSchema schema, IReadOnlyDictionary<string, ExtractedValue> values, IReadOnlyList<FormValue> form)
    {
        var findings = new List<ExtractFinding>();
        foreach (var check in schema.Checks)
        {
            var fact = schema.Field(check.Fact);
            if (fact is null || !values.TryGetValue(fact.Name, out var extracted)) continue;
            var field = form.FirstOrDefault(f => f.Id == check.Field);
            if (field is null || string.IsNullOrWhiteSpace(field.Value)) continue;   // campo vazio: a validação da tela cuida
            if (findings.Any(x => x.Field == field.Id)) continue;

            var finding = fact.Kind switch
            {
                ExtractKind.Option or ExtractKind.YesNo => Choice(check, extracted, field),
                ExtractKind.Number => Number(check, extracted, field),
                ExtractKind.Date => Date(check, extracted, field),
                _ => null,
            };
            if (finding is not null) findings.Add(finding);
        }
        return findings;
    }

    /// <summary>Mesma coisa, a partir de fato → valor (ex.: o que o FactChecker devolve).</summary>
    public static List<ExtractFinding> Decide(ExtractSchema schema, IReadOnlyDictionary<string, string> values, IReadOnlyList<FormValue> form)
    {
        var typed = new Dictionary<string, ExtractedValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in values)
            if (schema.Field(name) is { } f)
                typed[f.Name] = new ExtractedValue(f.Name, f.Kind, value);
        return Decide(schema, typed, form);
    }

    private static ExtractFinding? Choice(ExtractCheck check, ExtractedValue extracted, FormValue field)
    {
        var accepted = check.Expect.FirstOrDefault(kv => ExtractText.Key(kv.Key) == ExtractText.Key(extracted.Value)).Value;
        if (accepted is null || accepted.Length == 0) return null;   // essa resposta não tem expectativa: nada a comparar

        var value = Fold(field.Value!);
        if (check.SkipFieldPrefixes.Any(p => value.StartsWith(Fold(p), StringComparison.Ordinal))) return null;
        var ok = accepted.Any(a => check.Prefix ? value.StartsWith(Fold(a), StringComparison.Ordinal) : value == Fold(a));
        if (ok) return null;

        var shown = Shown(field.Value!);
        var suggestion = check.Prefix
            ? $"Confira: o esperado é um código que comece com {string.Join(" ou ", accepted)}."
            : $"Confira: o esperado é {string.Join(" ou ", accepted.Take(3).Select(a => $"\"{a}\""))}.";
        var problem = check.Says.TryGetValue(extracted.Value, out var says)
            ? $"O texto diz que {says}, mas {field.Label.ToLowerInvariant()} está \"{shown}\"."
            : $"O texto indica \"{extracted.Value.Replace('_', ' ')}\", mas {field.Label.ToLowerInvariant()} está \"{shown}\".";
        return new ExtractFinding(field.Id, field.Label, problem, suggestion, check.Severity, check.Fact, extracted.Evidence);
    }

    private static ExtractFinding? Number(ExtractCheck check, ExtractedValue extracted, FormValue field)
    {
        if (!double.TryParse(extracted.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var said)) return null;
        if (!ExtractText.TryNumber(field.Value!, out var typed)) return null;
        if (Math.Abs(said - typed) <= check.Tolerance) return null;
        return new ExtractFinding(field.Id, field.Label,
            $"O texto indica {Extractor.Show(said)}, mas {field.Label.ToLowerInvariant()} está \"{Shown(field.Value!)}\".",
            $"Confira: pelo texto, o valor é {Extractor.Show(said)}.", check.Severity, check.Fact, extracted.Evidence);
    }

    private static ExtractFinding? Date(ExtractCheck check, ExtractedValue extracted, FormValue field)
    {
        if (!ExtractText.TryDate(extracted.Value, out var said)) return null;
        if (!ExtractText.TryDate(field.Value!, out var typed)) return null;
        if (Math.Abs(said.DayNumber - typed.DayNumber) <= check.Tolerance) return null;
        var br = said.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        return new ExtractFinding(field.Id, field.Label,
            $"O texto indica {br}, mas {field.Label.ToLowerInvariant()} está \"{Shown(field.Value!)}\".",
            $"Confira: pelo texto, a data é {br}.", check.Severity, check.Fact, extracted.Evidence);
    }

    private static string Fold(string s) => ExtractText.Fold(s).Trim();
    private static string Shown(string s) => s.Length > 80 ? s[..79] + "…" : s;
}
