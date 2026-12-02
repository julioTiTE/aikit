using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace AiKit.Core.Governance;

/// <summary>Registro de uma chamada de IA. Guarda só o hash do prompt, nunca o texto (LGPD).</summary>
public sealed record AiAuditEntry(
    DateTimeOffset Timestamp,
    string? UserId,
    string? Feature,
    string? ModelId,
    long? InputTokens,
    long? OutputTokens,
    double ElapsedMs,
    string PromptSha256,
    bool Success,
    string? Error);

/// <summary>Para onde vão os registros. Troque por uma tabela no banco do seu sistema.</summary>
public interface IAiAuditSink
{
    Task WriteAsync(AiAuditEntry entry, CancellationToken cancellationToken = default);
}

public sealed class LoggerAuditSink(ILogger<LoggerAuditSink> logger) : IAiAuditSink
{
    public Task WriteAsync(AiAuditEntry e, CancellationToken cancellationToken = default)
    {
        logger.LogInformation(
            "AI-AUDIT user={User} feature={Feature} model={Model} in={In} out={Out} ms={Ms:F0} ok={Ok} hash={Hash} err={Err}",
            e.UserId, e.Feature, e.ModelId, e.InputTokens, e.OutputTokens, e.ElapsedMs, e.Success, e.PromptSha256, e.Error);
        return Task.CompletedTask;
    }
}

/// <summary>Mede latência, tokens e quem usou qual funcionalidade.</summary>
public sealed class AuditChatClient(IChatClient inner, IAiAuditSink sink, IHttpContextAccessor? http)
    : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var sw = Stopwatch.StartNew();
        try
        {
            var response = await base.GetResponseAsync(list, options, cancellationToken);
            await WriteAsync(list, options, response.ModelId, response.Usage, sw, null, cancellationToken);
            return response;
        }
        catch (Exception ex)
        {
            await WriteAsync(list, options, null, null, sw, ex, CancellationToken.None);
            throw;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var sw = Stopwatch.StartNew();
        string? modelId = null;
        UsageDetails? usage = null;

        await using var e = base.GetStreamingResponseAsync(list, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            ChatResponseUpdate update;
            try
            {
                if (!await e.MoveNextAsync()) break;
                update = e.Current;
            }
            catch (Exception ex)
            {
                await WriteAsync(list, options, modelId, usage, sw, ex, CancellationToken.None);
                throw;
            }

            modelId ??= update.ModelId;
            foreach (var u in update.Contents.OfType<UsageContent>())
            {
                usage ??= new UsageDetails();
                usage.InputTokenCount = (usage.InputTokenCount ?? 0) + (u.Details.InputTokenCount ?? 0);
                usage.OutputTokenCount = (usage.OutputTokenCount ?? 0) + (u.Details.OutputTokenCount ?? 0);
            }
            yield return update;
        }

        await WriteAsync(list, options, modelId, usage, sw, null, cancellationToken);
    }

    private Task WriteAsync(IList<ChatMessage> messages, ChatOptions? options, string? modelId,
        UsageDetails? usage, Stopwatch sw, Exception? error, CancellationToken ct)
    {
        var entry = new AiAuditEntry(
            Timestamp: DateTimeOffset.UtcNow,
            UserId: http?.HttpContext?.User?.Identity?.Name,
            Feature: AiKitChatOptions.GetFeature(options),
            ModelId: modelId,
            InputTokens: usage?.InputTokenCount,
            OutputTokens: usage?.OutputTokenCount,
            ElapsedMs: sw.Elapsed.TotalMilliseconds,
            PromptSha256: Hash(messages),
            Success: error is null,
            Error: error?.GetType().Name);
        return sink.WriteAsync(entry, ct);
    }

    private static string Hash(IList<ChatMessage> messages)
    {
        var text = string.Join("\n", messages.Select(m => m.Text));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }
}
