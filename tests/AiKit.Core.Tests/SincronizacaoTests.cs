using AiKit.Rag;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

public class SincronizacaoTests : IDisposable
{
    private readonly string _pasta = Path.Combine(Path.GetTempPath(), $"aikit-docs-{Guid.NewGuid():N}");
    private readonly string _base;
    private readonly EmbeddingContador _emb = new();
    private readonly RagService _rag;
    private readonly FileVectorStore _store;

    public SincronizacaoTests()
    {
        Directory.CreateDirectory(_pasta);
        _base = Path.Combine(_pasta + "-base", "base.json");
        var opts = Options.Create(new RagOptions { FilePath = _base, SystemPrompt = "teste" });
        _store = new FileVectorStore(opts);
        _rag = new RagService(new ChatNulo(), _emb, _store, opts);
    }

    [Fact]
    public async Task Segunda_sincronizacao_sem_mudanca_nao_chama_o_modelo()
    {
        File.WriteAllText(Path.Combine(_pasta, "a.md"), "# A\n\nTexto do documento A.");
        File.WriteAllText(Path.Combine(_pasta, "b.txt"), "Texto do documento B.");

        var primeira = await _rag.SyncFolderAsync(_pasta);
        var chamadas = _emb.Chamadas;
        var segunda = await _rag.SyncFolderAsync(_pasta);

        Assert.Equal(2, primeira.Indexed);
        Assert.Equal(0, segunda.Indexed);
        Assert.False(segunda.Changed);
        Assert.Equal(chamadas, _emb.Chamadas);
    }

    [Fact]
    public async Task Arquivo_editado_e_reindexado_e_arquivo_apagado_sai_da_base()
    {
        File.WriteAllText(Path.Combine(_pasta, "a.md"), "# A\n\nVersão 1.");
        File.WriteAllText(Path.Combine(_pasta, "b.txt"), "Documento B.");
        await _rag.SyncFolderAsync(_pasta);

        File.WriteAllText(Path.Combine(_pasta, "a.md"), "# A\n\nVersão 2, com uma regra nova.");
        File.Delete(Path.Combine(_pasta, "b.txt"));
        var r = await _rag.SyncFolderAsync(_pasta);

        Assert.Equal(1, r.Indexed);
        Assert.Equal(new[] { "b.txt" }, r.Removed);
        var fontes = await _store.ListSourcesAsync();
        Assert.Equal(new[] { "a.md" }, fontes.Select(f => f.Source));
        Assert.DoesNotContain("b.txt", (await _store.GetFingerprintsAsync()).Keys);
    }

    [Fact]
    public async Task Pasta_vazia_nao_apaga_a_base()
    {
        File.WriteAllText(Path.Combine(_pasta, "a.md"), "# A\n\nTexto.");
        await _rag.SyncFolderAsync(_pasta);
        File.Delete(Path.Combine(_pasta, "a.md"));

        var r = await _rag.SyncFolderAsync(_pasta);

        Assert.NotNull(r.Warning);
        Assert.Empty(r.Removed);
        Assert.Single(await _store.ListSourcesAsync());
    }

    [Fact]
    public async Task Diagnostico_conta_a_base_e_testa_os_embeddings()
    {
        File.WriteAllText(Path.Combine(_pasta, "a.md"), "# A\n\nTexto.");
        await _rag.SyncFolderAsync(_pasta);

        var h = await _rag.CheckAsync();

        Assert.True(h.EmbeddingsOk);
        Assert.Equal(1, h.Sources);
        Assert.Null(h.Error);
    }

    public void Dispose()
    {
        try { Directory.Delete(_pasta, true); } catch { }
        try { Directory.Delete(Path.GetDirectoryName(_base)!, true); } catch { }
    }

    private sealed class EmbeddingContador : IEmbeddingGenerator<string, Embedding<float>>
    {
        public int Chamadas { get; private set; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Chamadas++;
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ChatNulo : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
