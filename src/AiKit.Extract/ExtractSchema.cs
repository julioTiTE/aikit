using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiKit.Extract;

/// <summary>O tipo de resposta que a IA pode dar para um fato. Sempre fechado: nada de texto livre "criativo".</summary>
public enum ExtractKind
{
    /// <summary>Uma das <see cref="ExtractField.Options"/> (classificação).</summary>
    Option,
    /// <summary>"sim" ou "nao".</summary>
    YesNo,
    /// <summary>Um número (idade, quantidade, valor), opcionalmente entre Min e Max.</summary>
    Number,
    /// <summary>Uma data (guardada como AAAA-MM-DD).</summary>
    Date,
    /// <summary>Um trecho curto copiado do próprio texto. Só é aceito se aparecer no texto (não inventa).</summary>
    Text,
}

/// <summary>Um fato que a IA extrai do texto.</summary>
public sealed class ExtractField
{
    /// <summary>Chave no JSON da IA (ex.: "local", "idade").</summary>
    public string Name { get; set; } = "";
    /// <summary>O que a IA deve procurar no texto (ex.: "o LUGAR físico onde aconteceu").</summary>
    public string Description { get; set; } = "";
    public ExtractKind Kind { get; set; } = ExtractKind.Option;
    /// <summary>Opções aceitas (só para <see cref="ExtractKind.Option"/>).</summary>
    public List<string> Options { get; set; } = [];
    /// <summary>Faixa aceita (só para <see cref="ExtractKind.Number"/>). Fora dela, a resposta é descartada.</summary>
    public double? Min { get; set; }
    public double? Max { get; set; }
    /// <summary>Tamanho máximo do trecho (só para <see cref="ExtractKind.Text"/>).</summary>
    public int MaxLength { get; set; } = 120;
}

/// <summary>
/// "O código decide": como comparar um fato extraído com um campo do formulário. Não usa IA.
/// Opção e sim/não: <see cref="Expect"/> diz quais valores do campo combinam com cada resposta.
/// Número e data: diferença maior que <see cref="Tolerance"/> (unidades ou dias) vira apontamento.
/// </summary>
public sealed class ExtractCheck
{
    /// <summary>Nome do fato (<see cref="ExtractField.Name"/>).</summary>
    public string Fact { get; set; } = "";
    /// <summary>Id do campo na tela (ex.: TipoLocalOcorrencia), para o "Ir para o campo".</summary>
    public string Field { get; set; } = "";
    /// <summary>Resposta da IA → valores do campo que combinam com ela (opção e sim/não).</summary>
    public Dictionary<string, string[]> Expect { get; set; } = [];
    /// <summary>Compara pelo começo do valor do campo (ex.: código "W10…" com a opção "W1").</summary>
    public bool Prefix { get; set; }
    /// <summary>Não compara se o campo começa com isto.</summary>
    public string[] SkipFieldPrefixes { get; set; } = [];
    /// <summary>Opcional: como dizer o fato ao operador (ex.: "sim" → "a pessoa bebeu").</summary>
    public Dictionary<string, string> Says { get; set; } = [];
    /// <summary>Diferença aceita para número (unidades) e data (dias).</summary>
    public double Tolerance { get; set; }
    /// <summary>"atencao" (vale conferir) ou "erro" (quase certo que está errado).</summary>
    public string Severity { get; set; } = "atencao";
}

/// <summary>Um fato no formato antigo do FactChecker (opção → valores do campo), usado para converter.</summary>
public sealed record FactSpec(
    string Name,
    string Description,
    string Field,
    IReadOnlyDictionary<string, string[]> Options,
    bool Prefix = false,
    IReadOnlyList<string>? SkipFieldPrefixes = null,
    IReadOnlyDictionary<string, string>? Says = null);

/// <summary>
/// A "folha de extração" de um formulário ou documento: o que a IA extrai (<see cref="Fields"/>) e como o
/// código compara com a tela (<see cref="Checks"/>). Fica num arquivo JSON do sistema, o mesmo usado pela avaliação.
/// Também lê o formato antigo do FactChecker ({"instructions", "facts": [...]}).
/// </summary>
public sealed class ExtractSchema
{
    /// <summary>Contexto para a IA (ex.: "Você lê a descrição de uma ficha de acidente").</summary>
    public string Instructions { get; set; } = "";
    public List<ExtractField> Fields { get; set; } = [];
    public List<ExtractCheck> Checks { get; set; } = [];
    /// <summary>Pede à IA o trecho do texto que comprova cada resposta; sem trecho encontrado no texto, a resposta é descartada.</summary>
    public bool Evidence { get; set; }

    public ExtractField? Field(string name) =>
        Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    internal static readonly JsonSerializerOptions FileOptions = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static ExtractSchema Load(string path) => Parse(File.ReadAllText(path), path);

