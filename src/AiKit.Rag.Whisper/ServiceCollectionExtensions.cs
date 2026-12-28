using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AiKit.Rag.Whisper;

public static class WhisperServiceCollectionExtensions
{
    /// <summary>
    /// Áudio e vídeo na base de conhecimento, com citação do minuto. Requer AddAiKit e AddAiKitRag.
    /// Só liga com AiKit:Rag:Whisper:ModelPath; sem ele, não registra nada.
    /// </summary>
    public static IServiceCollection AddAiKitRagWhisper(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(WhisperOptions.SectionName);
        if (string.IsNullOrWhiteSpace(section[nameof(WhisperOptions.ModelPath)])) return services;

        services.Configure<WhisperOptions>(section);
        services.TryAddSingleton<ISpeechToText, WhisperSpeechToText>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDocumentReader, MediaDocumentReader>());
        return services;
    }
}
