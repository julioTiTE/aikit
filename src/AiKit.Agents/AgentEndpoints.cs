using System.Net;
using System.Text.Json;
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

        var group = app.MapGroup(o.RoutePrefix);
        if (o.Policy is { Length: > 0 } policy) group.RequireAuthorization(policy);
        else group.AddEndpointFilter(async (ctx, next) => IsLocal(ctx.HttpContext)
            ? await next(ctx)
            : Results.Json(new { erro = "Agente sem política de acesso: só abre na própria máquina. Configure AiKit:Agents:Policy." }, statusCode: StatusCodes.Status403Forbidden));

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

        return app;
    }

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
