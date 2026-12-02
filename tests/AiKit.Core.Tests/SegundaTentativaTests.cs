using AiKit.Rag;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

public class SegundaTentativaTests
{
    [Theory]
    [InlineData("Não encontrei isso no instrutivo. [5]", true)]
    [InlineData("- nao encontrei", true)]
    [InlineData("[1] Não encontrei essa informação.", true)]
    [InlineData("Não, o CEP é opcional. [1]", false)]
    [InlineData("O sistema não encontrei", false)]
    public void Detecta_recusa(string resposta, bool esperado)
    {
        Assert.Equal(esperado, RagService.IsRefusal(resposta, "Não encontrei"));
    }

    [Fact]
    public async Task Recusa_com_trecho_proximo_pede_de_novo_apontando_o_trecho()
    {
        var chat = new ChatFalso("Não encontrei isso no instrutivo. [1]", "A ficha recebe um código de 8 dígitos. [1]");
        var rag = await Criar(chat, vetorDoTrecho: [1f, 0f]); // distância 0

        var resposta = string.Concat(await Juntar(rag.AskStreamingAsync("Quantos dígitos tem o código?", await rag.SearchAsync("Quantos dígitos tem o código?"))));

        Assert.Equal("A ficha recebe um código de 8 dígitos. [1]", resposta);
        Assert.Equal(2, chat.Chamadas);
        Assert.Contains("O trecho [1] trata do assunto", chat.UltimaPergunta);
    }

    [Fact]
    public async Task Recusa_com_trecho_distante_fica_e_perde_a_citacao()
    {
        var chat = new ChatFalso("Não encontrei isso no instrutivo. [1]");
        var rag = await Criar(chat, vetorDoTrecho: [0.5f, 0.866f]); // distância ~0,5: entra na busca, mas não repete

        var resposta = await rag.AskAsync("Me indique um remédio.");

        Assert.Equal("Não encontrei isso no instrutivo.", resposta.Answer);
        Assert.Equal(1, chat.Chamadas);
    }

    [Fact]
    public async Task Resposta_normal_sai_em_streaming_sem_segunda_chamada()
    {
        var chat = new ChatFalso("Não, o CEP é opcional no endereço de residência. [1]");
        var rag = await Criar(chat, vetorDoTrecho: [1f, 0f]);

        var partes = await Juntar(rag.AskStreamingAsync("O CEP é obrigatório?", await rag.SearchAsync("O CEP é obrigatório?")));

        Assert.Equal("Não, o CEP é opcional no endereço de residência. [1]", string.Concat(partes));
        Assert.True(partes.Count > 1); // começou a sair antes do fim
        Assert.Equal(1, chat.Chamadas);
    }

    private static async Task<RagService> Criar(IChatClient chat, float[] vetorDoTrecho)
    {
        var opts = Options.Create(new RagOptions
        {
            FilePath = Path.Combine(Path.GetTempPath(), $"aikit-{Guid.NewGuid():N}.json"),
            SystemPrompt = "teste",
        });
        var store = new FileVectorStore(opts);
        await store.ReplaceSourceAsync("regras.md", [("Seção: Depois de gravar\n\nA ficha recebe um código de 8 dígitos.", vetorDoTrecho)]);
        return new RagService(chat, new EmbeddingFalso(), store, opts);
    }

    private static async Task<List<string>> Juntar(IAsyncEnumerable<string> partes)
    {
        var lista = new List<string>();
        await foreach (var p in partes) lista.Add(p);
        return lista;
    }

    /// <summary>Devolve as respostas na ordem; no streaming, palavra por palavra.</summary>
    private sealed class ChatFalso(params string[] respostas) : IChatClient
    {
        private int _i;
        public int Chamadas => _i;
        public string UltimaPergunta { get; private set; } = "";

        private string Proxima(IEnumerable<ChatMessage> messages)
        {
            UltimaPergunta = messages.Last().Text;
            return respostas[Math.Min(_i++, respostas.Length - 1)];
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Proxima(messages))));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var palavras = Proxima(messages).Split(' ');
            for (var i = 0; i < palavras.Length; i++)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, i < palavras.Length - 1 ? palavras[i] + " " : palavras[i]);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Toda pergunta vira o vetor [1, 0].</summary>
    private sealed class EmbeddingFalso : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
