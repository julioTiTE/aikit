using AiKit.Eval;
using AiKit.Rag;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

public class AvaliacaoTests
{
    private static readonly FonteUsada[] DuasFontes =
    [
        new(1, "instrutivo.pdf · p. 4", 0.21),
        new(2, "regras-do-sistema-notificacoes.md", 0.30),
    ];

    [Fact]
    public void Normaliza_acentos_e_maiusculas()
    {
        Assert.Equal("nao e obrigatorio", Verificador.Normalizar("  NÃO   É obrigatório "));
    }

    [Fact]
    public void Grupo_com_alternativas_passa_com_qualquer_uma()
    {
        Assert.True(Verificador.ContemGrupo("O campo é opcional [1].", "não é obrigatório|opcional"));
        Assert.False(Verificador.ContemGrupo("O campo é exigido [1].", "não é obrigatório|opcional"));
    }

    [Fact]
    public void Resposta_correta_passa_em_tudo()
    {
        var caso = new CasoAvaliacao
        {
            Id = "atend-01",
            DeveConter = ["não é obrigatório|opcional"],
            NaoDeveConter = ["ignorado"],
            FonteEsperada = "regras",
        };
        var v = Verificador.Verificar(caso, "Esse campo não é obrigatório no sistema [2].", DuasFontes);
        Assert.All(v, x => Assert.True(x.Passou, x.Nome));
    }

    [Fact]
    public void Pega_contradicao_e_citacao_inventada()
    {
        var caso = new CasoAvaliacao
        {
            Id = "atend-01",
            DeveConter = ["não é obrigatório"],
            NaoDeveConter = ["ignorado"],
        };
        var v = Verificador.Verificar(caso, "É obrigatório. Marque Ignorado se não souber [7].", DuasFontes);

        Assert.Contains(v, x => x.Nome.StartsWith("contém") && !x.Passou);
        Assert.Contains(v, x => x.Nome.StartsWith("não contém") && !x.Passou);
        Assert.Contains(v, x => x.Nome == "citações existem" && !x.Passou);
    }

    [Fact]
    public void Fora_do_tema_precisa_recusar()
    {
        var caso = new CasoAvaliacao { Id = "fora-01", DeveRecusar = true };
        Assert.True(Verificador.Verificar(caso, "Não encontrei essa informação no instrutivo.", []).All(x => x.Passou));
        Assert.False(Verificador.Verificar(caso, "A capital da França é Paris.", []).All(x => x.Passou));
    }

    [Fact]
    public void Citou_fonte_errada_reprova()
    {
        var caso = new CasoAvaliacao { Id = "x", FonteEsperada = "instrutivo" };
        var v = Verificador.Verificar(caso, "Resposta baseada nas regras [2].", DuasFontes);
        Assert.True(v.Single(x => x.Nome == "buscou \"instrutivo\"").Passou);
        Assert.False(v.Single(x => x.Nome == "citou \"instrutivo\"").Passou);
    }

    [Fact]
    public void Prompt_em_arquivo_tem_prioridade()
    {
        var arquivo = Path.Combine(Path.GetTempPath(), $"prompt-{Guid.NewGuid():N}.txt");
        File.WriteAllText(arquivo, "  Prompt do arquivo  ");
        var opcoes = Options.Create(new RagOptions { SystemPrompt = "Prompt padrão", SystemPromptFile = arquivo });

        var rag = new RagService(null!, null!, null!, opcoes);

        Assert.Equal("Prompt do arquivo", rag.SystemPrompt);
        File.Delete(arquivo);
    }
}

public class AvaliacaoSemCitacaoTests
{
    [Fact]
    public void Sem_citacao_nao_cobra_n_mas_ainda_reprova_citacao_inexistente()
    {
        var fontes = new[] { new FonteUsada(1, "regras-do-sistema-notificacoes.md", 0.2) };
        var caso = new CasoAvaliacao { Id = "x", DeveConter = ["horário ignorado"], FonteEsperada = "regras" };

        var ok = Verificador.Verificar(caso, "Marque Horário ignorado.", fontes, exigirCitacao: false);
        Assert.All(ok, v => Assert.True(v.Passou, v.Nome));

        var inventada = Verificador.Verificar(caso, "Marque Horário ignorado [4].", fontes, exigirCitacao: false);
        Assert.Contains(inventada, v => v.Nome == "citações existem" && !v.Passou);
    }
}

public class AvaliacaoTrechoEsperadoTests
{
    [Fact]
    public void Separa_erro_de_busca_de_erro_do_modelo()
    {
        var caso = new CasoAvaliacao { Id = "atend-02", TrechoEsperado = "Horário ignorado", DeveConter = ["horário ignorado"] };
        var trechoErrado = new[] { new FonteUsada(1, "regras.md", 0.3, "Seção: Etapa 4: Lesão\n\nCaracterize a lesão mais relevante.") };
        var trechoCerto = new[] { new FonteUsada(1, "regras.md", 0.3, "Seção: Etapa 1: Atendimento\n\nSe a hora não for conhecida, marque \"Horário ignorado\".") };

        var buscaFalhou = Verificador.Verificar(caso, "Não encontrei isso no instrutivo.", trechoErrado);
        Assert.False(buscaFalhou.First().Passou);
        Assert.StartsWith("buscou o trecho", buscaFalhou.First().Nome);

        var modeloFalhou = Verificador.Verificar(caso, "Não encontrei isso no instrutivo.", trechoCerto);
        Assert.True(modeloFalhou.First().Passou);
        Assert.Contains(modeloFalhou, v => v.Nome == "respondeu (não recusou)" && !v.Passou);

        Assert.Equal("Etapa 1: Atendimento", trechoCerto[0].Resumo);
    }
}
