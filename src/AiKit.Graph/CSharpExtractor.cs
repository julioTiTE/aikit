using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AiKit.Graph;

/// <summary>
/// Lê código C# com o Roslyn (o compilador do C# como biblioteca) e monta classes, propriedades, métodos, telas,
/// regras e mensagens de erro, ligados ao banco.
/// <para>
/// Duas camadas do Roslyn: a <b>árvore de sintaxe</b> (o texto do código como árvore: classe → método → chamada) e o
/// <b>modelo semântico</b> (a quem cada nome se refere: "f.DataNascimento" é a propriedade da classe Ficha). O modelo
/// semântico aqui é montado só com o código lido, sem as DLLs do sistema: o que vem de fora (EF, ASP.NET) não resolve,
/// e aí vale um plano B pelo nome, só quando o nome é único (melhor faltar uma relação do que inventar).
/// </para>
/// O que vira o quê:
/// <list type="bullet">
/// <item>classe com [Table], ToTable(…) ou nome igual a uma tabela → mapeia a tabela; propriedades → colunas</item>
/// <item>string com SQL (SELECT/INSERT/UPDATE/DELETE, também concatenada ou interpolada) → le/grava tabelas e colunas</item>
/// <item>Controller (ações), PageModel e rotas MapGet/MapPost… → telas</item>
/// <item>[Required], [Range]… e RuleFor(…) do FluentValidation → regras; ErrorMessage/WithMessage/throw → mensagens de erro</item>
/// </list>
/// </summary>
public static partial class CSharpExtractor
{
    public const string SourceName = "csharp";

    private static readonly string[] ValidationAttributes =
    [
        "Required", "Range", "StringLength", "MaxLength", "MinLength", "Length", "RegularExpression", "EmailAddress", "Phone",
        "Compare", "Url", "CreditCard", "AllowedValues", "DeniedValues", "Base64String",
    ];

    private static readonly string[] HttpMaps = ["MapGet", "MapPost", "MapPut", "MapDelete", "MapPatch"];

    public static GraphParts Extract(IEnumerable<(string File, string Text)> files, SqlSchema schema)
    {
        var trees = files.Select(f => CSharpSyntaxTree.ParseText(f.Text, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview), f.File)).ToList();
        var compilation = CSharpCompilation.Create("aikit-grafo", trees, CoreReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var ctx = new Context(schema, new GraphParts(), compilation);

        foreach (var tree in trees) Declarations(tree, ctx);
        foreach (var tree in trees) EfMappings(tree, ctx);
        foreach (var t in ctx.Types.Values) Properties(t, ctx);
        foreach (var tree in trees) Bodies(tree, ctx);
        return ctx.Parts;
    }

    /// <summary>Para o Razor (.cshtml/.razor) achar tipos e propriedades citados.</summary>
    internal static RazorIndex Index(GraphParts parts) => new(parts);

    // ─────────── 1. tipos e métodos ───────────

    private sealed class TypeInfo(string name, TypeDeclarationSyntax syntax, string role)
    {
        public string Name { get; } = name;
        public TypeDeclarationSyntax Syntax { get; } = syntax;
        public string Role { get; } = role;   // classe, tela, pagina, regra
        public string? Table { get; set; }
        public string? Entity { get; set; }   // FluentValidation: AbstractValidator<Entity>
        public Dictionary<string, string> ColumnNames { get; } = new(StringComparer.Ordinal);   // HasColumnName
    }

    private sealed class Context(SqlSchema schema, GraphParts parts, CSharpCompilation compilation)
    {
        public SqlSchema Schema { get; } = schema;
        public GraphParts Parts { get; } = parts;
        public CSharpCompilation Compilation { get; } = compilation;
        public Dictionary<string, TypeInfo> Types { get; } = new(StringComparer.Ordinal);
        public Dictionary<(string Type, string Member), string> Methods { get; } = [];
        public Dictionary<string, List<string>> MethodsByName { get; } = new(StringComparer.Ordinal);
        public Dictionary<(string Type, string Prop), (string Id, string? TypeName)> Props { get; } = [];
        public Dictionary<string, List<string>> PropsByName { get; } = new(StringComparer.Ordinal);
    }

