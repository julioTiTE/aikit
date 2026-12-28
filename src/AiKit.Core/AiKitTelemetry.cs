using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AiKit.Core;

/// <summary>
/// Traces e métricas do AiKit (OpenTelemetry, padrão de mercado). A fonte e o medidor se chamam "AiKit":
/// os mesmos nomes que o pipeline do Microsoft.Extensions.AI usa para as chamadas ao modelo (gen_ai.*).
/// <para>
/// LGPD: rótulos (tags) só com nomes definidos no código (ferramenta, ação, rota, desfecho, status).
/// Nunca texto do operador, pergunta, argumentos, usuário ou conteúdo de proposta.
/// </para>
/// Sem exportador configurado (AiKit.Observability ou outro), nada é coletado e o custo é praticamente zero.
/// </summary>
public static class AiKitTelemetry
{
    public const string Name = "AiKit";

    private static readonly string? Version = typeof(AiKitTelemetry).Assembly.GetName().Version?.ToString(3);

    public static readonly ActivitySource Source = new(Name, Version);
    public static readonly Meter Meter = new(Name, Version);

    // Segundos, com faixas para IA local (de dezenas de ms a minutos em CPU)
    private static readonly InstrumentAdvice<double> Seconds = new()
    {
        HistogramBucketBoundaries = [0.01, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 20, 30, 60, 120, 300],
    };

    private static Histogram<double> Timer(string name, string description) =>
        Meter.CreateHistogram("aikit." + name, "s", description, tags: null, advice: Seconds);

    // ─────────── agentes ───────────
    public static readonly Counter<long> AgentRuns = Meter.CreateCounter<long>("aikit.agent.runs", "{run}",
        "Execuções do agente, por especialista (route) e desfecho (proposta, barrada, consulta, resposta).");
    public static readonly Histogram<double> AgentDuration = Timer("agent.duration", "Tempo total de uma execução do agente.");
    public static readonly Counter<long> AgentDecisions = Meter.CreateCounter<long>("aikit.agent.decisions", "{decision}",
        "Decisões do operador sobre propostas, por ação e status (aprovada, recusada, falhou).");
    public static readonly Counter<long> AgentMemory = Meter.CreateCounter<long>("aikit.agent.memory", "{op}",
        "Pedidos à memória de longo prazo, por operação (lembrar, consultar, esquecer_tudo, apagar, usada) e desfecho (ok, recusado).");
    public static readonly Counter<long> WorkflowSteps = Meter.CreateCounter<long>("aikit.workflow.steps", "{step}",
        "Etapas de fluxos duráveis (Microsoft Agent Framework), por fluxo, etapa e desfecho (ok, aguardando, aprovada, recusada, erro, vencido).");

    // ─────────── grafo de conhecimento (GraphRAG) ───────────
    public static readonly Counter<long> GraphQueries = Meter.CreateCounter<long>("aikit.graph.queries", "{query}",
        "Consultas ao grafo de conhecimento, por operação (impacto, relacoes, buscar) e desfecho (ok, nao_encontrado, ambiguo, carregando).");

    // ─────────── segurança de IA ───────────
    public static readonly Counter<long> SecurityEvents = Meter.CreateCounter<long>("aikit.security.events", "{event}",
        "Eventos de segurança, por tipo (injecao, cota), regra e origem (documento, consulta, usuario). Nunca o texto nem quem.");

    // ─────────── ferramentas ───────────
    public static readonly Counter<long> ToolCalls = Meter.CreateCounter<long>("aikit.tool.calls", "{call}",
        "Chamadas de ferramenta, por nome, origem (agente, assistente, mcp, studio) e resultado (ok).");
    public static readonly Counter<long> LostToolCalls = Meter.CreateCounter<long>("aikit.tool.lost_calls", "{call}",
        "Respostas vazias do Ollama com ferramentas no pedido (chamada malformada, descartada), por desfecho da repetição (recuperada, vazia).");
    public static readonly Histogram<double> ToolDuration = Timer("tool.duration", "Tempo de uma chamada de ferramenta.");

    // ─────────── assistente e busca ───────────
    public static readonly Counter<long> AssistantQuestions = Meter.CreateCounter<long>("aikit.assistant.questions", "{question}",
        "Perguntas ao assistente, pelo caminho que a resposta seguiu (documentos, cache, ferramenta, recusa, conversa, invalida, erro).");
    public static readonly Histogram<double> AssistantDuration = Timer("assistant.duration", "Tempo até a resposta completa do assistente.");
    public static readonly Counter<long> AssistantFeedback = Meter.CreateCounter<long>("aikit.assistant.feedback", "{vote}",
        "Avaliações do operador (helpful = true para 👍).");
    public static readonly Histogram<double> RagSearchDuration = Timer("rag.search.duration", "Tempo da busca nos documentos (embeddings + índice).");

    // ─────────── revisor (a IA extrai, o código decide) ───────────
    public static readonly Histogram<double> ExtractDuration = Timer("extract.duration", "Tempo da extração estruturada pela IA.");
    public static readonly Counter<long> ExtractDiscarded = Meter.CreateCounter<long>("aikit.extract.discarded", "{value}",
        "Respostas da IA descartadas pela validação (opção inexistente, sem evidência no texto…).");
    public static readonly Counter<long> ReviewRequests = Meter.CreateCounter<long>("aikit.review.requests", "{request}",
        "Pedidos de revisão em segundo plano, por folha e se vieram do cache.");
    public static readonly Counter<long> ReviewFindings = Meter.CreateCounter<long>("aikit.review.findings", "{finding}",
        "Pontos apontados pelo revisor, por gravidade (erro, atencao) e origem (regra, ia).");

    // ─────────── fila de indexação (ingestão) ───────────
    public static readonly Counter<long> IngestEnqueued = Meter.CreateCounter<long>("aikit.ingest.enqueued", "{job}",
        "Pedidos de indexação colocados na fila, por fila (memoria, rabbitmq) e tipo (texto, arquivo).");
    public static readonly Counter<long> IngestJobs = Meter.CreateCounter<long>("aikit.ingest.jobs", "{job}",
        "Pedidos de indexação processados, por fila e desfecho (ok, repetir, erro, recusado).");
    public static readonly Histogram<double> IngestDuration = Timer("ingest.duration", "Tempo para indexar um pedido da fila (ler, fatiar, embeddings, gravar).");

    /// <summary>Abre um span do AiKit (nulo quando ninguém está ouvindo: sem custo).</summary>
    public static Activity? Start(string name, ActivityKind kind = ActivityKind.Internal) => Source.StartActivity(name, kind);

    /// <summary>Registra duração em segundos.</summary>
    public static void Record(this Histogram<double> histogram, TimeSpan elapsed, in TagList tags) =>
        histogram.Record(elapsed.TotalSeconds, tags);

    /// <summary>Marca o span como erro, só com o tipo da exceção (a mensagem pode trazer dado).</summary>
    public static void Fail(this Activity? activity, Exception ex)
    {
        if (activity is null) return;
        activity.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
        activity.SetTag("error.type", ex.GetType().FullName);
    }
}
