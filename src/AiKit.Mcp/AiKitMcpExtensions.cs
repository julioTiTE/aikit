using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

namespace AiKit.Mcp;

public static class AiKitMcpExtensions
{
    /// <summary>
    /// Registra o servidor MCP do AiKit. As ferramentas vêm do que o sistema já registrou com
    /// AddAiKitAssistantTools (as mesmas do widget). Servidor HTTP sem estado: escala como qualquer API.
    /// </summary>
    public static IServiceCollection AddAiKitMcp(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AiKitMcpOptions>(configuration.GetSection(AiKitMcpOptions.Section));
        services.AddHttpContextAccessor();
        services.TryAddSingleton<McpToolBridge>();

        var name = configuration[$"{AiKitMcpOptions.Section}:ServerName"] ?? "AiKit";
        var version = typeof(AiKitMcpExtensions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0] ?? "1.0";

        services.AddMcpServer(o => o.ServerInfo = new Implementation { Name = name, Version = version })
            .WithHttpTransport(o => o.Stateless = true)
            .WithListToolsHandler((ctx, ct) =>
                ctx.Services!.GetRequiredService<McpToolBridge>().ListAsync(ctx.Services!, ct))
            .WithCallToolHandler((ctx, ct) =>
                ctx.Services!.GetRequiredService<McpToolBridge>().CallAsync(ctx.Services!, ctx.Params, ct));

        return services;
    }

    /// <summary>
    /// Publica o servidor MCP (padrão: /aikit/mcp) protegido por chave de cliente.
    /// Sem chave válida: 401. Sem nenhuma chave configurada: o MCP fica fechado (só localhost, se liberado).
    /// </summary>
    public static WebApplication MapAiKitMcp(this WebApplication app)
    {
        var o = app.Services.GetRequiredService<IOptions<AiKitMcpOptions>>().Value;
        if (!o.Enabled) return app;

        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AiKit.Mcp");
        var keys = o.Keys.Where(k => !string.IsNullOrWhiteSpace(k.Value)).ToDictionary(k => k.Key, k => k.Value);
        foreach (var weak in keys.Where(k => k.Value.Length < 24))
            log.LogWarning("MCP: a chave do cliente {Client} tem menos de 24 caracteres e foi ignorada", weak.Key);
        if (keys.Count(k => k.Value.Length >= 24) == 0)
            log.LogWarning("MCP: nenhuma chave configurada em AiKit:Mcp:Keys. {Estado}",
                o.AllowLocalhostWithoutKey ? "Só chamadas desta máquina serão aceitas." : "O servidor MCP vai recusar todas as chamadas.");

        // Porteiro: roda antes do endpoint MCP
        app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments(o.Path), branch => branch.Use(async (ctx, next) =>
        {
            var client = McpAccess.Authenticate(ctx.Request.Headers.Authorization, keys);
            if (client is null && o.AllowLocalhostWithoutKey && IsLocal(ctx))
                client = "localhost";
            if (client is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsJsonAsync(new { erro = "Chave do MCP ausente ou inválida (Authorization: Bearer <chave>)." });
                return;
            }
            ctx.Items[McpAccess.ClientItem] = client;
            await next();
        }));

        app.MapMcp(o.Path);
        log.LogInformation("MCP: servidor em {Path} com {Count} cliente(s) configurado(s)", o.Path, keys.Count);
        return app;
    }

    private static bool IsLocal(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip)
        && !ctx.Request.Headers.ContainsKey("X-Forwarded-For");   // atrás de proxy, "local" não quer dizer local
}