    private static void Declarations(SyntaxTree tree, Context ctx)
    {
        foreach (var type in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (type is InterfaceDeclarationSyntax) continue;
            var name = type.Identifier.ValueText;
            if (ctx.Types.ContainsKey(name)) continue;   // partial ou nome repetido: o primeiro vale
            var bases = BaseNames(type);
            var role =
                name.EndsWith("Controller", StringComparison.Ordinal) || bases.Contains("Controller") || bases.Contains("ControllerBase") ? "tela"
                : bases.Contains("PageModel") || bases.Contains("ComponentBase") ? "pagina"
                : name.EndsWith("Validator", StringComparison.Ordinal) || name.EndsWith("Validador", StringComparison.Ordinal)
                  || name.EndsWith("Regras", StringComparison.Ordinal) || name.EndsWith("Rules", StringComparison.Ordinal) || bases.Contains("AbstractValidator") ? "regra"
                : "classe";
            var info = new TypeInfo(name, type, role);
            ctx.Types[name] = info;
            ctx.Parts.Node(Id.Of(GraphKinds.Class, name), GraphKinds.Class, name, SourceName);

            if (GenericArg(type, "AbstractValidator") is { } entity) info.Entity = entity;
            if (Attr(type.AttributeLists, "Table") is { } ta && FirstString(ta.ArgumentList?.Arguments) is { } tn) info.Table = SqlSchemaExtractor.Ident(tn);

            foreach (var m in type.Members.OfType<MethodDeclarationSyntax>())
            {
                var mn = m.Identifier.ValueText;
                if (ctx.Methods.ContainsKey((name, mn))) continue;   // sobrecargas viram um nó só
                var isPublic = m.Modifiers.Any(SyntaxKind.PublicKeyword) && !m.Modifiers.Any(SyntaxKind.StaticKeyword);
                var (kind, id, label) = role switch
                {
                    "tela" when isPublic => (GraphKinds.Screen, Id.Of(GraphKinds.Screen, ScreenName(name, mn)), ScreenName(name, mn)),
                    "regra" => (GraphKinds.Rule, Id.Rule($"{name}.{mn}"), $"{name}.{mn}"),
                    _ => (GraphKinds.Method, Id.Of(GraphKinds.Method, $"{name}.{mn}"), $"{name}.{mn}"),
                };
                ctx.Parts.Node(id, kind, label, SourceName);
                ctx.Parts.Edge(id, Id.Of(GraphKinds.Class, name), GraphKinds.BelongsTo, SourceName);
                ctx.Methods[(name, mn)] = id;
                (ctx.MethodsByName.TryGetValue(mn, out var l) ? l : ctx.MethodsByName[mn] = []).Add(id);
            }
        }
    }

    /// <summary>"FichasController" + "Editar" → "Fichas/Editar" (o mesmo nome da view Views/Fichas/Editar.cshtml).</summary>
    internal static string ScreenName(string controller, string action)
    {
        var c = controller.EndsWith("Controller", StringComparison.Ordinal) ? controller[..^"Controller".Length] : controller;
        var a = action.EndsWith("Async", StringComparison.Ordinal) ? action[..^"Async".Length] : action;
        return $"{c}/{a}";
    }

    // ─────────── 2. mapeamento do EF Core por código (ToTable, HasColumnName) ───────────

    private static void EfMappings(SyntaxTree tree, Context ctx)
    {
        foreach (var inv in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var name = MethodName(inv);
            if (name is not ("ToTable" or "HasColumnName")) continue;
            if (FirstString(inv.ArgumentList.Arguments) is not { } value) continue;
            var entity = EntityOfChain(inv) ?? EntityOfConfiguration(inv);
            if (entity is null || !ctx.Types.TryGetValue(entity, out var t)) continue;
            if (name == "ToTable") t.Table = SqlSchemaExtractor.Ident(value);
            else if (PropertyOfChain(inv) is { } prop) t.ColumnNames[prop] = SqlSchemaExtractor.Ident(value);
        }
    }

