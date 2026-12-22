using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace AiKit.Graph;

/// <summary>Um fonte do grafo: tipo (sql, csharp, razor, json) e caminho (arquivo ou pasta; relativo à raiz do sistema).</summary>
public sealed class GraphSource
{
    public string Type { get; set; } = "";
    public string Path { get; set; } = "";
}

/// <summary>Resultado da montagem: o grafo e o que ficou de fora (relações para itens que não existem).</summary>
public sealed record GraphBuild(GraphSnapshot Snapshot, int Files, int DroppedEdges);

/// <summary>
/// Monta o grafo a partir dos fontes, na ordem certa: SQL primeiro (o C# e o Razor procuram tabelas e colunas nele),
/// depois C#, Razor e por último o JSON manual (o que o código não mostra: relatório externo, tela em outra linguagem…).
/// Relações para itens que não existem caem (e são contadas): o grafo nunca aponta para o nada.
/// </summary>
public static partial class GraphBuilder
{
    public static readonly string[] Types = ["sql", "csharp", "razor", "json"];

    public static GraphBuild Build(IEnumerable<GraphSource> sources, string root, TimeProvider? clock = null, ILogger? log = null)
    {
        var list = sources.ToList();
        var unknown = list.FirstOrDefault(s => !Types.Contains(s.Type.ToLowerInvariant()));
        if (unknown is not null) throw new InvalidOperationException($"Fonte do grafo com tipo desconhecido: \"{unknown.Type}\" (use {string.Join(", ", Types)}).");
        var files = 0;
        IEnumerable<(string, string)> Read(string type, params string[] patterns)
        {
            foreach (var s in list.Where(s => s.Type.Equals(type, StringComparison.OrdinalIgnoreCase)))
                foreach (var f in Files(System.IO.Path.GetFullPath(s.Path, root), patterns))
                {
                    files++;
                    yield return (System.IO.Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllText(f));
                }
        }

        var parts = SqlSchemaExtractor.Extract(Read("sql", "*.sql").ToList());
        var schema = SqlSchema.From(parts);
        parts.Add(CSharpExtractor.Extract(Read("csharp", "*.cs").ToList(), schema));
        parts.Add(RazorExtractor.Extract(Read("razor", "*.cshtml", "*.razor").ToList(), parts));
        foreach (var (file, text) in Read("json", "*.json").ToList()) parts.Add(JsonGraphSource.Parse(text, file));

        var snapshot = Finish(parts, clock ?? TimeProvider.System, out var dropped);
        if (dropped > 0) log?.LogInformation("Grafo: {Dropped} relação(ões) para itens inexistentes ficaram de fora", dropped);
        return new(snapshot, files, dropped);
    }

    /// <summary>Monta o grafo final: tira relações soltas, ordena (o mesmo fonte gera sempre o mesmo arquivo).</summary>
    public static GraphSnapshot Finish(GraphParts parts, TimeProvider clock, out int dropped)
    {
        var ids = parts.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var edges = parts.Edges.Where(e => ids.Contains(e.From) && ids.Contains(e.To)).ToList();
        dropped = parts.Edges.Count - edges.Count;
        return new GraphSnapshot(
            parts.Nodes.OrderBy(n => n.Id, StringComparer.Ordinal).ToList(),
            edges.OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ThenBy(e => e.Kind, StringComparer.Ordinal).ToList(),
            clock.GetUtcNow());
    }

    private static IEnumerable<string> Files(string path, string[] patterns)
    {
        if (File.Exists(path)) return [path];
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"Fonte do grafo não encontrado: {path}");
        return patterns.SelectMany(p => Directory.EnumerateFiles(path, p, SearchOption.AllDirectories))
            .Where(f => !Ignored().IsMatch(f.Replace('\\', '/')))
            .Distinct().OrderBy(f => f, StringComparer.Ordinal);
    }

    // Saídas de build e dependências não são código do sistema
    [GeneratedRegex(@"/(bin|obj|node_modules|\.git|\.vs)/", RegexOptions.IgnoreCase)]
    private static partial Regex Ignored();
}

/// <summary>
/// Telas Razor (.cshtml do MVC e Razor Pages, .razor do Blazor): "@model Tipo" e o que a tela exibe/edita
/// (asp-for="Prop", Model.Prop, @bind-Value="x.Prop"). Views/Fichas/Editar.cshtml é a mesma tela da ação
/// FichasController.Editar ("Fichas/Editar"). Razor Pages: a página chama os handlers do seu PageModel (OnGet, OnPost).
/// </summary>
public static partial class RazorExtractor
{
    public const string SourceName = "razor";

