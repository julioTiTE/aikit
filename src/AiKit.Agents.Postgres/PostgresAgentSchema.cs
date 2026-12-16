using System.Text.RegularExpressions;
using Npgsql;

namespace AiKit.Agents.Postgres;

/// <summary>Cria as tabelas uma vez (CREATE IF NOT EXISTS), na primeira chamada.</summary>
internal sealed partial class PostgresAgentSchema(NpgsqlDataSource db, AgentPostgresOptions o)
{
    private readonly object _lock = new();
    private bool _ready;

    public string Proposals { get; } = Valid(o.TablePrefix) + "_propostas";
    public string Runs { get; } = Valid(o.TablePrefix) + "_execucoes";
    public string Decisions { get; } = Valid(o.TablePrefix) + "_decisoes";
    public string Memory { get; } = Valid(o.TablePrefix) + "_memoria";

    public void Ensure()
    {
        if (_ready) return;
        lock (_lock)
        {
            if (_ready) return;
            using var cmd = db.CreateCommand($"""
                -- Propostas pendentes: TÊM dado pessoal (argumentos e resumo). Vivem só até a decisão ou o prazo.
                CREATE TABLE IF NOT EXISTS {Proposals} (
                    id          text PRIMARY KEY,
                    acao        text NOT NULL,
                    resumo      text NOT NULL,
                    argumentos  jsonb NOT NULL,
                    usuario     text NOT NULL,
                    criada      timestamptz NOT NULL,
                    vence       timestamptz NOT NULL
                );
                CREATE INDEX IF NOT EXISTS {Proposals}_usuario ON {Proposals} (usuario, criada);
                CREATE INDEX IF NOT EXISTS {Proposals}_vence ON {Proposals} (vence);

                -- Atividade (estação Agentes): SÓ metadados. Nunca mensagem, argumento ou resumo.
                CREATE TABLE IF NOT EXISTS {Runs} (
                    id          text PRIMARY KEY,
                    em          timestamptz NOT NULL,
                    usuario     text NOT NULL,
                    rota        text NULL,
                    rota_score  double precision NULL,
                    passos      jsonb NOT NULL,
                    propostas   jsonb NOT NULL,
                    desfecho    text NOT NULL,
                    ms          bigint NOT NULL
                );
                CREATE INDEX IF NOT EXISTS {Runs}_em ON {Runs} (em);

                CREATE TABLE IF NOT EXISTS {Decisions} (
                    id          text PRIMARY KEY,
                    acao        text NOT NULL,
                    usuario     text NOT NULL,
                    rota        text NULL,
                    criada      timestamptz NOT NULL,
                    vence       timestamptz NOT NULL,
                    status      text NOT NULL,
                    decidida    timestamptz NULL,
                    exec_ms     bigint NULL
                );
                CREATE INDEX IF NOT EXISTS {Decisions}_criada ON {Decisions} (criada);

                -- Memória de longo prazo: o texto que o operador pediu para lembrar (filtrado de dado pessoal), com prazo.
                CREATE TABLE IF NOT EXISTS {Memory} (
                    id          text PRIMARY KEY,
                    usuario     text NOT NULL,
                    texto       text NOT NULL,
                    criada      timestamptz NOT NULL,
                    vence       timestamptz NOT NULL
                );
                CREATE INDEX IF NOT EXISTS {Memory}_usuario ON {Memory} (usuario, criada);
                CREATE INDEX IF NOT EXISTS {Memory}_vence ON {Memory} (vence);
                """);
            cmd.ExecuteNonQuery();
            _ready = true;
        }
    }

    /// <summary>O prefixo vai direto no SQL: só letras, números e _ (nada de injeção pelo appsettings).</summary>
    public static string Valid(string prefix) =>
        Identifier().IsMatch(prefix) ? prefix
            : throw new ArgumentException($"AiKit:Agents:Postgres:TablePrefix \"{prefix}\" inválido: use só letras minúsculas, números e _.");

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,40}$")]
    private static partial Regex Identifier();
}