    /// <summary>Lê o JSON (formato novo com "fields"/"checks" ou antigo com "facts") e confere se faz sentido.</summary>
    public static ExtractSchema Parse(string json, string? source = null)
    {
        var where = source is null ? "" : $" ({source})";
        var schema = Read(json, where);
        var problems = schema.Problems();
        if (problems.Count > 0)
            throw new InvalidDataException($"Folha de extração inválida{where}: {string.Join("; ", problems)}");
        return schema;
    }

    /// <summary>Para editores: a folha (se o JSON for legível) e a lista do que está errado, sem lançar exceção.</summary>
    public static (ExtractSchema? Schema, List<string> Problems) Check(string json)
    {
        try
        {
            var schema = Read(json, "");
            return (schema, schema.Problems());
        }
        catch (InvalidDataException ex)
        {
            return (null, new List<string> { ex.InnerException?.Message ?? ex.Message });
        }
    }

    private static ExtractSchema Read(string json, string where)
    {
        ExtractSchema schema;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var legacy = doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.EnumerateObject().Any(p => string.Equals(p.Name, "facts", StringComparison.OrdinalIgnoreCase));
            if (legacy)
            {
                var old = JsonSerializer.Deserialize<LegacySheet>(json, FileOptions) ?? new LegacySheet();
                schema = FromFacts(old.Instructions, old.Facts.Select(f =>
                    new FactSpec(f.Name, f.Description, f.Field, f.Options, f.Prefix, f.SkipFieldPrefixes, f.Says)));
            }
            else
            {
                schema = JsonSerializer.Deserialize<ExtractSchema>(json, FileOptions) ?? new ExtractSchema();
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Folha de extração inválida{where}: {ex.Message}", ex);
        }
        return schema;
    }

    /// <summary>Converte fatos no formato do FactChecker: cada fato vira um campo de opção e uma comparação.</summary>
    public static ExtractSchema FromFacts(string? instructions, IEnumerable<FactSpec> facts)
    {
        var schema = new ExtractSchema { Instructions = instructions ?? "" };
        foreach (var f in facts)
        {
            schema.Fields.Add(new ExtractField { Name = f.Name, Description = f.Description, Kind = ExtractKind.Option, Options = [.. f.Options.Keys] });
            schema.Checks.Add(new ExtractCheck
            {
                Fact = f.Name,
                Field = f.Field,
                Expect = f.Options.ToDictionary(kv => kv.Key, kv => kv.Value),
                Prefix = f.Prefix,
                SkipFieldPrefixes = f.SkipFieldPrefixes?.ToArray() ?? Array.Empty<string>(),
                Says = f.Says?.ToDictionary(kv => kv.Key, kv => kv.Value) ?? new Dictionary<string, string>(),
            });
        }
        return schema;
    }

    /// <summary>O que está errado na folha (vazio = ok). Erros de digitação aqui virariam apontamentos sem sentido.</summary>
    public List<string> Problems()
    {
        var p = new List<string>();
        if (Fields.Count == 0) p.Add("nenhum fato em \"fields\"");
        foreach (var dup in Fields.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            p.Add($"fato repetido: {dup.Key}");
        foreach (var f in Fields)
        {
            if (string.IsNullOrWhiteSpace(f.Name)) p.Add("fato sem nome");
            if (f.Kind == ExtractKind.Option && f.Options.Count == 0) p.Add($"{f.Name}: tipo opção sem \"options\"");
            if (f.Min > f.Max) p.Add($"{f.Name}: min maior que max");
        }
        foreach (var c in Checks)
        {
            var f = Field(c.Fact);
            if (f is null) { p.Add($"comparação com fato inexistente: {c.Fact}"); continue; }
            if (string.IsNullOrWhiteSpace(c.Field)) p.Add($"{c.Fact}: comparação sem \"field\"");
            if (f.Kind == ExtractKind.Text) p.Add($"{c.Fact}: fato de texto não é comparado com campo");
            List<string> answers = f.Kind == ExtractKind.YesNo ? new List<string> { "sim", "nao" } : f.Options;
            if (f.Kind is ExtractKind.Option or ExtractKind.YesNo)
                foreach (var key in c.Expect.Keys.Where(k => !answers.Contains(k, StringComparer.OrdinalIgnoreCase)))
                    p.Add($"{c.Fact}: \"{key}\" em \"expect\" não é uma das respostas possíveis");
            if (c.Severity is not ("atencao" or "erro")) p.Add($"{c.Fact}: severity deve ser \"atencao\" ou \"erro\"");
        }
        return p;
    }

    private sealed class LegacySheet
    {
        public string Instructions { get; set; } = "";
        public List<LegacyFact> Facts { get; set; } = [];
    }

    private sealed class LegacyFact
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string Field { get; set; } = "";
        public Dictionary<string, string[]> Options { get; set; } = [];
        public bool Prefix { get; set; }
        public string[] SkipFieldPrefixes { get; set; } = [];
        public Dictionary<string, string> Says { get; set; } = [];
    }
}
