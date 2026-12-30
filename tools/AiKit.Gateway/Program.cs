// AiKit.Gateway: a porta de entrada do servidor de IA.
//
//   [Notificações] [Metas] [Urgência] --(chave de cada sistema)--> :11500 AiKit.Gateway --> 127.0.0.1:11434 Ollama
//
// - O Ollama não tem senha. Com OLLAMA_HOST=127.0.0.1:11434 ele só aceita a própria máquina; quem vem da rede
//   passa por aqui e precisa de "Authorization: Bearer <chave do sistema>" (o AiKit manda isso com AiKit:Chat:ApiKey).
// - Só os endpoints de USO passam (conversar, gerar embeddings, listar modelos). Baixar, apagar ou criar modelos
//   pela rede fica bloqueado.
// - Log de cada chamada com o SISTEMA que chamou, o caminho, o status e o tempo (nunca o conteúdo).
// - Roda como serviço do Windows (sc.exe create) ou no console.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "AiKitGateway");

var ollama = builder.Configuration["Gateway:Ollama"] ?? "http://127.0.0.1:11434/";
var keys = builder.Configuration.GetSection("Gateway:Keys").Get<Dictionary<string, string>>() ?? new Dictionary<string, string>();
keys = keys.Where(k => !string.IsNullOrWhiteSpace(k.Value) && k.Value.Length >= 24)
           .ToDictionary(k => k.Key, k => k.Value);

// Só o que um sistema precisa para USAR a IA
string[] allowed = ["/api/chat", "/api/generate", "/api/embed", "/api/embeddings", "/api/tags", "/api/show", "/api/version", "/api/ps"];

builder.Services.AddReverseProxy().LoadFromMemory(
    [
        new RouteConfig
        {
            RouteId = "ollama",
            ClusterId = "ollama",
            Match = new RouteMatch { Path = "/api/{**resto}" },
        }
    ],
    [
        new ClusterConfig
        {
            ClusterId = "ollama",
            Destinations = new Dictionary<string, DestinationConfig> { ["local"] = new() { Address = ollama } },
            // resposta longa no processador passa de minutos: não cortar
            HttpRequest = new ForwarderRequestConfig { ActivityTimeout = TimeSpan.FromMinutes(10) },
        }
    ]);

var app = builder.Build();
var log = app.Logger;

if (keys.Count == 0)
    log.LogWarning("AiKit.Gateway: nenhuma chave em Gateway:Keys (mínimo 24 caracteres). Todas as chamadas serão recusadas.");
else
    log.LogInformation("AiKit.Gateway: {Total} sistema(s) com chave: {Sistemas}. Encaminhando para {Ollama}",
        keys.Count, string.Join(", ", keys.Keys), ollama);

// Saúde do gateway (sem chave): útil para monitorar
app.MapGet("/saude", () => Results.Json(new { ok = true, sistemas = keys.Count }));

app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value ?? "";
    if (path == "/saude") { await next(); return; }

    if (!allowed.Contains(path, StringComparer.OrdinalIgnoreCase))
    {
        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        log.LogWarning("Bloqueado {Metodo} {Caminho} de {Ip}", ctx.Request.Method, path, ctx.Connection.RemoteIpAddress);
        return;
    }

    var sistema = Identify(ctx.Request.Headers.Authorization.ToString(), keys);
    if (sistema is null)
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        log.LogWarning("Sem chave válida: {Caminho} de {Ip}", path, ctx.Connection.RemoteIpAddress);
        return;
    }

    ctx.Request.Headers.Remove("Authorization"); // o Ollama não precisa ver a chave
    var sw = Stopwatch.StartNew();
    await next();
    log.LogInformation("{Sistema} {Caminho} {Status} {Ms} ms", sistema, path, ctx.Response.StatusCode, sw.ElapsedMilliseconds);
});

app.MapReverseProxy();
app.Run();

// Compara em tempo constante (não dá para descobrir a chave medindo o tempo da resposta)
static string? Identify(string authorization, Dictionary<string, string> keys)
{
    const string prefix = "Bearer ";
    if (!authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
    var given = Encoding.UTF8.GetBytes(authorization[prefix.Length..].Trim());
    foreach (var (sistema, key) in keys)
    {
        var expected = Encoding.UTF8.GetBytes(key);
        if (given.Length == expected.Length && CryptographicOperations.FixedTimeEquals(given, expected))
            return sistema;
    }
    return null;
}
