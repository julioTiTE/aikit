namespace AiKit.Rag;

/// <summary>
/// Onde os trechos e vetores ficam guardados. Trocar de implementação é só configuração:
/// "AiKit:Rag:Store" = "Postgres" (pgvector, produção) ou "File" (arquivo JSON, desenvolvimento sem banco/Docker).
/// </summary>
public interface IVectorStore
{
    Task EnsureCreatedAsync(CancellationToken ct = default);

    Task ReplaceSourceAsync(string source, IReadOnlyList<(string Content, ReadOnlyMemory<float> Vector)> chunks, CancellationToken ct = default);

    Task<IReadOnlyList<StoredChunk>> SearchAsync(ReadOnlyMemory<float> query, int topK, CancellationToken ct = default);

    Task<IReadOnlyList<(string Source, long Chunks)>> ListSourcesAsync(CancellationToken ct = default);
}

/// <summary>
/// Busca por palavra-chave (opcional). Os armazenamentos que implementam isto permitem a busca híbrida:
/// vetor (sentido) + palavra-chave (termos exatos), combinados por posição (RRF).
/// </summary>
public interface IKeywordSearch
{
    /// <summary>Trechos com os termos da consulta, do mais relevante ao menos. Distance = distância de cosseno até queryVector.</summary>
    Task<IReadOnlyList<StoredChunk>> KeywordSearchAsync(string query, ReadOnlyMemory<float> queryVector, int topK, CancellationToken ct = default);
}

/// <summary>
/// Impressão digital de cada fonte indexada (opcional). Com ela, <see cref="RagService.SyncFolderAsync"/>
/// sabe quando um documento mudou e reindexa só o que mudou, sem precisar apagar a base.
/// </summary>
public interface ISourceFingerprints
{
    Task<IReadOnlyDictionary<string, string>> GetFingerprintsAsync(CancellationToken ct = default);

    /// <summary>fingerprint null = esquecer a fonte.</summary>
    Task SetFingerprintAsync(string source, string? fingerprint, CancellationToken ct = default);
}

/// <summary>Vector = só embeddings. Hybrid = embeddings + palavra-chave (padrão a partir da 0.1.4).</summary>
public enum SearchMode
{
    Vector,
    Hybrid
}

public enum VectorStoreKind
{
    Postgres,
    File
}
