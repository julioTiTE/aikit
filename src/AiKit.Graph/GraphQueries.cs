using System.Diagnostics;
using System.Text;
using AiKit.Core;

namespace AiKit.Graph;

/// <summary>Um item impactado: a que distância está e o caminho até o alvo (item → … → alvo).</summary>
public sealed record ImpactItem(GraphNode Node, int Depth, IReadOnlyList<ImpactStep> Path);

/// <summary>Um passo do caminho: "via" é o nó seguinte rumo ao alvo e "kind" é como este depende dele (le, chama…).</summary>
public sealed record ImpactStep(string Kind, string Via);

public sealed record ImpactResult(GraphNode Target, IReadOnlyList<ImpactItem> Items, int MaxDepth, bool Truncated);

public sealed record RelationsResult(GraphNode Node, IReadOnlyList<(GraphEdge Edge, GraphNode Other)> DependsOn, IReadOnlyList<(GraphEdge Edge, GraphNode Other)> UsedBy);

/// <summary>Resultado de achar um item pelo texto: um só, vários (o operador escolhe) ou nenhum.</summary>
public sealed record GraphMatch(GraphNode? Node, IReadOnlyList<GraphNode> Candidates)
{
    public bool Found => Node is not null;
}

/// <summary>
/// As consultas do GraphRAG. "Se eu mudar X, o que quebra?" = quem depende de X, de quem depende de X, e assim por diante
/// (busca em largura no sentido contrário das relações, com limite de profundidade e de itens). Determinístico: é o
/// CÓDIGO que percorre o grafo; a IA só escolhe a ferramenta e o texto do alvo. Mesmo resultado em memória ou no Neo4j.
/// </summary>
public sealed class GraphQueries(IKnowledgeGraph graph)
{
    /// <summary>Acha o item: id exato ("coluna:ficha.data_nascimento"), senão pelos termos do nome, com dica de tipo.</summary>
    public async Task<GraphMatch> ResolveAsync(string text, CancellationToken ct = default)
    {
        var raw = text.Trim();
        if (raw.Length == 0) return new(null, []);
        if (raw.Contains(':') && (await graph.GetAsync([raw], ct)).FirstOrDefault() is { } exact) return new(exact, [exact]);

        // "a coluna data de nascimento da ficha": "coluna" é dica de tipo; o resto são os termos
        var words = GraphTerms.Of(raw).ToList();
        var hint = words.Select(w => GraphKinds.Hints.GetValueOrDefault(w)).FirstOrDefault(h => h is not null);
        var terms = words.Where(w => !GraphKinds.Hints.ContainsKey(w)).ToList();
        if (terms.Count == 0) return new(null, []);
        var found = await graph.SearchAsync(terms, 200, ct);
        if (found.Count == 0) return new(null, []);

        // Palavras escritas como estão no nome ("unidade_id" é a coluna unidade_id, não "unidade" + "id")
        var literal = raw.Split((char[])[' ', ',', '?', '!', '"', '\''], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => AiKit.Rag.TextTerms.Fold(w).Trim('.')).Where(w => w.Length > 0).ToHashSet(StringComparer.Ordinal);
        int Literal(GraphNode n)
        {
            // Só conta nome inteiro ou pedaço com cara de identificador (tem _ . /): "fichas" sozinho não favorece "Fichas/Editar"
            var name = AiKit.Rag.TextTerms.Fold(n.Name);
            var segments = name.Split((char[])['.', '/', ' '], StringSplitOptions.RemoveEmptyEntries);
            return literal.Count(w => w == name || (w.IndexOfAny(['_', '.', '/']) >= 0 && segments.Contains(w)));
        }

        // Mais próximo primeiro: do tipo pedido, escrito igual, com menos termos sobrando, na ordem de prioridade dos tipos
        var ranked = found
            .Select(n => (Node: n, Lit: Literal(n), Extra: InMemoryKnowledgeGraph.NodeTerms(n).Count - terms.Count))
            .OrderBy(x => hint is not null && x.Node.Kind != hint ? 1 : 0)
            .ThenByDescending(x => x.Lit)
            .ThenBy(x => x.Extra)
            .ThenBy(x => Array.IndexOf(GraphKinds.Priority, x.Node.Kind) is var p && p < 0 ? 99 : p)
            .ThenBy(x => x.Node.Id, StringComparer.Ordinal)
            .ToList();
        var best = ranked[0];
        // Empate de verdade (mesmo tipo e mesmo encaixe, ex.: "nome" em várias tabelas): não chuta, devolve as opções
        var tied = ranked.Where(x => x.Lit == best.Lit && x.Extra == best.Extra && x.Node.Kind == best.Node.Kind).ToList();
        if (tied.Count > 1) return new(null, tied.Select(x => x.Node).Take(10).ToList());
        return new(best.Node, ranked.Select(x => x.Node).Take(10).ToList());
    }

