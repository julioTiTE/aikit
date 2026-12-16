using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AiKit.Rag;

namespace AiKit.Graph;

/// <summary>
/// Um item do sistema: tabela, coluna, visão, procedimento, classe, propriedade, método, tela, regra ou mensagem de erro.
/// Id estável e legível: "&lt;tipo&gt;:&lt;nome&gt;" (ex.: "coluna:ficha.data_nascimento", "metodo:FichaRepository.Salvar").
/// Source diz de onde veio (sql, csharp, razor, json): ajuda a entender e a conferir o grafo.
/// </summary>
public sealed record GraphNode(string Id, string Kind, string Name, string Source, string? Detail = null);

/// <summary>
/// Dependência: <c>From</c> DEPENDE de <c>To</c> (se To mudar, From pode quebrar). Kind diz como: le, grava, usa,
/// chama, mapeia, valida, exibe, gerado_por, referencia, pertence_a.
/// </summary>
public sealed record GraphEdge(string From, string To, string Kind, string Source);

/// <summary>O grafo inteiro de um sistema (o que os extratores montam e o store guarda).</summary>
public sealed record GraphSnapshot(IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges, DateTimeOffset BuiltAt)
{
    public static GraphSnapshot Empty { get; } = new([], [], DateTimeOffset.MinValue);
}

public sealed record GraphStats(int Nodes, int Edges, IReadOnlyDictionary<string, int> Kinds, DateTimeOffset BuiltAt);

/// <summary>Tipos de nó e de relação usados pelos extratores do kit (o sistema pode usar outros no JSON manual).</summary>
public static class GraphKinds
{
    public const string Table = "tabela", Column = "coluna", View = "visao", Procedure = "procedimento", Trigger = "gatilho";
    public const string Class = "classe", Property = "propriedade", Method = "metodo", Screen = "tela", Rule = "regra", Error = "erro";

    public const string Reads = "le", Writes = "grava", Uses = "usa", Calls = "chama", Maps = "mapeia", Validates = "valida";
    public const string Shows = "exibe", RaisedBy = "gerado_por", References = "referencia", BelongsTo = "pertence_a";

    /// <summary>Nome do tipo para gente ler (plural), na ordem em que aparecem nas respostas.</summary>
    public static readonly IReadOnlyList<(string Kind, string Label)> Labels =
    [
        (Screen, "Telas"), (Rule, "Regras"), (Error, "Mensagens de erro"), (Method, "Métodos"), (Property, "Propriedades"),
        (Class, "Classes"), (View, "Visões (views)"), (Procedure, "Procedimentos"), (Trigger, "Gatilhos"),
        (Column, "Colunas"), (Table, "Tabelas"),
    ];

    public static string Label(string kind) => Labels.FirstOrDefault(l => l.Kind == kind).Label ?? kind;

    /// <summary>Palavras que, na pergunta, dizem o tipo procurado ("a COLUNA data de nascimento").</summary>
    internal static readonly IReadOnlyDictionary<string, string> Hints = new Dictionary<string, string>
    {
        ["tabela"] = Table, ["coluna"] = Column, ["campo"] = Column, ["visao"] = View, ["view"] = View,
        ["procedimento"] = Procedure, ["procedure"] = Procedure, ["proc"] = Procedure, ["funcao"] = Procedure, ["gatilho"] = Trigger, ["trigger"] = Trigger,
        ["classe"] = Class, ["entidade"] = Class, ["propriedade"] = Property, ["metodo"] = Method, ["tela"] = Screen,
        ["pagina"] = Screen, ["rota"] = Screen, ["regra"] = Rule, ["validacao"] = Rule, ["erro"] = Error, ["mensagem"] = Error,
    };

    // Ordem de preferência quando o nome serve a mais de um item (ex.: coluna e propriedade "data_nascimento")
    internal static readonly string[] Priority = [Column, Table, Screen, Rule, View, Procedure, Trigger, Property, Class, Method, Error];
}

