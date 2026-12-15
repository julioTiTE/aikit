namespace AiKit.Rag;

/// <summary>
/// Um pedido de indexação que vai pela fila.
/// <para>
/// Texto vai dentro da mensagem. Arquivo (PDF) vai só o <b>caminho</b>: a mensagem fica pequena e o worker lê o arquivo
/// numa pasta que os dois enxergam (padrão "claim check": a fila leva o tíquete, não a bagagem).
/// </para>
/// <para>
/// Entrega "pelo menos uma vez": o mesmo pedido pode chegar duas vezes (ex.: worker caiu depois de indexar e antes de
/// confirmar). Não tem problema, porque indexar a mesma fonte de novo substitui os trechos dela (é idempotente).
/// </para>
/// </summary>
/// <param name="Id">Identificador do pedido (para log e telemetria; nunca o conteúdo).</param>
/// <param name="Source">Nome da fonte no RAG (ex.: "manual.md", "portaria.pdf").</param>
/// <param name="Text">Conteúdo, quando o pedido é de texto.</param>
/// <param name="FilePath">Caminho absoluto, quando o pedido é de arquivo (precisa estar em AiKit:Ingest:AllowedFolder).</param>
/// <param name="Attempt">Tentativa atual (1 na primeira vez).</param>
public sealed record IngestJob(string Id, string Source, string? Text = null, string? FilePath = null, int Attempt = 1)
{
    public static IngestJob ForText(string source, string text) => new(NewId(), source, Text: text);

    public static IngestJob ForFile(string path) => new(NewId(), Path.GetFileName(path), FilePath: Path.GetFullPath(path));

    /// <summary>"texto" ou "arquivo" (rótulo de telemetria).</summary>
    public string Kind => FilePath is null ? "texto" : "arquivo";

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];
}

/// <summary>
/// Fila de indexação. Quem pede (a API) só coloca o pedido e responde "recebido" na hora; quem processa (o worker) tira
/// da fila, indexa e confirma. Implementações: <see cref="InProcessIngestQueue"/> (memória, padrão, sem Docker) e
/// AiKit.RabbitMQ (fila externa, com worker em outro processo).
/// </summary>
public interface IIngestQueue
{
    /// <summary>Nome curto para telemetria e tela: "memoria", "rabbitmq".</summary>
    string Name { get; }

    /// <summary>Coloca o pedido na fila. Lança se a fila estiver fora do ar (a API responde 503).</summary>
    ValueTask EnqueueAsync(IngestJob job, CancellationToken ct = default);

    /// <summary>
    /// Consome a fila até <paramref name="ct"/> cancelar. Se o <paramref name="handler"/> lançar, a fila repete o pedido
    /// depois de AiKit:Ingest:RetryDelaySeconds, até MaxAttempts; esgotado (ou <see cref="IngestRejectedException"/>),
    /// o pedido vai para a lista de erros (DLQ).
    /// </summary>
    Task ConsumeAsync(Func<IngestJob, CancellationToken, Task> handler, CancellationToken ct);
}

/// <summary>Pedido que nunca vai dar certo (ex.: arquivo fora da pasta permitida): vai direto para os erros, sem repetir.</summary>
public sealed class IngestRejectedException(string message) : Exception(message);

/// <summary>Configuração em "AiKit:Ingest".</summary>
public sealed class IngestOptions
{
    public const string SectionName = "AiKit:Ingest";

    /// <summary>
    /// Este processo consome a fila? true (padrão): sim, a API também é o worker. false: só publica, e um worker separado
    /// (tools/AiKit.Worker) consome. Com a fila em memória, precisa ser true (outro processo não enxerga a memória).
    /// </summary>
    public bool RunWorker { get; set; } = true;

    /// <summary>Quantos pedidos o worker processa ao mesmo tempo (o modelo de embeddings é o gargalo; 1 em CPU).</summary>
    public int Concurrency { get; set; } = 1;

    /// <summary>Tentativas por pedido antes de ir para os erros.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>Espera antes de tentar de novo (ex.: o Ollama estava reiniciando).</summary>
    public double RetryDelaySeconds { get; set; } = 10;

    /// <summary>Fila em memória: quantos pedidos cabem; cheia, quem pede espera (contrapressão).</summary>
    public int Capacity { get; set; } = 100;

    /// <summary>
    /// Pasta de onde pedidos de ARQUIVO podem ler (relativa à pasta do app ou absoluta). Vazio: pedidos de arquivo são
    /// recusados. Impede que uma mensagem forjada faça o worker ler qualquer arquivo do servidor.
    /// </summary>
    public string AllowedFolder { get; set; } = "";
}
