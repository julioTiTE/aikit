using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using AiKit.AspNetCore;
using AiKit.Core.Security;
using AiKit.Grpc;
using AiKit.Grpc.V1;
using AiKit.Rag;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AiKit.Core.Tests;

/// <summary>gRPC com servidor (Kestrel) e porta de verdade: a parte arriscada é a rede, não o código gerado.</summary>
public class GrpcTests
{
    private const string Chave = "chave-do-faturamento-com-mais-de-24";
    private const string Cpf = "529.982.247-25";   // fictício, com dígito válido

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer curta")]                                // chave fraca nunca vale, mesmo configurada
    [InlineData("Bearer errada-errada-errada-errada")]
    [InlineData(Chave)]                                         // sem "Bearer"
    public async Task Sem_chave_valida_nenhum_metodo_responde(string? header)
    {
        await using var s = await Servidor.Subir();
        var h = new Metadata();
        if (header is not null) h.Add("authorization", header);

        await Falha(StatusCode.Unauthenticated, async () => await s.Ferramentas.ListToolsAsync(new(), h));
        await Falha(StatusCode.Unauthenticated, async () => await s.Ferramentas.CallToolAsync(new() { Name = "somar" }, h));
        await Falha(StatusCode.Unauthenticated, () => s.Perguntar("Qual o prazo?", h));
        Assert.Empty(s.Modelo.Recebido);
    }

    [Fact]
    public async Task Localhost_sem_chave_so_quando_liberado()
    {
        await using var s = await Servidor.Subir(new() { ["AiKit:Grpc:AllowLocalhostWithoutKey"] = "true" });
        Assert.NotEmpty((await s.Ferramentas.ListToolsAsync(new())).Tools);
        // Atrás de um proxy, a conexão é local mas a pessoa não é
        await Falha(StatusCode.Unauthenticated, async () =>
            await s.Ferramentas.ListToolsAsync(new(), new Metadata { { "x-forwarded-for", "10.0.0.9" } }));
    }

    [Fact]
    public async Task Lista_e_chama_so_as_ferramentas_liberadas()
    {
        await using var s = await Servidor.Subir(new() { ["AiKit:Grpc:Tools:0"] = "somar", ["AiKit:Grpc:Tools:1"] = "quebrada" });

        var lista = await s.Ferramentas.ListToolsAsync(new(), s.ComChave);
        Assert.Equal(["somar", "quebrada"], lista.Tools.Select(t => t.Name));
        Assert.Contains("\"integer\"", lista.Tools[0].InputSchemaJson);

        // Inteiro continua inteiro (o motivo de os argumentos irem em JSON)
        Assert.Equal("5", (await s.Ferramentas.CallToolAsync(new() { Name = "somar", ArgumentsJson = """{"a":2,"b":3}""" }, s.ComChave)).Text);
        await Falha(StatusCode.NotFound, async () => await s.Ferramentas.CallToolAsync(new() { Name = "apagar_tudo" }, s.ComChave));
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("{quebrado")]
    [InlineData("""{"a":1,"a":2}""")]
    public async Task Argumento_que_nao_e_objeto_json_e_recusado(string json)
    {
        await using var s = await Servidor.Subir();
        await Falha(StatusCode.InvalidArgument, async () => await s.Ferramentas.CallToolAsync(new() { Name = "somar", ArgumentsJson = json }, s.ComChave));
    }

    [Fact]
    public async Task Audita_quem_e_qual_sem_texto_do_cliente_no_log()
    {
        await using var s = await Servidor.Subir();
        await s.Ferramentas.CallToolAsync(new() { Name = "eco", ArgumentsJson = """{"texto":"PROIBIDO-1"}""" }, s.ComChave);
        await Falha(StatusCode.NotFound, async () => await s.Ferramentas.CallToolAsync(new() { Name = "PROIBIDO-2" }, s.ComChave));
        await Falha(StatusCode.InvalidArgument, async () => await s.Ferramentas.CallToolAsync(new() { Name = "eco", ArgumentsJson = "PROIBIDO-3" }, s.ComChave));
        await s.Perguntar("PROIBIDO-4: qual o prazo?", s.ComChave);

        Assert.Contains(s.Log, l => l.Contains("faturamento chamou eco"));
        Assert.DoesNotContain(s.Log, l => l.Contains("PROIBIDO"));
        Assert.DoesNotContain(s.Log, l => l.Contains(Chave));
    }

    [Fact]
    public async Task Falha_da_ferramenta_nao_vaza_o_motivo_interno()
    {
        await using var s = await Servidor.Subir();
        var ex = await Falha(StatusCode.Internal, async () => await s.Ferramentas.CallToolAsync(new() { Name = "quebrada" }, s.ComChave));
        Assert.DoesNotContain("servidor-interno", ex.ToString());
    }

