using AiKit.Agents.Framework;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

/// <summary>Fluxos duráveis (Microsoft Agent Framework): pausa para aprovação, checkpoint em disco, retomada após reiniciar.</summary>
public sealed class FluxosDuraveisTests : IDisposable
{
    private readonly string _pasta = Path.Combine(Path.GetTempPath(), "aikit-fluxos-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_pasta)) Directory.Delete(_pasta, true); }

    private sealed class Relogio(DateTimeOffset agora) : TimeProvider
    {
        public DateTimeOffset Agora { get; set; } = agora;
        public override DateTimeOffset GetUtcNow() => Agora;
    }

    /// <summary>O "sistema": o que as etapas fizeram de verdade.</summary>
    private sealed class Sistema { public List<string> Feito { get; } = []; }

    private static AgentFlow Fluxo(Sistema s, bool falharAoAgendar = false) =>
        new AgentFlow("retorno_com_aviso", "Agenda o retorno e avisa a unidade.")
            .Requires("ficha", "unidade")
            .Step("conferir", (d, _) => { s.Feito.Add("conferir " + d["ficha"]); d["conferido"] = "sim"; return Task.CompletedTask; })
            .Approval("agendar", d => $"Agendar retorno da ficha {d["ficha"]} na {d["unidade"]}")
            .Step("agendar", (d, _) =>
            {
                if (falharAoAgendar) throw new InvalidOperationException("sistema fora (com dado: F-001)");
                s.Feito.Add($"agendar {d["ficha"]} {d["conferido"]}");
                return Task.CompletedTask;
            })
            .Approval("avisar", d => $"Avisar a {d["unidade"]}")
            .Step("avisar", (d, _) => { s.Feito.Add("avisar " + d["unidade"]); return Task.CompletedTask; });

    private AgentFlowHost Host(Sistema s, Relogio? relogio = null, bool falhar = false) =>
        new([Fluxo(s, falhar)], Options.Create(new AgentFlowOptions { Enabled = true, Path = _pasta, ApprovalHours = 24 }),
            NullLogger<AgentFlowHost>.Instance, relogio ?? new Relogio(new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)));

    private static string Pasta(string pausa) => pausa.Split('-')[0];

    private static readonly Dictionary<string, string> Entrada = new() { ["ficha"] = "F-001", ["unidade"] = "UBS Exemplo Norte I" };

    [Fact]
    public async Task Pausa_na_aprovacao_e_retoma_do_checkpoint_mesmo_depois_de_reiniciar()
    {
        var sistema = new Sistema();
        var inicio = await Host(sistema).StartAsync("retorno_com_aviso", "ana", Entrada);

        Assert.Equal("aguardando", inicio.Status);
        Assert.Equal("Agendar retorno da ficha F-001 na UBS Exemplo Norte I", inicio.Pending!.Summary);
        Assert.Equal(new[] { "conferir F-001" }, sistema.Feito);                        // parou antes de agendar
        Assert.True(Directory.Exists(Path.Combine(_pasta, Pasta(inicio.Pending.Id), "checkpoints")));

        // "Reiniciou": host novo, mesma pasta. O estado (conferido = sim) volta do checkpoint
        var depois = Host(sistema);
        Assert.Single(depois.Pending("ana"));
        var r1 = await depois.DecideAsync(inicio.Pending.Id, "ana", approve: true);
        Assert.Equal("aguardando", r1.Status);
        Assert.Equal("avisar", r1.Pending!.Step);
        Assert.Equal(new[] { "conferir F-001", "agendar F-001 sim" }, sistema.Feito);

        var fim = await Host(sistema).DecideAsync(r1.Pending.Id, "ana", approve: true);   // reiniciou de novo
        Assert.Equal("concluido", fim.Status);
        Assert.Equal(new[] { "conferir", "agendar", "avisar" }, fim.Done);
        Assert.Equal("avisar UBS Exemplo Norte I", sistema.Feito[^1]);
        Assert.False(Directory.Exists(Path.Combine(_pasta, Pasta(inicio.Pending.Id))));        // terminou: dados apagados
    }

