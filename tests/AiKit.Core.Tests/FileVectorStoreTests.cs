using AiKit.Rag;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

public class FileVectorStoreTests
{
    [Fact]
    public async Task Busca_retorna_o_trecho_mais_proximo_e_persiste_em_disco()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aikit-{Guid.NewGuid():N}.json");
        var opts = Options.Create(new RagOptions { FilePath = path });

        var store = new FileVectorStore(opts);
        await store.ReplaceSourceAsync("manual.md",
        [
            ("trecho sobre agendamento", new float[] { 1, 0, 0 }),
            ("trecho sobre vacinas", new float[] { 0, 1, 0 }),
        ]);

        // Nova instância lê do arquivo
        var reloaded = new FileVectorStore(opts);
        var hits = await reloaded.SearchAsync(new float[] { 0.9f, 0.1f, 0 }, topK: 1);

        Assert.Single(hits);
        Assert.Equal("trecho sobre agendamento", hits[0].Content);
        Assert.True(hits[0].Distance < 0.1);

        File.Delete(path);
    }

    [Fact]
    public async Task Reindexar_fonte_substitui_trechos_antigos()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aikit-{Guid.NewGuid():N}.json");
        var store = new FileVectorStore(Options.Create(new RagOptions { FilePath = path }));

        await store.ReplaceSourceAsync("a.md", [("v1", new float[] { 1, 0 }), ("v1b", new float[] { 0, 1 })]);
        await store.ReplaceSourceAsync("a.md", [("v2", new float[] { 1, 0 })]);

        var sources = await store.ListSourcesAsync();
        Assert.Equal(1, sources.Single().Chunks);

        File.Delete(path);
    }
}
