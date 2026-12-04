using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using AiKit.AspNetCore;
using AiKit.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.Studio;

/// <summary>
/// AiKit Studio: o painel de quem administra e melhora a IA de um sistema.
///   builder.Services.AddAiKitStudio(builder.Configuration);
///   app.MapAiKitStudio();          // /aikit/studio
/// Tudo é opcional: cada aba mostra o que o sistema registrou (assistente, ferramentas, chat, evals).
/// </summary>
public static class StudioEndpoints
{
    private static readonly HttpClient Probe = new() { Timeout = TimeSpan.FromSeconds(4) };
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static IServiceCollection AddAiKitStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<StudioOptions>(configuration.GetSection(StudioOptions.Section));
        return services;
    }

    public static IEndpointRouteBuilder MapAiKitStudio(this IEndpointRouteBuilder app)
    {
        var o = app.ServiceProvider.GetRequiredService<IOptions<StudioOptions>>().Value;
        if (!o.Enabled) return app;

        var prefix = "/" + o.RoutePrefix.Trim('/');
        var group = app.MapGroup(prefix);
        if (!string.IsNullOrWhiteSpace(o.Policy))
            group.RequireAuthorization(o.Policy);
        else
            group.AddEndpointFilter(async (ctx, next) => IsLocal(ctx.HttpContext)
                ? await next(ctx)
                : Results.Json(new { erro = "O Studio sem política (AiKit:Studio:Policy) só abre na própria máquina." },
                    statusCode: StatusCodes.Status403Forbidden));

        // ---------------- tela (embutida no pacote) ----------------
        group.MapGet("/", (HttpContext http) => Page(http.Request.PathBase + prefix + "/"));
        group.MapGet("/assets/{file}", (string file, HttpContext http) =>
        {
            // As bibliotecas embutidas (lib-*) são grandes e só mudam com a versão do pacote: o navegador guarda por 1 dia
            if (file.StartsWith("lib-", StringComparison.Ordinal))
                http.Response.Headers.CacheControl = "public, max-age=86400";
            return Asset(file);
        });

        // ---------------- API ----------------
        group.MapGet("/api/info", Info);
        group.MapGet("/api/health", HealthAsync);
        group.MapGet("/api/assistant", AssistantAsync);
        group.MapGet("/api/tools", Tools);
        group.MapPost("/api/tools/{name}", RunToolAsync);
        group.MapGet("/api/review/example", () => Asset("review-example.json"));
        group.MapPost("/api/review", ReviewAsync);
        group.MapGet("/api/evals", (IOptions<StudioOptions> so, IHostEnvironment env) =>
        {
            var folder = so.Value.EvalResultsFolder;
            if (!string.IsNullOrWhiteSpace(folder) && !Path.IsPathRooted(folder))
                folder = Path.Combine(env.ContentRootPath, folder);
            return Results.Ok(new { folder = so.Value.EvalResultsFolder, runs = StudioEvals.Read(folder) });
        });

        return app;
    }

    // ============================== tela ==============================
    /// <summary>A página aponta seus arquivos e a API pelo endereço real do Studio (que cada sistema pode mudar).</summary>
    private static IResult Page(string baseHref)
    {
        using var stream = typeof(StudioEndpoints).Assembly.GetManifestResourceStream("AiKit.Studio.Assets.studio.html");
        if (stream is null) return Results.NotFound();
        using var reader = new StreamReader(stream);
        var html = reader.ReadToEnd().Replace("%BASE%", WebUtility.HtmlEncode(baseHref));
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static IResult Asset(string file)
    {
        if (file.Contains('/') || file.Contains('\\') || file.Contains("..")) return Results.NotFound();
        var stream = typeof(StudioEndpoints).Assembly.GetManifestResourceStream($"AiKit.Studio.Assets.{file}");
        if (stream is null) return Results.NotFound();
        var type = Path.GetExtension(file) switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            _ => "application/octet-stream",
        };
        return Results.Stream(stream, type);
    }

    // ============================== visão geral ==============================
    private static IResult Info(IServiceProvider sp, IOptions<StudioOptions> so, IHostEnvironment env)
    {
        var kit = sp.GetService<IOptions<AiKitOptions>>()?.Value;
        var version = typeof(StudioEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0];
        return Results.Ok(new
        {
            system = so.Value.SystemName,
            version,
            environment = env.EnvironmentName,
            chat = kit is null ? null : new { provider = kit.Chat.Provider.ToString(), model = kit.Chat.Model, local = kit.Chat.Provider == AiProvider.Ollama },
            embeddings = kit is null ? null : new { provider = kit.Embeddings.Provider.ToString(), model = kit.Embeddings.Model },
            pii = kit?.Pii.Policy.ToString(),
            modules = new
            {
                chat = Has<IChatClient>(sp),
                assistant = Has<AssistantEngine>(sp),
                reviewer = Has<IChatClient>(sp),
                tools = sp.GetServices<IAssistantToolset>().Any(),
                mcp = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "AiKit.Mcp"),
            },
        });
    }

    /// <summary>O servidor de IA está no ar? Para Ollama (ou o AiKit.Gateway) lista os modelos instalados.</summary>
    private static async Task<IResult> HealthAsync(IServiceProvider sp, CancellationToken ct)
    {
        var chat = sp.GetService<IOptions<AiKitOptions>>()?.Value.Chat;
        if (chat is null) return Results.Ok(new { ok = (bool?)null, note = "AddAiKit não foi chamado neste sistema." });
        if (chat.Provider != AiProvider.Ollama)
            return Results.Ok(new { ok = (bool?)null, note = "Provedor externo: o Studio não testa a conexão." });

        var endpoint = (chat.Endpoint ?? "http://localhost:11434").TrimEnd('/');
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, endpoint + "/api/tags");
            if (!string.IsNullOrWhiteSpace(chat.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", chat.ApiKey);
            using var res = await Probe.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                return Results.Ok(new { ok = false, ms = sw.ElapsedMilliseconds, note = $"O servidor de IA respondeu {(int)res.StatusCode}." });

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var models = doc.RootElement.TryGetProperty("models", out var m) && m.ValueKind == JsonValueKind.Array
                ? m.EnumerateArray().Select(x => x.TryGetProperty("name", out var n) ? n.GetString() : null).Where(n => n is not null).ToList()
                : [];
            return Results.Ok(new { ok = true, ms = sw.ElapsedMilliseconds, models, hasModel = models.Any(n => n == chat.Model || n!.StartsWith(chat.Model + ":")) });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Não mostra o endereço do servidor na tela: só se respondeu ou não
            return Results.Ok(new { ok = false, ms = sw.ElapsedMilliseconds, note = "O servidor de IA não respondeu." });
        }
    }

    /// <summary>Status do assistente (base, cache, última sincronização) e resumo do 👍/👎, se o sistema usa o widget.</summary>
    private static async Task<IResult> AssistantAsync(IServiceProvider sp, CancellationToken ct)
    {
        if (!Has<AssistantEngine>(sp)) return Results.Ok(new { registered = false });

        AssistantStatus status;
        try
        {
            status = await sp.GetRequiredService<AssistantEngine>().StatusAsync(testChat: false, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            return Results.Ok(new { registered = true, error = "O assistente está registrado, mas não respondeu: " + ex.GetType().Name });
        }
        var sink = sp.GetService<IAssistantFeedbackSink>();
        var feedback = sink is null ? [] : await sink.ListAsync(200, ct);
        return Results.Ok(new
        {
            registered = true,
            status,
            feedback = new
            {
                total = feedback.Count,
                helpful = feedback.Count(f => f.Helpful),
                notHelpful = feedback.Count(f => !f.Helpful),
                // Pergunta e comentário já foram gravados mascarados (LGPD); a resposta não aparece aqui
                recentNegative = feedback.Where(f => !f.Helpful).OrderByDescending(f => f.When).Take(10)
                    .Select(f => new { f.When, f.Stage, f.Question, f.Comment }),
            },
        });
    }

    // ============================== ferramentas ==============================
    private static IResult Tools(IServiceProvider sp) =>
        Results.Ok(sp.GetServices<IAssistantToolset>()
            .SelectMany(t => t.CreateTools())
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .Select(f => new { name = f.Name, description = f.Description, schema = f.JsonSchema }));

    private static async Task<IResult> RunToolAsync(string name, JsonElement? args, IServiceProvider sp,
        HttpContext http, ILoggerFactory loggers, CancellationToken ct)
    {
        var function = sp.GetServices<IAssistantToolset>().SelectMany(t => t.CreateTools())
            .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
        if (function is null) return Results.NotFound(new { erro = $"Ferramenta \"{name}\" não registrada." });

        var values = new Dictionary<string, object?>();
        if (args is { ValueKind: JsonValueKind.Object } a)
            foreach (var p in a.EnumerateObject()) values[p.Name] = p.Value;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var sw = Stopwatch.StartNew();
        var log = loggers.CreateLogger("AiKit.Studio");
        try
        {
            var result = await function.InvokeAsync(new AIFunctionArguments(values) { Services = sp }, timeout.Token);
            // Auditoria sem os argumentos (podem ter dado pessoal)
            log.LogInformation("Studio: {User} rodou a ferramenta {Tool} em {Ms} ms", User(http), function.Name, sw.ElapsedMilliseconds);
            return Results.Ok(new { ok = true, ms = sw.ElapsedMilliseconds, result = AssistantTools.ResultText(result) });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Studio: a ferramenta {Tool} falhou", function.Name);
            return Results.Ok(new { ok = false, ms = sw.ElapsedMilliseconds, result = "A ferramenta falhou: " + ex.GetType().Name });
        }
    }

    // ============================== revisor ==============================
    public sealed record ReviewPlayground(FactSheet Sheet, List<ReviewField> Fields, string Text);

    /// <summary>"A IA extrai, o código decide" ao vivo: mostra o que foi extraído do texto e o que o código apontou.</summary>
    private static async Task<IResult> ReviewAsync(ReviewPlayground body, IServiceProvider sp, CancellationToken ct)
    {
        if (sp.GetService<IChatClient>() is null)
            return Results.Json(new { erro = "Este sistema não registrou um modelo (AddAiKit)." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        if (body.Sheet.Facts.Count == 0 || string.IsNullOrWhiteSpace(body.Text))
            return Results.BadRequest(new { erro = "Informe os fatos e o texto." });

        // O FactChecker usa a fila do assistente; sem o assistente, o Studio cria uma fila só para ele
        var checker = sp.GetService<FactChecker>()
            ?? ActivatorUtilities.CreateInstance<FactChecker>(sp, new AssistantGate(Options.Create(new AssistantOptions())));

        var sw = Stopwatch.StartNew();
        var outcome = await checker.CheckAsync(body.Sheet, body.Fields, body.Text, ct);
        return Results.Ok(new { ms = sw.ElapsedMilliseconds, extracted = outcome.Extracted, findings = outcome.Findings });
    }

    // ============================== utilitários ==============================
    /// <summary>O serviço está registrado? (sem criá-lo: criar pode falhar se faltar uma dependência)</summary>
    private static bool Has<T>(IServiceProvider sp) =>
        sp.GetService<IServiceProviderIsService>()?.IsService(typeof(T)) == true;

    private static bool IsLocal(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip)
        && !ctx.Request.Headers.ContainsKey("X-Forwarded-For");

    private static string User(HttpContext http) =>
        http.User.Identity?.IsAuthenticated == true ? http.User.Identity.Name ?? "?" : "localhost";
}
