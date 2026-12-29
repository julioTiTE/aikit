using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;

namespace AiKit.AspNetCore;

/// <summary>Quem pode chamar uma rota do kit.</summary>
public enum ApiAccess
{
    /// <summary>Política de autorização do sistema.</summary>
    Policy,
    /// <summary>Sem política configurada: só a própria máquina.</summary>
    LocalOnly,
    /// <summary>O sistema decide no código (ex.: IAssistantAccess).</summary>
    System,
    /// <summary>Aberta (ex.: sonda de saúde, laboratório).</summary>
    Open,
}

/// <summary>Marca uma rota do kit: entra no contrato OpenAPI (AiKit.OpenApi) e tem os erros padronizados.</summary>
public sealed record ApiAccessMetadata(ApiAccess Access);

/// <summary>A rota confere o token antifalsificação (cabeçalho e cookie, obtidos em GET /config).</summary>
public sealed record ApiAntiforgeryMetadata;

/// <summary>Nome da operação no contrato: vira o nome do método no cliente gerado. Não muda depois de publicado.</summary>
public sealed record ApiOperationMetadata(string Id);

public static class ApiContract
{
    /// <summary>
    /// Protege um grupo de rotas: a política do sistema ou, sem política, só a própria máquina. A regra é uma só para
    /// agentes, revisor, grafo, Studio e contrato.
    /// </summary>
    /// <param name="refusal">O que responder a quem chama de fora sem política configurada.</param>
    public static RouteGroupBuilder Protect(this RouteGroupBuilder group, string? policy, string refusal)
    {
        if (!string.IsNullOrWhiteSpace(policy))
        {
            group.RequireAuthorization(policy);
            group.WithAccess(ApiAccess.Policy).Fails(401);
        }
        else
        {
            group.AddEndpointFilter(async (ctx, next) => ClientKeys.IsLocal(ctx.HttpContext)
                ? await next(ctx)
                : ApiProblems.Problem(403, ApiErrors.LocalOnly, refusal));
            group.WithAccess(ApiAccess.LocalOnly);
        }
        return group.Fails(403);
    }

    /// <summary>Põe a rota no contrato dizendo quem pode chamar. SÓ DOCUMENTA: quem protege é Protect ou RequireAuthorization.</summary>
    public static T WithAccess<T>(this T builder, ApiAccess access) where T : IEndpointConventionBuilder =>
        builder.WithMetadata(new ApiAccessMetadata(access));

    /// <summary>Nome (para o cliente gerado) e resumo da rota no contrato.</summary>
    public static T Operation<T>(this T builder, string id, string summary, string? description = null) where T : IEndpointConventionBuilder
    {
        builder.WithMetadata(new ApiOperationMetadata(id)).WithSummary(summary);
        return description is null ? builder : builder.WithDescription(description);
    }

    /// <summary>Os erros que a rota devolve, todos no formato <see cref="ApiProblem"/>.</summary>
    public static T Fails<T>(this T builder, params int[] statuses) where T : IEndpointConventionBuilder
    {
        foreach (var s in statuses)
            builder.WithMetadata(new ProducesResponseTypeMetadata(s, typeof(ApiProblem), [ApiProblems.ContentType]));
        return builder;
    }

    /// <summary>Documenta que a rota confere o token antifalsificação (400 "sessao_expirada" sem ele).</summary>
    public static T WithAntiforgeryToken<T>(this T builder, bool validated = true) where T : IEndpointConventionBuilder =>
        validated ? builder.WithMetadata(new ApiAntiforgeryMetadata()).Fails(400) : builder;

    /// <summary>Resposta em Server-Sent Events: "event: tipo", "data: JSON".</summary>
    public static T ProducesEvents<T>(this T builder) where T : IEndpointConventionBuilder =>
        builder.WithMetadata(new ProducesResponseTypeMetadata(200, typeof(string), ["text/event-stream"]));
}
