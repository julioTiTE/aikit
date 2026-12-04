using System.Security.Cryptography;
using System.Text;

namespace AiKit.Mcp;

/// <summary>Quem está chamando o MCP: confere o "Authorization: Bearer" contra as chaves configuradas.</summary>
public static class McpAccess
{
    public const string ClientItem = "aikit.mcp.client";

    /// <summary>Devolve o nome do cliente dono da chave, ou null. Comparação em tempo constante (não vaza a chave pelo tempo).</summary>
    public static string? Authenticate(string? authorization, IReadOnlyDictionary<string, string> keys)
    {
        if (string.IsNullOrWhiteSpace(authorization) || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;

        var given = Encoding.UTF8.GetBytes(authorization["Bearer ".Length..].Trim());
        string? client = null;
        foreach (var (name, key) in keys)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length < 24) continue;   // chave fraca: ignorada
            if (CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(key)))
                client = name;
        }
        return client;
    }
}
