using System.Diagnostics.Metrics;
using System.Text.Json;
using AiKit.Core;
using AiKit.Eval;
using AiKit.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace AiKit.Core.Tests;

/// <summary>R6: a última nota de cada conjunto do eval vira métrica (aikit.eval.score), base dos alertas de qualidade.</summary>
public sealed class EvalMetricaTests : IDisposable
{
    private readonly string _raiz = Directory.CreateTempSubdirectory("aikit-eval-metrica-").FullName;

    public void Dispose() => Directory.Delete(_raiz, recursive: true);

    private void Relatorio(string pasta, string arquivo, string json)
    {
        Directory.CreateDirectory(Path.Combine(_raiz, pasta));
        File.WriteAllText(Path.Combine(_raiz, pasta, arquivo), json);
    }

    [Fact]
    public async Task Publica_a_ultima_nota_de_cada_conjunto_sem_experimentos()
    {
        Relatorio("a", "revisor-20261201-100000.json", """{"data":"2026-12-01T10:00:00-03:00","f1":0.95,"suite":"revisor/casos"}""");
        Relatorio("a", "revisor-20261202-100000.json", """{"data":"2026-12-02T10:00:00-03:00","f1":0.80,"suite":"revisor/casos"}""");
        Relatorio("a", "revisor-20261203-100000.json", """{"data":"2026-12-03T10:00:00-03:00","f1":0.10,"suite":"revisor/casos","experimento":true}""");
        Relatorio("b", "agentes-20261202-100000.json", """{"data":"2026-12-02T10:00:00-03:00","acerto":1,"suite":"agentes/casos"}""");
        Relatorio("b", "agentes-20261202-110000.json", """{"data":"2026-12-02T11:00:00-03:00","acerto":0.71,"suite":"ataques/agente"}""");
        Relatorio("b", "ataques-20261202-100000.json", """{"data":"2026-12-02T10:00:00-03:00","acerto":0.9,"defesa":true}""");        // antigo, sem suite
        Relatorio("b", "ataques-20261202-110000.json", """{"data":"2026-12-02T11:00:00-03:00","acerto":0.2,"defesa":false}""");      // comparação sem defesa

        var notas = await MedirAsync("a; b;nao-existe");

        Assert.Equal(4, notas.Count);
        Assert.Equal(0.80, notas["revisor|revisor/casos"]);
        Assert.Equal(1.0, notas["agentes|agentes/casos"]);
        Assert.Equal(0.71, notas["agentes|ataques/agente"]);
        Assert.Equal(0.9, notas["ataques|ataques"]);
    }

    [Fact]
    public async Task Sem_pasta_configurada_nao_ha_metrica() => Assert.Empty(await MedirAsync(null));

    [Fact]
    public void Relatorio_do_eval_leva_o_conjunto_e_se_foi_experimento()
    {
        var rodada = new RodadaAtaques(DateTimeOffset.Now, "Ataques", "m", true, 0.9, 0, []);
        var json = Gravacao.Montar(rodada, new JsonSerializerOptions(JsonSerializerDefaults.Web),
            Gravacao.SuiteDe(Path.Combine("exemplos", "ataques", "documentos.json")), experimento: true);

        using var doc = JsonDocument.Parse(json);
        var run = StudioEvals.Parse("ataques", doc.RootElement, "ataques-1.json");
        Assert.NotNull(run);
        Assert.Equal(("ataques/documentos", true, 0.9), (run.Suite, run.Experiment, run.Score));
    }

    private async Task<Dictionary<string, double>> MedirAsync(string? pastas)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AiKit:Studio:EvalResultsFolder"] = pastas }).Build();
        var services = new ServiceCollection().AddSingleton<IHostEnvironment>(new Ambiente(_raiz)).AddAiKitStudio(config).AddAiKitStudio(config);
        await using var sp = services.BuildServiceProvider();
        var servico = Assert.Single(sp.GetServices<IHostedService>().OfType<EvalMetrics>());   // registrar duas vezes não duplica

        var notas = new Dictionary<string, double>();
        using var ouvinte = new MeterListener
        {
            InstrumentPublished = (i, l) => { if (i.Meter.Name == AiKitTelemetry.Name && i.Name == "aikit.eval.score") l.EnableMeasurementEvents(i); },
        };
        ouvinte.SetMeasurementEventCallback<double>((_, v, tags, _) =>
        {
            var t = tags.ToArray().ToDictionary(x => x.Key, x => x.Value);
            notas.Add($"{t["kind"]}|{t["suite"]}", v);
        });
        ouvinte.Start();
        await servico.StartAsync(default);
        ouvinte.RecordObservableInstruments();
        await servico.StopAsync(default);
        return notas;
    }

    private sealed class Ambiente(string raiz) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "testes";
        public string ContentRootPath { get; set; } = raiz;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
