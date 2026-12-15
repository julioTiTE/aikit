using AiKit.AspNetCore;
using AiKit.Redis;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace AiKit.Core.Tests;

/// <summary>Só roda com um Redis de verdade: variável AIKIT_TEST_REDIS (o CI sobe um). Sem ela, fica "pulado".</summary>
public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AIKIT_TEST_REDIS")))
            Skip = "Sem Redis: defina AIKIT_TEST_REDIS para rodar.";
    }
}

/// <summary>Várias réplicas com Redis: o que uma aprende ou esquece, as outras veem; o token de uma vale na outra.</summary>
public class RedisTests
{
    private static readonly IOptions<AssistantOptions> Opcoes = Options.Create(new AssistantOptions());
    private static readonly float[] Vetor = [0.1f, 0.2f, 0.3f];

    private static string Conexao => Environment.GetEnvironmentVariable("AIKIT_TEST_REDIS")!;

    /// <summary>Uma "réplica": conexão própria, mesmo prefixo (como dois pods apontando para o mesmo Redis).</summary>
    private static (AssistantAnswerCache Cache, RedisAnswerCacheStore Store) Replica(string prefixo)
    {
        var redis = ConnectionMultiplexer.Connect(Conexao);
        var store = new RedisAnswerCacheStore(redis, prefixo, Opcoes, NullLogger<RedisAnswerCacheStore>.Instance);
        return (new AssistantAnswerCache(Opcoes, store), store);
    }

    /// <summary>Pub/sub é assíncrono: espera a outra réplica receber o aviso (até 3 s).</summary>
    private static async Task Esperar(Func<bool> condicao)
    {
        for (var i = 0; i < 60 && !condicao(); i++) await Task.Delay(50);
        Assert.True(condicao(), "o aviso entre réplicas não chegou a tempo");
    }

    [RedisFact]
    public async Task Resposta_guardada_numa_replica_aparece_na_outra()
    {
        var prefixo = "teste-" + Guid.NewGuid().ToString("N")[..8];
        var (a, _) = Replica(prefixo);
        var (b, _) = Replica(prefixo);
        Assert.Equal(0, b.Count);   // B já carregou (e assinou os avisos) antes de A gravar

        a.Store("como emitir a segunda via do cartão", null, Vetor, "Na recepção, com documento.", []);

        await Esperar(() => b.Contains("como emitir a segunda via do cartão", null));
        Assert.Equal("Na recepção, com documento.", b.Find("como emitir a segunda via do cartão", null, Vetor)!.Answer);

        // Réplica nova (subiu depois): lê o que já está no Redis
        var (c, _) = Replica(prefixo);
        Assert.True(c.Contains("como emitir a segunda via do cartão", null));
    }

    [RedisFact]
    public async Task Esquecer_e_limpar_valem_para_todas_as_replicas()
    {
        var prefixo = "teste-" + Guid.NewGuid().ToString("N")[..8];
        var (a, _) = Replica(prefixo);
        var (b, _) = Replica(prefixo);
        a.Store("qual o horário da farmácia", null, Vetor, "Das 7h às 19h.", []);
        a.Store("onde fica a sala de vacina", null, Vetor, "No térreo.", []);
        await Esperar(() => b.Count == 2);

        b.Forget("qual o horário da farmácia");    // alguém deu 👎 na réplica B
        await Esperar(() => !a.Contains("qual o horário da farmácia", null));
        Assert.True(a.Contains("onde fica a sala de vacina", null));

        a.Clear();                                  // documentos mudaram
        await Esperar(() => b.Count == 0);
    }

    [RedisFact]
    public void Token_cifrado_numa_replica_abre_na_outra()
    {
        var prefixo = "teste-" + Guid.NewGuid().ToString("N")[..8];
        IDataProtector Protetor()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AiKit:Redis:ConnectionString"] = Conexao,
                ["AiKit:Redis:Prefix"] = prefixo,
            }).Build();
            var sp = new ServiceCollection().AddLogging().AddAiKitRedis(config).BuildServiceProvider();
            return sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("teste-antifalsificacao");
        }

        var cifrado = Protetor().Protect("sessao-do-operador");
        Assert.Equal("sessao-do-operador", Protetor().Unprotect(cifrado));   // outra "réplica", mesmas chaves
    }

    [Fact]
    public void Redis_fora_do_ar_vira_cache_vazio_sem_derrubar_o_assistente()
    {
        var redis = ConnectionMultiplexer.Connect(new ConfigurationOptions
        {
            EndPoints = { "127.0.0.1:1" }, AbortOnConnectFail = false, ConnectTimeout = 200, SyncTimeout = 200,
        });
        var cache = new AssistantAnswerCache(Opcoes,
            new RedisAnswerCacheStore(redis, "teste", Opcoes, NullLogger<RedisAnswerCacheStore>.Instance));

        cache.Store("pergunta", null, Vetor, "resposta", []);   // não lança
        Assert.Null(cache.Find("pergunta", null, Vetor));
        Assert.False(cache.Contains("pergunta", null));
        cache.Forget("pergunta");
        cache.Clear();
    }

    [Fact]
    public void Sem_connection_string_explica_como_configurar()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAiKitRedis(new ConfigurationBuilder().Build()));
        Assert.Contains("AiKit__Redis__ConnectionString", ex.Message);
    }

    [Fact]
    public void Redis_troca_o_cache_em_arquivo_em_qualquer_ordem()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AiKit:Redis:ConnectionString"] = "127.0.0.1:1,abortConnect=false,connectTimeout=200",
        }).Build();

        var antes = new ServiceCollection();
        antes.AddAiKitRedis(config);
        antes.AddAiKitAssistant(config);   // o kit registra o arquivo com TryAdd: não sobrescreve o Redis
        var a = Assert.Single(antes, d => d.ServiceType == typeof(IAnswerCacheStore));
        Assert.NotNull(a.ImplementationFactory);

        var depois = new ServiceCollection();
        depois.AddAiKitAssistant(config);
        depois.AddAiKitRedis(config);      // troca o arquivo pelo Redis
        var b = Assert.Single(depois, d => d.ServiceType == typeof(IAnswerCacheStore));
        Assert.NotNull(b.ImplementationFactory);
    }
}
