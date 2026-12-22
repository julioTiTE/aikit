using System.Text;
using System.Text.RegularExpressions;

namespace AiKit.Graph;

/// <summary>
/// Lê scripts SQL de criação (DDL) e monta tabelas, colunas, chaves estrangeiras, CHECKs (regras), views,
/// procedimentos/funções e gatilhos. Não é um parser completo de SQL: é tolerante e cobre o DDL comum de
/// PostgreSQL e SQL Server (aspas "x", [x] e `x`; comentários; blocos $$…$$; separador GO).
/// <para>Limites conhecidos: o schema é ignorado (dbo.ficha = ficha); em T-SQL com BEGIN…END, separe os lotes com GO.</para>
/// </summary>
public static partial class SqlSchemaExtractor
{
    public const string SourceName = "sql";

    /// <summary>Extrai de vários scripts. Os itens de um script podem citar tabelas de outro (a ordem não importa).</summary>
    public static GraphParts Extract(IEnumerable<(string File, string Text)> scripts)
    {
        var statements = scripts.SelectMany(s => Statements(s.Text)).ToList();
        var parts = new GraphParts();
        // 1ª passada: tabelas e colunas (as referências das outras dependem delas)
        foreach (var st in statements) TableFrom(st, parts);
        foreach (var st in statements) AlterFrom(st, parts);
        var schema = SqlSchema.From(parts);
        foreach (var st in statements) RoutineFrom(st, parts, schema);
        return parts;
    }

    // ─────────── tabelas ───────────

    private static void TableFrom(string st, GraphParts parts)
    {
        var m = CreateTable().Match(st);
        if (!m.Success) return;
        var table = Ident(m.Groups["n"].Value);
        var tid = Id.Table(table);
        parts.Node(tid, GraphKinds.Table, table, SourceName);
        var body = Between(st, m.Index + m.Length - 1);
        if (body is null) return;
        var checkNo = 0;
        foreach (var item in SplitTopLevel(body))
        {
            var t = item.Trim();
            if (t.Length == 0) continue;
            var head = FirstWord(t);
            if (head is "constraint" or "primary" or "foreign" or "unique" or "check" or "index" or "key" or "exclude")
            {
                Constraint(table, t, parts, ref checkNo);
                continue;
            }
            var col = Ident(ColumnName().Match(t).Groups["c"].Value);
            if (col.Length == 0) continue;
            var cid = Id.Column(table, col);
            parts.Node(cid, GraphKinds.Column, $"{table}.{col}", SourceName, TypeOf(t));
            parts.Edge(cid, tid, GraphKinds.BelongsTo, SourceName);
            if (InlineReference().Match(t) is { Success: true } r)
                Fk(table, [col], Ident(r.Groups["t"].Value), r.Groups["c"].Success ? [Ident(r.Groups["c"].Value)] : [], parts);
            if (InlineCheck().IsMatch(t)) Check(table, $"{table}.{col}.check", [col], parts);
        }
    }

    private static void AlterFrom(string st, GraphParts parts)
    {
        var m = AlterTable().Match(st);
        if (!m.Success) return;
        var table = Ident(m.Groups["n"].Value);
        var rest = st[(m.Index + m.Length)..].Trim();
        var checkNo = 100;
        if (AddColumn().Match(rest) is { Success: true } ac)
        {
            var col = Ident(ac.Groups["c"].Value);
            var cid = Id.Column(table, col);
            parts.Node(cid, GraphKinds.Column, $"{table}.{col}", SourceName);
            parts.Edge(cid, Id.Table(table), GraphKinds.BelongsTo, SourceName);
            if (InlineReference().Match(rest) is { Success: true } r)
                Fk(table, [col], Ident(r.Groups["t"].Value), r.Groups["c"].Success ? [Ident(r.Groups["c"].Value)] : [], parts);
            return;
        }
        if (Regex.IsMatch(rest, @"^add\s+(constraint|foreign|check|primary|unique)", RegexOptions.IgnoreCase))
            Constraint(table, rest[3..].Trim(), parts, ref checkNo);
    }

    private static void Constraint(string table, string t, GraphParts parts, ref int checkNo)
    {
        var name = NamedConstraint().Match(t) is { Success: true } nc ? Ident(nc.Groups["n"].Value) : null;
        if (ForeignKey().Match(t) is { Success: true } fk)
        {
            Fk(table, Idents(fk.Groups["c"].Value), Ident(fk.Groups["t"].Value), Idents(fk.Groups["rc"].Value), parts);
            return;
        }
        if (CheckBody().Match(t) is { Success: true } ck)
        {
            var expr = Between(t, ck.Index + ck.Length - 1) ?? "";
            var cols = Words(expr).Distinct().ToList();
            Check(table, name is null ? $"{table}.check{++checkNo}" : $"{table}.{name}", cols, parts);
        }
    }

