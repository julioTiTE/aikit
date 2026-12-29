using System.Text.Json;
using System.Text.Json.Serialization;
using AiKit.Core;
using AiKit.Core.Governance;
using AiKit.Agents;
using AiKit.Agents.Framework;
using AiKit.Graph;
using AiKit.Graph.Neo4j;
using AiKit.Grpc;
using AiKit.AspNetCore;
using AiKit.Mcp;
using AiKit.Observability;
using AiKit.OpenApi;
using AiKit.Agents.Postgres;
using AiKit.Redis;
using AiKit.RabbitMQ;
using AiKit.Sqs;
using AiKit.Rag;
using AiKit.Rag.Whisper;
using AiKit.Sample.Api;
using AiKit.Studio;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAiKit(builder.Configuration);
builder.Services.AddAiKitRag(builder.Configuration);
// R8: áudio e vídeo da pasta docs/ também viram fonte ("aula.mp4 · 12:34"). Só liga com AiKit__Rag__Whisper__ModelPath
// (baixe o modelo com scripts\whisper.ps1); depois, POST /api/rag/ingest/pasta.
builder.Services.AddAiKitRagWhisper(builder.Configuration);
// Fila de indexação: a API responde 202 na hora e o worker indexa. Padrão: fila em memória e a própria API como
// worker (escritório). Com AiKit__Ingest__RabbitMQ__ConnectionString: RabbitMQ, e o worker pode ser o tools/AiKit.Worker.
// Com AiKit__Ingest__Sqs__QueueUrl (ou QueueName): Amazon SQS/LocalStack, filas criadas pelo Terraform (infra/terraform).
builder.Services.AddAiKitIngest(builder.Configuration);
if (TemSqs(builder.Configuration))
    builder.Services.AddAiKitIngestSqs(builder.Configuration);
else if (!string.IsNullOrWhiteSpace(builder.Configuration["AiKit:Ingest:RabbitMQ:ConnectionString"]))
    builder.Services.AddAiKitIngestRabbitMq(builder.Configuration);

// Ferramentas do kit (dados fictícios) registradas UMA vez: servem ao agente da tela e ao servidor MCP
builder.Services.AddAiKitAssistantTools(SampleTools.All.OfType<AIFunction>(), "unidade", "unidades", "gestacional", "hora");
builder.Services.AddAiKitMcp(builder.Configuration);
// R7: o assistente e as mesmas ferramentas por gRPC, para serviços internos. Só liga com AiKit:Grpc:Enabled (perfil "grpc");
// a porta 5281 é só dele. O AddAiKitAssistant registra o motor; o painel da tela continua desligado neste exemplo.
builder.Services.AddAiKitAssistant(builder.Configuration);
builder.Services.AddAiKitGrpc(builder.Configuration);
builder.Services.AddAiKitStudio(builder.Configuration);   // painel em /aikit/studio
builder.Services.AddAiKitReview(builder.Configuration);   // revisão em segundo plano (folhas em AiKit:Review:Sheets)
// Agentes: consultas (as mesmas ferramentas) + ações que só executam com aprovação + roteador semântico (AiKit:Agents:Routes)
builder.Services.AddAiKitAssistantTools(SampleActions.Consultas.OfType<AIFunction>(), "retorno", "retornos", "agenda");
builder.Services.AddAiKitAgents(builder.Configuration);
builder.Services.AddAiKitAgentActions(SampleActions.All);
// R4: fluxos duráveis (Microsoft Agent Framework): várias etapas, pausas para aprovar, checkpoint em disco e retomada
// depois de reiniciar. As rotas só existem com AiKit:Agents:Flows:Enabled (o exemplo liga no appsettings.json).
builder.Services.AddAiKitAgentFlows(builder.Configuration, SampleFlows.Todos);
// R5: GraphRAG. Grafo do sistema (tabela → coluna → tela → regra → mensagem) extraído do DDL, do C# (Roslyn), do Razor e
// de um JSON manual (AiKit:Graph:Sources; o exemplo usa o sistema fictício de grafo/). Ferramentas analisar_impacto e
// relacoes_do_item para o agente e o MCP. Em memória por padrão; com AiKit__Graph__Neo4j__Uri, no Neo4j (-Com grafo).
builder.Services.AddAiKitGraph(builder.Configuration);
if (!string.IsNullOrWhiteSpace(builder.Configuration["AiKit:Graph:Neo4j:Uri"]))
    builder.Services.AddAiKitGraphNeo4j(builder.Configuration);
