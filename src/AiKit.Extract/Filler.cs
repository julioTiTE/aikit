using System.Globalization;

namespace AiKit.Extract;

/// <summary>
/// Uma sugestão de preenchimento: "a IA leu no relato que a idade é 34; o campo Idade está vazio".
/// Value é o que vai no campo (texto da opção, número, data AAAA-MM-DD); Display é como mostrar ao operador.
/// Nunca é aplicada sozinha: o operador confirma (o widget mostra "Aplicar").
/// </summary>
public sealed record FieldSuggestion(string Field, string Label, string? Current, string Value, string Display, string Fact, string? Evidence, bool Conflict);

/// <summary>
/// "A IA propõe, o humano aprova", aplicado ao formulário: transforma os fatos extraídos em valores para os campos.
/// Usa as mesmas comparações da folha (checks), sem IA e sem chamada extra: a extração já feita para a revisão
/// serve também para pré-preencher. Opção e sim/não viram o primeiro valor aceito em "expect"; número e data, o próprio valor.
/// </summary>
public static class Filler
{
    /// <param name="onlyEmpty">true = só campos vazios (pré-preenchimento); false = também os que contradizem o texto.</param>
    public static List<FieldSuggestion> Suggest(ExtractSchema schema, IReadOnlyDictionary<string, ExtractedValue> values, IReadOnlyList<FormValue> form, bool onlyEmpty = true)
    {
        var conflicts = Decider.Decide(schema, values, form).Select(f => f.Field).ToHashSet(StringComparer.Ordinal);
        var suggestions = new List<FieldSuggestion>();
        foreach (var check in schema.Checks)
        {
            var fact = schema.Field(check.Fact);
            if (fact is null || !values.TryGetValue(fact.Name, out var extracted)) continue;
            var field = form.FirstOrDefault(f => f.Id == check.Field);
            if (field is null || suggestions.Any(s => s.Field == field.Id)) continue;

            var empty = string.IsNullOrWhiteSpace(field.Value);
            var conflict = !empty && conflicts.Contains(field.Id);
            if (!empty && (onlyEmpty || !conflict)) continue;

            (string? Value, string? Display) pick = fact.Kind switch
            {
                ExtractKind.Option or ExtractKind.YesNo => Choice(check, extracted),
                ExtractKind.Number => (extracted.Value, NumberDisplay(extracted.Value)),
                ExtractKind.Date => (extracted.Value, DateDisplay(extracted.Value)),
                _ => (null, null),
            };
            if (pick.Value is null || pick.Display is null) continue;
            suggestions.Add(new FieldSuggestion(field.Id, field.Label, empty ? null : field.Value, pick.Value, pick.Display, fact.Name, extracted.Evidence, conflict));
        }
        return suggestions;
    }

    private static string NumberDisplay(string v) =>
        double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? Extractor.Show(n) : v;

    private static string DateDisplay(string v) =>
        ExtractText.TryDate(v, out var d) ? d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) : v;

    private static (string? Value, string? Display) Choice(ExtractCheck check, ExtractedValue extracted)
    {
        var accepted = check.Expect.FirstOrDefault(kv => ExtractText.Key(kv.Key) == ExtractText.Key(extracted.Value)).Value;
        // com "prefix" (códigos), o valor aceito é só o começo do código: não dá para preencher sozinho
        if (accepted is not { Length: > 0 } || check.Prefix) return (null, null);
        return (accepted[0], accepted[0]);
    }
}
