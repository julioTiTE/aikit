namespace AiKit.Rag;

/// <summary>
/// Leitor de um tipo de arquivo que o kit não lê sozinho (ex.: áudio e vídeo, do AiKit.Rag.Whisper). Registre no DI:
/// o RagService passa a aceitar as extensões dele na indexação, na sincronização da pasta e na fila.
/// </summary>
public interface IDocumentReader
{
    /// <summary>Extensões com ponto, em minúsculas: ".mp3", ".mp4".</summary>
    IReadOnlyCollection<string> Extensions { get; }

    /// <summary>
    /// As partes do arquivo. A fonte de cada parte começa pelo nome do arquivo e, se houver posição, " · posição"
    /// ("aula.mp4 · 12:34"): é assim que a citação aponta o lugar exato e que partes antigas são encontradas.
    /// Lança <see cref="DocumentUnreadableException"/> se o arquivo não pode ser lido (tentar de novo não resolve).
    /// </summary>
    IAsyncEnumerable<DocumentPart> ReadAsync(string path, CancellationToken ct = default);
}

/// <summary>Este arquivo não pode ser lido, e repetir não adianta. A mensagem é para o administrador: sem conteúdo do arquivo.</summary>
public sealed class DocumentUnreadableException(string message, Exception? inner = null) : Exception(message, inner);
