using System.Text;
using System.Text.RegularExpressions;

namespace AiKit.CodeReview;

/// <summary>
/// O indício mínimo de cada tipo: sem ele na linha, o apontamento da IA é descartado (ex.: "injeção de SQL" num comando
/// com parâmetro). Ter o indício não prova o defeito; isso quem julga é o modelo e, no fim, a pessoa.
/// </summary>
public static partial class Evidence
{
    /// <summary>O modelo costuma errar a linha por pouco (cita a assinatura do método): procura também nas vizinhas.</summary>
    private const int Reach = 4;

    public static DiffLine? Locate(string kind, int number, Hunk hunk) =>
        Enumerable.Range(0, hunk.Lines.Count)
            .Where(i => hunk.Lines[i] is { Kind: '+' } l && Math.Abs(l.Number - number) <= Reach && Revisor.IsCode(l.Text) && Has(kind, hunk, i))
            .OrderBy(i => Math.Abs(hunk.Lines[i].Number - number))
            .Select(i => hunk.Lines[i]).FirstOrDefault();

    private static bool Has(string kind, Hunk hunk, int index)
    {
        var text = hunk.Lines[index].Text;
        return kind switch
        {
            "injecao_sql" => Sql().IsMatch(text) && Dynamic().IsMatch(text),
            "segredo_no_codigo" => Literal().IsMatch(text),
            "dado_pessoal_em_log" => Log().IsMatch(text),
            "excecao_engolida" => EmptyCatch().IsMatch(From(hunk, index)),
            "recurso_nao_liberado" => Resource().IsMatch(text) && !Using().IsMatch(text),
            "referencia_nula" => Member().IsMatch(text),
            "async_bloqueante" => Blocking().IsMatch(text),
            "condicao_errada" => Comparison().IsMatch(text),
            "concorrencia" => Mutation().IsMatch(text),
            _ => false,
        };
    }

    /// <summary>O código a partir desta linha como fica depois da mudança (o bloco do catch pode ocupar várias).</summary>
    private static string From(Hunk hunk, int index)
    {
        var sb = new StringBuilder();
        foreach (var l in hunk.Lines.Skip(index).Where(l => l.Kind != '-').Take(6)) sb.AppendLine(l.Text);
        return sb.ToString();
    }

    [GeneratedRegex(@"\b(select|insert\s+into|update|delete\s+from|from|where|exec)\b", RegexOptions.IgnoreCase)] private static partial Regex Sql();
    // "texto" + variável, $"...{x}", `...${x}`, string.Format, f"...{x}"
    [GeneratedRegex("[\"']\\s*\\+|\\+\\s*[\"']|\\$@?\"[^\"]*\\{|\\$\\{|\\bFormat\\(|\\bf[\"'][^\"']*\\{")] private static partial Regex Dynamic();
    [GeneratedRegex("[\"'][^\"'\\s]{8,}[\"']|(password|senha|pwd)\\s*=\\s*[^\\s;\"'{]{4,}", RegexOptions.IgnoreCase)] private static partial Regex Literal();
    [GeneratedRegex(@"\b\w*log\w*\b|\bconsole\.|\bWrite(Line|-Host|-Output)\b|\bprint\(", RegexOptions.IgnoreCase)] private static partial Regex Log();
    // Começa no próprio catch: corpo vazio ou só com comentário; em Python, "except ...: pass"
    [GeneratedRegex(@"\A\s*(?:\}\s*)?(?:try\b.*)?catch\b[^{]*\{\s*(?:(?://[^\n]*|/\*.*?\*/)\s*)*\}|\A\s*except\b[^:]*:\s*pass\b", RegexOptions.Singleline)] private static partial Regex EmptyCatch();
    [GeneratedRegex(@"\bnew\s+\w*(Stream|Reader|Writer|Connection|Command|Archive|Document)\s*\(|\bFile\.(Open|Create)\w*\(")] private static partial Regex Resource();
    [GeneratedRegex(@"\busing\b")] private static partial Regex Using();
    [GeneratedRegex(@"[\w\)\]]\s*\.\s*\w|\w\[")] private static partial Regex Member();
    [GeneratedRegex(@"\.Result\b|\.Wait\(|\.GetResult\(")] private static partial Regex Blocking();
    [GeneratedRegex(@"[<>]=?|[!=]=|&&|\|\||\bis\b|\bif\b|\bwhile\b")] private static partial Regex Comparison();
    [GeneratedRegex(@"\+\+|--|[+\-*/]=|\.(Add|Remove|Enqueue|Push)\(|\]\s*=[^=]")] private static partial Regex Mutation();
}
