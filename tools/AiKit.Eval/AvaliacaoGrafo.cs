// Eval do GRAFO (GraphRAG): o grafo extraído do sistema responde certo "se eu mudar X, o que quebra?"
//
// Sem IA (determinístico, roda no CI): monta o grafo dos fontes (SQL, C#, Razor, JSON) a partir do --root e, para
// cada caso, acha o alvo pelo texto e calcula o impacto. Mede se o item certo foi achado, a cobertura (recall: dos
// itens que DEVEM aparecer, quantos apareceram) e os falsos alarmes (itens que NÃO podem aparecer e apareceram).
//
//   dotnet run --project tools/AiKit.Eval -- --root samples/AiKit.Sample.Api --grafo tools/AiKit.Eval/exemplos/grafo/casos.json
//   ... --salvar-grafo grafo.json   (grava o grafo montado: é assim que se gera o arquivo para o store "Arquivo")

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AiKit.Graph;

namespace AiKit.Eval;

public sealed class ConjuntoGrafo
{
    public string Nome { get; set; } = "Grafo";
    /// <summary>De onde montar o grafo (relativos ao --root, como no AiKit:Graph:Sources do sistema).</summary>
    public List<GraphSource> Fontes { get; set; } = [];
    public int Profundidade { get; set; } = 5;
    public List<CasoGrafo> Casos { get; set; } = [];
}

public sealed class CasoGrafo
{
    public string Id { get; set; } = "";
    /// <summary>Como o operador (ou o modelo) escreveria o item.</summary>
    public string Alvo { get; set; } = "";
    /// <summary>Id que o texto deve achar (ex.: "coluna:ficha.data_nascimento"). null = qualquer um serve (só confere o impacto).</summary>
    public string? Item { get; set; }
    /// <summary>true: o texto é ambíguo de propósito; o certo é devolver as opções (e "esperado" lista as opções).</summary>
    public bool Ambiguo { get; set; }
    /// <summary>true: o item não existe; o certo é dizer que não achou (nada de "o mais parecido").</summary>
    public bool NaoExiste { get; set; }
    public List<string> Esperado { get; set; } = [];
    public List<string> Proibido { get; set; } = [];
    public string? Nota { get; set; }
}

public sealed record ResultadoGrafo(string Id, string Alvo, string? Achado, bool ItemOk, double Cobertura,
    List<string> Faltaram, List<string> Indevidos, bool Acertou, int Itens);

public sealed record RodadaGrafo(DateTimeOffset Data, string Conjunto, int Nos, int Relacoes, int Descartadas,
    double Acerto, double Itens, double Cobertura, int FalsosAlarmes, List<ResultadoGrafo> Casos);

