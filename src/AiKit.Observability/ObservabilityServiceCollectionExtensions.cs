using System.Reflection;
using AiKit.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace AiKit.Observability;

public static class ObservabilityServiceCollectionExtensions
{
    /// <summary>
    /// Liga OpenTelemetry com exportação OTLP (coletor → Jaeger/Prometheus/Grafana, Aspire, App Insights…):
    /// <list type="bullet">
    /// <item>Traces: requisições ASP.NET Core, HttpClient (Ollama, gateway), chamadas ao modelo e ferramentas
    /// (gen_ai.*), agente, busca, extração e assistente (fonte "AiKit").</item>
    /// <item>Métricas: as mesmas origens + runtime .NET.</item>
    /// </list>
    /// LGPD: o conteúdo das mensagens fica fora (EnableSensitiveData = false no AiKit.Core) e a query string
    /// das URLs é ocultada pela instrumentação do ASP.NET Core.
    /// Uso: <c>builder.Services.AddAiKitObservability(builder.Configuration);</c> (liga com AiKit:Observability:Enabled).
    /// </summary>
    public static IServiceCollection AddAiKitObservability(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<TracerProviderBuilder>? tracing = null,
        Action<MeterProviderBuilder>? metrics = null)
    {
        var section = configuration.GetSection(AiKitObservabilityOptions.SectionName);
        services.Configure<AiKitObservabilityOptions>(section);
        var o = section.Get<AiKitObservabilityOptions>() ?? new AiKitObservabilityOptions();
        if (!o.Enabled) return services;

        var name = string.IsNullOrWhiteSpace(o.ServiceName)
            ? Assembly.GetEntryAssembly()?.GetName().Name ?? "aikit"
            : o.ServiceName;
        var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3);
        var environment = configuration["ASPNETCORE_ENVIRONMENT"] ?? configuration["DOTNET_ENVIRONMENT"] ?? "Production";

        var otel = services.AddOpenTelemetry()
            .ConfigureResource(r => r
                .AddService(name, serviceVersion: version, serviceInstanceId: Environment.MachineName)
                .AddAttributes([new("deployment.environment.name", environment)]));

        if (o.Traces)
            otel.WithTracing(t =>
            {
                t.SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(Math.Clamp(o.SampleRatio, 0, 1))))
                    .AddSource(AiKitTelemetry.Name)
                    .AddAspNetCoreInstrumentation(a => a.Filter = ctx => !Ignored(ctx.Request.Path, o.IgnorePaths))
                    .AddHttpClientInstrumentation()
                    .AddOtlpExporter(e => Exporter(e, o, "traces"));
                foreach (var s in o.Sources.Where(s => !string.IsNullOrWhiteSpace(s))) t.AddSource(s);
                tracing?.Invoke(t);
            });

        if (o.Metrics)
            otel.WithMetrics(m =>
            {
                m.AddMeter(AiKitTelemetry.Name)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddOtlpExporter((e, reader) =>
                    {
                        Exporter(e, o, "metrics");
                        reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = Math.Max(1, o.MetricIntervalSeconds) * 1000;
                    });
                if (o.Runtime) m.AddRuntimeInstrumentation();
                foreach (var meter in o.Meters.Where(x => !string.IsNullOrWhiteSpace(x))) m.AddMeter(meter);
                metrics?.Invoke(m);
            });

        return services;
    }

    /// <summary>O caminho começa com algum dos ignorados? (sem diferenciar maiúsculas)</summary>
    public static bool Ignored(PathString path, IEnumerable<string> ignore) =>
        ignore.Any(p => !string.IsNullOrWhiteSpace(p) && path.StartsWithSegments(p.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));

    private static void Exporter(OtlpExporterOptions e, AiKitObservabilityOptions o, string signal)
    {
        var http = string.Equals(o.Protocol, "http", StringComparison.OrdinalIgnoreCase)
                || string.Equals(o.Protocol, "http/protobuf", StringComparison.OrdinalIgnoreCase);
        e.Protocol = http ? OtlpExportProtocol.HttpProtobuf : OtlpExportProtocol.Grpc;
        if (string.IsNullOrWhiteSpace(o.Endpoint)) return;   // OTEL_EXPORTER_OTLP_ENDPOINT ou o padrão do SDK
        // Em HTTP, endereço definido no código é usado como está: o caminho de cada sinal precisa ir junto
        e.Endpoint = http ? new Uri(o.Endpoint.TrimEnd('/') + "/v1/" + signal) : new Uri(o.Endpoint);
    }
}
