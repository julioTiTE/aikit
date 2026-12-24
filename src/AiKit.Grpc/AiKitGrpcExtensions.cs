using System.Net;
using AiKit.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.Grpc;

public static class AiKitGrpcExtensions
{
    /// <summary>
    /// Registra o gRPC do AiKit. Desligado (padrão), não registra nada. As ferramentas vêm do AddAiKitAssistantTools e o
    /// assistente, do AddAiKitAssistant: os mesmos da tela.
    /// </summary>
    public static IServiceCollection AddAiKitGrpc(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(AiKitGrpcOptions.Section);
        services.Configure<AiKitGrpcOptions>(section);
        var o = section.Get<AiKitGrpcOptions>() ?? new AiKitGrpcOptions();
        if (!o.Enabled) return services;

        services.AddHttpContextAccessor();
        services.AddSingleton<GrpcToolBridge>();
        services.AddSingleton<KeyInterceptor>();
        // O porteiro vale só para os serviços do AiKit: outros serviços gRPC do sistema seguem com as regras deles
        services.AddGrpc()
            .AddServiceOptions<GrpcAssistant>(Limits)
            .AddServiceOptions<GrpcTools>(Limits);

        if (o.Port > 0)
        {
            // Sem TLS, HTTP/2 precisa de uma porta só dele. As outras portas do sistema não mudam.
            services.Configure<KestrelServerOptions>(k => k.ConfigureEndpointDefaults(e =>
            {
                if (e.EndPoint is IPEndPoint ip && ip.Port == o.Port) e.Protocols = HttpProtocols.Http2;
            }));
            services.AddSingleton<IStartupFilter>(new OnlyGrpcOnPort(o.Port));
        }
        return services;

        static void Limits(global::Grpc.AspNetCore.Server.GrpcServiceOptions s)
        {
            s.Interceptors.Add<KeyInterceptor>();
            s.MaxReceiveMessageSize = 256 * 1024;   // pergunta e argumentos são curtos
            s.EnableDetailedErrors = false;         // exceção interna nunca vai para o cliente
        }
    }

    /// <summary>Publica o gRPC (e abre a porta dele). Desligado, não faz nada.</summary>
    public static WebApplication MapAiKitGrpc(this WebApplication app)
    {
        var o = app.Services.GetRequiredService<IOptions<AiKitGrpcOptions>>().Value;
        if (!o.Enabled) return app;
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AiKit.Grpc");

        foreach (var weak in o.Keys.Where(k => !ClientKeys.IsStrong(k.Value)))
            log.LogWarning("gRPC: a chave do sistema {Client} tem menos de {Min} caracteres e foi ignorada", weak.Key, ClientKeys.MinLength);
        if (!o.Keys.Any(k => ClientKeys.IsStrong(k.Value)))
            log.LogWarning("gRPC: nenhuma chave configurada em AiKit:Grpc:Keys. {Estado}",
                o.AllowLocalhostWithoutKey ? "Só chamadas desta máquina serão aceitas." : "O gRPC vai recusar todas as chamadas.");

        if (o.Port > 0)
        {
            if (app.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
                // Com Kestrel:Endpoints, o Kestrel ignora as demais URLs: a porta precisa ser declarada lá
                log.LogWarning("gRPC: este sistema define Kestrel:Endpoints. Declare lá a porta {Port} com Protocols = Http2; sem isso, ela não abre", o.Port);
            else
                AddPort(app, o);
            if (o.Host is not ("localhost" or "127.0.0.1" or "[::1]"))
                log.LogWarning("gRPC: a porta {Port} aceita chamadas de outras máquinas SEM TLS. Use só em rede interna protegida, ou Port = 0 com HTTPS", o.Port);
        }

        app.MapGrpcService<GrpcAssistant>().AllowAnonymous();   // quem autentica é a chave (KeyInterceptor)
        app.MapGrpcService<GrpcTools>().AllowAnonymous();
        log.LogInformation("gRPC: ligado ({Onde}), {Count} sistema(s) com chave",
            o.Port > 0 ? $"porta {o.Port}" : "portas HTTPS do sistema", o.Keys.Count(k => ClientKeys.IsStrong(k.Value)));
        return app;
    }

    /// <summary>
    /// Acrescenta a porta sem perder as que o sistema já usa. O host só lê ASPNETCORE_URLS / HTTP_PORTS quando
    /// app.Urls está vazio; por isso elas são copiadas antes, na mesma ordem de prioridade do ASP.NET Core.
    /// </summary>
    private static void AddPort(WebApplication app, AiKitGrpcOptions o)
    {
        if (app.Urls.Count == 0)
            foreach (var url in CurrentUrls(app.Configuration)) app.Urls.Add(url);
        app.Urls.Add($"http://{o.Host}:{o.Port}");
    }

    internal static IReadOnlyList<string> CurrentUrls(IConfiguration c)
    {
        static string[] Split(string? s) => (s ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var urls = Split(c[WebHostDefaults.ServerUrlsKey]);
        if (urls.Length > 0) return urls;
        urls = [.. Split(c[WebHostDefaults.HttpPortsKey]).Select(p => $"http://*:{p}"), .. Split(c[WebHostDefaults.HttpsPortsKey]).Select(p => $"https://*:{p}")];
        return urls.Length > 0 ? urls : ["http://localhost:5000"];
    }

    /// <summary>
    /// Na porta do gRPC só passa chamada gRPC. Sem isto, abrir a porta para a rede publicaria também as telas e as
    /// rotas do sistema. É um IStartupFilter para rodar antes de qualquer middleware do Program.cs.
    /// </summary>
    private sealed class OnlyGrpcOnPort(int port) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (ctx, following) =>
            {
                if (ctx.Connection.LocalPort == port
                    && ctx.Request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) != true)
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await following();
            });
            next(app);
        };
    }
}