    /// <summary>Lê as telas; <paramref name="known"/> são os itens já extraídos do C# (tipos e propriedades do @model).</summary>
    public static GraphParts Extract(IEnumerable<(string File, string Text)> files, GraphParts known)
    {
        var index = CSharpExtractor.Index(known);
        var parts = new GraphParts();
        foreach (var (file, text) in files)
        {
            var name = ScreenName(file);
            var tid = Id.Of(GraphKinds.Screen, name);
            parts.Node(tid, GraphKinds.Screen, name, SourceName, file);
            var model = ModelDirective().Match(text) is { Success: true } m ? Simple(m.Groups["t"].Value) : null;
            if (model is not null && index.HasType(model))
            {
                parts.Edge(tid, Id.Of(GraphKinds.Class, model), GraphKinds.Uses, SourceName);
                // Razor Pages: os handlers do PageModel (OnGet, OnPostAsync) são o que a página executa
                foreach (var member in index.MembersOf(model).Where(id => Regex.IsMatch(id, @"\.On(Get|Post|Put|Delete)\w*$")))
                    parts.Edge(tid, member, GraphKinds.Calls, SourceName);
            }
            foreach (Match b in Bound().Matches(text))
            {
                var path = b.Groups["p"].Value;
                if (path.StartsWith("Model.", StringComparison.Ordinal)) path = path["Model.".Length..];
                foreach (var pid in index.Chain(model, path)) parts.Edge(tid, pid, GraphKinds.Shows, SourceName);
            }
        }
        return parts;
    }

    /// <summary>Views/Fichas/Editar.cshtml → "Fichas/Editar"; Pages/Fichas/Editar.cshtml → "Pages/Fichas/Editar".</summary>
    internal static string ScreenName(string file)
    {
        var path = file.Replace('\\', '/');
        var noExt = path[..path.LastIndexOf('.')];
        var views = noExt.LastIndexOf("Views/", StringComparison.Ordinal);
        if (views >= 0) return noExt[(views + "Views/".Length)..];
        var pages = noExt.LastIndexOf("Pages/", StringComparison.Ordinal);
        if (pages >= 0) return noExt[pages..];
        return noExt;
    }

    private static string Simple(string t)
    {
        var s = t.Trim().TrimEnd('?');
        var lt = s.IndexOf('<');
        if (lt > 0 && s.EndsWith('>')) s = s[(lt + 1)..^1];   // IEnumerable<Ficha> → Ficha
        return s[(s.LastIndexOf('.') + 1)..];
    }

    [GeneratedRegex(@"^\s*@model\s+(?<t>[\w.<>?]+)", RegexOptions.Multiline)]
    private static partial Regex ModelDirective();

    // asp-for="Ficha.DataNascimento", asp-validation-for, @Model.Ficha.Nome, @bind-Value="ficha.Nome", @bind="x.Prop"
    [GeneratedRegex(@"asp-(?:validation-)?for=""@?(?:Model\.)?(?<p>[A-Za-z_][\w.]*)""|@Model\.(?<p>[A-Za-z_][\w.]*)|@bind(?:-\w+)?=""@?(?:\w+\.)?(?<p>[A-Za-z_][\w.]*)""")]
    private static partial Regex Bound();
}

/// <summary>
/// Grafo declarado à mão (JSON), para o que o código não mostra. Formato:
/// <code>{ "nos": [ { "id": "tela:relatorio_bi", "tipo": "tela", "nome": "Relatório no BI" } ],
///   "relacoes": [ { "de": "tela:relatorio_bi", "para": "coluna:ficha.data_nascimento", "tipo": "le" } ] }</code>
/// O "id" pode ser de um item que os extratores já criaram (só a relação é nova).
/// </summary>
public static class JsonGraphSource
{
    public const string SourceName = "json";

    private sealed record NodeDto(string? Id, string? Tipo, string? Nome, string? Detalhe);
    private sealed record EdgeDto(string? De, string? Para, string? Tipo);
    private sealed record FileDto(List<NodeDto>? Nos, List<EdgeDto>? Relacoes);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static GraphParts Parse(string json, string file)
    {
        var dto = JsonSerializer.Deserialize<FileDto>(json, Options) ?? throw new InvalidDataException($"{file}: arquivo vazio");
        var parts = new GraphParts();
        foreach (var n in dto.Nos ?? [])
        {
            if (string.IsNullOrWhiteSpace(n.Id) || string.IsNullOrWhiteSpace(n.Tipo))
                throw new InvalidDataException($"{file}: todo nó precisa de \"id\" e \"tipo\"");
            parts.Node(n.Id.Trim(), n.Tipo.Trim(), string.IsNullOrWhiteSpace(n.Nome) ? n.Id.Trim() : n.Nome.Trim(), SourceName, n.Detalhe);
        }
        foreach (var e in dto.Relacoes ?? [])
        {
            if (string.IsNullOrWhiteSpace(e.De) || string.IsNullOrWhiteSpace(e.Para) || string.IsNullOrWhiteSpace(e.Tipo))
                throw new InvalidDataException($"{file}: toda relação precisa de \"de\", \"para\" e \"tipo\"");
            parts.Edge(e.De.Trim(), e.Para.Trim(), e.Tipo.Trim(), SourceName);
        }
        return parts;
    }
}
