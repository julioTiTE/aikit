using AiKit.Core.Governance;
using AiKit.Core.Pii;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AiKit.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registra IChatClient e IEmbeddingGenerator prontos para uso, com o pipeline:
    /// <code>
    /// seu código → FunctionInvocation (agente/tools) → OpenTelemetry → Auditoria → LGPD → provedor
    /// </code>
    /// Uso: builder.Services.AddAiKit(builder.Configuration);
    /// Depois é só injetar IChatClient em qualquer controller, serviço ou componente Blazor.
    /// </summary>
    public static IServiceCollection AddAiKit(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<ChatClientBuilder>? configurePipeline = null)
    {
        var section = configuration.GetSection(AiKitOptions.SectionName);
        services.Configure<AiKitOptions>(section);
        var opts = section.Get<AiKitOptions>() ?? new AiKitOptions();

        services.AddHttpContextAccessor();
        services.TryAddSingleton<IPiiRedactor>(_ => new BrazilianPiiRedactor(opts.Pii));
        services.TryAddSingleton<IAiAuditSink, LoggerAuditSink>();

        var provider = AiProviderFactory.CreateChatClient(opts.Chat);
        var local = opts.LocalChat is null ? null : AiProviderFactory.CreateChatClient(opts.LocalChat);

        var builder = services.AddChatClient(provider)
            .UseFunctionInvocation()
            // Traces e métricas gen_ai.* (modelo, tokens, latência). Conteúdo de mensagens NUNCA vai para a
            // telemetria: este ponto do pipeline ainda vê o texto ANTES do mascaramento LGPD.
            .UseOpenTelemetry(sourceName: AiKitTelemetry.Name, configure: c => c.EnableSensitiveData = false)
            .Use((inner, sp) => new AuditChatClient(
                inner,
                sp.GetRequiredService<IAiAuditSink>(),
                sp.GetService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()))
            .Use((inner, sp) => new GovernanceChatClient(
                inner,
                local,
                sp.GetRequiredService<IPiiRedactor>(),
                opts.Pii,
                sp.GetRequiredService<ILogger<GovernanceChatClient>>()));

        configurePipeline?.Invoke(builder);

        services.AddEmbeddingGenerator(AiProviderFactory.CreateEmbeddingGenerator(opts.Embeddings))
            .UseOpenTelemetry(sourceName: AiKitTelemetry.Name);   // tempo das embeddings (o texto não é registrado)

        return services;
    }
}
