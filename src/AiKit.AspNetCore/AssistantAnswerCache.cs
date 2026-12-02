using System.Text.Json;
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
public sealed class AssistantAnswerCache(IOptions<AssistantOptions> options, IHostEnvironment env, ILogger<AssistantAnswerCache> log)
{
    private const double MaxDistance = 0.08;
    private const double MinTermOverlap = 0.6;
    private const int MaxItems = 500;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _lock = new();
    private List<CachedAnswer>? _items;

    public bool Enabled => options.Value.AnswerCache;

    private string FilePath
    {
        get
        {
            var f = options.Value.CacheFile;
            return Path.IsPathRooted(f) ? f : Path.Combine(env.ContentRootPath, f);
        }
    }

    public CachedAnswer? Find(string question, string? stage, ReadOnlyMemory<float> vector)
    {
        if (!Enabled) return null;
        var key = Key(question);
        var terms = Terms(question);
        if (terms.Count == 0) return null;

        lock (_lock)
        {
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
    }

    public bool Contains(string question, string? stage)
    {
        if (!Enabled) return false;
        var key = Key(question);
        lock (_lock) return Items().Any(i => SameStage(i.Stage, stage) && Key(i.Question) == key);
    }

    public void Store(string question, string? stage, ReadOnlyMemory<float> vector, string answer, IEnumerable<AssistantSource> sources)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(answer)) return;
        var key = Key(question);
        lock (_lock)
        {
            var items = Items();
            items.RemoveAll(i => SameStage(i.Stage, stage) && Key(i.Question) == key);
            items.Add(new CachedAnswer(question, stage, vector.ToArray(), answer, sources.ToList(), DateTime.Now));
            if (items.Count > MaxItems) items.RemoveRange(0, items.Count - MaxItems); // sai a mais antiga
            Save(items);
        }
    }

    /// <summary>Esquece a pergunta (em qualquer etapa). Usado quando alguém dá 👎 na resposta.</summary>
    public void Forget(string question)
    {
        var key = Key(question);
        lock (_lock)
        {
            var items = Items();
            if (items.RemoveAll(i => Key(i.Question) == key) > 0) Save(items);
        }
    }

    /// <summary>Esvazia tudo (os documentos mudaram: as respostas podem ter mudado).</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _items = [];
            Save(_items);
        }
    }

    public int Count
    {
        get { lock (_lock) return Items().Count; }
    }

    private List<CachedAnswer> Items()
    {
        if (_items is null)
        {
            _items = [];
            try
            {
                if (File.Exists(FilePath))
                    _items = JsonSerializer.Deserialize<List<CachedAnswer>>(File.ReadAllText(FilePath), Json) ?? [];
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Assistente IA: cache de respostas ilegível; começando vazio.");
            }
        }
        var limit = DateTime.Now.AddDays(-Math.Max(1, options.Value.CacheDays));
        _items.RemoveAll(i => i.Created < limit);
        return _items;
    }

    private void Save(List<CachedAnswer> items)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(items, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Assistente IA: não foi possível gravar o cache de respostas.");
        }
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
