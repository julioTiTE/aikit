using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiKit.Core.Pii;

namespace AiKit.Agents;

/// <summary>
/// Memória de longo prazo do agente ("AiKit:Agents:Memory"): preferências e fatos de trabalho que o OPERADOR pediu
/// para lembrar entre conversas ("lembre que minha unidade é a UBS Jardim"). Desligada por padrão.
/// <list type="bullet">
/// <item><b>Quem decide é o operador, não a IA:</b> só grava o que ele pediu com "lembre que…"; a IA não escreve na memória
/// (um texto vindo de uma consulta não consegue "plantar" uma instrução que dura para sempre).</item>
/// <item><b>LGPD:</b> recusa texto com dado pessoal (CPF, CNS, telefone, e-mail, CEP), tem prazo, e o operador vê e apaga
/// (direito ao esquecimento: na tela, por "esqueça tudo" ou pela API). Nunca dado de paciente.</item>
/// </list>
/// </summary>
public sealed class AgentMemoryOptions
{
    public bool Enabled { get; set; }
    /// <summary>"Memoria" (some ao reiniciar) ou "Arquivo" (JSON em <see cref="Path"/>). Com AddAiKitAgentsPostgres: PostgreSQL.</summary>
    public string Store { get; set; } = "Memoria";
    /// <summary>Arquivo do store "Arquivo" (relativo à pasta do sistema).</summary>
    public string Path { get; set; } = "data/aikit-memoria.json";
    /// <summary>Por quantos dias uma lembrança vale. Depois some sozinha.</summary>
    public int Days { get; set; } = 90;
    /// <summary>Máximo de lembranças por operador (todas vão para as instruções do modelo: precisa ser pouco).</summary>
    public int MaxItems { get; set; } = 20;
    public int MaxLength { get; set; } = 300;
}

/// <summary>Uma lembrança: o texto exato que o operador pediu para guardar.</summary>
public sealed record AgentMemoryItem(string Id, string User, string Text, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>Onde as lembranças ficam. As vencidas não aparecem e são apagadas ao gravar ou listar.</summary>
public interface IAgentMemory
{
    IReadOnlyList<AgentMemoryItem> List(string user, DateTimeOffset now);
    void Save(AgentMemoryItem item);
    /// <summary>Apaga uma lembrança do próprio operador. false = não existe ou é de outra pessoa.</summary>
    bool Forget(string user, string id);
    /// <summary>Apaga todas as lembranças do operador (direito ao esquecimento). Devolve quantas eram.</summary>
    int ForgetAll(string user);
}

public sealed class InMemoryAgentMemory : IAgentMemory
{
    private readonly ConcurrentDictionary<string, AgentMemoryItem> _items = new(StringComparer.Ordinal);

    public IReadOnlyList<AgentMemoryItem> List(string user, DateTimeOffset now)
    {
        foreach (var (id, m) in _items) if (m.ExpiresAt <= now) _items.TryRemove(id, out _);
        return _items.Values.Where(m => m.User == user).OrderBy(m => m.CreatedAt).ToList();
    }

    public void Save(AgentMemoryItem item) => _items[item.Id] = item;

    public bool Forget(string user, string id) =>
        _items.TryGetValue(id, out var m) && m.User == user && _items.TryRemove(id, out _);

    public int ForgetAll(string user)
    {
        var n = 0;
        foreach (var (id, m) in _items) if (m.User == user && _items.TryRemove(id, out _)) n++;
        return n;
    }
}

/// <summary>
/// Lembranças num arquivo JSON (modo escritório: sem banco, sobrevive a reinício). Uma instância só: com várias
/// réplicas, use AddAiKitAgentsPostgres. O arquivo tem o que o operador ditou: fica fora do Git (pasta data/).
/// </summary>
public sealed class FileAgentMemory : IAgentMemory
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly object _lock = new();
    private List<AgentMemoryItem> _items;

    public FileAgentMemory(string path)
    {
        _path = path;
        _items = File.Exists(path) ? JsonSerializer.Deserialize<List<AgentMemoryItem>>(File.ReadAllText(path), Json) ?? [] : [];
    }

    public IReadOnlyList<AgentMemoryItem> List(string user, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_items.RemoveAll(m => m.ExpiresAt <= now) > 0) Write();
            return _items.Where(m => m.User == user).OrderBy(m => m.CreatedAt).ToList();
        }
    }

    public void Save(AgentMemoryItem item)
    {
        lock (_lock)
        {
            _items.RemoveAll(m => m.Id == item.Id || m.ExpiresAt <= item.CreatedAt);
            _items.Add(item);
            Write();
        }
    }

    public bool Forget(string user, string id)
    {
        lock (_lock)
        {
            if (_items.RemoveAll(m => m.Id == id && m.User == user) == 0) return false;
            Write();
            return true;
        }
    }

    public int ForgetAll(string user)
    {
        lock (_lock)
        {
            var n = _items.RemoveAll(m => m.User == user);
            if (n > 0) Write();
            return n;
        }
    }

    // Grava num temporário e troca: queda no meio não deixa o arquivo pela metade
    private void Write()
    {
        if (System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path)) is { } dir) Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_items, Json));
        File.Move(tmp, _path, overwrite: true);
    }
}

