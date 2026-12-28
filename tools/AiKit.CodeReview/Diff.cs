using System.Text.RegularExpressions;

namespace AiKit.CodeReview;

/// <param name="Kind">'+' nova, '-' removida, ' ' contexto.</param>
/// <param name="Number">Número no arquivo NOVO (0 nas removidas): é onde o GitHub aceita comentário.</param>
public sealed record DiffLine(char Kind, int Number, string Text);

/// <summary>Um trecho contínuo de um arquivo alterado.</summary>
public sealed record Hunk(string File, IReadOnlyList<DiffLine> Lines)
{
    public IEnumerable<DiffLine> Added => Lines.Where(l => l.Kind == '+');
}

/// <summary>Lê o diff unificado do Git ("gh pr diff").</summary>
public static partial class DiffParser
{
    /// <summary>Trecho maior que isto é dividido: modelo pequeno se perde em texto longo.</summary>
    public const int MaxLines = 80;

    public static List<Hunk> Parse(string diff)
    {
        var hunks = new List<Hunk>();
        string? file = null;
        List<DiffLine>? lines = null;
        int oldLeft = 0, newLeft = 0, number = 0;

        void Close()
        {
            if (file is not null && lines is { Count: > 0 })
                foreach (var part in lines.Chunk(MaxLines)) hunks.Add(new Hunk(file, part));
            lines = null;
        }

        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            // Dentro do trecho, quem manda é a contagem do cabeçalho: uma linha removida "-- x" aparece como "--- x"
            if (lines is not null && (oldLeft > 0 || newLeft > 0))
            {
                if (line.StartsWith('\\')) continue;   // "\ No newline at end of file"
                var kind = line.Length == 0 ? ' ' : line[0];
                var text = line.Length == 0 ? "" : line[1..];
                if (kind == '+') { lines.Add(new('+', number++, text)); newLeft--; }
                else if (kind == '-') { lines.Add(new('-', 0, text)); oldLeft--; }
                else { lines.Add(new(' ', number++, text)); oldLeft--; newLeft--; }
                continue;
            }
            Close();
            if (line.StartsWith("diff --git ", StringComparison.Ordinal)) file = null;
            else if (line.StartsWith("+++ ", StringComparison.Ordinal)) file = PathOf(line[4..]);
            else if (file is not null && Header().Match(line) is { Success: true } h)
            {
                oldLeft = h.Groups[1].Success ? int.Parse(h.Groups[1].Value) : 1;
                number = int.Parse(h.Groups[2].Value);
                newLeft = h.Groups[3].Success ? int.Parse(h.Groups[3].Value) : 1;
                lines = [];
            }
        }
        Close();
        return hunks;
    }

    private static string? PathOf(string text)
    {
        text = text.Split('\t')[0].Trim('"');
        return text == "/dev/null" ? null : text.StartsWith("b/", StringComparison.Ordinal) ? text[2..] : text;
    }

    [GeneratedRegex(@"^@@ -\d+(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex Header();
}
