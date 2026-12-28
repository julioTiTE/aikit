using AiKit.Core;
using Microsoft.Extensions.AI;

namespace AiKit.Core.Tests;

/// <summary>O Ollama descarta a chamada com "arguments": [] e devolve vazio: o kit repete uma vez, com aviso.</summary>
public class ChamadaPerdidaTests
{
    private static readonly ChatOptions ComFerramenta = new() { Tools = [AIFunctionFactory.Create(() => "ok", "listar_retornos")] };
    private static ChatMessage Chamada() => new(ChatRole.Assistant, [new FunctionCallContent("1", "listar_retornos")]);
    private static ChatMessage Texto(string t) => new(ChatRole.Assistant, t);

    private sealed class Roteiro(params ChatMessage[] respostas) : IChatClient
    {
        public List<List<ChatMessage>> Pedidos { get; } = [];
        public ChatFinishReason Fim { get; init; } = ChatFinishReason.Stop;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Pedidos.Add(messages.ToList());
            return Task.FromResult(new ChatResponse(respostas[Pedidos.Count - 1])
            {
                FinishReason = Fim,
                Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 19, TotalTokenCount = 119 },
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var u in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates()) yield return u;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static async Task<ChatResponse> Perguntar(IChatClient modelo, ChatOptions? o, bool streaming)
    {
        var cliente = new LostToolCallChatClient(modelo);
        ChatMessage[] pedido = [new(ChatRole.User, "Quais retornos estão agendados?")];
        return streaming ? await cliente.GetStreamingResponseAsync(pedido, o).ToChatResponseAsync() : await cliente.GetResponseAsync(pedido, o);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Resposta_vazia_com_ferramentas_repete_com_aviso_e_soma_os_tokens(bool streaming)
    {
        var modelo = new Roteiro(Texto(""), Chamada());
        var r = await Perguntar(modelo, ComFerramenta, streaming);

        Assert.Equal("listar_retornos", Assert.Single(r.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()).Name);
        Assert.Equal(LostToolCallChatClient.Notice, modelo.Pedidos[1][^1].Text);
        Assert.Equal(238, r.Usage!.TotalTokenCount);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Repete_so_uma_vez(bool streaming)
    {
        var modelo = new Roteiro(Texto(""), Texto(" "));
        await Perguntar(modelo, ComFerramenta, streaming);
        Assert.Equal(2, modelo.Pedidos.Count);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Resposta_normal_sem_ferramentas_ou_cortada_pelo_limite_nao_repete(bool streaming)
    {
        var comTexto = new Roteiro(Texto("São dois retornos."));
        Assert.Equal("São dois retornos.", (await Perguntar(comTexto, ComFerramenta, streaming)).Text);
        var comChamada = new Roteiro(Chamada());
        await Perguntar(comChamada, ComFerramenta, streaming);
        var semFerramentas = new Roteiro(Texto(""));
        await Perguntar(semFerramentas, null, streaming);
        var cortada = new Roteiro(Texto("")) { Fim = ChatFinishReason.Length };
        await Perguntar(cortada, ComFerramenta, streaming);
        Assert.All(new[] { comTexto, comChamada, semFerramentas, cortada }, m => Assert.Single(m.Pedidos));
    }
}
