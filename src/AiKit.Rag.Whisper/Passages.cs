using System.Text.RegularExpressions;
using AiKit.Core.Pii;

namespace AiKit.Rag.Whisper;

/// <summary>Um trecho da transcrição, já mascarado, com o segundo em que começa.</summary>
internal sealed record Passage(int StartSeconds, string Text);

/// <summary>Junta as falas em trechos de tamanho útil para a busca, tira o que o Whisper inventa e mascara dados pessoais.</summary>
internal static partial class Passages
{
    public static IReadOnlyList<Passage> Build(IEnumerable<SpeechSegment> segments, int maxSeconds, IPiiRedactor redactor)
    {
        var max = TimeSpan.FromSeconds(Math.Clamp(maxSeconds, 10, 600));
        var result = new List<Passage>();
        var current = new List<SpeechSegment>();

        void Flush()
        {
            var text = Mask(string.Join(' ', current.Select(s => s.Text)), redactor);
            var start = (int)current[0].Start.TotalSeconds;
            // Mesmo segundo do anterior: a fonte teria o mesmo nome e uma apagaria a outra
            if (result.Count > 0 && result[^1].StartSeconds >= start)
                result[^1] = result[^1] with { Text = result[^1].Text + " " + text };
            else
                result.Add(new Passage(start, text));
        }

        foreach (var s in Clean(segments))
        {
            if (current.Count > 0 && !SameNumber(current[^1], s))
            {
                var start = current[0].Start;
                var sentenceEnded = current[^1].Text[^1] is '.' or '!' or '?';
                if (s.End - start > max || (sentenceEnded && current[^1].End - start > max * 0.7))
                {
                    Flush();
                    // Repete a última fala no trecho seguinte: a frase que continua não perde o começo
                    var last = current[^1];
                    var repeat = current.Count > 1 && last.End - last.Start < max * 0.3 && !SameNumber(current[^2], last);
                    current.Clear();
                    if (repeat) current.Add(last);
                }
            }
            current.Add(s);
        }
        if (current.Count > 0) Flush();
        return result;
    }

    /// <summary>
    /// Um número ditado pode vir em duas falas ("529.982" + "247-25"). Separado, o mascaramento não reconheceria o CPF:
    /// nesse ponto o trecho nunca é cortado.
    /// </summary>
    private static bool SameNumber(SpeechSegment a, SpeechSegment b) =>
        EndsInNumber().IsMatch(a.Text) && StartsWithNumber().IsMatch(b.Text);

    private static IEnumerable<SpeechSegment> Clean(IEnumerable<SpeechSegment> segments)
    {
        string? previous = null;
        foreach (var s in segments)
        {
            var text = Spaces().Replace(NoiseTag().Replace(s.Text, " "), " ").Trim();
            // No silêncio, o Whisper inventa créditos de legenda ou repete a última frase sem parar
            if (!text.Any(char.IsLetterOrDigit) || Credits().IsMatch(text) || text == previous) continue;
            previous = text;
            yield return s with { Text = text };
        }
    }

    /// <summary>
    /// Mascara antes de gravar qualquer coisa. Fica só o tipo ("[CPF]"), sem numeração: "[CPF_1]" se confundiria com o
    /// marcador da pergunta de quem usa o assistente. Fala não é digitação: "hífen" e "ponto" ditos no meio do número viram
    /// sinal antes das regras do kit, e o que sobrar com cara de documento (9 algarismos ou mais, em quaisquer grupos, ou 8
    /// ditos um a um) também sai, mesmo sem formar um documento válido, porque o Whisper pode ter errado um algarismo.
    /// </summary>
    internal static string Mask(string text, IPiiRedactor redactor)
    {
        text = SpokenDot().Replace(SpokenHyphen().Replace(text, "-"), ".");
        var masked = Numbering().Replace(redactor.CreateSession().Redact(text), "[$1]");
        masked = CnsShape().Replace(CpfShape().Replace(masked, "[CPF]"), "[CNS]");
        masked = LongNumber().Replace(masked, "[NUMERO]");
        return DigitByDigit().Replace(masked, "[NUMERO]");
    }

    /// <summary>"12:34" ou "1:02:03".</summary>
    public static string Time(int seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    [GeneratedRegex(@"\d[\s.,-]*$")] private static partial Regex EndsInNumber();
    [GeneratedRegex(@"^[\s.,-]*\d")] private static partial Regex StartsWithNumber();
    [GeneratedRegex(@"\[([A-Z]+)_\d+\]")] private static partial Regex Numbering();
    // O Whisper escreve "hífen" de ouvido: "ifem", "hifen", "ífen"
    [GeneratedRegex(@"(?<=\d)[ ,.-]*\b(?:h?[ií]fe[mn]|tra[çc]o)\b[ ,.-]*(?=\d)", RegexOptions.IgnoreCase)] private static partial Regex SpokenHyphen();
    [GeneratedRegex(@"(?<=\d)[ ,.-]*\bponto\b[ ,.-]*(?=\d)", RegexOptions.IgnoreCase)] private static partial Regex SpokenDot();
    // Ditado em grupos, o documento vem com vírgulas ("529, 982, 247-25"): aqui vale o desenho, sem conferir o dígito
    [GeneratedRegex(@"(?<!\d)\d{3}[ .,-]{1,2}\d{3}[ .,-]{1,2}\d{3}[ .,-]{1,2}\d{2}(?!\d)")] private static partial Regex CpfShape();
    [GeneratedRegex(@"(?<!\d)\d{3}[ .,-]{1,2}\d{4}[ .,-]{1,2}\d{4}[ .,-]{1,2}\d{4}(?!\d)")] private static partial Regex CnsShape();
    // Sem vírgula: "2024, 2025, 2026" é uma lista, não um documento
    [GeneratedRegex(@"(?<!\d)\d(?:[ .-]{0,2}\d){8,}(?!\d)")] private static partial Regex LongNumber();
    [GeneratedRegex(@"(?<!\d)\d(?:[ .,-]{1,2}\d(?!\d)){7,}")] private static partial Regex DigitByDigit();
    [GeneratedRegex(@"\[[^\]]{1,40}\]|\((?:música|musica|aplausos|risos|silêncio|music)\)|♪", RegexOptions.IgnoreCase)] private static partial Regex NoiseTag();
    [GeneratedRegex(@"amara\.org|legendas? (?:pela|por|de) |legendado por|^\W*(?:inscreva-se no canal|obrigad[oa] por assistir)\W*$", RegexOptions.IgnoreCase)] private static partial Regex Credits();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}
