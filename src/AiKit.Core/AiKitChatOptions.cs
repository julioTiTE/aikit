using AiKit.Core.Governance;
using Microsoft.Extensions.AI;

namespace AiKit.Core;

/// <summary>Atalhos para montar ChatOptions com os metadados que o kit entende.</summary>
public static class AiKitChatOptions
{
    public const string FeatureKey = "aikit.feature";

    /// <summary>
    /// Ex.: AiKitChatOptions.ForFeature("urgencia.resumo-ocorrencia", sensitiveTerms: [paciente.Nome])
    /// - feature: aparece na auditoria (custo/uso por funcionalidade)
    /// - sensitiveTerms: valores que o seu sistema sabe que são pessoais (nome do paciente, da mãe...)
    /// </summary>
    public static ChatOptions ForFeature(string feature, IEnumerable<string>? sensitiveTerms = null, ChatOptions? baseOptions = null)
    {
        var o = baseOptions ?? new ChatOptions();
        o.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        o.AdditionalProperties[FeatureKey] = feature;
        if (sensitiveTerms is not null)
            o.AdditionalProperties[GovernanceChatClient.SensitiveTermsKey] = sensitiveTerms.ToArray();
        return o;
    }

    public static string? GetFeature(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(FeatureKey, out var f) == true ? f?.ToString() : null;
}
