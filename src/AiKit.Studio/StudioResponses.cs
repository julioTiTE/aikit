using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiKit.Studio;

// Respostas das rotas do Studio que entram no contrato OpenAPI. As demais servem só à própria tela e podem mudar.

/// <summary>Versão, modelo e módulos ligados neste sistema.</summary>
public sealed record StudioInfoResponse(
    string? System, string? Version, string Environment, StudioChatInfo? Chat, StudioModelInfo? Embeddings, string? Pii,
    StudioModules Modules, StudioLinks Observability);

public sealed record StudioChatInfo(string Provider, string Model, bool Local);

public sealed record StudioModelInfo(string Provider, string Model);

public sealed record StudioModules(bool Chat, bool Assistant, bool Reviewer, bool Tools, bool Mcp, bool Agents, bool Observability);

public sealed record StudioLinks(string? Grafana, string? Jaeger);

/// <summary>Resposta do servidor de IA. Os campos ausentes não se aplicam ao caso (ex.: "models" quando ele não respondeu).</summary>
public sealed record StudioHealthResponse(
    bool? Ok,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Ms = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Models = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HasModel = null);

/// <summary>Uma ferramenta de leitura e o JSON Schema dos argumentos.</summary>
public sealed record StudioToolInfo(string Name, string Description, JsonElement Schema);

/// <summary>Histórico das avaliações (evals) lidas da pasta configurada.</summary>
public sealed record StudioEvalsResponse(string? Folder, IReadOnlyList<EvalRun> Runs);
