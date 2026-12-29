using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using AiKit.AspNetCore;
using AiKit.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.Graph;

/// <summary>Configuração do grafo (seção "AiKit:Graph"). Desligado por padrão.</summary>
public sealed class GraphOptions
{
    public const string Section = "AiKit:Graph";

    public bool Enabled { get; set; }

    /// <summary>"Memoria" (padrão: monta dos fontes a cada início), "Arquivo" (JSON; sem fontes, só carrega) ou "Neo4j" (AiKit.Graph.Neo4j).</summary>
    public string Store { get; set; } = "Memoria";

    /// <summary>Arquivo do store "Arquivo" (relativo à raiz do sistema).</summary>
    public string Path { get; set; } = "data/aikit-grafo.json";

    /// <summary>De onde montar o grafo (relativos à raiz do sistema). Vazio: usa o que o store já tem (arquivo ou Neo4j).</summary>
    public List<GraphSource> Sources { get; set; } = [];

    public int MaxDepth { get; set; } = 5;
    public int MaxItems { get; set; } = 200;

    /// <summary>Política de autorização das rotas /aikit/grafo. Sem política: só abrem na própria máquina.</summary>
    public string? Policy { get; set; }

    public string RoutePrefix { get; set; } = "/aikit/grafo";
}

/// <summary>Situação do grafo (montando, pronto ou erro), para as ferramentas e a tela não responderem com grafo vazio.</summary>
public sealed class GraphState
{
    public volatile bool Ready;
    public volatile string? Error;
    public int Files;
    public int Dropped;
}

/// <summary>Monta o grafo em segundo plano ao iniciar (o sistema sobe na hora; as consultas esperam o "pronto").</summary>
internal sealed class GraphLoader(IKnowledgeGraph graph, GraphState state, IOptions<GraphOptions> options, IHostEnvironment env,
    ILogger<GraphLoader> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        try
        {
            if (o.Sources.Count > 0)
            {
                var sw = Stopwatch.StartNew();
                using var span = AiKitTelemetry.Start("aikit.graph.build");
                var build = await Task.Run(() => GraphBuilder.Build(o.Sources, env.ContentRootPath, log: log), stoppingToken);
                await graph.ReplaceAsync(build.Snapshot, stoppingToken);
                state.Files = build.Files;
                state.Dropped = build.DroppedEdges;
                span?.SetTag("aikit.graph.nodes", build.Snapshot.Nodes.Count);
                log.LogInformation("Grafo montado: {Nodes} itens e {Edges} relações de {Files} arquivo(s) em {Ms} ms",
                    build.Snapshot.Nodes.Count, build.Snapshot.Edges.Count, build.Files, sw.ElapsedMilliseconds);
            }
            state.Ready = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Só o tipo: a mensagem pode ter caminho de arquivo; o detalhe vai para o log local do sistema
            state.Error = ex.GetType().Name;
            log.LogError(ex, "Grafo: não consegui montar ({Error}); as consultas ao grafo ficam indisponíveis", ex.GetType().Name);
        }
    }
}

/// <summary>
/// Ferramentas de LEITURA sobre o grafo, para o assistente, os agentes e o MCP (as mesmas, registradas uma vez):
/// analisar_impacto ("se eu mudar X, o que quebra?") e relacoes_do_item ("do que X depende e quem usa X").
/// </summary>
public sealed class GraphToolset(IKnowledgeGraph graph, GraphState state, IOptions<GraphOptions> options) : IAssistantToolset
{
    private static readonly string[] Triggers =
    [
        "impacto", "quebra", "quebrar", "quebraria", "depende", "dependem", "dependencia", "dependencias", "afeta", "afetar",
        "afetado", "afetados", "coluna", "tabela", "relacao", "relacoes", "usa", "usam", "usado", "utiliza",
    ];

    public bool Handles(string question) => AssistantTools.Mentions(question, Triggers);

    public IEnumerable<AIFunction> CreateTools() =>
    [
        AIFunctionFactory.Create(ImpactAsync, "analisar_impacto",
            "Mostra o que pode quebrar se um item do sistema mudar (tabela, coluna, tela, regra, método): tudo o que depende dele, direta e indiretamente (telas, regras, mensagens, código)."),
        AIFunctionFactory.Create(RelationsAsync, "relacoes_do_item",
            "Mostra só o primeiro nível de um item do sistema (tabela, coluna, tela, regra, método): do que ele depende e quem o usa diretamente."),
    ];

