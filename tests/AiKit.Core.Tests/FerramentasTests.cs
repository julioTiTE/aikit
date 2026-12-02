using System.Text.Json;
using AiKit.AspNetCore;

namespace AiKit.Core.Tests;

public class FerramentasTests
{
    [Theory]
    [InlineData("Qual o CID de queda de escada?", true)]
    [InlineData("qual o código da unidade?", true)]      // acento e maiúscula não importam
    [InlineData("Unidades da zona leste", false)]          // "unidades" não é "unidade": a lista decide
    [InlineData("Quando marcar acidente de trabalho?", false)]
    [InlineData("acidental", false)]                       // palavra inteira: "cid" dentro de outra palavra não conta
    public void Cita_palavras_da_lista(string pergunta, bool esperado) =>
        Assert.Equal(esperado, AssistantTools.Mentions(pergunta, "cid", "codigo", "unidade"));

    [Fact]
    public void Texto_do_resultado_de_qualquer_formato()
    {
        Assert.Equal("W10 - Queda", AssistantTools.ResultText("W10 - Queda"));
        Assert.Equal("W10 - Queda", AssistantTools.ResultText(JsonSerializer.SerializeToElement("W10 - Queda")));
        Assert.Null(AssistantTools.ResultText(null));
        Assert.Equal("{\"a\":1}", AssistantTools.ResultText(JsonSerializer.SerializeToElement(new { a = 1 })));
    }
}
