using AiKit.Rag;
using AiKit.Sqs;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

/// <summary>Só roda com um SQS compatível (ElasticMQ ou LocalStack): variável AIKIT_TEST_SQS com o endereço. O CI sobe um ElasticMQ.</summary>
public sealed class SqsFactAttribute : FactAttribute
{
    public SqsFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AIKIT_TEST_SQS")))
            Skip = "Sem SQS: defina AIKIT_TEST_SQS (ex.: http://localhost:9324) para rodar.";
    }
}

/// <summary>Fila de indexação no SQS: apagar é o "ack"; não apagar faz voltar; a redrive policy manda para os erros.</summary>
public class FilaSqsTests
{
    private static IOptions<IngestOptions> Opcoes(int tentativas = 3, double espera = 0) =>
        Options.Create(new IngestOptions { MaxAttempts = tentativas, RetryDelaySeconds = espera });

    private static AmazonSQSClient Cliente(string endereco, int repeticoes = 2) => new(
        new BasicAWSCredentials("teste", "teste"),   // emulador: qualquer credencial serve
        new AmazonSQSConfig { ServiceURL = endereco, AuthenticationRegion = "us-east-1", MaxErrorRetry = repeticoes });

    [Fact]
    public void Sem_fila_configurada_explica_o_que_falta()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new SqsIngestQueue(Cliente("http://127.0.0.1:1"),
            Options.Create(new SqsIngestOptions()), Opcoes(), NullLogger<SqsIngestQueue>.Instance));
        Assert.Contains("AiKit__Ingest__Sqs__QueueUrl", ex.Message);
    }

    [Fact]
    public async Task SQS_fora_do_ar_falha_ao_enfileirar_sem_travar()
    {
        var fila = new SqsIngestQueue(Cliente("http://127.0.0.1:1", repeticoes: 0),
            Options.Create(new SqsIngestOptions { QueueUrl = "http://127.0.0.1:1/000000000000/nada" }), Opcoes(), NullLogger<SqsIngestQueue>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Assert.ThrowsAnyAsync<Exception>(async () => await fila.EnqueueAsync(IngestJob.ForText("a.md", "x"), cts.Token));
        Assert.False(cts.IsCancellationRequested, "deveria falhar logo, não esperar o tempo todo");
    }

    [Fact]
    public void Registro_troca_a_fila_em_memoria_pelo_SQS_em_qualquer_ordem()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AiKit:Ingest:Sqs:QueueName"] = "aikit-ingestao",
        }).Build();
        var antes = new ServiceCollection().AddAiKitIngestSqs(config).AddAiKitIngest(config);
        var depois = new ServiceCollection().AddAiKitIngest(config).AddAiKitIngestSqs(config);
        foreach (var services in new[] { antes, depois })
            Assert.NotNull(Assert.Single(services, d => d.ServiceType == typeof(IIngestQueue)).ImplementationFactory);
    }

    /// <summary>SQS dublê: entrega um pedido e, como o de verdade, recusa chamadas com o token já cancelado.</summary>
    private sealed class SqsDuble(string corpo) : AmazonSQSClient(new Amazon.Runtime.BasicAWSCredentials("x", "x"), new AmazonSQSConfig { ServiceURL = "http://127.0.0.1:1" })
    {
        public List<string> Apagadas { get; } = [];
        public List<string> Copiadas { get; } = [];

        public override Task<ReceiveMessageResponse> ReceiveMessageAsync(ReceiveMessageRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReceiveMessageResponse { Messages = [new Message { Body = corpo, ReceiptHandle = "r1" }] });

        public override Task<SendMessageResponse> SendMessageAsync(SendMessageRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Copiadas.Add(request.QueueUrl);
            return Task.FromResult(new SendMessageResponse());
        }

        public override Task<DeleteMessageResponse> DeleteMessageAsync(string queueUrl, string receiptHandle, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Apagadas.Add(receiptHandle);
            return Task.FromResult(new DeleteMessageResponse());
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Desligar_logo_depois_do_trabalho_ainda_apaga_o_pedido(bool recusado)
    {
        using var sqs = new SqsDuble(System.Text.Json.JsonSerializer.Serialize(IngestJob.ForText("a.md", "texto"),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        var fila = new SqsIngestQueue(sqs, Options.Create(new SqsIngestOptions { QueueUrl = "http://f", DeadLetterQueueUrl = "http://erros" }),
            Opcoes(), NullLogger<SqsIngestQueue>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await fila.ConsumeAsync((_, _) =>
        {
            cts.Cancel();
            return recusado ? throw new IngestRejectedException("fora da pasta") : Task.CompletedTask;
        }, cts.Token);

        Assert.Equal(["r1"], sqs.Apagadas);
        Assert.Equal(recusado ? 1 : 0, sqs.Copiadas.Count);
    }

    // ─────────── SQS de verdade (ElasticMQ no CI) ───────────

    private static string Endereco => Environment.GetEnvironmentVariable("AIKIT_TEST_SQS")!;

    /// <summary>Cria fila + fila de erros com redrive policy (o que o Terraform faz em infra/terraform/sqs.tf).</summary>
    private static async Task<(string Fila, string Erros)> CriarFilas(AmazonSQSClient sqs, int maxRecebimentos)
    {
        var nome = "teste-" + Guid.NewGuid().ToString("N")[..8];
        var erros = (await sqs.CreateQueueAsync(nome + "-erros")).QueueUrl;
        var arn = (await sqs.GetQueueAttributesAsync(erros, ["QueueArn"])).Attributes["QueueArn"];
        var fila = (await sqs.CreateQueueAsync(new CreateQueueRequest(nome)
        {
            Attributes = new Dictionary<string, string>
            {
                ["VisibilityTimeout"] = "30",
                ["RedrivePolicy"] = $$"""{"deadLetterTargetArn":"{{arn}}","maxReceiveCount":"{{maxRecebimentos}}"}""",
            },
        })).QueueUrl;
        return (fila, erros);
    }

    private static async Task<int> Mensagens(AmazonSQSClient sqs, string url)
    {
        var a = (await sqs.GetQueueAttributesAsync(url, ["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible"])).Attributes;
        return int.Parse(a["ApproximateNumberOfMessages"]) + int.Parse(a["ApproximateNumberOfMessagesNotVisible"]);
    }

    private static SqsIngestQueue Fila(AmazonSQSClient sqs, string url, IOptions<IngestOptions> o) => new(sqs,
        Options.Create(new SqsIngestOptions { QueueUrl = url, WaitTimeSeconds = 1 }), o, NullLogger<SqsIngestQueue>.Instance);

    private static async Task Consumir(IIngestQueue fila, Func<IngestJob, CancellationToken, Task> handler, Func<bool> ate)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var consumo = fila.ConsumeAsync(handler, cts.Token);
        for (var i = 0; i < 400 && !ate(); i++) await Task.Delay(50);
        await cts.CancelAsync();
        await consumo;
        Assert.True(ate(), "a fila não chegou ao estado esperado a tempo");
    }

    [SqsFact]
    public async Task SQS_entrega_o_pedido_e_apaga_depois_de_indexar()
    {
        using var sqs = Cliente(Endereco);
        var (url, erros) = await CriarFilas(sqs, 3);
        try
        {
            var fila = Fila(sqs, url, Opcoes());
            await fila.EnqueueAsync(IngestJob.ForText("manual.md", "Como cadastrar um usuário."));
            IngestJob? recebido = null;
            await Consumir(fila, (job, _) => { recebido = job; return Task.CompletedTask; }, () => recebido is not null);
            await Task.Delay(300);

            Assert.Equal(("manual.md", "Como cadastrar um usuário.", 1), (recebido!.Source, recebido.Text, recebido.Attempt));
            Assert.Equal(0, await Mensagens(sqs, url));   // apagada = confirmada
        }
        finally { await sqs.DeleteQueueAsync(url); await sqs.DeleteQueueAsync(erros); }
    }

    [SqsFact]
    public async Task SQS_repete_pela_visibilidade_e_a_redrive_policy_manda_para_os_erros()
    {
        using var sqs = Cliente(Endereco);
        var (url, erros) = await CriarFilas(sqs, maxRecebimentos: 3);
        try
        {
            var fila = Fila(sqs, url, Opcoes(tentativas: 3, espera: 0));
            await fila.EnqueueAsync(IngestJob.ForText("falha.md", "texto"));
            var tentativas = new List<int>();
            // Continua consumindo depois da 3ª: o 4º recebimento é o que faz o SQS mover para os erros
            await Consumir(fila, (job, _) => { lock (tentativas) tentativas.Add(job.Attempt); throw new HttpRequestException("Ollama fora"); },
                () => { lock (tentativas) return tentativas.Count >= 3; });
            for (var i = 0; i < 40 && await Mensagens(sqs, erros) == 0; i++)
                await Consumir(fila, (_, _) => throw new HttpRequestException("fora"), () => true);

            Assert.Equal(new[] { 1, 2, 3 }, tentativas.Take(3));   // tentativa = ApproximateReceiveCount
            Assert.Equal(1, await Mensagens(sqs, erros));
            Assert.Equal(0, await Mensagens(sqs, url));
        }
        finally { await sqs.DeleteQueueAsync(url); await sqs.DeleteQueueAsync(erros); }
    }

    [SqsFact]
    public async Task SQS_pedido_recusado_vai_direto_para_os_erros_com_o_tipo_do_erro()
    {
        using var sqs = Cliente(Endereco);
        var (url, erros) = await CriarFilas(sqs, maxRecebimentos: 5);
        try
        {
            var fila = Fila(sqs, url, Opcoes(tentativas: 5));
            await fila.EnqueueAsync(IngestJob.ForText("invalido.md", "texto"));
            var chamadas = 0;
            await Consumir(fila, (_, _) => { chamadas++; throw new IngestRejectedException("fora da pasta"); }, () => chamadas >= 1);
            for (var i = 0; i < 40 && await Mensagens(sqs, erros) == 0; i++) await Task.Delay(50);

            Assert.Equal(1, chamadas);
            var msg = (await sqs.ReceiveMessageAsync(new ReceiveMessageRequest(erros) { MessageAttributeNames = ["All"], WaitTimeSeconds = 1 })).Messages!.Single();
            Assert.Equal("IngestRejectedException", msg.MessageAttributes["aikit-erro"].StringValue);
            Assert.Equal(0, await Mensagens(sqs, url));
        }
        finally { await sqs.DeleteQueueAsync(url); await sqs.DeleteQueueAsync(erros); }
    }
}
