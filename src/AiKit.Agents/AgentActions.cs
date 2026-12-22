using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AiKit.Agents;

/// <summary>
/// Uma ação que ALTERA dados (agendar, gravar, enviar). O agente nunca a executa direto: quando o modelo a chama,
/// vira uma <see cref="PendingAction"/> que o operador aprova ou recusa. Só a aprovação executa a função.
/// <code>
/// AgentAction.Create(AgendarRetorno, "agendar_retorno", "Agenda um retorno na unidade.",
///     a => $"Agendar retorno na {a["unidade"]} em {a["data"]}")
/// </code>
/// </summary>
public sealed class AgentAction(AIFunction function, Func<IReadOnlyDictionary<string, string>, string>? describe = null)
{
    public AIFunction Function { get; } = function;
    public string Name => Function.Name;

    /// <summary>
    /// Argumentos que o operador precisa ter DITO (na conversa) ou que vieram de uma consulta desta execução.
    /// Modelos pequenos "completam" o que falta (uma unidade, um código): com isto, valor inventado não vira proposta,
    /// e o agente pergunta. Ex.: ["ficha", "unidade"].
    /// </summary>
    public IReadOnlyList<string> Grounded { get; init; } = [];
    /// <summary>Argumentos que são datas (AAAA-MM-DD ou DD/MM/AAAA) e não podem estar no passado.</summary>
    public IReadOnlyList<string> FutureDates { get; init; } = [];
    /// <summary>Validação do próprio sistema (ex.: a unidade existe?). Devolve o problema, em português, ou null.</summary>
    public Func<IReadOnlyDictionary<string, string>, string?>? Validate { get; init; }

    /// <summary>
    /// Confere os argumentos ANTES de virar proposta: obrigatórios (do JSON Schema), ditos pelo operador,
    /// datas futuras e a validação do sistema. Devolve os problemas (vazio = pode propor). Público para testes e eval.
    /// </summary>
    /// <param name="said">O que o operador disse nesta conversa + o que as consultas devolveram (nunca o texto da IA).</param>
    public List<string> Check(IReadOnlyDictionary<string, string> args, string said, DateOnly today)
    {
        var problems = new List<string>();
        string? Value(string name) => args.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        string Label(string name) => name.Replace('_', ' ');

        foreach (var name in Required())
            if (Value(name) is null) problems.Add($"faltou informar {Label(name)}");

        var heard = AiKit.Extract.ExtractText.Normalize(said);
        foreach (var name in Grounded)
            if (Value(name) is { } v && !AiKit.Extract.ExtractText.IsAnchored(v, heard))
                problems.Add($"{Label(name)} não foi informado(a) por você (a IA sugeriu \"{v}\")");

        var saidSomeDate = SaysADate(said);
        foreach (var name in FutureDates)
        {
            if (Value(name) is not { } v) continue;
            // a data precisa ter sido dita de algum jeito ("amanhã", "sexta", "dia 15", "10/12"); senão é palpite da IA
            if (!saidSomeDate) { problems.Add($"faltou informar {Label(name)}"); continue; }
            if (!AiKit.Extract.ExtractText.TryDate(v, out var d)) problems.Add($"{Label(name)} \"{v}\" não é uma data válida");
            else if (d < today) problems.Add($"{Label(name)} {d:dd/MM/yyyy} já passou");
        }

        if (problems.Count == 0 && Validate?.Invoke(args) is { Length: > 0 } custom) problems.Add(custom);
        return problems;
    }

    /// <summary>Argumentos ancorados (<see cref="Grounded"/>) que o operador NÃO disse: vieram de uma consulta.</summary>
    public IReadOnlyList<string> NotSaidBy(IReadOnlyDictionary<string, string> args, string operatorSaid)
    {
        var heard = AiKit.Extract.ExtractText.Normalize(operatorSaid);
        return [.. Grounded.Where(n => args.TryGetValue(n, out var v) && !string.IsNullOrWhiteSpace(v)
                                       && !AiKit.Extract.ExtractText.IsAnchored(v.Trim(), heard)).Select(n => n.Replace('_', ' '))];
    }

