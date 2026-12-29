using System.Text.Json;
using AiKit.AspNetCore;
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

    public sealed record StartBody(Dictionary<string, string>? Dados = null);

    public static IEndpointRouteBuilder MapAiKitAgentFlows(this IEndpointRouteBuilder app)
    {
        var flows = app.ServiceProvider.GetRequiredService<IOptions<AgentFlowOptions>>().Value;
        var o = app.ServiceProvider.GetRequiredService<IOptions<AgentOptions>>().Value;
        if (!flows.Enabled || !o.Enabled) return app;

        var group = AgentEndpoints.ProtectedGroup(app, o).MapGroup("/fluxos").WithTags("Fluxos");

        // Os fluxos que existem e as pausas esperando este operador
        group.MapGet("/", (HttpContext ctx, AgentFlowHost host) => Results.Json(new FlowListResponse(
            [.. host.Flows.Select(f => new FlowInfo(f.Name, f.Description, f.Inputs))],
            [.. host.Pending(AgentEndpoints.OperatorOf(ctx))],
            flows.ApprovalHours), Json))
            .Produces<FlowListResponse>().Operation("fluxosListar", "Fluxos que existem e pausas esperando este operador");

        group.MapPost("/{nome}", async (string nome, StartBody body, HttpContext ctx, IAntiforgery antiforgery, AgentFlowHost host) =>
        {
            if (await AgentEndpoints.CheckAntiforgeryAsync(ctx, antiforgery, o) is { } bad) return bad;
            var r = await host.StartAsync(nome, AgentEndpoints.OperatorOf(ctx), body.Dados ?? [], ctx.RequestAborted);
            return r.Status == "invalido" ? ApiProblems.Problem(400, ApiErrors.Invalid, r.Message, ("message", r.Message)) : Results.Json(r, Json);
        }).WithAntiforgeryToken(o.ValidateAntiforgery).Produces<FlowStatus>().Fails(400)
          .Operation("fluxoIniciar", "Inicia um fluxo com aprovação", "Vai até a primeira pausa: \"aguardando\", com a aprovação pendente em \"pending\".");

        group.MapPost("/{id}/aprovar", (string id, HttpContext ctx, IAntiforgery antiforgery, AgentFlowHost host) => Decide(id, true, ctx, antiforgery, host, o))
            .WithAntiforgeryToken(o.ValidateAntiforgery).Produces<FlowStatus>().Fails(409).Operation("fluxoAprovar", "Aprova a pausa e segue o fluxo");
        group.MapPost("/{id}/recusar", (string id, HttpContext ctx, IAntiforgery antiforgery, AgentFlowHost host) => Decide(id, false, ctx, antiforgery, host, o))
            .WithAntiforgeryToken(o.ValidateAntiforgery).Produces<FlowStatus>().Fails(409).Operation("fluxoRecusar", "Recusa a pausa e encerra o fluxo");
        return app;
    }

    private static async Task<IResult> Decide(string id, bool approve, HttpContext ctx, IAntiforgery antiforgery, AgentFlowHost host, AgentOptions o)
    {
        if (await AgentEndpoints.CheckAntiforgeryAsync(ctx, antiforgery, o) is { } bad) return bad;
        var r = await host.DecideAsync(id, AgentEndpoints.OperatorOf(ctx), approve, ctx.RequestAborted);
        return r.Status == "invalido" ? ApiProblems.Problem(409, ApiErrors.Conflict, r.Message, ("message", r.Message)) : Results.Json(r, Json);
    }
}