// Várias instâncias (Kubernetes): propostas e atividade em PostgreSQL. Só liga com a connection string
// (variável AiKit__Agents__Postgres__ConnectionString); sem ela, fica tudo em memória como antes.
if (!string.IsNullOrWhiteSpace(builder.Configuration["AiKit:Agents:Postgres:ConnectionString"]))
    builder.Services.AddAiKitAgentsPostgres(builder.Configuration);
// Várias réplicas com Redis: chaves do Data Protection (o token antifalsificação vale em qualquer réplica), cache de
// respostas comum e IDistributedCache. Só liga com AiKit__Redis__ConnectionString; sem ela, memória/arquivo como antes.
if (!string.IsNullOrWhiteSpace(builder.Configuration["AiKit:Redis:ConnectionString"]))
    builder.Services.AddAiKitRedis(builder.Configuration);
builder.Services.AddHealthChecks();   // /health: o processo está de pé (sonda do Docker e do Kubernetes)
// Traces e métricas (OpenTelemetry → coletor → Jaeger/Prometheus/Grafana). Liga com AiKit:Observability:Enabled
// ou com o perfil "observabilidade"; a pilha local está em deploy/observability (docker compose).
builder.Services.AddAiKitObservability(builder.Configuration);
// R11: contrato OpenAPI 3.1 gerado das rotas (/openapi.json) e a tela para explorar (/swagger). Desligado no kit; os perfis
// "escritorio" e "casa" ligam com AiKit__OpenApi__Enabled. Sem política, só abre nesta máquina.
builder.Services.AddAiKitOpenApi(builder.Configuration);

var app = builder.Build();

// Cria a base vetorial e indexa docs/ em segundo plano (se estiver vazia).
// Sem Postgres/embeddings, só registra um aviso: chat e agente continuam funcionando.
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => RagSeeder.SeedAsync(app)));

// Todo erro no mesmo formato (Problem Details, com "codigo"): LGPD vira 422, cota 429, servidor de IA fora do ar 503…
app.UseAiKitProblems();

// A tela (wwwroot/index.html) é HTML/CSS/JS puro: o mesmo visual do protótipo, ligado ao backend real
// ─────────────────────── MCP: as ferramentas para Claude, Copilot, Cursor ───────────────────────
// /health como rota comum (e não MapHealthChecks) para entrar no contrato; responde o mesmo texto e os mesmos status
app.MapGet("/health", async (HealthCheckService saude, HttpContext http, CancellationToken ct) =>
{
    var r = await saude.CheckHealthAsync(ct);
    http.Response.Headers.CacheControl = "no-store, no-cache";
    return Results.Text(r.Status.ToString(), "text/plain", statusCode: r.Status == HealthStatus.Unhealthy ? 503 : 200);
}).WithAccess(ApiAccess.Open).WithTags("Saúde").Produces<string>(200, "text/plain").Produces<string>(503, "text/plain")
  .Operation("saude", "O processo está de pé? (sonda do Docker e do Kubernetes)");
app.MapAiKitMcp();
app.MapAiKitGrpc();     // nada muda com AiKit:Grpc:Enabled = false (padrão)
app.MapAiKitStudio();
app.MapAiKitReview();   // /aikit/revisor: review.js, config e POST /{folha} (exemplo em wwwroot/revisor.html)
app.MapAiKitAgents();   // /aikit/agente: run, pending, approve/{id}, reject/{id}, memoria (exemplo em wwwroot/agente.html)
app.MapAiKitAgentFlows();   // /aikit/agente/fluxos (exemplo em wwwroot/fluxos.html)
app.MapAiKitGraph();        // /aikit/grafo: status, buscar, impacto, relacoes (exemplo em wwwroot/grafo.html)
app.MapAiKitOpenApi();      // /openapi.json e /swagger (nada muda com AiKit:OpenApi:Enabled = false, o padrão)

app.UseDefaultFiles();
app.UseStaticFiles();

// ─────────────────────── 0. Endpoint único da tela ───────────────────────
app.MapPlayground();

