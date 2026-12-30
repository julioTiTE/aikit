using System.Diagnostics;
using AiKit.Core;
using System.Text.Json;
using AiKit.Core.Pii;
using AiKit.Extract;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiKit.AspNetCore;

/// <summary>
/// Um fato que a IA extrai do texto livre e o campo da tela com que ele é comparado.
/// Options: opção que a IA pode responder → valores do campo que combinam com ela.
/// </summary>
public sealed class FactDefinition
{
    public string Name { get; set; } = "";
    /// <summary>O que a IA deve procurar no texto (ex.: "onde aconteceu (o lugar físico)").</summary>
    public string Description { get; set; } = "";
    /// <summary>Id do campo na tela (ex.: TipoLocalOcorrencia).</summary>
    public string Field { get; set; } = "";
    public Dictionary<string, string[]> Options { get; set; } = [];
    /// <summary>Compara pelo começo do valor do campo (ex.: CID "W10…" com a opção "W0", "W1").</summary>
    public bool Prefix { get; set; }
    /// <summary>Não compara se o campo começa com isto (ex.: CID de lesão S/T não diz o tipo de acidente).</summary>
    public string[] SkipFieldPrefixes { get; set; } = [];
    /// <summary>Opcional: como dizer o fato ao operador (ex.: "sim" → "a pessoa bebeu"). Sem isto, usa a opção.</summary>
    public Dictionary<string, string> Says { get; set; } = [];
}

/// <summary>Arquivo de fatos de um sistema (ex.: Sistema de Notificações ia/revisor-fatos.json): o mesmo para o sistema e para a avaliação.</summary>
public sealed class FactSheet
{
    public string Instructions { get; set; } = "";
    public List<FactDefinition> Facts { get; set; } = [];

    /// <summary>A mesma folha no formato do AiKit.Extract (cada fato vira um campo de opção e uma comparação).</summary>
    public ExtractSchema ToSchema() => ExtractSchema.FromFacts(Instructions, Facts.Select(f =>
        new FactSpec(f.Name, f.Description, f.Field, f.Options, f.Prefix, f.SkipFieldPrefixes, f.Says)));
}

public sealed record FactCheckOutcome(IReadOnlyList<ReviewFinding> Findings, IReadOnlyDictionary<string, string> Extracted)
{
    /// <summary>Respostas da IA descartadas pela validação e por quê (para a avaliação).</summary>
    public IReadOnlyList<string> Discarded { get; init; } = [];
}

/// <summary>
/// Revisão "a IA extrai, o código decide", para formulários. Agora é uma camada fina sobre o AiKit.Extract:
/// o <see cref="Extractor"/> lê o texto e preenche os fatos (JSON validado); o <see cref="Decider"/> compara com
/// os campos (código C#: previsível, testável e sem inventar). Aceita o formato antigo (<see cref="FactSheet"/>)
/// e a folha nova (<see cref="ExtractSchema"/>, com sim/não, número, data e trecho). Para fatos só de opção,
/// o texto enviado ao modelo é idêntico ao de antes, então o eval continua comparável.
/// </summary>
public sealed class FactChecker(IChatClient chat, IPiiRedactor redactor, AssistantGate gate, ILogger<FactChecker> log)
{
    public const string NotInformed = Extractor.NotInformed;

    private readonly Extractor _extractor = new(chat, redactor, NullLogger<Extractor>.Instance, gate);

    private static readonly JsonSerializerOptions FileOptions = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static FactSheet Load(string path) =>
        JsonSerializer.Deserialize<FactSheet>(File.ReadAllText(path), FileOptions)
        ?? throw new InvalidDataException($"Arquivo de fatos vazio: {path}");

    public Task<FactCheckOutcome> CheckAsync(FactSheet sheet, IReadOnlyList<ReviewField> fields, string? freeText, CancellationToken ct = default) =>
        CheckAsync(sheet.ToSchema(), fields, freeText, ct);

    public async Task<FactCheckOutcome> CheckAsync(ExtractSchema schema, IReadOnlyList<ReviewField> fields, string? freeText, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(freeText)) return new([], new Dictionary<string, string>());

        var extracted = await _extractor.ExtractAsync(schema, freeText, ct: ct);
        var findings = Decide(schema, extracted, fields);
        log.LogInformation("Revisor IA (fatos): {Count} ponto(s) em {Ms} ms", findings.Count, extracted.Ms);
        return new(findings, extracted.Simple) { Discarded = extracted.Discarded };
    }

    /// <summary>Só a parte do código: compara uma extração (já feita) com os campos. Instantâneo, sem IA.</summary>
    public static List<ReviewFinding> Decide(ExtractSchema schema, ExtractResult extracted, IReadOnlyList<ReviewField> fields)
    {
        List<ReviewFinding> findings = [.. Decider.Decide(schema, extracted.Values, ToForm(fields)).Select(ToReview)];
        foreach (var f in findings)
            AiKitTelemetry.ReviewFindings.Add(1, new TagList { { "severity", f.Severity }, { "origin", f.Origin } });
        return findings;
    }

    public static string BuildInstructions(FactSheet sheet) => Extractor.BuildInstructions(sheet.ToSchema());

    /// <summary>Lê o JSON do modelo. Só aceita opções que existem; o resto vira "não informado".</summary>
    public static Dictionary<string, string> ParseFacts(string? json, FactSheet sheet) =>
        Extractor.Parse(json, sheet.ToSchema(), null).Values.ToDictionary(kv => kv.Key, kv => kv.Value.Value);

    /// <summary>A parte que decide: compara cada fato extraído com o valor do campo. Código puro, sem IA.</summary>
    public static List<ReviewFinding> Compare(FactSheet sheet, IReadOnlyDictionary<string, string> extracted, IReadOnlyList<ReviewField> fields) =>
        [.. Decider.Decide(sheet.ToSchema(), extracted, ToForm(fields)).Select(ToReview)];

    internal static List<FormValue> ToForm(IReadOnlyList<ReviewField> fields) => [.. fields.Select(f => new FormValue(f.Id, f.Label, f.Value))];

    internal static ReviewFinding ToReview(ExtractFinding f) => new(f.Field, f.Label, f.Problem, f.Suggestion, f.Severity, "ia");
}