    private async Task<string> ImpactAsync(
        [Description("O item, como está no banco ou no código. Ex.: ficha.data_nascimento, tabela unidade, tela Fichas/Editar")] string alvo,
        CancellationToken ct)
    {
        var (found, message) = await FindAsync(alvo, "impacto", ct);
        if (found is null) return message!;
        var o = options.Value;
        var r = await new GraphQueries(graph).ImpactAsync(found, o.MaxDepth, o.MaxItems, ct);
        GraphQueries.Count("impacto", "ok");
        return GraphQueries.Text(r);
    }

    private async Task<string> RelationsAsync(
        [Description("O item, como está no banco ou no código. Ex.: ficha.unidade_id, FichaRepository.Salvar")] string alvo,
        CancellationToken ct)
    {
        var (found, message) = await FindAsync(alvo, "relacoes", ct);
        if (found is null) return message!;
        var r = await new GraphQueries(graph).RelationsAsync(found, ct);
        GraphQueries.Count("relacoes", "ok");
        return GraphQueries.Text(r);
    }

    private async Task<(GraphNode? Node, string? Message)> FindAsync(string alvo, string op, CancellationToken ct)
    {
        if (!state.Ready)
        {
            GraphQueries.Count(op, "carregando");
            return (null, state.Error is null ? "O grafo do sistema ainda está sendo montado. Tente de novo em instantes." : "O grafo do sistema está indisponível agora.");
        }
        var m = await new GraphQueries(graph).ResolveAsync(alvo ?? "", ct);
        if (m.Node is not null) return (m.Node, null);
        GraphQueries.Count(op, m.Candidates.Count == 0 ? "nao_encontrado" : "ambiguo");
        return (null, GraphQueries.Text(m, alvo ?? ""));
    }
}

