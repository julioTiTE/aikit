namespace AiKit.Agents.Framework;

/// <summary>
/// Um fluxo de várias etapas em sequência, com pausas para o operador aprovar. Cada pausa grava um checkpoint em disco:
/// o fluxo pode esperar horas e continua de onde parou mesmo depois de o sistema reiniciar.
/// <code>
/// var fluxo = new AgentFlow("retorno_com_aviso", "Agenda um retorno e avisa a unidade.")
///     .Step("conferir", async (dados, ct) => dados["unidade_ok"] = "sim")
///     .Approval("agendar", d => $"Agendar retorno da ficha {d["ficha"]} em {d["data"]}")
///     .Step("agendar", async (dados, ct) => { /* altera dados do sistema */ })
///     .Approval("avisar", d => $"Avisar a {d["unidade"]}")
///     .Step("avisar", async (dados, ct) => { /* envia o aviso */ });
/// </code>
/// Os dados do fluxo são texto (chave → valor) e vão para o checkpoint: nada de segredo; dado pessoal só o necessário,
/// e ele some quando o fluxo termina, é recusado ou vence.
/// </summary>
public sealed class AgentFlow(string name, string description)
{
    public string Name { get; } = Valid(name);
    public string Description { get; } = description;
    internal List<FlowStage> Stages { get; } = [];
    /// <summary>Dados que o operador precisa informar ao iniciar (o fluxo recusa começar sem eles).</summary>
    public IReadOnlyList<string> Inputs { get; private set; } = [];

    public AgentFlow Requires(params string[] inputs) { Inputs = inputs; return this; }

    /// <summary>Etapa automática. Lê e escreve nos dados do fluxo. Exceção: o fluxo para com erro (e os dados somem).</summary>
    public AgentFlow Step(string id, Func<IDictionary<string, string>, CancellationToken, Task> run)
    {
        Stages.Add(new FlowStage(Unique(id, FlowStageKind.Step), FlowStageKind.Step, run, null));
        return this;
    }

    /// <summary>Pausa: o fluxo espera o operador aprovar. <paramref name="summary"/> é a frase que ele vê.</summary>
    public AgentFlow Approval(string id, Func<IReadOnlyDictionary<string, string>, string> summary)
    {
        Stages.Add(new FlowStage(Unique(id, FlowStageKind.Approval), FlowStageKind.Approval, null, summary));
        return this;
    }

    // Aprovação e etapa podem ter o mesmo nome ("agendar"): os ids internos levam o tipo. Repetir no mesmo tipo, não.
    private string Unique(string id, FlowStageKind kind)
    {
        Valid(id);
        if (Stages.Any(s => s.Id == id && s.Kind == kind)) throw new ArgumentException($"\"{id}\" repetido no fluxo \"{Name}\".");
        return id;
    }

    private static string Valid(string id) =>
        System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-z][a-z0-9_]{0,40}$") ? id
            : throw new ArgumentException($"Nome \"{id}\" inválido: use letras minúsculas, números e _ (ex.: retorno_com_aviso).");
}

internal enum FlowStageKind { Step, Approval }

internal sealed record FlowStage(
    string Id, FlowStageKind Kind,
    Func<IDictionary<string, string>, CancellationToken, Task>? Run,
    Func<IReadOnlyDictionary<string, string>, string>? Summary);

/// <summary>Configuração em "AiKit:Agents:Flows".</summary>
public sealed class AgentFlowOptions
{
    public const string SectionName = "AiKit:Agents:Flows";

    public bool Enabled { get; set; }
    /// <summary>Pasta dos checkpoints (relativa à pasta do sistema). Uma subpasta por fluxo em andamento; some ao terminar.</summary>
    public string Path { get; set; } = "data/aikit-fluxos";
    /// <summary>Quanto tempo uma pausa espera a decisão. Venceu: o fluxo é cancelado e os dados apagados.</summary>
    public int ApprovalHours { get; set; } = 24;
    /// <summary>Tamanho máximo de cada valor informado ao iniciar.</summary>
    public int MaxValueLength { get; set; } = 500;
}

/// <summary>Uma pausa esperando o operador. <see cref="Id"/> é da pausa ("/// <summary>Uma pausa esperando o operador.</summary>lt;fluxo/// <summary>Uma pausa esperando o operador.</summary>gt;-/// <summary>Uma pausa esperando o operador.</summary>lt;etapa/// <summary>Uma pausa esperando o operador.</summary>gt;"): decidir usa este id.</summary>
public sealed record FlowPending(string Id, string Flow, string Step, string Summary, string User, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>
/// Situação depois de iniciar ou decidir: "aguardando" (nova pausa em <see cref="Pending"/>), "concluido",
/// "recusado", "erro" (com a etapa que falhou) ou "invalido" (não existe, de outra pessoa, já decidido ou vencido).
/// </summary>
public sealed record FlowStatus(string Status, string Message, FlowPending? Pending = null, IReadOnlyList<string>? Done = null);

/// <summary>Os fluxos que existem, as pausas esperando este operador e por quantas horas uma pausa espera.</summary>
public sealed record FlowListResponse(IReadOnlyList<FlowInfo> Fluxos, IReadOnlyList<FlowPending> Pendentes, int Horas);

/// <summary>Um fluxo e os dados que ele pede para começar.</summary>
public sealed record FlowInfo(string Name, string Description, IReadOnlyList<string> Inputs);
