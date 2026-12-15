namespace AiKit.RabbitMQ;

/// <summary>Configuração em "AiKit:Ingest:RabbitMQ" (o resto, como tentativas e espera, fica em "AiKit:Ingest").</summary>
public sealed class RabbitMqIngestOptions
{
    public const string SectionName = "AiKit:Ingest:RabbitMQ";

    /// <summary>
    /// URI AMQP, ex.: "amqp://usuario:senha@localhost:5672/" (amqps:// com TLS). Só por variável de ambiente
    /// (AiKit__Ingest__RabbitMQ__ConnectionString) ou user-secrets; nunca no appsettings versionado.
    /// </summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>
    /// Nome da fila principal. Também são criadas "{nome}.espera" (repetição) e "{nome}.erros" (DLQ).
    /// Um nome por sistema, se dividirem o mesmo RabbitMQ.
    /// </summary>
    public string Queue { get; set; } = "aikit.ingestao";

    /// <summary>
    /// Dias que um pedido fica na fila de erros (o texto do documento vai junto: não guardar para sempre).
    /// Mudou depois de criada? Apague a fila de erros no painel (o RabbitMQ não aceita trocar os argumentos).
    /// </summary>
    public int ErrorRetentionDays { get; set; } = 7;
}