    [Fact]
    public async Task Pergunta_responde_em_streaming_com_fontes_e_cpf_mascarado()
    {
        await using var s = await Servidor.Subir();
        var eventos = await s.Perguntar($"Meu CPF é {Cpf}. Qual o prazo?", s.ComChave);

        Assert.Equal("CPF", Assert.Single(eventos[0].Privacy.Types_));
        Assert.Contains(eventos, e => e.Sources?.Items.Any(f => f.Name == "Manual") == true);
        Assert.Equal("O prazo é de 10 dias [1].", string.Concat(eventos.Where(e => e.EventCase == AskResponse.EventOneofCase.Token).Select(e => e.Token)));
        Assert.True(eventos.Count(e => e.EventCase == AskResponse.EventOneofCase.Token) > 1, "deveria chegar em pedaços");
        Assert.False(eventos[^1].Done.Refusal);

        Assert.DoesNotContain(s.Modelo.Recebido, t => t.Contains(Cpf));
        Assert.Equal("grpc:faturamento", s.Modelo.Usuario);   // auditoria e cota de tokens por sistema
    }

    [Fact]
    public async Task Erros_do_assistente_viram_codigos_do_grpc()
    {
        await using var s = await Servidor.Subir();
        await Falha(StatusCode.InvalidArgument, () => s.Perguntar("  ", s.ComChave));
        await Falha(StatusCode.InvalidArgument, () => s.Perguntar(new string('a', 1001), s.ComChave));

        s.Modelo.Falha = new HttpRequestException("http://servidor-interno:11434 recusou");
        var ex = await Falha(StatusCode.Unavailable, () => s.Perguntar("Qual o prazo?", s.ComChave));
        Assert.DoesNotContain("servidor-interno", ex.Status.Detail);

        s.Modelo.Falha = new TokenBudgetExceededException(DateTimeOffset.UtcNow.AddHours(1));
        await Falha(StatusCode.ResourceExhausted, () => s.Perguntar("Qual o prazo?", s.ComChave));
    }

    [Fact]
    public async Task Limite_por_minuto_e_de_cada_sistema()
    {
        await using var s = await Servidor.Subir(new() { ["AiKit:Grpc:AsksPerMinute"] = "1", ["AiKit:Grpc:Keys:outro"] = "outra-chave-com-mais-de-24-letras" });
        await s.Perguntar("oi", s.ComChave);
        await Falha(StatusCode.ResourceExhausted, () => s.Perguntar("oi", s.ComChave));
        await s.Perguntar("oi", new Metadata { { "authorization", "Bearer outra-chave-com-mais-de-24-letras" } });
    }

    [Fact]
    public async Task Cliente_que_desiste_para_o_modelo()
    {
        await using var s = await Servidor.Subir();
        s.Modelo.Travar = true;
        using var cts = new CancellationTokenSource();
        var chamada = s.Assistente.Ask(new() { Question = "Qual o prazo?" }, s.ComChave, cancellationToken: cts.Token);
        await s.Modelo.Comecou.Task.WaitAsync(TimeSpan.FromSeconds(20));
        cts.Cancel();
        await s.Modelo.Parou.Task.WaitAsync(TimeSpan.FromSeconds(20));
        chamada.Dispose();
    }

    [Fact]
    public async Task Assistente_pode_ficar_de_fora()
    {
        await using var s = await Servidor.Subir(new() { ["AiKit:Grpc:Assistant"] = "false" });
        await Falha(StatusCode.Unimplemented, () => s.Perguntar("oi", s.ComChave));
        Assert.NotEmpty((await s.Ferramentas.ListToolsAsync(new(), s.ComChave)).Tools);
    }

