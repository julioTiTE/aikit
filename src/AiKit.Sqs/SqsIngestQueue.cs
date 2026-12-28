using System.Diagnostics;
using System.Text.Json;
using AiKit.Core;
using AiKit.Rag;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.Sqs;

/// <summary>
/// Fila de indexação no Amazon SQS. As filas são criadas pelo Terraform (infra/terraform), não pelo código.
/// <para>
/// O SQS não tem "ack" como o RabbitMQ. O ciclo de uma mensagem:
/// <list type="number">
/// <item>o worker RECEBE (long polling) e a mensagem fica invisível para os outros pelo "visibility timeout";</item>
/// <item>deu certo: o worker APAGA a mensagem;</item>
/// <item>falha passageira: o worker NÃO apaga e muda a invisibilidade para RetryDelaySeconds: ela reaparece depois;</item>
/// <item>recebida mais de maxReceiveCount vezes (redrive policy do Terraform): o próprio SQS move para a fila de erros;</item>
/// <item>pedido sem solução (<see cref="IngestRejectedException"/>, mensagem ilegível): vai direto para os erros.</item>
/// </list>
/// A tentativa vem do atributo ApproximateReceiveCount (o SQS conta quantas vezes entregou). Entrega "pelo menos uma vez",
/// como no RabbitMQ: indexar é idempotente.
/// </para>
/// </summary>
public sealed class SqsIngestQueue : IIngestQueue
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IAmazonSQS _sqs;
    private readonly SqsIngestOptions _o;
    private readonly IngestOptions _ingest;
    private readonly ILogger _log;
    private string? _queueUrl;
    private string? _dlqUrl;
    private bool _dlqResolved;

    public SqsIngestQueue(IAmazonSQS sqs, IOptions<SqsIngestOptions> options, IOptions<IngestOptions> ingest, ILogger<SqsIngestQueue> log)
    {
        _sqs = sqs;
        _o = options.Value;
        _ingest = ingest.Value;
        _log = log;
        if (string.IsNullOrWhiteSpace(_o.QueueUrl) && string.IsNullOrWhiteSpace(_o.QueueName))
            throw new InvalidOperationException(
                $"{SqsIngestOptions.SectionName}: informe QueueUrl (saída fila_url do Terraform) ou QueueName " +
                "(variável AiKit__Ingest__Sqs__QueueUrl).");
    }

    public string Name => "sqs";

    public async ValueTask EnqueueAsync(IngestJob job, CancellationToken ct = default)
    {
        var url = await QueueUrlAsync(ct);
        await _sqs.SendMessageAsync(new SendMessageRequest(url, JsonSerializer.Serialize(job with { Attempt = 1 }, Json)), ct);
        AiKitTelemetry.IngestEnqueued.Add(1, new TagList { { "aikit.ingest.queue", Name }, { "aikit.ingest.kind", job.Kind } });
    }

    public async Task ConsumeAsync(Func<IngestJob, CancellationToken, Task> handler, CancellationToken ct)
    {
        var concurrency = Math.Clamp(_ingest.Concurrency, 1, 10);   // o SQS entrega até 10 por chamada
        var wait = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var url = await QueueUrlAsync(ct);
                var response = await _sqs.ReceiveMessageAsync(new ReceiveMessageRequest
                {
                    QueueUrl = url,
                    MaxNumberOfMessages = concurrency,
                    WaitTimeSeconds = Math.Clamp(_o.WaitTimeSeconds, 0, 20),
                    MessageSystemAttributeNames = ["ApproximateReceiveCount"],
                }, ct);
                // AWSSDK v4: lista vazia pode vir nula
                var messages = response.Messages ?? [];
                await Parallel.ForEachAsync(messages, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct },
                    async (m, t) => await HandleAsync(url, m, handler, t));
                wait = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or HttpRequestException)
            {
                _log.LogWarning("Fila de indexação (sqs): indisponível ({Tipo}); nova tentativa em {Segundos} s.", ex.GetType().Name, (int)wait.TotalSeconds);
                try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { return; }
                wait = TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds * 2, 30));
            }
        }
    }

    private async Task HandleAsync(string url, Message message, Func<IngestJob, CancellationToken, Task> handler, CancellationToken ct)
    {
        IngestJob? job = null;
        try { job = JsonSerializer.Deserialize<IngestJob>(message.Body, Json); }
        catch (JsonException) { }

        if (job is null)
        {
            await MoveToErrorsAsync(url, message, "MensagemIlegivel", CancellationToken.None);
            return;
        }

        var attempt = message.Attributes is { } attrs && attrs.TryGetValue("ApproximateReceiveCount", out var n) && int.TryParse(n, out var count)
            ? count : job.Attempt;
        job = job with { Attempt = attempt };

        try
        {
            await handler(job, ct);
            await _sqs.DeleteMessageAsync(url, message.ReceiptHandle, CancellationToken.None);   // o "ack" do SQS: o trabalho já foi feito, desligar não cancela
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ReleaseAsync(url, message, TimeSpan.Zero);   // desligando: devolve já para outro worker
        }
        catch (IngestRejectedException ex)
        {
            // Sem o ct: cancelar entre copiar para os erros e apagar deixaria o pedido nas duas filas
            await MoveToErrorsAsync(url, message, ex.GetType().Name, CancellationToken.None);
        }
        catch (Exception)
        {
            // Não apaga: reaparece depois da espera. Passou de maxReceiveCount, o SQS move para os erros sozinho.
            await ReleaseAsync(url, message, TimeSpan.FromSeconds(Math.Max(0, _ingest.RetryDelaySeconds)));
        }
    }

    /// <summary>Muda quando a mensagem volta a ser visível (0 = já). Falhar aqui não é grave: ela volta no tempo normal.</summary>
    private async Task ReleaseAsync(string url, Message message, TimeSpan delay)
    {
        try
        {
            await _sqs.ChangeMessageVisibilityAsync(url, message.ReceiptHandle, (int)Math.Min(delay.TotalSeconds, 43200), CancellationToken.None);
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or HttpRequestException)
        {
            _log.LogDebug("Fila de indexação (sqs): não mudei a visibilidade ({Tipo}); a mensagem volta no tempo da fila.", ex.GetType().Name);
        }
    }

    /// <summary>Pedido que nunca vai dar certo: copia para a fila de erros (com o tipo do erro) e apaga da principal.</summary>
    private async Task MoveToErrorsAsync(string url, Message message, string error, CancellationToken ct)
    {
        var dlq = await DeadLetterUrlAsync(url, ct);
        if (dlq is null)
        {
            _log.LogWarning("Fila de indexação (sqs): pedido recusado ({Tipo}) e sem fila de erros configurada; descartado.", error);
        }
        else
        {
            await _sqs.SendMessageAsync(new SendMessageRequest(dlq, message.Body)
            {
                MessageAttributes = new Dictionary<string, MessageAttributeValue>
                {
                    ["aikit-erro"] = new() { DataType = "String", StringValue = error },
                },
            }, ct);
        }
        await _sqs.DeleteMessageAsync(url, message.ReceiptHandle, ct);
    }

    private async Task<string> QueueUrlAsync(CancellationToken ct)
    {
        if (_queueUrl is not null) return _queueUrl;
        _queueUrl = !string.IsNullOrWhiteSpace(_o.QueueUrl)
            ? _o.QueueUrl
            : (await _sqs.GetQueueUrlAsync(_o.QueueName, ct)).QueueUrl;
        return _queueUrl;
    }

    /// <summary>Fila de erros: a configurada ou a da redrive policy (o Terraform liga as duas).</summary>
    private async Task<string?> DeadLetterUrlAsync(string url, CancellationToken ct)
    {
        if (_dlqResolved) return _dlqUrl;
        if (!string.IsNullOrWhiteSpace(_o.DeadLetterQueueUrl))
        {
            _dlqUrl = _o.DeadLetterQueueUrl;
        }
        else
        {
            var attrs = await _sqs.GetQueueAttributesAsync(new GetQueueAttributesRequest(url, ["RedrivePolicy"]), ct);
            if (attrs.Attributes is { } a && a.TryGetValue("RedrivePolicy", out var policy))
            {
                using var doc = JsonDocument.Parse(policy);
                var arn = doc.RootElement.GetProperty("deadLetterTargetArn").GetString();
                var name = arn?[(arn.LastIndexOf(':') + 1)..];
                if (!string.IsNullOrEmpty(name)) _dlqUrl = (await _sqs.GetQueueUrlAsync(name, ct)).QueueUrl;
            }
        }
        _dlqResolved = true;
        return _dlqUrl;
    }
}