    /// <summary>Quem depende do alvo, até <paramref name="maxDepth"/> níveis e <paramref name="maxItems"/> itens.</summary>
    public async Task<ImpactResult> ImpactAsync(GraphNode target, int maxDepth = 5, int maxItems = 200, CancellationToken ct = default)
    {
        maxDepth = Math.Clamp(maxDepth, 1, 10);
        var visited = new Dictionary<string, (int Depth, ImpactStep Step)>(StringComparer.Ordinal) { [target.Id] = (0, new("", "")) };
        var frontier = new List<string> { target.Id };
        var truncated = false;
        for (var depth = 1; depth <= maxDepth && frontier.Count > 0 && !truncated; depth++)
        {
            var next = new List<string>();
            // Ordem fixa: o mesmo grafo dá sempre o mesmo caminho
            foreach (var e in (await graph.DependentsAsync(frontier, ct)).OrderBy(e => e.To, StringComparer.Ordinal).ThenBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.Kind, StringComparer.Ordinal))
            {
                if (visited.ContainsKey(e.From)) continue;
                if (visited.Count - 1 >= maxItems) { truncated = true; break; }
                visited[e.From] = (depth, new(e.Kind, e.To));
                next.Add(e.From);
            }
            frontier = next;
        }

        var nodes = (await graph.GetAsync(visited.Keys.Where(k => k != target.Id).ToList(), ct)).ToDictionary(n => n.Id, StringComparer.Ordinal);
        var items = visited.Where(v => v.Key != target.Id && nodes.ContainsKey(v.Key))
            .Select(v => new ImpactItem(nodes[v.Key], v.Value.Depth, PathOf(v.Key, visited)))
            .OrderBy(i => i.Depth).ThenBy(i => i.Node.Kind, StringComparer.Ordinal).ThenBy(i => i.Node.Name, StringComparer.Ordinal)
            .ToList();
        return new(target, items, maxDepth, truncated);
    }

    private static List<ImpactStep> PathOf(string id, Dictionary<string, (int Depth, ImpactStep Step)> visited)
    {
        var path = new List<ImpactStep>();
        for (var cur = id; visited.TryGetValue(cur, out var v) && v.Depth > 0; cur = v.Step.Via) path.Add(v.Step);
        return path;
    }

    /// <summary>Um nível para cada lado: do que o item depende e quem usa ele diretamente.</summary>
    public async Task<RelationsResult> RelationsAsync(GraphNode node, CancellationToken ct = default)
    {
        var outE = await graph.DependenciesAsync([node.Id], ct);
        var inE = await graph.DependentsAsync([node.Id], ct);
        var others = (await graph.GetAsync(outE.Select(e => e.To).Concat(inE.Select(e => e.From)).ToList(), ct)).ToDictionary(n => n.Id, StringComparer.Ordinal);
        return new(node,
            outE.Where(e => others.ContainsKey(e.To)).Select(e => (e, others[e.To])).OrderBy(x => x.Item2.Kind).ThenBy(x => x.Item2.Name).ToList(),
            inE.Where(e => others.ContainsKey(e.From)).Select(e => (e, others[e.From])).OrderBy(x => x.Item2.Kind).ThenBy(x => x.Item2.Name).ToList());
    }

    // ─────────── texto para o operador (o resultado da ferramenta é mostrado como está) ───────────

    public static string Describe(GraphNode n) => $"{Singular(n.Kind)} {n.Name}";

    public static string Text(ImpactResult r, int maxPerKind = 15)
    {
        var sb = new StringBuilder();
        if (r.Items.Count == 0)
        {
            sb.Append($"Nada no grafo depende de {Describe(r.Target)}. ");
            sb.Append("Isso cobre o que foi extraído (banco, C#, telas e o JSON manual): confira também integrações externas.");
            return sb.ToString();
        }
        sb.AppendLine($"Se {Describe(r.Target)} mudar, {r.Items.Count} item(ns) podem ser afetados (até {r.MaxDepth} níveis{(r.Truncated ? "; lista cortada" : "")}):");
        foreach (var (kind, label) in GraphKinds.Labels.Concat(r.Items.Select(i => i.Node.Kind).Distinct()
                     .Where(k => GraphKinds.Labels.All(l => l.Kind != k)).Select(k => (k, k))))
        {
            var group = r.Items.Where(i => i.Node.Kind == kind).ToList();
            if (group.Count == 0) continue;
            sb.AppendLine();
            sb.AppendLine($"{label} ({group.Count}):");
            foreach (var i in group.Take(maxPerKind))
                sb.AppendLine($"- {i.Node.Name}{(i.Depth > 1 ? $"  (via {Via(i)})" : $"  ({Verb(i.Path[0].Kind)})")}");
            if (group.Count > maxPerKind) sb.AppendLine($"- … e mais {group.Count - maxPerKind}");
        }
        sb.AppendLine();
        sb.Append("Fonte: grafo extraído do código e do banco (o código percorre as relações; nada aqui foi inventado pela IA).");
        return sb.ToString().TrimEnd();
    }

    public static string Text(RelationsResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{char.ToUpperInvariant(Describe(r.Node)[0])}{Describe(r.Node)[1..]}:");
        sb.AppendLine();
        sb.AppendLine(r.DependsOn.Count == 0 ? "Depende de: nada no grafo." : "Depende de:");
        foreach (var (e, o) in r.DependsOn) sb.AppendLine($"- {Verb(e.Kind)} {Describe(o)}");
        sb.AppendLine();
        sb.AppendLine(r.UsedBy.Count == 0 ? "Usado por: ninguém no grafo." : "Usado por:");
        foreach (var (e, o) in r.UsedBy) sb.AppendLine($"- {Describe(o)} ({Verb(e.Kind)})");
        return sb.ToString().TrimEnd();
    }

    public static string Text(GraphMatch m, string text)
    {
        if (m.Candidates.Count == 0) return $"Não achei \"{Clip(text)}\" no grafo do sistema. Tente o nome como está no banco ou no código (ex.: tabela.coluna).";
        var sb = new StringBuilder();
        sb.AppendLine($"Achei mais de um item para \"{Clip(text)}\". Qual deles?");
        foreach (var c in m.Candidates) sb.AppendLine($"- {Describe(c)}");
        return sb.ToString().TrimEnd();
    }

    private static string Clip(string s) => s.Length > 80 ? s[..77] + "…" : s;

    // Caminho legível: "propriedade Ficha.DataNascimento ← tela Fichas/Editar" vira "Ficha.DataNascimento"
    private static string Via(ImpactItem i) =>
        string.Join(" → ", i.Path.Take(i.Path.Count - 1).Select(s => s.Via[(s.Via.IndexOf(':') + 1)..]));

    private static string Verb(string kind) => kind switch
    {
        GraphKinds.Reads => "lê",
        GraphKinds.Writes => "grava",
        GraphKinds.Uses => "usa",
        GraphKinds.Calls => "chama",
        GraphKinds.Maps => "mapeia",
        GraphKinds.Validates => "valida",
        GraphKinds.Shows => "exibe",
        GraphKinds.RaisedBy => "gerada por",
        GraphKinds.References => "referencia",
        GraphKinds.BelongsTo => "faz parte de",
        _ => kind,
    };

    private static string Singular(string kind) => kind switch
    {
        GraphKinds.Table => "a tabela",
        GraphKinds.Column => "a coluna",
        GraphKinds.View => "a view",
        GraphKinds.Procedure => "o procedimento",
        GraphKinds.Trigger => "o gatilho",
        GraphKinds.Class => "a classe",
        GraphKinds.Property => "a propriedade",
        GraphKinds.Method => "o método",
        GraphKinds.Screen => "a tela",
        GraphKinds.Rule => "a regra",
        GraphKinds.Error => "a mensagem",
        _ => $"o item ({kind})",
    };

    /// <summary>Métrica: só operação e desfecho (nunca o texto pedido).</summary>
    public static void Count(string op, string outcome) =>
        AiKitTelemetry.GraphQueries.Add(1, new TagList { { "op", op }, { "outcome", outcome } });
}
