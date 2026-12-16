using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AiKit.Core;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.Agents.Framework;

/// <summary>Mensagem que anda entre as etapas (e vai para o checkpoint).</summary>
public sealed record FlowState(string Flow, string User, Dictionary<string, string> Data, List<string> Done);

/// <summary>O que a pausa pede ao operador (sai do workflow pelo RequestPort).</summary>
public sealed record FlowApprovalRequest(string Step, string Summary);

/// <summary>A resposta do operador (entra no workflow pelo RequestPort).</summary>
public sealed record FlowDecision(bool Approved, string User);

/// <summary>
/// Roda os <see cref="AgentFlow"/> no Microsoft Agent Framework (Workflows):
/// <list type="bullet">
/// <item>cada etapa vira um <b>executor</b>; cada aprovação vira um <b>RequestPort</b> (o workflow para e emite um pedido
/// externo); as ligações entre eles são as <b>edges</b> do grafo;</item>
/// <item>a cada passo o framework grava um <b>checkpoint</b> (JSON em disco, uma pasta por fluxo em andamento);</item>
/// <item>na decisão, o fluxo é <b>retomado do último checkpoint</b>: funciona mesmo que o sistema tenha reiniciado.</item>
/// </list>
/// Uma instância só (os checkpoints ficam no disco local). Pasta compartilhada entre réplicas: só com disco de rede.
/// </summary>
public sealed class AgentFlowHost
{
    private const string Scope = "aikit";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, AgentFlow> _flows;
    private readonly AgentFlowOptions _o;
    private readonly ILogger<AgentFlowHost> _log;
    private readonly TimeProvider _clock;

