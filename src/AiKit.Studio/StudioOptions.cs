namespace AiKit.Studio;

/// <summary>Configuração do AiKit Studio (seção "AiKit:Studio" do appsettings).</summary>
public sealed class StudioOptions
{
    public const string Section = "AiKit:Studio";

    public bool Enabled { get; set; } = true;

    /// <summary>Endereço do painel no sistema.</summary>
    public string RoutePrefix { get; set; } = "/aikit/studio";

    /// <summary>
    /// Política de autorização do sistema exigida para abrir o Studio (ex.: "Administrador").
    /// Sem política: o Studio só abre na própria máquina (localhost), nunca pela rede.
    /// </summary>
    public string? Policy { get; set; }

    /// <summary>
    /// Pasta com os relatórios .json do AiKit.Eval (relativa à raiz do sistema); mais de uma, separe com ";".
    /// Alimenta a aba Evals e a métrica <c>aikit.eval.score</c> (alertas). Vazio: sem dados.
    /// </summary>
    public string? EvalResultsFolder { get; set; }

    /// <summary>Nome do sistema mostrado no topo do painel.</summary>
    public string SystemName { get; set; } = "AiKit";
}