    private static readonly System.Text.RegularExpressions.Regex DateWords = new(
        @"\b(hoje|amanha|depois de amanha|segunda|terca|quarta|quinta|sexta|sabado|domingo|semana que vem|proxima semana|mes que vem|proximo mes|dia \d{1,2})\b|\d{1,2}/\d{1,2}|\d{4}-\d{2}-\d{2}",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>O operador disse alguma data (absoluta ou relativa)?</summary>
    public static bool SaysADate(string said) => DateWords.IsMatch(AiKit.Extract.ExtractText.Fold(said));

    /// <summary>Parâmetros marcados como obrigatórios no JSON Schema da função.</summary>
    private IEnumerable<string> Required()
    {
        if (Function.JsonSchema.ValueKind != JsonValueKind.Object
            || !Function.JsonSchema.TryGetProperty("required", out var req)
            || req.ValueKind != JsonValueKind.Array) return [];
        return req.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();
    }

    /// <summary>Frase para o operador ("Agendar retorno na UBS X em 10/12"). Sem describe: nome e argumentos.</summary>
    public string Describe(IReadOnlyDictionary<string, string> args)
    {
        if (describe is not null)
        {
            try { return describe(args); }
            catch (KeyNotFoundException) { /* a IA não mandou algum argumento: usa o texto padrão */ }
        }
        return $"{Name}({string.Join(", ", args.Select(kv => $"{kv.Key}: {kv.Value}"))})";
    }

    public static AgentAction Create(
        Delegate method, string name, string description,
        Func<IReadOnlyDictionary<string, string>, string>? describe = null,
        IEnumerable<string>? grounded = null,
        IEnumerable<string>? futureDates = null,
        Func<IReadOnlyDictionary<string, string>, string?>? validate = null) =>
        new(AIFunctionFactory.Create(method, name, description), describe)
        {
            Grounded = grounded?.ToList() ?? new List<string>(),
            FutureDates = futureDates?.ToList() ?? new List<string>(),
            Validate = validate,
        };
}

/// <summary>Conjunto de ações de um sistema (registrado com AddAiKitAgentActions).</summary>
public interface IAgentActionSet
{
    IEnumerable<AgentAction> Actions { get; }
}

internal sealed class StaticActionSet(IReadOnlyList<AgentAction> actions) : IAgentActionSet
{
    public IEnumerable<AgentAction> Actions => actions;
}

/// <summary>Ação proposta pelo agente, esperando o operador. De uso único, ligada a quem pediu e com prazo.</summary>
public sealed record PendingAction(
    string Id, string Action, string Summary, IReadOnlyDictionary<string, JsonElement> Arguments,
    string User, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt)
{
    public static string NewId() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_');

    /// <summary>Os argumentos como texto (para descrever e mostrar). Nunca vão para o log.</summary>
    public static Dictionary<string, string> AsText(IReadOnlyDictionary<string, JsonElement> args) =>
        args.ToDictionary(kv => kv.Key, kv => kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString() ?? "" : kv.Value.GetRawText(), StringComparer.OrdinalIgnoreCase);
}

/// <summary>Onde as propostas esperam a decisão. Padrão: memória do servidor (troque por banco se tiver várias instâncias).</summary>
public interface IApprovalStore
{
    void Save(PendingAction action);
    /// <summary>Tira a proposta para executar (uso único). null = não existe, é de outro usuário ou venceu.</summary>
    PendingAction? Take(string id, string user, DateTimeOffset now);
    IReadOnlyList<PendingAction> List(string user, DateTimeOffset now);
}

public sealed class InMemoryApprovalStore : IApprovalStore
{
    private readonly ConcurrentDictionary<string, PendingAction> _items = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public void Save(PendingAction action)
    {
        Sweep(action.CreatedAt);
        _items[action.Id] = action;
    }

    public PendingAction? Take(string id, string user, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!_items.TryGetValue(id, out var a)) return null;
            if (!string.Equals(a.User, user, StringComparison.Ordinal)) return null;   // de outra pessoa: nem confirma que existe
            _items.TryRemove(id, out _);
            return a.ExpiresAt > now ? a : null;                                         // venceu: some do mesmo jeito
        }
    }

    public IReadOnlyList<PendingAction> List(string user, DateTimeOffset now)
    {
        Sweep(now);
        return _items.Values.Where(a => a.User == user).OrderBy(a => a.CreatedAt).ToList();
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var (id, a) in _items)
            if (a.ExpiresAt <= now) _items.TryRemove(id, out _);
    }
}