/// <summary>O que o operador pediu à memória, reconhecido pelo CÓDIGO (sem modelo): previsível e sem invenção.</summary>
public sealed record AgentMemoryCommand(string Kind, string? Text)
{
    public const string Remember = "lembrar";
    public const string Show = "consultar";
    public const string ForgetEverything = "esquecer_tudo";
}

public static partial class AgentMemoryCommands
{
    // "lembre que…", "lembre-se de que…", "guarde que…", "anote que…", "memorize que…". Precisa do "que":
    // "lembre de me avisar" é pedido de lembrete, não de memória.
    [GeneratedRegex(@"^\s*(?:por\s+favor[\s,]+)?(?:lembre(?:-se)?(?:\s+de)?|guarde|anote|memorize)\s+que\s+(?<t>.+?)[\s.!]*$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RememberRx();

    [GeneratedRegex(@"^(?:o\s+)?que\s+(?:voce|vc)\s+(?:lembra|sabe|guardou|anotou)\s+(?:de|sobre)\s+mim\b", RegexOptions.IgnoreCase)]
    private static partial Regex ShowRx();

    [GeneratedRegex(@"^(?:por\s+favor[\s,]+)?(?:esqueca|apague|limpe)\s+(?:tudo|a\s+(?:sua\s+)?memoria)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ForgetRx();

    /// <summary>null = não é um pedido de memória (segue para o modelo).</summary>
    public static AgentMemoryCommand? Parse(string message)
    {
        if (RememberRx().Match(message) is { Success: true } m)
            return new(AgentMemoryCommand.Remember, Regex.Replace(m.Groups["t"].Value, @"\s+", " ").Trim());
        var folded = AiKit.Extract.ExtractText.Fold(message).Trim();
        if (ShowRx().IsMatch(folded)) return new(AgentMemoryCommand.Show, null);
        if (ForgetRx().IsMatch(folded)) return new(AgentMemoryCommand.ForgetEverything, null);
        return null;
    }

    /// <summary>Executa o pedido e devolve a resposta ao operador. Nunca registra o texto em log.</summary>
    public static (string Reply, bool Ok) Execute(AgentMemoryCommand cmd, string user, IAgentMemory memory, AgentMemoryOptions o, IPiiRedactor pii, DateTimeOffset now)
    {
        switch (cmd.Kind)
        {
            case AgentMemoryCommand.Show:
                var items = memory.List(user, now);
                return (items.Count == 0
                    ? "Não tenho nada anotado sobre você. Para guardar, diga \"lembre que …\"."
                    : "Anotei isto a seu pedido:\n" + string.Join("\n", items.Select(i => $"- {i.Text} (até {i.ExpiresAt:dd/MM/yyyy})")) +
                      "\nPara apagar: \"esqueça tudo\" ou o botão em Memória.", true);

            case AgentMemoryCommand.ForgetEverything:
                var n = memory.ForgetAll(user);
                return (n == 0 ? "Eu não tinha nada anotado sobre você." : $"Pronto: apaguei tudo o que eu sabia sobre você ({n} lembrança(s)).", true);

            default:
                var text = cmd.Text ?? "";
                if (text.Length < 3) return ("O que devo lembrar? Diga, por exemplo: \"lembre que minha unidade é a UBS Jardim\".", false);
                if (text.Length > o.MaxLength) return ($"É longo demais para lembrar (máximo {o.MaxLength} caracteres). Resuma em uma frase.", false);
                var session = pii.CreateSession();
                session.Redact(text);
                if (session.HasPii)
                    return ($"Não guardei: parece ter dado pessoal ({string.Join(", ", session.DetectedTypes)}). A memória é para " +
                            "preferências e fatos de trabalho, nunca para dados de paciente.", false);
                var current = memory.List(user, now);
                if (current.Any(i => string.Equals(i.Text, text, StringComparison.OrdinalIgnoreCase)))
                    return ("Isso eu já tinha anotado.", true);
                if (current.Count >= o.MaxItems)
                    return ($"Sua memória está cheia ({o.MaxItems} lembranças). Apague alguma em Memória ou diga \"esqueça tudo\".", false);
                memory.Save(new AgentMemoryItem(PendingAction.NewId(), user, text, now, now.AddDays(o.Days)));
                return ($"Anotado: \"{text}\". Vale por {o.Days} dias; veja ou apague em Memória.", true);
        }
    }
}
