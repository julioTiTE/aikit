using System.Security.Cryptography;
using System.Text;
using AiKit.Core.Security;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace AiKit.Redis;

/// <summary>
/// A cota de tokens comum a todas as réplicas (sem isto, 2 réplicas = 2 cotas). A chave leva só o resumo (hash) do
/// usuário, nunca o nome. Com o Redis fora do ar, a cota deixa passar: o assistente não para por causa do contador.
/// </summary>
public sealed class RedisTokenBudgetStore(IConnectionMultiplexer redis, string prefix, ILogger<RedisTokenBudgetStore> log) : ITokenBudgetStore
{
    private string Key(string user, long window) =>
        $"{prefix}:cota:{window}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user)))[..32]}";

    public async ValueTask<long> UsedAsync(string user, long window, CancellationToken ct = default)
    {
        try { return (long?)await redis.GetDatabase().StringGetAsync(Key(user, window)) ?? 0; }
        catch (Exception ex) when (ex is RedisException or TimeoutException) { Warn(ex); return 0; }
    }

    public async ValueTask AddAsync(string user, long window, long tokens, TimeSpan keep, CancellationToken ct = default)
    {
        try
        {
            var db = redis.GetDatabase();
            var key = Key(user, window);
            await db.StringIncrementAsync(key, tokens);
            await db.KeyExpireAsync(key, keep);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException) { Warn(ex); }
    }

    private void Warn(Exception ex) => log.LogWarning("Cota de tokens: Redis indisponível ({Error}); deixando passar", ex.GetType().Name);
}
