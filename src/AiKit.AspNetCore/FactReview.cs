using AiKit.Core;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiKit.Extract;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.AspNetCore;

/// <summary>Revisão de formulário em segundo plano ("a IA extrai, o código decide").</summary>
public sealed class AiKitReviewOptions
{
    public const string SectionName = "AiKit:Review";

    public bool Enabled { get; set; } = true;
    public string RoutePrefix { get; set; } = "/aikit/revisor";
    /// <summary>Nome da folha → arquivo JSON (relativo à pasta do sistema). Ex.: "acidente": "ia/revisor-acidente.json".</summary>
    public Dictionary<string, string> Sheets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Política de autorização do sistema. Sem política, só responde na própria máquina (localhost).</summary>
    public string? Policy { get; set; }
    /// <summary>Por quanto tempo uma extração fica guardada (o mesmo texto não vai à IA de novo).</summary>
    public int CacheMinutes { get; set; } = 30;
    /// <summary>Abaixo disso (caracteres), o texto ainda não é revisado.</summary>
    public int MinTextLength { get; set; } = 20;
    /// <summary>Exige o token antifalsificação (o widget pega em /config e manda no cabeçalho).</summary>
    public bool ValidateAntiforgery { get; set; } = true;
}

/// <summary>As folhas de extração do sistema. Relê o arquivo quando ele muda (ajustar fatos não exige reiniciar).</summary>
public sealed class ReviewSheets(IOptions<AiKitReviewOptions> options, IHostEnvironment env, ILogger<ReviewSheets> log)
{
    private readonly ConcurrentDictionary<string, (DateTime Stamp, ExtractSchema Schema)> _loaded = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> Names => options.Value.Sheets.Keys;

    /// <summary>Caminho completo do arquivo da folha (para o editor do Studio). null = não configurada.</summary>
    public string? FullPath(string name) =>
        options.Value.Sheets.TryGetValue(name, out var relative) ? Path.GetFullPath(relative, env.ContentRootPath) : null;

    /// <summary>A folha e uma "versão" (muda quando o arquivo muda, para não usar extração velha). null = não existe.</summary>
    public (ExtractSchema Schema, string Version)? Get(string name)
    {
        if (!options.Value.Sheets.TryGetValue(name, out var relative)) return null;
        var path = Path.GetFullPath(relative, env.ContentRootPath);
        if (!File.Exists(path))
        {
            log.LogWarning("Folha de revisão {Sheet} não encontrada: {Path}", name, path);
            return null;
        }
        var stamp = File.GetLastWriteTimeUtc(path);
        if (!_loaded.TryGetValue(name, out var cached) || cached.Stamp != stamp)
        {
            cached = (stamp, ExtractSchema.Load(path));
            _loaded[name] = cached;
        }
        return (cached.Schema, $"{name}@{stamp.Ticks}");
    }
}

