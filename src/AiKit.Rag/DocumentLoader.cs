using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace AiKit.Rag;

/// <summary>Uma parte indexável de um arquivo: o arquivo inteiro (.md/.txt) ou uma página (.pdf).</summary>
public sealed record DocumentPart(string Source, string Text);

/// <summary>Resultado da indexação de um arquivo.</summary>
public sealed record IngestReport(string File, int Parts, int Indexed, int Skipped, int Empty)
{
    /// <summary>Todas as partes vazias: quase sempre PDF escaneado (imagem), que precisa de OCR.</summary>
    public bool LooksScanned => Parts > 0 && Empty == Parts;

    /// <summary>Por que o arquivo não foi lido (só na sincronização da pasta: um arquivo ruim não impede os outros).</summary>
    public string? Error { get; init; }
}

/// <summary>
/// Lê documentos para o RAG. PDFs são lidos página a página, então a fonte vira
/// "instrutivo.pdf · p. 12" e a citação aponta a página exata. Cabeçalho/rodapé repetidos em todas as
/// páginas (site, número da página) e linhas de preenchimento ("______") são removidos antes de indexar:
/// só ocupam espaço no trecho e confundem a busca.
/// </summary>
public static partial class DocumentLoader
{
    public static readonly string[] SupportedExtensions = [".pdf", ".md", ".txt"];

    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static IEnumerable<DocumentPart> Load(string path)
    {
        var name = Path.GetFileName(path);
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".md":
            case ".txt":
                yield return new DocumentPart(name, File.ReadAllText(path, Encoding.UTF8));
                break;

            case ".pdf":
                var pages = new List<string>();
                using (var pdf = PdfDocument.Open(path))
                {
                    foreach (var page in pdf.GetPages())
                    {
                        try { pages.Add(ContentOrderTextExtractor.GetText(page)); }
                        catch { pages.Add(page.Text); }
                    }
                }
                var clean = CleanPages(pages);
                for (var i = 0; i < clean.Count; i++)
                    yield return new DocumentPart($"{name} · p. {i + 1}", clean[i]);
                break;
        }
    }

    /// <summary>
    /// Limpa as páginas de um PDF: tira linhas de cabeçalho/rodapé (as 2 primeiras e as 2 últimas linhas
    /// de cada página que se repetem em pelo menos metade das páginas, ignorando números) e troca
    /// sequências de "___" por espaço. Linhas repetidas no MEIO da página (ex.: "Campo obrigatório.") ficam.
    /// </summary>
    public static IReadOnlyList<string> CleanPages(IReadOnlyList<string> pages)
    {
        var lines = pages.Select(p => (p ?? "").Replace("\r\n", "\n").Split('\n')).ToList();
        var repeated = new HashSet<string>();

        if (pages.Count >= 3)
        {
            var counts = new Dictionary<string, int>();
            foreach (var page in lines)
                foreach (var key in EdgeLines(page).Select(LineKey).Where(k => k.Length > 0).Distinct())
                    counts[key] = counts.GetValueOrDefault(key) + 1;

            var min = Math.Max(3, (pages.Count + 1) / 2);
            repeated = counts.Where(kv => kv.Value >= min).Select(kv => kv.Key).ToHashSet();
        }

        var result = new List<string>(pages.Count);
        foreach (var page in lines)
        {
            var nonEmpty = page.Select((l, i) => (l, i)).Where(x => x.l.Trim().Length > 0).Select(x => x.i).ToList();
            var edges = nonEmpty.Take(2).Concat(nonEmpty.TakeLast(2)).ToHashSet();

            var kept = page.Where((l, i) => !(edges.Contains(i) && repeated.Contains(LineKey(l))));
            var text = string.Join('\n', kept);
            text = Underscores().Replace(text, " ");
            text = SpaceRuns().Replace(text, " ");
            result.Add(text.Trim());
        }
        return result;
    }

    private static IEnumerable<string> EdgeLines(string[] page)
    {
        var nonEmpty = page.Where(l => l.Trim().Length > 0).ToList();
        return nonEmpty.Take(2).Concat(nonEmpty.TakeLast(2));
    }

    /// <summary>Linha comparável entre páginas: sem espaços extras e com números trocados por "#".</summary>
    private static string LineKey(string line) => Digits().Replace(SpaceRuns().Replace(line.Trim(), " "), "#");

    [GeneratedRegex(@"_{3,}")]
    private static partial Regex Underscores();

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex SpaceRuns();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();
}
