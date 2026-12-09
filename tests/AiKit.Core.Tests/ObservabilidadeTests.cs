using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using AiKit.Agents;
using AiKit.AspNetCore;
using AiKit.Core;
using AiKit.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace AiKit.Core.Tests;

/// <summary>Fase 6: traces e métricas (OpenTelemetry) sem dado pessoal.</summary>
public class ObservabilidadeTests
{
    private static IConfiguration Config(params (string Key, string Value)[] extra) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AiKit:Chat:Provider"] = "Ollama",
            ["AiKit:Chat:Endpoint"] = "http://localhost:11434",
            ["AiKit:Chat:Model"] = "qwen2.5:7b",
            ["AiKit:Embeddings:Provider"] = "Ollama",
            ["AiKit:Embeddings:Endpoint"] = "http://localhost:11434",
            ["AiKit:Embeddings:Model"] = "bge-m3",
        }.Concat(extra.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))).Build();

    [Fact]
    public void Conteudo_das_mensagens_nunca_vai_para_a_telemetria_do_modelo()
    {
        using var sp = new ServiceCollection().AddLogging().AddAiKit(Config()).BuildServiceProvider();
        var otel = sp.GetRequiredService<IChatClient>().GetService<OpenTelemetryChatClient>();
        Assert.NotNull(otel);                       // o pipeline tem telemetria gen_ai…
        Assert.False(otel.EnableSensitiveData);     // …mas sem o texto (ele ainda não passou pelo mascaramento)
    }

    [Fact]
    public void Desligada_nao_registra_nada_e_ligada_registra_traces_e_metricas()
    {
        using (var off = new ServiceCollection().AddLogging().AddAiKitObservability(Config()).BuildServiceProvider())
        {
            Assert.Null(off.GetService<TracerProvider>());
            Assert.Null(off.GetService<MeterProvider>());
        }

        using var on = new ServiceCollection().AddLogging()
            .AddAiKitObservability(Config(("AiKit:Observability:Enabled", "true"), ("AiKit:Observability:Protocol", "http"),
                                          ("AiKit:Observability:Endpoint", "http://localhost:4318")))
            .BuildServiceProvider();
        Assert.NotNull(on.GetService<TracerProvider>());
        Assert.NotNull(on.GetService<MeterProvider>());
    }

    [Theory]
    [InlineData("/aikit/studio/api/agents", true)]
    [InlineData("/AIKIT/Studio/api/info", true)]
    [InlineData("/health", true)]
    [InlineData("/aikit/agente/run", false)]
    [InlineData("/aikit/studio", false)]
    [InlineData("/healthz", false)]                 // segmento inteiro, não prefixo de texto
    public void Caminhos_ignorados_nao_viram_trace(string path, bool ignored) =>
        Assert.Equal(ignored, ObservabilityServiceCollectionExtensions.Ignored(new PathString(path), new AiKitObservabilityOptions().IgnorePaths));

    [Fact]
    public void Ferramenta_gera_metrica_com_nome_origem_e_resultado()
    {
        var seen = new ConcurrentBag<(string Instrument, long Value, Dictionary<string, object?> Tags)>();
        using var listener = Listen(seen);

        AssistantTools.Measure("ferramenta_de_teste_obs", "mcp", false, TimeSpan.FromMilliseconds(120));

        var call = Assert.Single(seen, x => x.Instrument == "aikit.tool.calls" && Equals(x.Tags.GetValueOrDefault("tool"), "ferramenta_de_teste_obs"));
        Assert.Equal(1, call.Value);
        Assert.Equal("mcp", call.Tags["origin"]);
        Assert.Equal(false, call.Tags["ok"]);
    }

    // ─────────── agente: span e métricas sem dado pessoal ───────────

    private sealed class SemprePede(Func<ChatResponse> resposta) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => Task.FromResult(resposta());
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }
    private sealed class Acoes(params AgentAction[] a) : IAgentActionSet { public IEnumerable<AgentAction> Actions => a; }

    [Fact]
    public async Task Agente_gera_span_e_metricas_so_com_nomes_do_codigo()
    {
        const string Acao = "agendar_obs_teste";
        var spans = new ConcurrentBag<Activity>();
        using var activities = new ActivityListener
        {
            ShouldListenTo = s => s.Name == AiKitTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Add,
        };
        ActivitySource.AddActivityListener(activities);
        var seen = new ConcurrentBag<(string Instrument, long Value, Dictionary<string, object?> Tags)>();
        using var meters = Listen(seen);

        var acao = AgentAction.Create((string paciente) => "ok", Acao, "Agenda.");
        static ChatResponse Chamada() => new(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("c", Acao, new Dictionary<string, object?> { ["paciente"] = "Maria da Silva" })]));
        var options = Options.Create(new AgentOptions());
        var runner = new AgentRunner(new FunctionInvokingChatClient(new SemprePede(Chamada)), new InMemoryApprovalStore(),
            new SemanticRouter(options, NullLogger<SemanticRouter>.Instance), options, [], [new Acoes(acao)],
            NullLogger<AgentRunner>.Instance);

        var r = await runner.RunAsync("Agende a paciente Maria da Silva, CPF 123.456.789-09", "ana");
        Assert.True(runner.Reject(r.Proposals[0].Id, "ana"));

        // (outros testes rodam em paralelo e também abrem spans "aikit.agent.run")
        Assert.Contains(spans, s => s.OperationName == "aikit.agent.run" && Equals(s.GetTagItem("aikit.proposals"), 1)
                                    && Equals(s.GetTagItem("aikit.outcome"), "proposta"));
        Assert.Contains(seen, x => x.Instrument == "aikit.agent.runs" && Equals(x.Tags.GetValueOrDefault("outcome"), "proposta"));
        Assert.Contains(seen, x => x.Instrument == "aikit.agent.decisions" && Equals(x.Tags.GetValueOrDefault("action"), Acao)
                                   && Equals(x.Tags.GetValueOrDefault("status"), "recusada"));

        // LGPD: nem o texto do operador, nem os argumentos, nem o usuário em spans ou métricas do AiKit
        var tudo = spans.SelectMany(s => s.TagObjects.Select(t => t.Value?.ToString()))
            .Concat(seen.SelectMany(x => x.Tags.Values.Select(v => v?.ToString())))
            .Where(v => v is not null).ToList();
        Assert.DoesNotContain(tudo, v => v!.Contains("Maria") || v.Contains("123.456") || v == "ana");
    }

    private static MeterListener Listen(ConcurrentBag<(string Instrument, long Value, Dictionary<string, object?> Tags)> seen)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (i, l) => { if (i.Meter.Name == AiKitTelemetry.Name) l.EnableMeasurementEvents(i); },
        };
        listener.SetMeasurementEventCallback<long>((i, v, tags, _) =>
            seen.Add((i.Name, v, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
        listener.SetMeasurementEventCallback<double>((i, v, tags, _) =>
            seen.Add((i.Name, (long)(v * 1000), tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
        listener.Start();
        return listener;
    }
}
