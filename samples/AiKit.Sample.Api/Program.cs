using System.Text.Json;
using AiKit.Core;
using AiKit.Core.Governance;
using AiKit.Agents;
using AiKit.AspNetCore;
using AiKit.Mcp;
using AiKit.Observability;
using AiKit.Agents.Postgres;
using AiKit.Redis;
using AiKit.Rag;
using AiKit.Sample.Api;
using AiKit.Studio;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAiKit(builder.Configuration);
builder.Services.AddAiKitRag(builder.Configuration);

// Ferramentas do kit (dados fictícios) registradas UMA vez: servem ao agente da tela e ao servidor MCP
builder.Services.AddAiKitAssistantTools(SampleTools.All.OfType<AIFunction>(), "unidade", "unidades", "gestacional", "hora");
builder.Services.AddAiKitMcp(builder.Configuration);
builder.Services.AddAiKitStudio(builder.Configuration);   // painel em /aikit/studio
builder.Services.AddAiKitReview(builder.Configuration);   // revisão em segundo plano (folhas em AiKit:Review:Sheets)
// Agentes: consultas (as mesmas ferramentas) + ações que só executam com aprovação + roteador semântico (AiKit:Agents:Routes)
builder.Services.AddAiKitAssistantTools(SampleActions.Consultas.OfType<AIFunction>(), "retorno", "retornos", "agenda");
builder.Services.AddAiKitAgents(builder.Configuration);
builder.Services.AddAiKitAgentActions(SampleActions.All);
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

var app = builder.Build();

// Cria a base vetorial e indexa docs/ em segundo plano (se estiver vazia).
// Sem Postgres/embeddings, só registra um aviso: chat e agente continuam funcionando.
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => RagSeeder.SeedAsync(app)));

// Erro de política LGPD vira 422 com explicação
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (SensitiveDataBlockedException ex) when (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
        await ctx.Response.WriteAsJsonAsync(new { erro = ex.Message, tipos = ex.Types });
    }
});

// A tela (wwwroot/index.html) é HTML/CSS/JS puro: o mesmo visual do protótipo, ligado ao backend real
// ─────────────────────── MCP: as ferramentas para Claude, Copilot, Cursor ───────────────────────
app.MapHealthChecks("/health");
app.MapAiKitMcp();
app.MapAiKitStudio();
app.MapAiKitReview();   // /aikit/revisor: review.js, config e POST /{folha} (exemplo em wwwroot/revisor.html)
app.MapAiKitAgents();   // /aikit/agente: run, pending, approve/{id}, reject/{id} (exemplo em wwwroot/agente.html)

app.UseDefaultFiles();
app.UseStaticFiles();

// ─────────────────────── 0. Endpoint único da tela ───────────────────────
app.MapPlayground();

// ─────────────────────────────── 1. Chat ───────────────────────────────

app.MapPost("/api/chat", async (ChatRequest req, IChatClient chat, CancellationToken ct) =>
{
    var response = await chat.GetResponseAsync(req.ToMessages(), AiKitChatOptions.ForFeature("sample.chat", req.SensitiveTerms), ct);
    return Results.Ok(new { texto = response.Text, modelo = response.ModelId });
});

// Streaming via SSE: o usuário vê a resposta sendo escrita (UX para latência)
app.MapPost("/api/chat/stream", async (ChatRequest req, IChatClient chat, HttpContext http, CancellationToken ct) =>
{
    var stream = chat.GetStreamingResponseAsync(req.ToMessages(), AiKitChatOptions.ForFeature("sample.chat.stream", req.SensitiveTerms), ct);
    await Sse.WriteAsync(http, Sse.Texts(stream, ct), ct);
});

// ─────────────────────────────── 2. RAG ────────────────────────────────

app.MapPost("/api/rag/ingest", async (IngestRequest req, RagService rag, CancellationToken ct) =>
    Results.Ok(new { fonte = req.Source, trechos = await rag.IngestAsync(req.Source, req.Text, ct) }));

app.MapGet("/api/rag/sources", async (IVectorStore store, CancellationToken ct) =>
    Results.Ok((await store.ListSourcesAsync(ct)).Select(s => new { fonte = s.Source, trechos = s.Chunks })));

app.MapPost("/api/rag/ask", async (AskRequest req, RagService rag, CancellationToken ct) =>
    Results.Ok(await rag.AskAsync(req.Question, ct)));

app.MapPost("/api/rag/ask/stream", async (AskRequest req, RagService rag, HttpContext http, CancellationToken ct) =>
{
    var sources = await rag.SearchAsync(req.Question, ct);
    await Sse.WriteAsync(http, rag.AskStreamingAsync(req.Question, sources, ct), ct,
        firstEvent: ("sources", JsonSerializer.Serialize(sources)));
});

// ─────────────────────── 3. Agente com ferramentas ───────────────────────
// O modelo decide quais funções C# chamar; o FunctionInvocation do pipeline executa e devolve.

app.MapPost("/api/agent/stream", async (ChatRequest req, IChatClient chat, HttpContext http, CancellationToken ct) =>
{
    var options = AiKitChatOptions.ForFeature("sample.agent", req.SensitiveTerms);
    options.Tools = SampleTools.All;

    var messages = req.ToMessages(
        "Você é um assistente da rede municipal de saúde. Use as ferramentas sempre que precisar de dados. " +
        "Nunca invente dados de unidades. Responda em português.");

    var stream = chat.GetStreamingResponseAsync(messages, options, ct);
    await Sse.WriteAsync(http, Sse.Texts(stream, ct), ct);
});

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
public sealed record AskRequest(string Question);
