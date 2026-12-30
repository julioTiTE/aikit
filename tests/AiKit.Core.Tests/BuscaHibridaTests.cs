using AiKit.Rag;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

public class BuscaHibridaTests
{
    [Fact]
    public void Termos_ignoram_acento_plural_e_genero()
    {
        Assert.Equal(TextTerms.Tokenize("Campos obrigatórios"), TextTerms.Tokenize("campo OBRIGATÓRIA"));
        Assert.Empty(TextTerms.Tokenize("Quais são as de que"));
        Assert.Contains("15", TextTerms.Tokenize("Cartão SUS com 15 dígitos"));
    }

    [Fact]
    public void Bm25_acha_o_trecho_com_o_termo_exato()
    {
        var index = new Bm25Index(
        [
            "Seção: Informações adicionais\n\nAs perguntas abaixo têm as respostas Sim, Não ou Ignorado: uso de álcool, drogas, gravidez, Acidente de trabalho.",
            "Seção: Morbidade\n\nAcidente de transporte, queda, queimadura.",
            "Seção: Endereço de residência\n\nTipo de logradouro, logradouro, número e cidade são obrigatórios.",
        ]);

        var hits = index.Search("Quais são as respostas possíveis na pergunta de acidente de trabalho?", 3);

        Assert.Equal(0, hits[0].Index);
        Assert.DoesNotContain(hits, h => h.Index == 2);
    }

    [Fact]
    public void Fusao_sobe_o_que_as_duas_buscas_acham_e_inclui_o_que_so_a_palavra_acha()
    {
        StoredChunk C(string id, double d) => new("doc.md", id[0] - 'A', id, d);
        var porVetor = new[] { C("A", 0.30), C("B", 0.35), C("C", 0.70) };
        var porPalavra = new[] { C("D", 0.50), C("A", 0.30) };

        var r = RagService.Fuse(porVetor, porPalavra, topK: 3, maxDistance: 0.65);

        Assert.Equal(new[] { "A", "D", "B" }, r.Select(x => x.Chunk.Content));
        Assert.Equal(new[] { "ambas", "palavra", "vetor" }, r.Select(x => x.Via));
    }

    [Fact]
    public void Consulta_sem_marcadores_de_dados_pessoais()
    {
        Assert.Equal("Meu CPF é . Quais campos?", RagService.CleanQuery("Meu CPF é [CPF_1]. Quais campos?"));
    }

    [Theory]
    [InlineData("[1]", true)]
    [InlineData(" [2] [3]. ", true)]
    [InlineData("", true)]
    [InlineData("Sim. [1]", false)]
    [InlineData("O sistema preenche o primeiro resultado [1].", false)]
    public void Detecta_resposta_so_com_citacao(string resposta, bool esperado)
    {
        Assert.Equal(esperado, RagService.IsCitationOnly(resposta));
    }

    [Fact]
    public void Limpa_cabecalho_repetido_e_linhas_de_preencher_mas_mantem_o_conteudo()
    {
        string[] nomes = ["alfa", "beta", "gama", "delta"];
        var paginas = nomes.Select((n, i) => string.Join("\n",
            $"www.exemplo.gov.br/vigilancia {i + 1}",
            $"Bloco {n}",
            "Nome: ______________",
            "Campo obrigatório.",
            $"texto da página {n}",
            $"fim {n}")).ToList();

        var limpas = DocumentLoader.CleanPages(paginas);

        Assert.Equal(4, limpas.Count);
        Assert.All(limpas, p => Assert.DoesNotContain("exemplo.gov.br", p));
        Assert.All(limpas, p => Assert.Contains("Campo obrigatório.", p));
        Assert.All(limpas, p => Assert.DoesNotContain("___", p));
        Assert.Contains("Bloco alfa", limpas[0]);
        Assert.Contains("Nome:", limpas[0]);
    }

    [Fact]
    public async Task Arquivo_busca_por_palavra_e_calcula_a_distancia()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aikit-{Guid.NewGuid():N}.json");
        var store = new FileVectorStore(Options.Create(new RagOptions { FilePath = path }));
        await store.ReplaceSourceAsync("regras.md",
        [
            ("Acidente de trabalho: Sim, Não ou Ignorado", new float[] { 1, 0 }),
            ("Tipo de lesão", new float[] { 0, 1 }),
        ]);

        var hits = await store.KeywordSearchAsync("é acidente de trabalho?", new float[] { 1, 0 }, topK: 5);

        Assert.Single(hits);
        Assert.StartsWith("Acidente de trabalho", hits[0].Content);
        Assert.True(hits[0].Distance < 0.01);

        File.Delete(path);
    }
}
