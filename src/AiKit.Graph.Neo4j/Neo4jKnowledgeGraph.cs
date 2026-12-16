using AiKit.Graph;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Neo4j.Driver;

namespace AiKit.Graph.Neo4j;

/// <summary>Conexão com o Neo4j (seção "AiKit:Graph:Neo4j"). A senha só por variável de ambiente ou user-secrets.</summary>
public sealed class Neo4jGraphOptions
{
    public const string Section = "AiKit:Graph:Neo4j";

    /// <summary>Ex.: bolt://localhost:7687 (laboratório) ou neo4j+s://… (servidor, com TLS).</summary>
    public string Uri { get; set; } = "";
    public string User { get; set; } = "neo4j";
    public string Password { get; set; } = "";
    /// <summary>Banco do Neo4j (null = o padrão do servidor; a edição Community só tem um).</summary>
    public string? Database { get; set; }
    /// <summary>Nome do grafo: vários sistemas podem dividir o mesmo Neo4j, cada um com o seu.</summary>
    public string Name { get; set; } = "aikit";
}

/// <summary>
/// Grafo no Neo4j, o banco de grafos mais usado (consulta em Cypher: <c>(a)-[:DEPENDE]-&gt;(b)</c>).
/// Itens são nós :AiKitNo e dependências são relações :DEPENDE {tipo}. As consultas do AiKit (impacto, relações)
/// são as MESMAS do grafo em memória (<see cref="GraphQueries"/>): o Neo4j só responde "quem depende destes ids",
/// um nível por vez, com parâmetros (nunca texto concatenado no Cypher).
/// Para explorar no navegador do Neo4j (http://localhost:7474):
/// <code>MATCH p = (d:AiKitNo)-[:DEPENDE*1..4]-&gt;(:AiKitNo {id: 'coluna:ficha.data_nascimento'}) RETURN p</code>
/// </summary>
public sealed class Neo4jKnowledgeGraph : IKnowledgeGraph, IAsyncDisposable
{
    private const int Batch = 1000;
    private readonly IDriver _driver;
    private readonly Neo4jGraphOptions _o;
    private readonly ILogger? _log;
    private readonly SemaphoreSlim _schema = new(1, 1);
    private bool _schemaReady;

    public Neo4jKnowledgeGraph(IOptions<Neo4jGraphOptions> options, ILogger<Neo4jKnowledgeGraph>? log = null)
    {
        _o = options.Value;
        _log = log;
        if (string.IsNullOrWhiteSpace(_o.Uri)) throw new InvalidOperationException("Informe AiKit:Graph:Neo4j:Uri (ex.: bolt://localhost:7687).");
        _driver = GraphDatabase.Driver(_o.Uri, AuthTokens.Basic(_o.User, _o.Password));
    }

