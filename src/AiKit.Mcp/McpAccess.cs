using AiKit.AspNetCore;

namespace AiKit.Mcp;

/// <summary>Quem está chamando o MCP: confere o "Authorization: Bearer" contra as chaves configuradas.</summary>
public static class McpAccess
{
    public const string ClientItem = "aikit.mcp.client";

    /// <summary>Devolve o nome do cliente dono da chave, ou null (a mesma regra do gRPC: <see cref="ClientKeys"/>).</summary>
    public static string? Authenticate(string? authorization, IReadOnlyDictionary<string, string> keys) =>
        ClientKeys.Authenticate(authorization, keys);
}
