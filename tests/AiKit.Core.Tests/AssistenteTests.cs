using AiKit.AspNetCore;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

public class AssistenteTests
{
    [Theory]
    [InlineData("instrutivo.pdf · p. 4", "Instrutivo, pág. 4")]
    [InlineData("aula-1.mp4 · 12:34", "Aula 1, minuto 12:34")]
    [InlineData("aula-1.mp4 · 1:02:03", "Aula 1, minuto 1:02:03")]
    [InlineData("regras-do-sistema-notificacoes.md", "Regras do Sistema de Notificações")]
    [InlineData("manual_do_usuario.txt", "Manual do usuario")]
    public void Nome_amigavel_das_fontes(string fonte, string esperado)
    {
        var nomes = new Dictionary<string, string> { ["regras-do-sistema-notificacoes.md"] = "Regras do Sistema de Notificações" };
        Assert.Equal(esperado, AssistantEngine.FriendlyName(fonte, nomes));
    }

    [Fact]
    public void Limite_por_usuario_por_minuto()
    {
        var gate = new AssistantGate(Options.Create(new AssistantOptions { PerUserPerMinute = 2 }));

        Assert.True(gate.TryCount("ana"));
        Assert.True(gate.TryCount("ana"));
        Assert.False(gate.TryCount("ana"));
        Assert.True(gate.TryCount("bia")); // cada usuário tem o seu
    }

    [Fact]
    public void Vagas_simultaneas_sao_devolvidas_ao_terminar()
    {
        var gate = new AssistantGate(Options.Create(new AssistantOptions { MaxConcurrent = 1 }));

        var primeira = gate.TryEnterNow();
        Assert.NotNull(primeira);
        Assert.Null(gate.TryEnterNow());

        primeira!.Dispose();
        primeira.Dispose(); // devolver duas vezes não cria vaga a mais
        using var segunda = gate.TryEnterNow();
        Assert.NotNull(segunda);
        Assert.Null(gate.TryEnterNow());
    }

    [Fact]
    public void Painel_esta_embutido_na_dll()
    {
        var asm = typeof(AssistantEngine).Assembly;
        Assert.NotNull(asm.GetManifestResourceStream("AiKit.AspNetCore.aikit-assistant.js"));
        Assert.NotNull(asm.GetManifestResourceStream("AiKit.AspNetCore.aikit-assistant.css"));
    }
}
