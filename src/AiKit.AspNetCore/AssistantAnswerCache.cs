using AiKit.Rag;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.AspNetCore;

/// <summary>Uma resposta guardada. Question = pergunta já mascarada.</summary>
public sealed record CachedAnswer(
    string Question, string? Stage, float[] Vector, string Answer, List<AssistantSource> Sources, DateTime Created);

/// <summary>
/// Cache de respostas (semantic cache): a mesma dúvida, escrita do mesmo jeito ou quase, é respondida na hora,
/// sem chamar o modelo. É o que mais acelera um servidor sem GPU, porque os usuários repetem muito as perguntas.
/// Regras para não devolver resposta de outra pergunta:
/// - mesma etapa;
/// - mesmos termos (depois de tirar acento, plural e palavras vazias), OU sentido quase idêntico
///   (distância ≤ 0,08) E pelo menos 60% dos termos em comum. "O CEP é obrigatório?" ≠ "O CPF é obrigatório?".
/// Não guarda recusas nem perguntas com dados pessoais. Esvazia quando os documentos mudam.
/// Um 👎 na resposta tira a pergunta do cache.
/// </summary>
public sealed class AssistantAnswerCache
{
    private const double MaxDistance = 0.08;
    private const double MinTermOverlap = 0.6;
    private const int MaxItems = 500;

    private readonly IOptions<AssistantOptions> options;
    private readonly IAnswerCacheStore store;

    /// <summary>Cache num arquivo (AiKit:Assistant:CacheFile): uma instância só.</summary>
    public AssistantAnswerCache(IOptions<AssistantOptions> options, IHostEnvironment env, ILogger<AssistantAnswerCache> log)
        : this(options, new FileAnswerCacheStore(options, env, new ForwardLogger(log))) { }

    /// <summary>Cache num armazenamento qualquer (ex.: Redis, compartilhado entre réplicas).</summary>
    public AssistantAnswerCache(IOptions<AssistantOptions> options, IAnswerCacheStore store)
    {
        this.options = options;
        this.store = store;
    }

    public bool Enabled => options.Value.AnswerCache;

    /// <summary>Id de um item no armazenamento: etapa + termos da pergunta (sem acento, plural e palavras vazias).</summary>
    public static string IdOf(string question, string? stage) => (stage?.Trim().ToLowerInvariant() ?? "") + "|" + Key(question);

    public CachedAnswer? Find(string question, string? stage, ReadOnlyMemory<float> vector)
    {
        if (!Enabled) return null;
        var key = Key(question);
        var terms = Terms(question);
        if (terms.Count == 0) return null;

        CachedAnswer? best = null;
        var bestDistance = double.MaxValue;
        foreach (var item in Items())
        {
            if (!SameStage(item.Stage, stage)) continue;
            if (Key(item.Question) == key) return item;

            var distance = CosineDistance(vector.Span, item.Vector);
            if (distance <= MaxDistance && distance < bestDistance && Overlap(terms, Terms(item.Question)) >= MinTermOverlap)
            {
                best = item;
                bestDistance = distance;
            }
        }
        return best;
    }

    public bool Contains(string question, string? stage)
    {
        if (!Enabled) return false;
        var key = Key(question);
        return Items().Any(i => SameStage(i.Stage, stage) && Key(i.Question) == key);
    }

    public void Store(string question, string? stage, ReadOnlyMemory<float> vector, string answer, IEnumerable<AssistantSource> sources)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(answer)) return;
        store.Put(IdOf(question, stage), new CachedAnswer(question, stage, vector.ToArray(), answer, sources.ToList(), DateTime.UtcNow));

        // Limpeza: sai o que venceu (CacheDays) e, passando do limite, as mais antigas
        var all = store.All().OrderBy(kv => kv.Value.Created.ToUniversalTime()).ToList();
        var limit = DateTime.UtcNow.AddDays(-Math.Max(1, options.Value.CacheDays));
        var old = all.Where(kv => kv.Value.Created.ToUniversalTime() < limit).Select(kv => kv.Key).ToList();
        var excess = all.Count - old.Count - MaxItems;
        if (excess > 0) old.AddRange(all.Where(kv => kv.Value.Created.ToUniversalTime() >= limit).Take(excess).Select(kv => kv.Key));
        if (old.Count > 0) store.Remove(old);
    }

    /// <summary>Esquece a pergunta (em qualquer etapa). Usado quando alguém dá 👎 na resposta.</summary>
    public void Forget(string question)
    {
        var key = Key(question);
        var ids = store.All().Where(kv => Key(kv.Value.Question) == key).Select(kv => kv.Key).ToList();
        if (ids.Count > 0) store.Remove(ids);
    }

    /// <summary>Esvazia tudo (os documentos mudaram: as respostas podem ter mudado).</summary>
    public void Clear() => store.Clear();

    public int Count => Items().Count();

    /// <summary>Itens válidos (dentro de CacheDays). Datas antigas sem fuso são tratadas como UTC.</summary>
    private IEnumerable<CachedAnswer> Items()
    {
        var limit = DateTime.UtcNow.AddDays(-Math.Max(1, options.Value.CacheDays));
        return store.All().Select(kv => kv.Value).Where(i => i.Created.ToUniversalTime() >= limit);
    }

    /// <summary>Repassa os avisos do armazenamento em arquivo para o log do cache (mesma categoria de antes).</summary>
    private sealed class ForwardLogger(ILogger inner) : ILogger<FileAnswerCacheStore>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }

    private static bool SameStage(string? a, string? b) =>
        string.Equals(a?.Trim() ?? "", b?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);

    private static string Key(string question) => string.Join(' ', TextTerms.Tokenize(question).Distinct().OrderBy(t => t));

    private static HashSet<string> Terms(string question) => TextTerms.Tokenize(question).ToHashSet();

    private static double Overlap(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var common = a.Count(b.Contains);
        return (double)common / (a.Count + b.Count - common);
    }

    private static double CosineDistance(ReadOnlySpan<float> a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 1;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na == 0 || nb == 0 ? 1 : 1 - dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }
}
