using System.Data.Common;
using AiKit.Core.Governance;
using AiKit.Core.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AiKit.AspNetCore;

/// <summary>
/// Códigos de erro das rotas HTTP do kit (campo "codigo"). É por eles que um programa decide o que fazer: o texto pode
/// mudar, o código não. Cada um está explicado em docs/ERROS.md, para onde o campo "type" aponta.
/// </summary>
public static class ApiErrors
{
    /// <summary>Pedido incompleto, vazio ou que não é o JSON esperado.</summary>
    public const string Invalid = AssistantErrors.Invalid;
    /// <summary>Token antifalsificação ausente ou vencido: buscar outro em /config.</summary>
    public const string Session = "sessao_expirada";
    /// <summary>Sem login ou sem chave válida.</summary>
    public const string Unauthenticated = "nao_autenticado";
    /// <summary>Identificado, mas sem permissão.</summary>
    public const string Forbidden = "sem_permissao";
    /// <summary>Rota sem política configurada: só responde na própria máquina.</summary>
    public const string LocalOnly = "so_local";
    public const string NotFound = "nao_encontrado";
    /// <summary>A proposta (ou pausa) não existe, é de outra pessoa, já foi decidida, venceu ou não pôde ser executada.</summary>
    public const string Conflict = "nao_executado";
    /// <summary>A política de LGPD bloqueou o envio ao modelo.</summary>
    public const string Blocked = AssistantErrors.Blocked;
    /// <summary>Cota de tokens do usuário esgotada.</summary>
    public const string Budget = AssistantErrors.Budget;
    /// <summary>Muitos pedidos em sequência.</summary>
    public const string RateLimit = "muitos_pedidos";
    /// <summary>Servidor de IA, base ou fila fora do ar: pode tentar de novo.</summary>
    public const string Unavailable = AssistantErrors.Unavailable;
    /// <summary>Falha inesperada do sistema.</summary>
    public const string Internal = "interno";

    /// <summary>Código → título fixo (o mesmo para todas as ocorrências, como pede a RFC).</summary>
    public static IReadOnlyDictionary<string, string> Titles { get; } = new Dictionary<string, string>
    {
        [Invalid] = "Pedido inválido",
        [Session] = "Sessão expirada",
        [Unauthenticated] = "Não autenticado",
        [Forbidden] = "Sem permissão",
        [LocalOnly] = "Só na própria máquina",
        [NotFound] = "Não encontrado",
        [Conflict] = "Não executado",
        [Blocked] = "Bloqueado pela LGPD",
        [Budget] = "Cota de tokens esgotada",
        [RateLimit] = "Muitos pedidos",
        [Unavailable] = "Indisponível agora",
        [Internal] = "Falha interna",
    };
}

/// <summary>
/// O corpo de TODO erro das rotas do kit (RFC 9457, que substituiu a RFC 7807; application/problem+json).
/// Alguns erros trazem campos a mais (ex.: "candidatos" no grafo).
/// </summary>
/// <param name="Type">Endereço da explicação do erro.</param>
/// <param name="Title">Título fixo do tipo de erro.</param>
/// <param name="Status">O mesmo número do status HTTP.</param>
/// <param name="Detail">O que aconteceu desta vez, em texto para a pessoa.</param>
/// <param name="Codigo">Código estável do kit, para o programa decidir (ver docs/ERROS.md).</param>
/// <param name="Erro">Igual a "detail". Mantido para as telas anteriores à 0.22; não use em código novo.</param>
public sealed record ApiProblem(string Type, string Title, int Status, string Detail, string Codigo, string Erro);

public static class ApiProblems
{
    public const string ContentType = "application/problem+json";
    public const string TypeBase = "https://github.com/julioTiTE/aikit/blob/main/docs/ERROS.md#";

    /// <summary>Resposta de erro no formato único. <paramref name="extra"/>: campos a mais no corpo.</summary>
    public static IResult Problem(int status, string code, string detail, params (string Name, object? Value)[] extra)
    {
        var fields = new Dictionary<string, object?> { ["codigo"] = code, ["erro"] = detail };
        foreach (var (name, value) in extra) fields[name] = value;
        return Results.Problem(detail, statusCode: status, title: ApiErrors.Titles.GetValueOrDefault(code, "Erro"),
            type: TypeBase + code, extensions: fields);
    }

