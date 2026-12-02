using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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
}
