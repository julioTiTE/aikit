using System.Text.Json;
using AiKit.AspNetCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace AiKit.Redis;

/// <summary>
/// Cache de respostas do assistente comum a todas as réplicas.
/// <para>
/// Cada réplica guarda um <b>espelho em memória</b> (a busca por semelhança percorre os itens, então ler tudo do Redis a
/// cada pergunta seria lento). O Redis guarda a verdade num hash (<c>{prefixo}:respostas</c>, id → item) e avisa as
/// outras réplicas por <b>pub/sub</b> (<c>{prefixo}:respostas:avisos</c>) a cada item novo, apagado ou limpeza.
/// É o mesmo desenho de um cache em dois níveis (L1 local + L2 compartilhado), com invalidação por mensagem.
/// </para>
/// <para>
/// LGPD: só entra pergunta já mascarada (o cache não guarda pergunta com dado pessoal). O hash expira em CacheDays dias
/// sem uso. Se o Redis cair, o cache responde "não achei" e o espelho é recarregado quando a conexão volta.
/// </para>
/// </summary>
public sealed class RedisAnswerCacheStore : IAnswerCacheStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(30);

    private readonly IConnectionMultiplexer _redis;
    private readonly RedisKey _hash;
    private readonly RedisChannel _channel;
    private readonly IOptions<AssistantOptions> _options;
    private readonly ILogger _log;
    private readonly string _instance = Guid.NewGuid().ToString("N");   // ignora os próprios avisos
    private readonly object _lock = new();
    private Dictionary<string, CachedAnswer>? _mirror;
    private bool _subscribed;
    private DateTime _failedAt = DateTime.MinValue;

    public RedisAnswerCacheStore(IConnectionMultiplexer redis, string prefix, IOptions<AssistantOptions> options, ILogger<RedisAnswerCacheStore> log)
    {
        _redis = redis;
        _hash = $"{prefix}:respostas";
        _channel = RedisChannel.Literal($"{prefix}:respostas:avisos");
        _options = options;
        _log = log;
        // Conexão caiu e voltou: avisos podem ter se perdido no meio. Recarrega tudo no próximo uso.
        _redis.ConnectionRestored += (_, _) => { lock (_lock) _mirror = null; };
    }

    public IReadOnlyCollection<KeyValuePair<string, CachedAnswer>> All()
    {
        lock (_lock) return (Mirror() ?? []).ToList();
    }

    public void Put(string id, CachedAnswer item)
    {
        var json = JsonSerializer.Serialize(item, Json);
        lock (_lock) { if (Mirror() is { } mirror) mirror[id] = item; }
        Write("gravar", db =>
        {
            db.HashSet(_hash, id, json, flags: CommandFlags.FireAndForget);
            db.KeyExpire(_hash, Ttl, CommandFlags.FireAndForget);
            _redis.GetSubscriber().Publish(_channel, $"{_instance}\nput\n{id}\n{json}", CommandFlags.FireAndForget);
        });
    }

    public void Remove(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return;
        lock (_lock) if (_mirror is not null) foreach (var id in ids) _mirror.Remove(id);
        Write("apagar", db =>
        {
            db.HashDelete(_hash, ids.Select(i => (RedisValue)i).ToArray(), CommandFlags.FireAndForget);
            _redis.GetSubscriber().Publish(_channel, $"{_instance}\ndel\n{string.Join('\n', ids)}", CommandFlags.FireAndForget);
        });
    }

    public void Clear()
    {
        lock (_lock) if (_mirror is not null) _mirror.Clear();
        Write("limpar", db =>
        {
            db.KeyDelete(_hash, CommandFlags.FireAndForget);
            _redis.GetSubscriber().Publish(_channel, $"{_instance}\nclear", CommandFlags.FireAndForget);
        });
    }

    private TimeSpan Ttl => TimeSpan.FromDays(Math.Max(1, _options.Value.CacheDays));

    /// <summary>Espelho local; carrega do Redis na primeira vez (ou depois de reconectar). Null: Redis indisponível agora.</summary>
    private Dictionary<string, CachedAnswer>? Mirror()
    {
        if (_mirror is not null) return _mirror;
        if (DateTime.UtcNow - _failedAt < RetryAfterFailure) return null;   // não insiste a cada pergunta
        try
        {
            if (!_subscribed)
            {
                _redis.GetSubscriber().Subscribe(_channel, (_, message) => OnMessage(message));
                _subscribed = true;
            }
            var loaded = new Dictionary<string, CachedAnswer>();
            foreach (var entry in _redis.GetDatabase().HashGetAll(_hash))
            {
                try
                {
                    if (JsonSerializer.Deserialize<CachedAnswer>(entry.Value.ToString(), Json) is { } item) loaded[entry.Name.ToString()] = item;
                }
                catch (JsonException) { /* item ilegível (versão antiga): ignora */ }
            }
            _mirror = loaded;
            return _mirror;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _failedAt = DateTime.UtcNow;
            _log.LogWarning("Assistente IA: Redis indisponível para o cache de respostas ({Tipo}); seguindo sem cache por {Segundos} s.",
                ex.GetType().Name, (int)RetryAfterFailure.TotalSeconds);
            return null;
        }
    }

    /// <summary>Aviso de outra réplica: aplica no espelho (sem ir ao Redis).</summary>
    private void OnMessage(RedisValue message)
    {
        var parts = message.ToString().Split('\n');
        if (parts.Length < 2 || parts[0] == _instance) return;
        lock (_lock)
        {
            if (_mirror is null) return;   // ainda não carregou: vai ler tudo do Redis no próximo uso
            switch (parts[1])
            {
                case "put" when parts.Length >= 4:
                    try
                    {
                        // O JSON pode ter quebra de linha dentro de texto? Não: o serializador escapa "\n" como "\\n".
                        if (JsonSerializer.Deserialize<CachedAnswer>(parts[3], Json) is { } item) _mirror[parts[2]] = item;
                    }
                    catch (JsonException) { _mirror = null; }
                    break;
                case "del":
                    foreach (var id in parts.Skip(2)) _mirror.Remove(id);
                    break;
                case "clear":
                    _mirror.Clear();
                    break;
            }
        }
    }

    private void Write(string what, Action<IDatabase> write)
    {
        try { write(_redis.GetDatabase()); }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _log.LogWarning("Assistente IA: não foi possível {Operacao} no cache do Redis ({Tipo}).", what, ex.GetType().Name);
        }
    }
}
