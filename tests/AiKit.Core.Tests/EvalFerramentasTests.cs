using System.Text.Json;
using AiKit.Eval;
using AiKit.Extract;
using AiKit.Studio;

namespace AiKit.Core.Tests;

public class EvalFerramentasTests
{
    private static CasoFerramenta Caso(string? esperada, params (string K, string V)[] args) => new()
    {
        Id = "c", Pergunta = "p", Esperada = esperada,
        Argumentos = args.ToDictionary(a => a.K, a => a.V),
    };

    private static Dictionary<string, string> Args(params (string K, string V)[] a) =>
        a.ToDictionary(x => x.K, x => x.V, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Pergunta_sem_ferramenta_so_acerta_se_nao_chamar()
    {
        Assert.True(AvaliacaoFerramentas.Julgar(Caso(null), null, Args(), 10, null).Acertou);
        var r = AvaliacaoFerramentas.Julgar(Caso(null), "buscar_unidades_saude", Args(("regiao", "norte")), 10, null);
        Assert.False(r.Acertou);
        Assert.Equal("chamou ferramenta sem precisar", r.Problema);
    }

    [Fact]
    public void Argumentos_comparados_pelo_valor()
    {
        var gest = Caso("calcular_idade_gestacional", ("dum", "2026-03-10"));
        Assert.True(AvaliacaoFerramentas.Julgar(gest, "calcular_idade_gestacional", Args(("dum", "10/03/2026")), 1, null).Acertou);
        Assert.False(AvaliacaoFerramentas.Julgar(gest, "calcular_idade_gestacional", Args(("dum", "11/03/2026")), 1, null).ArgumentosOk);

        var unid = Caso("buscar_unidades_saude", ("regiao", "norte"));
        Assert.True(AvaliacaoFerramentas.Julgar(unid, "buscar_unidades_saude", Args(("REGIAO", "Zona Norte")), 1, null).Acertou);
        var semArg = AvaliacaoFerramentas.Julgar(unid, "buscar_unidades_saude", Args(), 1, null);
        Assert.True(semArg.Escolha);          // escolheu certo…
        Assert.False(semArg.ArgumentosOk);    // …mas sem o argumento
        Assert.Contains("(faltou)", semArg.Problema);
    }

    [Fact]
    public void Ferramenta_errada_ou_esquecida()
    {
        var unid = Caso("buscar_unidades_saude", ("regiao", "norte"));
        Assert.Equal("esqueceu de chamar", AvaliacaoFerramentas.Julgar(unid, null, Args(), 1, null).Problema);
        Assert.StartsWith("chamou data_hora_atual em vez de", AvaliacaoFerramentas.Julgar(unid, "data_hora_atual", Args(), 1, null).Problema);
    }

    [Fact]
    public void Resumo_separa_escolha_argumentos_indevidas_e_esquecidas()
    {
        var unid = Caso("buscar_unidades_saude", ("regiao", "norte"));
        var r = AvaliacaoFerramentas.Resumir("x", "m",
        [
            AvaliacaoFerramentas.Julgar(unid, "buscar_unidades_saude", Args(("regiao", "norte")), 100, null),   // certo
            AvaliacaoFerramentas.Julgar(unid, "buscar_unidades_saude", Args(("regiao", "sul")), 200, null),     // argumento errado
            AvaliacaoFerramentas.Julgar(unid, null, Args(), 300, null),                                          // esquecida
            AvaliacaoFerramentas.Julgar(Caso(null), "data_hora_atual", Args(), 400, null),                      // indevida
        ]);
        Assert.Equal(0.25, r.Acerto);
        Assert.Equal(0.5, r.Escolha);
        Assert.Equal(0.5, r.Argumentos);
        Assert.Equal(1, r.Indevidas);
        Assert.Equal(1, r.Esquecidas);
        Assert.Equal(250, r.MediaMs);
        Assert.Equal(400, r.P95Ms);
    }

    [Fact]
    public void Conjunto_de_exemplo_e_valido()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "AiKit.slnx"))) d = d.Parent;
        var arquivo = Path.Combine(d!.FullName, "tools", "AiKit.Eval", "exemplos", "ferramentas", "casos.json");
        var c = JsonSerializer.Deserialize<ConjuntoFerramentas>(File.ReadAllText(arquivo),
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!;
        var nomes = c.Ferramentas.Select(f => f.Nome).ToHashSet();
        Assert.Equal(3, nomes.Count);
        Assert.All(c.Casos, x => Assert.True(x.Esperada is null || nomes.Contains(x.Esperada), x.Id));
        Assert.Contains(c.Casos, x => x.Esperada is null);   // mede chamadas indevidas também
    }

    [Fact]
    public void Studio_le_as_rodadas_de_ferramentas()
    {
        using var doc = JsonDocument.Parse("""{"data":"2026-12-04T10:00:00-03:00","modelo":"qwen2.5:7b","acerto":0.85,"mediaMs":4200,"casos":[{},{}]}""");
        var run = StudioEvals.Parse("ferramentas", doc.RootElement, "ferramentas-1.json")!;
        Assert.Equal(0.85, run.Score);
        Assert.Equal(2, run.Total);
        Assert.Equal(4200, run.MeanMs);
    }

    [Fact]
    public void Editor_recebe_a_lista_de_problemas_sem_excecao()
    {
        var (ok, p1) = ExtractSchema.Check("""{ "fields": [ { "name": "local", "options": ["casa"] } ] }""");
        Assert.NotNull(ok);
        Assert.Empty(p1);

        var (_, p2) = ExtractSchema.Check("""{ "fields": [ { "name": "local" } ], "checks": [ { "fact": "lugar", "field": "X" } ] }""");
        Assert.Equal(2, p2.Count);   // opção sem options + fato inexistente

        var (nada, p3) = ExtractSchema.Check("{ isto não é json");
        Assert.Null(nada);
        Assert.Single(p3);
    }
}
