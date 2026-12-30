using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiKit.Core.Pii;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace AiKit.Core.Governance;

/// <summary>
/// Camada LGPD do pipeline. Fica logo acima do provedor, então TUDO que vai para o modelo
/// passa por aqui, inclusive chamadas e resultados de ferramentas (tool calling) em cada volta do agente.
/// </summary>
public sealed class GovernanceChatClient(
    IChatClient inner,
    IChatClient? localClient,
    IPiiRedactor redactor,
    PiiOptions options,
    ILogger<GovernanceChatClient> logger) : DelegatingChatClient(inner)
{
    /// <summary>Chave em ChatOptions.AdditionalProperties com termos extras a mascarar (IEnumerable&lt;string&gt;).</summary>
    public const string SensitiveTermsKey = "aikit.sensitiveTerms";

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? chatOptions = null, CancellationToken cancellationToken = default)
    {
        if (options.Policy == PiiPolicy.Off)
            return await base.GetResponseAsync(messages, chatOptions, cancellationToken);

        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var session = CreateSession(chatOptions);
        var redacted = RedactMessages(list, session);

        if (session.HasPii)
        {
            var target = Decide(session);
            if (target is not null)
                return await target.GetResponseAsync(list, chatOptions, cancellationToken);
        }

        var response = await base.GetResponseAsync(redacted, chatOptions, cancellationToken);

        if (session.HasPii && options.RestoreInResponse)
            foreach (var m in response.Messages)
                m.Contents = RestoreContents(m.Contents, session, null);

        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? chatOptions = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (options.Policy == PiiPolicy.Off)
        {
            await foreach (var u in base.GetStreamingResponseAsync(messages, chatOptions, cancellationToken))
                yield return u;
            yield break;
        }

        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var session = CreateSession(chatOptions);
        var redacted = RedactMessages(list, session);

        if (session.HasPii)
        {
            var target = Decide(session);
            if (target is not null)
            {
                await foreach (var u in target.GetStreamingResponseAsync(list, chatOptions, cancellationToken))
                    yield return u;
                yield break;
            }
        }

        var restore = session.HasPii && options.RestoreInResponse;
        var restorer = new StreamingRestorer(session);

        await foreach (var update in base.GetStreamingResponseAsync(redacted, chatOptions, cancellationToken))
        {
            if (restore)
                update.Contents = RestoreContents(update.Contents, session, restorer);
            yield return update;
        }

        if (restore)
        {
            var tail = restorer.Flush();
            if (tail.Length > 0)
                yield return new ChatResponseUpdate(ChatRole.Assistant, tail);
        }
    }

    /// <summary>Retorna um cliente alternativo (modelo local) ou null para seguir mascarado.</summary>
    private IChatClient? Decide(PiiSession session)
    {
        var types = string.Join(", ", session.DetectedTypes);
        switch (options.Policy)
        {
            case PiiPolicy.Block:
                logger.LogWarning("Chamada de IA bloqueada: dados pessoais detectados ({Types})", types);
                throw new SensitiveDataBlockedException(session.DetectedTypes);

            case PiiPolicy.RouteToLocal when localClient is not null:
                logger.LogInformation("Dados pessoais detectados ({Types}); usando modelo local", types);
                return localClient;

            default:
                logger.LogInformation("Dados pessoais mascarados antes do envio ({Types})", types);
                return null;
        }
    }

    private PiiSession CreateSession(ChatOptions? chatOptions)
    {
        var session = redactor.CreateSession();
        if (chatOptions?.AdditionalProperties?.TryGetValue(SensitiveTermsKey, out var value) == true
            && value is IEnumerable<string> terms)
        {
            foreach (var t in terms) session.AddTerm(t);
        }
        return session;
    }

    private static List<ChatMessage> RedactMessages(IList<ChatMessage> messages, PiiSession session)
    {
        var result = new List<ChatMessage>(messages.Count);
        foreach (var m in messages)
        {
            var contents = new List<AIContent>(m.Contents.Count);
            foreach (var c in m.Contents)
            {
                contents.Add(c switch
                {
                    TextContent t => new TextContent(session.Redact(t.Text)),
                    FunctionResultContent r => new FunctionResultContent(r.CallId, session.Redact(r.Result?.ToString())),
                    // A chamada volta no histórico com o valor real que a ferramenta recebeu. Cópia: quem chamou não perde o dele
                    FunctionCallContent { Arguments: { Count: > 0 } args } f => new FunctionCallContent(f.CallId, f.Name,
                        args.ToDictionary(a => a.Key, a => MapArgument(a.Value, session.Redact, numbers: true))),
                    _ => c
                });
            }
            result.Add(new ChatMessage(m.Role, contents) { AuthorName = m.AuthorName });
        }
        return result;
    }

    private static IList<AIContent> RestoreContents(IList<AIContent> contents, PiiSession session, StreamingRestorer? restorer)
    {
        var result = new List<AIContent>(contents.Count);
        foreach (var c in contents)
        {
            switch (c)
            {
                case TextContent t:
                    result.Add(new TextContent(restorer is null ? session.Restore(t.Text) : restorer.Push(t.Text)));
                    break;

                // A ferramenta precisa do valor real (ex.: buscar paciente pelo CPF de verdade)
                case FunctionCallContent call when call.Arguments is not null:
                    foreach (var key in call.Arguments.Keys.ToList())
                        call.Arguments[key] = MapArgument(call.Arguments[key], session.Restore, numbers: false);
                    result.Add(call);
                    break;

                default:
                    result.Add(c);
                    break;
            }
        }
        return result;
    }

    /// <summary>
    /// Aplica a máscara (ou a desfaz) em um argumento. O valor pode ser string ou JSON, conforme o provedor, e ter objetos
    /// e listas dentro. Sem nada a trocar, devolve o mesmo valor, com o mesmo tipo.
    /// </summary>
    private static object? MapArgument(object? value, Func<string, string> map, bool numbers)
    {
        switch (value)
        {
            case null or bool: return value;
            case string s: return map(s);
        }

        var before = JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions);
        var after = MapNode(before, map, numbers);
        return JsonNode.DeepEquals(before, after) ? value : JsonSerializer.SerializeToElement(after, AIJsonUtilities.DefaultOptions);
    }

    private static JsonNode? MapNode(JsonNode? node, Func<string, string> map, bool numbers)
    {
        switch (node)
        {
            case JsonObject o:
                var copy = new JsonObject();
                foreach (var (key, child) in o) copy[map(key)] = MapNode(child, map, numbers);
                return copy;

            case JsonArray a:
                return new JsonArray([.. a.Select(child => MapNode(child, map, numbers))]);

            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                return map(v.GetValue<string>());

            // CPF ou telefone enviado como número também é dado pessoal
            case JsonValue v when numbers && v.GetValueKind() == JsonValueKind.Number:
                var text = v.ToJsonString();
                var masked = map(text);
                return masked == text ? v.DeepClone() : masked;

            default:
                return node?.DeepClone();
        }
    }
}

public sealed class SensitiveDataBlockedException(IReadOnlyCollection<string> types)
    : InvalidOperationException($"Envio bloqueado: a mensagem contém dados pessoais ({string.Join(", ", types)}).")
{
    public IReadOnlyCollection<string> Types { get; } = types;
}
