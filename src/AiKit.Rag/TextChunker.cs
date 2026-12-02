using System.Text;
using System.Text.RegularExpressions;

namespace AiKit.Rag;

/// <summary>
/// Divide documentos em trechos para o RAG.
/// - Markdown: um trecho por seção, com o caminho dos títulos no topo ("Seção: Etapa 2: Paciente > Documento").
///   Cada trecho fica autoexplicativo, o que ajuda muito modelos pequenos.
/// - Texto comum (ex.: páginas de PDF): por parágrafos.
/// Os cortes nunca caem no meio de uma palavra: preferem quebra de linha, fim de frase e, por último, espaço.
/// </summary>
public static partial class TextChunker
{
    /// <summary>Escolhe a estratégia: Markdown se o texto tiver títulos (#), senão parágrafos.</summary>
    public static IReadOnlyList<string> ChunkAuto(string text, int maxChars = 1200, int overlap = 200) =>
        LooksLikeMarkdown(text) ? ChunkMarkdown(text, maxChars, overlap) : Chunk(text, maxChars, overlap);

    public static bool LooksLikeMarkdown(string text) => !string.IsNullOrEmpty(text) && Heading().IsMatch(text);

    /// <summary>Um trecho por seção (ou mais, se a seção for longa), prefixado pelo caminho dos títulos.</summary>
    public static IReadOnlyList<string> ChunkMarkdown(string text, int maxChars = 1200, int overlap = 150)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        var path = new string?[7];
        var sections = new List<(string Path, string Body)>();
        var body = new StringBuilder();

        string CurrentPath() => string.Join(" > ", path.Skip(1).Where(p => p is not null));
        void Flush()
        {
            var b = body.ToString().Trim();
            if (b.Length > 0) sections.Add((CurrentPath(), b));
            body.Clear();
        }

        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var m = Heading().Match(line);
            if (m.Success)
            {
                Flush();
                var level = m.Groups[1].Length;
                path[level] = m.Groups[2].Value.Trim();
                for (var i = level + 1; i < path.Length; i++) path[i] = null;
            }
            else
            {
                body.Append(line).Append('\n');
            }
        }
        Flush();

        var chunks = new List<string>();
        foreach (var (p, b) in sections)
        {
            var header = p.Length > 0 ? $"Seção: {p}\n\n" : "";
            var budget = Math.Max(200, maxChars - header.Length);
            foreach (var part in Chunk(b, budget, Math.Min(overlap, budget / 4)))
                chunks.Add(header + part);
        }
        return chunks;
    }

    /// <summary>Trechos por parágrafos, com sobreposição começando sempre numa palavra inteira.</summary>
    public static IReadOnlyList<string> Chunk(string text, int maxChars = 1200, int overlap = 200)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        if (overlap >= maxChars) overlap = maxChars / 4;

        var paragraphs = text.Replace("\r\n", "\n")
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var chunks = new List<string>();
        var current = new StringBuilder();

        foreach (var p in paragraphs.SelectMany(p => SplitLong(p, maxChars)))
        {
            if (current.Length > 0 && current.Length + p.Length + 2 > maxChars)
            {
                var done = current.ToString().Trim();
                chunks.Add(done);
                current.Clear();
                var tail = Tail(done, overlap);
                if (tail.Length > 0) current.Append(tail).Append("\n\n");
            }
            current.Append(p).Append("\n\n");
        }

        if (current.Length > 0) chunks.Add(current.ToString().Trim());
        return chunks;
    }

    private static IEnumerable<string> SplitLong(string paragraph, int maxChars)
    {
        var rest = paragraph;
        while (rest.Length > maxChars)
        {
            var cut = BestCut(rest, maxChars);
            yield return rest[..cut].Trim();
            rest = rest[cut..].TrimStart();
        }
        if (rest.Length > 0) yield return rest;
    }

    /// <summary>Melhor ponto de corte até maxChars: quebra de linha &gt; fim de frase &gt; espaço.</summary>
    private static int BestCut(string s, int max)
    {
        var window = s[..max];

        var nl = window.LastIndexOf('\n');
        if (nl > max / 2) return nl + 1;

        for (var k = window.Length - 2; k > max / 2; k--)
            if (window[k] is '.' or '!' or '?' or ';' or ':' && char.IsWhiteSpace(window[k + 1]))
                return k + 1;

        var sp = window.LastIndexOf(' ');
        return sp > max / 3 ? sp + 1 : max;
    }

    /// <summary>Final do texto com até `overlap` caracteres, começando numa palavra inteira.</summary>
    private static string Tail(string text, int overlap)
    {
        if (overlap <= 0) return "";
        if (text.Length <= overlap) return text;
        var start = text.IndexOf(' ', text.Length - overlap);
        return start < 0 ? "" : text[(start + 1)..];
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.+?)\s*#*\s*$", RegexOptions.Multiline)]
    private static partial Regex Heading();
}
