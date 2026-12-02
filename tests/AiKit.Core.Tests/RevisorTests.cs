using AiKit.AspNetCore;

namespace AiKit.Core.Tests;

public class RevisorTests
{
    private static readonly ReviewField[] Campos =
    [
        new("TipoLocalOcorrencia", "Local da ocorrência", "Via pública"),
        new("CidCodigo", "CID", "S720 - Fratura do colo do fêmur"),
    ];

    [Fact]
    public void Le_o_json_mesmo_com_texto_em_volta()
    {
        var itens = FormReviewer.ParseItems("Claro! {\"itens\":[{\"campo\":\"CidCodigo\",\"problema\":\"x\"}]} pronto");
        Assert.Single(itens);
        Assert.Equal("CidCodigo", itens[0].Campo);
        Assert.Empty(FormReviewer.ParseItems("sem json nenhum"));
    }

    [Fact]
    public void Descarta_campo_inventado_e_repetido_e_aceita_rotulo()
    {
        var itens = new List<ReviewItem>
        {
            new() { Campo = "Local da ocorrência", Problema = "O texto diz que foi em casa." }, // pelo rótulo
            new() { Campo = "TipoLocalOcorrencia", Problema = "repetido" },                    // mesmo campo
            new() { Campo = "CampoQueNaoExiste", Problema = "inventado" },
            new() { Campo = "CidCodigo", Problema = "" },                                       // sem problema
        };

        var r = FormReviewer.Validate(itens, Campos, 5);

        var unico = Assert.Single(r);
        Assert.Equal("TipoLocalOcorrencia", unico.Campo);
        Assert.Equal("ia", unico.Origin);
    }

    [Theory]
    [InlineData("Contradiz com o texto", "Não", false)]                              // genérico: não mostra a contradição
    [InlineData("Sim, mas está como Não", "Não", true)]                              // cita o valor do campo
    [InlineData("O texto menciona cerveja, mas uso de álcool está Não", "Não", true)] // cita o texto
    public void Problema_precisa_citar_o_texto_ou_o_campo(string problema, string valor, bool esperado) =>
        Assert.Equal(esperado, FormReviewer.Anchored(problema, valor, "Caiu da escada depois de beber cerveja."));
}
