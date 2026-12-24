using System.Diagnostics;
using AiKit.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.Rag;

/// <summary>Faz o trabalho de um pedido: lê (se for arquivo), fatia, gera embeddings e grava na base vetorial.</summary>
public sealed class IngestProcessor(RagService rag, IIngestQueue queue, IOptions<IngestOptions> options, IHostEnvironment env, ILogger<IngestProcessor> log)
{
    public async Task ProcessAsync(IngestJob job, CancellationToken ct)
    {
        using var activity = AiKitTelemetry.Start("aikit.ingest.job", ActivityKind.Consumer);
        activity?.SetTag("aikit.ingest.queue", queue.Name);
        activity?.SetTag("aikit.ingest.kind", job.Kind);
        activity?.SetTag("aikit.ingest.attempt", job.Attempt);
        var sw = Stopwatch.StartNew();
        var outcome = "ok";
        try
        {
            if (job.Text is not null)
            {
                var chunks = await rag.IngestAsync(job.Source, job.Text, ct);
                log.LogInformation("Fila de indexação: pedido {Id} indexado ({Trechos} trechos, tentativa {Tentativa}).", job.Id, chunks, job.Attempt);
            }
            else if (job.FilePath is not null)
            {
                var path = AllowedPath(job.FilePath);
                IngestReport report;
                try { report = await rag.IngestFileAsync(path, skipExisting: false, ct); }
                catch (DocumentUnreadableException ex) { throw new IngestRejectedException(ex.Message); }   // repetir não resolve
                log.LogInformation("Fila de indexação: pedido {Id} indexado ({Partes} partes, {Vazias} vazias, tentativa {Tentativa}).",
                    job.Id, report.Indexed, report.Empty, job.Attempt);
            }
            else
            {
                throw new IngestRejectedException("Pedido sem texto e sem arquivo.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = "cancelado";
            throw;
        }
        catch (Exception ex)
        {
            outcome = ex is IngestRejectedException ? "recusado"
                : job.Attempt < options.Value.MaxAttempts ? "repetir" : "erro";
            activity.Fail(ex);
            // Só o tipo do erro: a mensagem pode trazer trecho do documento
            log.LogWarning("Fila de indexação: pedido {Id} falhou na tentativa {Tentativa} ({Tipo}); desfecho: {Desfecho}.",
                job.Id, job.Attempt, ex.GetType().Name, outcome);
            throw;
        }
        finally
        {
            var tags = new TagList { { "aikit.ingest.queue", queue.Name }, { "aikit.ingest.outcome", outcome } };
            AiKitTelemetry.IngestJobs.Add(1, tags);
            AiKitTelemetry.IngestDuration.Record(sw.Elapsed, tags);
        }
    }

    /// <summary>
    /// O arquivo precisa estar DENTRO de AiKit:Ingest:AllowedFolder (sem "..", sem link para fora).
    /// Uma mensagem forjada na fila não pode fazer o worker ler qualquer arquivo do servidor.
    /// </summary>
    public string AllowedPath(string filePath)
    {
        var folder = options.Value.AllowedFolder;
        if (string.IsNullOrWhiteSpace(folder))
            throw new IngestRejectedException("Pedidos de arquivo desligados (AiKit:Ingest:AllowedFolder vazio).");
        var root = Path.GetFullPath(Path.IsPathRooted(folder) ? folder : Path.Combine(env.ContentRootPath, folder));
        root = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(filePath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(root, comparison))
            throw new IngestRejectedException("Arquivo fora da pasta permitida.");
        if (!rag.IsSupported(full))
            throw new IngestRejectedException("Tipo de arquivo não suportado (.pdf, .md, .txt; áudio e vídeo com AiKit:Rag:Whisper).");
        if (new FileInfo(full).LinkTarget is not null)
            throw new IngestRejectedException("Link simbólico não é aceito.");
        if (!File.Exists(full))
            throw new FileNotFoundException("Arquivo do pedido não encontrado.");   // pode ser atraso da pasta compartilhada: repete
        return full;
    }
}

/// <summary>O worker: consome a fila (em memória ou externa) com o <see cref="IngestProcessor"/>, se RunWorker = true.</summary>
public sealed class IngestWorker(IIngestQueue queue, IngestProcessor processor, IOptions<IngestOptions> options, ILogger<IngestWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.RunWorker)
        {
            if (queue is InProcessIngestQueue)
                log.LogWarning("Fila de indexação em memória com RunWorker = false: ninguém vai processar os pedidos. " +
                               "Use RunWorker = true ou uma fila externa (AiKit.RabbitMQ) com o tools/AiKit.Worker.");
            else
                log.LogInformation("Fila de indexação ({Fila}): este processo só publica; um worker separado consome.", queue.Name);
            return;
        }

        log.LogInformation("Fila de indexação ({Fila}): worker ligado (concorrência {N}).", queue.Name, options.Value.Concurrency);
        await Task.Yield();   // não segura a subida do host
        await queue.ConsumeAsync(processor.ProcessAsync, stoppingToken);
    }
}
