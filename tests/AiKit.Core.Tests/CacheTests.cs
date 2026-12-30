using AiKit.AspNetCore;
using AiKit.Rag;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

public class CacheTests : IDisposable
{
    private readonly string _arquivo = Path.Combine(Path.GetTempPath(), $"aikit-cache-{Guid.NewGuid():N}.json");
    private readonly AssistantAnswerCache _cache;
    private static readonly float[] V = [1f, 0f, 0f];

    public CacheTests()
    {
        _cache = new AssistantAnswerCache(
            Options.Create(new AssistantOptions { CacheFile = _arquivo }), new Ambiente(), NullLogger<AssistantAnswerCache>.Instance);
    }

    [Fact]
    public void Acha_a_mesma_pergunta_escrita_de_outro_jeito()
    {
        _cache.Store("O CEP é obrigatório?", "Paciente", V, "Não, o CEP é opcional. [1]", []);

        Assert.NotNull(_cache.Find("o cep e obrigatorio", "Paciente", V));          // sem acento e sem pontuação
        Assert.NotNull(_cache.Find("CEP é obrigatório?", "paciente", V));            // sem o "O"
    }

    [Fact]
    public void Nao_confunde_perguntas_parecidas_nem_etapas_diferentes()
    {
        _cache.Store("O CEP é obrigatório?", "Paciente", V, "Não, o CEP é opcional. [1]", []);

        Assert.Null(_cache.Find("O CPF é obrigatório?", "Paciente", V));             // mesmo "sentido" no vetor, outro campo
        Assert.Null(_cache.Find("O CEP é obrigatório?", "Ocorrência", V));          // outra etapa
    }

    [Fact]
    public void Esquece_com_joinha_para_baixo_e_esvazia_quando_documentos_mudam()
    {
        _cache.Store("pergunta um", null, V, "resposta 1", []);
        _cache.Store("pergunta dois", null, V, "resposta 2", []);

        _cache.Forget("Pergunta um?");
        Assert.Null(_cache.Find("pergunta um", null, V));
        Assert.Equal(1, _cache.Count);

        _cache.Clear();
        Assert.Equal(0, _cache.Count);
    }

    [Fact]
    public void Sobrevive_a_reinicio()
    {
        _cache.Store("Qual o formato da data?", "Atendimento", V, "dd/mm/aaaa [1]", [new AssistantSource(1, "Regras do Sistema de Notificações", "...")]);

        var outro = new AssistantAnswerCache(
            Options.Create(new AssistantOptions { CacheFile = _arquivo }), new Ambiente(), NullLogger<AssistantAnswerCache>.Instance);
        var achou = outro.Find("qual o formato da data", "Atendimento", V);

        Assert.NotNull(achou);
        Assert.Equal("Regras do Sistema de Notificações", achou!.Sources[0].Name);
    }

    [Fact]
    public void Intercala_as_buscas_com_e_sem_etapa_sem_repetir()
    {
        RagSource S(string fonte, int n) => new(n, fonte, 0, 0.3, "");
        var comEtapa = new[] { S("etapa1.md", 1), S("comum.md", 2), S("etapa2.md", 3) };
        var semEtapa = new[] { S("sobre.md", 1), S("comum.md", 2) };

        var r = AssistantEngine.Interleave(comEtapa, semEtapa, 3);

        Assert.Equal(new[] { "etapa1.md", "sobre.md", "comum.md" }, r.Select(x => x.Source));
        Assert.Equal(new[] { 1, 2, 3 }, r.Select(x => x.Number));
    }

    public void Dispose()
    {
        try { File.Delete(_arquivo); } catch { }
    }

    private sealed class Ambiente : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "teste";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
