using System.Diagnostics;
using System.Threading.Channels;
using AiKit.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.Rag;

/// <summary>
/// Fila em memória (padrão, modo escritório): um <see cref="Channel{T}"/> dentro do próprio processo.
/// Mesmo contrato da fila externa (repetição com espera, lista de erros), mas some se o processo cair e não serve para
/// worker separado. Para isso: AiKit.RabbitMQ.
/// </summary>
public sealed class InProcessIngestQueue : IIngestQueue
{
    private const int MaxFailures = 50;

    private readonly Channel<IngestJob> _channel;
    private readonly IngestOptions _o;
    private readonly ILogger _log;
    private readonly object _lock = new();
    private readonly LinkedList<IngestFailure> _failures = new();

    public InProcessIngestQueue(IOptions<IngestOptions> options, ILogger<InProcessIngestQueue> log)
    {
        _o = options.Value;
        _log = log;
        // Limitada: com a fila cheia, quem pede espera (contrapressão) em vez de a memória crescer sem fim
        _channel = Channel.CreateBounded<IngestJob>(new BoundedChannelOptions(Math.Max(1, _o.Capacity))
        {
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    public string Name => "memoria";

    /// <summary>Pedidos que esgotaram as tentativas (só metadados, os 50 últimos). É a "DLQ" da fila em memória.</summary>
    public IReadOnlyList<IngestFailure> Failures
    {
        get { lock (_lock) return _failures.ToList(); }
    }

    /// <summary>Pedidos esperando na fila agora.</summary>
    public int Pending => _channel.Reader.Count;

    public async ValueTask EnqueueAsync(IngestJob job, CancellationToken ct = default)
    {
        await _channel.Writer.WriteAsync(job, ct);
        AiKitTelemetry.IngestEnqueued.Add(1, new TagList { { "aikit.ingest.queue", Name }, { "aikit.ingest.kind", job.Kind } });
    }

    public async Task ConsumeAsync(Func<IngestJob, CancellationToken, Task> handler, CancellationToken ct)
    {
        // N leitores do mesmo canal = N pedidos em paralelo
        var readers = Enumerable.Range(0, Math.Max(1, _o.Concurrency)).Select(_ => ReadLoopAsync(handler, ct));
        await Task.WhenAll(readers);
    }

    private async Task ReadLoopAsync(Func<IngestJob, CancellationToken, Task> handler, CancellationToken ct)
    {
        try
        {
            await foreach (var job in _channel.Reader.ReadAllAsync(ct))
            {
                try
                {
                    await handler(job, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    var retry = ex is not IngestRejectedException && job.Attempt < _o.MaxAttempts;
                    if (retry)
                    {
                        // Volta para a fila depois da espera, sem prender este leitor
                        _ = RequeueLaterAsync(job with { Attempt = job.Attempt + 1 }, ct);
                    }
                    else
                    {
                        lock (_lock)
                        {
                            _failures.AddLast(new IngestFailure(job.Id, job.Source, job.Kind, job.Attempt, ex.GetType().Name, DateTimeOffset.UtcNow));
                            if (_failures.Count > MaxFailures) _failures.RemoveFirst();
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task RequeueLaterAsync(IngestJob job, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, _o.RetryDelaySeconds)), ct);
            await _channel.Writer.WriteAsync(job, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.LogWarning("Fila de indexação: não foi possível repetir o pedido {Id} ({Tipo}).", job.Id, ex.GetType().Name);
        }
    }
}

/// <summary>Pedido que foi para os erros. Erro = só o tipo da exceção (a mensagem pode ter conteúdo do documento).</summary>
public sealed record IngestFailure(string Id, string Source, string Kind, int Attempts, string Error, DateTimeOffset When);