    public async Task ReplaceAsync(GraphSnapshot snapshot, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        await using var session = Session();
        // Tudo numa transação: quem consulta no meio vê o grafo antigo inteiro ou o novo inteiro
        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync("MATCH (n:AiKitNo {grafo: $g}) DETACH DELETE n", new { g = _o.Name });
            foreach (var chunk in snapshot.Nodes.Chunk(Batch))
                await tx.RunAsync(
                    """
                    UNWIND $nodes AS n
                    CREATE (:AiKitNo {grafo: $g, id: n.id, tipo: n.tipo, nome: n.nome, fonte: n.fonte, detalhe: n.detalhe, termos: n.termos})
                    """,
                    new Dictionary<string, object>
                    {
                        ["g"] = _o.Name,
                        ["nodes"] = chunk.Select(n => new Dictionary<string, object?>
                        {
                            ["id"] = n.Id, ["tipo"] = n.Kind, ["nome"] = n.Name, ["fonte"] = n.Source, ["detalhe"] = n.Detail,
                            ["termos"] = InMemoryKnowledgeGraph.NodeTerms(n).ToList(),
                        }).ToList(),
                    });
            foreach (var chunk in snapshot.Edges.Chunk(Batch))
                await tx.RunAsync(
                    """
                    UNWIND $edges AS e
                    MATCH (a:AiKitNo {grafo: $g, id: e.de}), (b:AiKitNo {grafo: $g, id: e.para})
                    CREATE (a)-[:DEPENDE {tipo: e.tipo, fonte: e.fonte}]->(b)
                    """,
                    new Dictionary<string, object>
                    {
                        ["g"] = _o.Name,
                        ["edges"] = chunk.Select(e => new Dictionary<string, object> { ["de"] = e.From, ["para"] = e.To, ["tipo"] = e.Kind, ["fonte"] = e.Source }).ToList(),
                    });
            await tx.RunAsync("MERGE (m:AiKitGrafo {grafo: $g}) SET m.montadoEm = $t",
                new { g = _o.Name, t = snapshot.BuiltAt.ToString("O") });
        });
        _log?.LogInformation("Grafo gravado no Neo4j: {Nodes} itens e {Edges} relações", snapshot.Nodes.Count, snapshot.Edges.Count);
    }

    public async Task<IReadOnlyList<GraphNode>> GetAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return [];
        var rows = await ReadAsync("MATCH (n:AiKitNo {grafo: $g}) WHERE n.id IN $ids RETURN n", new { g = _o.Name, ids = ids.Distinct().ToList() }, ct);
        return rows.Select(r => Node(r["n"].As<INode>())).ToList();
    }

    public async Task<IReadOnlyList<GraphNode>> SearchAsync(IReadOnlyList<string> terms, int max, CancellationToken ct = default)
    {
        if (terms.Count == 0) return [];
        var rows = await ReadAsync(
            "MATCH (n:AiKitNo {grafo: $g}) WHERE all(t IN $termos WHERE t IN n.termos) RETURN n ORDER BY n.id LIMIT $max",
            new { g = _o.Name, termos = terms.ToList(), max }, ct);
        return rows.Select(r => Node(r["n"].As<INode>())).ToList();
    }

    public Task<IReadOnlyList<GraphEdge>> DependentsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default) =>
        EdgesAsync("b.id IN $ids", ids, ct);

    public Task<IReadOnlyList<GraphEdge>> DependenciesAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default) =>
        EdgesAsync("a.id IN $ids", ids, ct);

    public async Task<GraphStats> StatsAsync(CancellationToken ct = default)
    {
        var kinds = await ReadAsync("MATCH (n:AiKitNo {grafo: $g}) RETURN n.tipo AS tipo, count(*) AS total", new { g = _o.Name }, ct);
        var edges = await ReadAsync("MATCH (:AiKitNo {grafo: $g})-[r:DEPENDE]->() RETURN count(r) AS total", new { g = _o.Name }, ct);
        var meta = await ReadAsync("MATCH (m:AiKitGrafo {grafo: $g}) RETURN m.montadoEm AS t", new { g = _o.Name }, ct);
        var byKind = kinds.ToDictionary(r => r["tipo"].As<string>(), r => r["total"].As<int>());
        var built = meta.Count > 0 && DateTimeOffset.TryParse(meta[0]["t"].As<string>(), out var t) ? t : DateTimeOffset.MinValue;
        return new GraphStats(byKind.Values.Sum(), edges.Count > 0 ? edges[0]["total"].As<int>() : 0, byKind, built);
    }

    public async ValueTask DisposeAsync()
    {
        await _driver.DisposeAsync();
        _schema.Dispose();
    }

    // ─────────── internos ───────────

    // Uma relação "de cada vez" por id (dedup): o mesmo resultado do grafo em memória
    private async Task<IReadOnlyList<GraphEdge>> EdgesAsync(string where, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var rows = await ReadAsync(
            $"MATCH (a:AiKitNo {{grafo: $g}})-[r:DEPENDE]->(b:AiKitNo {{grafo: $g}}) WHERE {where} RETURN a.id AS de, b.id AS para, r.tipo AS tipo, r.fonte AS fonte",
            new { g = _o.Name, ids = ids.Distinct().ToList() }, ct);
        return rows.Select(r => new GraphEdge(r["de"].As<string>(), r["para"].As<string>(), r["tipo"].As<string>(), r["fonte"].As<string>())).ToList();
    }

    private async Task<IReadOnlyList<IRecord>> ReadAsync(string cypher, object parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var session = Session(AccessMode.Read);
        return await session.ExecuteReadAsync(async tx => await (await tx.RunAsync(cypher, parameters)).ToListAsync(ct));
    }

    private IAsyncSession Session(AccessMode mode = AccessMode.Write) =>
        _driver.AsyncSession(c =>
        {
            c.WithDefaultAccessMode(mode);
            if (!string.IsNullOrWhiteSpace(_o.Database)) c.WithDatabase(_o.Database);
        });

    // Índice por (grafo, id): consultas por id sem varrer o banco. Fora da transação de escrita (o Neo4j exige)
    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (_schemaReady) return;
        await _schema.WaitAsync(ct);
        try
        {
            if (_schemaReady) return;
            await using var session = Session();
            await session.ExecuteWriteAsync(async tx =>
                await (await tx.RunAsync("CREATE INDEX aikit_no_id IF NOT EXISTS FOR (n:AiKitNo) ON (n.grafo, n.id)")).ConsumeAsync());
            _schemaReady = true;
        }
        finally { _schema.Release(); }
    }

    private static GraphNode Node(INode n)
    {
        string? Prop(string k) => n.Properties.TryGetValue(k, out var v) ? v?.As<string>() : null;
        return new GraphNode(Prop("id")!, Prop("tipo")!, Prop("nome")!, Prop("fonte") ?? "", Prop("detalhe"));
    }
}

public static class Neo4jGraphServiceCollectionExtensions
{
    /// <summary>
    /// Troca o store do grafo pelo Neo4j (AiKit:Graph:Neo4j:Uri, User, Password). Chame junto com AddAiKitGraph.
    /// Sem Neo4j (escritório), não chame: o grafo fica em memória ou no arquivo JSON.
    /// </summary>
    public static IServiceCollection AddAiKitGraphNeo4j(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<Neo4jGraphOptions>(configuration.GetSection(Neo4jGraphOptions.Section));
        services.RemoveAll<IKnowledgeGraph>();
        services.AddSingleton<Neo4jKnowledgeGraph>();
        services.AddSingleton<IKnowledgeGraph>(sp => sp.GetRequiredService<Neo4jKnowledgeGraph>());
        return services;
    }
}
