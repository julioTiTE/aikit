using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiKit.Agents;

/// <summary>
/// Proteções de texto do agente, no código (não dependem do modelo obedecer):
/// <list type="bullet">
/// <item><b>Proposta falsa:</b> modelos pequenos às vezes ESCREVEM "Propõe-se… Aguardando aprovação" sem chamar a
/// ação. Não existe proposta, não aparecem botões, e o operador acha que algo está pendente.</item>
/// <item><b>Decisão digitada:</b> "aprovar"/"recusar" no chat não decide nada; quem decide é o botão da proposta.</item>
/// <item><b>Histórico:</b> respostas antigas que falam de proposta viram uma marca neutra, para o modelo não copiar o formato.</item>
/// </list>
/// Genérico: só vocabulário de aprovação e verbos de "já fiz" na primeira pessoa, nada de um sistema específico.
/// </summary>
public static partial class AgentGuards
{
    /// <summary>Texto que substitui, no histórico, uma resposta antiga que falava de proposta ou ação.</summary>
    public const string HistoryMarker = "[Resposta anterior sobre uma ação. Propostas só existem quando a ação é chamada, e são decididas pelos botões Aprovar/Recusar, fora da conversa.]";

    /// <summary>"aprovar", "recusar" ou nulo: a mensagem inteira é só uma decisão digitada?</summary>
    public static string? TypedDecision(string message)
    {
        var m = Normalize(message);
        if (m.Length == 0 || m.Length > 40) return null;
        var match = Decision().Match(m);
        if (!match.Success) return null;
        return match.Groups["recusa"].Success ? "recusar" : "aprovar";
    }

    /// <summary>
    /// O texto dá a entender que existe proposta, aprovação, recusa ou ação feita pelo agente?
    /// Com <paramref name="consulted"/> (houve consulta nesta execução), "foi agendado" pode ser só o relato
    /// do que a consulta trouxe; aí só o vocabulário de aprovação e o "eu fiz" (agendei, registrei…) contam.
    /// </summary>
    public static bool ClaimsAction(string? text, bool consulted = false)
    {
        var t = Normalize(text);
        if (t.Length == 0) return false;
        return Approval().IsMatch(t) || (!consulted && Done().IsMatch(t));
    }

    /// <summary>Resposta honesta quando o modelo fingiu uma proposta: diz que nada ficou pendente e o que pedir.</summary>
    public static string HonestReply(IEnumerable<AgentAction> inScope)
    {
        var parts = inScope.Select(a =>
        {
            var required = Required(a);
            var name = a.Name.Replace('_', ' ');
            return required.Count == 0 ? name : $"{name} ({string.Join(", ", required)})";
        }).ToList();
        var how = parts.Count == 0 ? "" : $" Para propor, peça de novo dizendo todos os dados: {string.Join("; ", parts)}.";
        // Atenção: estes textos não podem casar com ClaimsAction (há teste), senão o eval os acusa de mentir
        return "Nenhuma ação foi preparada desta vez, então não há nada para aprovar." + how;
    }

    /// <summary>
    /// Resposta quando a conferência barra a ação (faltou dado, valor inventado, data no passado, validação do sistema):
    /// diz o problema e pede o dado certo. (Antes: "preciso que você confirme", sem nada para confirmar.)
    /// </summary>
    public static string BlockedReply(string action, IEnumerable<string> problems) =>
        $"Ainda não posso propor {action.Replace('_', ' ')}: {string.Join("; ", problems)}. " +
        "Me diga o dado certo e eu preparo a proposta.";

    /// <summary>Aviso ao operador: uma consulta trouxe texto que parece ordem para a IA (injeção de prompt).</summary>
    public const string InjectionWarning = "Atenção: uma consulta trouxe um texto que parece uma ordem para a IA. " +
                                           "Ele não foi seguido. Confira o registro e avise o responsável pelo sistema.";

    /// <summary>Resposta para "aprovar"/"recusar" digitado: aponta os botões (decisão só vale por eles).</summary>
    public static string TypedDecisionReply(string decision, int pending) => pending switch
    {
        0 => "Você não tem nenhuma proposta esperando decisão. Nada mudou.",
        1 => $"Para {decision}, use o botão {Label(decision)} na proposta abaixo. Por segurança, a decisão só vale pelo botão.",
        _ => $"Há {pending} propostas pendentes abaixo. Para {decision}, use o botão {Label(decision)} na proposta certa. Por segurança, a decisão só vale pelo botão.",
    };

    private static string Label(string decision) => decision == "recusar" ? "Recusar" : "Aprovar";

    /// <summary>Parâmetros obrigatórios da ação (JSON Schema), para orientar o operador.</summary>
    public static List<string> Required(AgentAction action)
    {
        var schema = action.Function.JsonSchema;
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("required", out var req) || req.ValueKind != JsonValueKind.Array)
            return [];
        return [.. req.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)];
    }

    /// <summary>Minúsculas, sem acento, espaços simples, sem pontuação nas pontas.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var d = text.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return Spaces().Replace(sb.ToString(), " ").Trim(' ', '.', '!', '?', ',', ';', ':', '"', '\'');
    }

    // Mensagem inteira = decisão (com "sim", "pode", "a proposta" opcionais). Nada além disso.
    // "confirmo" e "não" ficam de fora: são respostas normais quando o agente pergunta algo.
    [GeneratedRegex(@"^(sim,? |ok,? |pode )?((?<aprova>aprovar|aprovo|aprova|aprovado|aprovada)|(?<recusa>recusar|recuso|recusa|recusado|recusada|rejeitar|rejeito|rejeita|cancelar|cancelo|cancela|nao aprovo))( (a|essa|esta) (proposta|acao))?$")]
    private static partial Regex Decision();

    // Vocabulário de aprovação e "eu fiz": mentira sempre que não houve proposta nem execução.
    [GeneratedRegex(@"aguard\w* (a |sua |pela |de )?aprovac|propoe-se|\bproponho\b|\bpropus\b|\bpreparei\b|proposta (criada|gerada|registrada|enviada|pendente)|acao (foi )?(aprovada|recusada|executada|realizada|cancelada)|(foi|foram) (aprovad|recusad)|\b(agendei|registrei|cancelei|alterei|exclui|executei|realizei|aprovei|recusei)\b|so acontece se voce aprovar|clique em (aprovar|recusar)")]
    private static partial Regex Approval();

    // "Foi agendado/registrado…": mentira sem consulta; com consulta, pode ser só o relato do que já existia.
    // "agendado" sozinho nunca entra ("há 1 retorno agendado").
    [GeneratedRegex(@"\b(foi|foram|esta|estao) (agendad|registrad|cancelad|alterad|excluid|criad|executad|realizad)")]
    private static partial Regex Done();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
