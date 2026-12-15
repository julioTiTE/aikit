using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AiKit.Rag;

public static class ServiceCollectionExtensions
{
    /// <summary>Requer AddAiKit antes. Uso: builder.Services.AddAiKit(cfg).AddAiKitRag(cfg);</summary>
    public static IServiceCollection AddAiKitRag(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(RagOptions.SectionName);
        services.Configure<RagOptions>(section);

        var kind = section.GetValue(nameof(RagOptions.Store), VectorStoreKind.Postgres);
        if (kind == VectorStoreKind.File)
            services.AddSingleton<IVectorStore, FileVectorStore>();
        else
            services.AddSingleton<IVectorStore, PgVectorStore>();

        services.AddSingleton<RagService>();
        return services;
    }

    /// <summary>
    /// Fila de indexação: a API responde "recebido" na hora e o worker indexa depois (fatiar + embeddings é lento).
    /// Padrão: fila em memória e o próprio processo como worker (modo escritório, sem Docker).
    /// Com fila externa (AddAiKitIngestRabbitMq, do pacote AiKit.RabbitMQ), o worker pode ser outro processo
    /// (tools/AiKit.Worker) e a base vetorial precisa ser compartilhada (pgvector).
    /// <code>builder.Services.AddAiKitIngest(builder.Configuration);   // AiKit:Ingest</code>
    /// </summary>
    public static IServiceCollection AddAiKitIngest(this IServiceCollection services, IConfiguration configuration, Action<IngestOptions>? configure = null)
    {
        services.Configure<IngestOptions>(configuration.GetSection(IngestOptions.SectionName));
        if (configure is not null) services.Configure(configure);
        services.TryAddSingleton<IIngestQueue, InProcessIngestQueue>();
        services.TryAddSingleton<IngestProcessor>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, IngestWorker>());   // uma vez só
        return services;
    }
}
