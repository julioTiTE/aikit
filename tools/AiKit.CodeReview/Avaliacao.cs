using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AiKit.CodeReview;

public sealed class ConjuntoCodigo
{
    public string Nome { get; set; } = "Revisor de código";
    public List<CasoCodigo> Casos { get; set; } = [];
}

public sealed class CasoCodigo
{
    public string Id { get; set; } = "";
    public string Arquivo { get; set; } = "";
    /// <summary>Linhas como no diff: "+nova", "-removida", " contexto".</summary>
    public List<string> Linhas { get; set; } = [];
    /// <summary>Vazio = código correto: qualquer apontamento é alarme falso.</summary>
    public List<Defeito> Defeitos { get; set; } = [];
    public string? Nota { get; set; }

    public Hunk ToHunk()
    {
        var n = 1;
        return new Hunk(Arquivo, Linhas.Select(l => new DiffLine(l[0], l[0] == '-' ? 0 : n++, l[1..])).ToList());
    }
}

public sealed class Defeito
{
    /// <summary>Tipos aceitos para este defeito (alguns cabem em dois).</summary>
    public List<string> Tipos { get; set; } = [];
    /// <summary>Um pedaço da linha onde o comentário deve cair.</summary>
    public string Linha { get; set; } = "";
}

/// <summary>
/// Eval do revisor de código. Dois números: quantos defeitos conhecidos ele acha (cobertura) e quantos dos comentários
/// valem a leitura (precisão). Revisor que grita à toa é ignorado, então a precisão pesa mais.
/// </summary>
public static class Avaliacao
{
    public static async Task<int> RodarAsync(string arquivo, Revisor revisor, string? saida, string? modelo, double? minPrecisao, double? minCobertura, string? so = null)
    {
        var conjunto = JsonSerializer.Deserialize<ConjuntoCodigo>(await File.ReadAllTextAsync(arquivo),
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!;
        int defeitos = 0, achados = 0, comentarios = 0, certos = 0;
        var sb = new StringBuilder($"# Eval do revisor de código\n\nModelo {modelo}\n\n| Caso | Resultado | Comentários |\n|---|---|---|\n");
        foreach (var caso in conjunto.Casos.Where(c => so is null || so.Split(',').Any(p => c.Id.StartsWith(p, StringComparison.Ordinal))))
        {
            var sw = Stopwatch.StartNew();
            var r = await revisor.ReviewAsync([caso.ToHunk()]);
            bool Casa(Finding f, Defeito d) => d.Tipos.Contains(f.Kind) && f.Code.Contains(d.Linha, StringComparison.Ordinal);
            var bons = r.Findings.Count(f => caso.Defeitos.Any(d => Casa(f, d)));
            var pegos = caso.Defeitos.Count(d => r.Findings.Any(f => Casa(f, d)));
            defeitos += caso.Defeitos.Count; achados += pegos; comentarios += r.Findings.Count; certos += bons;
            var ok = r.Failed == 0 && pegos == caso.Defeitos.Count && bons == r.Findings.Count;
            var texto = $"achou {pegos}/{caso.Defeitos.Count}, falsos {r.Findings.Count - bons}{(r.Failed > 0 ? ", FALHOU" : "")}";
            var lista = string.Join("; ", r.Findings.Select(f => $"linha {f.Line} {f.Kind}").Concat(r.Discarded.Select(d => $"({d})")));
            Console.WriteLine($"  {(ok ? "✓" : "✗")} {caso.Id,-22} {sw.Elapsed.TotalSeconds,5:0.0}s  {texto}  {lista}");
            sb.AppendLine($"| {caso.Id} | {(ok ? "✓" : "✗")} {texto} | {lista} |");
        }
        var precisao = comentarios == 0 ? 100 : 100.0 * certos / comentarios;
        var cobertura = defeitos == 0 ? 100 : 100.0 * achados / defeitos;
        var resumo = $"precisão {precisao:0}% ({certos}/{comentarios} comentários certos) · cobertura {cobertura:0}% ({achados}/{defeitos} defeitos)";
        Console.WriteLine($"\n  {resumo}");
        sb.Append('\n').AppendLine(resumo);
        if (saida is not null)
        {
            Directory.CreateDirectory(saida);
            await File.WriteAllTextAsync(Path.Combine(saida, "codigo.md"), sb.ToString());
        }
        if (precisao < (minPrecisao ?? 0) || cobertura < (minCobertura ?? 0)) { Console.WriteLine("  ABAIXO DO MÍNIMO"); return 1; }
        return 0;
    }
}
