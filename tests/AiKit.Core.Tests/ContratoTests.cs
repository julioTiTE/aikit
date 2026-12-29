extern alias exemplo;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using AiKit.AspNetCore;
using AiKit.Core.Governance;
using AiKit.OpenApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;

namespace AiKit.Core.Tests;

/// <summary>R11: o contrato OpenAPI sai das rotas de verdade (o exemplo inteiro sobe dentro do teste, sem IA) e diz a verdade.</summary>
public class ContratoTests(ContratoTests.Exemplo exemplo) : IClassFixture<ContratoTests.Exemplo>
{
    // Fora do contrato DE PROPÓSITO. Rota nova que não estiver no contrato nem aqui derruba o teste.
    private static readonly string[] ForaDoContrato =
    [
        "/aikit/mcp",                                  // MCP: o protocolo já descreve as ferramentas
        "/aikit/revisor/review.js",                    // arquivos das telas
        "/aikit/studio", "/aikit/studio/assets/{file}",
        "/aikit/studio/api/assistant", "/aikit/studio/api/tools/{name}", "/aikit/studio/api/review/example", "/aikit/studio/api/review",
        "/aikit/studio/api/sheets/check", "/aikit/studio/api/sheets", "/aikit/studio/api/agents",   // só a tela do Studio usa
        "/openapi.json", "/swagger", "/swagger/{**arquivo}",
    ];

    [Fact]
    public async Task Toda_rota_esta_no_contrato_ou_na_lista_de_fora()
    {
        var contrato = (await exemplo.Contrato())["paths"]!.AsObject()
            .SelectMany(p => p.Value!.AsObject().Select(m => $"{m.Key.ToUpperInvariant()} {p.Key}")).ToHashSet();

        var faltando = new List<string>();
        foreach (var e in exemplo.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>())
        {
            var rota = "/" + (e.RoutePattern.RawText ?? "").Trim('/');
            if (ForaDoContrato.Contains(rota)) continue;
            foreach (var metodo in e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["?"])
                if (!contrato.Contains($"{metodo} {rota}")) faltando.Add($"{metodo} {rota}");
        }
        Assert.True(faltando.Count == 0, "Rota sem contrato. Documente com .WithAccess(…).Operation(…).Produces<…>() ou, se for interna, "
            + "use .ExcludeFromDescription() e ponha em ForaDoContrato:\n" + string.Join("\n", faltando.Distinct()));
    }

