namespace AiKit.Redis;

/// <summary>Configuração em "AiKit:Redis".</summary>
public sealed class AiKitRedisOptions
{
    public const string SectionName = "AiKit:Redis";

    /// <summary>
    /// Connection string do StackExchange.Redis (ex.: "localhost:6379" ou "redis:6379,password=...,ssl=true").
    /// Só por variável de ambiente (AiKit__Redis__ConnectionString) ou user-secrets; nunca no appsettings versionado.
    /// </summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>Prefixo de todas as chaves no Redis (vários sistemas podem dividir o mesmo Redis).</summary>
    public string Prefix { get; set; } = "aikit";

    /// <summary>
    /// Nome da aplicação no Data Protection. Réplicas com o MESMO nome (e o mesmo Redis) decifram os tokens umas das
    /// outras; sistemas diferentes devem ter nomes diferentes.
    /// </summary>
    public string ApplicationName { get; set; } = "aikit";

    /// <summary>Guarda as chaves do Data Protection no Redis (token antifalsificação, cookies). Padrão: sim.</summary>
    public bool DataProtection { get; set; } = true;

    /// <summary>Cache de respostas do assistente no Redis, comum a todas as réplicas. Padrão: sim.</summary>
    public bool AnswerCache { get; set; } = true;

    /// <summary>Conta a cota de tokens (AiKit:Security:TokenBudget) no Redis, comum a todas as réplicas. Padrão: sim.</summary>
    public bool TokenBudget { get; set; } = true;

    /// <summary>Registra IDistributedCache no Redis (para o sistema usar). Padrão: sim.</summary>
    public bool DistributedCache { get; set; } = true;
}
