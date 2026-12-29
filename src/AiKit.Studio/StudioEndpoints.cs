using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using AiKit.AspNetCore;
using AiKit.Core;
using AiKit.Agents;
using AiKit.Extract;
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
        services.AddHostedService<EvalMetrics>();   // nota do eval como métrica (só com EvalResultsFolder; repetir a chamada não duplica)
        return services;
    }

    public static IEndpointRouteBuilder MapAiKitStudio(this IEndpointRouteBuilder app)
    {
        var o = app.ServiceProvider.GetRequiredService<IOptions<StudioOptions>>().Value;
        if (!o.Enabled) return app;

        var prefix = "/" + o.RoutePrefix.Trim('/');
        var group = app.MapGroup(prefix).WithTags("Studio")
            .Protect(o.Policy, "O Studio sem política (AiKit:Studio:Policy) só abre na própria máquina.");

        // ---------------- tela (embutida no pacote) ----------------
        group.MapGet("/", (HttpContext http) => Page(http.Request.PathBase + prefix + "/")).ExcludeFromDescription();
        group.MapGet("/assets/{file}", (string file, HttpContext http) =>
        {
            // As bibliotecas embutidas (lib-*) são grandes e só mudam com a versão do pacote: o navegador guarda por 1 dia
            if (file.StartsWith("lib-", StringComparison.Ordinal))
                http.Response.Headers.CacheControl = "public, max-age=86400";
            return Asset(file);
        }).ExcludeFromDescription();

        // ---------------- API pública (entra no contrato OpenAPI): o que serve para monitorar de fora ----------------
        group.MapGet("/api/info", Info).Produces<StudioInfoResponse>().Operation("studioInfo", "Versão, modelo e módulos ligados");
        group.MapGet("/api/health", HealthAsync).Produces<StudioHealthResponse>()
            .Operation("studioSaudeIa", "O servidor de IA está respondendo?", "\"ok\" nulo: não dá para testar (provedor externo ou kit não registrado).");
        group.MapGet("/api/tools", Tools).Produces<IReadOnlyList<StudioToolInfo>>().Operation("studioFerramentas", "Ferramentas de leitura registradas");
        group.MapGet("/api/evals", (IOptions<StudioOptions> so, IHostEnvironment env) =>
            Results.Ok(new StudioEvalsResponse(so.Value.EvalResultsFolder, StudioEvals.ReadAll(so.Value.EvalResultsFolder, env.ContentRootPath))))
            .Produces<StudioEvalsResponse>().Operation("studioEvals", "Histórico das avaliações da IA");

        // ---------------- API interna: só a tela do Studio usa, muda sem aviso e fica fora do contrato ----------------
        var tela = group.MapGroup("").ExcludeFromDescription();
        tela.MapGet("/api/assistant", AssistantAsync);
        tela.MapPost("/api/tools/{name}", RunToolAsync);
        tela.MapGet("/api/review/example", () => Asset("review-example.json"));
        tela.MapPost("/api/review", ReviewAsync);
        tela.MapPost("/api/sheets/check", CheckSheet);
        tela.MapGet("/api/sheets", ListSheets);
        tela.MapGet("/api/agents", AgentsInfo);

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
    private static IResult Info(IServiceProvider sp, IOptions<StudioOptions> so, IHostEnvironment env, IConfiguration config)
    {
        // Observabilidade (AiKit.Observability): lida da configuração, sem depender do pacote
        var obs = config.GetSection("AiKit:Observability");
        static string? Link(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.ToString() : null;
        var kit = sp.GetService<IOptions<AiKitOptions>>()?.Value;
        var version = typeof(StudioEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0];
        return Results.Ok(new StudioInfoResponse(
            so.Value.SystemName, version, env.EnvironmentName,
            kit is null ? null : new(kit.Chat.Provider.ToString(), kit.Chat.Model, kit.Chat.Provider == AiProvider.Ollama),
            kit is null ? null : new(kit.Embeddings.Provider.ToString(), kit.Embeddings.Model),
            kit?.Pii.Policy.ToString(),
            new StudioModules(
                Chat: Has<IChatClient>(sp),
                Assistant: Has<AssistantEngine>(sp),
                Reviewer: Has<IChatClient>(sp),
                Tools: sp.GetServices<IAssistantToolset>().Any(),
                Mcp: AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "AiKit.Mcp"),
                Agents: Has<AgentRunner>(sp),
                Observability: obs.GetValue<bool>("Enabled")),
            new StudioLinks(Link(obs["GrafanaUrl"]), Link(obs["JaegerUrl"]))));
    }

    /// <summary>O servidor de IA está no ar? Para Ollama (ou o AiKit.Gateway) lista os modelos instalados.</summary>
    private static async Task<IResult> HealthAsync(IServiceProvider sp, CancellationToken ct)
    {
        var chat = sp.GetService<IOptions<AiKitOptions>>()?.Value.Chat;
        if (chat is null) return Results.Ok(new StudioHealthResponse(null, Note: "AddAiKit não foi chamado neste sistema."));
        if (chat.Provider != AiProvider.Ollama)
            return Results.Ok(new StudioHealthResponse(null, Note: "Provedor externo: o Studio não testa a conexão."));

        var endpoint = (chat.Endpoint ?? "http://localhost:11434").TrimEnd('/');
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, endpoint + "/api/tags");
            if (!string.IsNullOrWhiteSpace(chat.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", chat.ApiKey);
            using var res = await Probe.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                return Results.Ok(new StudioHealthResponse(false, sw.ElapsedMilliseconds, $"O servidor de IA respondeu {(int)res.StatusCode}."));

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var models = doc.RootElement.TryGetProperty("models", out var m) && m.ValueKind == JsonValueKind.Array
                ? m.EnumerateArray().Select(x => x.TryGetProperty("name", out var n) ? n.GetString() : null).OfType<string>().ToList()
                : [];
            return Results.Ok(new StudioHealthResponse(true, sw.ElapsedMilliseconds, Models: models, HasModel: models.Any(n => n == chat.Model || n.StartsWith(chat.Model + ":"))));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Não mostra o endereço do servidor na tela: só se respondeu ou não
            return Results.Ok(new StudioHealthResponse(false, sw.ElapsedMilliseconds, "O servidor de IA não respondeu."));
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
            .Select(f => new StudioToolInfo(f.Name, f.Description, f.JsonSchema)));

    private static async Task<IResult> RunToolAsync(string name, JsonElement? args, IServiceProvider sp,
        HttpContext http, ILoggerFactory loggers, CancellationToken ct)
    {
        var function = sp.GetServices<IAssistantToolset>().SelectMany(t => t.CreateTools())
            .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
        if (function is null) return ApiProblems.Problem(404, ApiErrors.NotFound, $"Ferramenta \"{name}\" não registrada.");

        var values = new Dictionary<string, object?>();
        if (args is { ValueKind: JsonValueKind.Object } a)
            foreach (var p in a.EnumerateObject()) values[p.Name] = p.Value;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var sw = Stopwatch.StartNew();
        var log = loggers.CreateLogger("AiKit.Studio");
        using var span = AiKitTelemetry.Start("aikit.tool " + function.Name);
        span?.SetTag("aikit.tool", function.Name);
        span?.SetTag("aikit.origin", "studio");
        try
        {
            var result = await function.InvokeAsync(new AIFunctionArguments(values) { Services = sp }, timeout.Token);
            AssistantTools.Measure(function.Name, "studio", true, sw.Elapsed);
            // Auditoria sem os argumentos (podem ter dado pessoal)
            log.LogInformation("Studio: {User} rodou a ferramenta {Tool} em {Ms} ms", User(http), function.Name, sw.ElapsedMilliseconds);
            return Results.Ok(new { ok = true, ms = sw.ElapsedMilliseconds, result = AssistantTools.ResultText(result) });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            AssistantTools.Measure(function.Name, "studio", false, sw.Elapsed);
            span.Fail(ex);
            log.LogWarning(ex, "Studio: a ferramenta {Tool} falhou", function.Name);
            return Results.Ok(new { ok = false, ms = sw.ElapsedMilliseconds, result = "A ferramenta falhou: " + ex.GetType().Name });
        }
    }

    // ============================== revisor ==============================
    /// <summary>Sheet: folha nova do AiKit.Extract ("fields"/"checks") ou formato antigo ("facts").</summary>
    public sealed record ReviewPlayground(JsonElement Sheet, List<ReviewField> Fields, string Text);
    public sealed record SheetBody(JsonElement Sheet);

    /// <summary>"A IA extrai, o código decide" ao vivo: mostra o que foi extraído do texto, o que foi descartado e o que o código apontou.</summary>
    private static async Task<IResult> ReviewAsync(ReviewPlayground body, IServiceProvider sp, CancellationToken ct)
    {
        if (sp.GetService<IChatClient>() is null)
            return ApiProblems.Problem(503, ApiErrors.Unavailable, "Este sistema não registrou um modelo (AddAiKit).");
        var (schema, problems) = ExtractSchema.Check(body.Sheet.GetRawText());
        if (schema is null || problems.Count > 0)
            return ApiProblems.Problem(400, ApiErrors.Invalid, "A folha tem problemas: " + string.Join("; ", problems));
        if (string.IsNullOrWhiteSpace(body.Text))
            return ApiProblems.Problem(400, ApiErrors.Invalid, "Informe o texto.");

        // O FactChecker usa a fila do assistente; sem o assistente, o Studio cria uma fila só para ele
        var checker = sp.GetService<FactChecker>()
            ?? ActivatorUtilities.CreateInstance<FactChecker>(sp, new AssistantGate(Options.Create(new AssistantOptions())));

        var sw = Stopwatch.StartNew();
        var outcome = await checker.CheckAsync(schema, body.Fields ?? [], body.Text, ct);
        return Results.Ok(new { ms = sw.ElapsedMilliseconds, extracted = outcome.Extracted, discarded = outcome.Discarded, findings = outcome.Findings });
    }

    /// <summary>Editor de folhas: confere a folha e mostra o prompt que a IA vai receber. Não chama a IA.</summary>
    private static IResult CheckSheet(SheetBody body)
    {
        var (schema, problems) = ExtractSchema.Check(body.Sheet.GetRawText());
        return Results.Ok(new
        {
            ok = schema is not null && problems.Count == 0,
            problems,
            facts = schema?.Fields.Count ?? 0,
            checks = schema?.Checks.Count ?? 0,
            kinds = schema?.Fields.GroupBy(f => f.Kind.ToString().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.Count()),
            evidence = schema?.Evidence ?? false,
            prompt = schema is null ? null : Extractor.BuildInstructions(schema),
        });
    }

    /// <summary>
    /// Estação Agentes: trilhas das execuções, propostas e decisões, taxa de aprovação. Só metadados:
    /// quem, rota, passos, ação, status e tempo (nunca mensagens, argumentos ou o resumo das propostas).
    /// </summary>
    private static IResult AgentsInfo(IServiceProvider sp)
    {
        if (sp.GetService<IAgentActivity>() is not { } activity)
            return Results.Ok(new { enabled = false });
        var o = sp.GetService<IOptions<AgentOptions>>()?.Value ?? new AgentOptions();
        var actions = sp.GetServices<IAgentActionSet>().SelectMany(s => s.Actions)
            .Select(a => new { name = a.Name, grounded = a.Grounded, futureDates = a.FutureDates, validates = a.Validate is not null });
        return Results.Ok(new
        {
            enabled = true,
            router = sp.GetService<SemanticRouter>()?.Enabled ?? false,
            routes = o.Routes.Select(r => new { r.Name, r.Description, tools = r.Tools }),
            actions,
            approvalMinutes = o.ApprovalMinutes,
            activity = activity.Snapshot(DateTimeOffset.UtcNow, 25),
        });
    }

    /// <summary>As folhas que o sistema usa na revisão em segundo plano (AiKit:Review:Sheets), para abrir no editor.</summary>
    private static IResult ListSheets(IServiceProvider sp)
    {
        if (sp.GetService<ReviewSheets>() is not { } sheets) return Results.Ok(Array.Empty<object>());
        var list = new List<object>();
        foreach (var name in sheets.Names)
        {
            var path = sheets.FullPath(name);
            string? text = null, erro = null;
            try { text = path is not null && File.Exists(path) ? File.ReadAllText(path) : null; erro = text is null ? "arquivo não encontrado" : null; }
            catch (IOException ex) { erro = ex.Message; }
            list.Add(new { name, file = path is null ? null : Path.GetFileName(path), json = text, erro });
        }
        return Results.Ok(list);
    }

    // ============================== utilitários ==============================
    /// <summary>O serviço está registrado? (sem criá-lo: criar pode falhar se faltar uma dependência)</summary>
    private static bool Has<T>(IServiceProvider sp) =>
        sp.GetService<IServiceProviderIsService>()?.IsService(typeof(T)) == true;

    private static string User(HttpContext http) =>
        http.User.Identity?.IsAuthenticated == true ? http.User.Identity.Name ?? "?" : "localhost";
}
