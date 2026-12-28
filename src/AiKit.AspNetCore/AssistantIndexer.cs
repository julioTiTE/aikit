using AiKit.Rag;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.AspNetCore;

/// <summary>
/// Mantém a base igual à pasta de documentos, em segundo plano: indexa o que é novo, reindexa só o que mudou
/// e tira o que saiu. Se o servidor de IA estiver fora, tenta de novo (30 s, 1 min, 2 min… até 15 min)
/// sem derrubar o sistema. Com SyncEveryMinutes &gt; 0, confere a pasta periodicamente.
/// </summary>
public sealed class AssistantIndexer(
    IServiceProvider services,
    IOptions<AssistantOptions> options,
    AssistantState state,
    IHostEnvironment env,
    ILogger<AssistantIndexer> log) : BackgroundService
{
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var o = options.Value;
        if (!o.Enabled) return;
        await Task.Yield();

        var folder = Path.IsPathRooted(o.DocumentsFolder) ? o.DocumentsFolder : Path.Combine(env.ContentRootPath, o.DocumentsFolder);
        var retry = FirstRetry;
        var first = true;

        while (!ct.IsCancellationRequested)
        {
            var (ok, changed) = await SyncAsync(folder, first && o.ReindexOnStart, ct);

            // Documentos mudaram: as respostas guardadas podem estar velhas. Depois, pré-carrega as sugestões.
            if (ok && (changed || first))
            {
                var cache = services.GetRequiredService<AssistantAnswerCache>();
                if (changed) cache.Clear();
                if (o.WarmUpSuggestions && cache.Enabled) await WarmUpAsync(cache, ct);
            }
            if (ok) first = false;

            TimeSpan next;
            if (!ok)
            {
                next = retry;
                retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, MaxRetry.Ticks));
                log.LogWarning("Assistente IA: nova tentativa de sincronizar em {Segundos} s.", (int)next.TotalSeconds);
            }
            else
            {
                retry = FirstRetry;
                if (o.SyncEveryMinutes <= 0) return;
                next = TimeSpan.FromMinutes(o.SyncEveryMinutes);
            }

            try { await Task.Delay(next, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// Responde em segundo plano as sugestões da configuração que ainda não estão no cache,
    /// para os botões de sugestão responderem na hora. Respeita a fila: usuário de verdade tem a mesma prioridade.
    /// </summary>
    private async Task WarmUpAsync(AssistantAnswerCache cache, CancellationToken ct)
    {
        var pending = options.Value.Suggestions
            .SelectMany(kv => kv.Value.Select(q => (Stage: kv.Key == "*" ? null : kv.Key, Question: q)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Question) && !cache.Contains(x.Question, x.Stage))
            .ToList();
        if (pending.Count == 0) return;

        log.LogInformation("Assistente IA: pré-carregando {Total} sugestão(ões) no cache…", pending.Count);
        var gate = services.GetRequiredService<AssistantGate>();
        var done = 0;
        foreach (var (stage, question) in pending)
        {
            if (ct.IsCancellationRequested) return;
            using var slot = await gate.WaitAsync(ct);
            if (slot is null) continue;
            try
            {
                await using var scope = services.CreateAsyncScope();
                var engine = scope.ServiceProvider.GetRequiredService<AssistantEngine>();
                await foreach (var _ in engine.AskAsync(question, stage, ct)) { }
                done++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Assistente IA: não foi possível pré-carregar \"{Pergunta}\"", question);
                return; // servidor de IA fora: tenta na próxima sincronização
            }
        }
        log.LogInformation("Assistente IA: {Feitas} sugestão(ões) pré-carregada(s).", done);
    }

    private async Task<(bool Ok, bool Changed)> SyncAsync(string folder, bool everything, CancellationToken ct)
    {
        try
        {
            var store = services.GetRequiredService<IVectorStore>();
            var rag = services.GetRequiredService<RagService>();
            await store.EnsureCreatedAsync(ct);

            if (!Directory.Exists(folder))
            {
                const string msg = "pasta de documentos não encontrada. No servidor, confira se o publish copiou a pasta.";
                log.LogWarning("Assistente IA: {Msg} ({Pasta})", msg, folder);
                state.Failed(msg);
                return (true, false); // só um deploy corrige: não adianta insistir
            }

            foreach (var md in Directory.EnumerateFiles(folder, "*.md"))
                if (!TextChunker.LooksLikeMarkdown(await File.ReadAllTextAsync(md, ct)))
                    log.LogWarning("Assistente IA: {Arquivo} não tem títulos '#'. Os trechos ficam sem seção e a busca piora.", Path.GetFileName(md));

            IReadOnlyList<IngestReport> files;
            IReadOnlyList<string> removed = [];
            if (everything)
                files = await rag.IngestFolderAsync(folder, skipExisting: false, ct);
            else
            {
                var sync = await rag.SyncFolderAsync(folder, ct);
                if (sync.Warning is not null) log.LogWarning("Assistente IA: {Aviso}", sync.Warning);
                files = sync.Files;
                removed = sync.Removed;
            }

            foreach (var r in files)
            {
                if (r.Error is not null)
                    log.LogWarning("Assistente IA: {Arquivo} não foi lido: {Motivo}", r.File, r.Error);
                else if (r.LooksScanned)
                    log.LogWarning("Assistente IA: {Arquivo} não tem texto extraível (PDF escaneado?). Precisa de OCR.", r.File);
                else if (r.Indexed > 0)
                    log.LogInformation("Assistente IA: {Arquivo} indexado ({Novas} de {Total} partes)", r.File, r.Indexed, r.Parts);
            }
            foreach (var source in removed)
                log.LogInformation("Assistente IA: {Fonte} saiu da pasta e foi removido da base", source);

            var indexed = files.Sum(f => f.Indexed);
            state.Ok($"{files.Count} arquivo(s), {indexed} parte(s) indexada(s) agora, {removed.Count} removida(s)");
            return (true, indexed > 0 || removed.Count > 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (true, false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Assistente IA: não foi possível sincronizar os documentos (servidor de IA ou base indisponível). O sistema segue funcionando.");
            state.Failed(ex.GetType().Name + ": " + ex.Message);
            return (false, false);
        }
    }
}
