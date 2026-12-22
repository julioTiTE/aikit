using AiKit.Rag;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

/// <summary>
/// A base vetorial no PostgreSQL de verdade (extensão pgvector): gravar, buscar por vetor e por palavra, listar e
/// impressões digitais. Pega quebra do driver (Npgsql) que a compilação não mostra. Usa AIKIT_TEST_PG, como os agentes.
/// </summary>
public class PgVectorTests
{
    [PostgresFact]
    public async Task Grava_busca_por_vetor_e_por_palavra_e_substitui_a_fonte()
    {
        await using var store = new PgVectorStore(Options.Create(new RagOptions
        {
            ConnectionString = Environment.GetEnvironmentVariable("AIKIT_TEST_PG")!,
            Table = "t" + Guid.NewGuid().ToString("N")[..12],   // tabela própria: não atrapalha os outros testes
            Dimensions = 3,
        }));
        await store.EnsureCreatedAsync();
        await store.EnsureCreatedAsync();   // de novo não quebra

        await store.ReplaceSourceAsync("vacina.md",
        [
            ("A sala de vacina abre às sete horas.", new float[] { 1f, 0f, 0f }),
            ("O cartão fica na recepção.", new float[] { 0f, 1f, 0f }),
        ]);
        await store.ReplaceSourceAsync("farmacia.md", [("A farmácia entrega medicamentos.", new float[] { 0f, 0f, 1f })]);

        var porVetor = await store.SearchAsync(new float[] { 0.1f, 0.9f, 0f }, topK: 2);
        Assert.Equal(2, porVetor.Count);
        Assert.Equal(("vacina.md", 1), (porVetor[0].Source, porVetor[0].ChunkIndex));
        Assert.InRange(porVetor[0].Distance, 0, 0.05);

        var porPalavra = await store.KeywordSearchAsync("medicamento", new float[] { 0f, 0f, 1f }, topK: 5);
        Assert.Equal("farmacia.md", Assert.Single(porPalavra).Source);

        await store.SetFingerprintAsync("vacina.md", "abc");
        await store.SetFingerprintAsync("vacina.md", "def");
        Assert.Equal("def", (await store.GetFingerprintsAsync())["vacina.md"]);
        await store.SetFingerprintAsync("vacina.md", null);
        Assert.Empty(await store.GetFingerprintsAsync());

        await store.ReplaceSourceAsync("vacina.md", [("Novo texto.", new float[] { 1f, 0f, 0f })]);   // troca, não soma
        Assert.Equal([("farmacia.md", 1L), ("vacina.md", 1L)], await store.ListSourcesAsync());
    }
}