// Laboratório: rotas abertas, sem login. Num sistema real, troque por .Protect(politica, …).
// WithAccess põe a rota no contrato; Operation dá o nome do método no cliente gerado.
var api = app.MapGroup("").WithAccess(ApiAccess.Open).Fails(500);
var conversa = api.MapGroup("").WithTags("Chat").Fails(400, 422, 429, 503);
var rag_ = api.MapGroup("/api/rag").WithTags("RAG");

// ─────────────────────────────── 1. Chat ───────────────────────────────

conversa.MapPost("/api/chat", async (ChatRequest req, IChatClient chat, CancellationToken ct) =>
{
    var response = await chat.GetResponseAsync(req.ToMessages(), AiKitChatOptions.ForFeature("sample.chat", req.SensitiveTerms), ct);
    return Results.Ok(new ChatResposta(response.Text, response.ModelId));
}).Produces<ChatResposta>().Operation("chat", "Conversa com o modelo, com a resposta inteira");

// Streaming via SSE: o usuário vê a resposta sendo escrita (UX para latência)
conversa.MapPost("/api/chat/stream", async (ChatRequest req, IChatClient chat, HttpContext http, CancellationToken ct) =>
{
    var stream = chat.GetStreamingResponseAsync(req.ToMessages(), AiKitChatOptions.ForFeature("sample.chat.stream", req.SensitiveTerms), ct);
    await Sse.WriteAsync(http, Sse.Texts(stream, ct), ct);
}).ProducesEvents().Operation("chatStream", "Conversa com o modelo, em streaming", "Eventos: token (pedaço da resposta) e done.");

// ─────────────────────────────── 2. RAG ────────────────────────────────

rag_.MapPost("/ingest", async (IngestRequest req, RagService rag, CancellationToken ct) =>
    Results.Ok(new FonteIndexada(req.Source, await rag.IngestAsync(req.Source, req.Text, ct))))
    .Produces<FonteIndexada>().Fails(400, 503).Operation("ragIndexar", "Indexa um texto na hora");

// Pela fila: responde 202 (recebido) na hora; o worker indexa depois. Veja em /api/rag/sources quando aparecer.
rag_.MapPost("/ingest/fila", async (IngestRequest req, IIngestQueue fila, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Source) || string.IsNullOrWhiteSpace(req.Text))
        return ApiProblems.Problem(400, ApiErrors.Invalid, "Informe a fonte e o texto.");
    return await Enfileirar(fila, [IngestJob.ForText(req.Source.Trim(), req.Text)], ct);
}).Produces<PedidosAceitos>(202).Fails(400, 503).Operation("ragIndexarPelaFila", "Põe um texto na fila de indexação");

// Reindexa a pasta docs/ pela fila: um pedido por arquivo (o worker lê o arquivo: a mensagem leva só o caminho)
rag_.MapPost("/ingest/pasta", async (IIngestQueue fila, RagService rag, IWebHostEnvironment env, CancellationToken ct) =>
{
    var pasta = Path.Combine(env.ContentRootPath, "docs");
    var pedidos = Directory.Exists(pasta)
        ? Directory.EnumerateFiles(pasta).Where(rag.IsSupported).OrderBy(f => f).Select(IngestJob.ForFile).ToList()
        : [];
    return await Enfileirar(fila, pedidos, ct);
}).Produces<PedidosAceitos>(202).Fails(503).Operation("ragReindexarPasta", "Põe na fila todos os arquivos da pasta docs/");

// Estado da fila em memória (pendentes e erros, só metadados). Na fila externa, o painel do RabbitMQ mostra isso.
rag_.MapGet("/fila", (IIngestQueue fila) => Results.Ok(fila is InProcessIngestQueue memoria
    ? new SituacaoDaFila(fila.Name, memoria.Pending, memoria.Failures)
    : new SituacaoDaFila(fila.Name, Painel: "http://localhost:15672 (filas aikit.ingestao, .espera e .erros)")))
    .Produces<SituacaoDaFila>().Operation("ragFila", "Situação da fila de indexação");

