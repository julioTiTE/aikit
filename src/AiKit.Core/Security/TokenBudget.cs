using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;

namespace AiKit.Core.Security;

/// <summary>Onde fica a conta de tokens. Padrão: memória do servidor; com o AiKit.Redis, comum a todas as réplicas.</summary>
public interface ITokenBudgetStore
{
    /// <summary>Tokens já gastos pelo usuário nesta janela.</summary>
    ValueTask<long> UsedAsync(string user, long window, CancellationToken ct = default);
    /// <summary>Soma o que uma chamada gastou.</summary>
    ValueTask AddAsync(string user, long window, long tokens, TimeSpan keep, CancellationToken ct = default);
}

public sealed class InMemoryTokenBudgetStore : ITokenBudgetStore
{
    private readonly ConcurrentDictionary<(string User, long Window), long> _used = new();
    private long _current;

    public ValueTask<long> UsedAsync(string user, long window, CancellationToken ct = default) =>
        ValueTask.FromResult(_used.GetValueOrDefault((user, window)));

    public ValueTask AddAsync(string user, long window, long tokens, TimeSpan keep, CancellationToken ct = default)
    {
        // Janela nova: joga fora as anteriores (a memória não cresce com o tempo)
        if (Interlocked.Exchange(ref _current, window) != window)
            foreach (var key in _used.Keys.Where(k => k.Window < window)) _used.TryRemove(key, out _);
        _used.AddOrUpdate((user, window), tokens, (_, v) => v + tokens);
        return ValueTask.CompletedTask;
    }
}

/// <summary>O usuário gastou a cota. As telas do kit respondem 429 (muitas requisições) com esta mensagem.</summary>
public sealed class TokenBudgetExceededException(DateTimeOffset resetAt)
    : InvalidOperationException($"Você atingiu o limite de uso da IA deste período. Volta a funcionar às {resetAt.ToLocalTime():HH:mm}.")
{
    public DateTimeOffset ResetAt { get; } = resetAt;
}

/// <summary>
/// Cota de tokens por usuário. Fica no pipeline, abaixo do FunctionInvocation: conta CADA ida ao modelo, inclusive as
/// voltas de um agente com ferramentas (um pedido pode virar várias chamadas).
/// <para>
/// Por que não o RateLimiter do .NET? Ele reserva antes de executar, e o custo em tokens só se conhece depois da
/// resposta. Aqui a conta fecha depois: quem estourou é barrado na PRÓXIMA chamada (a última pode passar um pouco).
/// </para>
/// Sem requisição HTTP (worker, eval, tarefa interna) não há usuário a cobrar: passa direto.
/// </summary>
public sealed class TokenBudgetChatClient(
    IChatClient inner, ITokenBudgetStore store, TokenBudgetOptions options, IHttpContextAccessor? http, TimeProvider? clock = null)
    : DelegatingChatClient(inner)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly TimeSpan _size = TimeSpan.FromMinutes(Math.Max(1, options.WindowMinutes));

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? chatOptions = null, CancellationToken cancellationToken = default)
    {
        if (User() is not { } user) return await base.GetResponseAsync(messages, chatOptions, cancellationToken);
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var window = await CheckAsync(user, cancellationToken);
        var response = await base.GetResponseAsync(list, chatOptions, cancellationToken);
        await ChargeAsync(user, window, Total(response.Usage) ?? Estimate(list) + Estimate(response.Messages));
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? chatOptions = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (User() is not { } user)
        {
            await foreach (var u in base.GetStreamingResponseAsync(messages, chatOptions, cancellationToken)) yield return u;
            yield break;
        }

        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var window = await CheckAsync(user, cancellationToken);
        long? reported = null;
        long chars = 0;
        try
        {
            await foreach (var u in base.GetStreamingResponseAsync(list, chatOptions, cancellationToken))
            {
                foreach (var c in u.Contents.OfType<UsageContent>()) reported = (reported ?? 0) + (Total(c.Details) ?? 0);
                chars += u.Text.Length;
                yield return u;
            }
        }
        finally
        {
            // Também quando a pessoa fecha a página no meio: o servidor já gastou, então conta
            await ChargeAsync(user, window, reported ?? Estimate(list) + chars / 4);
        }
    }

    private async ValueTask<long> CheckAsync(string user, CancellationToken ct)
    {
        var window = _clock.GetUtcNow().UtcTicks / _size.Ticks;
        if (await store.UsedAsync(user, window, ct) < options.MaxTokens) return window;
        AiKitTelemetry.SecurityEvents.Add(1, new TagList { { "kind", "cota" }, { "rule", "tokens" }, { "origin", "usuario" } });
        throw new TokenBudgetExceededException(new DateTimeOffset((window + 1) * _size.Ticks, TimeSpan.Zero));
    }

    private ValueTask ChargeAsync(string user, long window, long tokens) =>
        store.AddAsync(user, window, Math.Max(1, tokens), _size * 2, CancellationToken.None);

    /// <summary>Mesmo critério do assistente: login; sem login, o IP. Sem requisição, ninguém.</summary>
    private string? User() => http?.HttpContext is not { } ctx ? null
        : ctx.User.Identity is { IsAuthenticated: true, Name: { Length: > 0 } name } ? "u:" + name
        : "ip:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "?");

    private static long? Total(UsageDetails? u) =>
        u is null || (u.TotalTokenCount ?? u.InputTokenCount ?? u.OutputTokenCount) is null ? null
        : u.TotalTokenCount ?? (u.InputTokenCount ?? 0) + (u.OutputTokenCount ?? 0);

    /// <summary>Provedor que não informa o uso: ~4 caracteres por token (aproximação comum).</summary>
    private static long Estimate(IEnumerable<ChatMessage> messages) => messages.Sum(m => (long)m.Text.Length) / 4;
}
