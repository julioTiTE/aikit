using System.Text.Json;
using AiKit.AspNetCore;
using AiKit.Grpc.V1;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.Grpc;

/// <summary>O assistente por gRPC: os mesmos eventos do painel, com tipos e com códigos de erro do gRPC.</summary>
internal sealed class GrpcAssistant(IServiceProvider services, IOptions<AiKitGrpcOptions> options) : AssistantService.AssistantServiceBase
{
    public override async Task Ask(AskRequest request, IServerStreamWriter<AskResponse> stream, ServerCallContext context)
    {
        if (!options.Value.Assistant || services.GetService<AssistantEngine>() is not { } engine)
            throw Fail(StatusCode.Unimplemented, "O assistente não está disponível por gRPC neste servidor.");

        var ct = context.CancellationToken;   // cobre o cliente que desistiu e o prazo (deadline) dele
        var gate = services.GetRequiredService<AssistantGate>();
        if (!gate.TryCount(context.GetHttpContext().User.Identity!.Name!, options.Value.AsksPerMinute))
            throw Fail(StatusCode.ResourceExhausted, "Muitas perguntas em sequência. Aguarde um minuto.");

        // Mesma fila do painel: o servidor de IA é um só
        using var slot = gate.TryEnterNow() ?? await gate.WaitAsync(ct)
            ?? throw Fail(StatusCode.ResourceExhausted, "O assistente está ocupado. Tente de novo em instantes.");

        await foreach (var ev in engine.AskAsync(request.Question, request.Stage, ct))
            if (Convert(ev) is { } message)
                await stream.WriteAsync(message, ct);
    }

    /// <summary>Evento do motor → mensagem do contrato. Erro vira status do gRPC; tipo novo e desconhecido é ignorado.</summary>
    internal static AskResponse? Convert(AssistantEvent ev)
    {
        switch (ev.Type)
        {
            case "stage": return new AskResponse { Stage = ev.Data as string ?? "" };
            case "token": return new AskResponse { Token = ev.Data as string ?? "" };
            case "sources":
                var sources = new Sources();
                foreach (var s in ev.Data as IEnumerable<AssistantSource> ?? [])
                    sources.Items.Add(new Source { Number = s.Number, Name = s.Name, Excerpt = s.Excerpt });
                return new AskResponse { Sources = sources };
            case "privacy":
                var privacy = new Privacy();
                if (Property(ev.Data, "types") is { ValueKind: JsonValueKind.Array } types)
                    privacy.Types_.AddRange(types.EnumerateArray().Select(t => t.GetString() ?? ""));
                return new AskResponse { Privacy = privacy };
            case "done":
                return new AskResponse
                {
                    Done = new Done
                    {
                        Refusal = Property(ev.Data, "refusal")?.ValueKind == JsonValueKind.True,
                        Cached = Property(ev.Data, "cached")?.ValueKind == JsonValueKind.True,
                        Tool = Property(ev.Data, "tool") is { ValueKind: JsonValueKind.String } tool ? tool.GetString()! : "",
                    },
                };
            case "error":
                throw Fail(ev.Code switch
                {
                    AssistantErrors.Invalid => StatusCode.InvalidArgument,
                    AssistantErrors.Budget => StatusCode.ResourceExhausted,
                    AssistantErrors.Blocked => StatusCode.FailedPrecondition,
                    _ => StatusCode.Unavailable,
                }, ev.Data as string ?? "Não foi possível responder agora.");
            default: return null;
        }
    }

    // privacy e done são objetos anônimos no motor (viram JSON no painel)
    private static JsonElement? Property(object? data, string name) =>
        data is not null && JsonSerializer.SerializeToElement(data) is { ValueKind: JsonValueKind.Object } json
        && json.TryGetProperty(name, out var value) ? value : null;

    internal static RpcException Fail(StatusCode code, string message) => new(new Status(code, message));
}

/// <summary>As ferramentas de leitura por gRPC, com as mesmas regras do MCP (<see cref="ExposedTools"/>).</summary>
internal sealed class GrpcTools(IServiceProvider services, GrpcToolBridge bridge) : ToolsService.ToolsServiceBase
{
    public override Task<ListToolsResponse> ListTools(ListToolsRequest request, ServerCallContext context)
    {
        var response = new ListToolsResponse();
        foreach (var f in bridge.Tools.Functions(services))
            response.Tools.Add(new Tool { Name = f.Name, Description = f.Description, InputSchemaJson = f.JsonSchema.GetRawText() });
        return Task.FromResult(response);
    }

    public override async Task<CallToolResponse> CallTool(CallToolRequest request, ServerCallContext context)
    {
        var client = context.GetHttpContext().User.Identity!.Name!["grpc:".Length..];
        var result = await bridge.Tools.CallAsync(services, request.Name, Arguments(request.ArgumentsJson), client, context.CancellationToken);
        return result.Outcome switch
        {
            ExposedToolOutcome.Ok => new CallToolResponse { Text = result.Text },
            // Sem repetir o nome recebido: o gRPC grava a mensagem de erro no log, e o nome é texto livre de quem chama
            ExposedToolOutcome.NotFound => throw GrpcAssistant.Fail(StatusCode.NotFound, "Essa ferramenta não existe ou não está liberada neste servidor."),
            _ => throw GrpcAssistant.Fail(StatusCode.Internal, result.Text),
        };
    }

    private static Dictionary<string, object?> Arguments(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            if (JsonSerializer.Deserialize<JsonElement>(json) is { ValueKind: JsonValueKind.Object } o)
                return o.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { }   // inválido ou com nome repetido
        // Sem repetir o texto recebido: pode ter dado pessoal
        throw GrpcAssistant.Fail(StatusCode.InvalidArgument, "arguments_json precisa ser um objeto JSON válido, sem nomes repetidos.");
    }
}

/// <summary>Uma instância por aplicação: o limite de ferramentas ao mesmo tempo vale para todos os clientes juntos.</summary>
internal sealed class GrpcToolBridge(IOptions<AiKitGrpcOptions> options, ILogger<GrpcToolBridge> log)
{
    public ExposedTools Tools { get; } = new("grpc", options.Value.Tools, options.Value.MaxConcurrent, log);
}