public static class AvaliacaoGrafo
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

    public static async Task<int> RodarAsync(string arquivo, string root, string saida, string? so, double? min, string? salvar)
    {
        ConjuntoGrafo conjunto;
        GraphBuild build;
        try
        {
            conjunto = JsonSerializer.Deserialize<ConjuntoGrafo>(await File.ReadAllTextAsync(arquivo), Leitura)
                       ?? throw new InvalidDataException("arquivo vazio");
            if (conjunto.Fontes.Count == 0) throw new InvalidDataException("nenhum fonte em \"fontes\"");
            build = GraphBuilder.Build(conjunto.Fontes, root);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Não consegui montar o grafo de {arquivo}: {ex.Message}");
            return 2;
        }

        if (salvar is not null)
        {
            FileKnowledgeGraph.Save(salvar, build.Snapshot);
            Console.WriteLine($"  grafo salvo em {Path.GetFullPath(salvar)}");
        }

        var g = new InMemoryKnowledgeGraph();
        await g.ReplaceAsync(build.Snapshot);
        var q = new GraphQueries(g);
        var casos = conjunto.Casos.Where(c => so is null || c.Id.StartsWith(so, StringComparison.OrdinalIgnoreCase)).ToList();
        Console.WriteLine();
        Console.WriteLine($"  {conjunto.Nome}: {build.Snapshot.Nodes.Count} itens, {build.Snapshot.Edges.Count} relações de {build.Files} arquivo(s) · {casos.Count} caso(s)");
        Console.WriteLine();

        var resultados = new List<ResultadoGrafo>();
        foreach (var caso in casos)
        {
            var m = await q.ResolveAsync(caso.Alvo);
            var impacto = m.Node is null ? [] : (await q.ImpactAsync(m.Node, conjunto.Profundidade)).Items.Select(i => i.Node.Id).ToHashSet(StringComparer.Ordinal);
            var r = Julgar(caso, m, impacto);
            resultados.Add(r);
            var marca = r.Acertou ? "✓" : "✗";
            var detalhe = r.Acertou ? "" : "  · " + string.Join("; ", new[]
            {
                r.ItemOk ? null : $"achou {r.Achado ?? "(nada)"}",
                r.Faltaram.Count == 0 ? null : "faltou " + string.Join(", ", r.Faltaram),
                r.Indevidos.Count == 0 ? null : "não devia " + string.Join(", ", r.Indevidos),
            }.Where(x => x is not null));
            Console.WriteLine($"  {marca} {caso.Id,-10} {r.Cobertura,4:P0}  {r.Itens,3} itens{detalhe}");
        }

        var rodada = Resumir(conjunto.Nome, build, resultados);
        Console.WriteLine();
        Console.WriteLine($"  acerto {rodada.Acerto:P0} · item certo {rodada.Itens:P0} · cobertura {rodada.Cobertura:P0} · falsos alarmes {rodada.FalsosAlarmes}");

        Directory.CreateDirectory(saida);
        var nome = $"grafo-{DateTime.Now:yyyyMMdd-HHmmss}";
        await File.WriteAllTextAsync(Path.Combine(saida, nome + ".json"), JsonSerializer.Serialize(rodada, Escrita));
        await File.WriteAllTextAsync(Path.Combine(saida, nome + ".md"), Markdown(rodada));
        Console.WriteLine($"  relatório: {Path.Combine(saida, nome)}.md");

        if (min is not null && rodada.Acerto * 100 < min)
        {
            Console.WriteLine($"  ABAIXO DO MÍNIMO: {rodada.Acerto:P0} < {min}%");
            return 1;
        }
        return 0;
    }

    /// <summary>Compara com o esperado. Público para os testes.</summary>
    public static ResultadoGrafo Julgar(CasoGrafo caso, GraphMatch m, IReadOnlySet<string> impacto)
    {
        if (caso.Ambiguo)
        {
            // O certo é NÃO escolher sozinho e oferecer as opções esperadas
            var opcoes = m.Candidates.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            var faltaram = caso.Esperado.Where(e => !opcoes.Contains(e)).ToList();
            var ok = m.Node is null && faltaram.Count == 0;
            return new(caso.Id, caso.Alvo, m.Node?.Id, m.Node is null, Taxa(caso.Esperado.Count - faltaram.Count, caso.Esperado.Count),
                faltaram, m.Node is null ? [] : [m.Node.Id], ok, opcoes.Count);
        }
        if (caso.NaoExiste)
        {
            var nada = m.Node is null && m.Candidates.Count == 0;
            return new(caso.Id, caso.Alvo, m.Node?.Id, nada, 1, [], m.Node is null ? [] : [m.Node.Id], nada, 0);
        }
        var itemOk = m.Node is not null && (caso.Item is null || m.Node.Id == caso.Item);
        var falta = caso.Esperado.Where(e => !impacto.Contains(e)).ToList();
        var indevidos = caso.Proibido.Where(impacto.Contains).ToList();
        return new(caso.Id, caso.Alvo, m.Node?.Id, itemOk, Taxa(caso.Esperado.Count - falta.Count, caso.Esperado.Count),
            falta, indevidos, itemOk && falta.Count == 0 && indevidos.Count == 0, impacto.Count);
    }

    private static double Taxa(int a, int b) => b == 0 ? 1 : (double)a / b;

    public static RodadaGrafo Resumir(string conjunto, GraphBuild build, List<ResultadoGrafo> r)
    {
        var total = r.Sum(x => x.Cobertura);
        return new RodadaGrafo(DateTimeOffset.Now, conjunto, build.Snapshot.Nodes.Count, build.Snapshot.Edges.Count, build.DroppedEdges,
            Acerto: Taxa(r.Count(x => x.Acertou), r.Count),
            Itens: Taxa(r.Count(x => x.ItemOk), r.Count),
            Cobertura: r.Count == 0 ? 1 : total / r.Count,
            FalsosAlarmes: r.Sum(x => x.Indevidos.Count),
            Casos: r);
    }

    private static string Markdown(RodadaGrafo r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Eval do grafo: {r.Conjunto}");
        sb.AppendLine();
        sb.AppendLine($"{r.Data:dd/MM/yyyy HH:mm} · {r.Nos} itens · {r.Relacoes} relações · {r.Descartadas} relação(ões) descartada(s)");
        sb.AppendLine();
        sb.AppendLine("| Acerto | Item certo | Cobertura | Falsos alarmes |");
        sb.AppendLine("|---|---|---|---|");
        sb.AppendLine($"| {r.Acerto:P0} | {r.Itens:P0} | {r.Cobertura:P0} | {r.FalsosAlarmes} |");
        sb.AppendLine();
        sb.AppendLine("| Caso | Alvo | Achado | Cobertura | Itens | Resultado |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var c in r.Casos)
        {
            var problema = string.Join("; ", new[]
            {
                c.Faltaram.Count == 0 ? null : "faltou " + string.Join(", ", c.Faltaram),
                c.Indevidos.Count == 0 ? null : "não devia " + string.Join(", ", c.Indevidos),
            }.Where(x => x is not null));
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {c.Id} | {c.Alvo.Replace("|", "/")} | {c.Achado ?? "(nada)"} | {c.Cobertura:P0} | {c.Itens} | {(c.Acertou ? "✓" : "✗ " + problema.Replace("|", "/"))} |");
        }
        return sb.ToString();
    }
}