    // Coluna da FK depende da coluna referenciada (mudar a chave de "unidade" afeta "ficha.unidade_id")
    private static void Fk(string table, IReadOnlyList<string> cols, string refTable, IReadOnlyList<string> refCols, GraphParts parts)
    {
        for (var i = 0; i < cols.Count; i++)
        {
            var target = i < refCols.Count ? Id.Column(refTable, refCols[i]) : Id.Table(refTable);
            parts.Edge(Id.Column(table, cols[i]), target, GraphKinds.References, SourceName);
        }
    }

    // CHECK vira regra: a regra valida as colunas que cita (só as da tabela; "current_date", funções e valores ficam de fora)
    private static void Check(string table, string name, IReadOnlyList<string> cols, GraphParts parts)
    {
        var rid = Id.Rule(name);
        parts.Node(rid, GraphKinds.Rule, name, SourceName, "CHECK");
        foreach (var c in cols.Where(c => parts.Has(Id.Column(table, c)))) parts.Edge(rid, Id.Column(table, c), GraphKinds.Validates, SourceName);
    }

    // ─────────── views, procedimentos, funções, gatilhos ───────────

    private static void RoutineFrom(string st, GraphParts parts, SqlSchema schema)
    {
        if (CreateView().Match(st) is { Success: true } v)
        {
            var name = Ident(v.Groups["n"].Value);
            var vid = Id.Of(GraphKinds.View, name);
            parts.Node(vid, GraphKinds.View, name, SourceName);
            SqlReferences.Link(vid, st[(v.Index + v.Length)..], schema, parts, SourceName);
            return;
        }
        if (CreateTrigger().Match(st) is { Success: true } tg)
        {
            var name = Ident(tg.Groups["n"].Value);
            var gid = Id.Of(GraphKinds.Trigger, name);
            parts.Node(gid, GraphKinds.Trigger, name, SourceName);
            var on = Ident(tg.Groups["t"].Value);
            if (schema.HasTable(on)) parts.Edge(gid, Id.Table(on), GraphKinds.Uses, SourceName);
            SqlReferences.Link(gid, st[(tg.Index + tg.Length)..], schema, parts, SourceName);
            return;
        }
        if (CreateRoutine().Match(st) is { Success: true } r)
        {
            var name = Ident(r.Groups["n"].Value);
            var pid = Id.Of(GraphKinds.Procedure, name);
            parts.Node(pid, GraphKinds.Procedure, name, SourceName);
            SqlReferences.Link(pid, st[(r.Index + r.Length)..], schema, parts, SourceName);
        }
    }

    // ─────────── texto ───────────

    /// <summary>Separa os comandos: tira comentários, respeita aspas e blocos $$…$$; com GO, o lote é o separador.</summary>
    internal static IEnumerable<string> Statements(string sql)
    {
        var clean = StripComments(sql);
        if (GoLine().IsMatch(clean))
        {
            foreach (var batch in GoLine().Split(clean))
            {
                // Em T-SQL o corpo de procedimento/função/gatilho vai até o GO (o ";" lá dentro não encerra o CREATE)
                if (RoutineBatch().IsMatch(batch)) { if (batch.Trim() is { Length: > 0 } b) yield return b; continue; }
                foreach (var s in SplitSemicolons(batch)) yield return s;
            }
            yield break;
        }
        foreach (var s in SplitSemicolons(clean)) yield return s;
    }

