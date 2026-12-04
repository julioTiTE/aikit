using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace AiKit.AspNetCore;

/// <summary>
/// Trabalho caro (uma chamada à IA) compartilhado por chave:
/// <list type="bullet">
/// <item>pronto há pouco → devolve do cache, sem chamar a IA;</item>
/// <item>já em andamento → quem pedir de novo espera o mesmo resultado (uma chamada só);</item>
/// <item>todos desistiram (o operador continuou digitando e o navegador cancelou) → cancela a chamada e libera a vaga da fila.</item>
/// </list>
/// É o que permite revisar "em segundo plano" sem gastar o servidor de IA a cada tecla.
/// </summary>
public sealed class SharedWork<T>(IMemoryCache cache, TimeSpan ttl) where T : class
{
    private sealed class Entry
    {
        public readonly CancellationTokenSource Cts = new();
        public Task<T> Task = null!;
        public int Waiters;
    }

    private readonly ConcurrentDictionary<string, Entry> _running = new();
    private readonly object _lock = new();

    /// <summary>Quantas chamadas estão em andamento agora (para status e testes).</summary>
    public int Running => _running.Count;

    public async Task<(T Value, bool Cached)> GetAsync(string key, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        if (cache.TryGetValue(key, out T? hit) && hit is not null) return (hit, true);

        Entry entry;
        lock (_lock)
        {
            if (!_running.TryGetValue(key, out entry!))
            {
                var created = new Entry();
                created.Task = System.Threading.Tasks.Task.Run(() => RunAsync(key, created, work));
                _running[key] = created;
                entry = created;
            }
            entry.Waiters++;
        }

        try
        {
            return (await entry.Task.WaitAsync(ct), false);
        }
        finally
        {
            lock (_lock)
            {
                entry.Waiters--;
                if (entry.Waiters == 0 && !entry.Task.IsCompleted)
                {
                    // ninguém mais quer este resultado: para a chamada à IA
                    entry.Cts.Cancel();
                    _running.TryRemove(new KeyValuePair<string, Entry>(key, entry));
                }
            }
        }
    }

    private async Task<T> RunAsync(string key, Entry entry, Func<CancellationToken, Task<T>> work)
    {
        try
        {
            var value = await work(entry.Cts.Token);
            cache.Set(key, value, ttl);
            return value;
        }
        finally
        {
            // (o CancellationTokenSource não é descartado: quem desistiu pode ainda chamar Cancel; sem timer, não vaza nada)
            lock (_lock) _running.TryRemove(new KeyValuePair<string, Entry>(key, entry));
        }
    }
}
