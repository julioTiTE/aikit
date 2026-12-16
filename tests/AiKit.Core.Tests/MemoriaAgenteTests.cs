using AiKit.Agents;
using AiKit.Core.Pii;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

/// <summary>Memória de longo prazo: o operador pede, o código grava (sem modelo), sem dado pessoal, com prazo e esquecimento.</summary>
public class MemoriaAgenteTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly AgentMemoryOptions Opcoes = new() { Enabled = true, MaxItems = 3, Days = 90 };

    [Theory]
    [InlineData("Lembre que minha unidade é a UBS Exemplo Norte I", "lembrar", "minha unidade é a UBS Exemplo Norte I")]
    [InlineData("por favor, lembre-se de que eu prefiro respostas curtas.", "lembrar", "eu prefiro respostas curtas")]
    [InlineData("anote que trabalho no turno da tarde", "lembrar", "trabalho no turno da tarde")]
    [InlineData("O que você sabe sobre mim?", "consultar", null)]
    [InlineData("Esqueça tudo", "esquecer_tudo", null)]
    public void Reconhece_os_pedidos_de_memoria(string mensagem, string tipo, string? texto)
    {
        var c = AgentMemoryCommands.Parse(mensagem);
        Assert.NotNull(c);
        Assert.Equal((tipo, texto), (c.Kind, c.Text));
    }

    [Theory]
    [InlineData("Lembre de me avisar amanhã")]          // lembrete, não memória (sem "que")
    [InlineData("Agende o retorno da ficha F-001")]
    [InlineData("Quais unidades tem na zona norte?")]
    public void Pedido_comum_nao_e_memoria(string mensagem) => Assert.Null(AgentMemoryCommands.Parse(mensagem));

    [Fact]
    public void Grava_lista_recusa_dado_pessoal_repetido_e_excesso_e_esquece_tudo()
    {
        var memoria = new InMemoryAgentMemory();
        var pii = new BrazilianPiiRedactor();
        (string Reply, bool Ok) Fazer(string msg, string user = "ana") =>
            AgentMemoryCommands.Execute(AgentMemoryCommands.Parse(msg)!, user, memoria, Opcoes, pii, Agora);

        Assert.True(Fazer("lembre que minha unidade é a UBS Exemplo Norte I").Ok);
        var cpf = Fazer("lembre que o CPF do paciente é 529.982.247-25");
        Assert.False(cpf.Ok);
        Assert.Contains("CPF", cpf.Reply);
        Assert.Contains("Isso eu já tinha anotado", Fazer("lembre que minha unidade é a UBS Exemplo Norte I").Reply);
        Assert.True(Fazer("lembre que prefiro respostas curtas").Ok);
        Assert.True(Fazer("lembre que trabalho à tarde").Ok);
        Assert.False(Fazer("lembre que gosto de tabelas").Ok);                        // cheia (3): não apaga nada sozinha

        Assert.Equal(3, memoria.List("ana", Agora).Count);
        Assert.Empty(memoria.List("bruno", Agora));                                   // cada operador vê só a sua
        Assert.Contains("UBS Exemplo Norte I", Fazer("o que você sabe sobre mim?").Reply);

        var id = memoria.List("ana", Agora)[0].Id;
        Assert.False(memoria.Forget("bruno", id));                                    // não apaga a de outra pessoa
        Assert.Contains("3 lembrança", Fazer("esqueça tudo").Reply);
        Assert.Empty(memoria.List("ana", Agora));
    }

    [Fact]
    public void Arquivo_sobrevive_a_reinicio_e_lembranca_vence_no_prazo()
    {
        var arquivo = Path.Combine(Path.GetTempPath(), "aikit-memoria-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            new FileAgentMemory(arquivo).Save(new AgentMemoryItem("a1", "ana", "minha unidade é a UBS X", Agora, Agora.AddDays(90)));
            var depois = new FileAgentMemory(arquivo);                                // "reiniciou"
            Assert.Equal("minha unidade é a UBS X", Assert.Single(depois.List("ana", Agora)).Text);
            Assert.Empty(depois.List("ana", Agora.AddDays(91)));                     // venceu: some
            Assert.DoesNotContain("UBS X", File.ReadAllText(arquivo));               // e sai do arquivo
        }
        finally { File.Delete(arquivo); }
    }

    // ─────────── no agente ───────────

    /// <summary>Modelo falso que guarda as instruções recebidas e pede a ação com os argumentos dados.</summary>
    private sealed class Modelo(Dictionary<string, object?>? args = null) : IChatClient
    {
        private int _n;
        public string Instrucoes { get; private set; } = "";
        public int Chamadas => _n;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Instrucoes = messages.First(m => m.Role == ChatRole.System).Text ?? "";
            return Task.FromResult(_n++ == 0 && args is not null
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "agendar_retorno", args)]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class Relogio(DateTimeOffset agora) : TimeProvider { public override DateTimeOffset GetUtcNow() => agora; }
    private sealed class Acoes(params AgentAction[] a) : IAgentActionSet { public IEnumerable<AgentAction> Actions => a; }

    private static AgentRunner Agente(IChatClient modelo, IAgentMemory memoria, bool ligada = true)
    {
        var acao = AgentAction.Create((string ficha, string unidade, string data) => "ok", "agendar_retorno", "Agenda o retorno.",
            grounded: ["ficha", "unidade"]);
        var options = Options.Create(new AgentOptions { Memory = new AgentMemoryOptions { Enabled = ligada } });
        return new AgentRunner(new FunctionInvokingChatClient(modelo), new InMemoryApprovalStore(),
            new SemanticRouter(options, NullLogger<SemanticRouter>.Instance), options, [], [new Acoes(acao)],
            NullLogger<AgentRunner>.Instance, new Relogio(Agora), memory: memoria, pii: new BrazilianPiiRedactor());
    }

    [Fact]
    public async Task Pedido_de_memoria_e_respondido_pelo_codigo_sem_chamar_o_modelo()
    {
        var modelo = new Modelo();
        var memoria = new InMemoryAgentMemory();
        var r = await Agente(modelo, memoria).RunAsync("Lembre que minha unidade é a UBS Exemplo Norte I", "ana");

        Assert.Equal(0, modelo.Chamadas);
        Assert.StartsWith("Anotado", r.Text);
        Assert.Contains(r.Steps, s => s.Kind == "memoria" && s.Name == "lembrar");
        Assert.Single(memoria.List("ana", Agora));
    }

    [Fact]
    public async Task Lembranca_entra_nas_instrucoes_e_vale_como_dito_pelo_operador()
    {
        var memoria = new InMemoryAgentMemory();
        memoria.Save(new AgentMemoryItem("m1", "ana", "minha unidade é a UBS Exemplo Norte I", Agora, Agora.AddDays(90)));
        var args = new Dictionary<string, object?> { ["ficha"] = "F-001", ["unidade"] = "UBS Exemplo Norte I", ["data"] = "2026-12-10" };

        // Com memória: a unidade não foi dita nesta conversa, mas está na memória → vira proposta
        var com = new Modelo(args);
        var r1 = await Agente(com, memoria).RunAsync("agende o retorno da ficha F-001 na minha unidade amanhã", "ana");
        Assert.Contains("UBS Exemplo Norte I", com.Instrucoes);
        Assert.Single(r1.Proposals);

        // Sem memória (desligada): o mesmo pedido é barrado, porque a IA "inventou" a unidade
        var sem = new Modelo(args);
        var r2 = await Agente(sem, memoria, ligada: false).RunAsync("agende o retorno da ficha F-001 na minha unidade amanhã", "ana");
        Assert.DoesNotContain("UBS Exemplo Norte I", sem.Instrucoes);
        Assert.Empty(r2.Proposals);

        // A memória de outra pessoa não entra
        var outro = new Modelo(args);
        await Agente(outro, memoria).RunAsync("agende o retorno da ficha F-001 na minha unidade amanhã", "bruno");
        Assert.DoesNotContain("UBS Exemplo Norte I", outro.Instrucoes);
    }
}
