using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using AiKit.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace AiKit.OpenApi;

public static class AiKitOpenApiExtensions
{
    /// <summary>Nome interno do documento: não briga com um AddOpenApi() que o sistema já tenha.</summary>
    public const string DocumentName = "aikit";

    private const string Login = "loginDoSistema", Key = "chavePorSistema", Token = "tokenAntifalsificacao", TokenCookie = "cookieAntifalsificacao";

    /// <summary>
    /// Contrato OpenAPI 3.1 das rotas do kit, gerado do código. Só com AiKit:OpenApi:Enabled.
    /// <code>
    /// builder.Services.AddAiKitOpenApi(builder.Configuration);
    /// app.MapAiKitOpenApi();   // /openapi.json e /swagger
    /// </code>
    /// Rotas do próprio sistema entram se tiverem <c>.WithAccess(...)</c> (AiKit.AspNetCore).
    /// </summary>
    public static IServiceCollection AddAiKitOpenApi(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AiKitOpenApiOptions>(configuration.GetSection(AiKitOpenApiOptions.Section));
        if (!configuration.GetValue<bool>(AiKitOpenApiOptions.Section + ":Enabled")) return services;

        services.AddOpenApi(DocumentName, o =>
        {
            o.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
            // Só rotas do kit: o contrato não revela as outras rotas do sistema
            o.ShouldInclude = d => d.ActionDescriptor.EndpointMetadata.OfType<ApiAccessMetadata>().Any();
            o.CreateSchemaReferenceId = SchemaName;
            o.AddSchemaTransformer(Numbers);
            o.AddOperationTransformer(Operation);
            o.AddDocumentTransformer(Document);
        });
        return services;
    }

    /// <summary>Publica o contrato e a tela, com a política configurada ou só para a própria máquina. Desligado: não cria rota.</summary>
    public static WebApplication MapAiKitOpenApi(this WebApplication app)
    {
        var o = app.Services.GetRequiredService<IOptions<AiKitOpenApiOptions>>().Value;
        if (!o.Enabled) return app;

        var group = app.MapGroup("").ExcludeFromDescription()
            .Protect(o.Policy, "Contrato sem política de acesso: só abre na própria máquina. Configure AiKit:OpenApi:Policy.");

        var path = "/" + o.Path.Trim('/');
        group.MapGet(path, async (HttpContext ctx, [FromKeyedServices(DocumentName)] IOpenApiDocumentProvider provider) =>
        {
            var document = await provider.GetOpenApiDocumentAsync(ctx.RequestAborted);
            return Results.Text(await document.SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_1, ctx.RequestAborted), "application/json; charset=utf-8");
        });