/// <summary>
/// Termos de busca: sem acento, minúsculos, "DataNascimento" e "data_nascimento" viram "data nascimento",
/// plural simples cai ("fichas" = "ficha"). O mesmo cálculo vale para o nó e para a pergunta.
/// </summary>
public static partial class GraphTerms
{
    private static readonly HashSet<string> Stop =
    [
        "a", "o", "as", "os", "de", "da", "do", "das", "dos", "e", "em", "na", "no", "nas", "nos", "um", "uma", "se", "eu",
        "que", "qual", "quais", "mudar", "mudo", "alterar", "altero", "trocar", "remover", "apagar", "quebra", "quebrar",
        "impacto", "afeta", "depende", "dependem", "usa", "usam", "onde", "item", "the", "dbo", "public",
    ];

    public static IReadOnlyList<string> Of(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var spaced = CamelBoundary().Replace(text, " ");
        return TextTerms.Fold(spaced).Split(Separators(), StringSplitOptions.RemoveEmptyEntries)
            .Select(Singular).Where(t => !Stop.Contains(t)).Distinct().ToList();
    }

    private static string Singular(string t) => t.Length > 3 && t.EndsWith('s') && !t.EndsWith("ss", StringComparison.Ordinal) ? t[..^1] : t;

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex CamelBoundary();

    private static char[] Separators() => [' ', '_', '.', '-', '/', ':', '\\', '"', '\'', '[', ']', '(', ')', ',', ';', '?', '!', '#', '@', '<', '>', '=', '{', '}', '*', '`', '\t', '\r', '\n'];
}

/// <summary>
/// O grafo de conhecimento de um sistema. Implementações: memória (padrão), arquivo JSON (escritório) e Neo4j
/// (pacote AiKit.Graph.Neo4j). As consultas (impacto, relações) ficam em <see cref="GraphQueries"/> e são as MESMAS
/// para todos os stores: o store só responde "quem depende destes ids" e "do que estes ids dependem".
/// </summary>
public interface IKnowledgeGraph
{
    /// <summary>Troca o grafo inteiro (o grafo é sempre remontado dos fontes: sem "meio grafo").</summary>
    Task ReplaceAsync(GraphSnapshot snapshot, CancellationToken ct = default);

    Task<IReadOnlyList<GraphNode>> GetAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>Nós que têm TODOS os termos (veja <see cref="GraphTerms"/>), no máximo <paramref name="max"/>.</summary>
    Task<IReadOnlyList<GraphNode>> SearchAsync(IReadOnlyList<string> terms, int max, CancellationToken ct = default);

    /// <summary>Relações que chegam nestes ids (quem depende deles).</summary>
    Task<IReadOnlyList<GraphEdge>> DependentsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>Relações que saem destes ids (do que eles dependem).</summary>
    Task<IReadOnlyList<GraphEdge>> DependenciesAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);

    Task<GraphStats> StatsAsync(CancellationToken ct = default);
}

/// <summary>Grafo em memória: índices por id, por termo e por relação (entrada e saída). Fallback sem Docker.</summary>
public class InMemoryKnowledgeGraph : IKnowledgeGraph
{
    private sealed record Index(
        GraphSnapshot Snapshot,
        Dictionary<string, GraphNode> Nodes,
        Dictionary<string, List<GraphEdge>> In,
        Dictionary<string, List<GraphEdge>> Out,
        Dictionary<string, HashSet<string>> Terms);

    private volatile Index _index = Build(GraphSnapshot.Empty);

    protected GraphSnapshot Current => _index.Snapshot;

    public virtual Task ReplaceAsync(GraphSnapshot snapshot, CancellationToken ct = default)
    {
        _index = Build(snapshot);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<GraphNode>> GetAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        var i = _index;
        return Task.FromResult<IReadOnlyList<GraphNode>>(ids.Distinct().Select(id => i.Nodes.GetValueOrDefault(id)).OfType<GraphNode>().ToList());
    }