    [Fact]
    public async Task Recusa_para_o_fluxo_e_nada_mais_acontece()
    {
        var sistema = new Sistema();
        var host = Host(sistema);
        var inicio = await host.StartAsync("retorno_com_aviso", "ana", Entrada);
        var r = await host.DecideAsync(inicio.Pending!.Id, "ana", approve: false);

        Assert.Equal("recusado", r.Status);
        Assert.Equal(new[] { "conferir F-001" }, sistema.Feito);
        Assert.Empty(host.Pending("ana"));
        Assert.False(Directory.Exists(Path.Combine(_pasta, Pasta(inicio.Pending.Id))));
    }

    [Fact]
    public async Task So_quem_iniciou_decide_e_cada_pausa_vale_uma_vez()
    {
        var sistema = new Sistema();
        var host = Host(sistema);
        var id = (await host.StartAsync("retorno_com_aviso", "ana", Entrada)).Pending!.Id;

        Assert.Empty(host.Pending("bruno"));
        Assert.Equal("invalido", (await host.DecideAsync(id, "bruno", true)).Status);
        Assert.Equal(new[] { "conferir F-001" }, sistema.Feito);

        Assert.Equal("aguardando", (await host.DecideAsync(id, "ana", true)).Status);
        Assert.Equal("invalido", (await host.DecideAsync(id, "ana", true)).Status);    // segunda decisão da mesma pausa
        Assert.Equal(2, sistema.Feito.Count);
    }

    [Fact]
    public async Task Pausa_vencida_cancela_o_fluxo_e_apaga_os_dados()
    {
        var sistema = new Sistema();
        var relogio = new Relogio(new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var host = Host(sistema, relogio);
        var id = (await host.StartAsync("retorno_com_aviso", "ana", Entrada)).Pending!.Id;

        relogio.Agora = relogio.Agora.AddHours(25);
        Assert.Empty(host.Pending("ana"));
        Assert.Equal("invalido", (await host.DecideAsync(id, "ana", true)).Status);
        Assert.False(Directory.Exists(Path.Combine(_pasta, Pasta(id))));
        Assert.Single(sistema.Feito);
    }

    [Fact]
    public async Task Etapa_que_falha_encerra_o_fluxo_sem_seguir_adiante()
    {
        var sistema = new Sistema();
        var host = Host(sistema, falhar: true);
        var id = (await host.StartAsync("retorno_com_aviso", "ana", Entrada)).Pending!.Id;
        var r = await host.DecideAsync(id, "ana", true);

        Assert.Equal("erro", r.Status);
        Assert.Contains("agendar", r.Message);
        Assert.DoesNotContain("F-001", r.Message);                                     // a mensagem da exceção não vaza
        Assert.Equal(new[] { "conferir F-001" }, sistema.Feito);
        Assert.False(Directory.Exists(Path.Combine(_pasta, Pasta(id))));
    }

    [Theory]
    [InlineData("nao_existe", "ficha", "F-1")]
    [InlineData("retorno_com_aviso", "ficha", "F-1")]   // faltou "unidade"
    public async Task Fluxo_inexistente_ou_sem_os_dados_obrigatorios_nao_comeca(string fluxo, string chave, string valor)
    {
        var sistema = new Sistema();
        var r = await Host(sistema).StartAsync(fluxo, "ana", new Dictionary<string, string> { [chave] = valor });
        Assert.Equal("invalido", r.Status);
        Assert.Empty(sistema.Feito);
    }

    [Theory]
    [InlineData("..\\..\\windows")]
    [InlineData("../x")]
    [InlineData("ABCDEF")]
    public async Task Id_fora_do_formato_nao_vira_caminho_de_pasta(string id) =>
        Assert.Equal("invalido", (await Host(new Sistema()).DecideAsync(id, "ana", true)).Status);
}
