using System.Collections.Concurrent;

namespace AiKit.Agents;

/// <summary>Uma execução do agente, sem conteúdo: quem, rota, passos, resultado e tempo (a mensagem nunca é guardada).</summary>
public sealed record AgentRunRecord(
    string Id, DateTimeOffset At, string User, string? Route, double? RouteScore,
    IReadOnlyList<AgentStep> Steps, IReadOnlyList<string> ProposalIds, string Outcome, long Ms);

/// <summary>Uma proposta e o que o operador decidiu. Sem argumentos nem resumo (podem ter dado pessoal).</summary>
public sealed record ProposalRecord(
    string Id, string Action, string User, string? Route, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
    string Status, DateTimeOffset? DecidedAt, long? ExecMs);

/// <summary>Números para o painel: volume, decisões e a taxa de aprovação.</summary>
public sealed record AgentActivitySnapshot(
    int Runs, int Proposals, int Approved, int Rejected, int Expired, int Failed, int Pending, int Blocked,
    double? ApprovalRate, double MeanMs,
    IReadOnlyDictionary<string, int> ByOutcome, IReadOnlyDictionary<string, int> ByRoute,
    IReadOnlyList<ActionStats> ByAction,
    IReadOnlyList<AgentRunRecord> RecentRuns, IReadOnlyList<ProposalRecord> RecentProposals);

public sealed record ActionStats(string Action, int Proposed, int Approved, int Rejected, int Expired, int Failed, double? ApprovalRate);

/// <summary>
/// Atividade dos agentes para o Studio (estação Agentes): trilhas, propostas e decisões.
/// Padrão em memória (as últimas N); troque por banco para ter histórico entre reinícios ou várias instâncias.
/// </summary>
public interface IAgentActivity
{
    void Run(AgentRunRecord run);
    void Proposed(PendingAction proposal, string? route);
    /// <param name="status">"aprovada", "recusada" ou "falhou".</param>
    void Decided(string proposalId, string status, DateTimeOffset at, long? execMs = null);
    AgentActivitySnapshot Snapshot(DateTimeOffset now, int recent = 20);
}

public sealed class InMemoryAgentActivity(int keepRuns = 200, int keepProposals = 500) : IAgentActivity
{
    private readonly ConcurrentQueue<AgentRunRecord> _runs = new();
    private readonly ConcurrentDictionary<string, ProposalRecord> _proposals = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();

    public void Run(AgentRunRecord run)
    {
        _runs.Enqueue(run);
        while (_runs.Count > keepRuns && _runs.TryDequeue(out _)) { }
    }

    public void Proposed(PendingAction p, string? route)
    {
        _proposals[p.Id] = new ProposalRecord(p.Id, p.Action, p.User, route, p.CreatedAt, p.ExpiresAt, "pendente", null, null);
        _order.Enqueue(p.Id);
        while (_order.Count > keepProposals && _order.TryDequeue(out var old)) _proposals.TryRemove(old, out _);
    }

    public void Decided(string proposalId, string status, DateTimeOffset at, long? execMs = null)
    {
        if (_proposals.TryGetValue(proposalId, out var p) && p.Status == "pendente")
            _proposals[proposalId] = p with { Status = status, DecidedAt = at, ExecMs = execMs };
    }

    public AgentActivitySnapshot Snapshot(DateTimeOffset now, int recent = 20) =>
        AgentActivityMath.Snapshot(_runs.ToArray(), _proposals.Values, now, recent);
}

/// <summary>Os números do painel a partir das execuções e propostas guardadas (memória ou banco usam a mesma conta).</summary>
public static class AgentActivityMath
{
    /// <param name="runs">Execuções em ordem de chegada (a mais antiga primeiro).</param>
    public static AgentActivitySnapshot Snapshot(IReadOnlyList<AgentRunRecord> runs, IEnumerable<ProposalRecord> proposals, DateTimeOffset now, int recent = 20)
    {
        // pendente que passou do prazo é "vencida" (ninguém decidiu a tempo)
        var props = proposals
            .Select(p => p.Status == "pendente" && p.ExpiresAt <= now ? p with { Status = "vencida" } : p)
            .OrderByDescending(p => p.CreatedAt).ToList();

        int Count(IEnumerable<ProposalRecord> xs, string s) => xs.Count(p => p.Status == s);
        double? Rate(IEnumerable<ProposalRecord> xs)
        {
            var list = xs.ToList();
            var decided = list.Count(p => p.Status is "aprovada" or "recusada" or "vencida" or "falhou");
            return decided == 0 ? null : (double)list.Count(p => p.Status is "aprovada" or "falhou") / decided;
        }

        return new AgentActivitySnapshot(
            Runs: runs.Count,
            Proposals: props.Count,
            Approved: Count(props, "aprovada"),
            Rejected: Count(props, "recusada"),
            Expired: Count(props, "vencida"),
            Failed: Count(props, "falhou"),
            Pending: Count(props, "pendente"),
            Blocked: runs.Count(r => r.Outcome == "barrada"),
            ApprovalRate: Rate(props),
            MeanMs: runs.Count == 0 ? 0 : runs.Average(r => r.Ms),
            ByOutcome: runs.GroupBy(r => r.Outcome).ToDictionary(g => g.Key, g => g.Count()),
            ByRoute: runs.GroupBy(r => r.Route ?? "geral").ToDictionary(g => g.Key, g => g.Count()),
            ByAction: props.GroupBy(p => p.Action)
                .Select(g => new ActionStats(g.Key, g.Count(), Count(g, "aprovada"), Count(g, "recusada"), Count(g, "vencida"), Count(g, "falhou"), Rate(g)))
                .OrderByDescending(a => a.Proposed).ToList(),
            RecentRuns: Enumerable.Reverse(runs).Take(recent).ToList(),   // (não "runs.Reverse()": no C# 14 isso inverte o array no lugar)
            RecentProposals: props.Take(recent).ToList());
    }
}