    [Theory]
    [InlineData("urls")]
    [InlineData("http_ports")]   // como nas imagens oficiais do .NET (ASPNETCORE_HTTP_PORTS=8080)
    public async Task Porta_do_grpc_nao_publica_as_telas_e_a_porta_do_sistema_continua(string config)
    {
        await using var s = await Servidor.Subir(config: config);
        using var http = new HttpClient();
        Assert.Equal("tela", await http.GetStringAsync($"http://localhost:{s.PortaWeb}/tela"));

        var naPortaDoGrpc = new HttpRequestMessage(HttpMethod.Get, $"http://localhost:{s.PortaGrpc}/tela")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(naPortaDoGrpc)).StatusCode);
    }

    [Fact]
    public async Task Desligado_nao_abre_porta()
    {
        await using var s = await Servidor.Subir(new() { ["AiKit:Grpc:Enabled"] = "false" });
        using var tcp = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => tcp.ConnectAsync(IPAddress.Loopback, s.PortaGrpc));
        using var http = new HttpClient();
        Assert.Equal("tela", await http.GetStringAsync($"http://localhost:{s.PortaWeb}/tela"));
    }

    private static async Task<RpcException> Falha(StatusCode codigo, Func<Task> chamada)
    {
        var ex = await Assert.ThrowsAsync<RpcException>(chamada);
        Assert.Equal(codigo, ex.StatusCode);
        return ex;
    }

    // ─────────────── servidor de teste ───────────────

    private sealed class Servidor : IAsyncDisposable
    {
        private WebApplication _app = null!;
        private GrpcChannel _canal = null!;
        private readonly string _pasta = Path.Combine(Path.GetTempPath(), "aikit-grpc-" + Guid.NewGuid().ToString("N"));

        public int PortaWeb { get; } = PortaLivre();
        public int PortaGrpc { get; } = PortaLivre();
        public ModeloFalso Modelo { get; private set; } = null!;
        public ConcurrentQueue<string> Log { get; } = new();
        public Metadata ComChave { get; } = new() { { "authorization", "Bearer " + Chave } };
        public ToolsService.ToolsServiceClient Ferramentas => new(_canal);
        public AssistantService.AssistantServiceClient Assistente => new(_canal);

        public static async Task<Servidor> Subir(Dictionary<string, string?>? extra = null, string config = "urls")
        {
            var s = new Servidor();
            var b = WebApplication.CreateEmptyBuilder(new() { EnvironmentName = "Testing" });
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [config] = config == "urls" ? $"http://localhost:{s.PortaWeb}" : s.PortaWeb.ToString(),
                ["AiKit:Rag:Store"] = "File",
                ["AiKit:Rag:FilePath"] = Path.Combine(s._pasta, "base.json"),
                ["AiKit:Assistant:AnswerCache"] = "false",
                ["AiKit:Grpc:Enabled"] = "true",
                ["AiKit:Grpc:Port"] = s.PortaGrpc.ToString(),
                ["AiKit:Grpc:Keys:faturamento"] = Chave,
                ["AiKit:Grpc:Keys:fraca"] = "curta",
            }).AddInMemoryCollection(extra ?? []);
            b.WebHost.UseKestrel();
            b.Logging.AddProvider(new Gravador(s.Log)).SetMinimumLevel(LogLevel.Information);
            b.Services.AddRouting();
            b.Services.AddAiKit(b.Configuration).AddAiKitRag(b.Configuration).AddAiKitAssistant(b.Configuration);
            b.Services.AddSingleton<IChatClient>(sp => s.Modelo = new ModeloFalso(sp.GetRequiredService<IHttpContextAccessor>()));
            b.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new EmbeddingFixo());
            b.Services.AddAiKitAssistantTools(
            [
                AIFunctionFactory.Create((int a, int b) => a + b, "somar", "Soma"),
                AIFunctionFactory.Create((string texto) => texto.Length, "eco", "Tamanho do texto"),
                AIFunctionFactory.Create(string () => throw new InvalidOperationException("Host=servidor-interno"), "quebrada", "Sempre falha"),
                AIFunctionFactory.Create(() => "segredo", "apagar_tudo", "Só para o teste da lista liberada"),
            ]);
            b.Services.AddAiKitGrpc(b.Configuration);

            s._app = b.Build();
            s._app.MapGet("/tela", () => "tela");
            s._app.MapAiKitGrpc();
            s._app.Services.GetRequiredService<IChatClient>();
            await s._app.Services.GetRequiredService<IVectorStore>().EnsureCreatedAsync();
            using (var escopo = s._app.Services.CreateScope())
                await escopo.ServiceProvider.GetRequiredService<RagService>().IngestAsync("manual.md", "O prazo é de 10 dias.");
            await s._app.StartAsync();
            s._canal = GrpcChannel.ForAddress($"http://localhost:{s.PortaGrpc}");
            return s;
        }

        public async Task<List<AskResponse>> Perguntar(string pergunta, Metadata? h)
        {
            using var chamada = Assistente.Ask(new() { Question = pergunta }, h, DateTime.UtcNow.AddSeconds(30));
            var eventos = new List<AskResponse>();
            await foreach (var e in chamada.ResponseStream.ReadAllAsync()) eventos.Add(e);
            return eventos;
        }

        public async ValueTask DisposeAsync()
        {
            _canal.Dispose();
            await _app.DisposeAsync();
            if (Directory.Exists(_pasta)) Directory.Delete(_pasta, true);
        }

        private static int PortaLivre()
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }
    }

    private sealed class ModeloFalso(IHttpContextAccessor http) : IChatClient
    {
        public ConcurrentQueue<string> Recebido { get; } = new();
        public string? Usuario { get; private set; }
        public Exception? Falha { get; set; }
        public bool Travar { get; set; }
        public TaskCompletionSource Comecou { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Parou { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var m in messages) Recebido.Enqueue(m.Text);
            Usuario = http.HttpContext?.User.Identity?.Name;
            if (Falha is not null) throw Falha;
            if (Travar)
            {
                Comecou.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                finally { Parou.TrySetResult(); }
            }
            foreach (var t in new[] { "O prazo é ", "de 10 dias ", "[1]." })
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, t);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class EmbeddingFixo : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[] { 1, 0, 0 }))));
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Guarda TUDO o que iria para o log, inclusive do servidor gRPC e das exceções.</summary>
    private sealed class Gravador(ConcurrentQueue<string> linhas) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            linhas.Enqueue(formatter(state, exception) + exception);
        public void Dispose() { }
    }
}
