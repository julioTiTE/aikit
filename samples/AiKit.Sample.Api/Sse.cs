using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AiKit.Sample.Api;

/// <summary>Escreve Server-Sent Events: cada pedaço de texto vira "event: token".</summary>
public static class Sse
{
    public static async IAsyncEnumerable<string?> Texts(
        IAsyncEnumerable<ChatResponseUpdate> updates, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var u in updates.WithCancellation(ct))
            yield return u.Text;
    }

    public static async Task WriteAsync(
        HttpContext http,
        IAsyncEnumerable<string?> chunks,
        CancellationToken ct,
        (string Event, string Data)? firstEvent = null)
    {
        await using var e = chunks.GetAsyncEnumerator(ct);

        // Busca o primeiro pedaço ANTES de escrever cabeçalhos: se a política LGPD bloquear,
        // a exceção ainda pode virar um 422 normal.
        var hasFirst = await e.MoveNextAsync();

        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        if (firstEvent is { } fe)
            await Send(http, fe.Event, fe.Data, ct);

        if (hasFirst)
        {
            do
            {
                if (!string.IsNullOrEmpty(e.Current))
                    await Send(http, "token", JsonSerializer.Serialize(e.Current), ct);
            } while (await e.MoveNextAsync());
        }

        await Send(http, "done", "{}", ct);
    }

    private static async Task Send(HttpContext http, string evt, string data, CancellationToken ct)
    {
        await http.Response.WriteAsync($"event: {evt}\ndata: {data}\n\n", ct);
        await http.Response.Body.FlushAsync(ct);
    }
}
