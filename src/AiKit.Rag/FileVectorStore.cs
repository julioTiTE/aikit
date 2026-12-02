using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AiKit.Rag;

/// <summary>
/// Armazenamento em arquivo JSON com busca por força bruta (similaridade de cosseno em C#).
/// Ótimo para desenvolver sem Docker/PostgreSQL e para bases pequenas (alguns milhares de trechos).
/// Para produção, use Store = Postgres.
/// </summary>
public sealed class FileVectorStore(IOptions<RagOptions> options) : IVectorStore, IKeywordSearch, ISourceFingerprints
{
    private readonly string _path = Path.GetFullPath(options.Value.FilePath);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<Entry> _entries = [];
    private bool _loaded;
    private Bm25Index? _bm25; // refeito quando a base muda
    private Dictionary<string, string> _fingerprints = new(StringComparer.OrdinalIgnoreCase); // em <arquivo>.fontes.json
    private string FingerprintPath => _path + ".fontes.json";

    private sealed record Entry(string Source, int ChunkIndex, string Content, float[] Vector);

    public async Task EnsureCreatedAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try { await LoadUnsafeAsync(ct); }
        finally { _lock.Release(); }
    }

    public async Task ReplaceSourceAsync(string source, IReadOnlyList<(string Content, ReadOnlyMemory<float> Vector)> chunks, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await LoadUnsafeAsync(ct);
            _entries.RemoveAll(e => e.Source == source);
            _bm25 = null;
            for (var i = 0; i < chunks.Count; i++)
                _entries.Add(new Entry(source, i, chunks[i].Content, chunks[i].Vector.ToArray()));

            await SaveAsync(_path, _entries, ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyDictionary<string, string>> GetFingerprintsAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await LoadUnsafeAsync(ct);
            return new Dictionary<string, string>(_fingerprints, StringComparer.OrdinalIgnoreCase);
        }
        finally { _lock.Release(); }
    }

    public async Task SetFingerprintAsync(string source, string? fingerprint, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await LoadUnsafeAsync(ct);
            if (fingerprint is null) _fingerprints.Remove(source);
            else _fingerprints[source] = fingerprint;
            await SaveAsync(FingerprintPath, _fingerprints, ct);
        }
        finally { _lock.Release(); }
    }

    /// <summary>Grava num .tmp e troca: um desligamento no meio não corrompe a base.</summary>
    private static async Task SaveAsync<T>(string path, T value, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        await using (var fs = File.Create(tmp))
            await JsonSerializer.SerializeAsync(fs, value, cancellationToken: ct);
        File.Move(tmp, path, overwrite: true);
    }

    public async Task<IReadOnlyList<StoredChunk>> SearchAsync(ReadOnlyMemory<float> query, int topK, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await LoadUnsafeAsync(ct);
            var q = query.ToArray();
            return _entries
                .Select(e => new StoredChunk(e.Source, e.ChunkIndex, e.Content, CosineDistance(q, e.Vector)))
                .OrderBy(c => c.Distance)
                .Take(topK)
                .ToList();
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<StoredChunk>> KeywordSearchAsync(string query, ReadOnlyMemory<float> queryVector, int topK, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await LoadUnsafeAsync(ct);
            _bm25 ??= new Bm25Index(_entries.Select(e => e.Content).ToList());
            var q = queryVector.ToArray();
            return _bm25.Search(query, topK)
                .Select(h => _entries[h.Index])
                .Select(e => new StoredChunk(e.Source, e.ChunkIndex, e.Content, CosineDistance(q, e.Vector)))
                .ToList();
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<(string Source, long Chunks)>> ListSourcesAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await LoadUnsafeAsync(ct);
            return _entries.GroupBy(e => e.Source).OrderBy(g => g.Key)
                .Select(g => (g.Key, (long)g.Count())).ToList();
        }
        finally { _lock.Release(); }
    }

    private async Task LoadUnsafeAsync(CancellationToken ct)
    {
        if (_loaded) return;
        if (File.Exists(_path))
        {
            await using var fs = File.OpenRead(_path);
            _entries = await JsonSerializer.DeserializeAsync<List<Entry>>(fs, cancellationToken: ct) ?? [];
        }
        if (File.Exists(FingerprintPath))
        {
            await using var fs = File.OpenRead(FingerprintPath);
            var saved = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(fs, cancellationToken: ct);
            _fingerprints = new Dictionary<string, string>(saved ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        }
        _loaded = true;
    }

    /// <summary>Mesma métrica do operador &lt;=&gt; do pgvector: 1 - cosseno (0 = idêntico).</summary>
    private static double CosineDistance(float[] a, float[] b)
    {
        if (a.Length != b.Length) return 2; // modelo de embedding trocado: reindexe a base

        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na == 0 || nb == 0 ? 2 : 1 - dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }
}