    /// <summary>
    /// Padroniza também os erros que nascem FORA das rotas: JSON quebrado (400), login (401/403 sem corpo), bloqueio da LGPD
    /// (422), cota (429), servidor de IA ou base fora do ar (503) e falha inesperada (500) nas rotas do kit.
    /// Chame antes de UseAuthentication/UseAuthorization. As outras rotas do sistema não mudam, exceto LGPD e cota.
    /// </summary>
    public static IApplicationBuilder UseAiKitProblems(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        IResult? problem;
        try
        {
            await next(ctx);
            // Alguém parou o pedido só com o número do status: completa o corpo. Resposta com corpo não é tocada.
            problem = !ctx.Response.HasStarted && ctx.Response is { StatusCode: >= 400, ContentLength: null, ContentType: null } && IsKit(ctx)
                ? FromStatus(ctx.Response.StatusCode) : null;
        }
        catch (Exception ex) when (!ctx.Response.HasStarted && !ctx.RequestAborted.IsCancellationRequested && FromException(ex, IsKit(ctx)) is not null)
        {
            problem = FromException(ex, IsKit(ctx));
            // Só o tipo: a mensagem pode ter texto de quem chamou. A falha inesperada vai com a pilha, como o ASP.NET faria.
            var log = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AiKit.Api");
            if (IsUnexpected(ex)) log.LogError(ex, "Falha inesperada numa rota do AiKit");
            else log.LogWarning("Pedido recusado ou sem servidor: {Error}", ex.GetType().Name);
        }
        if (problem is not null && !HttpMethods.IsHead(ctx.Request.Method)) await problem.ExecuteAsync(ctx);
    });

    private static bool IsKit(HttpContext ctx)
    {
        if (ctx.GetEndpoint()?.Metadata.GetMetadata<ApiAccessMetadata>() is not null) return true;
        // Método (405) ou tipo de corpo (415) errado: o ASP.NET troca a rota por uma interna. Vale o endereço pedido.
        return ctx.Response.StatusCode is 405 or 415
            && ctx.RequestServices.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
                .Any(e => e.Metadata.GetMetadata<ApiAccessMetadata>() is not null && e.RoutePattern.RawText is { } route
                    && new TemplateMatcher(TemplateParser.Parse(route), []).TryMatch(ctx.Request.Path, []));
    }

    private static bool IsUnexpected(Exception ex) =>
        ex is not (SensitiveDataBlockedException or TokenBudgetExceededException or BadHttpRequestException
            or HttpRequestException or TimeoutException or DbException);

    private static IResult? FromException(Exception ex, bool kit) => ex switch
    {
        SensitiveDataBlockedException s => Problem(422, ApiErrors.Blocked, s.Message, ("tipos", s.Types)),
        TokenBudgetExceededException t => Problem(429, ApiErrors.Budget, t.Message),
        _ when !kit => null,
        BadHttpRequestException b => FromStatus(b.StatusCode),
        HttpRequestException or TimeoutException => Problem(503, ApiErrors.Unavailable, "Servidor de IA indisponível agora."),
        DbException => Problem(503, ApiErrors.Unavailable, "A base de dados não respondeu. Tente de novo em instantes."),
        OperationCanceledException => null,
        _ => Problem(500, ApiErrors.Internal, "Falha inesperada. Veja o log do servidor."),
    };

    private static IResult FromStatus(int status) => status switch
    {
        401 => Problem(status, ApiErrors.Unauthenticated, "Entre no sistema para usar esta rota."),
        403 => Problem(status, ApiErrors.Forbidden, "Você não tem permissão para usar esta rota."),
        404 => Problem(status, ApiErrors.NotFound, "Não encontrado."),
        405 => Problem(status, ApiErrors.Invalid, "Método HTTP não aceito nesta rota."),
        413 => Problem(status, ApiErrors.Invalid, "O pedido é grande demais."),
        415 => Problem(status, ApiErrors.Invalid, "Envie o corpo como application/json."),
        429 => Problem(status, ApiErrors.RateLimit, "Muitos pedidos em sequência. Aguarde um pouco."),
        502 or 503 or 504 => Problem(status, ApiErrors.Unavailable, "Indisponível agora. Tente de novo em instantes."),
        >= 500 => Problem(status, ApiErrors.Internal, "Falha inesperada. Veja o log do servidor."),
        _ => Problem(status, ApiErrors.Invalid, "O pedido não está no formato esperado."),
    };
}
