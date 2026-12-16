namespace AiKit.Sqs;

/// <summary>Configuração em "AiKit:Ingest:Sqs" (tentativas e espera ficam em "AiKit:Ingest").</summary>
public sealed class SqsIngestOptions
{
    public const string SectionName = "AiKit:Ingest:Sqs";

    /// <summary>URL da fila (saída "fila_url" do Terraform). Ou use <see cref="QueueName"/>.</summary>
    public string QueueUrl { get; set; } = "";

    /// <summary>Nome da fila (ex.: "aikit-ingestao"), quando a URL não foi informada.</summary>
    public string QueueName { get; set; } = "";

    /// <summary>
    /// URL da fila de erros. Vazio: descobre pela redrive policy da fila. Usada só para mandar direto para os erros o
    /// pedido que nunca vai dar certo (os que esgotam as tentativas o próprio SQS move).
    /// </summary>
    public string DeadLetterQueueUrl { get; set; } = "";

    /// <summary>Endereço de um emulador (LocalStack: http://localhost:4566; ElasticMQ: http://localhost:9324). Vazio: AWS.</summary>
    public string ServiceUrl { get; set; } = "";

    /// <summary>Região. Vazio: a do ambiente (AWS_REGION) ou us-east-1.</summary>
    public string Region { get; set; } = "";

    /// <summary>Long polling: o ReceiveMessage espera até N segundos por mensagem (menos chamadas vazias, menos custo).</summary>
    public int WaitTimeSeconds { get; set; } = 20;
}
