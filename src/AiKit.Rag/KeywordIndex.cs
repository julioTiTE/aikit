using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AiKit.Rag;

/// <summary>
/// Termos para a busca por palavra-chave em português: minúsculas, sem acento, sem palavras vazias
/// ("de", "o", "qual"…) e com um radical simples (plural e gênero), para que "obrigatórios",
/// "obrigatória" e "obrigatório" virem o mesmo termo. O mesmo tratamento vale para o documento e a pergunta.
/// </summary>
public static partial class TextTerms
{
    private static readonly HashSet<string> Stopwords =
    [
        "a", "o", "as", "os", "um", "uma", "uns", "umas", "ao", "aos",
        "de", "do", "da", "dos", "das", "em", "no", "na", "nos", "nas", "num", "numa",
        "por", "pelo", "pela", "pelos", "pelas", "para", "pra", "com", "sem", "sob", "sobre", "entre", "ate", "apos",
        "e", "ou", "mas", "nem", "que", "se", "nao", "sim", "ja", "mais", "muito", "tambem", "so", "entao", "agora",
        "eu", "me", "meu", "minha", "meus", "minhas", "voce", "voces", "ele", "ela", "eles", "elas", "seu", "sua", "seus", "suas",
        "este", "esta", "estes", "estas", "esse", "essa", "esses", "essas", "isso", "isto", "aquele", "aquela", "aquilo",
        "qual", "quais", "quando", "como", "onde", "quem", "quanto", "quantos", "quanta", "quantas", "porque", "porq",
        "ser", "sao", "foi", "era", "sera", "estar", "estou", "estao", "ter", "tem", "tenho", "tinha", "ha", "havia",
        "fazer", "faco", "faz", "posso", "pode", "podem", "devo", "deve", "devem", "preciso", "precisa", "precisam",
        "cada", "todo", "toda", "todos", "todas", "algum", "alguma", "alguns", "algumas", "lhe", "la", "lo",
    ];

    /// <summary>Termos (já normalizados e reduzidos) de um texto, na ordem em que aparecem.</summary>
    public static List<string> Tokenize(string? text)
    {
        var terms = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return terms;

        foreach (Match m in Word().Matches(Fold(text)))
        {
            var w = m.Value;
            if (char.IsDigit(w[0])) { terms.Add(w); continue; } // números contam: "15 dígitos", "8 dígitos"
            if (w.Length < 2 || Stopwords.Contains(w)) continue;
            terms.Add(Stem(w));
        }
        return terms;
    }

    /// <summary>"Não É" → "nao e".</summary>
    public static string Fold(string text)
    {
        var d = text.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        return sb.ToString();
    }

    /// <summary>Radical leve: tira plural e a vogal final (gênero). Não precisa ser perfeito, só consistente.</summary>
    public static string Stem(string w)
    {
        if (w.Length <= 3) return w;

        if (w.EndsWith("oes") || w.EndsWith("aes")) w = w[..^3] + "ao";      // informações → informacao
        else if (w.EndsWith("ais")) w = w[..^3] + "al";                       // adicionais → adicional
        else if (w.EndsWith("eis") && w.Length > 5) w = w[..^3] + "el";       // possíveis → possivel
        else if (w.EndsWith("ns")) w = w[..^2] + "m";                         // ordens → ordem
        else if (w.EndsWith("res") || w.EndsWith("zes")) w = w[..^2];         // mulheres → mulher
        else if (w.EndsWith('s')) w = w[..^1];                                // campos → campo

        if (w.Length > 4 && w[^1] is 'a' or 'o' or 'e') w = w[..^1];          // obrigatória/obrigatório → obrigatori
        return w;
    }

    [GeneratedRegex(@"[a-z0-9]+")]
    private static partial Regex Word();
}

/// <summary>
/// Índice BM25 em memória (o mesmo algoritmo de busca do Elasticsearch/Lucene), para bases pequenas.
/// Acha termos exatos que a busca por vetor costuma perder: "Acidente de trabalho", "B.E.", "CNS", códigos.
/// </summary>
public sealed class Bm25Index
{
    private const double K1 = 1.2;
    private const double B = 0.75;

    private readonly List<Dictionary<string, int>> _tf = [];
    private readonly List<int> _length = [];
    private readonly Dictionary<string, int> _df = new();
    private readonly double _avgLength;

    public Bm25Index(IReadOnlyList<string> documents)
    {
        foreach (var doc in documents)
        {
            var tf = new Dictionary<string, int>();
            var terms = TextTerms.Tokenize(doc);
            foreach (var t in terms) tf[t] = tf.GetValueOrDefault(t) + 1;
            foreach (var t in tf.Keys) _df[t] = _df.GetValueOrDefault(t) + 1;
            _tf.Add(tf);
            _length.Add(terms.Count);
        }
        _avgLength = _length.Count == 0 ? 0 : Math.Max(1, _length.Average());
    }

    public int Count => _tf.Count;

    /// <summary>Índices dos documentos com pontuação &gt; 0, do mais relevante para o menos.</summary>
    public IReadOnlyList<(int Index, double Score)> Search(string query, int topK)
    {
        var terms = TextTerms.Tokenize(query).Distinct().Where(_df.ContainsKey).ToList();
        if (terms.Count == 0 || _tf.Count == 0) return [];

        var n = _tf.Count;
        var idf = terms.ToDictionary(t => t, t => Math.Log(1 + (n - _df[t] + 0.5) / (_df[t] + 0.5)));

        var scores = new List<(int, double)>();
        for (var i = 0; i < n; i++)
        {
            double s = 0;
            foreach (var t in terms)
            {
                if (!_tf[i].TryGetValue(t, out var f)) continue;
                s += idf[t] * f * (K1 + 1) / (f + K1 * (1 - B + B * _length[i] / _avgLength));
            }
            if (s > 0) scores.Add((i, s));
        }
        return scores.OrderByDescending(x => x.Item2).Take(topK).ToList();
    }
}
