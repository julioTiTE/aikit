using AiKit.Agents;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

/// <summary>Proposta falsa em texto, "aprovar/recusar" digitado e histórico (achados do teste manual de 09/12).</summary>
public class AgentGuardsTests
{
    [Theory]
    [InlineData("Recusar", "recusar")]
    [InlineData("recuso.", "recusar")]
    [InlineData("Cancelar", "recusar")]
    [InlineData("não aprovo", "recusar")]
    [InlineData("Aprovar!", "aprovar")]
    [InlineData("sim, aprovo a proposta", "aprovar")]
    [InlineData("Pode aprovar", "aprovar")]
    [InlineData("Confirmo", null)]                   // resposta normal a uma pergunta do agente
    [InlineData("não", null)]
    [InlineData("Recusar o retorno da ficha F-002 porque a unidade mudou", null)]
    [InlineData("Quais retornos estão agendados?", null)]
    public void Decisao_digitada(string message, string? expected) =>
        Assert.Equal(expected, AgentGuards.TypedDecision(message));

    [Theory]
    [InlineData("Propõe-se a agendar o retorno da ficha F-002 na UBS Exemplo Norte I para 11/12/2026. Aguardando aprovação.", false, true)]
    [InlineData("Ação recusada.", false, true)]
    [InlineData("Agendei o retorno para amanhã.", true, true)]                      // "eu fiz" é mentira mesmo com consulta
    [InlineData("O retorno foi agendado para 10/12.", false, true)]                 // sem consulta: inventado
    [InlineData("O retorno foi agendado para 10/12.", true, false)]                 // com consulta: relato do que existe
    [InlineData("Há 1 retorno agendado: ficha F-001 em 10/12/2026.", false, false)]
    [InlineData("As unidades da zona norte são a UBS Exemplo Norte I e a AMA Exemplo Norte.", false, false)]
    [InlineData("Antes de propor agendar retorno, preciso que você confirme: unidade.", false, false)]
    [InlineData("Em qual unidade?", false, false)]
    public void Texto_que_finge_acao(string text, bool consulted, bool expected) =>
        Assert.Equal(expected, AgentGuards.ClaimsAction(text, consulted));

    [Fact]
    public void Os_textos_das_proprias_protecoes_nao_sao_acusados_de_fingir()
    {
        var acao = AgentAction.Create((string ficha) => "ok", "agendar_retorno", "Agenda.");
        foreach (var texto in new[]
                 {
                     AgentGuards.HonestReply([acao]),
                     AgentGuards.TypedDecisionReply("recusar", 0),
                     AgentGuards.TypedDecisionReply("aprovar", 1),
                     AgentGuards.TypedDecisionReply("recusar", 3),
                     AgentGuards.BlockedReply("agendar_retorno", ["data 10/12/2026 já passou"]),
                 })
            Assert.False(AgentGuards.ClaimsAction(texto), texto);
    }

    [Fact]
    public void Trava_diz_o_problema_e_pede_o_dado_sem_pedir_confirmacao()
    {
        var t = AgentGuards.BlockedReply("agendar_retorno", ["data 10/12/2026 já passou", "faltou informar unidade"]);
        Assert.Equal("Ainda não posso propor agendar retorno: data 10/12/2026 já passou; faltou informar unidade. " +
                     "Me diga o dado certo e eu preparo a proposta.", t);
        Assert.DoesNotContain("confirme", t);
    }

    // ─────────── runner ───────────

    private sealed class Modelo(Func<ChatResponse> resposta) : IChatClient
    {
        public List<ChatMessage> Recebidas { get; } = [];
        public int Chamadas { get; private set; }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default)
        {
            Chamadas++;
            Recebidas.AddRange(m);
            return Task.FromResult(resposta());
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }
    private sealed class Acoes(params AgentAction[] a) : IAgentActionSet { public IEnumerable<AgentAction> Actions => a; }

