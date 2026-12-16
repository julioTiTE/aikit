using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace AiKit.Agents.Postgres;

public static class AgentPostgresServiceCollectionExtensions
{
    /// <summary>
    /// Troca as propostas, a atividade e a memória de longo prazo dos agentes por PostgreSQL. Necessário com mais de uma instância
    /// (Kubernetes, balanceador): a proposta criada numa réplica é aprovada em outra, e o painel soma todas.
    /// Pode vir antes ou depois do AddAiKitAgents.
    /// <code>builder.Services.AddAiKitAgentsPostgres(builder.Configuration);   // AiKit:Agents:Postgres:ConnectionString</code>
    /// </summary>
    public static IServiceCollection AddAiKitAgentsPostgres(this IServiceCollection services, IConfiguration configuration, Action<AgentPostgresOptions>? configure = null)
    {
        var o = configuration.GetSection(AgentPostgresOptions.SectionName).Get<AgentPostgresOptions>() ?? new AgentPostgresOptions();
        configure?.Invoke(o);
        if (string.IsNullOrWhiteSpace(o.ConnectionString))
            throw new InvalidOperationException(
                $"{AgentPostgresOptions.SectionName}:ConnectionString vazio. Defina por variável de ambiente " +
                "(AiKit__Agents__Postgres__ConnectionString) ou user-secrets.");
        PostgresAgentSchema.Valid(o.TablePrefix);

        var db = NpgsqlDataSource.Create(o.ConnectionString);
        var schema = new PostgresAgentSchema(db, o);
        services.RemoveAll<IApprovalStore>();
        services.RemoveAll<IAgentActivity>();
        services.RemoveAll<IAgentMemory>();
        services.AddSingleton<IApprovalStore>(new PostgresApprovalStore(db, schema));
        services.AddSingleton<IAgentActivity>(new PostgresAgentActivity(db, schema, o));
        services.AddSingleton<IAgentMemory>(new PostgresAgentMemory(db, schema));   // usada só com AiKit:Agents:Memory:Enabled
        return services;
    }
}
