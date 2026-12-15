using AiKit.Rag;
using Amazon;
using Amazon.SQS;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AiKit.Sqs;

public static class SqsServiceCollectionExtensions
{
    /// <summary>
    /// Troca a fila de indexação em memória pelo Amazon SQS (ou LocalStack/ElasticMQ com ServiceUrl). Antes ou depois do
    /// AddAiKitIngest, tanto faz. As filas vêm do Terraform (infra/terraform); a saída "variaveis_aikit" traz a configuração.
    /// Credenciais pela cadeia padrão da AWS (variáveis AWS_*, perfil, papel IAM), nunca no appsettings.
    /// <code>builder.Services.AddAiKitIngestSqs(builder.Configuration);   // AiKit:Ingest:Sqs:QueueUrl</code>
    /// </summary>
    public static IServiceCollection AddAiKitIngestSqs(this IServiceCollection services, IConfiguration configuration, Action<SqsIngestOptions>? configure = null)
    {
        services.Configure<SqsIngestOptions>(configuration.GetSection(SqsIngestOptions.SectionName));
        if (configure is not null) services.Configure(configure);

        services.TryAddSingleton<IAmazonSQS>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<SqsIngestOptions>>().Value;
            var region = !string.IsNullOrWhiteSpace(o.Region) ? o.Region
                : Environment.GetEnvironmentVariable("AWS_REGION") is { Length: > 0 } r ? r : "us-east-1";
            var config = new AmazonSQSConfig();
            if (!string.IsNullOrWhiteSpace(o.ServiceUrl))
            {
                config.ServiceURL = o.ServiceUrl;   // emulador local
                config.AuthenticationRegion = region;
            }
            else
            {
                config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
            }
            return new AmazonSQSClient(config);   // credenciais: cadeia padrão do SDK
        });

        services.RemoveAll<IIngestQueue>();
        services.AddSingleton<SqsIngestQueue>();
        services.AddSingleton<IIngestQueue>(sp => sp.GetRequiredService<SqsIngestQueue>());
        return services;
    }
}
