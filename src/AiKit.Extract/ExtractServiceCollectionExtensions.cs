using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AiKit.Extract;

public static class ExtractServiceCollectionExtensions
{
    /// <summary>
    /// Registra o <see cref="Extractor"/>. Precisa do modelo e do mascaramento (services.AddAiKit).
    /// Se houver uma <see cref="IExtractGate"/> (o AiKit.AspNetCore registra a fila do assistente), a extração entra nela.
    /// <code>
    /// builder.Services.AddAiKit(builder.Configuration);
    /// builder.Services.AddAiKitExtract();
    /// // ...
    /// var schema = ExtractSchema.Load("ia/fatos-contrato.json");
    /// var fatos  = await extractor.ExtractAsync(schema, texto);
    /// var pontos = Decider.Decide(schema, fatos.Values, camposDaTela);
    /// </code>
    /// </summary>
    public static IServiceCollection AddAiKitExtract(this IServiceCollection services)
    {
        services.TryAddScoped<Extractor>();
        return services;
    }
}
