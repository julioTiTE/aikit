namespace AiKit.Observability;

/// <summary>Configuração em "AiKit:Observability".</summary>
public sealed class AiKitObservabilityOptions
{
    public const string SectionName = "AiKit:Observability";

    /// <summary>Liga a exportação. Desligado por padrão: sem coletor no ar, não faz sentido mandar dados.</summary>
    public bool Enabled { get; set; }

    /// <summary>Nome do serviço nos painéis (service.name). Padrão: nome do assembly de entrada.</summary>
    public string? ServiceName { get; set; }

    /// <summary>
    /// Endereço OTLP do coletor (ex.: http://localhost:4317 em gRPC, http://localhost:4318 em HTTP).
    /// Vazio: usa a variável padrão OTEL_EXPORTER_OTLP_ENDPOINT ou, sem ela, http://localhost:4317.
    /// Cabeçalhos de autenticação: variável OTEL_EXPORTER_OTLP_HEADERS (segredo nunca em appsettings).
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>"grpc" (padrão) ou "http" (http/protobuf, útil atrás de proxy).</summary>
    public string Protocol { get; set; } = "grpc";

    /// <summary>Fração dos traces guardados (1 = todos; 0.1 = 10%). Métricas não são amostradas.</summary>
    public double SampleRatio { get; set; } = 1.0;

    /// <summary>Intervalo de envio das métricas, em segundos.</summary>
    public int MetricIntervalSeconds { get; set; } = 10;

    public bool Traces { get; set; } = true;
    public bool Metrics { get; set; } = true;

    /// <summary>Métricas do .NET (GC, memória, threads).</summary>
    public bool Runtime { get; set; } = true;

    /// <summary>Caminhos que não viram trace (o Studio consulta a cada 10 s; arquivos estáticos não interessam).</summary>
    public List<string> IgnorePaths { get; set; } = ["/aikit/studio/api", "/aikit/studio/assets", "/health", "/favicon.ico"];

    /// <summary>Outras fontes de traces do sistema (ActivitySource) a incluir, além de "AiKit".</summary>
    public List<string> Sources { get; set; } = [];

    /// <summary>Outros medidores do sistema (Meter) a incluir, além de "AiKit".</summary>
    public List<string> Meters { get; set; } = [];

    /// <summary>Links mostrados no Studio (opcionais).</summary>
    public string? GrafanaUrl { get; set; }
    public string? JaegerUrl { get; set; }
}
