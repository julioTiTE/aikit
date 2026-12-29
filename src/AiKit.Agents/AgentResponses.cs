namespace AiKit.Agents;

// Respostas das rotas do agente (tipos, para o contrato OpenAPI sair do código que responde)

/// <summary>O que o agente atende e o token antifalsificação para as chamadas que alteram estado.</summary>
public sealed record AgentConfigResponse(
    string? Token, string? Header, bool Router, IReadOnlyList<AgentRouteInfo> Routes, IReadOnlyList<AgentActionInfo> Actions,
    int ApprovalMinutes, AgentMemoryInfo? Memory);

/// <summary>Um especialista do roteador e as ferramentas que ele pode usar.</summary>
public sealed record AgentRouteInfo(string Name, string Description, IReadOnlyList<string> Tools);

/// <summary>Uma ação que altera dados: o agente só propõe; quem executa é a aprovação.</summary>
public sealed record AgentActionInfo(string Name, string Description);

/// <summary>Prazo e limite da memória de longo prazo.</summary>
public sealed record AgentMemoryInfo(int Days, int MaxItems);

/// <summary>Algo que o operador pediu para o agente lembrar.</summary>
public sealed record AgentMemoryView(string Id, string Texto, DateTimeOffset Criada, DateTimeOffset Vence);

/// <summary>Quantas lembranças foram apagadas.</summary>
public sealed record AgentMemoryCleared(bool Ok, int Apagadas);
