using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AiKit.Rag;

public sealed record StoredChunk(string Source, int ChunkIndex, string Content, double Distance);

/// <summary>Armazenamento vetorial no PostgreSQL (extensão pgvector), com índice HNSW.</summary>
public sealed partial class PgVectorStore : IVectorStore, IKeywordSearch, ISourceFingerprints, IAsyncDisposable
{
    private readonly NpgsqlDataSource _db;
    private readonly RagOptions _o;
    private readonly string _table;

    public PgVectorStore(IOptions<RagOptions> options)
    {
        _o = options.Value;
        if (string.IsNullOrWhiteSpace(_o.ConnectionString))
            throw new InvalidOperationException("Configure AiKit:Rag:ConnectionString.");
        if (!SafeIdentifier().IsMatch(_o.Table))
            throw new InvalidOperationException($"Nome de tabela inválido: {_o.Table}");

        _table = _o.Table;
        _db = NpgsqlDataSource.Create(_o.ConnectionString);
    }

    public async Task EnsureCreatedAsync(CancellationToken ct = default)
    {
        var sql = $"""
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE TABLE IF NOT EXISTS {_table} (
                id          bigserial PRIMARY KEY,
                source      text        NOT NULL,
                chunk_index int         NOT NULL,
                content     text        NOT NULL,
                embedding   vector({_o.Dimensions}) NOT NULL,
                created_at  timestamptz NOT NULL DEFAULT now()
            );
            CREATE INDEX IF NOT EXISTS ix_{_table}_source ON {_table} (source);
            CREATE INDEX IF NOT EXISTS ix_{_table}_embedding ON {_table} USING hnsw (embedding vector_cosine_ops);
            CREATE INDEX IF NOT EXISTS ix_{_table}_fts ON {_table} USING gin (to_tsvector('portuguese'::regconfig, content));
            CREATE TABLE IF NOT EXISTS {_table}_fontes (
                source      text        PRIMARY KEY,
                fingerprint text        NOT NULL,
                updated_at  timestamptz NOT NULL DEFAULT now()
            );
            """;
        await using var cmd = _db.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Substitui todos os trechos de uma fonte (reindexar um documento é idempotente).</summary>
    public async Task ReplaceSourceAsync(string source, IReadOnlyList<(string Content, ReadOnlyMemory<float> Vector)> chunks, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var del = new NpgsqlCommand($"DELETE FROM {_table} WHERE source = @s", conn, tx))
        {
            del.Parameters.AddWithValue("s", source);
            await del.ExecuteNonQueryAsync(ct);
        }

        for (var i = 0; i < chunks.Count; i++)
        {
            await using var ins = new NpgsqlCommand(
                $"INSERT INTO {_table} (source, chunk_index, content, embedding) VALUES (@s, @i, @c, @e::vector)", conn, tx);
            ins.Parameters.AddWithValue("s", source);
            ins.Parameters.AddWithValue("i", i);
            ins.Parameters.AddWithValue("c", chunks[i].Content);
            ins.Parameters.AddWithValue("e", ToLiteral(chunks[i].Vector));
            await ins.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<StoredChunk>> SearchAsync(ReadOnlyMemory<float> query, int topK, CancellationToken ct = default)
    {
        await using var cmd = _db.CreateCommand($"""
            SELECT source, chunk_index, content, embedding <=> @q::vector AS distance
            FROM {_table}
            ORDER BY embedding <=> @q::vector
            LIMIT @k
            """);
        cmd.Parameters.AddWithValue("q", ToLiteral(query));
        cmd.Parameters.AddWithValue("k", topK);

        var result = new List<StoredChunk>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            result.Add(new StoredChunk(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetDouble(3)));
        return result;
    }

    /// <summary>
    /// Busca textual do PostgreSQL (dicionário "portuguese": radicais e palavras vazias), com os termos
    /// combinados por OU. Usa o índice GIN criado em EnsureCreatedAsync.
    /// </summary>
    public async Task<IReadOnlyList<StoredChunk>> KeywordSearchAsync(string query, ReadOnlyMemory<float> queryVector, int topK, CancellationToken ct = default)
    {
        await using var cmd = _db.CreateCommand($$"""
            SELECT c.source, c.chunk_index, c.content, c.embedding <=> @q::vector AS distance
            FROM {{_table}} c,
                 (SELECT replace(plainto_tsquery('portuguese'::regconfig, @t)::text, ' & ', ' | ')::tsquery AS query) q
            WHERE to_tsvector('portuguese'::regconfig, c.content) @@ q.query
            ORDER BY ts_rank(to_tsvector('portuguese'::regconfig, c.content), q.query) DESC
            LIMIT @k
            """);
        cmd.Parameters.AddWithValue("q", ToLiteral(queryVector));
        cmd.Parameters.AddWithValue("t", query);
        cmd.Parameters.AddWithValue("k", topK);

        var result = new List<StoredChunk>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            result.Add(new StoredChunk(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetDouble(3)));
        return result;
    }

    public async Task<IReadOnlyList<(string Source, long Chunks)>> ListSourcesAsync(CancellationToken ct = default)
    {
        await using var cmd = _db.CreateCommand($"SELECT source, count(*) FROM {_table} GROUP BY source ORDER BY source");
        var result = new List<(string, long)>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add((r.GetString(0), r.GetInt64(1)));
        return result;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetFingerprintsAsync(CancellationToken ct = default)
    {
        await using var cmd = _db.CreateCommand($"SELECT source, fingerprint FROM {_table}_fontes");
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result[r.GetString(0)] = r.GetString(1);
        return result;
    }

    public async Task SetFingerprintAsync(string source, string? fingerprint, CancellationToken ct = default)
    {
        await using var cmd = fingerprint is null
            ? _db.CreateCommand($"DELETE FROM {_table}_fontes WHERE source = @s")
            : _db.CreateCommand($"""
                INSERT INTO {_table}_fontes (source, fingerprint) VALUES (@s, @f)
                ON CONFLICT (source) DO UPDATE SET fingerprint = excluded.fingerprint, updated_at = now()
                """);
        cmd.Parameters.AddWithValue("s", source);
        if (fingerprint is not null) cmd.Parameters.AddWithValue("f", fingerprint);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string ToLiteral(ReadOnlyMemory<float> v) =>
        "[" + string.Join(",", v.ToArray().Select(x => x.ToString("R", CultureInfo.InvariantCulture))) + "]";

    public ValueTask DisposeAsync() => _db.DisposeAsync();

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,50}$")]
    private static partial Regex SafeIdentifier();
}
