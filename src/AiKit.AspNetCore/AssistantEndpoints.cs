using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AiKit.AspNetCore;

/// <summary>
/// Assistente de IA em qualquer ASP.NET Core (MVC, Razor Pages, Blazor):
/// <code>
/// builder.Services.AddAiKit(cfg).AddAiKitRag(cfg).AddAiKitAssistant(cfg);
/// app.MapAiKitAssistant();                       // depois de UseAuthentication/UseAuthorization
/// &lt;script src="/aikit/assistente/widget.js" defer&gt;&lt;/script&gt;   // no layout
/// </code>
/// </summary>
public static class AssistantEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public sealed record AskRequest(string? Question, string? Stage = null);

    public sealed record FeedbackRequest(string? Question, string? Answer, bool Helpful, string? Comment = null, string? Stage = null, string[]? Sources = null);

    public static IServiceCollection AddAiKitAssistant(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AssistantOptions>(configuration.GetSection(AssistantOptions.SectionName));
        services.AddAntiforgery();
        services.AddAuthorization();
        services.TryAddScoped<IAssistantAccess, DefaultAssistantAccess>();
        services.TryAddSingleton<AssistantState>();
        services.TryAddSingleton<AssistantGate>();
        services.TryAddSingleton<AiKit.Extract.IExtractGate>(sp => sp.GetRequiredService<AssistantGate>());   // extração usa a mesma fila
        services.TryAddScoped<AssistantEngine>();
        services.TryAddScoped<FormReviewer>();   // revisor de formulário (só é criado quando usado; precisa do AddAiKit)
        services.TryAddScoped<FactChecker>();    // revisor "a IA extrai, o código decide"
        services.TryAddSingleton<IAssistantFeedbackSink, FileFeedbackSink>();
        // Onde o cache guarda as respostas: arquivo (padrão, uma instância) ou outro registrado antes/depois (ex.: AiKit.Redis)
        services.TryAddSingleton<IAnswerCacheStore, FileAnswerCacheStore>();
        services.TryAddSingleton(sp => new AssistantAnswerCache(
            sp.GetRequiredService<IOptions<AssistantOptions>>(), sp.GetRequiredService<IAnswerCacheStore>()));
        if (configuration.GetValue<bool>(AssistantOptions.SectionName + ":Enabled"))
            services.AddHostedService<AssistantIndexer>();
        return services;
    }

    public static IEndpointRouteBuilder MapAiKitAssistant(this IEndpointRouteBuilder app)
    {
        var o = app.ServiceProvider.GetRequiredService<IOptions<AssistantOptions>>().Value;
        var prefix = "/" + o.RoutePrefix.Trim('/');
        var group = app.MapGroup(prefix).WithTags("Assistente");

        // Painel: código estático dentro da DLL (sem dados). Anônimo para não depender da tela de login.
        group.MapGet("/widget.js", () => Asset("aikit-assistant.js", "text/javascript; charset=utf-8")).AllowAnonymous().ExcludeFromDescription();
        group.MapGet("/widget.css", () => Asset("aikit-assistant.css", "text/css; charset=utf-8")).AllowAnonymous().ExcludeFromDescription();

        // Configuração do painel + token antifalsificação. Quem não pode usar recebe { enabled: false } e o botão nem aparece.
        group.MapGet("/config", async (HttpContext ctx, IOptions<AssistantOptions> opts, IAntiforgery antiforgery) =>
        {
            var a = opts.Value;
            if (!a.Enabled || !await CanUseAsync(ctx)) return Results.Json(new { enabled = false }, Json);

            var tokens = antiforgery.GetAndStoreTokens(ctx);
            return Results.Json(new AssistantConfigResponse(true, prefix + "/ask", tokens.HeaderName, tokens.RequestToken,
                a.Title, a.Badge, a.ButtonLabel, a.Greeting, a.Notice, a.Placeholder, a.Color, a.Suggestions, a.StageSelector,
                a.MaxQuestionLength, a.Feedback, a.Sources == SourceDisplay.Cited ? "cited" : "none"), Json);
        }).AllowAnonymous().WithAccess(ApiAccess.System).Produces<AssistantConfigResponse>()
          .Operation("assistenteConfig", "Configuração do painel e token antifalsificação", "Quem não pode usar o assistente recebe só enabled = false.");

        // Pergunta → resposta em Server-Sent Events
        group.MapPost("/ask", AskAsync).AllowAnonymous().WithAccess(ApiAccess.System).WithAntiforgeryToken()
            .Accepts<AskRequest>("application/json").ProducesEvents().Fails(403, 404, 429)
            .Operation("assistentePerguntar", "Pergunta ao assistente, com a resposta em streaming",
                "Eventos: stage (texto do que está acontecendo), token (pedaço da resposta), sources (documentos usados), done e error. " +
                "Depois que o streaming começa, a falha vem no evento error, e não no status HTTP.");

        // Avaliação 👍/👎 de uma resposta (gravada já mascarada)
        group.MapPost("/feedback", FeedbackAsync).AllowAnonymous().WithAccess(ApiAccess.System).WithAntiforgeryToken()
            .Accepts<FeedbackRequest>("application/json").Produces<OkResponse>().Fails(403, 404)
            .Operation("assistenteAvaliar", "Avalia uma resposta (ajudou ou não)", "Pergunta, resposta e comentário são gravados já mascarados.");

        // Status (só com política configurada, ex.: "Administrador")
        if (!string.IsNullOrWhiteSpace(o.StatusPolicy))
            group.MapGet("/status", async (HttpContext ctx, IOptions<AssistantOptions> opts) =>
                {
                    if (!opts.Value.Enabled) return Results.Json(new { enabled = false }, Json);
                    var engine = ctx.RequestServices.GetRequiredService<AssistantEngine>();
                    var testChat = ctx.Request.Query["modelo"] == "true" || ctx.Request.Query["model"] == "true";
                    return Results.Json(await engine.StatusAsync(testChat, ctx.RequestAborted), Json);
                })
                .RequireAuthorization(o.StatusPolicy).WithAccess(ApiAccess.Policy).Produces<AssistantStatus>().Fails(401, 403)
                .Operation("assistenteStatus", "Diagnóstico do assistente, para administradores", "Com ?modelo=true, também testa o modelo de chat.");

        // Avaliações recentes, para revisar os 👎 (mesma política do status). ?n=200 · ?so=negativas
        if (!string.IsNullOrWhiteSpace(o.StatusPolicy))
            group.MapGet("/feedback", async (HttpContext ctx, IAssistantFeedbackSink sink) =>
                {
                    var n = int.TryParse(ctx.Request.Query["n"], out var v) ? Math.Clamp(v, 1, 5000) : 200;
                    var list = await sink.ListAsync(5000, ctx.RequestAborted);
                    var negativas = ctx.Request.Query["so"] == "negativas";
                    return Results.Json(new AssistantFeedbackResponse(list.Count, list.Count(f => f.Helpful), list.Count(f => !f.Helpful),
                        [.. list.Where(f => !negativas || !f.Helpful).Take(n)]), Json);
                })
                .RequireAuthorization(o.StatusPolicy).WithAccess(ApiAccess.Policy).Produces<AssistantFeedbackResponse>().Fails(401, 403)
                .Operation("assistenteAvaliacoes", "Avaliações recentes das respostas", "?n= limita a quantidade; ?so=negativas traz só as que não ajudaram.");

        return app;
    }

    private static async Task AskAsync(HttpContext ctx, IOptions<AssistantOptions> opts, IAntiforgery antiforgery, AssistantGate gate)
    {
        var o = opts.Value;
        var ct = ctx.RequestAborted;
        if (!o.Enabled) { await Fail(ctx, 404, ApiErrors.NotFound, "O assistente está desativado."); return; }

        try { await antiforgery.ValidateRequestAsync(ctx); }
        catch (AntiforgeryValidationException) { await Fail(ctx, 400, ApiErrors.Session, "Sessão expirada. Recarregue a página."); return; }

        if (!await CanUseAsync(ctx)) { await Fail(ctx, 403, ApiErrors.Forbidden, "Você não tem permissão para usar o assistente."); return; }

        AskRequest? req;
        try { req = await ctx.Request.ReadFromJsonAsync<AskRequest>(Json, ct); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { req = null; }
        if (req is null || string.IsNullOrWhiteSpace(req.Question)) { await Fail(ctx, 400, ApiErrors.Invalid, "Digite sua dúvida."); return; }

        var user = ctx.User.Identity?.Name ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anonimo";
        if (!gate.TryCount(user)) { await Fail(ctx, 429, ApiErrors.RateLimit, "Você fez muitas perguntas em sequência. Aguarde um minuto."); return; }

        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";          // nginx: não segurar o streaming
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering(); // IIS/Kestrel: idem

        try
        {
            var slot = gate.TryEnterNow();
            if (slot is null)
            {
                await Send(ctx, new AssistantEvent("stage", "Muitas perguntas agora. Aguardando a vez…"), ct);
                slot = await gate.WaitAsync(ct);
                if (slot is null)
                {
                    await Send(ctx, new AssistantEvent("error", "O assistente está ocupado. Tente de novo em instantes."), ct);
                    return;
                }
            }

            using (slot)
            {
                var engine = ctx.RequestServices.GetRequiredService<AssistantEngine>();
                await foreach (var ev in engine.AskAsync(req.Question, req.Stage, ct))
                    await Send(ctx, ev, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // o usuário fechou o painel ou a página
        }
    }

    private static async Task FeedbackAsync(HttpContext ctx, IOptions<AssistantOptions> opts, IAntiforgery antiforgery, IAssistantFeedbackSink sink)
    {
        var o = opts.Value;
        var ct = ctx.RequestAborted;
        if (!o.Enabled || !o.Feedback) { await Fail(ctx, 404, ApiErrors.NotFound, "Avaliação desativada."); return; }

        try { await antiforgery.ValidateRequestAsync(ctx); }
        catch (AntiforgeryValidationException) { await Fail(ctx, 400, ApiErrors.Session, "Sessão expirada. Recarregue a página."); return; }

        if (!await CanUseAsync(ctx)) { await Fail(ctx, 403, ApiErrors.Forbidden, "Você não tem permissão para usar o assistente."); return; }

        FeedbackRequest? req;
        try { req = await ctx.Request.ReadFromJsonAsync<FeedbackRequest>(Json, ct); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { req = null; }
        if (req is null || string.IsNullOrWhiteSpace(req.Question)) { await Fail(ctx, 400, ApiErrors.Invalid, "Avaliação inválida."); return; }

        // LGPD: o que o usuário digitou é mascarado antes de gravar (CPF, CNS, telefone, e-mail…)
        var redactor = ctx.RequestServices.GetRequiredService<AiKit.Core.Pii.IPiiRedactor>();
        string Mask(string? text, int max) =>
            string.IsNullOrWhiteSpace(text) ? "" : redactor.CreateSession().Redact(text.Length > max ? text[..max] : text);

        // 👎: a resposta guardada para essa pergunta sai do cache (na próxima, o modelo responde de novo)
        var maskedQuestion = Mask(req.Question, o.MaxQuestionLength);
        if (!req.Helpful) ctx.RequestServices.GetRequiredService<AssistantAnswerCache>().Forget(maskedQuestion);

        var sources = (req.Sources ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Take(10).Select(x => x.Length > 120 ? x[..120] : x).ToList();
        AiKit.Core.AiKitTelemetry.AssistantFeedback.Add(1, new System.Diagnostics.TagList { { "helpful", req.Helpful } });
        await sink.SaveAsync(new AssistantFeedback(
            DateTime.Now,
            ctx.User.Identity?.Name,
            string.IsNullOrWhiteSpace(req.Stage) ? null : req.Stage.Trim(),
            maskedQuestion,
            Mask(req.Answer, 4000),
            req.Helpful,
            string.IsNullOrWhiteSpace(req.Comment) ? null : Mask(req.Comment, 1000),
            sources), ct);

        await ctx.Response.WriteAsJsonAsync(new OkResponse(true), Json, ct);
    }

    private static async Task<bool> CanUseAsync(HttpContext ctx) =>
        await ctx.RequestServices.GetRequiredService<IAssistantAccess>().CanUseAsync(ctx);

    private static async Task Send(HttpContext ctx, AssistantEvent ev, CancellationToken ct)
    {
        await ctx.Response.WriteAsync($"event: {ev.Type}\ndata: {JsonSerializer.Serialize(ev.Data, Json)}\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    private static Task Fail(HttpContext ctx, int status, string code, string message) =>
        ApiProblems.Problem(status, code, message, ("ok", false)).ExecuteAsync(ctx);

    private static IResult Asset(string name, string contentType)
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AiKit.AspNetCore." + name);
        if (stream is null) return Results.NotFound();
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        return Results.Text(text, contentType);
    }
}
