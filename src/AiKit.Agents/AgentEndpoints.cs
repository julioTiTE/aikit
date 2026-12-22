using System.Net;
using System.Text.Json;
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

    public sealed record RunBody(string? Message, List<AgentTurn>? History);

    public static IEndpointRouteBuilder MapAiKitAgents(this IEndpointRouteBuilder app)
    {
        var o = app.ServiceProvider.GetRequiredService<IOptions<AgentOptions>>().Value;
        if (!o.Enabled) return app;

        var group = ProtectedGroup(app, o);

        group.MapGet("/config", (HttpContext ctx, IAntiforgery antiforgery, SemanticRouter router, IServiceProvider sp) =>
        {
            var tokens = antiforgery.GetAndStoreTokens(ctx);
            return Results.Json(new
            {
                token = tokens.RequestToken,
                header = tokens.HeaderName,
                router = router.Enabled,
                routes = o.Routes.Select(r => new { r.Name, r.Description, r.Tools }),
                actions = sp.GetServices<IAgentActionSet>().SelectMany(s => s.Actions).Select(a => new { a.Name, a.Function.Description }),
                approvalMinutes = o.ApprovalMinutes,
                memory = o.Memory.Enabled ? new { days = o.Memory.Days, maxItems = o.Memory.MaxItems } : null,
            }, Json);
        });

        group.MapPost("/run", async (RunBody body, HttpContext ctx, IAntiforgery antiforgery, IServiceProvider sp) =>
        {
            if (await Antiforgery(ctx, antiforgery, o) is { } bad) return bad;
            if (sp.GetService<IChatClient>() is null)
                return Results.Json(new { erro = "Este sistema não registrou um modelo (AddAiKit)." }, statusCode: 503);
            if (string.IsNullOrWhiteSpace(body.Message)) return Results.Json(new { erro = "Escreva o pedido." }, statusCode: 400);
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
                return Results.Json(new { erro = ex.Message }, Json, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException)
            {
                return Results.Json(new { erro = "Servidor de IA indisponível agora." }, statusCode: 503);
            }
        });

        group.MapGet("/pending", (HttpContext ctx, AgentRunner runner) => Results.Json(runner.Pending(User(ctx)), Json));

        group.MapPost("/approve/{id}", async (string id, HttpContext ctx, IAntiforgery antiforgery, AgentRunner runner) =>
        {
            if (await Antiforgery(ctx, antiforgery, o) is { } bad) return bad;
            var r = await runner.ApproveAsync(id, User(ctx), ctx.RequestAborted);
            return Results.Json(r, Json, statusCode: r.Ok ? 200 : 409);
        });

        group.MapPost("/reject/{id}", async (string id, HttpContext ctx, IAntiforgery antiforgery, AgentRunner runner) =>
        {
            if (await Antiforgery(ctx, antiforgery, o) is { } bad) return bad;
            return runner.Reject(id, User(ctx))
                ? Results.Json(new { ok = true }, Json)
                : Results.Json(new { ok = false, erro = "Proposta não encontrada, já decidida ou vencida." }, Json, statusCode: 409);
        });

        // Memória: o operador vê e apaga o que é DELE (direito ao esquecimento). Desligada: 404.
        if (o.Memory.Enabled)
        {
            group.MapGet("/memoria", (HttpContext ctx, IAgentMemory memory) =>
                Results.Json(memory.List(User(ctx), DateTimeOffset.UtcNow)
                    .Select(m => new { m.Id, texto = m.Text, criada = m.CreatedAt, vence = m.ExpiresAt }), Json));

            group.MapDelete("/memoria/{id}", async (string id, HttpContext ctx, IAntiforgery antiforgery, IAgentMemory memory) =>
            {
                if (await Antiforgery(ctx, antiforgery, o) is { } bad) return bad;
                var ok = memory.Forget(User(ctx), id);
                AiKit.Core.AiKitTelemetry.AgentMemory.Add(1, new System.Diagnostics.TagList { { "op", "apagar" }, { "outcome", ok ? "ok" : "recusado" } });
                return ok ? Results.Json(new { ok = true }, Json) : Results.Json(new { ok = false, erro = "Lembrança não encontrada." }, Json, statusCode: 404);
            });

            group.MapDelete("/memoria", async (HttpContext ctx, IAntiforgery antiforgery, IAgentMemory memory) =>
            {
                if (await Antiforgery(ctx, antiforgery, o) is { } bad) return bad;
                var n = memory.ForgetAll(User(ctx));
                AiKit.Core.AiKitTelemetry.AgentMemory.Add(1, new System.Diagnostics.TagList { { "op", "esquecer_tudo" }, { "outcome", "ok" } });
                return Results.Json(new { ok = true, apagadas = n }, Json);
            });
        }

        return app;
    }

    /// <summary>
    /// Grupo de rotas do agente com a mesma proteção (para pacotes que acrescentam rotas, como o AiKit.Agents.Framework):
    /// política do sistema ou, sem política, só a própria máquina.
    /// </summary>
    public static RouteGroupBuilder ProtectedGroup(IEndpointRouteBuilder app, AgentOptions o)
    {
        var group = app.MapGroup(o.RoutePrefix);
        if (o.Policy is { Length: > 0 } policy) group.RequireAuthorization(policy);
        else group.AddEndpointFilter(async (ctx, next) => IsLocal(ctx.HttpContext)
            ? await next(ctx)
            : Results.Json(new { erro = "Agente sem política de acesso: só abre na própria máquina. Configure AiKit:Agents:Policy." }, statusCode: StatusCodes.Status403Forbidden));
        return group;
    }

    /// <summary>Confere o token antiforgery (null = ok; senão, a resposta de erro).</summary>
    public static Task<IResult?> CheckAntiforgeryAsync(HttpContext ctx, IAntiforgery antiforgery, AgentOptions o) => Antiforgery(ctx, antiforgery, o);

    /// <summary>Quem está operando (o mesmo critério das propostas).</summary>
    public static string OperatorOf(HttpContext ctx) => User(ctx);

    private static async Task<IResult?> Antiforgery(HttpContext ctx, IAntiforgery antiforgery, AgentOptions o)
    {
        if (!o.ValidateAntiforgery) return null;
        try { await antiforgery.ValidateRequestAsync(ctx); return null; }
        catch (AntiforgeryValidationException) { return Results.Json(new { erro = "Sessão expirada. Recarregue a página." }, statusCode: 400); }
    }

    /// <summary>Quem pede e quem aprova precisa ser a mesma pessoa. Sem login (só localhost), "localhost".</summary>
    private static string User(HttpContext ctx) =>
        ctx.User.Identity is { IsAuthenticated: true, Name: { Length: > 0 } name } ? name : "localhost";

    private static bool IsLocal(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip)
        && !ctx.Request.Headers.ContainsKey("X-Forwarded-For");
}
