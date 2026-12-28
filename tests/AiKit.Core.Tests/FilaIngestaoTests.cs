using AiKit.RabbitMQ;
using AiKit.Rag;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace AiKit.Core.Tests;

/// <summary>Só roda com um RabbitMQ de verdade: variável AIKIT_TEST_RABBITMQ (o CI sobe um). Sem ela, fica "pulado".</summary>
public sealed class RabbitFactAttribute : FactAttribute
{
    public RabbitFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AIKIT_TEST_RABBITMQ")))
            Skip = "Sem RabbitMQ: defina AIKIT_TEST_RABBITMQ para rodar.";
    }
}

/// <summary>Fila de indexação: a API só coloca o pedido; o worker indexa, repete o que falhou e separa o que não tem jeito.</summary>
public class FilaIngestaoTests : IDisposable
{
    private readonly string _pasta = Path.Combine(Path.GetTempPath(), $"aikit-fila-{Guid.NewGuid():N}");

    public FilaIngestaoTests() => Directory.CreateDirectory(Path.Combine(_pasta, "docs"));

    public void Dispose()
    {
        try { Directory.Delete(_pasta, recursive: true); } catch (IOException) { }
    }

    private static IOptions<IngestOptions> Opcoes(int tentativas = 3, double espera = 0, string pasta = "docs") =>
        Options.Create(new IngestOptions { MaxAttempts = tentativas, RetryDelaySeconds = espera, AllowedFolder = pasta });

    private static InProcessIngestQueue FilaMemoria(IOptions<IngestOptions> o) => new(o, NullLogger<InProcessIngestQueue>.Instance);

