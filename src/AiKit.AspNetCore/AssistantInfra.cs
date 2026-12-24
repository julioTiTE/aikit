using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace AiKit.AspNetCore;

/// <summary>Resultado da última sincronização dos documentos (lido pelo status).</summary>
public sealed class AssistantState
{
    private readonly object _lock = new();

    public DateTime? LastSync { get; private set; }
    public string? LastResult { get; private set; }
    public string? LastError { get; private set; }

    public void Ok(string result)
    {
        lock (_lock) { LastSync = DateTime.Now; LastResult = result; LastError = null; }
    }

    public void Failed(string error)
    {
        lock (_lock) { LastSync = DateTime.Now; LastError = error; }
    }
}

/// <summary>
/// Limites do assistente, sem depender do middleware de rate limiting do app:
/// - por usuário: N perguntas por minuto (janela deslizante);
/// - no servidor: no máximo M respostas sendo geradas ao mesmo tempo; as outras esperam na fila.
/// </summary>
/// <remarks>Também é a fila da extração (AiKit.Extract): revisor e assistente dividem as mesmas vagas do servidor de IA.</remarks>
public sealed class AssistantGate(IOptions<AssistantOptions> options) : AiKit.Extract.IExtractGate
{
    private readonly SemaphoreSlim _slots = new(Math.Max(1, options.Value.MaxConcurrent));
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _recent = new();

    /// <summary>Conta a pergunta do usuário. false = passou do limite do minuto.</summary>
    public bool TryCount(string user) => TryCount(user, options.Value.PerUserPerMinute);

    /// <summary>Igual, com outro limite por minuto (ex.: gRPC, em que "user" é um sistema inteiro).</summary>
    public bool TryCount(string user, int perMinute)
    {
        var limit = Math.Max(1, perMinute);
        var now = DateTime.UtcNow;
        var q = _recent.GetOrAdd(user, _ => new Queue<DateTime>());
        lock (q)
        {
            while (q.Count > 0 && now - q.Peek() > TimeSpan.FromMinutes(1)) q.Dequeue();
            if (q.Count >= limit) return false;
            q.Enqueue(now);
            return true;
        }
    }

    /// <summary>Vaga imediata, se houver. null = servidor ocupado (use <see cref="WaitAsync"/>).</summary>
    public IDisposable? TryEnterNow() => _slots.Wait(0) ? new Slot(_slots) : null;

    /// <summary>Espera uma vaga até QueueTimeoutSeconds. null = desistiu.</summary>
    public async Task<IDisposable?> WaitAsync(CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, options.Value.QueueTimeoutSeconds));
        return await _slots.WaitAsync(timeout, ct) ? new Slot(_slots) : null;
    }

    private sealed class Slot(SemaphoreSlim s) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) s.Release();
        }
    }
}
