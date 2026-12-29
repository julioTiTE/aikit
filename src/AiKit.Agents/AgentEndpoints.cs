using System.Text.Json;
using AiKit.AspNetCore;
using AiKit.Core.Governance;
using AiKit.Core.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AiKit.Agents;

public static class AgentEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Agentes do AiKit. As ferramentas de CONSULTA são as mesmas do assistente e do MCP (AddAiKitAssistantTools);
    /// as AÇÕES (que alteram dados) entram com AddAiKitAgentActions e só executam com aprovação.
    /// <code>
    /// builder.Services.AddAiKit(builder.Configuration);
    /// builder.Services.AddAiKitAgents(builder.Configuration);       // "AiKit:Agents": { "Routes": [...] }
    /// builder.Services.AddAiKitAgentActions(MinhasAcoes.Todas);
    /// app.MapAiKitAgents();                                          // /aikit/agente
    /// </code>
    /// </summary>
    public static IServiceCollection AddAiKitAgents(this IServiceCollection services, IConfiguration configuration, Action<AgentOptions>? configure = null)
    {
        services.Configure<AgentOptions>(configuration.GetSection(AgentOptions.SectionName));
        if (configure is not null) services.Configure(configure);
        services.AddAntiforgery();
        services.TryAddSingleton<IApprovalStore, InMemoryApprovalStore>();
        services.TryAddSingleton<SemanticRouter>();
        services.TryAddSingleton<IAgentActivity>(_ => new InMemoryAgentActivity());   // estação Agentes do Studio
        // Memória de longo prazo: só é usada com AiKit:Agents:Memory:Enabled. "Arquivo" = JSON (modo escritório)
        services.TryAddSingleton<IAgentMemory>(sp =>
        {
            var m = sp.GetRequiredService<IOptions<AgentOptions>>().Value.Memory;
            if (!string.Equals(m.Store, "Arquivo", StringComparison.OrdinalIgnoreCase)) return new InMemoryAgentMemory();
            var root = sp.GetService<Microsoft.Extensions.Hosting.IHostEnvironment>()?.ContentRootPath ?? AppContext.BaseDirectory;
            return new FileAgentMemory(Path.IsPathRooted(m.Path) ? m.Path : Path.Combine(root, m.Path));
        });
        services.TryAddScoped<AgentRunner>();
        return services;
    }

    /// <summary>Registra ações que alteram dados. Cada chamada do agente vira uma proposta para o operador aprovar.</summary>
    public static IServiceCollection AddAiKitAgentActions(this IServiceCollection services, params AgentAction[] actions)
    {
        services.AddSingleton<IAgentActionSet>(new StaticActionSet(actions));
        return services;
    }

    public sealed record RunBody(string? Message, List<AgentTurn>? History = null);

    public static IEndpointRouteBuilder MapAiKitAgents(this IEndpointRouteBuilder app)
    {
        var o = app.ServiceProvider.GetRequiredService<IOptions<AgentOptions>>().Value;
        if (!o.Enabled) return app;

        var group = ProtectedGroup(app, o);

        group.MapGet("/config", (HttpContext ctx, IAntiforgery antiforgery, SemanticRouter router, IServiceProvider sp) =>
        {
            var tokens = antiforgery.GetAndStoreTokens(ctx);
            return Results.Json(new AgentConfigResponse(
                tokens.RequestToken, tokens.HeaderName, router.Enabled,
                [.. o.Routes.Select(r => new AgentRouteInfo(r.Name, r.Description, r.Tools))],
                [.. sp.GetServices<IAgentActionSet>().SelectMany(s => s.Actions).Select(a => new AgentActionInfo(a.Name, a.Function.Description))],
                o.ApprovalMinutes,
                o.Memory.Enabled ? new(o.Memory.Days, o.Memory.MaxItems) : null), Json);
        }).Produces<AgentConfigResponse>().Operation("agenteConfig", "Rotas e ações do agente e token antifalsificação");

        group.MapPost("/run", async (RunBody body, HttpContext ctx, IAntiforgery antiforgery, IServiceProvider sp) =>
        {
            if (await Antiforgery(ctx, antiforgery, o) is { } bad) return bad;
            if (sp.GetService<IChatClient>() is null)
                return ApiProblems.Problem(503, ApiErrors.Unavailable, "Este sistema não registrou um modelo (AddAiKit).");
            if (string.IsNullOrWhiteSpace(body.Message)) return ApiProblems.Problem(400, ApiErrors.Invalid, "Escreva o pedido.");
            try
            {
                var reply = await sp.GetRequiredService<AgentRunner>().RunAsync(body.Message, User(ctx), body.History, ctx.RequestAborted);
                return Results.Json(reply, Json);
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
            catch (TokenBudgetExceededException ex)
            {
                return ApiProblems.Problem(429, ApiErrors.Budget, ex.Message);
            }
            catch (SensitiveDataBlockedException ex)   // é InvalidOperationException: antes da regra geral
            {
                return ApiProblems.Problem(422, ApiErrors.Blocked, ex.Message, ("tipos", ex.Types));
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException)
            {
                return ApiProblems.Problem(503, ApiErrors.Unavailable, "Servidor de IA indisponível agora.");
            }
        }).WithAntiforgeryToken(o.ValidateAntiforgery).Produces<AgentReply>().Fails(400, 422, 429, 503)
          .Operation("agenteExecutar", "Pede algo ao agente",
              "Consultas são respondidas na hora. Ação que altera dados volta em \"proposals\" e só executa com agenteAprovar.");

        group.MapGet("/pending", (HttpContext ctx, AgentRunner runner) => Results.Json(runner.Pending(User(ctx)), Json))
            .Produces<IReadOnlyList<PendingActionView>>().Operation("agentePendentes", "Propostas esperando a decisão deste operador");

        group.MapPost("/approve/{id}", async (string id, HttpContext ctx, IAntiforgery antiforgery, AgentRunner runner) =>
        {
            if (await Antiforgery(ctx, antiforgery, o) is { } bad) return bad;
            var r = await runner.ApproveAsync(id, User(ctx), ctx.RequestAborted);
            return r.Ok
                ? Results.Json(r, Json)
                : ApiProblems.Problem(409, ApiErrors.Conflict, r.Message, ("ok", false), ("message", r.Message), ("result", r.Result), ("ms", r.Ms));
        }).WithAntiforgeryToken(o.ValidateAntiforgery).Produces<ApprovalResult>().Fails(409)
          .Operation("agenteAprovar", "Aprova e executa uma proposta", "Uso único, só por quem pediu e dentro do prazo.");

        group.MapPost("/reject/{id}", async (string id, HttpContext ctx, IAntiforgery antiforgery, AgentRunner runner) =>
        {
            if (await Antiforgery(ctx, antiforgery, o) is { } bad) return bad;
            return runner.Reject(id, User(ctx))
                ? Results.Json(new OkResponse(true), Json)
                : ApiProblems.Problem(409, ApiErrors.Conflict, "Proposta não encontrada, já decidida ou vencida.", ("ok", false));
        }).WithAntiforgeryToken(o.ValidateAntiforgery).Produces<OkResponse>().Fails(409)
          .Operation("agenteRecusar", "Recusa uma proposta");

        // Memória: o operador vê e apaga o que é DELE (direito ao esquecimento). Desligada: 404.
        if (o.Memory.Enabled)
        {
            group.MapGet("/memoria", (HttpContext ctx, IAgentMemory memory) =>
                Results.Json(memory.List(User(ctx), DateTimeOffset.UtcNow)
                    .Select(m => new AgentMemoryView(m.Id, m.Text, m.CreatedAt, m.ExpiresAt)), Json))
                .Produces<IReadOnlyList<AgentMemoryView>>().Operation("memoriaListar", "O que o agente lembra deste operador");

            group.MapDelete("/memoria/{id}", async (string id, HttpContext ctx, IAntiforgery antiforgery, IAgentMemory memory) =>
            {
                if (await Antiforgery(ctx, antiforgery, o) is { } bad) return bad;
                var ok = memory.Forget(User(ctx), id);
                AiKit.Core.AiKitTelemetry.AgentMemory.Add(1, new System.Diagnostics.TagList { { "op", "apagar" }, { "outcome", ok ? "ok" : "recusado" } });
                return ok ? Results.Json(new OkResponse(true), Json) : ApiProblems.Problem(404, ApiErrors.NotFound, "Lembrança não encontrada.", ("ok", false));
            }).WithAntiforgeryToken(o.ValidateAntiforgery).Produces<OkResponse>().Fails(404).Operation("memoriaApagar", "Apaga uma lembrança");

            group.MapDelete("/memoria", async (HttpContext ctx, IAntiforgery antiforgery, IAgentMemory memory) =>
            {
                if (await Antiforgery(ctx, antiforgery, o) is { } bad) return bad;
                var n = memory.ForgetAll(User(ctx));
                AiKit.Core.AiKitTelemetry.AgentMemory.Add(1, new System.Diagnostics.TagList { { "op", "esquecer_tudo" }, { "outcome", "ok" } });
                return Results.Json(new AgentMemoryCleared(true, n), Json);
            }).WithAntiforgeryToken(o.ValidateAntiforgery).Produces<AgentMemoryCleared>().Operation("memoriaApagarTudo", "Apaga tudo o que o agente lembra deste operador");
        }

        return app;
    }

    /// <summary>
    /// Grupo de rotas do agente com a mesma proteção (para pacotes que acrescentam rotas, como o AiKit.Agents.Framework):
    /// política do sistema ou, sem política, só a própria máquina.
    /// </summary>
    public static RouteGroupBuilder ProtectedGroup(IEndpointRouteBuilder app, AgentOptions o) =>
        app.MapGroup(o.RoutePrefix).WithTags("Agente")
            .Protect(o.Policy, "Agente sem política de acesso: só abre na própria máquina. Configure AiKit:Agents:Policy.");

    /// <summary>Confere o token antiforgery (null = ok; senão, a resposta de erro).</summary>
    public static Task<IResult?> CheckAntiforgeryAsync(HttpContext ctx, IAntiforgery antiforgery, AgentOptions o) => Antiforgery(ctx, antiforgery, o);

    /// <summary>Quem está operando (o mesmo critério das propostas).</summary>
    public static string OperatorOf(HttpContext ctx) => User(ctx);

    private static async Task<IResult?> Antiforgery(HttpContext ctx, IAntiforgery antiforgery, AgentOptions o)
    {
        if (!o.ValidateAntiforgery) return null;
        try { await antiforgery.ValidateRequestAsync(ctx); return null; }
        catch (AntiforgeryValidationException) { return ApiProblems.Problem(400, ApiErrors.Session, "Sessão expirada. Recarregue a página."); }
    }

    /// <summary>Quem pede e quem aprova precisa ser a mesma pessoa. Sem login (só localhost), "localhost".</summary>
    private static string User(HttpContext ctx) =>
        ctx.User.Identity is { IsAuthenticated: true, Name: { Length: > 0 } name } ? name : "localhost";
}