    /// <summary>Roda o consumidor até a condição valer (ou 5 s) e para.</summary>
    private static async Task Consumir(IIngestQueue fila, Func<IngestJob, CancellationToken, Task> handler, Func<bool> ate)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var consumo = fila.ConsumeAsync(handler, cts.Token);
        for (var i = 0; i < 300 && !ate(); i++) await Task.Delay(50);
        await cts.CancelAsync();
        await consumo;
        Assert.True(ate(), "a fila não chegou ao estado esperado a tempo");
    }

    private (IngestProcessor Processor, FileVectorStore Store) Processador(IIngestQueue fila, IOptions<IngestOptions> o)
    {
        var ragOpts = Options.Create(new RagOptions { FilePath = Path.Combine(_pasta, "base.json"), SystemPrompt = "teste" });
        var store = new FileVectorStore(ragOpts);
        var rag = new RagService(new ChatNulo(), new EmbeddingFixo(), store, ragOpts);
        return (new IngestProcessor(rag, fila, o, new Ambiente(_pasta), NullLogger<IngestProcessor>.Instance), store);
    }

    [Fact]
    public async Task Pedido_de_texto_na_fila_vira_fonte_na_base()
    {
        var o = Opcoes();
        var fila = FilaMemoria(o);
        var (processor, store) = Processador(fila, o);

        await fila.EnqueueAsync(IngestJob.ForText("manual.md", "# Manual\n\nComo cadastrar um usuário no sistema."));
        var fontes = 0;
        await Consumir(fila, async (job, ct) => { await processor.ProcessAsync(job, ct); fontes = (await store.ListSourcesAsync(ct)).Count; }, () => fontes == 1);

        Assert.Equal("manual.md", (await store.ListSourcesAsync()).Single().Source);
    }

    [Fact]
    public async Task Pedido_de_arquivo_le_da_pasta_permitida()
    {
        var o = Opcoes();
        var fila = FilaMemoria(o);
        var (processor, store) = Processador(fila, o);
        var arquivo = Path.Combine(_pasta, "docs", "portaria.txt");
        File.WriteAllText(arquivo, "Portaria fictícia sobre horários de atendimento.");

        await fila.EnqueueAsync(IngestJob.ForFile(arquivo));
        var pronto = false;
        await Consumir(fila, async (job, ct) => { await processor.ProcessAsync(job, ct); pronto = true; }, () => pronto);

        Assert.Equal("portaria.txt", (await store.ListSourcesAsync()).Single().Source);
    }

    [Fact]
    public async Task Falha_passageira_e_repetida_ate_dar_certo()
    {
        var fila = FilaMemoria(Opcoes(tentativas: 3));
        var tentativas = new List<int>();
        var ok = false;

        await fila.EnqueueAsync(IngestJob.ForText("a.md", "texto"));
        await Consumir(fila, (job, _) =>
        {
            tentativas.Add(job.Attempt);
            if (job.Attempt < 3) throw new HttpRequestException("Ollama reiniciando");
            ok = true;
            return Task.CompletedTask;
        }, () => ok);

        Assert.Equal(new[] { 1, 2, 3 }, tentativas);
        Assert.Empty(fila.Failures);
    }

    [Fact]
    public async Task Esgotadas_as_tentativas_o_pedido_vai_para_os_erros_sem_o_conteudo()
    {
        var fila = FilaMemoria(Opcoes(tentativas: 2));
        await fila.EnqueueAsync(IngestJob.ForText("b.md", "texto com CPF 529.982.247-25"));

        await Consumir(fila, (_, _) => throw new HttpRequestException("caiu de novo: 529.982.247-25"), () => fila.Failures.Count == 1);

        var erro = fila.Failures.Single();
        Assert.Equal(("b.md", 2, "HttpRequestException"), (erro.Source, erro.Attempts, erro.Error));
        Assert.DoesNotContain("529", erro.ToString());   // só metadados: nem texto do pedido nem mensagem da exceção
    }

    [Fact]
    public async Task Pedido_recusado_nao_e_repetido()
    {
        var fila = FilaMemoria(Opcoes(tentativas: 5));
        var chamadas = 0;
        await fila.EnqueueAsync(IngestJob.ForText("c.md", "texto"));

        await Consumir(fila, (_, _) => { chamadas++; throw new IngestRejectedException("inválido"); }, () => fila.Failures.Count == 1);

        Assert.Equal(1, chamadas);
        Assert.Equal(1, fila.Failures.Single().Attempts);
    }

    [Theory]
    [InlineData("../segredo.txt")]                 // sai da pasta com ".."
    [InlineData("../docs-irmaos/x.txt")]           // pasta com nome parecido, fora da permitida
    [InlineData("docs/planilha.xlsx")]             // tipo não suportado
    public void Arquivo_fora_da_pasta_ou_de_tipo_estranho_e_recusado(string relativo)
    {
        var o = Opcoes();
        var (processor, _) = Processador(FilaMemoria(o), o);
        var caminho = Path.GetFullPath(Path.Combine(_pasta, "docs", relativo.Replace("docs/", "")));
        Assert.Throws<IngestRejectedException>(() => processor.AllowedPath(caminho));
    }

    [Fact]
    public void Sem_pasta_permitida_pedidos_de_arquivo_ficam_desligados()
    {
        var o = Opcoes(pasta: "");
        var (processor, _) = Processador(FilaMemoria(o), o);
        File.WriteAllText(Path.Combine(_pasta, "docs", "ok.md"), "x");
        Assert.Throws<IngestRejectedException>(() => processor.AllowedPath(Path.Combine(_pasta, "docs", "ok.md")));
    }

    [Fact]
    public async Task Com_RunWorker_falso_este_processo_so_publica()
    {
        var o = Options.Create(new IngestOptions { RunWorker = false });
        var fila = FilaMemoria(o);
        var (processor, _) = Processador(fila, o);
        var worker = new IngestWorker(fila, processor, o, NullLogger<IngestWorker>.Instance);

        await fila.EnqueueAsync(IngestJob.ForText("d.md", "texto"));
        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, fila.Pending);   // ninguém consumiu
    }

    [Fact]
    public async Task RabbitMQ_fora_do_ar_falha_ao_enfileirar_sem_travar()
    {
        var fila = new RabbitMqIngestQueue(
            Options.Create(new RabbitMqIngestOptions { ConnectionString = "amqp://guest:guest@127.0.0.1:1/" }),
            Opcoes(), NullLogger<RabbitMqIngestQueue>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await Assert.ThrowsAnyAsync<Exception>(async () => await fila.EnqueueAsync(IngestJob.ForText("e.md", "x"), cts.Token));
        Assert.False(cts.IsCancellationRequested, "deveria falhar logo, não esperar o tempo todo");
    }

    // ─────────── RabbitMQ de verdade ───────────

    private static RabbitMqIngestQueue FilaRabbit(string nome, IOptions<IngestOptions> o) => new(
        Options.Create(new RabbitMqIngestOptions { ConnectionString = Environment.GetEnvironmentVariable("AIKIT_TEST_RABBITMQ")!, Queue = nome }),
        o, NullLogger<RabbitMqIngestQueue>.Instance);

    /// <summary>Quantas mensagens estão paradas numa fila (consulta "passiva": não cria nem muda nada).</summary>
    private static async Task<uint> Mensagens(string fila)
    {
        var factory = new ConnectionFactory { Uri = new Uri(Environment.GetEnvironmentVariable("AIKIT_TEST_RABBITMQ")!) };
        await using var conexao = await factory.CreateConnectionAsync();
        await using var canal = await conexao.CreateChannelAsync();
        return (await canal.QueueDeclarePassiveAsync(fila)).MessageCount;
    }

    private static async Task Apagar(params string[] filas)
    {
        var factory = new ConnectionFactory { Uri = new Uri(Environment.GetEnvironmentVariable("AIKIT_TEST_RABBITMQ")!) };
        await using var conexao = await factory.CreateConnectionAsync();
        await using var canal = await conexao.CreateChannelAsync();
        foreach (var f in filas) await canal.QueueDeleteAsync(f, ifUnused: false, ifEmpty: false);
    }

    [RabbitFact]
    public async Task RabbitMQ_entrega_o_pedido_ao_worker_e_confirma()
    {
        var nome = "teste." + Guid.NewGuid().ToString("N")[..8];
        var o = Opcoes();
        await using var api = FilaRabbit(nome, o);      // quem publica
        await using var worker = FilaRabbit(nome, o);   // quem consome (outra conexão, como outro processo)
        var recebidos = new List<IngestJob>();
        try
        {
            await api.EnqueueAsync(IngestJob.ForText("manual.md", "Como cadastrar um usuário."));
            await Consumir(worker, (job, _) => { lock (recebidos) recebidos.Add(job); return Task.CompletedTask; }, () => recebidos.Count == 1);

            Assert.Equal(("manual.md", "Como cadastrar um usuário.", 1), (recebidos[0].Source, recebidos[0].Text, recebidos[0].Attempt));
            Assert.Equal(0u, await Mensagens(nome));   // ack: saiu da fila
        }
        finally { await Apagar(nome, nome + ".espera", nome + ".erros"); }
    }

    [RabbitFact]
    public async Task RabbitMQ_repete_pela_fila_de_espera_e_depois_manda_para_os_erros()
    {
        var nome = "teste." + Guid.NewGuid().ToString("N")[..8];
        var o = Opcoes(tentativas: 3, espera: 0.3);
        await using var fila = FilaRabbit(nome, o);
        var tentativas = new List<int>();
        try
        {
            await fila.EnqueueAsync(IngestJob.ForText("falha.md", "texto"));
            await Consumir(fila, (job, _) => { lock (tentativas) tentativas.Add(job.Attempt); throw new HttpRequestException("fora"); },
                () => { lock (tentativas) return tentativas.Count == 3; });
            await Task.Delay(300);   // a última cópia chega à fila de erros

            Assert.Equal(new[] { 1, 2, 3 }, tentativas);
            Assert.Equal(1u, await Mensagens(nome + ".erros"));
            Assert.Equal(0u, await Mensagens(nome));
        }
        finally { await Apagar(nome, nome + ".espera", nome + ".erros"); }
    }

    /// <summary>O worker é desligado no instante em que o pedido termina: não pode sobrar cópia na fila principal.</summary>
    [RabbitFact]
    public async Task RabbitMQ_desligar_logo_depois_do_trabalho_nao_duplica_o_pedido()
    {
        var nome = "teste." + Guid.NewGuid().ToString("N")[..8];
        await using var fila = FilaRabbit(nome, Opcoes(tentativas: 1));
        try
        {
            for (uint i = 1; i <= 20; i++)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await fila.EnqueueAsync(IngestJob.ForText($"doc{i}.md", "texto"));
                var falha = i % 2 == 0;
                await fila.ConsumeAsync((_, _) =>
                {
                    cts.Cancel();
                    return falha ? throw new HttpRequestException("fora") : Task.CompletedTask;
                }, cts.Token);
                Assert.Equal(0u, await Mensagens(nome));
                Assert.Equal(i / 2, await Mensagens(nome + ".erros"));
            }
        }
        finally { await Apagar(nome, nome + ".espera", nome + ".erros"); }
    }

    [RabbitFact]
    public async Task RabbitMQ_dois_workers_dividem_a_fila()
    {
        var nome = "teste." + Guid.NewGuid().ToString("N")[..8];
        var o = Opcoes();
        await using var api = FilaRabbit(nome, o);
        await using var w1 = FilaRabbit(nome, o);
        await using var w2 = FilaRabbit(nome, o);
        var porWorker = new int[2];
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            // Cada pedido "demora": com prefetch 1, o RabbitMQ entrega o próximo ao worker que estiver livre
            var c1 = w1.ConsumeAsync(async (_, ct) => { await Task.Delay(100, ct); Interlocked.Increment(ref porWorker[0]); }, cts.Token);
            var c2 = w2.ConsumeAsync(async (_, ct) => { await Task.Delay(100, ct); Interlocked.Increment(ref porWorker[1]); }, cts.Token);
            await Task.Delay(500);   // os dois assinam a fila
            for (var i = 0; i < 10; i++) await api.EnqueueAsync(IngestJob.ForText($"doc{i}.md", "texto"));
            for (var i = 0; i < 100 && porWorker.Sum() < 10; i++) await Task.Delay(50);
            await cts.CancelAsync();
            await Task.WhenAll(c1, c2);

            Assert.Equal(10, porWorker.Sum());
            Assert.True(porWorker[0] > 0 && porWorker[1] > 0, $"um worker ficou parado: {porWorker[0]} x {porWorker[1]}");
        }
        finally { await Apagar(nome, nome + ".espera", nome + ".erros"); }
    }

    // ─────────── dublês ───────────

    private sealed class Ambiente(string raiz) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testes";
        public string ApplicationName { get; set; } = "AiKit.Testes";
        public string ContentRootPath { get; set; } = raiz;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class EmbeddingFixo : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ChatNulo : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
