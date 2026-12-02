using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AiKit.Eval;

/// <summary>Gera o relatório (.md legível + .json para comparar rodadas).</summary>
public static class Relatorio
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");

    public static string Pct(double x) => (x * 100).ToString("0", Br) + "%";

    public static double Percentil(IEnumerable<double> valores, double p)
    {
        var ord = valores.OrderBy(x => x).ToArray();
        if (ord.Length == 0) return 0;
        var i = (int)Math.Ceiling(p * ord.Length) - 1;
        return ord[Math.Clamp(i, 0, ord.Length - 1)];
    }

    /// <summary>Casos que mudaram de resultado entre duas rodadas (comparados pelo Id).</summary>
    public static (List<string> Melhoraram, List<string> Pioraram) Diferencas(Rodada atual, Rodada anterior)
    {
        var antes = anterior.Resultados.ToDictionary(r => r.Id, r => r.Passou);
        var melhoraram = atual.Resultados.Where(r => r.Passou && antes.TryGetValue(r.Id, out var p) && !p).Select(r => r.Id).ToList();
        var pioraram = atual.Resultados.Where(r => !r.Passou && antes.TryGetValue(r.Id, out var p) && p).Select(r => r.Id).ToList();
        return (melhoraram, pioraram);
    }

    public static string Resumo(Rodada r)
    {
        var normais = r.Resultados.Where(x => x.Verificacoes.All(v => v.Nome != "recusou (fora do tema)")).ToList();
        var recusas = r.Resultados.Except(normais).ToList();
        var citou = normais.Count == 0 ? 0 : (double)normais.Count(x => x.Citadas.Count > 0) / normais.Count;
        var lat = r.Resultados.Select(x => x.LatenciaMs).ToList();
        var notas = r.Resultados.Where(x => x.NotaJuiz is not null).Select(x => x.NotaJuiz!.Value).ToList();
        var busca = r.Resultados.SelectMany(x => x.Verificacoes).Where(v => v.Nome.StartsWith("buscou o trecho")).ToList();

        var sb = new StringBuilder();
        sb.Append($"Acertos: {r.Acertos}/{r.Total} ({Pct(r.Taxa)})");
        if (busca.Count > 0) sb.Append($" · busca certa: {busca.Count(v => v.Passou)}/{busca.Count}");
        sb.Append($" · citou fonte: {Pct(citou)}");
        if (recusas.Count > 0) sb.Append($" · recusas corretas: {recusas.Count(x => x.Passou)}/{recusas.Count}");
        if (lat.Count > 0) sb.Append($" · latência média {lat.Average() / 1000:0.0}s (p95 {Percentil(lat, 0.95) / 1000:0.0}s)");
        if (notas.Count > 0) sb.Append($" · juiz: média {notas.Average():0.00}/2");
        return sb.ToString();
    }

    public static string Markdown(Rodada r, Rodada? anterior)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Avaliação · {r.Conjunto}");
        sb.AppendLine();
        sb.AppendLine($"- **Data:** {r.Data.ToLocalTime():dd/MM/yyyy HH:mm}");
        if (!string.IsNullOrEmpty(r.Embeddings))
            sb.AppendLine($"- **Embeddings:** `{r.Embeddings}`{(string.IsNullOrEmpty(r.Busca) ? "" : $" · busca `{r.Busca}`")}");
        sb.AppendLine($"- **Modelo:** `{r.Modelo}` · temperatura `{(r.Temperatura?.ToString(Br) ?? "padrão")}` · TopK `{r.TopK}` · distância máx. `{r.MaxDistance.ToString(Br)}`");
        sb.AppendLine($"- **Prompt:** {r.Prompt}");
        sb.AppendLine();
        sb.AppendLine($"**{Resumo(r)}**");
        sb.AppendLine();

        if (anterior is not null)
        {
            var (melhor, pior) = Diferencas(r, anterior);
            var delta = (r.Taxa - anterior.Taxa) * 100;
            sb.AppendLine($"## Comparação com {anterior.Data.ToLocalTime():dd/MM HH:mm} (`{anterior.Modelo}`, temp. `{anterior.Temperatura?.ToString(Br) ?? "padrão"}`)");
            sb.AppendLine();
            sb.AppendLine($"- Taxa: {Pct(anterior.Taxa)} → {Pct(r.Taxa)} ({(delta >= 0 ? "+" : "")}{delta.ToString("0", Br)} p.p.)");
            sb.AppendLine($"- Melhoraram: {(melhor.Count == 0 ? "nenhum" : string.Join(", ", melhor))}");
            sb.AppendLine($"- Pioraram: {(pior.Count == 0 ? "nenhum" : string.Join(", ", pior))}");
            sb.AppendLine();
        }

        sb.AppendLine("## Resultado por pergunta");
        sb.AppendLine();
        sb.AppendLine("| Caso | Resultado | O que falhou | Tempo |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var c in r.Resultados)
        {
            var falhas = c.Verificacoes.Where(v => !v.Passou).Select(v => v.Nome).ToList();
            sb.AppendLine($"| `{c.Id}` | {(c.Passou ? "✅" : "❌")} | {(falhas.Count == 0 ? "" : Esc(string.Join("; ", falhas)))} | {c.LatenciaMs / 1000:0.0}s |");
        }
        sb.AppendLine();

        sb.AppendLine("## Detalhes");
        foreach (var c in r.Resultados)
        {
            sb.AppendLine();
            sb.AppendLine($"### {(c.Passou ? "✅" : "❌")} `{c.Id}`: {c.Pergunta}");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(c.Esperado)) sb.AppendLine($"**Esperado:** {c.Esperado}").AppendLine();
            sb.AppendLine("**Resposta:**").AppendLine();
            foreach (var linha in c.Resposta.Split('\n')) sb.AppendLine("> " + linha);
            sb.AppendLine();
            if (c.Fontes.Count > 0)
            {
                sb.AppendLine("**Trechos recebidos:**").AppendLine();
                foreach (var f in c.Fontes)
                    sb.AppendLine($"- [{f.Numero}] {f.Documento} ({f.Distancia.ToString("0.00", Br)}{(string.IsNullOrEmpty(f.Via) ? "" : $" · {f.Via}")}){(c.Citadas.Contains(f.Numero) ? " ✓citado" : "")}" +
                                  (string.IsNullOrWhiteSpace(f.Resumo) ? "" : $" · _{f.Resumo}_"));
                sb.AppendLine();
            }
            foreach (var v in c.Verificacoes)
                sb.AppendLine($"- {(v.Passou ? "✅" : "❌")} {v.Nome}{(v.Detalhe is null ? "" : $" ({v.Detalhe})")}");
            if (c.NotaJuiz is not null || c.MotivoJuiz is not null)
                sb.AppendLine($"- Juiz: **{c.NotaJuiz?.ToString() ?? "?"}/2** · {c.MotivoJuiz}");
        }
        return sb.ToString();
    }

    private static string Esc(string s) => s.Replace("|", "\\|");
}
