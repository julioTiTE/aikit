using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using AiKit.Core;
using AiKit.Core.Governance;
using AiKit.Core.Pii;
using AiKit.Rag;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.AspNetCore;

/// <summary>Um evento do streaming (vira um evento SSE): privacy · stage · sources · token · error · done.</summary>
public sealed record AssistantEvent(string Type, object? Data)
{
    /// <summary>Só em "error": o motivo (<see cref="AssistantErrors"/>), para quem precisa decidir pelo código e não pelo texto.</summary>
    public string? Code { get; init; }
}

/// <summary>Motivos de erro do assistente.</summary>
public static class AssistantErrors
{
    /// <summary>Pergunta vazia ou longa demais.</summary>
    public const string Invalid = "invalida";
    /// <summary>A política de LGPD bloqueou o envio.</summary>
    public const string Blocked = "lgpd";
    /// <summary>Cota de tokens esgotada.</summary>
    public const string Budget = "cota";
    /// <summary>Servidor de IA ou base fora do ar, ou outra falha: pode tentar de novo.</summary>
    public const string Unavailable = "indisponivel";
}

/// <summary>Documento usado na resposta. Name = nome amigável ("Instrutivo, pág. 4").</summary>
public sealed record AssistantSource(int Number, string Name, string Excerpt);

/// <summary>Diagnóstico para administradores. Não expõe endereços nem senhas.</summary>
public sealed record AssistantStatus(
    bool Enabled, string? ChatModel, string? EmbeddingsModel,
    bool EmbeddingsOk, long EmbeddingsMs, bool? ChatOk, long? ChatMs,
    int Documents, long Chunks, DateTime? LastSync, string? LastSyncResult, string? Error, int CachedAnswers = 0);

