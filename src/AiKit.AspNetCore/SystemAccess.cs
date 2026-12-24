using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AiKit.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AiKit.AspNetCore;

/// <summary>
/// Chave por cliente para quem chama de FORA da tela (MCP, gRPC): "Authorization: Bearer &lt;chave&gt;".
/// A regra é uma só para todos os protocolos.
/// </summary>
public static class ClientKeys
{
    /// <summary>Chave menor que isto é ignorada (fácil de adivinhar).</summary>
    public const int MinLength = 24;

    /// <summary>Devolve o nome do cliente dono da chave, ou null. Comparação em tempo constante (não vaza a chave pelo tempo).</summary>
    public static string? Authenticate(string? authorization, IReadOnlyDictionary<string, string> keys)
    {
        if (string.IsNullOrWhiteSpace(authorization) || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;

        var given = Encoding.UTF8.GetBytes(authorization["Bearer ".Length..].Trim());
        string? client = null;
        foreach (var (name, key) in keys)
        {
            if (!IsStrong(key)) continue;
            if (CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(key)))
                client = name;
        }
        return client;
    }

    public static bool IsStrong(string? key) => !string.IsNullOrWhiteSpace(key) && key.Length >= MinLength;

    /// <summary>A chamada veio desta máquina? Atrás de proxy, "local" não quer dizer local.</summary>
    public static bool IsLocal(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip)
        && !ctx.Request.Headers.ContainsKey("X-Forwarded-For");
}

/// <summary>Como terminou a chamada de uma ferramenta exposta. Text é o resultado ou a mensagem de erro (sem detalhe interno).</summary>
public sealed record ExposedToolResult(ExposedToolOutcome Outcome, string Text);

public enum ExposedToolOutcome { Ok, NotFound, Failed }

/// <summary>
/// As ferramentas de LEITURA (IAssistantToolset) para quem chama de fora: lista permitida, limite de chamadas ao mesmo
/// tempo, métrica e auditoria (quem, qual e quanto tempo; nunca os argumentos). Usado pelo MCP e pelo gRPC.
/// </summary>
/// <param name="origin">Nome do protocolo nas métricas ("mcp", "grpc").</param>
/// <param name="allow">Só estas ferramentas. Vazio = todas as registradas.</param>
public sealed class ExposedTools(string origin, IReadOnlyCollection<string> allow, int maxConcurrent, ILogger log)
{
    private readonly SemaphoreSlim _slots = new(Math.Max(1, maxConcurrent));

    /// <summary>As ferramentas visíveis (nomes repetidos: vale o primeiro).</summary>
    public IReadOnlyList<AIFunction> Functions(IServiceProvider services) =>
        services.GetServices<IAssistantToolset>()
            .SelectMany(t => t.CreateTools())
            .Where(f => allow.Count == 0 || allow.Contains(f.Name, StringComparer.OrdinalIgnoreCase))
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

    public async Task<ExposedToolResult> CallAsync(
        IServiceProvider services, string name, IDictionary<string, object?> values, string client, CancellationToken ct)
    {
        var function = Functions(services).FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
        if (function is null)
            return new(ExposedToolOutcome.NotFound, $"Ferramenta \"{name}\" não existe neste servidor.");

        var arguments = new AIFunctionArguments(values) { Services = services };
        await _slots.WaitAsync(ct);
        var sw = Stopwatch.StartNew();
        using var span = AiKitTelemetry.Start("aikit.tool " + function.Name);
        span?.SetTag("aikit.tool", function.Name);
        span?.SetTag("aikit.origin", origin);
        try
        {
            var result = await function.InvokeAsync(arguments, ct);
            AssistantTools.Measure(function.Name, origin, true, sw.Elapsed);
            // Auditoria: quem, qual ferramenta, quanto tempo. Nunca os argumentos (podem ter dado pessoal).
            log.LogInformation("{Origin}: {Client} chamou {Tool} em {Ms} ms", origin, client, function.Name, sw.ElapsedMilliseconds);
            return new(ExposedToolOutcome.Ok, AssistantTools.ResultText(result) ?? "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            AssistantTools.Measure(function.Name, origin, false, sw.Elapsed);
            span.Fail(ex);
            log.LogError(ex, "{Origin}: {Client} chamou {Tool} e falhou", origin, client, function.Name);
            return new(ExposedToolOutcome.Failed, "A ferramenta falhou. Tente de novo.");
        }
        finally
        {
            _slots.Release();
        }
    }
}