    private static IEnumerable<string> SplitSemicolons(string sql)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (c == '\'')
            {
                var end = sql.IndexOf('\'', i + 1);
                while (end >= 0 && end + 1 < sql.Length && sql[end + 1] == '\'') end = sql.IndexOf('\'', end + 2);
                end = end < 0 ? sql.Length - 1 : end;
                sb.Append(sql, i, end - i + 1);
                i = end + 1;
                continue;
            }
            if (c == '$' && DollarTag().Match(sql, i) is { Success: true, Index: var at } tag && at == i)
            {
                var close = sql.IndexOf(tag.Value, i + tag.Length, StringComparison.Ordinal);
                var end = close < 0 ? sql.Length : close + tag.Length;
                sb.Append(sql, i, end - i);
                i = end;
                continue;
            }
            if (c == ';')
            {
                if (sb.ToString().Trim() is { Length: > 0 } s) yield return s;
                sb.Clear();
                i++;
                continue;
            }
            sb.Append(c);
            i++;
        }
        if (sb.ToString().Trim() is { Length: > 0 } last) yield return last;
    }

    private static string StripComments(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        for (var i = 0; i < sql.Length; i++)
        {
            if (sql[i] == '\'')
            {
                var end = sql.IndexOf('\'', i + 1);
                while (end >= 0 && end + 1 < sql.Length && sql[end + 1] == '\'') end = sql.IndexOf('\'', end + 2);
                end = end < 0 ? sql.Length - 1 : end;
                sb.Append(sql, i, end - i + 1);
                i = end;
            }
            else if (sql[i] == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                sb.Append('\n');
            }
            else if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 1;
                sb.Append(' ');
            }
            else sb.Append(sql[i]);
        }
        return sb.ToString();
    }

    /// <summary>O texto entre o parêntese em <paramref name="open"/> e o que fecha com ele (null se não fecha).</summary>
    internal static string? Between(string s, int open)
    {
        if (open < 0 || open >= s.Length || s[open] != '(') return null;
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '\'') { var e = s.IndexOf('\'', i + 1); if (e < 0) return null; i = e; continue; }
            if (s[i] == '(') depth++;
            else if (s[i] == ')' && --depth == 0) return s[(open + 1)..i];
        }
        return null;
    }

    private static IEnumerable<string> SplitTopLevel(string body)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '\'') { var e = body.IndexOf('\'', i + 1); if (e < 0) break; i = e; continue; }
            if (body[i] == '(') depth++;
            else if (body[i] == ')') depth--;
            else if (body[i] == ',' && depth == 0) { yield return body[start..i]; start = i + 1; }
        }
        yield return body[start..];
    }

    private static string FirstWord(string t) => Regex.Match(t, @"^\w+").Value.ToLowerInvariant();

    private static string? TypeOf(string def) =>
        ColumnType().Match(def) is { Success: true } m ? m.Groups["t"].Value.ToLowerInvariant() : null;

    /// <summary>Identificador sem aspas, sem schema e minúsculo ("dbo"."Ficha" → ficha).</summary>
    internal static string Ident(string raw)
    {
        var parts = raw.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var last = parts.Length == 0 ? raw : parts[^1];
        return last.Trim('"', '[', ']', '`', ' ').ToLowerInvariant();
    }

    private static List<string> Idents(string list) =>
        list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Ident).Where(c => c.Length > 0).ToList();

    private static IEnumerable<string> Words(string expr) =>
        Regex.Matches(StripStrings(expr), @"[A-Za-z_][\w$]*|""[^""]+""|\[[^\]]+\]").Select(m => Ident(m.Value));

    internal static string StripStrings(string s) => Regex.Replace(s, @"'(?:[^']|'')*'", "''");

    private const string Name = @"(?<n>(?:(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+)\s*\.\s*)*(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+))";

    [GeneratedRegex(@"^\s*create\s+(?:(?:global\s+|local\s+)?(?:temporary|temp)\s+|unlogged\s+)?table\s+(?:if\s+not\s+exists\s+)?" + Name + @"\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex CreateTable();

    [GeneratedRegex(@"^\s*alter\s+table\s+(?:only\s+)?(?:if\s+exists\s+)?" + Name, RegexOptions.IgnoreCase)]
    private static partial Regex AlterTable();

    [GeneratedRegex(@"^add\s+(?:column\s+)?(?:if\s+not\s+exists\s+)?(?<c>""[^""]+""|\[[^\]]+\]|`[^`]+`|(?!constraint\b|foreign\b|check\b|primary\b|unique\b)[\w$]+)\s+\w", RegexOptions.IgnoreCase)]
    private static partial Regex AddColumn();

    [GeneratedRegex(@"^\s*(?<c>""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+)")]
    private static partial Regex ColumnName();

    [GeneratedRegex(@"^\s*(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+)\s+(?<t>[A-Za-z][\w ]*?)(?=\s*\(|\s+(?:not|null|default|primary|references|check|unique|constraint|generated|identity|collate)\b|\s*$)", RegexOptions.IgnoreCase)]
    private static partial Regex ColumnType();

    [GeneratedRegex(@"\breferences\s+" + @"(?<t>(?:(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+)\s*\.\s*)*(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+))" + @"\s*(?:\(\s*(?<c>[^)\s,]+)\s*\))?", RegexOptions.IgnoreCase)]
    private static partial Regex InlineReference();

    [GeneratedRegex(@"\bcheck\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex InlineCheck();

    [GeneratedRegex(@"^constraint\s+(?<n>""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+)", RegexOptions.IgnoreCase)]
    private static partial Regex NamedConstraint();

    [GeneratedRegex(@"foreign\s+key\s*\((?<c>[^)]*)\)\s*references\s+(?<t>(?:(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+)\s*\.\s*)*(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+))\s*(?:\((?<rc>[^)]*)\))?", RegexOptions.IgnoreCase)]
    private static partial Regex ForeignKey();

    [GeneratedRegex(@"\bcheck\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex CheckBody();

    [GeneratedRegex(@"^\s*create\s+(?:or\s+(?:replace|alter)\s+)?(?:materialized\s+)?view\s+(?:if\s+not\s+exists\s+)?" + Name + @"[^;]*?\bas\b", RegexOptions.IgnoreCase)]
    private static partial Regex CreateView();

    [GeneratedRegex(@"^\s*create\s+(?:or\s+(?:replace|alter)\s+)?(?:constraint\s+)?trigger\s+" + Name + @"[\s\S]*?\bon\s+(?<t>(?:(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+)\s*\.\s*)*(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+))", RegexOptions.IgnoreCase)]
    private static partial Regex CreateTrigger();

    [GeneratedRegex(@"^\s*create\s+(?:or\s+(?:replace|alter)\s+)?(?:procedure|proc|function)\s+" + Name, RegexOptions.IgnoreCase)]
    private static partial Regex CreateRoutine();

    [GeneratedRegex(@"^\s*go\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex GoLine();

    [GeneratedRegex(@"^\s*create\s+(?:or\s+alter\s+)?(?:procedure|proc|function|trigger)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RoutineBatch();

    [GeneratedRegex(@"\$[A-Za-z_]*\$")]
    private static partial Regex DollarTag();
}

/// <summary>Ids padronizados dos nós (os extratores e o JSON manual usam os mesmos).</summary>
public static class Id
{
    public static string Of(string kind, string name) => $"{kind}:{name}";
    public static string Table(string table) => Of(GraphKinds.Table, table.ToLowerInvariant());
    public static string Column(string table, string column) => Of(GraphKinds.Column, $"{table}.{column}".ToLowerInvariant());
    public static string Rule(string name) => Of(GraphKinds.Rule, name);
}

/// <summary>Nós e relações em montagem (sem repetição; a relação para nó inexistente cai no <see cref="GraphBuilder"/>).</summary>
public sealed class GraphParts
{
    private readonly Dictionary<string, GraphNode> _nodes = new(StringComparer.Ordinal);
    private readonly HashSet<(string, string, string)> _seen = [];
    private readonly List<GraphEdge> _edges = [];

    public IReadOnlyCollection<GraphNode> Nodes => _nodes.Values;
    public IReadOnlyList<GraphEdge> Edges => _edges;

    public bool Has(string id) => _nodes.ContainsKey(id);

    public void Node(string id, string kind, string name, string source, string? detail = null)
    {
        // O primeiro vence, mas um detalhe novo completa o que faltava
        if (_nodes.TryGetValue(id, out var old))
        {
            if (old.Detail is null && detail is not null) _nodes[id] = old with { Detail = detail };
            return;
        }
        _nodes[id] = new GraphNode(id, kind, name, source, detail);
    }

    public void Edge(string from, string to, string kind, string source)
    {
        if (from == to || !_seen.Add((from, to, kind))) return;
        _edges.Add(new GraphEdge(from, to, kind, source));
    }

    public void Add(GraphParts other)
    {
        foreach (var n in other.Nodes) Node(n.Id, n.Kind, n.Name, n.Source, n.Detail);
        foreach (var e in other.Edges) Edge(e.From, e.To, e.Kind, e.Source);
    }
}

/// <summary>Tabelas e colunas conhecidas (para achar referências em SQL solto: views, procedimentos e strings do C#).</summary>
public sealed class SqlSchema
{
    private readonly Dictionary<string, HashSet<string>> _tables = new(StringComparer.Ordinal);
    private readonly HashSet<string> _views = new(StringComparer.Ordinal);

    public static SqlSchema From(GraphParts parts)
    {
        var s = new SqlSchema();
        foreach (var n in parts.Nodes.Where(n => n.Kind == GraphKinds.Table)) s._tables[n.Name] = [];
        foreach (var n in parts.Nodes.Where(n => n.Kind == GraphKinds.View)) s._views.Add(n.Name);
        foreach (var n in parts.Nodes.Where(n => n.Kind == GraphKinds.Column))
        {
            var dot = n.Name.IndexOf('.');
            if (dot > 0 && s._tables.TryGetValue(n.Name[..dot], out var cols)) cols.Add(n.Name[(dot + 1)..]);
        }
        return s;
    }

    public bool IsEmpty => _tables.Count == 0;
    /// <summary>View já extraída (um SELECT no C# pode ler a view, e não a tabela).</summary>
    public bool HasView(string v) => _views.Contains(v);
    public bool HasTable(string t) => _tables.ContainsKey(t);
    public bool HasColumn(string t, string c) => _tables.TryGetValue(t, out var cols) && cols.Contains(c);
    public IEnumerable<string> Tables => _tables.Keys;
}

/// <summary>
/// Acha tabelas e colunas citadas num SQL qualquer (corpo de view, procedimento, string no C#) e liga ao dono.
/// Só liga ao que existe no schema extraído (nada de "tabela" inventada por uma palavra parecida).
/// INSERT/UPDATE/DELETE: o alvo e as colunas gravadas viram "grava"; o resto vira "le".
/// </summary>
public static partial class SqlReferences
{
    public static bool LooksLikeSql(string text) => SqlShape().IsMatch(text);

    public static void Link(string owner, string sql, SqlSchema schema, GraphParts parts, string source)
    {
        if (schema.IsEmpty) return;
        var text = SqlSchemaExtractor.StripStrings(sql);
        // Cada comando separadamente (um procedimento pode ler uma tabela e gravar outra)
        foreach (var st in Regex.Split(text, @";|\b(?=(?:insert\s+into|update\s+[\w""\[`]|delete\s+from|merge\s+into)\b)", RegexOptions.IgnoreCase))
            LinkStatement(owner, st, schema, parts, source);
    }

    private static void LinkStatement(string owner, string st, SqlSchema schema, GraphParts parts, string source)
    {
        // Tabelas citadas e apelidos ("from ficha f", "join unidade as u")
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var tables = new List<string>();
        foreach (Match m in TableRef().Matches(st))
        {
            var t = SqlSchemaExtractor.Ident(m.Groups["t"].Value);
            if (schema.HasView(t)) parts.Edge(owner, Id.Of(GraphKinds.View, t), GraphKinds.Reads, source);
            if (!schema.HasTable(t)) continue;
            if (!tables.Contains(t)) tables.Add(t);
            aliases[t] = t;
            if (m.Groups["a"].Success && !Keywords.Contains(m.Groups["a"].Value.ToLowerInvariant()))
                aliases[SqlSchemaExtractor.Ident(m.Groups["a"].Value)] = t;
        }
        // FROM a, b (lista com vírgula)
        foreach (Match m in FromList().Matches(st))
            foreach (var item in m.Groups["l"].Value.Split(','))
            {
                var words = item.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 0) continue;
                var t = SqlSchemaExtractor.Ident(words[0]);
                if (!schema.HasTable(t)) continue;
                if (!tables.Contains(t)) tables.Add(t);
                aliases[t] = t;
                var alias = words.Length >= 3 && words[1].Equals("as", StringComparison.OrdinalIgnoreCase) ? words[2] : words.Length == 2 ? words[1] : null;
                if (alias is not null && !Keywords.Contains(alias.ToLowerInvariant())) aliases[SqlSchemaExtractor.Ident(alias)] = t;
            }
        if (tables.Count == 0) return;
        // (views já foram ligadas acima; colunas de view não são conhecidas)

        // Alvo da escrita e colunas gravadas
        string? target = null;
        var written = new HashSet<string>(StringComparer.Ordinal);
        if (InsertInto().Match(st) is { Success: true } ins && schema.HasTable(SqlSchemaExtractor.Ident(ins.Groups["t"].Value)))
        {
            target = SqlSchemaExtractor.Ident(ins.Groups["t"].Value);
            if (ins.Groups["c"].Success)
                foreach (var c in ins.Groups["c"].Value.Split(',')) written.Add(SqlSchemaExtractor.Ident(c));
        }
        else if (UpdateSet().Match(st) is { Success: true } up && Resolve(aliases, SqlSchemaExtractor.Ident(up.Groups["t"].Value)) is { } ut)
        {
            target = ut;
            foreach (Match a in Assignment().Matches(up.Groups["s"].Value)) written.Add(SqlSchemaExtractor.Ident(a.Groups["c"].Value));
        }
        else if (DeleteFrom().Match(st) is { Success: true } del && schema.HasTable(SqlSchemaExtractor.Ident(del.Groups["t"].Value)))
            target = SqlSchemaExtractor.Ident(del.Groups["t"].Value);

        foreach (var t in tables)
            parts.Edge(owner, Id.Table(t), t == target ? GraphKinds.Writes : GraphKinds.Reads, source);

        // Colunas: "apelido.coluna" vai direto; "coluna" sozinha vale para as tabelas citadas que a têm
        foreach (Match m in Identifier().Matches(st))
        {
            var raw = m.Value;
            var dot = raw.LastIndexOf('.');
            if (dot > 0)
            {
                var t = Resolve(aliases, SqlSchemaExtractor.Ident(raw[..dot]));
                var c = SqlSchemaExtractor.Ident(raw[(dot + 1)..]);
                if (t is not null && schema.HasColumn(t, c)) LinkColumn(owner, t, c, target, written, parts, source);
                continue;
            }
            var col = SqlSchemaExtractor.Ident(raw);
            if (Keywords.Contains(col) || aliases.ContainsKey(col)) continue;
            foreach (var t in tables.Where(t => schema.HasColumn(t, col)))
                LinkColumn(owner, t, col, target, written, parts, source);
        }
    }

    private static void LinkColumn(string owner, string t, string c, string? target, HashSet<string> written, GraphParts parts, string source) =>
        parts.Edge(owner, Id.Column(t, c), t == target && written.Contains(c) ? GraphKinds.Writes : GraphKinds.Reads, source);

    private static string? Resolve(Dictionary<string, string> aliases, string name) => aliases.GetValueOrDefault(name);

    private static readonly HashSet<string> Keywords =
    [
        "select", "from", "where", "and", "or", "not", "null", "is", "in", "on", "as", "join", "inner", "left", "right", "outer",
        "full", "cross", "group", "by", "order", "having", "limit", "offset", "top", "distinct", "insert", "into", "values",
        "update", "set", "delete", "case", "when", "then", "else", "end", "exists", "between", "like", "ilike", "union", "all",
        "asc", "desc", "count", "sum", "min", "max", "avg", "coalesce", "cast", "with", "returning", "begin", "declare",
        "return", "returns", "language", "new", "old", "for", "each", "row", "true", "false", "using", "merge", "matched",
    ];

    [GeneratedRegex(@"\b(select\b[\s\S]*\bfrom|insert\s+into|update\s+[\w""\[`.]+\s+set|delete\s+from)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlShape();

    [GeneratedRegex(@"\b(?:from|join|into|update|merge\s+into)\s+(?<t>(?:(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+)\s*\.\s*)*(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[\w$]+))(?:\s+(?:as\s+)?(?<a>[A-Za-z_]\w*))?", RegexOptions.IgnoreCase)]
    private static partial Regex TableRef();

    [GeneratedRegex(@"\bfrom\s+(?<l>[\w"".\[\]`]+(?:\s+(?:as\s+)?\w+)?(?:\s*,\s*[\w"".\[\]`]+(?:\s+(?:as\s+)?\w+)?)+)", RegexOptions.IgnoreCase)]
    private static partial Regex FromList();

    [GeneratedRegex(@"\binsert\s+into\s+(?<t>[\w"".\[\]`]+)\s*(?:\((?<c>[^)]*)\))?", RegexOptions.IgnoreCase)]
    private static partial Regex InsertInto();

    [GeneratedRegex(@"\bupdate\s+(?<t>[\w"".\[\]`]+)(?:\s+(?:as\s+)?\w+)?\s+set\s+(?<s>[\s\S]*?)(?=\bwhere\b|\bfrom\b|\breturning\b|$)", RegexOptions.IgnoreCase)]
    private static partial Regex UpdateSet();

    [GeneratedRegex(@"(?:^|,)\s*(?<c>[\w"".\[\]`]+)\s*=")]
    private static partial Regex Assignment();

    [GeneratedRegex(@"\bdelete\s+from\s+(?<t>[\w"".\[\]`]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DeleteFrom();

    [GeneratedRegex(@"(?<![\w@:$.])(?:(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[A-Za-z_][\w$]*)\.)?(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[A-Za-z_][\w$]*)(?![\w(])")]
    private static partial Regex Identifier();
}
