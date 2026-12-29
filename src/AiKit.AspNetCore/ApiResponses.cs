using AiKit.Extract;

namespace AiKit.AspNetCore;

// Respostas das rotas HTTP. São tipos (e não objetos anônimos) para o contrato OpenAPI sair do código que responde.

/// <summary>Deu certo e não há mais nada a dizer.</summary>
public sealed record OkResponse(bool Ok);

/// <summary>Configuração do painel do assistente. Quem não pode usar recebe só "enabled": false.</summary>
public sealed record AssistantConfigResponse(
    bool Enabled, string? AskUrl = null, string? HeaderName = null, string? Token = null, string? Title = null, string? Badge = null,
    string? ButtonLabel = null, string? Greeting = null, string? Notice = null, string? Placeholder = null, string? Color = null,
    Dictionary<string, string[]>? Suggestions = null, string? StageSelector = null, int MaxLength = 0, bool Feedback = false, string? Sources = null);

/// <summary>Avaliações recentes das respostas, já mascaradas.</summary>
public sealed record AssistantFeedbackResponse(int Total, int Ajudou, int NaoAjudou, IReadOnlyList<AssistantFeedback> Itens);

/// <summary>Token antifalsificação e folhas de revisão que o sistema tem.</summary>
public sealed record ReviewConfigResponse(string? Token, string? Header, IReadOnlyList<string> Sheets, int MinTextLength);

/// <summary>O que a revisão achou. "waiting": texto curto demais, a IA ainda não foi chamada.</summary>
public sealed record ReviewResponse(
    IReadOnlyList<ReviewFinding> Findings, IReadOnlyList<FieldSuggestion> Suggestions,
    IReadOnlyDictionary<string, string> Extracted, long Ms, bool Cached, bool Waiting);
