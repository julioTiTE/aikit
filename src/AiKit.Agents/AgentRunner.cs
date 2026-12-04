using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using AiKit.AspNetCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.Agents;

public sealed record AgentTurn(string Role, string Content);

/// <summary>Um passo da execução (para a trilha na tela e no Studio). Sem argumentos: podem ter dado pessoal.</summary>
public sealed record AgentStep(string Kind, string Name, long Ms, bool Ok);

public sealed record PendingActionView(string Id, string Action, string Summary, DateTimeOffset ExpiresAt)
{
    public static PendingActionView From(PendingAction a) => new(a.Id, a.Action, a.Summary, a.ExpiresAt);
}

public sealed record AgentReply(string Text, string? Route, double? RouteScore, IReadOnlyList<PendingActionView> Proposals, IReadOnlyList<AgentStep> Steps, long Ms);

public sealed record ApprovalResult(bool Ok, string Message, string? Result, long Ms);

/// <summary>
/// O agente: roteia (opcional), consulta com as ferramentas de leitura (as mesmas do assistente e do MCP) e
/// PROPÕE ações que alteram dados. A proposta só vira execução quando o operador aprova (<see cref="ApproveAsync"/>):
/// uso único, só por quem pediu, dentro do prazo, com os argumentos exatos que o operador viu.
/// </summary>
public sealed class AgentRunner(
    IChatClient chat,
    IApprovalStore approvals,
    SemanticRouter router,
    IOptions<AgentOptions> options,
    IEnumerable<IAssistantToolset> toolsets,
    IEnumerable<IAgentActionSet> actionSets,
    ILogger<AgentRunner> log,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private IReadOnlyList<AgentAction> Actions => actionSets.SelectMany(s => s.Actions).ToList();

    public async Task<AgentReply> RunAsync(string message, string user, IReadOnlyList<AgentTurn>? history = null, CancellationToken ct = default)
    {
        var o = options.Value;
        var total = Stopwatch.StartNew();
        var steps = new ConcurrentQueue<AgentStep>();
        var proposals = new ConcurrentQueue<PendingAction>();
        message = message.Trim();
        if (message.Length > o.MaxMessageLength) message = message[..o.MaxMessageLength];

        // 1) Especialista (sem LLM: embeddings)
        var sw = Stopwatch.StartNew();
        var route = await router.RouteAsync(message, ct);
        if (router.Enabled) steps.Enqueue(new AgentStep("rota", route?.Route.Name ?? "geral", sw.ElapsedMilliseconds, true));

        bool Allowed(string name) => route is null || route.Route.Tools.Count == 0 || route.Route.Tools.Contains(name, StringComparer.Ordinal);

        // 2) Ferramentas: leitura executa (com trilha); ação só propõe
        var tools = new List<AITool>();
        foreach (var f in toolsets.SelectMany(t => t.CreateTools()).Where(f => Allowed(f.Name)).GroupBy(f => f.Name).Select(g => g.First()))
            tools.Add(new TracedTool(f, steps));
        foreach (var a in Actions.Where(a => Allowed(a.Name)))
            tools.Add(new ProposingAction(a, user, TimeSpan.FromMinutes(o.ApprovalMinutes), _clock, approvals, proposals, steps));

        var instructions = route?.Route.Instructions is { Length: > 0 } extra ? o.Instructions + "\n\n" + extra : o.Instructions;
        var messages = new List<ChatMessage> { new(ChatRole.System, instructions) };
        foreach (var turn in (history ?? []).TakeLast(Math.Max(0, o.HistoryTurns)))
            messages.Add(new ChatMessage(string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? ChatRole.Assistant : ChatRole.User,
                turn.Content.Length > o.MaxMessageLength ? turn.Content[..o.MaxMessageLength] : turn.Content));
        messages.Add(new ChatMessage(ChatRole.User, message));

        var chatOptions = new ChatOptions { Temperature = 0, MaxOutputTokens = o.MaxOutputTokens };
        if (tools.Count > 0) { chatOptions.Tools = tools; chatOptions.ToolMode = ChatToolMode.Auto; }

        sw.Restart();
        var response = await chat.GetResponseAsync(messages, chatOptions, ct);
        steps.Enqueue(new AgentStep("modelo", "resposta", sw.ElapsedMilliseconds, true));

        var proposed = proposals.ToList();
        var text = response.Text?.Trim() ?? "";
        // Com proposta, o texto não pode dar a entender que já foi feito (modelos pequenos às vezes "comemoram")
        if (proposed.Count > 0 && (text.Length == 0 || !text.Contains("aprov", StringComparison.OrdinalIgnoreCase)))
            text = "Preparei a ação abaixo. Ela só acontece se você aprovar.";
        if (text.Length == 0) text = "Não consegui responder agora. Tente de novo com outras palavras.";

        // Auditoria: quem, qual especialista, quantos passos e propostas, quanto tempo. Nunca a mensagem.
        log.LogInformation("Agente: {User} · rota {Route} · {Steps} passo(s) · {Proposals} proposta(s) · {Ms} ms",
            user, route?.Route.Name ?? "geral", steps.Count, proposed.Count, total.ElapsedMilliseconds);

        return new AgentReply(text, route?.Route.Name, route?.Score, proposed.Select(PendingActionView.From).ToList(), steps.ToList(), total.ElapsedMilliseconds);
    }

    public IReadOnlyList<PendingActionView> Pending(string user) =>
        approvals.List(user, _clock.GetUtcNow()).Select(PendingActionView.From).ToList();

    /// <summary>O operador aprovou: executa a ação com os argumentos exatos da proposta. Uso único.</summary>
    public async Task<ApprovalResult> ApproveAsync(string id, string user, CancellationToken ct = default)
    {
        var pending = approvals.Take(id, user, _clock.GetUtcNow());
        if (pending is null) return new(false, "Proposta não encontrada, já decidida ou vencida.", null, 0);
        var action = Actions.FirstOrDefault(a => a.Name == pending.Action);
        if (action is null) return new(false, "Esta ação não está mais disponível.", null, 0);

        var sw = Stopwatch.StartNew();
        try
        {
            var args = new AIFunctionArguments(pending.Arguments.ToDictionary(kv => kv.Key, kv => (object?)kv.Value));
            var result = await action.Function.InvokeAsync(args, ct);
            log.LogInformation("Agente: {User} aprovou {Action} · executada em {Ms} ms", user, action.Name, sw.ElapsedMilliseconds);
            return new(true, "Feito: " + pending.Summary, AssistantTools.ResultText(result), sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Agente: {User} aprovou {Action}, mas a execução falhou ({Error})", user, action.Name, ex.GetType().Name);
            return new(false, "A ação foi aprovada, mas falhou ao executar. Nada foi alterado pelo agente; confira no sistema.", null, sw.ElapsedMilliseconds);
        }
    }

    public bool Reject(string id, string user)
    {
        var pending = approvals.Take(id, user, _clock.GetUtcNow());
        if (pending is not null) log.LogInformation("Agente: {User} recusou {Action}", user, pending.Action);
        return pending is not null;
    }

    /// <summary>Ferramenta de leitura: executa e anota o passo (nome e tempo, nunca os argumentos).</summary>
    private sealed class TracedTool(AIFunction inner, ConcurrentQueue<AgentStep> steps) : AIFunction
    {
        public override string Name => inner.Name;
        public override string Description => inner.Description;
        public override JsonElement JsonSchema => inner.JsonSchema;
        public override JsonSerializerOptions JsonSerializerOptions => inner.JsonSerializerOptions;

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var result = await inner.InvokeAsync(arguments, cancellationToken);
                steps.Enqueue(new AgentStep("consulta", Name, sw.ElapsedMilliseconds, true));
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                steps.Enqueue(new AgentStep("consulta", Name, sw.ElapsedMilliseconds, false));
                return "Não consegui consultar o sistema agora.";
            }
        }
    }

    /// <summary>Ação: em vez de executar, guarda a proposta e encerra o ciclo (o modelo não "finge" que fez).</summary>
    private sealed class ProposingAction(
        AgentAction action, string user, TimeSpan ttl, TimeProvider clock, IApprovalStore store,
        ConcurrentQueue<PendingAction> proposals, ConcurrentQueue<AgentStep> steps) : AIFunction
    {
        public override string Name => action.Name;
        public override string Description => action.Function.Description + " (AÇÃO: chamar só PROPÕE; o operador precisa aprovar antes de acontecer.)";
        public override JsonElement JsonSchema => action.Function.JsonSchema;
        public override JsonSerializerOptions JsonSerializerOptions => action.Function.JsonSerializerOptions;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var args = arguments.ToDictionary(kv => kv.Key, kv => kv.Value is JsonElement j ? j.Clone() : JsonSerializer.SerializeToElement(kv.Value), StringComparer.Ordinal);
            var now = clock.GetUtcNow();
            var pending = new PendingAction(PendingAction.NewId(), action.Name, action.Describe(PendingAction.AsText(args)), args, user, now, now + ttl);
            store.Save(pending);
            proposals.Enqueue(pending);
            steps.Enqueue(new AgentStep("proposta", action.Name, 0, true));
            if (FunctionInvokingChatClient.CurrentContext is { } context) context.Terminate = true;
            return ValueTask.FromResult<object?>("Proposta criada e enviada ao operador. A ação AINDA NÃO foi feita: aguarda aprovação.");
        }
    }
}
