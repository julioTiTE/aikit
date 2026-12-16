using Npgsql;

namespace AiKit.Agents.Postgres;

/// <summary>
/// Memória de longo prazo em PostgreSQL: vale entre réplicas e sobrevive a reinício.
/// <b>LGPD:</b> a linha tem o texto que o operador ditou (já filtrado de dado pessoal); some no prazo
/// (<see cref="AgentMemoryOptions.Days"/>) ou quando ele apaga. Sem busca vetorial de propósito: são poucas lembranças
/// por operador (<see cref="AgentMemoryOptions.MaxItems"/>) e todas entram nas instruções.
/// </summary>
public sealed class PostgresAgentMemory : IAgentMemory
{
    private readonly NpgsqlDataSource _db;
    private readonly PostgresAgentSchema _schema;
    private string T => _schema.Memory;

    internal PostgresAgentMemory(NpgsqlDataSource db, PostgresAgentSchema schema) => (_db, _schema) = (db, schema);

    public PostgresAgentMemory(NpgsqlDataSource db, AgentPostgresOptions options) : this(db, new PostgresAgentSchema(db, options)) { }

    public IReadOnlyList<AgentMemoryItem> List(string user, DateTimeOffset now)
    {
        _schema.Ensure();
        using (var sweep = _db.CreateCommand($"DELETE FROM {T} WHERE vence <= $1"))
        {
            sweep.Parameters.Add(new() { Value = now.ToUniversalTime() });
            sweep.ExecuteNonQuery();
        }
        using var cmd = _db.CreateCommand($"SELECT id, usuario, texto, criada, vence FROM {T} WHERE usuario = $1 ORDER BY criada");
        cmd.Parameters.Add(new() { Value = user });
        using var r = cmd.ExecuteReader();
        var list = new List<AgentMemoryItem>();
        while (r.Read())
            list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2),
                new DateTimeOffset(r.GetDateTime(3), TimeSpan.Zero), new DateTimeOffset(r.GetDateTime(4), TimeSpan.Zero)));
        return list;
    }

    public void Save(AgentMemoryItem m)
    {
        _schema.Ensure();
        using var cmd = _db.CreateCommand($"INSERT INTO {T} (id, usuario, texto, criada, vence) VALUES ($1, $2, $3, $4, $5)");
        cmd.Parameters.Add(new() { Value = m.Id });
        cmd.Parameters.Add(new() { Value = m.User });
        cmd.Parameters.Add(new() { Value = m.Text });
        cmd.Parameters.Add(new() { Value = m.CreatedAt.ToUniversalTime() });
        cmd.Parameters.Add(new() { Value = m.ExpiresAt.ToUniversalTime() });
        cmd.ExecuteNonQuery();
    }

    public bool Forget(string user, string id)
    {
        _schema.Ensure();
        using var cmd = _db.CreateCommand($"DELETE FROM {T} WHERE id = $1 AND usuario = $2");
        cmd.Parameters.Add(new() { Value = id });
        cmd.Parameters.Add(new() { Value = user });
        return cmd.ExecuteNonQuery() > 0;
    }

    public int ForgetAll(string user)
    {
        _schema.Ensure();
        using var cmd = _db.CreateCommand($"DELETE FROM {T} WHERE usuario = $1");
        cmd.Parameters.Add(new() { Value = user });
        return cmd.ExecuteNonQuery();
    }
}
