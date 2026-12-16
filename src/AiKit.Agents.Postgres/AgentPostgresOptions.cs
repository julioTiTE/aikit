namespace AiKit.Agents.Postgres;

/// <summary>Configuração em "AiKit:Agents:Postgres".</summary>
public sealed class AgentPostgresOptions
{
    public const string SectionName = "AiKit:Agents:Postgres";

    /// <summary>Connection string (variável de ambiente ou user-secrets; nunca no appsettings versionado).</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>Prefixo das tabelas: {prefixo}_propostas, {prefixo}_execucoes, {prefixo}_decisoes, {prefixo}_memoria.</summary>
    public string TablePrefix { get; set; } = "aikit_agente";

    /// <summary>Dias que a atividade (só metadados) fica guardada. As propostas somem ao decidir ou vencer.</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>Quantas execuções e propostas recentes entram na conta do painel.</summary>
    public int SnapshotRuns { get; set; } = 1000;
    public int SnapshotProposals { get; set; } = 2000;
}