    [Fact]
    public async Task Contrato_e_3_1_valido_com_nome_erro_e_acesso_em_cada_rota()
    {
        var json = (await exemplo.Contrato()).ToJsonString();
        var lido = OpenApiDocument.Parse(json, "json");
        Assert.Empty(lido.Diagnostic!.Errors);
        Assert.Equal(OpenApiSpecVersion.OpenApi3_1, lido.Diagnostic.SpecificationVersion);

        var operacoes = lido.Document!.Paths.SelectMany(p => p.Value.Operations!.Values).ToList();
        Assert.Equal(operacoes.Count, operacoes.Select(o => o.OperationId).Where(id => !string.IsNullOrEmpty(id)).Distinct().Count());
        foreach (var o in operacoes)
        {
            Assert.False(string.IsNullOrWhiteSpace(o.Summary), o.OperationId);
            Assert.True(o.Extensions!.ContainsKey("x-aikit-acesso"), o.OperationId);
            // Resposta de sucesso sempre com tipo, e erro sempre no formato único (a saúde responde texto)
            Assert.Contains(o.Responses!, r => r.Key.StartsWith('2') && r.Value.Content is { Count: > 0 });
            if (o.OperationId != "saude")
                Assert.All(o.Responses!.Where(r => r.Key[0] is '4' or '5'), r => Assert.Equal([ApiProblems.ContentType], r.Value.Content!.Keys));
        }
        Assert.Equal(["chavePorSistema", "cookieAntifalsificacao", "loginDoSistema", "tokenAntifalsificacao"],
            lido.Document.Components!.SecuritySchemes!.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Mudança no contrato aparece no PR como diferença em docs/openapi.json. Se foi de propósito, regrave:
    /// <c>$env:AIKIT_GRAVAR_CONTRATO=1; dotnet test tests/AiKit.Core.Tests --filter ContratoTests</c>
    /// </summary>
    [Fact]
    public async Task Contrato_nao_muda_sem_querer()
    {
        var doc = await exemplo.Contrato();
        doc["info"]!["version"] = "0.0.0";   // a versão muda a cada publicação e não é mudança de contrato
        // O ASP.NET põe no nome deste cookie um código que depende da pasta do sistema: no arquivo fica só a parte fixa
        doc["components"]!["securitySchemes"]!["cookieAntifalsificacao"]!["name"] = ".AspNetCore.Antiforgery";
        var atual = doc.ToJsonString(new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            .ReplaceLineEndings("\n") + "\n";
        var arquivo = Path.Combine(Raiz(), "docs", "openapi.json");
        if (Environment.GetEnvironmentVariable("AIKIT_GRAVAR_CONTRATO") == "1") File.WriteAllText(arquivo, atual);
        Assert.True(File.Exists(arquivo) && File.ReadAllText(arquivo).ReplaceLineEndings("\n") == atual,
            "O contrato mudou. Se foi de propósito, regrave docs/openapi.json (AIKIT_GRAVAR_CONTRATO=1) e confira a diferença no PR.");
    }

    // ───────── o que a rota responde é o que o contrato promete ─────────

    [Theory]
    [InlineData("/health")]
    [InlineData("/aikit/agente/config")]
    [InlineData("/aikit/agente/pending")]
    [InlineData("/aikit/agente/memoria")]
    [InlineData("/aikit/agente/fluxos")]
    [InlineData("/aikit/revisor/config")]
    [InlineData("/aikit/grafo/status")]
    [InlineData("/aikit/grafo/buscar", "?q=ficha")]
    [InlineData("/aikit/grafo/impacto", "?alvo=ficha.data_nascimento")]
    [InlineData("/aikit/grafo/relacoes", "?alvo=ficha.data_nascimento")]
    [InlineData("/aikit/grafo/impacto", "?alvo=nao_existe_isso", 404)]
    [InlineData("/aikit/studio/api/info")]
    [InlineData("/aikit/studio/api/health")]
    [InlineData("/aikit/studio/api/tools")]
    [InlineData("/aikit/studio/api/evals")]
    [InlineData("/api/rag/fila")]
    [InlineData("/api/rag/sources")]
    [InlineData("/api/playground/info")]
    public async Task Leitura_responde_o_que_o_contrato_diz(string rota, string busca = "", int status = 200)
    {
        await exemplo.EsperarGrafo();
        await Conferir(await exemplo.Local().GetAsync(rota + busca), "get", rota, status);
    }

    [Theory]
    [InlineData("post", "/aikit/agente/run", """{"message":""}""", 400, "invalida")]
    [InlineData("post", "/aikit/agente/run", "{quebrado", 400, "invalida")]
    [InlineData("post", "/aikit/agente/approve/{id}", "{}", 409, "nao_executado")]
    [InlineData("post", "/aikit/agente/reject/{id}", "{}", 409, "nao_executado")]
    [InlineData("delete", "/aikit/agente/memoria/{id}", null, 404, "nao_encontrado")]
    [InlineData("delete", "/aikit/agente/memoria", null, 200, null)]
    [InlineData("post", "/aikit/agente/fluxos/{nome}", """{"dados":{}}""", 400, "invalida")]
    [InlineData("post", "/aikit/agente/fluxos/{id}/aprovar", "{}", 409, "nao_executado")]
    [InlineData("post", "/aikit/revisor/{sheet}", """{"text":"oi"}""", 404, "nao_encontrado")]
    [InlineData("post", "/api/rag/ingest/fila", """{"source":"","text":""}""", 400, "invalida")]
    [InlineData("post", "/api/rag/ask", """{"question":"Qual o prazo?"}""", 503, "indisponivel")]   // sem servidor de IA
    public async Task Escrita_e_erros_respondem_o_que_o_contrato_diz(string metodo, string rota, string? corpo, int status, string? codigo)
    {
        var http = exemplo.Local();
        var pedido = new HttpRequestMessage(new(metodo.ToUpperInvariant()), rota.Replace("{id}", "x").Replace("{nome}", "x").Replace("{sheet}", "x"));
        if (corpo is not null) pedido.Content = new StringContent(corpo, Encoding.UTF8, "application/json");
        await Token(http, pedido);

        var no = await Conferir(await http.SendAsync(pedido), metodo, rota, status);
        Assert.Equal(codigo, (string?)no?["codigo"]);
        if (codigo is null) return;
        Assert.Equal(status, (int)no!["status"]!);
        Assert.Equal((string?)no["detail"], (string?)no["erro"]);   // telas anteriores à 0.22 leem "erro"
    }

    [Fact]
    public async Task Sem_token_antifalsificacao_e_sessao_expirada()
    {
        var r = await exemplo.Local().PostAsJsonAsync("/aikit/agente/run", new { message = "oi" });
        Assert.Equal("sessao_expirada", await Codigo(r, 400));
    }

    [Fact]
    public async Task Metodo_ou_tipo_de_corpo_errado_tambem_vem_padronizado()
    {
        Assert.Equal("invalida", await Codigo(await exemplo.Local().PostAsync("/api/rag/ask", new StringContent("oi")), 415));
        Assert.Equal("invalida", await Codigo(await exemplo.Local().DeleteAsync("/aikit/grafo/status"), 405));
    }

    [Theory]
    [InlineData("/openapi.json")]
    [InlineData("/swagger")]
    [InlineData("/swagger/index.html")]
    [InlineData("/swagger/swagger-ui.css")]
    [InlineData("/aikit/grafo/status")]
    [InlineData("/aikit/studio/api/info")]
    public async Task Sem_politica_so_abre_na_propria_maquina(string rota)
    {
        var fora = exemplo.CreateClient();
        fora.DefaultRequestHeaders.Add("X-Forwarded-For", "10.0.0.9");
        Assert.Equal("so_local", await Codigo(await fora.GetAsync(rota), 403));
        Assert.Equal(HttpStatusCode.OK, (await exemplo.Local().GetAsync(rota)).StatusCode);
    }

    [Fact]
    public async Task Desligado_nao_cria_rota()
    {
        await using var app = await Mini(new());
        Assert.Equal(HttpStatusCode.NotFound, (await app.GetTestClient().GetAsync("/openapi.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.GetTestClient().GetAsync("/swagger/index.html")).StatusCode);
    }

    // ───────── num sistema qualquer: assistente, política e rotas do próprio sistema ─────────

    [Fact]
    public async Task Com_politica_o_contrato_diz_e_quem_nao_entrou_recebe_401_padronizado()
    {
        await using var app = await Mini(new() { ["AiKit:OpenApi:Enabled"] = "true", ["AiKit:OpenApi:Policy"] = "ti", ["AiKit:OpenApi:Login"] = "Bearer" });
        var anonimo = app.GetTestClient();
        Assert.Equal("nao_autenticado", await Codigo(await anonimo.GetAsync("/openapi.json"), 401));
        Assert.Equal("nao_autenticado", await Codigo(await anonimo.GetAsync("/swagger/index.html"), 401));

        var ti = app.GetTestClient();
        ti.DefaultRequestHeaders.Add("X-Usuario", "ti");
        var doc = JsonNode.Parse(await ti.GetStringAsync("/openapi.json"))!;
        var caminhos = doc["paths"]!.AsObject().Select(p => p.Key).ToList();
        Assert.Contains("/aikit/assistente/ask", caminhos);
        Assert.Contains("/minha/rota", caminhos);
        Assert.DoesNotContain("/segredo/do/sistema", caminhos);   // rota do sistema sem WithAccess não é revelada
        Assert.Equal("bearer", (string?)doc["components"]!["securitySchemes"]!["loginDoSistema"]!["scheme"]);
        Assert.NotNull(doc["paths"]!["/minha/rota"]!["get"]!["security"]![0]!["loginDoSistema"]);
        Assert.NotNull(doc["paths"]!["/minha/rota"]!["get"]!["responses"]!["401"]);
        Assert.NotNull(doc["components"]!["schemas"]!["AssistantAskRequest"]);

        var outro = app.GetTestClient();
        outro.DefaultRequestHeaders.Add("X-Usuario", "outro");
        Assert.Equal("sem_permissao", await Codigo(await outro.GetAsync("/minha/rota"), 403));
    }

    [Fact]
    public async Task Falha_vira_problema_so_nas_rotas_do_kit_e_nunca_mostra_a_mensagem_interna()
    {
        await using var app = await Mini(new());
        var http = app.GetTestClient();
        var r = await http.GetAsync("/falha/kit");
        Assert.DoesNotContain("529.982", await r.Content.ReadAsStringAsync());
        Assert.Equal("interno", await Codigo(r, 500));
        await Assert.ThrowsAsync<ArgumentException>(() => http.GetAsync("/falha/sistema"));   // o tratamento de erro do sistema continua valendo
        Assert.Equal("lgpd", await Codigo(await http.GetAsync("/lgpd"), 422));
        var vazio = await http.GetAsync("/vazio/sistema");
        Assert.Equal((HttpStatusCode)418, vazio.StatusCode);
        Assert.Equal("", await vazio.Content.ReadAsStringAsync());
    }

    [Fact]
    public void Todo_codigo_de_erro_esta_explicado()
    {
        var doc = File.ReadAllText(Path.Combine(Raiz(), "docs", "ERROS.md"));
        var codigos = typeof(ApiErrors).GetFields().Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.Equal(codigos.Order(), ApiErrors.Titles.Keys.Order());
        foreach (var c in codigos) Assert.Contains($"\n### {c}\n", doc.ReplaceLineEndings("\n"));   // o "type" do erro aponta para este título
    }

    // ───────────────────────── apoio ─────────────────────────

    private async Task<JsonNode?> Conferir(HttpResponseMessage r, string metodo, string rota, int status)
    {
        var texto = await r.Content.ReadAsStringAsync();
        Assert.True(status == (int)r.StatusCode, $"{metodo} {rota}: esperado {status}, veio {(int)r.StatusCode}: {texto}");
        var doc = await exemplo.Contrato();
        var conteudo = doc["paths"]![rota]![metodo]!["responses"]![status.ToString()]!["content"]!.AsObject();
        var tipo = r.Content.Headers.ContentType!.MediaType!;
        Assert.True(conteudo.ContainsKey(tipo), $"{rota}: o contrato não prevê {tipo}");
        if (!tipo.EndsWith("json")) return null;
        var no = JsonNode.Parse(texto);
        var erros = new List<string>();
        // Num problema, campo a mais é permitido (ex.: "candidatos"); numa resposta normal, não: seria contrato incompleto
        Validar(no, conteudo[tipo]!["schema"]!, doc, "$", erros, extras: status >= 400);
        Assert.True(erros.Count == 0, $"{metodo} {rota} não bate com o contrato:\n" + string.Join("\n", erros));
        return no;
    }

    /// <summary>Validador mínimo de JSON Schema: o suficiente para os esquemas que o contrato gera.</summary>
    private static void Validar(JsonNode? valor, JsonNode esquema, JsonNode doc, string onde, List<string> erros, bool extras = false)
    {
        if ((string?)esquema["$ref"] is { } r) { Validar(valor, doc["components"]!["schemas"]![r.Split('/')[^1]]!, doc, onde, erros, extras); return; }
        if ((esquema["oneOf"] ?? esquema["anyOf"]) is JsonArray opcoes)
        {
            var ok = opcoes.Any(o => { var e = new List<string>(); Validar(valor, o!, doc, onde, e); return e.Count == 0; });
            if (!ok) erros.Add($"{onde}: nenhuma das opções serve");
            return;
        }
        var tipos = esquema["type"] switch { JsonArray a => a.Select(t => (string)t!).ToList(), { } t => [(string)t!], _ => [] };
        if (tipos.Count == 0) return;   // sem tipo: qualquer valor (ex.: o JSON Schema de uma ferramenta)
        var tipo = valor?.GetValueKind() switch
        {
            null or System.Text.Json.JsonValueKind.Null => "null",
            System.Text.Json.JsonValueKind.String => "string",
            System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => "boolean",
            System.Text.Json.JsonValueKind.Number => "number",
            System.Text.Json.JsonValueKind.Array => "array",
            _ => "object",
        };
        if (!tipos.Contains(tipo) && !(tipo == "number" && tipos.Contains("integer") && !valor!.ToJsonString().Contains('.')))
        {
            erros.Add($"{onde}: esperado {string.Join("/", tipos)}, veio {tipo}");
            return;
        }
        if (valor is JsonArray lista && esquema["items"] is { } item)
            for (var i = 0; i < lista.Count; i++) Validar(lista[i], item, doc, $"{onde}[{i}]", erros);
        if (valor is not JsonObject objeto) return;
        var campos = esquema["properties"]?.AsObject();
        foreach (var obrigatorio in esquema["required"]?.AsArray() ?? [])
            if (!objeto.ContainsKey((string)obrigatorio!)) erros.Add($"{onde}: falta {obrigatorio}");
        foreach (var (nome, v) in objeto)
            if (campos?[nome] is { } c) Validar(v, c, doc, $"{onde}.{nome}", erros);
            else if (esquema["additionalProperties"] is JsonObject livre) Validar(v, livre, doc, $"{onde}.{nome}", erros);
            else if (!extras) erros.Add($"{onde}: {nome} não está no contrato");
    }

    private static async Task Token(HttpClient http, HttpRequestMessage pedido)
    {
        var c = (await http.GetFromJsonAsync<JsonNode>("/aikit/agente/config"))!;
        pedido.Headers.Add((string)c["header"]!, (string)c["token"]!);
    }

    private static async Task<string?> Codigo(HttpResponseMessage r, int status)
    {
        Assert.Equal(status, (int)r.StatusCode);
        Assert.Equal(ApiProblems.ContentType, r.Content.Headers.ContentType?.MediaType);
        return (string?)(await r.Content.ReadFromJsonAsync<JsonNode>())!["codigo"];
    }

    private static string Raiz([CallerFilePath] string arquivo = "")
    {
        // No CI o caminho de compilação é normalizado (/_/): procura a partir da pasta do teste
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "AiKit.slnx"))) return d.FullName;
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(arquivo)!, "..", ".."));
    }

    /// <summary>Um sistema pequeno, com login por cabeçalho (só para o teste), o assistente e rotas próprias.</summary>
    private static async Task<WebApplication> Mini(Dictionary<string, string?> config)
    {
        var b = WebApplication.CreateEmptyBuilder(new() { EnvironmentName = "Testing" });
        b.WebHost.UseTestServer();
        config["AiKit:Assistant:Enabled"] = "false";
        b.Configuration.AddInMemoryCollection(config);
        b.Services.AddRouting();
        b.Services.AddLogging();
        b.Services.AddAuthentication("teste").AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, LoginDeTeste>("teste", null);
        b.Services.AddAuthorizationBuilder().AddPolicy("ti", p => p.RequireUserName("ti"));
        b.Services.AddAiKitAssistant(b.Configuration);
        b.Services.AddAiKitOpenApi(b.Configuration);
        var app = b.Build();
        app.UseRouting();
        app.UseAiKitProblems();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAiKitAssistant();
        app.MapAiKitOpenApi();
        app.MapGroup("/minha").Protect("ti", "").MapGet("/rota", () => new OkResponse(true)).Operation("minhaRota", "Rota do sistema");
        app.MapGet("/segredo/do/sistema", () => "x");
        app.MapGet("/falha/kit", string () => throw new ArgumentException("CPF 529.982.247-25")).WithAccess(ApiAccess.Open);
        app.MapGet("/falha/sistema", string () => throw new ArgumentException("do sistema"));
        app.MapGet("/lgpd", string () => throw new SensitiveDataBlockedException(["CPF"]));
        app.MapGet("/vazio/sistema", () => Results.StatusCode(418));
        await app.StartAsync();
        return app;
    }

    private sealed class LoginDeTeste(Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> o,
        ILoggerFactory l, System.Text.Encodings.Web.UrlEncoder e) : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers["X-Usuario"].ToString() is not { Length: > 0 } nome) return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
            var id = new System.Security.Claims.ClaimsIdentity([new(System.Security.Claims.ClaimTypes.Name, nome)], Scheme.Name);
            return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(new(new(id), Scheme.Name)));
        }
    }

    /// <summary>O samples/AiKit.Sample.Api inteiro em memória: sem IA (endereço que recusa) e com os arquivos numa pasta temporária.</summary>
    public sealed class Exemplo : WebApplicationFactory<exemplo::Program>
    {
        private readonly string _pasta = Directory.CreateTempSubdirectory("aikit-contrato-").FullName;
        private JsonNode? _contrato;

        protected override void ConfigureWebHost(IWebHostBuilder b)
        {
            b.UseEnvironment("Escritorio");
            b.UseContentRoot(Path.Combine(Raiz(), "samples", "AiKit.Sample.Api"));
            foreach (var (k, v) in new Dictionary<string, string>
            {
                ["AiKit:OpenApi:Enabled"] = "true",
                ["AiKit:Chat:Endpoint"] = "http://127.0.0.1:1",
                ["AiKit:Embeddings:Endpoint"] = "http://127.0.0.1:1",
                ["AiKit:Rag:Store"] = "File",
                ["AiKit:Rag:FilePath"] = Path.Combine(_pasta, "base.json"),
                ["AiKit:Agents:Memory:Path"] = Path.Combine(_pasta, "memoria.json"),
                ["AiKit:Agents:Flows:Path"] = Path.Combine(_pasta, "fluxos"),
            }) b.UseSetting(k, v);
            b.ConfigureLogging(l => l.ClearProviders());
            b.ConfigureServices(s => s.AddTransient<IStartupFilter, EnderecoLocal>());
        }

        public HttpClient Local() => CreateClient();

        public async Task<JsonNode> Contrato() => (_contrato ??= JsonNode.Parse(await Local().GetStringAsync("/openapi.json"))!).DeepClone();

        public async Task EsperarGrafo()
        {
            for (var i = 0; i < 100; i++)
            {
                if ((bool)(await Local().GetFromJsonAsync<JsonNode>("/aikit/grafo/status"))!["pronto"]!) return;
                await Task.Delay(100);
            }
            Assert.Fail("O grafo do exemplo não ficou pronto em 10 s.");
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { Directory.Delete(_pasta, true); } catch (IOException) { }
        }

        /// <summary>O servidor de teste não tem rede: sem isto, nenhuma chamada seria "da própria máquina".</summary>
        private sealed class EnderecoLocal : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use((ctx, n) => { ctx.Connection.RemoteIpAddress ??= IPAddress.Loopback; return n(ctx); });
                next(app);
            };
        }
    }
}
