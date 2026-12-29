using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AiKit.AspNetCore;
using AiKit.Core;
using AiKit.Core.Governance;
using AiKit.Core.Pii;
using AiKit.Rag;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace AiKit.Sample.Api;

/// <summary>
/// Endpoint único usado pela tela (wwwroot): um POST e um fluxo SSE com tudo o que a UI mostra.
/// Eventos, na ordem em que costumam chegar:
///   privacy     → { masked, policy, items[] }   o que o modelo vai receber
///   stage       → "Buscando no pgvector…"       fase atual (texto)
///   sources     → RagSource[]                    trechos usados (vazio fora do RAG)
///   tool        → { id, name, args }             o modelo pediu uma função C#
///   tool-result → { id, result }                 resultado da função
///   token       → "texto"                        pedaço da resposta
///   error       → "mensagem"                     falha amigável
///   usage       → { input, output, hash }        números para a auditoria
///   done        → {}
/// Qualquer sistema (HTML puro, WebForms, Blazor, React) consome do mesmo jeito.
/// </summary>
public static class PlaygroundEndpoint
{
    private const string AgentPrompt =
        "Você é um assistente da rede municipal de saúde. Use as ferramentas sempre que precisar de dados " +
        "e nunca invente dados de unidades. Responda em português do Brasil, de forma objetiva.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void MapPlayground(this WebApplication app)
    {
        var grupo = app.MapGroup("/api/playground").WithTags("Playground").WithAccess(ApiAccess.Open).Fails(500);
        grupo.MapPost("/stream", HandleAsync).ProducesEvents().Fails(400)
            .Operation("playgroundStream", "Tudo o que a tela mostra, em streaming",
                "Eventos: privacy, stage, sources, tool, tool-result, token, error, usage e done. A falha vem no evento error.");

        // Rótulos da tela: qual modelo/provedor/política estão configurados
        grupo.MapGet("/info", (IOptions<AiKitOptions> kit) => new PlaygroundInfo(
                kit.Value.Chat.Model, kit.Value.Embeddings.Model, kit.Value.Chat.Provider == AiProvider.Ollama, kit.Value.Pii.Policy.ToString()))
            .Operation("playgroundInfo", "Modelo e política de LGPD em uso");
    }

    private static async Task HandleAsync(
        PlaygroundRequest req,
        HttpContext http,
        IChatClient chat,
        RagService rag,
        IPiiRedactor redactor,
        IOptions<AiKitOptions> kit,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var log = loggers.CreateLogger("AiKit.Playground");
        var mode = (req.Mode ?? "chat").ToLowerInvariant();
        var turns = req.Messages ?? [];
        var question = turns.LastOrDefault(t => !IsAssistant(t.Role))?.Content?.Trim() ?? "";

        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        async Task Send(string evt, object? data)
        {
            await http.Response.WriteAsync($"event: {evt}\ndata: {JsonSerializer.Serialize(data, Json)}\n\n", ct);
            await http.Response.Body.FlushAsync(ct);
        }

        if (question.Length == 0)
        {
            await Send("error", "Mensagem vazia.");
            await Send("done", new { });
            return;
        }

        // Só para MOSTRAR: o mascaramento de verdade acontece no GovernanceChatClient
        var session = redactor.CreateSession();
        var masked = session.Redact(question);
        await Send("privacy", new
        {
            masked,
            policy = kit.Value.Pii.Policy.ToString(),
            items = session.Placeholders.Select(p => new { placeholder = p.Key, type = TypeOf(p.Key) }),
        });

        long input = 0, output = 0;
        try
        {
            IAsyncEnumerable<ChatResponseUpdate> updates;

            if (mode == "rag")
            {
                await Send("stage", "Buscando no pgvector…");
                var sources = await rag.SearchAsync(question, ct);
                await Send("sources", sources);
                await Send("stage", sources.Count == 0 ? "Nenhum trecho relevante na base…" : "Montando contexto com as fontes…");
                updates = AsUpdates(rag.AskStreamingAsync(question, sources, ct));
            }
            else
            {
                await Send("sources", Array.Empty<RagSource>());
                await Send("stage", mode == "agent" ? "Escolhendo ferramentas…" : "Enviando ao modelo…");

                var messages = new List<ChatMessage>();
                if (mode == "agent") messages.Add(new(ChatRole.System, AgentPrompt));
                messages.AddRange(turns
                    .Where(t => !string.IsNullOrWhiteSpace(t.Content))
                    .Select(t => new ChatMessage(IsAssistant(t.Role) ? ChatRole.Assistant : ChatRole.User, t.Content)));

                var options = AiKitChatOptions.ForFeature($"playground.{mode}");
                if (mode == "agent") options.Tools = SampleTools.All;

                updates = chat.GetStreamingResponseAsync(messages, options, ct);
            }

            await foreach (var update in updates.WithCancellation(ct))
            {
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case FunctionCallContent call:
                            await Send("stage", "Executando funções C#…");
                            await Send("tool", new { id = call.CallId, name = call.Name, args = call.Arguments });
                            break;
                        case FunctionResultContent result:
                            await Send("tool-result", new { id = result.CallId, result = result.Result });
                            break;
                        case UsageContent usage:
                            input += usage.Details.InputTokenCount ?? 0;
                            output += usage.Details.OutputTokenCount ?? 0;
                            break;
                    }
                }

                if (!string.IsNullOrEmpty(update.Text))
                    await Send("token", update.Text);
            }
        }
        catch (OperationCanceledException)
        {
            return; // o usuário fechou a página
        }
        catch (SensitiveDataBlockedException ex)
        {
            await Send("error", ex.Message);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Falha no playground (modo {Mode})", mode);
            await Send("error", Friendly(ex));
        }

        await Send("usage", new { input, output, hash = Hash(masked) });
        await Send("done", new { });
    }

    private static bool IsAssistant(string? role) => string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase);

    private static string TypeOf(string placeholder) => placeholder[1..placeholder.LastIndexOf('_')];

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    private static string Friendly(Exception ex) => ex switch
    {
        HttpRequestException => "Não consegui falar com o modelo. Confira se o Ollama está rodando (ou a chave de API) e a seção AiKit:Chat do appsettings.",
        Npgsql.NpgsqlException => "A base vetorial (PostgreSQL) não respondeu. No escritório, rode com o perfil escritorio (AiKit:Rag:Store = File).",
        AiKit.Core.Security.TokenBudgetExceededException => ex.Message,
        InvalidOperationException ioe when ioe.Message.Contains("AiKit") => ioe.Message,
        _ => $"Erro inesperado ({ex.GetType().Name}). Veja o log do servidor.",
    };

    private static async IAsyncEnumerable<ChatResponseUpdate> AsUpdates(IAsyncEnumerable<string> texts)
    {
        await foreach (var t in texts) yield return new ChatResponseUpdate(ChatRole.Assistant, t);
    }
}

public sealed record PlaygroundRequest(string? Mode = null, List<ChatTurn>? Messages = null);

public sealed record PlaygroundInfo(string Model, string Embeddings, bool Local, string Policy);