public static class FactReviewExtensions
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Revisão em segundo plano. O widget (review.js) manda o texto e os campos enquanto o operador preenche;
    /// a IA só extrai os fatos do TEXTO (guardado por texto), e o código compara com os CAMPOS a cada pedido.
    /// Resultado: mudar um campo atualiza a revisão na hora, sem chamar a IA de novo.
    /// <code>
    /// builder.Services.AddAiKit(builder.Configuration);
    /// builder.Services.AddAiKitReview(builder.Configuration);   // "AiKit:Review": { "Sheets": { "acidente": "ia/revisor-acidente.json" } }
    /// app.MapAiKitReview();
    /// // na página: &lt;script src="/aikit/revisor/review.js"&gt;&lt;/script&gt; e AiKitReview.attach({ sheet: "acidente", ... })
    /// </code>
    /// </summary>
    public static IServiceCollection AddAiKitReview(this IServiceCollection services, IConfiguration configuration, Action<AiKitReviewOptions>? configure = null)
    {
        services.Configure<AiKitReviewOptions>(configuration.GetSection(AiKitReviewOptions.SectionName));
        if (configure is not null) services.Configure(configure);
        services.AddMemoryCache();
        services.AddAntiforgery();
        services.AddAiKitExtract();
        services.TryAddSingleton<AssistantGate>();
        services.TryAddSingleton<IExtractGate>(sp => sp.GetRequiredService<AssistantGate>());
        services.TryAddSingleton<ReviewSheets>();
        services.TryAddSingleton(sp => new SharedWork<ExtractResult>(
            sp.GetRequiredService<IMemoryCache>(),
            TimeSpan.FromMinutes(Math.Max(1, sp.GetRequiredService<IOptions<AiKitReviewOptions>>().Value.CacheMinutes))));
        return services;
    }

    public static IEndpointRouteBuilder MapAiKitReview(this IEndpointRouteBuilder app)
    {
        var o = app.ServiceProvider.GetRequiredService<IOptions<AiKitReviewOptions>>().Value;
        if (!o.Enabled) return app;

        var group = app.MapGroup(o.RoutePrefix).WithTags("Revisor")
            .Protect(o.Policy, "Revisor sem política de acesso: só abre na própria máquina. Configure AiKit:Review:Policy.");

        group.MapGet("/review.js", () => Results.Text(Asset("aikit-review.js"), "text/javascript; charset=utf-8")).ExcludeFromDescription();

        group.MapGet("/config", (HttpContext ctx, IAntiforgery antiforgery, ReviewSheets sheets) =>
        {
            var tokens = antiforgery.GetAndStoreTokens(ctx);
            return Results.Json(new ReviewConfigResponse(tokens.RequestToken, tokens.HeaderName, [.. sheets.Names], o.MinTextLength), Json);
        }).Produces<ReviewConfigResponse>().Operation("revisorConfig", "Folhas de revisão e token antifalsificação");

        group.MapPost("/{sheet}", ReviewAsync).WithAntiforgeryToken(o.ValidateAntiforgery)
            .Produces<ReviewResponse>().Fails(400, 404, 422, 429, 503)
            .Operation("revisorRevisar", "Compara o texto livre com os campos do formulário",
                "A IA só extrai os fatos do texto; quem compara com os campos é o código. Mudar um campo não chama a IA de novo.");
        return app;
    }

    public sealed record ReviewCall(List<ReviewField>? Fields = null, string? Text = null);

    private static async Task<IResult> ReviewAsync(string sheet, ReviewCall body, HttpContext ctx,
        IOptions<AiKitReviewOptions> opts, IAntiforgery antiforgery, ReviewSheets sheets, SharedWork<ExtractResult> work,
        IServiceScopeFactory scopes, ILoggerFactory loggers)
    {
        var o = opts.Value;
        var ct = ctx.RequestAborted;
        if (o.ValidateAntiforgery)
        {
            try { await antiforgery.ValidateRequestAsync(ctx); }
            catch (AntiforgeryValidationException) { return ApiProblems.Problem(400, ApiErrors.Session, "Sessão expirada. Recarregue a página."); }
        }

        var found = sheets.Get(sheet);
        if (found is null) return ApiProblems.Problem(404, ApiErrors.NotFound, $"Folha de revisão \"{sheet}\" não configurada.");
        var (schema, version) = found.Value;

        var text = body.Text?.Trim() ?? "";
        var fields = body.Fields ?? [];
        if (text.Length < o.MinTextLength)
            return Results.Json(new ReviewResponse([], [], new Dictionary<string, string>(), 0, false, true), Json);

        // A chave é só um resumo (SHA-256) da folha + texto: o texto em si não fica guardado na chave nem no log
        var key = "aikit-review:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version + "\n" + text)));
        var log = loggers.CreateLogger("AiKit.Review");
        try
        {
            var (extracted, cached) = await work.GetAsync(key, async token =>
            {
                // escopo próprio: a extração pode continuar se outro pedido estiver esperando o mesmo texto
                using var scope = scopes.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<Extractor>().ExtractAsync(schema, text, ct: token);
            }, ct);

            AiKitTelemetry.ReviewRequests.Add(1, new System.Diagnostics.TagList { { "sheet", sheet }, { "cached", cached } });
            var findings = FactChecker.Decide(schema, extracted, fields);
            // A mesma extração serve para pré-preencher os campos vazios (o operador confirma no widget)
            var suggestions = Filler.Suggest(schema, extracted.Values, FactChecker.ToForm(fields));
            // Auditoria: quem, qual folha, quanto tempo e quantos pontos. Nunca o texto nem os campos.
            log.LogInformation("Revisão {Sheet} por {User}: {Count} ponto(s), {Ms} ms, cache={Cached}",
                sheet, ctx.User.Identity?.Name ?? "anônimo", findings.Count, extracted.Ms, cached);
            return Results.Json(new ReviewResponse(findings, suggestions, extracted.Simple, extracted.Ms, cached, false), Json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Results.Empty;   // o operador continuou digitando: o navegador cancelou este pedido
        }
        catch (TimeoutException)
        {
            return ApiProblems.Problem(503, ApiErrors.Unavailable, "Servidor de IA ocupado. A revisão tenta de novo na próxima mudança.");
        }
        catch (AiKit.Core.Security.TokenBudgetExceededException ex)
        {
            return ApiProblems.Problem(429, ApiErrors.Budget, ex.Message);
        }
        catch (AiKit.Core.Governance.SensitiveDataBlockedException ex)   // é InvalidOperationException: antes da regra geral
        {
            return ApiProblems.Problem(422, ApiErrors.Blocked, ex.Message, ("tipos", ex.Types));
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            log.LogWarning("Revisão {Sheet}: servidor de IA indisponível ({Error})", sheet, ex.GetType().Name);
            return ApiProblems.Problem(503, ApiErrors.Unavailable, "Servidor de IA indisponível agora.");
        }
    }

    private static string Asset(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("AiKit.AspNetCore." + name)
            ?? throw new InvalidOperationException($"Recurso não encontrado: {name}");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
