using AiKit.AspNetCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

public class ConversaEAvaliacaoTests
{
    [Theory]
    [InlineData("oi", "greeting")]
    [InlineData("Olá!", "greeting")]
    [InlineData("Bom dia, tudo bem?", "greeting")]
    [InlineData("obrigado", "thanks")]
    [InlineData("Muito obrigada pela ajuda!", "thanks")]
    [InlineData("oi, o que vai no campo B.E.?", null)]
    [InlineData("Qual o objetivo deste sistema?", null)]
    public void Reconhece_conversa_sem_confundir_com_duvida(string pergunta, string? esperado)
    {
        Assert.Equal(esperado, AssistantEngine.SmallTalkKind(pergunta));
    }

    [Fact]
    public async Task Avaliacoes_sao_gravadas_e_listadas_da_mais_recente()
    {
        var arquivo = Path.Combine(Path.GetTempPath(), $"aikit-fb-{Guid.NewGuid():N}.jsonl");
        var sink = new FileFeedbackSink(Options.Create(new AssistantOptions { FeedbackFile = arquivo }), new AmbienteFalso());

        await sink.SaveAsync(new AssistantFeedback(DateTime.Now, "ana", "Paciente", "pergunta 1", "resposta 1", true, null, ["Regras"]));
        await sink.SaveAsync(new AssistantFeedback(DateTime.Now, "bia", null, "pergunta 2", "resposta 2", false, "faltou o campo X", []));

        var lista = await sink.ListAsync(10);

        Assert.Equal(2, lista.Count);
        Assert.Equal("pergunta 2", lista[0].Question);
        Assert.False(lista[0].Helpful);
        Assert.Equal("faltou o campo X", lista[0].Comment);
        File.Delete(arquivo);
    }

    private sealed class AmbienteFalso : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "teste";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
