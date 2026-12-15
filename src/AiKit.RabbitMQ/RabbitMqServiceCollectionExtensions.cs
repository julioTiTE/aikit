using AiKit.Rag;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AiKit.RabbitMQ;

public static class RabbitMqServiceCollectionExtensions
{
    /// <summary>
    /// Troca a fila de indexação em memória pelo RabbitMQ. Antes ou depois do AddAiKitIngest, tanto faz.
    /// Com AiKit:Ingest:RunWorker = false, este processo só publica e o tools/AiKit.Worker consome (pode haver vários).
    /// A base vetorial precisa ser a mesma para a API e os workers (AiKit:Rag:Store = Postgres).
    /// <code>builder.Services.AddAiKitIngestRabbitMq(builder.Configuration);   // AiKit:Ingest:RabbitMQ:ConnectionString</code>
    /// </summary>
    public static IServiceCollection AddAiKitIngestRabbitMq(this IServiceCollection services, IConfiguration configuration, Action<RabbitMqIngestOptions>? configure = null)
    {
        services.Configure<RabbitMqIngestOptions>(configuration.GetSection(RabbitMqIngestOptions.SectionName));
        if (configure is not null) services.Configure(configure);
        services.RemoveAll<IIngestQueue>();
        services.AddSingleton<RabbitMqIngestQueue>();
        services.AddSingleton<IIngestQueue>(sp => sp.GetRequiredService<RabbitMqIngestQueue>());
        return services;
    }
}
