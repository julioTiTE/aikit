using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace AiKit.Agents.Postgres;

/// <summary>
/// Atividade dos agentes (estação Agentes do Studio) em PostgreSQL: o painel mostra o mesmo número em qualquer
/// réplica e não zera no reinício. Só metadados: quem, rota, passos, desfecho, status e tempos.
/// Guarda por <see cref="AgentPostgresOptions.RetentionDays"/> dias.
/// </summary>
public sealed class PostgresAgentActivity : IAgentActivity
{
    private readonly NpgsqlDataSource _db;
    private readonly PostgresAgentSchema _schema;
    private readonly AgentPostgresOptions _o;
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;

    internal PostgresAgentActivity(NpgsqlDataSource db, PostgresAgentSchema schema, AgentPostgresOptions o) => (_db, _schema, _o) = (db, schema, o);

    public PostgresAgentActivity(NpgsqlDataSource db, AgentPostgresOptions options) : this(db, new PostgresAgentSchema(db, options), options) { }

    public void Run(AgentRunRecord run)
    {
        _schema.Ensure();
        using var cmd = _db.CreateCommand($"""
            INSERT INTO {_schema.Runs} (id, em, usuario, rota, rota_score, passos, propostas, desfecho, ms)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9) ON CONFLICT (id) DO NOTHING
            """);
        cmd.Parameters.Add(new() { Value = run.Id });
        cmd.Parameters.Add(new() { Value = run.At.ToUniversalTime() });
        cmd.Parameters.Add(new() { Value = run.User });
        cmd.Parameters.Add(new() { Value = (object?)run.Route ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        cmd.Parameters.Add(new() { Value = (object?)run.RouteScore ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Double });
        cmd.Parameters.Add(new() { Value = JsonSerializer.Serialize(run.Steps), NpgsqlDbType = NpgsqlDbType.Jsonb });
        cmd.Parameters.Add(new() { Value = JsonSerializer.Serialize(run.ProposalIds), NpgsqlDbType = NpgsqlDbType.Jsonb });
        cmd.Parameters.Add(new() { Value = run.Outcome });
        cmd.Parameters.Add(new() { Value = run.Ms });
        cmd.ExecuteNonQuery();
        Cleanup(run.At);
    }

    public void Proposed(PendingAction p, string? route)
    {
        _schema.Ensure();
        // Sem argumentos nem resumo: só o nome da ação, quem, rota e prazos
        using var cmd = _db.CreateCommand($"""
            INSERT INTO {_schema.Decisions} (id, acao, usuario, rota, criada, vence, status)
            VALUES ($1, $2, $3, $4, $5, $6, 'pendente') ON CONFLICT (id) DO NOTHING
            """);
        cmd.Parameters.Add(new() { Value = p.Id });
        cmd.Parameters.Add(new() { Value = p.Action });
        cmd.Parameters.Add(new() { Value = p.User });
        cmd.Parameters.Add(new() { Value = (object?)route ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        cmd.Parameters.Add(new() { Value = p.CreatedAt.ToUniversalTime() });
        cmd.Parameters.Add(new() { Value = p.ExpiresAt.ToUniversalTime() });
        cmd.ExecuteNonQuery();
    }

    public void Decided(string proposalId, string status, DateTimeOffset at, long? execMs = null)
    {
        _schema.Ensure();
        // A decisão vale uma vez só (mesma regra da memória)
        using var cmd = _db.CreateCommand($"UPDATE {_schema.Decisions} SET status = $2, decidida = $3, exec_ms = $4 WHERE id = $1 AND status = 'pendente'");
        cmd.Parameters.Add(new() { Value = proposalId });
        cmd.Parameters.Add(new() { Value = status });
        cmd.Parameters.Add(new() { Value = at.ToUniversalTime() });
        cmd.Parameters.Add(new() { Value = (object?)execMs ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
        cmd.ExecuteNonQuery();
    }

    public AgentActivitySnapshot Snapshot(DateTimeOffset now, int recent = 20)
    {
        _schema.Ensure();
        var runs = new List<AgentRunRecord>();
        using (var cmd = _db.CreateCommand($"""
            SELECT id, em, usuario, rota, rota_score, passos::text, propostas::text, desfecho, ms
            FROM (SELECT * FROM {_schema.Runs} ORDER BY em DESC LIMIT $1) ultimas ORDER BY em
            """))
        {
            cmd.Parameters.Add(new() { Value = Math.Max(1, _o.SnapshotRuns) });
            using var r = cmd.ExecuteReader();
            while (r.Read())
                runs.Add(new AgentRunRecord(r.GetString(0), r.GetFieldValue<DateTimeOffset>(1), r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetDouble(4),
                    JsonSerializer.Deserialize<List<AgentStep>>(r.GetString(5)) ?? [],
                    JsonSerializer.Deserialize<List<string>>(r.GetString(6)) ?? [],
                    r.GetString(7), r.GetInt64(8)));
        }

        var proposals = new List<ProposalRecord>();
        using (var cmd = _db.CreateCommand($"""
            SELECT id, acao, usuario, rota, criada, vence, status, decidida, exec_ms
            FROM {_schema.Decisions} ORDER BY criada DESC LIMIT $1
            """))
        {
            cmd.Parameters.Add(new() { Value = Math.Max(1, _o.SnapshotProposals) });
            using var r = cmd.ExecuteReader();
            while (r.Read())
                proposals.Add(new ProposalRecord(r.GetString(0), r.GetString(1), r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3), r.GetFieldValue<DateTimeOffset>(4), r.GetFieldValue<DateTimeOffset>(5),
                    r.GetString(6), r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetInt64(8)));
        }

        return AgentActivityMath.Snapshot(runs, proposals, now, recent);
    }

    /// <summary>Retenção: no máximo uma limpeza por hora, por instância.</summary>
    private void Cleanup(DateTimeOffset now)
    {
        if (_o.RetentionDays <= 0 || now - _lastCleanup < TimeSpan.FromHours(1)) return;
        _lastCleanup = now;
        var limit = now.AddDays(-_o.RetentionDays).ToUniversalTime();
        // (um comando por tabela: parâmetros posicionais não valem para vários comandos num só)
        foreach (var sql in new[] { $"DELETE FROM {_schema.Runs} WHERE em < $1", $"DELETE FROM {_schema.Decisions} WHERE criada < $1" })
        {
            using var cmd = _db.CreateCommand(sql);
            cmd.Parameters.Add(new() { Value = limit });
            cmd.ExecuteNonQuery();
        }
    }
}
