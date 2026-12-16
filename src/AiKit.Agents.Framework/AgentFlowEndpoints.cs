using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AiKit.Agents.Framework;

public static class AgentFlowEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Fluxos duráveis com aprovação humana (Microsoft Agent Framework). Desligado por padrão: AiKit:Agents:Flows:Enabled.
    /// <code>
    /// builder.Services.AddAiKitAgentFlows(builder.Configuration, MeusFluxos.Todos);
    /// app.MapAiKitAgentFlows();   // /aikit/agente/fluxos (mesma proteção do agente)
    /// </code>
    /// </summary>
    public static IServiceCollection AddAiKitAgentFlows(this IServiceCollection services, IConfiguration configuration, params AgentFlow[] flows)
    {
        services.Configure<AgentFlowOptions>(configuration.GetSection(AgentFlowOptions.SectionName));
        foreach (var f in flows) services.AddSingleton(f);
        services.TryAddSingleton<AgentFlowHost>();
        return services;
    }

    public sealed record StartBody(Dictionary<string, string>? Dados);

    public static IEndpointRouteBuilder MapAiKitAgentFlows(this IEndpointRouteBuilder app)
    {
        var flows = app.ServiceProvider.GetRequiredService<IOptions<AgentFlowOptions>>().Value;
        var o = app.ServiceProvider.GetRequiredService<IOptions<AgentOptions>>().Value;
        if (!flows.Enabled || !o.Enabled) return app;

        var group = AgentEndpoints.ProtectedGroup(app, o).MapGroup("/fluxos");

        // Os fluxos que existem e as pausas esperando este operador
        group.MapGet("/", (HttpContext ctx, AgentFlowHost host) => Results.Json(new
        {
            fluxos = host.Flows.Select(f => new { f.Name, f.Description, f.Inputs }),
            pendentes = host.Pending(AgentEndpoints.OperatorOf(ctx)),
            horas = flows.ApprovalHours,
        }, Json));

        group.MapPost("/{nome}", async (string nome, StartBody body, HttpContext ctx, IAntiforgery antiforgery, AgentFlowHost host) =>
        {
            if (await AgentEndpoints.CheckAntiforgeryAsync(ctx, antiforgery, o) is { } bad) return bad;
            var r = await host.StartAsync(nome, AgentEndpoints.OperatorOf(ctx), body.Dados ?? [], ctx.RequestAborted);
            return Results.Json(r, Json, statusCode: r.Status == "invalido" ? 400 : 200);
        });

        group.MapPost("/{id}/aprovar", (string id, HttpContext ctx, IAntiforgery antiforgery, AgentFlowHost host) => Decide(id, true, ctx, antiforgery, host, o));
        group.MapPost("/{id}/recusar", (string id, HttpContext ctx, IAntiforgery antiforgery, AgentFlowHost host) => Decide(id, false, ctx, antiforgery, host, o));
        return app;
    }

    private static async Task<IResult> Decide(string id, bool approve, HttpContext ctx, IAntiforgery antiforgery, AgentFlowHost host, AgentOptions o)
    {
        if (await AgentEndpoints.CheckAntiforgeryAsync(ctx, antiforgery, o) is { } bad) return bad;
        var r = await host.DecideAsync(id, AgentEndpoints.OperatorOf(ctx), approve, ctx.RequestAborted);
        return Results.Json(r, Json, statusCode: r.Status == "invalido" ? 409 : 200);
    }
}
