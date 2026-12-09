using AiKit.Core;
using System.Diagnostics;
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
/// </summary>
public sealed class McpToolBridge(IOptions<AiKitMcpOptions> options, ILogger<McpToolBridge> log)
{
    private readonly SemaphoreSlim slots = new(Math.Max(1, options.Value.MaxConcurrent));

    /// <summary>As ferramentas visíveis no MCP (respeita a lista "Tools" da configuração; nomes repetidos: vale o primeiro).</summary>
    public IReadOnlyList<AIFunction> Functions(IServiceProvider services)
    {
        var allow = options.Value.Tools;
        return services.GetServices<IAssistantToolset>()
            .SelectMany(t => t.CreateTools())
            .Where(f => allow.Count == 0 || allow.Contains(f.Name, StringComparer.OrdinalIgnoreCase))
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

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
        var name = request?.Name ?? "";
        var function = Functions(services).FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
        if (function is null)
            return Error($"Ferramenta \"{name}\" não existe neste servidor.");

        var client = services.GetService<IHttpContextAccessor>()?.HttpContext?.Items[McpAccess.ClientItem] as string ?? "?";
        var arguments = new AIFunctionArguments(
            request!.Arguments?.ToDictionary(kv => kv.Key, kv => (object?)kv.Value) ?? new Dictionary<string, object?>())
        {
            Services = services,
        };

        await slots.WaitAsync(ct);
        var sw = Stopwatch.StartNew();
        using var span = AiKitTelemetry.Start("aikit.tool " + function.Name);
        span?.SetTag("aikit.tool", function.Name);
        span?.SetTag("aikit.origin", "mcp");
        try
        {
            var result = await function.InvokeAsync(arguments, ct);
            AssistantTools.Measure(function.Name, "mcp", true, sw.Elapsed);
            // Auditoria: quem, qual ferramenta, quanto tempo. Nunca os argumentos (podem ter dado pessoal).
            log.LogInformation("MCP: {Client} chamou {Tool} em {Ms} ms", client, function.Name, sw.ElapsedMilliseconds);
            return new CallToolResult { Content = [new TextContentBlock { Text = AssistantTools.ResultText(result) ?? "" }] };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            AssistantTools.Measure(function.Name, "mcp", false, sw.Elapsed);
            span.Fail(ex);
            log.LogError(ex, "MCP: {Client} chamou {Tool} e falhou", client, function.Name);
            return Error("A ferramenta falhou. Tente de novo.");
        }
        finally
        {
            slots.Release();
        }
    }

    private static CallToolResult Error(string text) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = text }] };
}
