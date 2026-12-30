using System.Runtime.CompilerServices;
using System.Text.Json;
using AiKit.Core.Governance;
using AiKit.Core.Pii;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiKit.Core.Tests;

/// <summary>
/// LGPD na volta da ferramenta: ela recebe o valor real, mas a chamada entra no histórico e volta ao modelo na ida
/// seguinte. Até a 0.22.0 os argumentos voltavam sem máscara.
/// </summary>
public class MascaraFerramentasTests
{
    private const string Cpf = "529.982.247-25";
    private static readonly JsonSerializerOptions Legivel = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Guarda, já em texto, tudo o que chegaria ao provedor em cada ida.</summary>
    private sealed class Provedor(params ChatMessage[] respostas) : IChatClient
    {
        public List<string> Idas { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Idas.Add(string.Join("\n", messages.SelectMany(m => m.Contents).Select(c => c switch
            {
                TextContent t => t.Text,
                FunctionCallContent f => $"{f.CallId} {f.Name} {JsonSerializer.Serialize(f.Arguments, Legivel)}",
                FunctionResultContent r => $"{r.CallId} {r.Result}",
                _ => c.ToString(),
            })));
            return Task.FromResult(new ChatResponse(respostas[Idas.Count - 1]));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var u in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates()) yield return u;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static GovernanceChatClient Governanca(IChatClient modelo, PiiPolicy politica = PiiPolicy.Mask, IChatClient? local = null) =>
        new(modelo, local, new BrazilianPiiRedactor(), new PiiOptions { Policy = politica }, NullLogger<GovernanceChatClient>.Instance);

    private static ChatMessage Chamada(object? cpf) =>
        new(ChatRole.Assistant, [new FunctionCallContent("c1", "buscar_paciente", new Dictionary<string, object?> { ["cpf"] = cpf })]);

    private static object Valor(string valor, bool json) => json ? JsonSerializer.SerializeToElement(valor) : valor;

    [Theory]
    [InlineData(false, false), InlineData(false, true)]
    [InlineData(true, false), InlineData(true, true)]   // OpenAI-compatível entrega JsonElement em vez de string
    public async Task Ferramenta_recebe_o_cpf_real_e_o_modelo_nunca_ve(bool json, bool streaming)
    {
        string? recebido = null;
        var ferramenta = AIFunctionFactory.Create((string cpf) => { recebido = cpf; return $"Paciente {cpf} encontrado"; }, "buscar_paciente");
        var provedor = new Provedor(Chamada(Valor("[CPF_1]", json)), new(ChatRole.Assistant, "O paciente [CPF_1] foi encontrado."));
        var cliente = new FunctionInvokingChatClient(Governanca(provedor));
        ChatMessage[] pedido = [new(ChatRole.User, $"Busque o CPF {Cpf}")];
        var opcoes = new ChatOptions { Tools = [ferramenta] };

        var r = streaming
            ? await cliente.GetStreamingResponseAsync(pedido, opcoes).ToChatResponseAsync()
            : await cliente.GetResponseAsync(pedido, opcoes);

        Assert.Equal(Cpf, recebido);
        Assert.Contains(Cpf, r.Text);
        Assert.Equal(2, provedor.Idas.Count);
        Assert.All(provedor.Idas, ida => Assert.DoesNotContain("529", ida));
        Assert.Contains("""c1 buscar_paciente {"cpf":"[CPF_1]"}""", provedor.Idas[1]);   // a chamada segue no histórico, com o mesmo marcador
    }

    [Fact]
    public async Task Historico_de_conversa_anterior_vai_mascarado_sem_alterar_o_original()
    {
        var chamada = new FunctionCallContent("11987654321", "agendar", new Dictionary<string, object?>
        {
            ["filtro"] = JsonSerializer.SerializeToElement(new { cpfs = new[] { Cpf }, contato = new { email = "maria@exemplo.com" }, ativo = true }),
            ["cpf"] = 52998224725L,
            ["lista"] = new List<string> { Cpf },
            ["dias"] = 30,
            ["obs"] = null,
        });
        var provedor = new Provedor(new ChatMessage(ChatRole.Assistant, "ok"));

        await Governanca(provedor).GetResponseAsync([new(ChatRole.Assistant, [chamada]), new(ChatRole.User, "e agora?")]);

        Assert.Equal("11987654321 agendar {\"filtro\":{\"cpfs\":[\"[CPF_1]\"],\"contato\":{\"email\":\"[EMAIL_1]\"},\"ativo\":true},"
            + "\"cpf\":\"[CPF_2]\",\"lista\":[\"[CPF_1]\"],\"dias\":30,\"obs\":null}\ne agora?", provedor.Idas[0]);
        Assert.Equal(52998224725L, chamada.Arguments!["cpf"]);   // quem chamou continua com o valor real
        Assert.Contains(Cpf, chamada.Arguments["filtro"]!.ToString());
    }

    [Fact]
    public async Task Bloqueio_e_modelo_local_tambem_olham_os_argumentos()
    {
        var nuvem = new Provedor(new ChatMessage(ChatRole.Assistant, "nuvem"));
        var local = new Provedor(new ChatMessage(ChatRole.Assistant, "local"));

        await Assert.ThrowsAsync<SensitiveDataBlockedException>(() => Governanca(nuvem, PiiPolicy.Block).GetResponseAsync([Chamada(Cpf)]));
        var r = await Governanca(nuvem, PiiPolicy.RouteToLocal, local).GetResponseAsync([Chamada(Cpf)]);

        Assert.Equal("local", r.Text);
        Assert.Empty(nuvem.Idas);
    }
}
