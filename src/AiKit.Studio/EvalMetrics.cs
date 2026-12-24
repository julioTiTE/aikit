using System.Diagnostics.Metrics;
using AiKit.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AiKit.Studio;

/// <summary>
/// Publica a última nota de cada conjunto do AiKit.Eval como métrica (<c>aikit.eval.score</c>, de 0 a 1), lida da mesma
/// pasta que alimenta a aba Evals. É o que permite alertar no Prometheus quando a qualidade cai (deploy/observability/alertas.yml).
/// <para>
/// Rótulos: <c>kind</c> (revisor, ferramentas, agentes, ataques, assistente) e <c>suite</c> (arquivo de casos, ex.: ataques/agente).
/// Rodadas de experimento (outro modelo, parte dos casos, sem defesa…) ficam de fora. Sem exportador ligado, nada é lido.
/// </para>
/// </summary>
public sealed class EvalMetrics(IOptions<StudioOptions> options, IHostEnvironment env) : IHostedService, IDisposable
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);   // a coleta é a cada 10 s; os relatórios mudam pouco

    private readonly Lock _gate = new();
    private Meter? _meter;
    private IReadOnlyList<Measurement<double>> _last = [];
    private DateTimeOffset _readAt = DateTimeOffset.MinValue;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var o = options.Value;
        if (!o.Enabled || string.IsNullOrWhiteSpace(o.EvalResultsFolder) || _meter is not null) return Task.CompletedTask;

        _meter = new Meter(AiKitTelemetry.Name);   // mesmo nome do medidor do kit: o AiKit.Observability já o exporta
        _meter.CreateObservableGauge("aikit.eval.score", Observe, unit: null,
            "Última nota de cada conjunto de avaliação (0 a 1), por tipo (kind) e arquivo de casos (suite).");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _meter?.Dispose();
        _meter = null;
    }

    private IEnumerable<Measurement<double>> Observe()
    {
        lock (_gate)
        {
            if (DateTimeOffset.UtcNow - _readAt < CacheFor) return _last;
            _last = Latest(StudioEvals.ReadAll(options.Value.EvalResultsFolder, env.ContentRootPath))
                .Select(r => new Measurement<double>(r.Score, new("kind", r.Kind), new("suite", r.Suite)))
                .ToList();
            _readAt = DateTimeOffset.UtcNow;
            return _last;
        }
    }

    /// <summary>A rodada mais recente de cada conjunto, sem os experimentos.</summary>
    public static IReadOnlyList<EvalRun> Latest(IEnumerable<EvalRun> runs) =>
        runs.Where(r => !r.Experiment)
            .GroupBy(r => (r.Kind, r.Suite))
            .Select(g => g.MaxBy(r => r.Date)!)
            .ToList();
}