    public AgentFlowHost(IEnumerable<AgentFlow> flows, IOptions<AgentFlowOptions> options, ILogger<AgentFlowHost> log,
        TimeProvider? clock = null, IHostEnvironment? env = null)
    {
        _flows = flows.ToDictionary(f => f.Name, StringComparer.Ordinal);
        _o = options.Value;
        _log = log;
        _clock = clock ?? TimeProvider.System;
        var root = env?.ContentRootPath ?? AppContext.BaseDirectory;
        Root = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(_o.Path) ? _o.Path : System.IO.Path.Combine(root, _o.Path));
    }

    /// <summary>Pasta dos checkpoints.</summary>
    public string Root { get; }

    public IReadOnlyCollection<AgentFlow> Flows => _flows.Values;

    /// <summary>Inicia um fluxo. Roda as etapas até a primeira pausa (ou até o fim).</summary>
    public async Task<FlowStatus> StartAsync(string flow, string user, IReadOnlyDictionary<string, string> input, CancellationToken ct = default)
    {
        Sweep();
        if (!_flows.TryGetValue(flow, out var f)) return new("invalido", $"Fluxo \"{flow}\" não existe.");
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in input)
        {
            if (string.IsNullOrWhiteSpace(v)) continue;
            if (v.Length > _o.MaxValueLength) return new("invalido", $"\"{k}\" passou de {_o.MaxValueLength} caracteres.");
            data[k] = v.Trim();
        }
        if (f.Inputs.Where(i => !data.ContainsKey(i)).ToList() is { Count: > 0 } missing)
            return new("invalido", "Faltou informar: " + string.Join(", ", missing) + ".");

        var id = NewId();
        using var span = AiKitTelemetry.Start("aikit.workflow.start");
        span?.SetTag("aikit.workflow", f.Name);
        var exec = new Execution();
        var store = Store(id);
        try
        {
            var cm = CheckpointManager.CreateJson(store, Json);
            await using var run = await InProcessExecution.RunAsync(Build(f, exec), new FlowState(f.Name, user, data, []), cm, id, ct);
            return await AfterAsync(f, id, user, run, exec, answered: null);
        }
        finally { store.Dispose(); CleanupIfDone(id); }
    }

    /// <summary>Pausas esperando este operador (as vencidas são canceladas antes).</summary>
    public IReadOnlyList<FlowPending> Pending(string user)
    {
        Sweep();
        return AllPending().Where(p => p.User == user).OrderBy(p => p.CreatedAt).ToList();
    }

    /// <summary>
    /// O operador decidiu uma pausa. Uso único: a primeira decisão vale; a segunda (outra aba, clique duplo) recebe
    /// "invalido". Só quem iniciou decide. Retoma do checkpoint e roda até a próxima pausa ou o fim.
    /// </summary>
    public async Task<FlowStatus> DecideAsync(string pauseId, string user, bool approve, CancellationToken ct = default)
    {
        Sweep();
        // O id é da PAUSA ("<fluxo>-<etapa>"), não do fluxo: um clique duplo não aprova a pausa seguinte sem ser vista
        var cut = pauseId.IndexOf('-');
        // O texto do usuário nunca entra num caminho: valida o formato e usa o nome da pasta como está no disco
        if (FindDir(cut > 0 ? pauseId[..cut] : pauseId) is not { } dir || !File.Exists(System.IO.Path.Combine(dir, "pendente.json")))
            return new("invalido", "Pausa não encontrada, já decidida ou vencida.");
        var id = System.IO.Path.GetFileName(dir);
        var pending = Read(System.IO.Path.Combine(dir, "pendente.json"));
        if (pending is null || pending.User != user || pending.Id != pauseId) return new("invalido", "Pausa não encontrada, já decidida ou vencida.");
        // Uso único também entre requisições ao mesmo tempo: só um consegue "pegar" o arquivo
        var taken = System.IO.Path.Combine(dir, "decidindo.json");
        try { File.Move(System.IO.Path.Combine(dir, "pendente.json"), taken); }
        catch (IOException) { return new("invalido", "Pausa não encontrada, já decidida ou vencida."); }
        if (pending.ExpiresAt <= _clock.GetUtcNow()) { Delete(id); return new("invalido", "Pausa vencida: o fluxo foi cancelado."); }
        if (!_flows.TryGetValue(pending.Flow, out var f)) { Delete(id); return new("invalido", "Este fluxo não está mais disponível."); }

        using var span = AiKitTelemetry.Start("aikit.workflow.decide");
        span?.SetTag("aikit.workflow", f.Name);
        Count(f.Name, pending.Step, approve ? "aprovada" : "recusada");
        var exec = new Execution();
        var store = Store(id);
        try
        {
            var cm = CheckpointManager.CreateJson(store, Json);
            var checkpoint = await cm.GetLatestCheckpointAsync(id, ct);
            await using var run = await InProcessExecution.ResumeAsync(Build(f, exec), checkpoint, cm, ct);
            var request = Requests(run).LastOrDefault();
            if (request is null) { exec.Error = pending.Step; return await AfterAsync(f, id, user, run, exec, null); }
            await run.ResumeAsync([request.CreateResponse(new FlowDecision(approve, user))], ct);
            return await AfterAsync(f, id, user, run, exec, answered: request.RequestId);
        }
        finally { store.Dispose(); CleanupIfDone(id); }
    }

    /// <summary>Depois de rodar: nova pausa (grava pendente.json), fim, recusa ou erro.</summary>
    private async Task<FlowStatus> AfterAsync(AgentFlow f, string id, string user, Run run, Execution exec, string? answered)
    {
        var done = exec.State?.Done ?? [];
        if (exec.Error is { } failed)
        {
            exec.Finished = true;
            Count(f.Name, failed, "erro");
            _log.LogWarning("Fluxo {Flow}: etapa {Step} falhou; fluxo encerrado", f.Name, failed);
            return new("erro", $"A etapa \"{failed}\" falhou. O fluxo foi encerrado; confira no sistema o que já foi feito.", null, done);
        }
        if (exec.Rejected is { } rejected)
        {
            exec.Finished = true;
            _log.LogInformation("Fluxo {Flow}: {User} recusou {Step}", f.Name, user, rejected);
            return new("recusado", "Recusado. O fluxo parou aqui; nada mais foi feito.", null, done);
        }
        if (exec.Completed)
        {
            exec.Finished = true;
            Count(f.Name, "fim", "ok");
            _log.LogInformation("Fluxo {Flow}: concluído ({Steps} etapa(s))", f.Name, done.Count);
            return new("concluido", "Fluxo concluído.", null, done);
        }

        var request = Requests(run).LastOrDefault(r => r.RequestId != answered);
        if (request is not null && request.TryGetDataAs<FlowApprovalRequest>(out var ask) && ask is not null)
        {
            var now = _clock.GetUtcNow();
            var p = new FlowPending($"{id}-{ask.Step}", f.Name, ask.Step, ask.Summary, user, now, now.AddHours(_o.ApprovalHours));
            await File.WriteAllTextAsync(System.IO.Path.Combine(Dir(id), "pendente.json"), JsonSerializer.Serialize(p, Json));
            var taken = System.IO.Path.Combine(Dir(id), "decidindo.json");
            if (File.Exists(taken)) File.Delete(taken);
            Count(f.Name, ask.Step, "aguardando");
            return new("aguardando", "Aguardando a sua aprovação.", p, done);
        }

        exec.Finished = true;
        Count(f.Name, "?", "erro");
        return new("erro", "O fluxo parou sem concluir. Nada mais será feito.", null, done);
    }

    // ─────────── o grafo do Agent Framework ───────────

    /// <summary>Etapas → executores; aprovações → preparar + RequestPort + decisão; tudo ligado em sequência.</summary>
    private static Workflow Build(AgentFlow f, Execution exec)
    {
        var chain = new List<ExecutorBinding>();
        foreach (var stage in f.Stages)
        {
            if (stage.Kind == FlowStageKind.Step)
            {
                chain.Add(new FunctionExecutor<FlowState>("etapa_" + stage.Id, async (state, ctx, ct) =>
                {
                    exec.State = state;
                    try { await stage.Run!(state.Data, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        exec.Error = stage.Id;   // só o nome da etapa: a mensagem pode ter dado pessoal
                        return;                  // não manda adiante: o fluxo para aqui
                    }
                    state.Done.Add(stage.Id);
                    Count(f.Name, stage.Id, "ok");
                    await ctx.SendMessageAsync(state, cancellationToken: ct);
                }, null, [typeof(FlowState)], null, false).BindExecutor());
            }
            else
            {
                // Guarda o estado no checkpoint (escopo compartilhado) e pede a decisão para fora do workflow
                chain.Add(new FunctionExecutor<FlowState>("preparar_" + stage.Id, async (state, ctx, ct) =>
                {
                    exec.State = state;
                    await ctx.QueueStateUpdateAsync("estado", state, Scope, ct);
                    string summary;
                    try { summary = stage.Summary!(state.Data); }
                    catch (KeyNotFoundException) { summary = stage.Id; }
                    await ctx.SendMessageAsync(new FlowApprovalRequest(stage.Id, summary), cancellationToken: ct);
                }, null, [typeof(FlowApprovalRequest)], null, false).BindExecutor());

                chain.Add(RequestPort.Create<FlowApprovalRequest, FlowDecision>("aprovacao_" + stage.Id).BindAsExecutor(false));

                chain.Add(new FunctionExecutor<FlowDecision>("decisao_" + stage.Id, async (decision, ctx, ct) =>
                {
                    var state = await ctx.ReadStateAsync<FlowState>("estado", Scope, ct)
                                ?? throw new InvalidOperationException("Checkpoint sem o estado do fluxo.");
                    exec.State = state;
                    if (!decision.Approved || decision.User != state.User) { exec.Rejected = stage.Id; return; }
                    await ctx.SendMessageAsync(state, cancellationToken: ct);
                }, null, [typeof(FlowState)], null, false).BindExecutor());
            }
        }
        chain.Add(new FunctionExecutor<FlowState>("fim", (state, _, _) =>
        {
            exec.State = state;
            exec.Completed = true;
            return ValueTask.CompletedTask;
        }, null, null, null, false).BindExecutor());

        var builder = new WorkflowBuilder(chain[0]).WithName(f.Name).WithDescription(f.Description);
        for (var i = 0; i + 1 < chain.Count; i++) builder.AddEdge(chain[i], chain[i + 1]);
        return builder.Build(false);
    }

    private static List<ExternalRequest> Requests(Run run) =>
        run.OutgoingEvents.Concat(run.NewEvents).OfType<RequestInfoEvent>().Select(e => e.Request)
            .GroupBy(r => r.RequestId).Select(g => g.First()).ToList();

    /// <summary>O que aconteceu nesta execução (preenchido pelos executores).</summary>
    private sealed class Execution
    {
        public FlowState? State;
        public string? Error;
        public string? Rejected;
        public bool Completed;
        public bool Finished;
    }

    // ─────────── disco: uma pasta por fluxo em andamento ───────────

    private string Dir(string id) => System.IO.Path.Combine(Root, id);

    // Acha a pasta de um id vindo de fora (rota HTTP): só aceita o formato que nós geramos e devolve o caminho
    // listado do disco, não montado com o texto recebido (barra "..\" e afins; CodeQL: caminho controlado pelo usuário)
    private string? FindDir(string id)
    {
        if (!IsId(id) || !Directory.Exists(Root)) return null;
        return Directory.EnumerateDirectories(Root)
            .FirstOrDefault(d => string.Equals(System.IO.Path.GetFileName(d), id, StringComparison.Ordinal));
    }

    private FileSystemJsonCheckpointStore Store(string id)
    {
        var dir = Directory.CreateDirectory(System.IO.Path.Combine(Dir(id), "checkpoints"));
        return new FileSystemJsonCheckpointStore(dir);
    }

    // Terminou (concluído, recusado, erro): apaga a pasta (dados do fluxo não ficam guardados à toa)
    private void CleanupIfDone(string id)
    {
        var dir = Dir(id);
        if (Directory.Exists(dir) && !File.Exists(System.IO.Path.Combine(dir, "pendente.json"))) Delete(id);
    }

    private void Delete(string id)
    {
        try { if (Directory.Exists(Dir(id))) Directory.Delete(Dir(id), recursive: true); }
        catch (IOException ex) { _log.LogWarning("Fluxos: não consegui apagar a pasta de um fluxo encerrado ({Error})", ex.GetType().Name); }
    }

    private IEnumerable<FlowPending> AllPending()
    {
        if (!Directory.Exists(Root)) yield break;
        foreach (var dir in Directory.EnumerateDirectories(Root))
            if (Read(System.IO.Path.Combine(dir, "pendente.json")) is { } p) yield return p;
    }

    /// <summary>Cancela as pausas vencidas e limpa pastas abandonadas (queda no meio de uma execução).</summary>
    public int Sweep()
    {
        if (!Directory.Exists(Root)) return 0;
        var now = _clock.GetUtcNow();
        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            var id = System.IO.Path.GetFileName(dir);
            if (!IsId(id)) continue;
            var p = Read(System.IO.Path.Combine(dir, "pendente.json"));
            var stale = p is null && Directory.GetLastWriteTimeUtc(dir) < now.UtcDateTime.AddHours(-1);
            if (p is not null && p.ExpiresAt <= now) Count(p.Flow, p.Step, "vencido");
            if ((p is not null && p.ExpiresAt <= now) || stale) { Delete(id); removed++; }
        }
        return removed;
    }

    private static FlowPending? Read(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<FlowPending>(File.ReadAllText(path), Json) : null; }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }

    private static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    // O id vira nome de pasta: só aceita o formato que nós geramos (nada de "..\")
    private static bool IsId(string id) => id.Length == 32 && id.All(char.IsAsciiHexDigitLower);

    private static void Count(string flow, string step, string outcome) =>
        AiKitTelemetry.WorkflowSteps.Add(1, new TagList { { "flow", flow }, { "step", step }, { "outcome", outcome } });
}
