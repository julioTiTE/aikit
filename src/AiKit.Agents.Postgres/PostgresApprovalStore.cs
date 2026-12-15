using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace AiKit.Agents.Postgres;

/// <summary>
/// Propostas em PostgreSQL: valem entre várias instâncias e sobrevivem a reinício.
/// <list type="bullet">
/// <item><b>Uso único entre réplicas:</b> <c>DELETE … RETURNING</c> é atômico; se duas instâncias aprovarem ao mesmo
/// tempo, só uma recebe a proposta.</item>
/// <item><b>LGPD:</b> a linha tem argumentos e resumo (podem ter dado pessoal) e só existe até a decisão ou o prazo;
/// as vencidas são apagadas a cada gravação ou listagem.</item>
/// </list>
/// </summary>
public sealed class PostgresApprovalStore : IApprovalStore
{
    private readonly NpgsqlDataSource _db;
    private readonly PostgresAgentSchema _schema;
    private string T => _schema.Proposals;

    internal PostgresApprovalStore(NpgsqlDataSource db, PostgresAgentSchema schema) => (_db, _schema) = (db, schema);

    public PostgresApprovalStore(NpgsqlDataSource db, AgentPostgresOptions options) : this(db, new PostgresAgentSchema(db, options)) { }

    public void Save(PendingAction a)
    {
        _schema.Ensure();
        Sweep(a.CreatedAt);
        using var cmd = _db.CreateCommand($"INSERT INTO {T} (id, acao, resumo, argumentos, usuario, criada, vence) VALUES ($1, $2, $3, $4, $5, $6, $7)");
        cmd.Parameters.Add(new() { Value = a.Id });
        cmd.Parameters.Add(new() { Value = a.Action });
        cmd.Parameters.Add(new() { Value = a.Summary });
        cmd.Parameters.Add(new() { Value = JsonSerializer.Serialize(a.Arguments), NpgsqlDbType = NpgsqlDbType.Jsonb });
        cmd.Parameters.Add(new() { Value = a.User });
        cmd.Parameters.Add(new() { Value = a.CreatedAt.ToUniversalTime() });
        cmd.Parameters.Add(new() { Value = a.ExpiresAt.ToUniversalTime() });
        cmd.ExecuteNonQuery();
    }

    public PendingAction? Take(string id, string user, DateTimeOffset now)
    {
        _schema.Ensure();
        // De outra pessoa: não apaga e não confirma que existe. Vencida: some do mesmo jeito (como na memória).
        using var cmd = _db.CreateCommand($"DELETE FROM {T} WHERE id = $1 AND usuario = $2 RETURNING id, acao, resumo, argumentos::text, usuario, criada, vence");
        cmd.Parameters.Add(new() { Value = id });
        cmd.Parameters.Add(new() { Value = user });
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var a = Read(r);
        return a.ExpiresAt > now ? a : null;
    }

    public IReadOnlyList<PendingAction> List(string user, DateTimeOffset now)
    {
        _schema.Ensure();
        Sweep(now);
        using var cmd = _db.CreateCommand($"SELECT id, acao, resumo, argumentos::text, usuario, criada, vence FROM {T} WHERE usuario = $1 AND vence > $2 ORDER BY criada");
        cmd.Parameters.Add(new() { Value = user });
        cmd.Parameters.Add(new() { Value = now.ToUniversalTime() });
        using var r = cmd.ExecuteReader();
        var list = new List<PendingAction>();
        while (r.Read()) list.Add(Read(r));
        return list;
    }

    private void Sweep(DateTimeOffset now)
    {
        using var cmd = _db.CreateCommand($"DELETE FROM {T} WHERE vence <= $1");
        cmd.Parameters.Add(new() { Value = now.ToUniversalTime() });
        cmd.ExecuteNonQuery();
    }

    private static PendingAction Read(NpgsqlDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2),
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(r.GetString(3)) ?? [],
        r.GetString(4), r.GetFieldValue<DateTimeOffset>(5), r.GetFieldValue<DateTimeOffset>(6));
}
