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

    public static AgentAction Create(Delegate method, string name, string description, Func<IReadOnlyDictionary<string, string>, string>? describe = null) =>
        new(AIFunctionFactory.Create(method, name, description), describe);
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
