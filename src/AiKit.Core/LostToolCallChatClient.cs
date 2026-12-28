using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AiKit.Core;

/// <summary>
/// Repete UMA vez quando o Ollama perde uma chamada de ferramenta.
/// <para>
/// O qwen2.5 às vezes escreve <c>"arguments": []</c> em vez de <c>{}</c> ao chamar uma ferramenta sem parâmetros. O Ollama
/// não reconhece, descarta a chamada sem erro e devolve uma resposta vazia: o operador lia "não consegui responder" embora
/// o modelo tivesse escolhido a ferramenta certa. Como <c>[]</c> e <c>{}</c> quase empatam, muda de uma máquina para outra.
/// </para>
/// Repetir igual não adianta (temperatura 0 dá a mesma resposta), então a repetição leva um aviso. Só age com ferramentas
/// no pedido e resposta sem texto e sem chamada; nos outros casos nada muda. Os tokens das duas idas entram na conta.
/// </summary>
public sealed class LostToolCallChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public const string Notice =
        "A resposta anterior veio vazia: a chamada da ferramenta tinha formato inválido. Responda de novo. " +
        "Para chamar uma ferramenta sem parâmetros, use \"arguments\": {} (objeto vazio, nunca uma lista).";

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var first = await base.GetResponseAsync(list, options, cancellationToken);
        if (!HasTools(options) || first.FinishReason == ChatFinishReason.Length
            || first.Messages.SelectMany(m => m.Contents).Any(Useful)) return first;

        var second = await base.GetResponseAsync(WithNotice(list), options, cancellationToken);
        Count(second.Messages.SelectMany(m => m.Contents).Any(Useful));
        if (first.Usage is { } spent)
        {
            var total = new UsageDetails();
            total.Add(spent);
            if (second.Usage is { } more) total.Add(more);
            second.Usage = total;
        }
        return second;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!HasTools(options))
        {
            await foreach (var u in base.GetStreamingResponseAsync(messages, options, cancellationToken)) yield return u;
            yield break;
        }

        var list = messages as IList<ChatMessage> ?? messages.ToList();
        // Segura só os pedaços vazios do começo; no primeiro com conteúdo, solta tudo e segue sem atraso
        var held = new List<ChatResponseUpdate>();
        var useful = false;
        await foreach (var u in base.GetStreamingResponseAsync(list, options, cancellationToken))
        {
            if (useful) { yield return u; continue; }
            held.Add(u);
            if (!u.Contents.Any(Useful)) continue;
            useful = true;
            foreach (var h in held) yield return h;
            held.Clear();
        }
        if (useful) yield break;

        if (held.Any(u => u.FinishReason == ChatFinishReason.Length))
        {
            foreach (var h in held) yield return h;
            yield break;
        }

        // Da primeira ida só interessa o gasto (auditoria e cota somam os dois)
        foreach (var usage in held.SelectMany(u => u.Contents).OfType<UsageContent>())
            yield return new ChatResponseUpdate(ChatRole.Assistant, [usage]);
        await foreach (var u in base.GetStreamingResponseAsync(WithNotice(list), options, cancellationToken))
        {
            useful |= u.Contents.Any(Useful);
            yield return u;
        }
        Count(useful);
    }

    private static bool HasTools(ChatOptions? options) => options?.Tools is { Count: > 0 };

    private static bool Useful(AIContent c) => c switch
    {
        TextReasoningContent or UsageContent => false,
        TextContent t => !string.IsNullOrWhiteSpace(t.Text),
        _ => true,   // chamada de ferramenta, imagem, erro…
    };

    private static List<ChatMessage> WithNotice(IList<ChatMessage> messages) => [.. messages, new ChatMessage(ChatRole.System, Notice)];

    private static void Count(bool recovered) =>
        AiKitTelemetry.LostToolCalls.Add(1, new TagList { { "outcome", recovered ? "recuperada" : "vazia" } });
}
