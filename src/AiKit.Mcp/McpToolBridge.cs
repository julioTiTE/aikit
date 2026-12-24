using AiKit.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

namespace AiKit.Mcp;

/// <summary>
/// A ponte: as ferramentas que o sistema já registrou para o assistente (IAssistantToolset) viram ferramentas MCP.
/// Escreveu a ferramenta uma vez, ela funciona no widget, num agente e em qualquer cliente MCP.
/// Lista permitida, limite e auditoria ficam em <see cref="ExposedTools"/> (as mesmas regras do gRPC).
/// </summary>
public sealed class McpToolBridge(IOptions<AiKitMcpOptions> options, ILogger<McpToolBridge> log)
{
    private readonly ExposedTools tools = new("mcp", options.Value.Tools, options.Value.MaxConcurrent, log);

    /// <summary>As ferramentas visíveis no MCP (respeita a lista "Tools" da configuração; nomes repetidos: vale o primeiro).</summary>
    public IReadOnlyList<AIFunction> Functions(IServiceProvider services) => tools.Functions(services);

    public ValueTask<ListToolsResult> ListAsync(IServiceProvider services, CancellationToken ct) =>
        ValueTask.FromResult(new ListToolsResult
        {
            Tools = Functions(services).Select(f => new Tool
            {
                Name = f.Name,
                Description = f.Description,
                InputSchema = f.JsonSchema,
                // Regra do kit: ferramentas do assistente são de LEITURA
                Annotations = new ToolAnnotations { ReadOnlyHint = true, DestructiveHint = false },
            }).ToList(),
        });

    public async ValueTask<CallToolResult> CallAsync(IServiceProvider services, CallToolRequestParams? request, CancellationToken ct)
    {
        var client = services.GetService<IHttpContextAccessor>()?.HttpContext?.Items[McpAccess.ClientItem] as string ?? "?";
        var values = request?.Arguments?.ToDictionary(kv => kv.Key, kv => (object?)kv.Value) ?? new Dictionary<string, object?>();
        var result = await tools.CallAsync(services, request?.Name ?? "", values, client, ct);
        return new CallToolResult
        {
            IsError = result.Outcome == ExposedToolOutcome.Ok ? null : true,
            Content = [new TextContentBlock { Text = result.Text }],
        };
    }
}
