using AiKit.AspNetCore;
using AiKit.Mcp;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

public class McpTests
{
    private static readonly Dictionary<string, string> Chaves = new()
    {
        ["copilot"] = "chave-do-copilot-com-mais-de-24",
        ["fraca"] = "curta",
    };

    [Theory]
    [InlineData("Bearer chave-do-copilot-com-mais-de-24", "copilot")]
    [InlineData("bearer chave-do-copilot-com-mais-de-24", "copilot")]   // "Bearer" sem diferenciar maiúscula
    [InlineData("Bearer curta", null)]                                   // chave fraca nunca vale
    [InlineData("Bearer errada-errada-errada-errada", null)]
    [InlineData("chave-do-copilot-com-mais-de-24", null)]                // sem "Bearer"
    [InlineData(null, null)]
    public void Autentica_so_chave_valida(string? header, string? cliente) =>
        Assert.Equal(cliente, McpAccess.Authenticate(header, Chaves));

    [Fact]
    public async Task Expoe_as_ferramentas_registradas_e_chama()
    {
        var services = new ServiceCollection();
        services.AddAiKitAssistantTools(
        [
            AIFunctionFactory.Create((string regiao) => $"UBS Exemplo {regiao}", "buscar_unidades", "Unidades fictícias"),
            AIFunctionFactory.Create(() => "segredo", "apagar_tudo", "Não deveria aparecer"),
        ]);
        await using var sp = services.BuildServiceProvider();

        var bridge = new McpToolBridge(
            Options.Create(new AiKitMcpOptions { Tools = ["buscar_unidades"] }),   // só o que está liberado
            NullLogger<McpToolBridge>.Instance);

        var lista = await bridge.ListAsync(sp, CancellationToken.None);
        var tool = Assert.Single(lista.Tools);
        Assert.Equal("buscar_unidades", tool.Name);
        Assert.True(tool.Annotations?.ReadOnlyHint);

        var proibida = await bridge.CallAsync(sp, new() { Name = "apagar_tudo" }, CancellationToken.None);
        Assert.True(proibida.IsError);
    }
}