static async Task<IResult> Enfileirar(IIngestQueue fila, List<IngestJob> pedidos, CancellationToken ct)
{
    try
    {
        foreach (var p in pedidos) await fila.EnqueueAsync(p, ct);
        return Results.Accepted(value: new PedidosAceitos(fila.Name, [.. pedidos.Select(p => new PedidoAceito(p.Id, p.Source, p.Kind))]));
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return ApiProblems.Problem(503, ApiErrors.Unavailable, "Fila de indexação indisponível agora. Tente de novo em instantes.");
    }
}

rag_.MapGet("/sources", async (IVectorStore store, CancellationToken ct) =>
    Results.Ok((await store.ListSourcesAsync(ct)).Select(s => new FonteIndexada(s.Source, s.Chunks))))
    .Produces<IReadOnlyList<FonteIndexada>>().Fails(503).Operation("ragFontes", "Fontes que estão na base");

rag_.MapPost("/ask", async (AskRequest req, RagService rag, CancellationToken ct) =>
    Results.Ok(await rag.AskAsync(req.Question, ct)))
    .Produces<RagAnswer>().Fails(400, 422, 429, 503).Operation("ragPerguntar", "Responde com base nos documentos, citando as fontes");

rag_.MapPost("/ask/stream", async (AskRequest req, RagService rag, HttpContext http, CancellationToken ct) =>
{
    var sources = await rag.SearchAsync(req.Question, ct);
    await Sse.WriteAsync(http, rag.AskStreamingAsync(req.Question, sources, ct), ct,
        firstEvent: ("sources", JsonSerializer.Serialize(sources)));
}).ProducesEvents().Fails(400, 422, 429, 503).Operation("ragPerguntarStream", "Responde com base nos documentos, em streaming", "Eventos: sources (as fontes), token (pedaço da resposta) e done.");

// ─────────────────────── 3. Agente com ferramentas ───────────────────────
// O modelo decide quais funções C# chamar; o FunctionInvocation do pipeline executa e devolve.

conversa.MapPost("/api/agent/stream", async (ChatRequest req, IChatClient chat, HttpContext http, CancellationToken ct) =>
{
    var options = AiKitChatOptions.ForFeature("sample.agent", req.SensitiveTerms);
    options.Tools = SampleTools.All;

    var messages = req.ToMessages(
        "Você é um assistente da rede municipal de saúde. Use as ferramentas sempre que precisar de dados. " +
        "Nunca invente dados de unidades. Responda em português.");

    var stream = chat.GetStreamingResponseAsync(messages, options, ct);
    await Sse.WriteAsync(http, Sse.Texts(stream, ct), ct);
}).ProducesEvents().Operation("agenteStream", "Conversa em que o modelo chama funções C#, em streaming", "Eventos: token (pedaço da resposta) e done.");

app.Run();

// ─────────────────────────────── DTOs ───────────────────────────────────

public sealed record ChatTurn(string Role, string Content);

public sealed record ChatRequest(List<ChatTurn> Messages, List<string>? SensitiveTerms = null)
{
    public List<ChatMessage> ToMessages(string? system = null)
    {
        var list = new List<ChatMessage>();
        if (system is not null) list.Add(new ChatMessage(ChatRole.System, system));
        list.AddRange(Messages.Select(m => new ChatMessage(
            m.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? ChatRole.Assistant : ChatRole.User,
            m.Content)));
        return list;
    }
}

public sealed record IngestRequest(string Source, string Text);

public partial class Program
{
    /// <summary>SQS configurado? (URL ou nome da fila). Se RabbitMQ também estiver, o SQS vence.</summary>
    static bool TemSqs(IConfiguration c) =>
        !string.IsNullOrWhiteSpace(c["AiKit:Ingest:Sqs:QueueUrl"]) || !string.IsNullOrWhiteSpace(c["AiKit:Ingest:Sqs:QueueName"]);
}
public sealed record AskRequest(string Question);

public sealed record ChatResposta(string Texto, string? Modelo);

public sealed record FonteIndexada(string Fonte, long Trechos);

public sealed record PedidosAceitos(string Fila, IReadOnlyList<PedidoAceito> Pedidos);

public sealed record PedidoAceito(string Id, string Fonte, string Tipo);

/// <summary>Fila em memória: pendentes e erros. Fila externa: só o endereço do painel.</summary>
public sealed record SituacaoDaFila(
    string Fila,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Pendentes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<IngestFailure>? Erros = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Painel = null);