public static class GraphServiceCollectionExtensions
{
    /// <summary>
    /// Liga o grafo de conhecimento (só com AiKit:Graph:Enabled): store (memória/arquivo; Neo4j pelo AddAiKitGraphNeo4j),
    /// montagem em segundo plano a partir de AiKit:Graph:Sources e as ferramentas analisar_impacto e relacoes_do_item.
    /// </summary>
    public static IServiceCollection AddAiKitGraph(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<GraphOptions>(configuration.GetSection(GraphOptions.Section));
        var o = configuration.GetSection(GraphOptions.Section).Get<GraphOptions>() ?? new GraphOptions();
        if (!o.Enabled) return services;

        services.TryAddSingleton<IKnowledgeGraph>(sp =>
        {
            var opt = sp.GetRequiredService<IOptions<GraphOptions>>().Value;
            if (opt.Store.Equals("Arquivo", StringComparison.OrdinalIgnoreCase))
                return new FileKnowledgeGraph(System.IO.Path.GetFullPath(opt.Path, sp.GetRequiredService<IHostEnvironment>().ContentRootPath));
            if (opt.Store.Equals("Neo4j", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("AiKit:Graph:Store = Neo4j: chame também services.AddAiKitGraphNeo4j(configuration) (pacote AiKit.Graph.Neo4j).");
            return new InMemoryKnowledgeGraph();
        });
        services.TryAddSingleton<GraphState>();
        services.AddHostedService<GraphLoader>();
        services.AddScoped<IAssistantToolset, GraphToolset>();
        return services;
    }
}

public static class GraphEndpointExtensions
{
    /// <summary>
    /// Rotas de LEITURA do grafo (para a tela de exemplo e para conferir): status, buscar, impacto e relações.
    /// O grafo mostra a estrutura do sistema: com política (AiKit:Graph:Policy) ou, sem ela, só na própria máquina.
    /// </summary>
    public static IEndpointRouteBuilder MapAiKitGraph(this IEndpointRouteBuilder app)
    {
        var o = app.ServiceProvider.GetRequiredService<IOptions<GraphOptions>>().Value;
        if (!o.Enabled) return app;
        var group = app.MapGroup(o.RoutePrefix).WithTags("Grafo")
            .Protect(o.Policy, "Grafo sem política de acesso: só abre na própria máquina. Configure AiKit:Graph:Policy.");

        group.MapGet("/status", async (IKnowledgeGraph g, GraphState s, CancellationToken ct) =>
        {
            var st = await g.StatsAsync(ct);
            return Results.Ok(new GraphStatusResponse(s.Ready, s.Error, st.Nodes, st.Edges, st.Kinds, st.BuiltAt, s.Files, s.Dropped));
        }).Produces<GraphStatusResponse>().Operation("grafoStatus", "Situação do grafo e quantos itens tem");

        group.MapGet("/buscar", async (string? q, IKnowledgeGraph g, GraphState s, CancellationToken ct) =>
        {
            if (!s.Ready) return NotReady(s);
            var found = await g.SearchAsync(GraphTerms.Of(q), 30, ct);
            GraphQueries.Count("buscar", found.Count == 0 ? "nao_encontrado" : "ok");
            return Results.Ok(found.Select(GraphItem.From));
        }).Produces<IReadOnlyList<GraphItem>>().Fails(503).Operation("grafoBuscar", "Procura itens pelo nome (até 30)");

        group.MapGet("/impacto", async (string? alvo, int? profundidade, IKnowledgeGraph g, GraphState s, CancellationToken ct) =>
        {
            if (!s.Ready) return NotReady(s);
            var q = new GraphQueries(g);
            var m = await q.ResolveAsync(alvo ?? "", ct);
            if (m.Node is null) return NotFound("impacto", m, alvo);
            var r = await q.ImpactAsync(m.Node, profundidade ?? o.MaxDepth, o.MaxItems, ct);
            GraphQueries.Count("impacto", "ok");
            return Results.Ok(new GraphImpactResponse(
                GraphItem.From(r.Target),
                [.. r.Items.Select(i => new GraphImpactItem(GraphItem.From(i.Node), i.Depth, [.. i.Path.Select(p => new GraphPathStep(p.Kind, p.Via))]))],
                r.Truncated, r.MaxDepth, GraphQueries.Text(r)));
        }).Produces<GraphImpactResponse>().Fails(404, 503)
          .Operation("grafoImpacto", "O que quebra se eu mudar este item?",
              "alvo: nome do item (ex.: ficha.data_nascimento). Nome ambíguo ou que não existe: 404, com os parecidos em \"candidatos\".");

        group.MapGet("/relacoes", async (string? alvo, IKnowledgeGraph g, GraphState s, CancellationToken ct) =>
        {
            if (!s.Ready) return NotReady(s);
            var q = new GraphQueries(g);
            var m = await q.ResolveAsync(alvo ?? "", ct);
            if (m.Node is null) return NotFound("relacoes", m, alvo);
            var r = await q.RelationsAsync(m.Node, ct);
            GraphQueries.Count("relacoes", "ok");
            return Results.Ok(new GraphRelationsResponse(
                GraphItem.From(r.Node),
                [.. r.DependsOn.Select(x => new GraphRelation(x.Edge.Kind, GraphItem.From(x.Other)))],
                [.. r.UsedBy.Select(x => new GraphRelation(x.Edge.Kind, GraphItem.From(x.Other)))]));
        }).Produces<GraphRelationsResponse>().Fails(404, 503)
          .Operation("grafoRelacoes", "Do que o item depende e quem depende dele", "Nome ambíguo ou que não existe: 404, com os parecidos em \"candidatos\".");
        return app;
    }

    private static IResult NotReady(GraphState s) =>
        ApiProblems.Problem(503, ApiErrors.Unavailable, s.Error is null ? "O grafo ainda está sendo montado." : "O grafo está indisponível.");

    private static IResult NotFound(string op, GraphMatch m, string? alvo)
    {
        GraphQueries.Count(op, m.Candidates.Count == 0 ? "nao_encontrado" : "ambiguo");
        return ApiProblems.Problem(404, ApiErrors.NotFound, GraphQueries.Text(m, alvo ?? ""), ("candidatos", m.Candidates.Select(GraphItem.From)));
    }
}
