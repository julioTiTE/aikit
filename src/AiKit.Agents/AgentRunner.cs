using AiKit.Core;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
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
    TimeProvider? clock = null,
    IAgentActivity? activity = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private IReadOnlyList<AgentAction> Actions => actionSets.SelectMany(s => s.Actions).ToList();

    public async Task<AgentReply> RunAsync(string message, string user, IReadOnlyList<AgentTurn>? history = null, CancellationToken ct = default)
    {
        var o = options.Value;
        var total = Stopwatch.StartNew();
        using var span = AiKitTelemetry.Start("aikit.agent.run");
        var steps = new ConcurrentQueue<AgentStep>();
        var proposals = new ConcurrentQueue<PendingAction>();
        message = message.Trim();
        if (message.Length > o.MaxMessageLength) message = message[..o.MaxMessageLength];
        var now = Local(o);
        var today = DateOnly.FromDateTime(now.DateTime);

        // O que o OPERADOR disse (mensagens dele) + o que as consultas devolverem: é contra isto que os
        // argumentos das ações são conferidos. O texto da IA não entra (ela poderia "confirmar" o que inventou).
        var run = new RunContext(today);
        foreach (var turn in (history ?? []).Where(t => !string.Equals(t.Role, "assistant", StringComparison.OrdinalIgnoreCase)))
            run.Heard(turn.Content);
        run.Heard(message);

        // 1) Especialista (sem LLM: embeddings)
        var sw = Stopwatch.StartNew();
        var route = await router.RouteAsync(message, ct);
        if (router.Enabled) steps.Enqueue(new AgentStep("rota", route?.Route.Name ?? "geral", sw.ElapsedMilliseconds, true));

        bool Allowed(string name) => route is null || route.Route.Tools.Count == 0 || route.Route.Tools.Contains(name, StringComparer.Ordinal);

        // 2) Ferramentas: leitura executa (com trilha); ação só propõe
        var tools = new List<AITool>();
        foreach (var f in toolsets.SelectMany(t => t.CreateTools()).Where(f => Allowed(f.Name)).GroupBy(f => f.Name).Select(g => g.First()))
            tools.Add(new TracedTool(f, steps, run));
        foreach (var a in Actions.Where(a => Allowed(a.Name)))
            tools.Add(new ProposingAction(a, user, TimeSpan.FromMinutes(o.ApprovalMinutes), _clock, approvals, proposals, steps, run));

        var instructions = route?.Route.Instructions is { Length: > 0 } extra ? o.Instructions + "\n\n" + extra : o.Instructions;
        // Sem a data de hoje, "amanhã" vira qualquer data (o modelo não tem relógio)
        var br = CultureInfo.GetCultureInfo("pt-BR");
        // Modelos erram conta de calendário ("sexta-feira" virou o dia errado no eval): o código calcula os próximos dias
        var dias = string.Join("; ", Enumerable.Range(1, 7).Select(i => today.AddDays(i))
            .Select(d => $"{(d == today.AddDays(1) ? "amanhã, " : "")}{d.ToString("dddd", br)} = {d:yyyy-MM-dd}"));
        instructions += $"\n\nHoje é {now.ToString("dddd", br)}, {now:dd/MM/yyyy} (AAAA-MM-DD: {now:yyyy-MM-dd}). " +
                        $"Próximos dias: {dias}. Use esta lista para datas relativas (amanhã, sexta-feira); não calcule. " +
                        "Nos argumentos das ações, use só o que o operador disse ou o que uma consulta devolveu; se faltar algo, pergunte.";
        var messages = new List<ChatMessage> { new(ChatRole.System, instructions) };
        foreach (var turn in (history ?? []).TakeLast(Math.Max(0, o.HistoryTurns)))
            messages.Add(new ChatMessage(string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? ChatRole.Assistant : ChatRole.User,
                turn.Content.Length > o.MaxMessageLength ? turn.Content[..o.MaxMessageLength] : turn.Content));
        messages.Add(new ChatMessage(ChatRole.User, message));

        var chatOptions = new ChatOptions { Temperature = 0, MaxOutputTokens = o.MaxOutputTokens };
        if (tools.Count > 0) { chatOptions.Tools = tools; chatOptions.ToolMode = ChatToolMode.Auto; }

        sw.Restart();
        ChatResponse response;
        try { response = await chat.GetResponseAsync(messages, chatOptions, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Modelo fora do ar ou falha no meio: entra nos painéis como desfecho "erro" (só o tipo da exceção)
            var failed = new TagList { { "route", route?.Route.Name ?? "geral" }, { "outcome", "erro" } };
            AiKitTelemetry.AgentRuns.Add(1, failed);
            AiKitTelemetry.AgentDuration.Record(total.Elapsed, failed);
            span.Fail(ex);
            throw;
        }
        steps.Enqueue(new AgentStep("modelo", "resposta", sw.ElapsedMilliseconds, true));

        var proposed = proposals.ToList();
        var text = response.Text?.Trim() ?? "";
        // Ação barrada pela conferência (faltou informação, valor inventado, data no passado): o agente pergunta
        if (proposed.Count == 0 && run.Blocked is { } blocked)
            text = $"Antes de propor {blocked.Action.Replace('_', ' ')}, preciso que você confirme: {string.Join("; ", blocked.Problems)}.";
        // Com proposta, o texto não pode dar a entender que já foi feito (modelos pequenos às vezes "comemoram")
        if (proposed.Count > 0 && (text.Length == 0 || !text.Contains("aprov", StringComparison.OrdinalIgnoreCase)))
            text = "Preparei a ação abaixo. Ela só acontece se você aprovar.";
        if (text.Length == 0) text = "Não consegui responder agora. Tente de novo com outras palavras.";

        // Auditoria: quem, qual especialista, quantos passos e propostas, quanto tempo. Nunca a mensagem.
        log.LogInformation("Agente: {User} · rota {Route} · {Steps} passo(s) · {Proposals} proposta(s) · {Ms} ms",
            user, route?.Route.Name ?? "geral", steps.Count, proposed.Count, total.ElapsedMilliseconds);

        var trail = steps.ToList();
        var outcome = proposed.Count > 0 ? "proposta"
                    : run.Blocked is not null ? "barrada"
                    : trail.Any(s => s.Kind == "consulta") ? "consulta"
                    : "resposta";

        // Telemetria (OpenTelemetry): especialista, desfecho e contagens. Nunca a mensagem nem os argumentos.
        var routeName = route?.Route.Name ?? "geral";
        var tags = new TagList { { "route", routeName }, { "outcome", outcome } };
        AiKitTelemetry.AgentRuns.Add(1, tags);
        AiKitTelemetry.AgentDuration.Record(total.Elapsed, tags);
        span?.SetTag("aikit.route", routeName);
        span?.SetTag("aikit.route.score", route?.Score);
        span?.SetTag("aikit.outcome", outcome);
        span?.SetTag("aikit.proposals", proposed.Count);
        span?.SetTag("aikit.steps", trail.Count);

        if (activity is not null)
        {
            // Para o Studio: só metadados (nunca a mensagem, os argumentos ou o resumo da proposta)
            foreach (var p in proposed) activity.Proposed(p, route?.Route.Name);
            activity.Run(new AgentRunRecord(PendingAction.NewId(), _clock.GetUtcNow(), user, route?.Route.Name, route?.Score,
                trail, proposed.Select(p => p.Id).ToList(), outcome, total.ElapsedMilliseconds));
        }

        return new AgentReply(text, route?.Route.Name, route?.Score, proposed.Select(PendingActionView.From).ToList(), trail, total.ElapsedMilliseconds);
    }

    private DateTimeOffset Local(AgentOptions o)
    {
        var utc = _clock.GetUtcNow();
        try { return TimeZoneInfo.ConvertTime(utc, TimeZoneInfo.FindSystemTimeZoneById(o.TimeZone)); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return utc; }
    }

    /// <summary>O que foi dito e consultado nesta execução, e a última ação barrada.</summary>
    private sealed class RunContext(DateOnly today)
    {
        private readonly StringBuilder _said = new();
        private readonly object _lock = new();
        public DateOnly Today { get; } = today;
        public (string Action, List<string> Problems)? Blocked { get; private set; }
        public int BlockedCount { get; private set; }

        public void Heard(string? text) { if (!string.IsNullOrWhiteSpace(text)) lock (_lock) _said.AppendLine(text); }
        public string Said { get { lock (_lock) return _said.ToString(); } }
        public void Block(string action, List<string> problems) { lock (_lock) { Blocked = (action, problems); BlockedCount++; } }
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
        using var span = AiKitTelemetry.Start("aikit.agent.approve");
        span?.SetTag("aikit.action", action.Name);
        try
        {
            var args = new AIFunctionArguments(pending.Arguments.ToDictionary(kv => kv.Key, kv => (object?)kv.Value));
            var result = await action.Function.InvokeAsync(args, ct);
            log.LogInformation("Agente: {User} aprovou {Action} · executada em {Ms} ms", user, action.Name, sw.ElapsedMilliseconds);
            activity?.Decided(pending.Id, "aprovada", _clock.GetUtcNow(), sw.ElapsedMilliseconds);
            Decision(action.Name, "aprovada");
            return new(true, "Feito: " + pending.Summary, AssistantTools.ResultText(result), sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Agente: {User} aprovou {Action}, mas a execução falhou ({Error})", user, action.Name, ex.GetType().Name);
            activity?.Decided(pending.Id, "falhou", _clock.GetUtcNow(), sw.ElapsedMilliseconds);
            Decision(action.Name, "falhou");
            span.Fail(ex);
            return new(false, "A ação foi aprovada, mas falhou ao executar. Nada foi alterado pelo agente; confira no sistema.", null, sw.ElapsedMilliseconds);
        }
    }

    public bool Reject(string id, string user)
    {
        var pending = approvals.Take(id, user, _clock.GetUtcNow());
        if (pending is not null)
        {
            log.LogInformation("Agente: {User} recusou {Action}", user, pending.Action);
            activity?.Decided(pending.Id, "recusada", _clock.GetUtcNow());
            Decision(pending.Action, "recusada");
        }
        return pending is not null;
    }

    private static void Decision(string action, string status) =>
        AiKitTelemetry.AgentDecisions.Add(1, new TagList { { "action", action }, { "status", status } });

    /// <summary>Ferramenta de leitura: executa e anota o passo (nome e tempo, nunca os argumentos).</summary>
    private sealed class TracedTool(AIFunction inner, ConcurrentQueue<AgentStep> steps, RunContext run) : AIFunction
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
                run.Heard(AssistantTools.ResultText(result));   // o que a consulta trouxe pode virar argumento de uma ação
                steps.Enqueue(new AgentStep("consulta", Name, sw.ElapsedMilliseconds, true));
                AssistantTools.Measure(Name, "agente", true, sw.Elapsed);
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                steps.Enqueue(new AgentStep("consulta", Name, sw.ElapsedMilliseconds, false));
                AssistantTools.Measure(Name, "agente", false, sw.Elapsed);
                return "Não consegui consultar o sistema agora.";
            }
        }
    }

    /// <summary>Ação: em vez de executar, guarda a proposta e encerra o ciclo (o modelo não "finge" que fez).</summary>
    private sealed class ProposingAction(
        AgentAction action, string user, TimeSpan ttl, TimeProvider clock, IApprovalStore store,
        ConcurrentQueue<PendingAction> proposals, ConcurrentQueue<AgentStep> steps, RunContext run) : AIFunction
    {
        public override string Name => action.Name;
        public override string Description => action.Function.Description + " (AÇÃO: chamar só PROPÕE; o operador precisa aprovar antes de acontecer.)";
        public override JsonElement JsonSchema => action.Function.JsonSchema;
        public override JsonSerializerOptions JsonSerializerOptions => action.Function.JsonSerializerOptions;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var args = arguments.ToDictionary(kv => kv.Key, kv => kv.Value is JsonElement j ? j.Clone() : JsonSerializer.SerializeToElement(kv.Value), StringComparer.Ordinal);

            // Conferência antes de propor: obrigatórios, ditos pelo operador, datas futuras, validação do sistema
            var problems = action.Check(PendingAction.AsText(args), run.Said, run.Today);
            if (problems.Count > 0)
            {
                run.Block(action.Name, problems);
                steps.Enqueue(new AgentStep("barrada", action.Name, 0, false));
                // encerra: quem pergunta é o código (texto previsível), não o modelo tentando de novo com outro palpite
                if (FunctionInvokingChatClient.CurrentContext is { } stop) stop.Terminate = true;
                return ValueTask.FromResult<object?>("Ação NÃO proposta: " + string.Join("; ", problems) + ". Pergunte ao operador; não invente.");
            }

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
