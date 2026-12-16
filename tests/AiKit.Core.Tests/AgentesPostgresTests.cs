using System.Text.Json;
using AiKit.Agents;
using AiKit.Agents.Postgres;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiKit.Core.Tests;

/// <summary>Só roda com um PostgreSQL de verdade: variável AIKIT_TEST_PG (o CI sobe um). Sem ela, fica "pulado".</summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AIKIT_TEST_PG")))
            Skip = "Sem PostgreSQL: defina AIKIT_TEST_PG para rodar.";
    }
}

/// <summary>Estado compartilhado: duas "réplicas" (dois stores no mesmo banco) se comportam como uma só.</summary>
public class AgentesPostgresTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 13, 0, 0, TimeSpan.Zero);

    /// <summary>Tabelas próprias por teste (prefixo aleatório): os testes não se atrapalham.</summary>
    private static (NpgsqlDataSource Db, AgentPostgresOptions O) Banco()
    {
        var o = new AgentPostgresOptions
        {
            ConnectionString = Environment.GetEnvironmentVariable("AIKIT_TEST_PG")!,
            TablePrefix = "t" + Guid.NewGuid().ToString("N")[..12],
        };
        return (NpgsqlDataSource.Create(o.ConnectionString), o);
    }

    [PostgresFact]
    public void Memoria_vale_entre_replicas_respeita_dono_e_prazo_e_esquece()
    {
        var (db, o) = Banco();
        var replicaA = new PostgresAgentMemory(db, o);
        var replicaB = new PostgresAgentMemory(db, o);
        replicaA.Save(new AgentMemoryItem("m1", "ana", "minha unidade é a UBS X", T0, T0.AddDays(90)));
        replicaA.Save(new AgentMemoryItem("m2", "ana", "prefiro respostas curtas", T0.AddMinutes(1), T0.AddDays(1)));

        Assert.Equal(new[] { "m1", "m2" }, replicaB.List("ana", T0).Select(m => m.Id));   // gravou numa, lê na outra
        Assert.Empty(replicaB.List("bruno", T0));
        Assert.False(replicaB.Forget("bruno", "m1"));
        Assert.Equal("m1", Assert.Single(replicaB.List("ana", T0.AddDays(2))).Id);        // m2 venceu
        Assert.Equal(1, replicaA.ForgetAll("ana"));
        Assert.Empty(replicaB.List("ana", T0));
    }

    private static PendingAction P(string id, string user = "ana", int minutos = 10) =>
        new(id, "agendar_retorno", "Agendar retorno da ficha F-001",
            new Dictionary<string, JsonElement> { ["ficha"] = JsonSerializer.SerializeToElement("F-001"), ["dias"] = JsonSerializer.SerializeToElement(3) },
            user, T0, T0.AddMinutes(minutos));

    [PostgresFact]
    public void Proposta_criada_numa_replica_e_aprovada_em_outra_uma_vez_so()
    {
        var (db, o) = Banco();
        var replicaA = new PostgresApprovalStore(db, o);
        var replicaB = new PostgresApprovalStore(db, o);

        replicaA.Save(P("p1"));

        Assert.Null(replicaB.Take("p1", "bruno", T0.AddMinutes(1)));     // de outra pessoa: nem confirma que existe
        Assert.Single(replicaB.List("ana", T0.AddMinutes(1)));            // e continua lá para a dona
        var tirada = replicaB.Take("p1", "ana", T0.AddMinutes(1));
        Assert.NotNull(tirada);
        Assert.Equal("F-001", tirada.Arguments["ficha"].GetString());    // argumentos voltam exatos (jsonb)
        Assert.Equal(3, tirada.Arguments["dias"].GetInt32());
        Assert.Equal(T0.AddMinutes(10), tirada.ExpiresAt);
        Assert.Null(replicaA.Take("p1", "ana", T0.AddMinutes(1)));       // uso único entre réplicas
    }

    [PostgresFact]
    public async Task Aprovacao_simultanea_em_varias_replicas_executa_uma_vez()
    {
        var (db, o) = Banco();
        new PostgresApprovalStore(db, o).Save(P("p1"));

        var replicas = Enumerable.Range(0, 8).Select(_ => new PostgresApprovalStore(db, o)).ToList();
        var resultados = await Task.WhenAll(replicas.Select(r => Task.Run(() => r.Take("p1", "ana", T0.AddMinutes(1)))));

        Assert.Single(resultados, x => x is not null);
    }

    [PostgresFact]
    public void Vencida_nao_aparece_nao_executa_e_e_apagada()
    {
        var (db, o) = Banco();
        var store = new PostgresApprovalStore(db, o);
        store.Save(P("velha", minutos: 1));
        store.Save(P("nova", minutos: 30));

        var lista = store.List("ana", T0.AddMinutes(5));
        Assert.Equal("nova", Assert.Single(lista).Id);
        Assert.Null(store.Take("velha", "ana", T0.AddMinutes(5)));

        using var cmd = db.CreateCommand($"SELECT count(*) FROM {o.TablePrefix}_propostas");
        Assert.Equal(1L, (long)cmd.ExecuteScalar()!);                     // LGPD: a vencida (com dado pessoal) sumiu do banco
    }

    [PostgresFact]
    public void Atividade_somada_entre_replicas_e_sem_conteudo()
    {
        var (db, o) = Banco();
        var a = new PostgresAgentActivity(db, o);
        var b = new PostgresAgentActivity(db, o);

        a.Proposed(P("p1"), "agenda");
        b.Proposed(P("p2"), "agenda");
        a.Run(new AgentRunRecord("r1", T0, "ana", "agenda", 0.8, [new AgentStep("proposta", "agendar_retorno", 0, true)], ["p1"], "proposta", 1200));
        b.Run(new AgentRunRecord("r2", T0.AddSeconds(1), "ana", null, null, [], [], "barrada", 800));
        b.Decided("p1", "aprovada", T0.AddMinutes(1), 7);
        a.Decided("p1", "recusada", T0.AddMinutes(2));                    // decisão vale uma vez só

        var s = a.Snapshot(T0.AddMinutes(20));                            // p2 passou do prazo: vencida
        Assert.Equal(2, s.Runs);
        Assert.Equal("r2", s.RecentRuns[0].Id);                           // mais recente primeiro
        Assert.Equal(1, s.Approved);
        Assert.Equal(1, s.Expired);
        Assert.Equal(0.5, s.ApprovalRate);
        Assert.Equal(1, s.Blocked);
        Assert.Equal("proposta", s.RecentRuns[1].Steps[0].Kind);

        using var cmd = db.CreateCommand($"SELECT count(*) FROM information_schema.columns WHERE table_name = '{o.TablePrefix}_decisoes' AND column_name IN ('resumo', 'argumentos')");
        Assert.Equal(0L, (long)cmd.ExecuteScalar()!);                     // a atividade nem tem onde guardar conteúdo
    }

    [Fact]
    public void Configuracao_exige_connection_string_e_prefixo_seguro()
    {
        IConfiguration Config(string? prefixo = null) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AiKit:Agents:Postgres:ConnectionString"] = "Host=localhost;Database=x",
            ["AiKit:Agents:Postgres:TablePrefix"] = prefixo ?? "aikit_agente",
        }).Build();

        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAiKitAgentsPostgres(new ConfigurationBuilder().Build()));
        Assert.Throws<ArgumentException>(() =>
            new ServiceCollection().AddAiKitAgentsPostgres(Config("x; DROP TABLE y")));   // vai direto no SQL: só identificador

        // Substitui os padrões em memória, antes ou depois do AddAiKitAgents
        var services = new ServiceCollection().AddSingleton<IApprovalStore, InMemoryApprovalStore>().AddAiKitAgentsPostgres(Config());
        Assert.IsType<PostgresApprovalStore>(Assert.Single(services, d => d.ServiceType == typeof(IApprovalStore)).ImplementationInstance);
        Assert.Single(services, d => d.ServiceType == typeof(IAgentActivity));
    }
}