/// <summary>
/// O assistente em si, sem nada de HTTP: mascara (LGPD), busca, responde em streaming e diz de onde tirou.
/// Os endpoints só transformam estes eventos em SSE.
/// </summary>
public sealed class AssistantEngine(
    RagService rag,
    IPiiRedactor redactor,
    IChatClient chat,
    IEmbeddingGenerator<string, Embedding<float>> embeddings,
    AssistantAnswerCache cache,
    IOptions<AiKitOptions> kit,
    IOptions<RagOptions> ragOptions,
    AssistantState state,
    IOptions<AssistantOptions> options,
    ILogger<AssistantEngine> log,
    IEnumerable<IAssistantToolset> toolsets)
{
    /// <summary>
    /// Responde em eventos (stage, sources, token, done, error). Telemetria: um span "aikit.assistant.ask" e o
    /// caminho seguido (documentos, cache, ferramenta, recusa, conversa, invalida, erro), nunca a pergunta.
    /// </summary>
    public async IAsyncEnumerable<AssistantEvent> AskAsync(
        string question, string? stage, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var span = AiKitTelemetry.Start("aikit.assistant.ask");
        var path = new AskPath();
        await foreach (var e in AskCoreAsync(question, stage, path, ct).WithCancellation(ct))
            yield return e;
        span?.SetTag("aikit.path", path.Value);
        var tags = new TagList { { "path", path.Value } };
        AiKitTelemetry.AssistantQuestions.Add(1, tags);
        AiKitTelemetry.AssistantDuration.Record(sw.Elapsed, tags);
    }

    private sealed class AskPath { public string Value = "erro"; }

    private async IAsyncEnumerable<AssistantEvent> AskCoreAsync(
        string question, string? stage, AskPath path, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var o = options.Value;
        question = (question ?? "").Trim();
        if (question.Length == 0)
        {
            path.Value = "invalida";
            yield return Error("Digite sua dúvida.", AssistantErrors.Invalid);
            yield break;
        }
        if (question.Length > o.MaxQuestionLength)
        {
            path.Value = "invalida";
            yield return Error($"A pergunta pode ter no máximo {o.MaxQuestionLength} caracteres. Não cole dados pessoais aqui.", AssistantErrors.Invalid);
            yield break;
        }

        // 0. Conversa ("oi", "obrigado"): resposta pronta, sem modelo e sem busca
        if (o.SmallTalk && SmallTalkKind(question) is { } kind)
        {
            path.Value = "conversa";
            yield return new AssistantEvent("token", kind == "thanks" ? o.ThanksReply : o.SmallTalkReply);
            yield return new AssistantEvent("done", new { refusal = true, smallTalk = true });
            yield break;
        }

        // 1. LGPD: daqui em diante só circula o texto mascarado (busca, modelo, auditoria)
        var session = redactor.CreateSession();
        var masked = session.Redact(question);
        if (session.DetectedTypes.Count > 0)
            yield return new AssistantEvent("privacy", new { types = session.DetectedTypes });

        // 1b. Consulta ao sistema (function calling): "qual o CID de queda de escada?" → dados reais do banco.
        //     Só entra aqui se a pergunta tem cara de consulta; o modelo escolhe a ferramenta e os argumentos,
        //     e o resultado da ferramenta é a resposta. Se ele não escolher nenhuma, segue pelos documentos.
        var sets = o.Tools ? toolsets.Where(t => t.Handles(masked)).ToList() : new List<IAssistantToolset>();
        if (sets.Count > 0)
        {
            yield return new AssistantEvent("stage", o.ToolsStage);
            ToolCapture? used = null;
            try
            {
                used = await RunToolsAsync(masked, sets, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Assistente IA: consulta por ferramenta falhou; seguindo pelos documentos");
            }
            if (used is not null)
            {
                path.Value = "ferramenta";
                yield return new AssistantEvent("token", used.Text);
                yield return new AssistantEvent("done", new { refusal = false, tool = used.Names });
                yield break;
            }
        }

        stage = string.IsNullOrWhiteSpace(stage) ? null : stage.Trim();
        var query = stage is null ? masked : $"[Etapa: {stage}] {masked}";
        var cacheable = cache.Enabled && session.DetectedTypes.Count == 0; // pergunta com dado pessoal nunca vai para o cache

        // 2. Cache: a mesma dúvida já respondida volta na hora, sem modelo
        ReadOnlyMemory<float> vector = default;
        CachedAnswer? hit = null;
        AssistantEvent? failure = null;
        if (cacheable)
        {
            try
            {
                vector = (await embeddings.GenerateAsync([masked], cancellationToken: ct))[0].Vector;
                hit = cache.Find(masked, stage, vector);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Assistente IA: falha ao consultar o cache; seguindo sem ele");
                cacheable = false;
            }
        }
        if (hit is not null)
        {
            path.Value = "cache";
            if (o.Sources != SourceDisplay.None && hit.Sources.Count > 0)
                yield return new AssistantEvent("sources", hit.Sources);
            yield return new AssistantEvent("token", hit.Answer);
            yield return new AssistantEvent("done", new { refusal = false, cached = true });
            yield break;
        }

        // 3. Busca: com a etapa (acha o que é daquela tela) E sem a etapa (acha perguntas gerais, como
        //    "qual o objetivo do sistema?"). As duas listas são intercaladas pela posição.
        yield return new AssistantEvent("stage", "Procurando nos documentos…");
        IReadOnlyList<RagSource> found = [];
        try
        {
            var byStage = await rag.SearchAsync(query, ct);
            found = stage is null ? byStage : Interleave(byStage, await rag.SearchAsync(masked, ct), ragOptions.Value.TopK);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(ex, "Assistente IA: falha na busca");
            failure = Failure(ex);
        }
        if (failure is not null)
        {
            yield return failure;
            yield break;
        }

        var shownSources = found
            .Select(f => new AssistantSource(f.Number, FriendlyName(f.Source, o.SourceNames), Excerpt(f.Excerpt)))
            .ToList();
        if (o.Sources != SourceDisplay.None && found.Count > 0)
            yield return new AssistantEvent("sources", shownSources);

        yield return new AssistantEvent("stage", found.Count == 0 ? "Nada encontrado nos documentos…" : "Escrevendo a resposta…");

        // 3. Resposta em streaming (yield não pode ficar dentro de try/catch: MoveNext manual)
        var answer = new StringBuilder();
        await using var tokens = rag.AskStreamingAsync(query, found, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            string? token = null;
            var end = false;
            try
            {
                if (await tokens.MoveNextAsync()) token = tokens.Current;
                else end = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogError(ex, "Assistente IA: falha ao gerar a resposta");
                failure = Failure(ex);
            }

            if (failure is not null)
            {
                yield return failure;
                yield break;
            }
            if (end) break;
            if (!string.IsNullOrEmpty(token))
            {
                answer.Append(token);
                yield return new AssistantEvent("token", token);
            }
        }

        var text = answer.ToString();
        var refusal = found.Count == 0 || RagService.IsRefusal(text, ragOptions.Value.RefusalMarker);

        // 4. Guarda para a próxima vez (só respostas de verdade, nunca recusas)
        if (cacheable && !refusal && !vector.IsEmpty && text.Trim().Length > 0)
            cache.Store(masked, stage, vector, text, shownSources);

        path.Value = refusal ? "recusa" : "documentos";
        yield return new AssistantEvent("done", new { refusal });
    }

    private async Task<ToolCapture?> RunToolsAsync(string question, IReadOnlyList<IAssistantToolset> sets, CancellationToken ct)
    {
        var o = options.Value;
        var capture = new ToolCapture();
        var tools = sets.SelectMany(s => s.CreateTools())
            .Select(f => (AITool)new CapturingFunction(f, capture, log))
            .ToList();
        var chatOptions = new ChatOptions
        {
            Tools = tools,
            ToolMode = ChatToolMode.Auto,
            Temperature = 0,
            MaxOutputTokens = o.ToolsMaxOutputTokens,
        };

        var sw = Stopwatch.StartNew();
        await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.System, o.ToolsPrompt), new ChatMessage(ChatRole.User, question)],
            chatOptions, ct);
        log.LogInformation("Assistente IA: escolha de ferramenta em {Ms} ms ({Tool})",
            sw.ElapsedMilliseconds, capture.Any ? capture.Names : "nenhuma");

        return capture.Any ? capture : null;
    }

    public async Task<AssistantStatus> StatusAsync(bool testChat, CancellationToken ct = default)
    {
        var health = await rag.CheckAsync(ct);

        bool? chatOk = null;
        long? chatMs = null;
        string? chatError = null;
        if (testChat)
        {
            // Pergunta mínima, sem dado nenhum: prova que o modelo de chat está carregado e responde
            var sw = Stopwatch.StartNew();
            try
            {
                await chat.GetResponseAsync("Responda apenas: ok", new ChatOptions { MaxOutputTokens = 5 }, ct);
                chatOk = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                chatOk = false;
                chatError = "modelo: " + ex.GetType().Name + ": " + ex.Message;
            }
            chatMs = sw.ElapsedMilliseconds;
        }

        var errors = new[] { health.Error, chatError, state.LastError is null ? null : "sincronização: " + state.LastError }
            .Where(e => e is not null).ToList();
        return new AssistantStatus(
            options.Value.Enabled, kit.Value.Chat.Model, health.EmbeddingsModel ?? kit.Value.Embeddings.Model,
            health.EmbeddingsOk, health.EmbeddingsMs, chatOk, chatMs,
            health.Sources, health.Chunks, state.LastSync, state.LastResult,
            errors.Count > 0 ? string.Join(" | ", errors) : null,
            cache.Count);
    }

    /// <summary>Junta duas listas de trechos alternando as posições (1ª de A, 1ª de B, 2ª de A…), sem repetir, e renumera.</summary>
    public static IReadOnlyList<RagSource> Interleave(IReadOnlyList<RagSource> a, IReadOnlyList<RagSource> b, int topK)
    {
        var result = new List<RagSource>();
        var seen = new HashSet<(string, int)>();
        for (var i = 0; i < Math.Max(a.Count, b.Count) && result.Count < topK; i++)
            foreach (var list in new[] { a, b })
                if (i < list.Count && result.Count < topK && seen.Add((list[i].Source, list[i].ChunkIndex)))
                    result.Add(list[i] with { Number = result.Count + 1 });
        return result;
    }

    /// <summary>"greeting", "thanks" ou null (não é conversa: é uma dúvida de verdade).</summary>
    public static string? SmallTalkKind(string question)
    {
        var q = AiKit.Rag.TextTerms.Fold(question).Trim().TrimEnd('!', '.', '?', ',', ' ', ':', ')');
        q = System.Text.RegularExpressions.Regex.Replace(q, @"\s+", " ");
        if (System.Text.RegularExpressions.Regex.IsMatch(q, @"^(muito )?(obrigad[oa]|brigad[oa]|valeu|agradeco|ok,? obrigad[oa])( (pela ajuda|mesmo))?$"))
            return "thanks";
        if (System.Text.RegularExpressions.Regex.IsMatch(q, @"^(oi|ola|ei|e ai|opa|hello|hi|teste|testando|bom dia|boa tarde|boa noite|tudo bem|tudo bom)(,? (tudo bem|tudo bom|bom dia|boa tarde|boa noite|assistente))?$"))
            return "greeting";
        return null;
    }

    /// <summary>"instrutivo.pdf · p. 4" → "Instrutivo, pág. 4"; "aula.mp4 · 12:34" → "Aula, minuto 12:34"; nomes da configuração têm prioridade.</summary>
    public static string FriendlyName(string source, IReadOnlyDictionary<string, string>? names)
    {
        var file = source;
        string? page = null;
        var cut = source.IndexOf(" · p. ", StringComparison.Ordinal);
        if (cut >= 0)
        {
            file = source[..cut];
            page = "pág. " + source[(cut + 6)..].Trim();
        }
        else if (System.Text.RegularExpressions.Regex.Match(source, @" · ((?:\d+:)?\d{2}:\d{2})$") is { Success: true } time)
        {
            file = source[..time.Index];
            page = "minuto " + time.Groups[1].Value;
        }

        string name;
        if (names is not null && names.TryGetValue(file, out var configured) && !string.IsNullOrWhiteSpace(configured))
            name = configured;
        else
        {
            var bare = Path.GetFileNameWithoutExtension(file).Replace('-', ' ').Replace('_', ' ').Trim();
            name = bare.Length == 0 ? file : char.ToUpperInvariant(bare[0]) + bare[1..];
        }
        return page is null ? name : $"{name}, {page}";
    }

    private static string Excerpt(string text)
    {
        // Tira o cabeçalho "Seção: …" que o fatiador põe no trecho: para o usuário só interessa o conteúdo
        var lines = text.Split('\n');
        var body = lines.Length > 1 && lines[0].StartsWith("Seção:", StringComparison.Ordinal)
            ? string.Join(' ', lines.Skip(1))
            : text;
        var t = string.Join(' ', body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return t.Length > 280 ? t[..278] + "…" : t;
    }

    private static AssistantEvent Error(string message, string code) => new("error", message) { Code = code };

    private static AssistantEvent Failure(Exception ex) => Error(Friendly(ex), ex switch
    {
        SensitiveDataBlockedException => AssistantErrors.Blocked,
        AiKit.Core.Security.TokenBudgetExceededException => AssistantErrors.Budget,
        _ => AssistantErrors.Unavailable,
    });

    private static string Friendly(Exception ex) => ex switch
    {
        SensitiveDataBlockedException => "A pergunta contém dados pessoais e a política atual bloqueia o envio. Reformule sem dados pessoais.",
        AiKit.Core.Security.TokenBudgetExceededException => ex.Message,
        HttpRequestException => "O servidor de IA não respondeu. Tente de novo em instantes; se continuar, avise o suporte.",
        TaskCanceledException or TimeoutException => "O servidor de IA demorou demais para responder. Tente de novo.",
        _ when ex.GetType().Name.Contains("Npgsql") => "A base de conhecimento não está disponível no momento.",
        _ => "Não foi possível responder agora. Tente novamente em instantes.",
    };
}