    public Task<IReadOnlyList<GraphNode>> SearchAsync(IReadOnlyList<string> terms, int max, CancellationToken ct = default)
    {
        var i = _index;
        if (terms.Count == 0) return Task.FromResult<IReadOnlyList<GraphNode>>([]);
        // Começa pelo termo mais raro (menos candidatos) e confere os outros
        var sets = terms.Select(t => i.Terms.GetValueOrDefault(t)).ToList();
        if (sets.Any(s => s is null)) return Task.FromResult<IReadOnlyList<GraphNode>>([]);
        var ordered = sets.OrderBy(s => s!.Count).ToList();
        var found = ordered[0]!.Where(id => ordered.Skip(1).All(s => s!.Contains(id)))
            .OrderBy(id => id, StringComparer.Ordinal).Take(max).Select(id => i.Nodes[id]).ToList();
        return Task.FromResult<IReadOnlyList<GraphNode>>(found);
    }

    public Task<IReadOnlyList<GraphEdge>> DependentsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default) =>
        Task.FromResult(Edges(_index.In, ids));

    public Task<IReadOnlyList<GraphEdge>> DependenciesAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default) =>
        Task.FromResult(Edges(_index.Out, ids));

    public Task<GraphStats> StatsAsync(CancellationToken ct = default)
    {
        var s = _index.Snapshot;
        return Task.FromResult(new GraphStats(s.Nodes.Count, s.Edges.Count,
            s.Nodes.GroupBy(n => n.Kind).ToDictionary(g => g.Key, g => g.Count()), s.BuiltAt));
    }

    private static IReadOnlyList<GraphEdge> Edges(Dictionary<string, List<GraphEdge>> map, IReadOnlyCollection<string> ids) =>
        ids.Distinct().SelectMany(id => map.GetValueOrDefault(id) ?? []).ToList();

    private static Index Build(GraphSnapshot s)
    {
        var nodes = new Dictionary<string, GraphNode>(StringComparer.Ordinal);
        foreach (var n in s.Nodes) nodes[n.Id] = n;
        var @in = new Dictionary<string, List<GraphEdge>>(StringComparer.Ordinal);
        var @out = new Dictionary<string, List<GraphEdge>>(StringComparer.Ordinal);
        foreach (var e in s.Edges)
        {
            (@in.TryGetValue(e.To, out var li) ? li : @in[e.To] = []).Add(e);
            (@out.TryGetValue(e.From, out var lo) ? lo : @out[e.From] = []).Add(e);
        }
        var terms = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var n in nodes.Values)
            foreach (var t in NodeTerms(n))
                (terms.TryGetValue(t, out var set) ? set : terms[t] = new(StringComparer.Ordinal)).Add(n.Id);
        return new(s, nodes, @in, @out, terms);
    }

    /// <summary>Termos de um nó: do nome (o id repete o nome; o tipo NÃO entra: ele é usado como dica, não como termo).</summary>
    public static IReadOnlyList<string> NodeTerms(GraphNode n) => GraphTerms.Of(n.Name);
}

/// <summary>
/// Grafo em arquivo JSON (modo escritório e produção sem código-fonte no servidor): o grafo é montado fora
/// (no CI ou na máquina do desenvolvedor) e o sistema só carrega o arquivo. Gravação atômica (temporário + troca).
/// </summary>
public sealed class FileKnowledgeGraph : InMemoryKnowledgeGraph
{
    private readonly string _path;
    private readonly Lock _lock = new();

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public FileKnowledgeGraph(string path)
    {
        _path = Path.GetFullPath(path);
        if (Load(_path) is { } s) base.ReplaceAsync(s).GetAwaiter().GetResult();
    }

    public string FilePath => _path;

    public override async Task ReplaceAsync(GraphSnapshot snapshot, CancellationToken ct = default)
    {
        await base.ReplaceAsync(snapshot, ct);
        lock (_lock) Save(_path, snapshot);
    }

    /// <summary>Lê um grafo salvo (null se não existe). Arquivo inválido é erro: melhor avisar do que responder com grafo vazio.</summary>
    public static GraphSnapshot? Load(string path)
    {
        if (!File.Exists(path)) return null;
        var s = JsonSerializer.Deserialize<GraphSnapshot>(File.ReadAllText(path), Json)
                ?? throw new InvalidDataException($"Grafo vazio ou inválido: {Path.GetFileName(path)}");
        return s;
    }

    public static void Save(string path, GraphSnapshot snapshot)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var tmp = full + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, Json));
        File.Move(tmp, full, overwrite: true);
    }
}
