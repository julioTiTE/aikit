using System.Text.RegularExpressions;
using AiKit.Core;
using Microsoft.Extensions.AI;

namespace AiKit.Eval;

/// <summary>
/// "LLM como juiz" (opcional, --juiz): compara a resposta com a esperada e dá nota 0, 1 ou 2.
/// Complementa as verificações determinísticas, mas não as substitui: um juiz pequeno também erra.
/// Se possível, use um modelo maior que o avaliado (--modelo-juiz).
/// </summary>
public sealed partial class Juiz(IChatClient chat)
{
    public async Task<(int? Nota, string? Motivo)> AvaliarAsync(string pergunta, string esperado, string resposta, CancellationToken ct)
    {
        var prompt = $$"""
            Você avalia respostas de um assistente de sistema de saúde.
            Compare a RESPOSTA com a RESPOSTA ESPERADA para a PERGUNTA.
            Nota 2: correta e sem informação inventada. Nota 1: parcialmente correta ou incompleta.
            Nota 0: errada, contraditória ou com informação inventada.
            Ignore marcadores de citação como [1]. Responda APENAS com JSON: {"nota": 0, "motivo": "frase curta"}

            PERGUNTA: {{pergunta}}
            RESPOSTA ESPERADA: {{esperado}}
            RESPOSTA: {{resposta}}
            """;

        var options = AiKitChatOptions.ForFeature("eval.juiz");
        options.Temperature = 0;
        options.MaxOutputTokens = 200;

        var r = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, prompt)], options, ct);
        var nota = Nota().Match(r.Text);
        var motivo = Motivo().Match(r.Text);
        return (nota.Success ? int.Parse(nota.Groups[1].Value) : null,
                motivo.Success ? motivo.Groups[1].Value : r.Text.Trim());
    }

    [GeneratedRegex(@"""nota""\s*:\s*([0-2])")]
    private static partial Regex Nota();

    [GeneratedRegex(@"""motivo""\s*:\s*""([^""]*)""")]
    private static partial Regex Motivo();
}
