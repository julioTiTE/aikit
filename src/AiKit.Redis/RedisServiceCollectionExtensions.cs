using AiKit.AspNetCore;
using AiKit.Core.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace AiKit.Redis;

public static class RedisServiceCollectionExtensions
{
    /// <summary>
    /// Prepara o sistema para rodar com várias réplicas (Kubernetes, balanceador) usando Redis:
    /// <list type="bullet">
    /// <item>chaves do Data Protection compartilhadas: o token antifalsificação emitido pela réplica A vale na B;</item>
    /// <item>cache de respostas do assistente comum a todas (uma réplica aprende, todas respondem na hora);</item>
    /// <item>cota de tokens por usuário comum a todas (se ligada em AiKit:Security:TokenBudget);</item>
    /// <item><c>IDistributedCache</c> no Redis, para o próprio sistema usar.</item>
    /// </list>
    /// Pode vir antes ou depois do AddAiKitAssistant. A conexão só abre no primeiro uso; se o Redis cair, o cache vira
    /// "não achei" (o assistente continua) e reconecta sozinho.
    /// <code>builder.Services.AddAiKitRedis(builder.Configuration);   // AiKit:Redis:ConnectionString</code>
    /// </summary>
    public static IServiceCollection AddAiKitRedis(this IServiceCollection services, IConfiguration configuration, Action<AiKitRedisOptions>? configure = null)
    {
        var o = configuration.GetSection(AiKitRedisOptions.SectionName).Get<AiKitRedisOptions>() ?? new AiKitRedisOptions();
        configure?.Invoke(o);
        if (string.IsNullOrWhiteSpace(o.ConnectionString))
            throw new InvalidOperationException(
                $"{AiKitRedisOptions.SectionName}:ConnectionString vazio. Defina por variável de ambiente " +
                "(AiKit__Redis__ConnectionString) ou user-secrets.");
        if (string.IsNullOrWhiteSpace(o.Prefix)) throw new InvalidOperationException($"{AiKitRedisOptions.SectionName}:Prefix vazio.");

        var redisConfig = ConfigurationOptions.Parse(o.ConnectionString);
        redisConfig.AbortOnConnectFail = false;   // Redis fora do ar na subida não derruba o sistema: tenta de novo sozinho
        redisConfig.ClientName ??= o.ApplicationName;
        var connection = new Lazy<IConnectionMultiplexer>(() => ConnectionMultiplexer.Connect(redisConfig));

        services.TryAddSingleton(sp => connection.Value);

        if (o.DataProtection)
        {
            // As chaves ficam no Redis em texto claro (é o padrão do provedor). Em produção, cifre também:
            // .ProtectKeysWithCertificate(...) e Redis com senha e TLS.
            services.AddDataProtection()
                .SetApplicationName(o.ApplicationName)
                .PersistKeysToStackExchangeRedis(() => connection.Value.GetDatabase(), $"{o.Prefix}:dataprotection-keys");
        }

        if (o.DistributedCache)
        {
            services.AddStackExchangeRedisCache(c =>
            {
                c.ConnectionMultiplexerFactory = () => Task.FromResult(connection.Value);
                c.InstanceName = $"{o.Prefix}:cache:";
            });
        }

        if (o.AnswerCache)
        {
            services.RemoveAll<IAnswerCacheStore>();
            services.AddSingleton<IAnswerCacheStore>(sp => new RedisAnswerCacheStore(
                connection.Value, o.Prefix, sp.GetRequiredService<IOptions<AssistantOptions>>(),
                sp.GetRequiredService<ILogger<RedisAnswerCacheStore>>()));
        }

        if (o.TokenBudget)
        {
            services.RemoveAll<ITokenBudgetStore>();
            services.AddSingleton<ITokenBudgetStore>(sp => new RedisTokenBudgetStore(
                connection.Value, o.Prefix, sp.GetRequiredService<ILogger<RedisTokenBudgetStore>>()));
        }
        return services;
    }
}