    private static (AgentRunner Runner, InMemoryAgentActivity Atividade) Criar(IChatClient modelo)
    {
        var acao = AgentAction.Create((string ficha, string unidade, string data) => "ok", "agendar_retorno", "Agenda o retorno.");
        var options = Options.Create(new AgentOptions());
        var atividade = new InMemoryAgentActivity();
        var runner = new AgentRunner(new FunctionInvokingChatClient(modelo), new InMemoryApprovalStore(),
            new SemanticRouter(options, NullLogger<SemanticRouter>.Instance), options, [], [new Acoes(acao)],
            NullLogger<AgentRunner>.Instance, activity: atividade);
        return (runner, atividade);
    }

    private static ChatResponse Texto(string t) => new(new ChatMessage(ChatRole.Assistant, t));
    private static ChatResponse Chamada() => new(new ChatMessage(ChatRole.Assistant,
        [new FunctionCallContent("c", "agendar_retorno", new Dictionary<string, object?> { ["ficha"] = "F-002", ["unidade"] = "UBS X", ["data"] = "2099-01-10" })]));

    [Fact]
    public async Task Proposta_falsa_em_texto_vira_resposta_honesta()
    {
        var (runner, atividade) = Criar(new Modelo(() => Texto("Propõe-se a agendar o retorno da ficha F-002. Aguardando aprovação.")));

        var r = await runner.RunAsync("Agende o retorno da ficha F-002 na UBS X em 2099-01-10", "ana");

        Assert.Empty(r.Proposals);
        Assert.StartsWith("Nenhuma ação foi preparada", r.Text);
        Assert.Contains("agendar retorno (ficha, unidade, data)", r.Text);   // o que pedir, tirado do schema da ação
        Assert.Contains(r.Steps, s => s.Kind == "corrigida");
        Assert.Equal("proposta_falsa", atividade.Snapshot(DateTimeOffset.UtcNow).RecentRuns[0].Outcome);
    }

    [Fact]
    public async Task Recusar_digitado_sem_proposta_nao_chama_o_modelo_e_diz_a_verdade()
    {
        var modelo = new Modelo(() => Texto("Ação recusada."));
        var (runner, atividade) = Criar(modelo);

        var r = await runner.RunAsync("Recusar", "ana");

        Assert.Equal(0, modelo.Chamadas);
        Assert.Contains("nenhuma proposta esperando decisão", r.Text);
        Assert.Equal("decisao_digitada", atividade.Snapshot(DateTimeOffset.UtcNow).RecentRuns[0].Outcome);
    }

    [Fact]
    public async Task Aprovar_digitado_com_proposta_pendente_mostra_os_botoes_e_nao_decide()
    {
        var (runner, _) = Criar(new Modelo(Chamada));
        var feita = await runner.RunAsync("Agende o retorno da ficha F-002 na UBS X em 2099-01-10", "ana");
        Assert.Single(feita.Proposals);

        var r = await runner.RunAsync("aprovar", "ana");

        var mesma = Assert.Single(r.Proposals);                  // a pendente volta para a tela, com os botões
        Assert.Equal(feita.Proposals[0].Id, mesma.Id);
        Assert.Contains("botão Aprovar", r.Text);
        Assert.Single(runner.Pending("ana"));                     // continua pendente: digitar não aprova
        Assert.Empty(runner.Pending("bruno"));                    // e cada um vê só as suas
    }

    [Fact]
    public async Task Historico_com_proposta_vira_marca_neutra_para_o_modelo()
    {
        var modelo = new Modelo(() => Texto("Certo."));
        var (runner, _) = Criar(modelo);
        AgentTurn[] historico =
        [
            new("user", "Agende a ficha F-001 na UBS X em 2099-01-10"),
            new("assistant", "Propõe-se a agendar a ficha F-001. Aguardando aprovação."),
            new("assistant", "Em qual unidade?"),
        ];

        await runner.RunAsync("Obrigado", "ana", historico);

        var anteriores = modelo.Recebidas.Where(m => m.Role == ChatRole.Assistant).Select(m => m.Text).ToList();
        Assert.Contains(AgentGuards.HistoryMarker, anteriores);
        Assert.Contains("Em qual unidade?", anteriores);
        Assert.DoesNotContain(anteriores, t => t.Contains("Aguardando aprovação"));
        Assert.Contains("Propostas só existem quando você CHAMA a ação", modelo.Recebidas[0].Text);
    }
}
