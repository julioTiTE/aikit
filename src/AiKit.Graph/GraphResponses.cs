namespace AiKit.Graph;

// Respostas das rotas do grafo (tipos, para o contrato OpenAPI sair do código que responde)

/// <summary>Um item do sistema: tabela, coluna, tela, regra, mensagem, método…</summary>
public sealed record GraphItem(string Id, string Tipo, string Nome, string Fonte, string? Detalhe)
{
    public static GraphItem From(GraphNode n) => new(n.Id, n.Kind, n.Name, n.Source, n.Detail);
}

/// <summary>Situação do grafo. "erro" preenchido: a montagem falhou.</summary>
public sealed record GraphStatusResponse(
    bool Pronto, string? Erro, int Itens, int Relacoes, IReadOnlyDictionary<string, int> Tipos, DateTimeOffset MontadoEm, int Arquivos, int Descartadas);

/// <summary>O que quebra se o alvo mudar, com o caminho até cada item.</summary>
public sealed record GraphImpactResponse(GraphItem Alvo, IReadOnlyList<GraphImpactItem> Itens, bool Cortado, int Profundidade, string Texto);

/// <summary>Um item afetado: a quantos passos do alvo está e por quais relações se chega nele.</summary>
public sealed record GraphImpactItem(GraphItem No, int Nivel, IReadOnlyList<GraphPathStep> Caminho);

public sealed record GraphPathStep(string Tipo, string Via);

/// <summary>Do que o item depende e quem depende dele (um passo).</summary>
public sealed record GraphRelationsResponse(GraphItem No, IReadOnlyList<GraphRelation> DependeDe, IReadOnlyList<GraphRelation> UsadoPor);

public sealed record GraphRelation(string Tipo, GraphItem No);