        var ui = o.UiPath.Trim('/');
        if (ui.Length == 0) return app;
        var screen = ((IApplicationBuilder)app).New();
        screen.UseSwaggerUI(s =>
        {
            s.RoutePrefix = ui;
            s.DocumentTitle = o.Title + " · contrato";
            s.SwaggerEndpoint("../" + path.TrimStart('/'), o.Title);   // relativo: vale também atrás de um PathBase
        });
        var pipeline = screen.Build();
        async Task<IResult> Screen(HttpContext ctx)
        {
            ctx.SetEndpoint(null);   // a proteção já rodou; o servidor de arquivos da tela não atende com rota escolhida
            await pipeline(ctx);
            return Results.Empty;
        }
        group.MapGet($"/{ui}", (Delegate)Screen);
        group.MapGet($"/{ui}/{{**arquivo}}", (Delegate)Screen);
        return app;
    }

    // ───────────────────────── o que o gerador do .NET não sabe sozinho ─────────────────────────

    /// <summary>
    /// Nome do tipo no contrato (vira o nome da classe no cliente gerado). Tipo dentro de "XyzEndpoints" ganha o prefixo:
    /// AssistantEndpoints.AskRequest → AssistantAskRequest, para não colidir com o AskRequest do sistema.
    /// </summary>
    private static string? SchemaName(JsonTypeInfo type)
    {
        var id = OpenApiOptions.CreateDefaultSchemaReferenceId(type);
        const string suffix = "Endpoints";
        return id is not null && type.Type.DeclaringType is { } d && d.Name.EndsWith(suffix, StringComparison.Ordinal) ? d.Name[..^suffix.Length] + id : id;
    }

    /// <summary>Número é número. O .NET também aceita "12" (texto) na entrada e o esquema diria "integer ou string", o que estraga o cliente.</summary>
    private static Task Numbers(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken ct)
    {
        if (schema.Type is { } t && (t & (JsonSchemaType.Integer | JsonSchemaType.Number)) != 0 && (t & JsonSchemaType.String) != 0)
        {
            schema.Type = t & ~JsonSchemaType.String;
            schema.Pattern = null;
        }
        return Task.CompletedTask;
    }

    private static Task Operation(OpenApiOperation op, OpenApiOperationTransformerContext context, CancellationToken ct)
    {
        var metadata = context.Description.ActionDescriptor.EndpointMetadata;
        if (metadata.OfType<ApiOperationMetadata>().LastOrDefault() is { } name) op.OperationId = name.Id;

        if (op.Responses is { } responses)   // em ordem: 200, 400, 403…
        {
            var ordered = new OpenApiResponses();
            foreach (var r in responses.OrderBy(r => r.Key, StringComparer.Ordinal)) ordered.Add(r.Key, r.Value);
            op.Responses = ordered;
        }

        var access = metadata.OfType<ApiAccessMetadata>().Last().Access;
        var requirement = new OpenApiSecurityRequirement();
        if (access is ApiAccess.Policy) requirement[Ref(Login, context.Document)] = [];
        if (metadata.OfType<ApiAntiforgeryMetadata>().Any())
        {
            requirement[Ref(Token, context.Document)] = [];
            requirement[Ref(TokenCookie, context.Document)] = [];
        }
        op.Security = [requirement];   // vazio ({}) = não pede credencial

        var (tag, text) = access switch
        {
            ApiAccess.Policy => ("politica", "**Acesso:** política de autorização do sistema."),
            ApiAccess.LocalOnly => ("so-local", "**Acesso:** sem política configurada, só responde na própria máquina (403 `so_local` de fora)."),
            ApiAccess.System => ("sistema", "**Acesso:** o sistema decide quem pode usar."),
            _ => ("aberto", "**Acesso:** aberto."),
        };
        op.Extensions ??= new Dictionary<string, IOpenApiExtension>();
        op.Extensions["x-aikit-acesso"] = new JsonNodeExtension(JsonValue.Create(tag)!);
        op.Description = string.IsNullOrWhiteSpace(op.Description) ? text : op.Description + "\n\n" + text;
        return Task.CompletedTask;
    }

    private static OpenApiSecuritySchemeReference Ref(string id, OpenApiDocument? document) => new(id, document);

    private static Task Document(OpenApiDocument doc, OpenApiDocumentTransformerContext context, CancellationToken ct)
    {
        var o = context.ApplicationServices.GetRequiredService<IOptions<AiKitOpenApiOptions>>().Value;
        var antiforgery = context.ApplicationServices.GetService<IOptions<AntiforgeryOptions>>()?.Value;

        doc.Info = new OpenApiInfo
        {
            Title = o.Title,
            Version = typeof(AiKitOpenApiExtensions).Assembly.GetName().Version?.ToString(3) ?? "0",
            Description = "Rotas HTTP do AiKit, geradas do código. **Erros:** sempre `application/problem+json`; decida pelo campo `codigo`, " +
                          "nunca pelo texto. **Fora daqui:** gRPC (contrato em `aikit.proto`) e MCP (o protocolo já descreve as ferramentas).",
        };
        doc.Servers = [];   // o endereço muda por ambiente: quem gera o cliente informa

        doc.Components ??= new OpenApiComponents();
        doc.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
        {
            [Login] = o.Login.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
                ? new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Token do login do sistema. A política de autorização de cada rota decide o que ele pode." }
                : new OpenApiSecurityScheme { Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Cookie, Name = o.CookieName, Description = "Cookie do login do sistema. A política de autorização de cada rota decide o que ele pode." },
            [Token] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Header, Name = antiforgery?.HeaderName ?? "RequestVerificationToken",
                Description = "Token antifalsificação: vem em GET …/config e vai neste cabeçalho, junto com o cookie que a mesma resposta gravou.",
            },
            [TokenCookie] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Cookie, Name = antiforgery?.Cookie.Name ?? ".AspNetCore.Antiforgery",
                Description = "Cookie gravado por GET …/config. O nome termina com um código que muda por sistema: guarde e devolva os cookies da resposta.",
            },
            [Key] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http, Scheme = "bearer",
                Description = "Chave por sistema (AiKit:Mcp:Keys e AiKit:Grpc:Keys, mínimo de 24 caracteres). Vale para o MCP e o gRPC, que não estão neste contrato; as rotas HTTP daqui não a aceitam.",
            },
        };
        return Task.CompletedTask;
    }
}
