// Worker de indexação: outro processo (ou pod) que só consome a fila e indexa. A API só publica e responde na hora.
// Por que separar: indexar (PDF → texto → trechos → embeddings) é lento e pesado. Separado, ele não disputa CPU com
// quem está atendendo pergunta, pode cair sem derrubar a API e escala sozinho (2, 3, N workers dividindo a fila).
//
// Precisa de: fila externa (AiKit:Ingest:Sqs:QueueUrl ou AiKit:Ingest:RabbitMQ:ConnectionString) e base vetorial compartilhada com a API
// (AiKit:Rag:Store = Postgres). Configuração só por variável de ambiente ou user-secrets, como na API.
using AiKit.Core;
using AiKit.Observability;
using AiKit.RabbitMQ;
using AiKit.Sqs;
using AiKit.Rag;
using AiKit.Rag.Whisper;

var builder = Host.CreateApplicationBuilder(args);
var config = builder.Configuration;

var sqs = !string.IsNullOrWhiteSpace(config[$"{SqsIngestOptions.SectionName}:QueueUrl"])
          || !string.IsNullOrWhiteSpace(config[$"{SqsIngestOptions.SectionName}:QueueName"]);
var rabbit = !string.IsNullOrWhiteSpace(config[$"{RabbitMqIngestOptions.SectionName}:ConnectionString"]);
if (!sqs && !rabbit)
{
    Console.Error.WriteLine("Worker sem fila externa: defina AiKit__Ingest__Sqs__QueueUrl (SQS/LocalStack) ou " +
                            "AiKit__Ingest__RabbitMQ__ConnectionString (no escritório, sem Docker, a própria API já é o " +
                            "worker, com a fila em memória).");
    return 2;
}
if (!string.Equals(config["AiKit:Rag:Store"], "Postgres", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("Worker separado precisa da base vetorial compartilhada: AiKit__Rag__Store=Postgres " +
                            "(em arquivo, a API não veria o que o worker indexou).");
    return 2;
}
if (string.IsNullOrWhiteSpace(config["AiKit:Rag:ConnectionString"]))
{
    Console.Error.WriteLine("Falta a connection string da base vetorial: AiKit__Rag__ConnectionString " +
                            "(a mesma da API; o scripts\\aikit.ps1 -Com fila já define).");
    return 2;
}

builder.Services.AddAiKit(config);
builder.Services.AddAiKitRag(config);
builder.Services.AddAiKitRagWhisper(config);   // áudio e vídeo, se houver AiKit:Rag:Whisper:ModelPath
builder.Services.AddAiKitIngest(config, o => o.RunWorker = true);   // este processo existe para consumir
if (sqs) builder.Services.AddAiKitIngestSqs(config);   // mesma regra da API: SQS vence
else builder.Services.AddAiKitIngestRabbitMq(config);
builder.Services.AddAiKitObservability(config);   // liga com AiKit:Observability:Enabled (serviço "aikit-worker")

var host = builder.Build();
await host.Services.GetRequiredService<IVectorStore>().EnsureCreatedAsync();
await host.RunAsync();
return 0;
