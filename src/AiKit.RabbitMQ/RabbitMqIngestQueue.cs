using System.Diagnostics;
using System.Text.Json;
using AiKit.Core;
using AiKit.Rag;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace AiKit.RabbitMQ;

/// <summary>
/// Fila de indexação no RabbitMQ. Três filas duráveis:
/// <code>
///  API ──publica──▶ aikit.ingestao ──▶ worker ──ok──▶ ack (sai da fila)
///                        ▲                 │falhou (tentativa &lt; máx.)
///                        │ TTL vence       ▼
///                        └──────── aikit.ingestao.espera   (fica RetryDelaySeconds e volta: "dead-letter")
///                                          │falhou na última tentativa ou pedido inválido
///                                          ▼
///                                  aikit.ingestao.erros     (DLQ: alguém olha no painel; some em ErrorRetentionDays)
/// </code>
/// Garantias: mensagens persistentes (sobrevivem ao reinício do RabbitMQ), publicação com confirmação do servidor
/// (publisher confirms) e ack manual SÓ depois de indexar ou de mover para outra fila. Resultado: entrega "pelo menos
/// uma vez" (indexar é idempotente, então repetir não estraga nada). prefetch = Concurrency: o RabbitMQ não manda ao
/// worker mais pedidos do que ele processa ao mesmo tempo, e os outros ficam para outro worker (escala horizontal).
/// </summary>
public sealed class RabbitMqIngestQueue : IIngestQueue, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Quanto o desligamento espera os pedidos em andamento terminarem de confirmar (ack) ou mudar de fila.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    private readonly RabbitMqIngestOptions _o;
    private readonly IngestOptions _ingest;
    private readonly ILogger _log;
    private readonly ConnectionFactory _factory;
    private readonly SemaphoreSlim _connect = new(1, 1);
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private IConnection? _connection;
    private IChannel? _publish;

    public RabbitMqIngestQueue(IOptions<RabbitMqIngestOptions> options, IOptions<IngestOptions> ingest, ILogger<RabbitMqIngestQueue> log)
    {
        _o = options.Value;
        _ingest = ingest.Value;
        _log = log;
        if (string.IsNullOrWhiteSpace(_o.ConnectionString))
            throw new InvalidOperationException(
                $"{RabbitMqIngestOptions.SectionName}:ConnectionString vazio. Defina por variável de ambiente " +
                "(AiKit__Ingest__RabbitMQ__ConnectionString) ou user-secrets.");
        _factory = new ConnectionFactory
        {
            Uri = new Uri(_o.ConnectionString),
            ClientProvidedName = "aikit-ingestao",
            // Reconexão feita aqui (laço do ConsumeAsync e nova conexão ao publicar): um modelo mental só, sem
            // consumidor duplicado entre a recuperação automática e a nossa.
            AutomaticRecoveryEnabled = false,
        };
    }

    public string Name => "rabbitmq";

    public string QueueName => _o.Queue;
    public string RetryQueueName => _o.Queue + ".espera";
    public string ErrorQueueName => _o.Queue + ".erros";

    public async ValueTask EnqueueAsync(IngestJob job, CancellationToken ct = default)
    {
        await PublishAsync(QueueName, job, error: null, ct);
        AiKitTelemetry.IngestEnqueued.Add(1, new TagList { { "aikit.ingest.queue", Name }, { "aikit.ingest.kind", job.Kind } });
    }

    public async Task ConsumeAsync(Func<IngestJob, CancellationToken, Task> handler, CancellationToken ct)
    {
        var wait = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var connection = await ConnectionAsync(ct);
                var concurrency = (ushort)Math.Clamp(_ingest.Concurrency, 1, 64);
                await using var channel = await connection.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: false, publisherConfirmationTrackingEnabled: false,
                        consumerDispatchConcurrency: concurrency), ct);
                await DeclareAsync(channel, ct);
                await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: concurrency, global: false, ct);

                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                channel.ChannelShutdownAsync += (_, _) => { closed.TrySetResult(); return Task.CompletedTask; };
                var consumer = new AsyncEventingBasicConsumer(channel);
                var running = new InFlight();
                consumer.ReceivedAsync += async (_, delivery) =>
                {
                    running.Enter();
                    try { await HandleAsync(channel, delivery, handler, ct); }
                    finally { running.Exit(); }
                };
                var consumerTag = await channel.BasicConsumeAsync(QueueName, autoAck: false, consumer, ct);

                _log.LogInformation("Fila de indexação (rabbitmq): consumindo {Fila} (prefetch {N}).", QueueName, concurrency);
                wait = TimeSpan.FromSeconds(1);
                try
                {
                    await closed.Task.WaitAsync(ct);   // até cancelar ou o canal/conexão cair
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    await DrainAsync(channel, consumerTag, running);
                    return;
                }
                _log.LogWarning("Fila de indexação (rabbitmq): conexão perdida; reconectando…");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is BrokerUnreachableException or AlreadyClosedException or OperationInterruptedException
                                           or System.Net.Sockets.SocketException or TimeoutException or IOException)
            {
                _log.LogWarning("Fila de indexação (rabbitmq): indisponível ({Tipo}); nova tentativa em {Segundos} s.", ex.GetType().Name, (int)wait.TotalSeconds);
            }
            await ResetConnectionAsync();
            try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { return; }
            wait = TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds * 2, 30));
        }
    }

    /// <summary>
    /// Desligando: para de receber e espera quem já começou. Fechar o canal antes do ack faria o RabbitMQ entregar
    /// de novo um pedido já resolvido (e um pedido que já foi para a fila de erros apareceria nas duas filas).
    /// </summary>
    private async Task DrainAsync(IChannel channel, string consumerTag, InFlight running)
    {
        using var limit = new CancellationTokenSource(DrainTimeout);
        try
        {
            await channel.BasicCancelAsync(consumerTag, noWait: false, limit.Token);
            await running.WhenEmptyAsync(limit.Token);
        }
        catch (Exception ex)
        {
            // Sem conexão ou sem tempo: o que ficou sem ack volta para a fila e é indexado de novo (não se perde)
            _log.LogWarning("Fila de indexação (rabbitmq): desliguei com pedido em andamento ({Tipo}); ele volta para a fila.", ex.GetType().Name);
        }
    }

    /// <summary>Quantos pedidos estão sendo tratados neste canal.</summary>
    private sealed class InFlight
    {
        private int _count;
        public void Enter() => Interlocked.Increment(ref _count);
        public void Exit() => Interlocked.Decrement(ref _count);
        public async Task WhenEmptyAsync(CancellationToken ct)
        {
            while (Volatile.Read(ref _count) > 0) await Task.Delay(20, ct);
        }
    }

    private async Task HandleAsync(IChannel channel, BasicDeliverEventArgs delivery, Func<IngestJob, CancellationToken, Task> handler, CancellationToken ct)
    {
        // Chegou durante o desligamento: fica sem ack e o RabbitMQ devolve para a fila quando o canal fechar
        if (ct.IsCancellationRequested) return;

        // Depois que o trabalho terminou, registrar o resultado (mover, ack) não obedece mais ao "desligar":
        // cancelar entre a cópia e o ack duplicaria o pedido. Quem limita o tempo é o DrainAsync, fechando o canal.
        var settle = CancellationToken.None;
        IngestJob? job = null;
        try { job = JsonSerializer.Deserialize<IngestJob>(delivery.Body.Span, Json); }
        catch (JsonException) { }

        if (job is null)
        {
            // Mensagem ilegível nunca vai dar certo: tira da fila principal (sem repetir) e guarda nos erros
            await PublishRawAsync(ErrorQueueName, delivery.Body, "MensagemIlegivel", settle);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, settle);
            return;
        }

        try
        {
            await handler(job, ct);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, settle);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Desligando no meio: devolve para a fila, outro worker (ou este, ao voltar) pega
            try { await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, CancellationToken.None); }
            catch (Exception) { /* canal já fechou: o RabbitMQ devolve sozinho a mensagem sem ack */ }
        }
        catch (Exception ex)
        {
            var retry = ex is not IngestRejectedException && job.Attempt < _ingest.MaxAttempts;
            // Primeiro a cópia confirmada na outra fila, depois o ack: se cair no meio, o pior caso é repetir
            if (retry) await PublishAsync(RetryQueueName, job with { Attempt = job.Attempt + 1 }, error: null, settle);
            else await PublishAsync(ErrorQueueName, job, ex.GetType().Name, settle);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, settle);
        }
    }

    /// <summary>Cria as três filas (idempotente: se já existem com os mesmos argumentos, não muda nada).</summary>
    private async Task DeclareAsync(IChannel channel, CancellationToken ct)
    {
        await channel.QueueDeclareAsync(QueueName, durable: true, exclusive: false, autoDelete: false, arguments: null, cancellationToken: ct);
        await channel.QueueDeclareAsync(RetryQueueName, durable: true, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object?>
        {
            // Ninguém consome a fila de espera: a mensagem "vence" e o RabbitMQ a devolve para a fila principal
            ["x-message-ttl"] = (long)TimeSpan.FromSeconds(Math.Max(0.05, _ingest.RetryDelaySeconds)).TotalMilliseconds,
            ["x-dead-letter-exchange"] = "",
            ["x-dead-letter-routing-key"] = QueueName,
        }, cancellationToken: ct);
        await channel.QueueDeclareAsync(ErrorQueueName, durable: true, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object?>
        {
            ["x-message-ttl"] = (long)TimeSpan.FromDays(Math.Max(1, _o.ErrorRetentionDays)).TotalMilliseconds,
        }, cancellationToken: ct);
    }

    private Task PublishAsync(string queue, IngestJob job, string? error, CancellationToken ct) =>
        PublishRawAsync(queue, JsonSerializer.SerializeToUtf8Bytes(job, Json), error, ct, job.Id);

    private async Task PublishRawAsync(string queue, ReadOnlyMemory<byte> body, string? error, CancellationToken ct, string? id = null)
    {
        await _publishLock.WaitAsync(ct);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var channel = await PublishChannelAsync(ct);
                    var props = new BasicProperties
                    {
                        Persistent = true,   // gravada em disco: sobrevive ao reinício do RabbitMQ
                        ContentType = "application/json",
                        MessageId = id,
                        Type = "aikit.ingest",
                    };
                    if (error is not null) props.Headers = new Dictionary<string, object?> { ["x-aikit-erro"] = error };
                    // Com confirmação ligada, só retorna quando o servidor guardou (ou lança se recusar)
                    await channel.BasicPublishAsync("", queue, mandatory: false, props, body, ct);
                    return;
                }
                catch (Exception ex) when (attempt == 1 && ex is AlreadyClosedException or OperationInterruptedException or IOException)
                {
                    await ResetConnectionAsync();   // conexão velha: tenta uma vez com uma nova
                }
            }
        }
        finally
        {
            _publishLock.Release();
        }
    }

    private async Task<IChannel> PublishChannelAsync(CancellationToken ct)
    {
        if (_publish is { IsOpen: true }) return _publish;
        var connection = await ConnectionAsync(ct);
        _publish = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
        await DeclareAsync(_publish, ct);
        return _publish;
    }

    private async Task<IConnection> ConnectionAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true }) return _connection;
        await _connect.WaitAsync(ct);
        try
        {
            if (_connection is { IsOpen: true }) return _connection;
            if (_connection is not null) await _connection.DisposeAsync();
            _connection = await _factory.CreateConnectionAsync(ct);
            return _connection;
        }
        finally
        {
            _connect.Release();
        }
    }

    private async Task ResetConnectionAsync()
    {
        await _connect.WaitAsync();
        try
        {
            try { if (_publish is not null) await _publish.DisposeAsync(); } catch (Exception) { }
            try { if (_connection is not null) await _connection.DisposeAsync(); } catch (Exception) { }
            _publish = null;
            _connection = null;
        }
        finally
        {
            _connect.Release();
        }
    }

    public async ValueTask DisposeAsync() => await ResetConnectionAsync();
}
