// Avaliação do REVISOR de formulário (FormReviewer): fichas fictícias com contradições conhecidas.
// Mede precisão (o que a IA apontou estava certo?), recall (pegou todas?), F1, falso alarme em
// fichas coerentes e tempo. Gera revisor-<data>.md/.json e compara com a rodada anterior.
//
//   dotnet run --project C:\IA\aikit\tools\AiKit.Eval -- `
//     --root C:\ProjetosSMS\SIVA-Novo\code\src\Siva.Web `
//     --revisor C:\ProjetosSMS\SIVA-Novo\code\avaliacao\siva-revisor.json

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AiKit.AspNetCore;
using AiKit.Extract;
using AiKit.Core.Pii;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.Eval;

public sealed class ConjuntoRevisor
{
    public string Nome { get; set; } = "Revisor";
    /// <summary>Arquivo com as instruções (relativo ao arquivo de casos). O MESMO que o sistema usa.</summary>
    public string? InstrucoesArquivo { get; set; }
    public string? Instrucoes { get; set; }
    /// <summary>Arquivo de fatos (relativo ao arquivo de casos). Se informado, avalia o modo "a IA extrai, o código decide".</summary>
    public string? FatosArquivo { get; set; }
    public string RotuloTexto { get; set; } = "Descrição do ocorrido";
    public List<CampoRevisor> Campos { get; set; } = [];
    /// <summary>Valores comuns a todos os casos (cada caso sobrescreve o que precisar).</summary>
    public Dictionary<string, string?> Padrao { get; set; } = [];
    public List<CasoRevisor> Casos { get; set; } = [];
}

public sealed class CampoRevisor
{
    public string Id { get; set; } = "";
    public string Rotulo { get; set; } = "";
}

public sealed class CasoRevisor
{
    public string Id { get; set; } = "";
    public string Texto { get; set; } = "";
    public Dictionary<string, string?> Valores { get; set; } = [];
    /// <summary>Ids dos campos que DEVEM ser apontados. Vazio = ficha coerente, nada a apontar.</summary>
    public List<string> Esperados { get; set; } = [];
    public string? Nota { get; set; }
}

public sealed record ResultadoRevisor(
    string Id, List<string> Esperados, List<string> Apontados, List<string> Acertos,
    List<string> Falsos, List<string> Esquecidos, List<string> Explicacoes, double Ms, string? Erro,
    List<string>? Descartados = null, string? Extraido = null);

public sealed record RodadaRevisor(
    DateTimeOffset Data, string Conjunto, string? Modelo, string Instrucoes,
    double Precisao, double Recall, double F1, double SemFalsoAlarme, double MediaMs, double P95Ms,
    List<ResultadoRevisor> Casos);

