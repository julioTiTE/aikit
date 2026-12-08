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
