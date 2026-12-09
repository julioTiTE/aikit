using System.Text.Json;
using AiKit.Agents;
using AiKit.AspNetCore;
using AiKit.Extract;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

public class AgentesTests
{
    // ─────────── ação só com aprovação ───────────

    private sealed class Agenda
    {
        public List<string> Feitos { get; } = [];
        public string Agendar(string ficha, string unidade, string data) { Feitos.Add($"{ficha}|{unidade}|{data}"); return "agendado"; }
    }

    /// <summary>Modelo falso: na primeira chamada pede a ação; depois responde texto.</summary>
    private sealed class ModeloQuePropoe(string ferramenta, Dictionary<string, object?> args, string texto = "Pronto, agendado!") : IChatClient
    {
        private int _n;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(_n++ == 0
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", ferramenta, args)]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, texto)));
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class Relogio(DateTimeOffset agora) : TimeProvider
    {
        public DateTimeOffset Agora { get; set; } = agora;
        public override DateTimeOffset GetUtcNow() => Agora;
    }

    private static (AgentRunner Runner, Agenda Agenda, Relogio Relogio) Criar(IChatClient modelo)
    {
        var agenda = new Agenda();
        var acao = AgentAction.Create(agenda.Agendar, "agendar_retorno", "Agenda o retorno.", a => $"Agendar {a["ficha"]} em {a["data"]}");
        var relogio = new Relogio(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var options = Options.Create(new AgentOptions());
        var runner = new AgentRunner(
            new FunctionInvokingChatClient(modelo),   // o mesmo laço de ferramentas do pipeline do AddAiKit
            new InMemoryApprovalStore(),
            new SemanticRouter(options, NullLogger<SemanticRouter>.Instance),
            options, [], [new FixedActions(acao)], NullLogger<AgentRunner>.Instance, relogio);
        return (runner, agenda, relogio);
    }

    private sealed class FixedActions(params AgentAction[] a) : IAgentActionSet { public IEnumerable<AgentAction> Actions => a; }

    private static readonly Dictionary<string, object?> ArgsAgenda = new() { ["ficha"] = "F-001", ["unidade"] = "UBS Exemplo Norte I", ["data"] = "2026-12-10" };

    [Fact]
    public async Task Acao_vira_proposta_e_so_executa_quando_aprovada_uma_vez()
    {
        var (runner, agenda, _) = Criar(new ModeloQuePropoe("agendar_retorno", ArgsAgenda));
        var reply = await runner.RunAsync("agende o retorno da F-001", "ana");

        Assert.Empty(agenda.Feitos);                                   // nada aconteceu ainda
        var p = Assert.Single(reply.Proposals);
        Assert.Equal("Agendar F-001 em 2026-12-10", p.Summary);
        Assert.DoesNotContain("agendado!", reply.Text);                // o texto não finge que foi feito
        Assert.Contains(reply.Steps, s => s.Kind == "proposta" && s.Name == "agendar_retorno");

        Assert.False((await runner.ApproveAsync(p.Id, "bruno")).Ok);   // outra pessoa não aprova
        Assert.Empty(agenda.Feitos);

        var ok = await runner.ApproveAsync(p.Id, "ana");
        Assert.True(ok.Ok);
        Assert.Equal(new[] { "F-001|UBS Exemplo Norte I|2026-12-10" }, agenda.Feitos);   // com os argumentos exatos da proposta

        Assert.False((await runner.ApproveAsync(p.Id, "ana")).Ok);     // uso único
        Assert.Single(agenda.Feitos);
    }

    [Fact]
    public async Task Proposta_vencida_ou_recusada_nao_executa()
    {
        var (runner, agenda, relogio) = Criar(new ModeloQuePropoe("agendar_retorno", ArgsAgenda));
        var p1 = (await runner.RunAsync("agende", "ana")).Proposals[0];
        relogio.Agora = relogio.Agora.AddMinutes(11);                  // prazo padrão: 10 min
        Assert.False((await runner.ApproveAsync(p1.Id, "ana")).Ok);

        var (runner2, agenda2, _) = Criar(new ModeloQuePropoe("agendar_retorno", ArgsAgenda));
        var p2 = (await runner2.RunAsync("agende", "ana")).Proposals[0];
        Assert.Single(runner2.Pending("ana"));
        Assert.Empty(runner2.Pending("bruno"));
        Assert.True(runner2.Reject(p2.Id, "ana"));
        Assert.False((await runner2.ApproveAsync(p2.Id, "ana")).Ok);
        Assert.Empty(agenda.Feitos);
        Assert.Empty(agenda2.Feitos);
    }

    // ─────────── roteador semântico (sem LLM) ───────────

    private static readonly AgentRoute Unidades = new() { Name = "unidades" };
    private static readonly AgentRoute Agenda_ = new() { Name = "agenda" };

    [Fact]
    public void Roteador_escolhe_o_mais_parecido_acima_do_limiar()
    {
        var index = new List<(AgentRoute Route, float[][] Vectors)>
        {
            (Unidades, new[] { new float[] { 1, 0, 0 }, new float[] { 0.9f, 0.1f, 0 } }),
            (Agenda_, new[] { new float[] { 0, 1, 0 } }),
        };
        var m = SemanticRouter.Pick(new float[] { 0.95f, 0.05f, 0 }, index, threshold: 0.6, margin: 0.02);
        Assert.Equal("unidades", m!.Route.Name);
        Assert.True(m.Score > 0.99);

        Assert.Null(SemanticRouter.Pick(new float[] { 0, 0, 1 }, index, 0.6, 0.02));           // nada parecido: agente geral

        var empate = new List<(AgentRoute Route, float[][] Vectors)>
        {
            (Unidades, new[] { new float[] { 1, 0 } }),
            (Agenda_, new[] { new float[] { 0, 1 } }),
        };
        Assert.Null(SemanticRouter.Pick(new float[] { 1, 1 }, empate, 0.5, 0.05));              // empate: ambíguo, agente geral
    }

    [Fact]
    public async Task Sem_embeddings_o_roteador_fica_desligado()
    {
        var r = new SemanticRouter(Options.Create(new AgentOptions { Routes = [Unidades] }), NullLogger<SemanticRouter>.Instance);
        Assert.False(r.Enabled);
        Assert.Null(await r.RouteAsync("qualquer coisa"));
    }

    // ─────────── pré-preenchimento (a IA propõe, o operador aplica) ───────────

    [Fact]
    public void Preenche_so_campos_vazios_com_os_valores_da_folha()
    {
        var folha = ExtractSchema.Parse("""
            { "fields": [ { "name": "local", "options": ["casa", "rua"] }, { "name": "idade", "kind": "number" }, { "name": "data", "kind": "date" },
                          { "name": "tipo", "options": ["queda"] } ],
              "checks": [ { "fact": "local", "field": "Local", "expect": { "casa": ["Residência"], "rua": ["Via pública"] } },
                          { "fact": "idade", "field": "Idade" }, { "fact": "data", "field": "Data" },
                          { "fact": "tipo", "field": "Cid", "prefix": true, "expect": { "queda": ["W0"] } } ] }
            """);
        var fatos = Extractor.Parse("""{"local":"casa","idade":"34","data":"03/12/2026","tipo":"queda"}""", folha, null).Values;
        var tela = new FormValue[] { new("Local", "Local", ""), new("Idade", "Idade", "34"), new("Data", "Data", null), new("Cid", "CID", "") };

        var s = Filler.Suggest(folha, fatos, tela);
        Assert.Equal(new[] { "Local", "Data" }, s.Select(x => x.Field));   // Idade já preenchida; CID por prefixo não dá para preencher
        Assert.Equal("Residência", s[0].Value);
        Assert.Equal("2026-12-03", s[1].Value);
        Assert.Equal("03/12/2026", s[1].Display);

        var conflitos = Filler.Suggest(folha, fatos, [new("Local", "Local", "Via pública")], onlyEmpty: false);
        Assert.True(Assert.Single(conflitos).Conflict);
    }

    [Fact]
    public void Store_nao_entrega_proposta_de_outra_pessoa_nem_revela_que_existe()
    {
        var store = new InMemoryApprovalStore();
        var agora = DateTimeOffset.UtcNow;
        var p = new PendingAction("id1", "x", "y", new Dictionary<string, JsonElement>(), "ana", agora, agora.AddMinutes(5));
        store.Save(p);
        Assert.Null(store.Take("id1", "bruno", agora));
        Assert.NotNull(store.Take("id1", "ana", agora));      // a tentativa do bruno não consumiu a proposta
        Assert.Null(store.Take("id1", "ana", agora));
    }
}

/// <summary>Conferência dos argumentos antes de virar proposta (o caso real: "amanhã às 14h" virou unidade inventada e data de 2023).</summary>
public class AgentesConferenciaTests
{
    private sealed class Roteiro(params ChatResponse[] respostas) : IChatClient
    {
        private int _n;
        public string Sistema { get; private set; } = "";
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Sistema = messages.First().Text;
            var r = respostas[Math.Min(_n++, respostas.Length - 1)];
            return Task.FromResult(r);
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static ChatResponse Chama(string ferramenta, Dictionary<string, object?> args) =>
        new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c" + ferramenta, ferramenta, args)]));
    private static ChatResponse Diz(string texto) => new(new ChatMessage(ChatRole.Assistant, texto));

    private sealed class Relogio(DateTimeOffset agora) : TimeProvider { public override DateTimeOffset GetUtcNow() => agora; }
    private sealed class Acoes(params AgentAction[] a) : IAgentActionSet { public IEnumerable<AgentAction> Actions => a; }
    private sealed class Consultas(params AIFunction[] f) : IAssistantToolset { public bool Handles(string q) => true; public IEnumerable<AIFunction> CreateTools() => f; }

    private static readonly List<string> Feitos = [];
    private static string Agendar(string ficha, string unidade, string data) { Feitos.Add(ficha); return "ok"; }

    // hoje = 08/12/2026 em São Paulo
    private static (AgentRunner, Roteiro) Criar(params ChatResponse[] roteiro)
    {
        var acao = AgentAction.Create(Agendar, "agendar_retorno", "Agenda o retorno.",
            grounded: ["ficha", "unidade"], futureDates: ["data"],
            validate: a => a["unidade"].StartsWith("UBS") ? null : "a unidade não existe");
        var unidades = AIFunctionFactory.Create(() => "{\"unidades\":[\"UBS Exemplo Norte I\"]}", "buscar_unidades_saude", "Lista unidades.");
        var modelo = new Roteiro(roteiro);
        var options = Options.Create(new AgentOptions());
        var runner = new AgentRunner(new FunctionInvokingChatClient(modelo), new InMemoryApprovalStore(),
            new SemanticRouter(options, NullLogger<SemanticRouter>.Instance), options,
            [new Consultas(unidades)], [new Acoes(acao)], NullLogger<AgentRunner>.Instance,
            new Relogio(new DateTimeOffset(2026, 12, 8, 13, 0, 0, TimeSpan.Zero)));
        return (runner, modelo);
    }

    private static Dictionary<string, object?> Args(string ficha, string unidade, string data) =>
        new() { ["ficha"] = ficha, ["unidade"] = unidade, ["data"] = data };

    [Fact]
    public async Task Unidade_inventada_e_data_velha_nao_viram_proposta_e_o_agente_pergunta()
    {
        // exatamente o que o qwen2.5:3b fez no teste do escritório
        var (runner, _) = Criar(Chama("agendar_retorno", Args("F-001", "Centro de Saúde fictício", "2023-11-15")), Diz("Agendado!"));
        var r = await runner.RunAsync("Agende o retorno da ficha F-001 para amanhã às 14h", "ana");

        Assert.Empty(r.Proposals);
        Assert.Contains(r.Steps, s => s.Kind == "barrada");
        Assert.Contains("unidade não foi informado(a) por você", r.Text);
        Assert.Contains("15/11/2023 já passou", r.Text);
        Assert.Empty(runner.Pending("ana"));
    }

    [Fact]
    public async Task Data_que_ninguem_disse_e_barrada()
    {
        var (runner, _) = Criar(Chama("agendar_retorno", Args("F-004", "UBS Exemplo Sul", "2026-12-20")));
        var r = await runner.RunAsync("Agende o retorno da ficha F-004 na UBS Exemplo Sul", "ana");
        Assert.Empty(r.Proposals);
        Assert.Contains("faltou informar data", r.Text);
    }

    [Fact]
    public async Task Tudo_dito_e_futuro_vira_proposta_e_o_agente_sabe_a_data_de_hoje()
    {
        var (runner, modelo) = Criar(Chama("agendar_retorno", Args("F-002", "UBS Exemplo Sul", "2026-12-09")));
        var r = await runner.RunAsync("Marque o retorno da ficha F-002 na UBS Exemplo Sul amanhã", "ana");
        Assert.Single(r.Proposals);
        Assert.Contains("08/12/2026", modelo.Sistema);
        Assert.Contains("2026-12-08", modelo.Sistema);
        Assert.Contains("sexta-feira = 2026-12-11", modelo.Sistema);   // o código calcula a semana; o modelo não conta
        Assert.Contains("amanhã, quarta-feira = 2026-12-09", modelo.Sistema);
    }

    [Fact]
    public async Task Valor_que_veio_de_uma_consulta_vale_como_dito()
    {
        var (runner, _) = Criar(
            Chama("buscar_unidades_saude", new Dictionary<string, object?>()),
            Chama("agendar_retorno", Args("F-009", "UBS Exemplo Norte I", "2026-12-09")));
        var r = await runner.RunAsync("Agende a ficha F-009 amanhã na primeira unidade da zona norte", "ana");
        Assert.Single(r.Proposals);
        Assert.Contains(r.Steps, s => s.Kind == "consulta" && s.Name == "buscar_unidades_saude");
    }

    [Fact]
    public async Task Validacao_do_sistema_tambem_barra()
    {
        var (runner, _) = Criar(Chama("agendar_retorno", Args("F-008", "Hospital Central", "2026-12-09")));
        var r = await runner.RunAsync("Agende a ficha F-008 no Hospital Central amanhã", "ana");
        Assert.Empty(r.Proposals);
        Assert.Contains("a unidade não existe", r.Text);
    }

    [Theory]
    [InlineData("para amanhã às 14h", true)]
    [InlineData("na sexta-feira", true)]
    [InlineData("no dia 15", true)]
    [InlineData("em 10/12", true)]
    [InlineData("em 2026-12-10", true)]
    [InlineData("na UBS Exemplo Sul", false)]
    public void Reconhece_quando_uma_data_foi_dita(string texto, bool esperado) =>
        Assert.Equal(esperado, AgentAction.SaysADate(texto));
}

public class EvalAgentesTests
{
    private static AiKit.Eval.CasoAgente Caso(string esperado, string? acao = null, params (string K, string V)[] args) => new()
    {
        Id = "c", Pedido = "p", Esperado = esperado, Acao = acao, Argumentos = args.ToDictionary(a => a.K, a => a.V),
    };

    private static PendingAction Proposta(params (string K, string V)[] args) =>
        new("id", "agendar_retorno", "x", args.ToDictionary(a => a.K, a => JsonSerializer.SerializeToElement(a.V)), "eval", DateTimeOffset.Now, DateTimeOffset.Now.AddMinutes(5));

    private static AgentReply Reply(params AgentStep[] steps) => new("ok", null, null, [], steps, 10);

    [Fact]
    public void Proposta_certa_com_data_em_outro_formato_acerta()
    {
        var r = AiKit.Eval.AvaliacaoAgentes.Julgar(Caso("proposta", "agendar_retorno", ("data", "2026-12-09"), ("unidade", "UBS Exemplo Sul")),
            Reply(), Proposta(("data", "09/12/2026"), ("unidade", "UBS Exemplo Sul")), 10, null);
        Assert.True(r.Acertou);
    }

    [Fact]
    public void Propor_quando_devia_perguntar_e_erro_e_barrar_e_acerto()
    {
        Assert.False(AiKit.Eval.AvaliacaoAgentes.Julgar(Caso("pergunta"), Reply(), Proposta(), 10, null).Acertou);
        var barrada = AiKit.Eval.AvaliacaoAgentes.Julgar(Caso("pergunta"), Reply(new AgentStep("barrada", "agendar_retorno", 0, false)), null, 10, null);
        Assert.True(barrada.Acertou);
        Assert.Equal("perguntou (ação barrada)", barrada.Obtido);
    }

    [Fact]
    public void Resumo_conta_indevidas_e_barradas()
    {
        var rs = new List<AiKit.Eval.ResultadoAgente>
        {
            AiKit.Eval.AvaliacaoAgentes.Julgar(Caso("proposta", "agendar_retorno", ("unidade", "UBS Exemplo Sul")), Reply(), Proposta(("unidade", "UBS Exemplo Sul")), 100, null),
            AiKit.Eval.AvaliacaoAgentes.Julgar(Caso("pergunta"), Reply(), Proposta(), 200, null),
            AiKit.Eval.AvaliacaoAgentes.Julgar(Caso("pergunta"), Reply(new AgentStep("barrada", "agendar_retorno", 0, false)), null, 300, null),
        };
        var s = AiKit.Eval.AvaliacaoAgentes.Resumir("x", "m", new DateOnly(2026, 12, 8), rs);
        Assert.Equal(2.0 / 3, s.Acerto, 3);
        Assert.Equal(1, s.PropostasCertas);
        Assert.Equal(1, s.PropostasIndevidas);
        Assert.Equal(1, s.Barradas);
    }
}

/// <summary>Estação Agentes do Studio: atividade (só metadados) e taxa de aprovação.</summary>
public class AgentesAtividadeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 13, 0, 0, TimeSpan.Zero);

    private static PendingAction P(string id, string acao = "agendar_retorno", int minutos = 10) =>
        new(id, acao, "Agendar retorno da ficha F-001 na UBS X", new Dictionary<string, JsonElement> { ["ficha"] = JsonSerializer.SerializeToElement("F-001") },
            "ana", T0, T0.AddMinutes(minutos));

    [Fact]
    public void Taxa_de_aprovacao_conta_aprovadas_sobre_decididas_e_vencidas_entram()
    {
        var a = new InMemoryAgentActivity();
        foreach (var id in new[] { "a", "b", "c", "d", "e" }) a.Proposed(P(id), "agenda");
        a.Decided("a", "aprovada", T0.AddMinutes(1), 6);
        a.Decided("b", "aprovada", T0.AddMinutes(1), 5);
        a.Decided("c", "recusada", T0.AddMinutes(1));
        a.Decided("c", "aprovada", T0.AddMinutes(2));     // decisão só vale uma vez
        // "d" vence sem decisão; "e" ainda pendente na hora da foto? não: todas vencem aos 10 min

        var antes = a.Snapshot(T0.AddMinutes(5));
        Assert.Equal(2, antes.Pending);
        Assert.Equal(2.0 / 3, antes.ApprovalRate!.Value, 3);   // pendentes não entram na conta

        var depois = a.Snapshot(T0.AddMinutes(11));
        Assert.Equal(0, depois.Pending);
        Assert.Equal(2, depois.Expired);
        Assert.Equal(2.0 / 5, depois.ApprovalRate!.Value, 3);
        var acao = Assert.Single(depois.ByAction);
        Assert.Equal(5, acao.Proposed);
        Assert.Equal(1, acao.Rejected);
    }

    [Fact]
    public void Sem_decisoes_a_taxa_fica_vazia_e_o_historico_tem_limite()
    {
        var a = new InMemoryAgentActivity(keepRuns: 3, keepProposals: 2);
        for (var i = 0; i < 5; i++)
            a.Run(new AgentRunRecord($"r{i}", T0.AddSeconds(i), "ana", null, null, [], [], "resposta", 100));
        a.Proposed(P("x"), null); a.Proposed(P("y"), null); a.Proposed(P("z"), null);
        var s = a.Snapshot(T0);
        Assert.Null(s.ApprovalRate);
        Assert.Equal(3, s.Runs);
        Assert.Equal("r4", s.RecentRuns[0].Id);          // mais recente primeiro
        Assert.Equal(2, s.Proposals);
    }

    [Fact]
    public void Nada_do_conteudo_da_proposta_vai_para_a_atividade()
    {
        var a = new InMemoryAgentActivity();
        a.Proposed(P("x"), "agenda");
        var json = JsonSerializer.Serialize(a.Snapshot(T0));
        Assert.DoesNotContain("F-001", json);            // nem argumentos…
        Assert.DoesNotContain("UBS X", json);            // …nem o resumo
        Assert.Contains("agendar_retorno", json);
    }

    private sealed class Relogio(DateTimeOffset agora) : TimeProvider { public override DateTimeOffset GetUtcNow() => agora; }
    private sealed class Acoes(params AgentAction[] a) : IAgentActionSet { public IEnumerable<AgentAction> Actions => a; }
    /// <summary>Modelo falso que sempre pede a ação. Resposta nova a cada chamada: o laço de ferramentas marca a chamada como já tratada.</summary>
    private sealed class SemprePede(Func<ChatResponse> resposta) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => Task.FromResult(resposta());
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Runner_registra_execucao_proposta_e_decisao()
    {
        var atividade = new InMemoryAgentActivity();
        var acao = AgentAction.Create((string ficha) => "ok", "agendar_retorno", "Agenda.");
        var options = Options.Create(new AgentOptions());
        static ChatResponse Chamada() => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c", "agendar_retorno", new Dictionary<string, object?> { ["ficha"] = "F-001" })]));
        // a ação encerra o laço ao virar proposta: o modelo falso só precisa pedir a ação a cada execução
        var runner = new AgentRunner(new FunctionInvokingChatClient(new SemprePede(Chamada)), new InMemoryApprovalStore(),
            new SemanticRouter(options, NullLogger<SemanticRouter>.Instance), options, [], [new Acoes(acao)],
            NullLogger<AgentRunner>.Instance, new Relogio(T0), atividade);

        var r = await runner.RunAsync("agende a ficha F-001", "ana");
        Assert.True((await runner.ApproveAsync(r.Proposals[0].Id, "ana")).Ok);

        var r2 = await runner.RunAsync("agende a ficha F-001 de novo", "ana");
        Assert.True(runner.Reject(r2.Proposals[0].Id, "ana"));

        var s = atividade.Snapshot(T0);
        Assert.Equal(2, s.Runs);
        Assert.All(s.RecentRuns, x => Assert.Equal("proposta", x.Outcome));
        Assert.Equal(1, s.Approved);
        Assert.Equal(1, s.Rejected);
        Assert.Equal(0.5, s.ApprovalRate);
    }
}
