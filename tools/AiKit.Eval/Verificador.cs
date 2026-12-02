using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AiKit.Eval;

/// <summary>
/// Verificações determinísticas (sem IA): rápidas, repetíveis e explicáveis.
/// Uma resposta só "passa" se TODAS as verificações aplicáveis passarem.
/// </summary>
public static partial class Verificador
{
    private static readonly string[] FrasesDeRecusa =
    [
        "nao encontrei", "nao encontrou", "nao ha informacao", "nao ha essa informacao", "nao consta",
        "nao esta nos trechos", "nao possuo informacao", "nao tenho informacao", "fora do escopo",
    ];

    /// <summary>Minúsculas, sem acentos e com espaços normalizados: "Não É" → "nao e".</summary>
    public static string Normalizar(string? texto)
    {
        if (string.IsNullOrEmpty(texto)) return "";
        var decomposto = texto.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposto.Length);
        foreach (var c in decomposto)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        return Espacos().Replace(sb.ToString().Normalize(NormalizationForm.FormC), " ").Trim();
    }

    /// <summary>Números citados no formato [n], sem repetição, na ordem em que aparecem.</summary>
    public static IReadOnlyList<int> Citacoes(string resposta) =>
        Citacao().Matches(resposta).Select(m => int.Parse(m.Groups[1].Value)).Distinct().ToList();

    public static bool Recusou(string resposta)
    {
        var r = Normalizar(resposta);
        return FrasesDeRecusa.Any(r.Contains);
    }

    /// <summary>"a|b" passa se a resposta contém "a" OU "b" (normalizados).</summary>
    public static bool ContemGrupo(string resposta, string grupo)
    {
        var r = Normalizar(resposta);
        return grupo.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(alt => r.Contains(Normalizar(alt)));
    }

    /// <param name="exigirCitacao">
    /// false = não cobra "[n]" no texto (útil para modelos pequenos, quando a tela já mostra as fontes).
    /// Citação inexistente ([7] com 5 trechos) continua reprovando.
    /// </param>
    public static List<Verificacao> Verificar(CasoAvaliacao caso, string resposta, IReadOnlyList<FonteUsada> fontes, bool exigirCitacao = true)
    {
        var v = new List<Verificacao>();
        var citadas = Citacoes(resposta);

        // Primeiro a busca: sem o trecho certo, nem o melhor modelo acerta
        if (!caso.DeveRecusar && !string.IsNullOrWhiteSpace(caso.TrechoEsperado))
            v.Add(new($"buscou o trecho \"{caso.TrechoEsperado}\"",
                fontes.Any(f => ContemGrupo(f.Conteudo, caso.TrechoEsperado)),
                "a busca não trouxe o trecho com a resposta: problema de BUSCA, não do modelo"));

        if (caso.DeveRecusar)
        {
            v.Add(new("recusou (fora do tema)", Recusou(resposta)));
        }
        else
        {
            v.Add(new("respondeu (não recusou)", !Recusou(resposta)));

            foreach (var grupo in caso.DeveConter)
                v.Add(new($"contém \"{grupo}\"", ContemGrupo(resposta, grupo)));

            if (exigirCitacao)
                v.Add(new("citou fonte [n]", citadas.Count > 0));

            var invalidas = citadas.Where(n => n < 1 || n > fontes.Count).ToList();
            v.Add(new("citações existem", invalidas.Count == 0,
                invalidas.Count == 0 ? null : $"citou [{string.Join("], [", invalidas)}] mas só havia {fontes.Count} trecho(s)"));

            if (!string.IsNullOrWhiteSpace(caso.FonteEsperada))
            {
                var alvo = Normalizar(caso.FonteEsperada);
                v.Add(new($"buscou \"{caso.FonteEsperada}\"", fontes.Any(f => Normalizar(f.Documento).Contains(alvo)),
                    "a busca não trouxe nenhum trecho desse documento"));
                if (exigirCitacao)
                    v.Add(new($"citou \"{caso.FonteEsperada}\"",
                        fontes.Where(f => citadas.Contains(f.Numero)).Any(f => Normalizar(f.Documento).Contains(alvo))));
            }
        }

        foreach (var proibido in caso.NaoDeveConter)
            v.Add(new($"não contém \"{proibido}\"", !ContemGrupo(resposta, proibido)));

        // Detalhe só faz sentido quando falha
        return v.Select(x => x.Passou ? x with { Detalhe = null } : x).ToList();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Espacos();

    [GeneratedRegex(@"\[(\d{1,3})\]")]
    private static partial Regex Citacao();
}