    private static string? EntityOfChain(InvocationExpressionSyntax inv)
    {
        for (SyntaxNode? n = inv; n is not null; n = n is InvocationExpressionSyntax i && i.Expression is MemberAccessExpressionSyntax ma ? ma.Expression : null)
            if (n is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.ValueText: "Entity" } g } }
                && g.TypeArgumentList.Arguments.FirstOrDefault() is { } ta)
                return SimpleTypeName(ta);
        return null;
    }

    private static string? EntityOfConfiguration(SyntaxNode node) =>
        node.Ancestors().OfType<TypeDeclarationSyntax>().Select(t => GenericArg(t, "IEntityTypeConfiguration")).FirstOrDefault(e => e is not null);

    private static string? PropertyOfChain(InvocationExpressionSyntax inv)
    {
        for (SyntaxNode? n = inv; n is not null; n = n is InvocationExpressionSyntax i && i.Expression is MemberAccessExpressionSyntax ma ? ma.Expression : null)
            if (n is InvocationExpressionSyntax pi && MethodName(pi) == "Property" && LambdaMember(pi.ArgumentList.Arguments.FirstOrDefault()?.Expression) is { } p)
                return p;
        return null;
    }

    // ─────────── 3. propriedades, colunas e regras por atributo ───────────

    private static void Properties(TypeInfo t, Context ctx)
    {
        t.Table ??= GuessTable(t.Name, ctx.Schema);
        var classId = Id.Of(GraphKinds.Class, t.Name);
        if (t.Table is not null) ctx.Parts.Edge(classId, Id.Table(t.Table), GraphKinds.Maps, SourceName);

        var props = t.Syntax.Members.OfType<PropertyDeclarationSyntax>()
            .Select(p => (Name: p.Identifier.ValueText, Type: (string?)SimpleTypeName(p.Type), Attrs: p.AttributeLists))
            .ToList();
        // record Ficha(int Id, DateOnly DataNascimento): os parâmetros também são propriedades
        if (t.Syntax is RecordDeclarationSyntax { ParameterList: { } pl })
            props.AddRange(pl.Parameters.Select(p => (Name: p.Identifier.ValueText, Type: p.Type is null ? null : SimpleTypeName(p.Type), Attrs: p.AttributeLists)));

        foreach (var (name, typeName, attrs) in props)
        {
            var pid = Id.Of(GraphKinds.Property, $"{t.Name}.{name}");
            if (ctx.Props.ContainsKey((t.Name, name))) continue;
            ctx.Parts.Node(pid, GraphKinds.Property, $"{t.Name}.{name}", SourceName, typeName);
            ctx.Parts.Edge(pid, classId, GraphKinds.BelongsTo, SourceName);
            ctx.Props[(t.Name, name)] = (pid, typeName);
            (ctx.PropsByName.TryGetValue(name, out var l) ? l : ctx.PropsByName[name] = []).Add(pid);

            if (t.Table is not null)
            {
                var col = (Attr(attrs, "Column") is { } ca ? FirstString(ca.ArgumentList?.Arguments) : null) ?? t.ColumnNames.GetValueOrDefault(name);
                var column = col is not null ? SqlSchemaExtractor.Ident(col) : GuessColumn(t.Table, name, ctx.Schema);
                if (column is not null && ctx.Schema.HasColumn(t.Table, column))
                    ctx.Parts.Edge(pid, Id.Column(t.Table, column), GraphKinds.Maps, SourceName);
            }

            foreach (var a in attrs.SelectMany(l => l.Attributes))
            {
                var an = AttrName(a);
                if (!ValidationAttributes.Contains(an) && !an.Contains("Valid", StringComparison.Ordinal)) continue;
                var rid = Id.Rule($"{t.Name}.{name}.{an}");
                ctx.Parts.Node(rid, GraphKinds.Rule, $"{t.Name}.{name}: {an}", SourceName, a.ToString());
                ctx.Parts.Edge(rid, pid, GraphKinds.Validates, SourceName);
                if (NamedString(a, "ErrorMessage") is { } msg) Error(rid, msg, ctx);
            }
        }
    }

    private static string? GuessTable(string type, SqlSchema schema)
    {
        var snake = Snake(type);
        foreach (var c in new[] { snake, snake + "s", snake + "es", snake.TrimEnd('s') })
            if (schema.HasTable(c)) return c;
        return null;
    }

    private static string? GuessColumn(string table, string prop, SqlSchema schema)
    {
        var snake = Snake(prop);
        if (schema.HasColumn(table, snake)) return snake;
        var flat = prop.ToLowerInvariant();
        return schema.HasColumn(table, flat) ? flat : null;
    }

    internal static string Snake(string name) => CamelSplit().Replace(name, "_").ToLowerInvariant();

    // ─────────── 4. corpos: SQL, propriedades usadas, chamadas, erros, rotas ───────────

    private static void Bodies(SyntaxTree tree, Context ctx)
    {
        var model = ctx.Compilation.GetSemanticModel(tree, ignoreAccessibility: true);
        var root = tree.GetRoot();

        // Rotas mínimas: app.MapGet("/fichas/{id}", …) vira a tela "GET /fichas/{id}"
        var routeBodies = new HashSet<SyntaxNode>();
        foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var mapName = MethodName(inv);
            if (mapName is null || !HttpMaps.Contains(mapName) || inv.ArgumentList.Arguments.Count < 2) continue;
            if (FirstString(inv.ArgumentList.Arguments) is not { } route) continue;
            var label = $"{mapName[3..].ToUpperInvariant()} {route}";
            var tid = Id.Of(GraphKinds.Screen, label);
            ctx.Parts.Node(tid, GraphKinds.Screen, label, SourceName, "rota");
            var handler = inv.ArgumentList.Arguments[1].Expression;
            if (handler is AnonymousFunctionExpressionSyntax lambda)
            {
                routeBodies.Add(lambda);
                Analyze(tid, lambda, model, ctx, skip: null);
            }
            else if (Target(handler, model, ctx) is { } target) ctx.Parts.Edge(tid, target, GraphKinds.Calls, SourceName);
        }

        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (!ctx.Types.TryGetValue(type.Identifier.ValueText, out var info) || info.Syntax != type) continue;
            foreach (var member in type.Members)
            {
                var (owner, body) = member switch
                {
                    MethodDeclarationSyntax m => (ctx.Methods.GetValueOrDefault((info.Name, m.Identifier.ValueText)), (SyntaxNode?)m),
                    // Construtor: num validador, é onde ficam os RuleFor; nos outros, conta para a própria classe
                    ConstructorDeclarationSyntax c => (info.Role == "regra" ? null : Id.Of(GraphKinds.Class, info.Name), c),
                    _ => (null, null),
                };
                if (body is null) continue;
                if (info.Role == "regra" && info.Entity is not null) FluentRules(info, body, ctx);
                if (owner is not null) Analyze(owner, body, model, ctx, routeBodies);
            }
        }
    }

    private static void Analyze(string owner, SyntaxNode body, SemanticModel model, Context ctx, HashSet<SyntaxNode>? skip)
    {
        bool Skipped(SyntaxNode n) => skip is not null && n.AncestorsAndSelf().Any(skip.Contains) && !skip.Contains(body);
        var consumed = new HashSet<SyntaxNode>();

        foreach (var node in body.DescendantNodes())
        {
            if (Skipped(node)) continue;
            switch (node)
            {
                // SQL em string (inteira, concatenada com + ou interpolada)
                case BinaryExpressionSyntax bin when bin.IsKind(SyntaxKind.AddExpression) && bin.Parent is not BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression }:
                    if (StringOf(bin, consumed) is { } joined && SqlReferences.LooksLikeSql(joined))
                        SqlReferences.Link(owner, joined, ctx.Schema, ctx.Parts, SourceName);
                    break;
                case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression) && !consumed.Contains(lit):
                    if (SqlReferences.LooksLikeSql(lit.Token.ValueText)) SqlReferences.Link(owner, lit.Token.ValueText, ctx.Schema, ctx.Parts, SourceName);
                    break;
                case InterpolatedStringExpressionSyntax interp when !consumed.Contains(interp):
                    var text = Interpolated(interp);
                    if (SqlReferences.LooksLikeSql(text)) SqlReferences.Link(owner, text, ctx.Schema, ctx.Parts, SourceName);
                    break;

                // Propriedade usada (lida ou gravada)
                case IdentifierNameSyntax id when !IsInvocationTarget(id):
                    if (PropertyId(id, model, ctx) is { } pid)
                        ctx.Parts.Edge(owner, pid, IsWrite(id) ? GraphKinds.Writes : GraphKinds.Uses, SourceName);
                    break;

                // Chamada a método do próprio código
                case InvocationExpressionSyntax inv:
                    if (Target(inv.Expression, model, ctx) is { } target) ctx.Parts.Edge(owner, target, GraphKinds.Calls, SourceName);
                    if (MethodName(inv) == "AddModelError" && LastString(inv.ArgumentList.Arguments) is { } me) Error(owner, me, ctx);
                    break;

                // throw new Exception("mensagem") e new ValidationResult("mensagem")
                case ThrowStatementSyntax { Expression: BaseObjectCreationExpressionSyntax ex }:
                    if (FirstString(ex.ArgumentList?.Arguments) is { } tm) Error(owner, tm, ctx);
                    break;
                case ThrowExpressionSyntax { Expression: BaseObjectCreationExpressionSyntax tx }:
                    if (FirstString(tx.ArgumentList?.Arguments) is { } xm) Error(owner, xm, ctx);
                    break;
                case ObjectCreationExpressionSyntax { Type: var t } oc when SimpleTypeName(t) == "ValidationResult":
                    if (FirstString(oc.ArgumentList?.Arguments) is { } vm) Error(owner, vm, ctx);
                    break;
            }
        }
    }

    /// <summary>RuleFor(x => x.Prop)…WithMessage("…"): uma regra por propriedade, mensagens ligadas à regra.</summary>
    private static void FluentRules(TypeInfo validator, SyntaxNode body, Context ctx)
    {
        foreach (var inv in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (MethodName(inv) is not ("RuleFor" or "RuleForEach")) continue;
            if (LambdaMember(inv.ArgumentList.Arguments.FirstOrDefault()?.Expression) is not { } prop) continue;
            var rid = Id.Rule($"{validator.Name}.{prop}");
            ctx.Parts.Node(rid, GraphKinds.Rule, $"{validator.Name}.{prop}", SourceName, "FluentValidation");
            ctx.Parts.Edge(rid, Id.Of(GraphKinds.Class, validator.Name), GraphKinds.BelongsTo, SourceName);
            if (ctx.Props.TryGetValue((validator.Entity!, prop), out var p)) ctx.Parts.Edge(rid, p.Id, GraphKinds.Validates, SourceName);
            // Sobe pela cadeia .NotEmpty().LessThan(…).WithMessage("…")
            for (var n = inv.Parent; n is MemberAccessExpressionSyntax or InvocationExpressionSyntax; n = n.Parent)
                if (n is InvocationExpressionSyntax up && MethodName(up) == "WithMessage" && FirstString(up.ArgumentList.Arguments) is { } msg)
                    Error(rid, msg, ctx);
        }
    }

    // Mensagem de erro: o texto é o nome (é o que o usuário vê na tela e procura)
    private static void Error(string owner, string message, Context ctx)
    {
        var text = message.Trim();
        if (text.Length == 0) return;
        if (text.Length > 160) text = text[..157] + "…";
        var eid = Id.Of(GraphKinds.Error, $"{owner}:{text}");
        ctx.Parts.Node(eid, GraphKinds.Error, text, SourceName);
        ctx.Parts.Edge(eid, owner, GraphKinds.RaisedBy, SourceName);
    }

    private static string? PropertyId(IdentifierNameSyntax id, SemanticModel model, Context ctx)
    {
        var info = model.GetSymbolInfo(id);
        var symbol = info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
        if (symbol is IPropertySymbol { ContainingType: { } ct } p && ctx.Props.TryGetValue((ct.Name, p.Name), out var hit)) return hit.Id;
        if (symbol is IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { } rt } } prm
            && id.Parent is not ArgumentSyntax && ctx.Props.TryGetValue((rt.Name, prm.Name), out var rp)) return rp.Id;
        if (symbol is not null) return null;   // resolveu para outra coisa (variável, campo, tipo de fora)
        // Plano B (tipo não resolvido, ex.: "var f = await db.Fichas.FindAsync(id)"): só "x.Nome" e só nome único
        if (id.Parent is not MemberAccessExpressionSyntax ma || ma.Name != id) return null;
        return ctx.PropsByName.TryGetValue(id.Identifier.ValueText, out var list) && list.Count == 1 ? list[0] : null;
    }

    private static string? Target(ExpressionSyntax expr, SemanticModel model, Context ctx)
    {
        var info = model.GetSymbolInfo(expr);
        var symbol = info.Symbol ?? (info.CandidateSymbols.Length > 0 ? info.CandidateSymbols[0] : null);
        if (symbol is IMethodSymbol m)
        {
            var original = m.ReducedFrom ?? m;
            return ctx.Methods.GetValueOrDefault((original.ContainingType.Name, original.Name));
        }
        if (symbol is not null) return null;
        var name = expr switch
        {
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
            IdentifierNameSyntax i => i.Identifier.ValueText,
            GenericNameSyntax g => g.Identifier.ValueText,
            _ => null,
        };
        return name is not null && ctx.MethodsByName.TryGetValue(name, out var list) && list.Count == 1 ? list[0] : null;
    }

    private static bool IsInvocationTarget(IdentifierNameSyntax id) =>
        id.Parent is InvocationExpressionSyntax inv && inv.Expression == id
        || id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id && ma.Parent is InvocationExpressionSyntax inv2 && inv2.Expression == ma;

    private static bool IsWrite(IdentifierNameSyntax id)
    {
        SyntaxNode n = id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id ? ma : id;
        return n.Parent is AssignmentExpressionSyntax a && a.Left == n;
    }

    // ─────────── texto e sintaxe ───────────

    private static string? StringOf(BinaryExpressionSyntax bin, HashSet<SyntaxNode> consumed)
    {
        var sb = new StringBuilder();
        var leaves = new List<SyntaxNode>();
        bool Walk(ExpressionSyntax e)
        {
            switch (e)
            {
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AddExpression):
                    return Walk(b.Left) & Walk(b.Right);
                case LiteralExpressionSyntax l when l.IsKind(SyntaxKind.StringLiteralExpression):
                    sb.Append(l.Token.ValueText).Append(' '); leaves.Add(l); return true;
                case InterpolatedStringExpressionSyntax i:
                    sb.Append(Interpolated(i)).Append(' '); leaves.Add(i); return true;
                case ParenthesizedExpressionSyntax p:
                    return Walk(p.Expression);
                default:
                    sb.Append(" ? "); return true;   // variável no meio do SQL: vira um parâmetro qualquer
            }
        }
        Walk(bin);
        if (leaves.Count == 0) return null;
        foreach (var l in leaves) consumed.Add(l);
        return sb.ToString();
    }

    private static string Interpolated(InterpolatedStringExpressionSyntax s) =>
        string.Concat(s.Contents.Select(c => c is InterpolatedStringTextSyntax t ? t.TextToken.ValueText : " ? "));

    private static string? MethodName(InvocationExpressionSyntax inv) => inv.Expression switch
    {
        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
        IdentifierNameSyntax i => i.Identifier.ValueText,
        GenericNameSyntax g => g.Identifier.ValueText,
        _ => null,
    };

    private static string? LambdaMember(ExpressionSyntax? e) => e switch
    {
        SimpleLambdaExpressionSyntax { Body: MemberAccessExpressionSyntax ma } => ma.Name.Identifier.ValueText,
        ParenthesizedLambdaExpressionSyntax { Body: MemberAccessExpressionSyntax ma } => ma.Name.Identifier.ValueText,
        _ => null,
    };

    private static string? FirstString(SeparatedSyntaxList<ArgumentSyntax>? args) =>
        args?.Where(a => a.NameColon is null).Select(a => StringValue(a.Expression)).FirstOrDefault(s => s is not null);

    private static string? FirstString(SeparatedSyntaxList<AttributeArgumentSyntax>? args) =>
        args?.Where(a => a.NameEquals is null && a.NameColon is null).Select(a => StringValue(a.Expression)).FirstOrDefault(s => s is not null);

    private static string? LastString(SeparatedSyntaxList<ArgumentSyntax> args) =>
        args.Select(a => StringValue(a.Expression)).LastOrDefault(s => s is not null);

    private static string? NamedString(AttributeSyntax a, string name) =>
        a.ArgumentList?.Arguments.Where(x => x.NameEquals?.Name.Identifier.ValueText == name).Select(x => StringValue(x.Expression)).FirstOrDefault();

    private static string? StringValue(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.StringLiteralExpression) => l.Token.ValueText,
        InterpolatedStringExpressionSyntax i => Interpolated(i),
        _ => null,
    };

    private static AttributeSyntax? Attr(SyntaxList<AttributeListSyntax> lists, string name) =>
        lists.SelectMany(l => l.Attributes).FirstOrDefault(a => AttrName(a) == name);

    private static string AttrName(AttributeSyntax a)
    {
        var n = a.Name switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            SimpleNameSyntax s => s.Identifier.ValueText,
            _ => a.Name.ToString(),
        };
        return n.EndsWith("Attribute", StringComparison.Ordinal) ? n[..^"Attribute".Length] : n;
    }

    private static HashSet<string> BaseNames(TypeDeclarationSyntax t) =>
        t.BaseList?.Types.Select(b => b.Type switch
        {
            GenericNameSyntax g => g.Identifier.ValueText,
            QualifiedNameSyntax { Right: var r } => r.Identifier.ValueText,
            SimpleNameSyntax s => s.Identifier.ValueText,
            var other => other.ToString(),
        }).ToHashSet(StringComparer.Ordinal) ?? [];

    private static string? GenericArg(TypeDeclarationSyntax t, string generic) =>
        t.BaseList?.Types.Select(b => b.Type is QualifiedNameSyntax q ? q.Right : b.Type)
            .OfType<GenericNameSyntax>().Where(g => g.Identifier.ValueText == generic)
            .Select(g => g.TypeArgumentList.Arguments.FirstOrDefault()).OfType<TypeSyntax>().Select(SimpleTypeName).FirstOrDefault();

    internal static string SimpleTypeName(TypeSyntax t) => t switch
    {
        NullableTypeSyntax n => SimpleTypeName(n.ElementType),
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        GenericNameSyntax g when g.TypeArgumentList.Arguments.Count == 1 => SimpleTypeName(g.TypeArgumentList.Arguments[0]),   // List<Ficha> → Ficha
        SimpleNameSyntax s => s.Identifier.ValueText,
        ArrayTypeSyntax a => SimpleTypeName(a.ElementType),
        _ => t.ToString(),
    };

    private static IEnumerable<MetadataReference> CoreReferences()
    {
        // Só o básico do .NET (string, int, Task): o resto vem do próprio código lido
        var core = typeof(object).Assembly.Location;
        if (string.IsNullOrEmpty(core)) yield break;
        yield return MetadataReference.CreateFromFile(core);
        var dir = Path.GetDirectoryName(core)!;
        foreach (var name in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Linq.dll" })
            if (File.Exists(Path.Combine(dir, name))) yield return MetadataReference.CreateFromFile(Path.Combine(dir, name));
    }

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex CamelSplit();

    // ─────────── Razor ───────────

    /// <summary>Tipos e propriedades já extraídos, para o Razor resolver "@model Ficha" e asp-for="DataNascimento".</summary>
    internal sealed class RazorIndex
    {
        private readonly Dictionary<(string Type, string Prop), (string Id, string? Type2)> _props = [];
        private readonly Dictionary<string, List<string>> _byName = new(StringComparer.Ordinal);
        private readonly HashSet<string> _types = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _methodsOfType = new(StringComparer.Ordinal);

        public RazorIndex(GraphParts parts)
        {
            foreach (var n in parts.Nodes)
            {
                if (n.Kind == GraphKinds.Class) _types.Add(n.Name);
                if (n.Kind != GraphKinds.Property) continue;
                var dot = n.Name.IndexOf('.');
                if (dot <= 0) continue;
                var (type, prop) = (n.Name[..dot], n.Name[(dot + 1)..]);
                _props[(type, prop)] = (n.Id, n.Detail);
                (_byName.TryGetValue(prop, out var l) ? l : _byName[prop] = []).Add(n.Id);
            }
            foreach (var e in parts.Edges.Where(e => e.Kind == GraphKinds.BelongsTo && e.To.StartsWith(GraphKinds.Class + ":", StringComparison.Ordinal)))
            {
                var type = e.To[(GraphKinds.Class.Length + 1)..];
                if (e.From.StartsWith(GraphKinds.Property + ":", StringComparison.Ordinal)) continue;
                (_methodsOfType.TryGetValue(type, out var l) ? l : _methodsOfType[type] = []).Add(e.From);
            }
        }

        public bool HasType(string t) => _types.Contains(t);
        public IReadOnlyList<string> MembersOf(string type) => _methodsOfType.GetValueOrDefault(type) ?? [];

        /// <summary>"Ficha.Unidade.Nome" a partir do tipo do @model: segue o tipo de cada propriedade.</summary>
        public IEnumerable<string> Chain(string? modelType, string path)
        {
            var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
            var type = modelType;
            var found = new List<string>();
            foreach (var s in segments)
            {
                if (type is not null && _props.TryGetValue((type, s), out var p)) { found.Add(p.Id); type = p.Type2; continue; }
                type = null;
                // Sem tipo conhecido: só nome único
                if (_byName.TryGetValue(s, out var list) && list.Count == 1) found.Add(list[0]);
            }
            return found;
        }
    }
}