public static class AvaliacaoRevisor
{
    private static readonly JsonSerializerOptions Leitura = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions Escrita = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> RodarAsync(string arquivo, string saida, string? so, double? min, string? modelo, IServiceProvider sp)
    {
        ConjuntoRevisor conjunto;
        try
        {
            conjunto = JsonSerializer.Deserialize<ConjuntoRevisor>(await File.ReadAllTextAsync(arquivo), Leitura)
                       ?? throw new InvalidDataException("arquivo vazio");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Não consegui ler {arquivo}: {ex.Message}");
            return 2;
        }

        // Modo fatos: a IA extrai, o código compara (FactChecker)
        ExtractSchema? fatos = null;   // formato antigo ("facts") ou folha nova do AiKit.Extract ("fields"/"checks")
        var instrucoes = conjunto.Instrucoes ?? "";
        var origem = "do arquivo de casos";
        if (conjunto.FatosArquivo is not null)
        {
            var caminho = Path.GetFullPath(conjunto.FatosArquivo, Path.GetDirectoryName(arquivo)!);
            if (!File.Exists(caminho)) { Console.Error.WriteLine($"Arquivo de fatos não encontrado: {caminho}"); return 2; }
            fatos = ExtractSchema.Load(caminho);
            origem = Path.GetFileName(caminho) + " (a IA extrai, o código decide)";
        }
        else if (conjunto.InstrucoesArquivo is not null)
        {
            var caminho = Path.GetFullPath(conjunto.InstrucoesArquivo, Path.GetDirectoryName(arquivo)!);
            if (!File.Exists(caminho)) { Console.Error.WriteLine($"Instruções não encontradas: {caminho}"); return 2; }
            instrucoes = await File.ReadAllTextAsync(caminho);
            origem = Path.GetFileName(caminho);
        }
        if (fatos is null && string.IsNullOrWhiteSpace(instrucoes)) { Console.Error.WriteLine("Informe fatosArquivo, instrucoesArquivo ou instrucoes."); return 2; }

        var gate = new AssistantGate(Options.Create(new AssistantOptions { MaxConcurrent = 1, QueueTimeoutSeconds = 3600 }));
        var revisor = new FormReviewer(
            sp.GetRequiredService<IChatClient>(), sp.GetRequiredService<IPiiRedactor>(), gate,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<FormReviewer>());
        var checker = new FactChecker(
            sp.GetRequiredService<IChatClient>(), sp.GetRequiredService<IPiiRedactor>(), gate,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<FactChecker>());

        var casos = conjunto.Casos.Where(c => so is null || c.Id.StartsWith(so, StringComparison.OrdinalIgnoreCase)).ToList();
        Console.WriteLine();
        Console.WriteLine($"  {conjunto.Nome}: {casos.Count} ficha(s) · modelo {modelo} · instruções {origem}");
        Console.WriteLine();

        var resultados = new List<ResultadoRevisor>();
        foreach (var caso in casos)
        {
            var campos = conjunto.Campos.Select(c =>
            {
                caso.Valores.TryGetValue(c.Id, out var v);
                if (!caso.Valores.ContainsKey(c.Id)) conjunto.Padrao.TryGetValue(c.Id, out v);
                return new ReviewField(c.Id, c.Rotulo, v);
            }).ToList();

            var sw = Stopwatch.StartNew();
            IReadOnlyList<ReviewFinding> achados = [];
            IReadOnlyList<string> descartados = [];
            string? erro = null;
            string? extraido = null;
            try
            {
                if (fatos is not null)
                {
                    var saidaFatos = await checker.CheckAsync(fatos, campos, caso.Texto);
                    achados = saidaFatos.Findings;
                    descartados = saidaFatos.Discarded;
                    extraido = saidaFatos.Extracted.Count == 0
                        ? "(nada extraído)"
                        : string.Join("; ", saidaFatos.Extracted.Select(kv => $"{kv.Key}={kv.Value}"));
                }
                else
                {
                    var saidaRevisor = await revisor.ReviewDetailedAsync(
                        new ReviewRequest(instrucoes, campos, conjunto.RotuloTexto, caso.Texto, MaxFindings: 10));
                    achados = saidaRevisor.Findings;
                    descartados = saidaRevisor.Discarded;
                }
            }
            catch (Exception ex)
            {
                erro = $"{ex.GetType().Name}: {ex.Message}";
            }
            sw.Stop();

            var esperados = caso.Esperados.Distinct().ToList();
            var apontados = achados.Select(a => a.Campo).Distinct().ToList();
            var r = new ResultadoRevisor(
                caso.Id, esperados, apontados,
                apontados.Intersect(esperados).ToList(),
                apontados.Except(esperados).ToList(),
                esperados.Except(apontados).ToList(),
                achados.Select(a => $"{a.Campo}: {a.Problema}").ToList(),
                sw.Elapsed.TotalMilliseconds, erro, descartados.ToList(), extraido);
            resultados.Add(r);

            var ok = erro is null && r.Falsos.Count == 0 && r.Esquecidos.Count == 0;
            Console.ForegroundColor = ok ? ConsoleColor.Green : ConsoleColor.Red;
            Console.Write(ok ? "  ✓ " : "  ✗ ");
            Console.ResetColor();
            Console.Write($"{r.Id,-14} {r.Ms / 1000,5:0.0}s  acertou {r.Acertos.Count}/{esperados.Count}");
            if (r.Falsos.Count > 0) Console.Write($"  · falso alarme: {string.Join(", ", r.Falsos)}");
            if (r.Esquecidos.Count > 0) Console.Write($"  · esqueceu: {string.Join(", ", r.Esquecidos)}");
            if (descartados.Count > 0) Console.Write($"  · {descartados.Count} descartado(s) pelo filtro");
            if (erro is not null) Console.Write($"  · ERRO {erro}");
            Console.WriteLine();
        }

        var rodada = Calcular(conjunto.Nome, modelo, origem, resultados);

        Directory.CreateDirectory(saida);
        RodadaRevisor? anterior = null;
        var ultimo = Directory.EnumerateFiles(saida, "revisor-*.json").OrderBy(f => f).LastOrDefault();
        if (ultimo is not null)
        {
            try { anterior = JsonSerializer.Deserialize<RodadaRevisor>(await File.ReadAllTextAsync(ultimo), Escrita); }
            catch { /* formato diferente: ignora */ }
        }

        var nome = $"revisor-{rodada.Data:yyyyMMdd-HHmmss}";
        await File.WriteAllTextAsync(Path.Combine(saida, nome + ".json"), JsonSerializer.Serialize(rodada, Escrita));
        await File.WriteAllTextAsync(Path.Combine(saida, nome + ".md"), Markdown(rodada, anterior));

        Console.WriteLine();
        Console.WriteLine($"  precisão {P(rodada.Precisao)} · recall {P(rodada.Recall)} · F1 {P(rodada.F1)} · " +
                          $"fichas coerentes sem falso alarme {P(rodada.SemFalsoAlarme)} · " +
                          $"tempo médio {rodada.MediaMs / 1000:0.0}s (p95 {rodada.P95Ms / 1000:0.0}s)");
        if (anterior is not null)
            Console.WriteLine($"  vs. rodada anterior: F1 {Delta(rodada.F1, anterior.F1)} · precisão {Delta(rodada.Precisao, anterior.Precisao)} · " +
                              $"recall {Delta(rodada.Recall, anterior.Recall)} · tempo {(rodada.MediaMs - anterior.MediaMs) / 1000:+0.0;-0.0}s");
        Console.WriteLine($"  relatório: {Path.Combine(saida, nome + ".md")}");
        Console.WriteLine();

        return min is { } m && rodada.F1 * 100 < m ? 1 : 0;
    }

    /// <summary>Métricas da rodada (público para testar).</summary>
    public static RodadaRevisor Calcular(string conjunto, string? modelo, string instrucoes, List<ResultadoRevisor> casos)
    {
        double tp = casos.Sum(c => c.Acertos.Count), fp = casos.Sum(c => c.Falsos.Count), fn = casos.Sum(c => c.Esquecidos.Count);
        var precisao = tp + fp == 0 ? 1 : tp / (tp + fp);
        var recall = tp + fn == 0 ? 1 : tp / (tp + fn);
        var f1 = precisao + recall == 0 ? 0 : 2 * precisao * recall / (precisao + recall);
        var coerentes = casos.Where(c => c.Esperados.Count == 0).ToList();
        var semFalso = coerentes.Count == 0 ? 1 : coerentes.Count(c => c.Falsos.Count == 0) / (double)coerentes.Count;
        var tempos = casos.Select(c => c.Ms).OrderBy(x => x).ToList();
        var media = tempos.Count == 0 ? 0 : tempos.Average();
        var p95 = tempos.Count == 0 ? 0 : tempos[Math.Clamp((int)Math.Ceiling(tempos.Count * 0.95) - 1, 0, tempos.Count - 1)];
        return new RodadaRevisor(DateTimeOffset.Now, conjunto, modelo, instrucoes, precisao, recall, f1, semFalso, media, p95, casos);
    }

    private static string Markdown(RodadaRevisor r, RodadaRevisor? a)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Revisor · {r.Conjunto} · {r.Data:dd/MM/yyyy HH:mm}");
        sb.AppendLine();
        sb.AppendLine($"Modelo `{r.Modelo}` · instruções `{r.Instrucoes}` · {r.Casos.Count} ficha(s)");
        sb.AppendLine();
        sb.AppendLine("| Métrica | Agora | Anterior | O que mede |");
        sb.AppendLine("|---|---|---|---|");
        sb.AppendLine($"| **F1** | **{P(r.F1)}** | {(a is null ? "–" : P(a.F1))} | equilíbrio entre precisão e recall |");
        sb.AppendLine($"| Precisão | {P(r.Precisao)} | {(a is null ? "–" : P(a.Precisao))} | do que a IA apontou, quanto estava certo |");
        sb.AppendLine($"| Recall | {P(r.Recall)} | {(a is null ? "–" : P(a.Recall))} | das contradições plantadas, quantas ela achou |");
        sb.AppendLine($"| Coerentes sem falso alarme | {P(r.SemFalsoAlarme)} | {(a is null ? "–" : P(a.SemFalsoAlarme))} | fichas certas em que ela não inventou problema |");
        sb.AppendLine($"| Tempo médio | {r.MediaMs / 1000:0.0}s | {(a is null ? "–" : $"{a.MediaMs / 1000:0.0}s")} | |");
        sb.AppendLine($"| Tempo p95 | {r.P95Ms / 1000:0.0}s | {(a is null ? "–" : $"{a.P95Ms / 1000:0.0}s")} | 95% das revisões terminam até aqui |");
        sb.AppendLine();
        sb.AppendLine("## Fichas");
        sb.AppendLine();
        sb.AppendLine("| Ficha | Esperado | Apontado | Falso alarme | Esqueceu | Tempo |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var c in r.Casos)
            sb.AppendLine($"| {c.Id} | {L(c.Esperados)} | {L(c.Apontados)} | {L(c.Falsos)} | {L(c.Esquecidos)} | {c.Ms / 1000:0.0}s |");
        sb.AppendLine();
        sb.AppendLine("## O que a IA escreveu");
        sb.AppendLine();
        foreach (var c in r.Casos.Where(c => c.Explicacoes.Count > 0 || c.Erro is not null || c.Descartados is { Count: > 0 } || c.Extraido is not null))
        {
            sb.AppendLine($"**{c.Id}**");
            if (c.Extraido is not null) sb.AppendLine($"- extraído do texto: `{c.Extraido}`");
            foreach (var e in c.Explicacoes) sb.AppendLine($"- {e}");
            foreach (var d in c.Descartados ?? []) sb.AppendLine($"- ~~{d}~~ (filtro)");
            if (c.Erro is not null) sb.AppendLine($"- ERRO: {c.Erro}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string L(List<string> l) => l.Count == 0 ? "–" : string.Join(", ", l);
    private static string P(double x) => (x * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
    private static string Delta(double agora, double antes) => ((agora - antes) * 100).ToString("+0;-0;0", CultureInfo.InvariantCulture) + " p.p.";
}
