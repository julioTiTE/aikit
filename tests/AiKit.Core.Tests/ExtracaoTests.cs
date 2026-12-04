using System.Text;
using AiKit.AspNetCore;
using AiKit.Core.Pii;
using AiKit.Extract;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiKit.Core.Tests;

public class ExtracaoTests
{
    private static readonly ExtractSchema Folha = ExtractSchema.Parse("""
        {
          "instructions": "Ficha fictícia.",
          "fields": [
            { "name": "local", "kind": "option", "description": "onde", "options": ["casa", "rua"] },
            { "name": "alcool", "kind": "yesno", "description": "bebeu" },
            { "name": "idade", "kind": "number", "description": "idade", "min": 0, "max": 120 },
            { "name": "data", "kind": "date", "description": "quando" },
            { "name": "objeto", "kind": "text", "description": "o que causou", "maxLength": 30 }
          ],
          "checks": [
            { "fact": "local", "field": "Local", "expect": { "casa": ["Residência"], "rua": ["Via pública"] } },
            { "fact": "alcool", "field": "Alcool", "expect": { "sim": ["Sim"] }, "says": { "sim": "a pessoa bebeu" } },
            { "fact": "idade", "field": "Idade", "tolerance": 1 },
            { "fact": "data", "field": "Data", "severity": "erro" }
          ]
        }
        """);

    private const string Texto = "Homem de 34 anos caiu da escada em casa no dia 03/12/2026 depois de beber.";

    // ─────────── o FactChecker continua mandando EXATAMENTE o mesmo prompt (eval comparável) ───────────

    [Fact]
    public void Prompt_do_FactChecker_nao_mudou_nem_um_caractere()
    {
        var arquivo = Path.Combine(Raiz(), "tools", "AiKit.Eval", "exemplos", "revisor", "fatos-acidente.json");
        var folha = FactChecker.Load(arquivo);
        Assert.Equal(PromptAntigo(folha), FactChecker.BuildInstructions(folha));
        // e a folha antiga lida pelo AiKit.Extract gera o mesmo texto
        Assert.Equal(PromptAntigo(folha), Extractor.BuildInstructions(ExtractSchema.Load(arquivo)));
    }

    /// <summary>Cópia fiel do FactChecker.BuildInstructions da versão 0.5.x (antes do AiKit.Extract).</summary>
    private static string PromptAntigo(FactSheet sheet)
    {
        const string NotInformed = "nao_informado";
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(sheet.Instructions)) sb.AppendLine(sheet.Instructions.Trim()).AppendLine();
        sb.AppendLine("Leia o TEXTO e extraia os fatos abaixo. Para cada fato, responda com UMA das opções listadas,");
        sb.AppendLine($"ou \"{NotInformed}\" quando o texto não afirmar claramente. Não deduza nem complete: só o que está escrito.");
        sb.AppendLine();
        foreach (var f in sheet.Facts)
            sb.AppendLine($"- {f.Name}: {f.Description}. Opções: {string.Join(", ", f.Options.Keys)}, {NotInformed}");
        sb.AppendLine();
        sb.Append("Responda SOMENTE em JSON com todas as chaves: {");
        sb.Append(string.Join(", ", sheet.Facts.Select(f => $"\"{f.Name}\": \"...\"")));
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string Raiz()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "AiKit.slnx"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("Raiz do repositório não encontrada.");
    }

    // ─────────── folha ───────────

    [Fact]
    public void Folha_antiga_e_nova_viram_o_mesmo_esquema()
    {
        var antiga = ExtractSchema.Parse("""
            { "facts": [ { "name": "local", "description": "onde", "field": "Local",
                           "options": { "casa": ["Residência"], "rua": ["Via pública"] }, "says": { "casa": "foi em casa" } } ] }
            """);
        Assert.Equal(ExtractKind.Option, antiga.Fields[0].Kind);
        Assert.Equal(new[] { "casa", "rua" }, antiga.Fields[0].Options);
        Assert.Equal("Local", antiga.Checks[0].Field);
        Assert.Equal("foi em casa", antiga.Checks[0].Says["casa"]);
    }

    [Fact]
    public void Folha_com_erro_de_digitacao_nao_carrega()
    {
        var ex = Assert.Throws<InvalidDataException>(() => ExtractSchema.Parse("""
            { "fields": [ { "name": "local", "options": ["casa"] }, { "name": "bebeu", "kind": "yesno" } ],
              "checks": [ { "fact": "lugar", "field": "Local" }, { "fact": "local", "field": "Local", "expect": { "kasa": ["X"] } },
                          { "fact": "bebeu", "field": "Alcool", "expect": { "talvez": ["X"] } } ] }
            """));
        Assert.Contains("fato inexistente: lugar", ex.Message);
        Assert.Contains("\"kasa\"", ex.Message);
        Assert.Contains("\"talvez\"", ex.Message);
    }

    // ─────────── "a IA extrai": só respostas válidas passam ───────────

    [Fact]
    public void Normaliza_cada_tipo_e_descarta_o_invalido()
    {
        var (v, descartados) = Extractor.Parse("""
            {"local":"Casa","alcool":"Sim","idade":"34 anos","data":"03/12/2026","objeto":"escada"}
            """, Folha, Texto);
        Assert.Equal("casa", v["local"].Value);
        Assert.Equal("sim", v["alcool"].Value);
        Assert.Equal("34", v["idade"].Value);
        Assert.Equal("2026-12-03", v["data"].Value);
        Assert.Equal("escada", v["objeto"].Value);
        Assert.Empty(descartados);

        var (v2, d2) = Extractor.Parse("""
            {"local":"praia","alcool":"talvez","idade":"200","data":"31/02/2026","objeto":"faca de cozinha","x":"y"}
            """, Folha, Texto);
        Assert.Empty(v2);                     // nenhuma passou
        Assert.Equal(5, d2.Count);            // e cada uma diz por quê
        Assert.Contains(d2, x => x.StartsWith("objeto: trecho não está no texto"));
    }

    [Fact]
    public void Nao_informado_e_json_quebrado_nao_viram_fato()
    {
        var (v, _) = Extractor.Parse("""{"local":"nao_informado","alcool":"Não informado","idade":null}""", Folha, Texto);
        Assert.Empty(v);
        Assert.Empty(Extractor.Parse("isto não é json", Folha, Texto).Values);
        Assert.Empty(Extractor.Parse("{\"local\": ", Folha, Texto).Values);
    }

    [Fact]
    public void Com_evidencia_so_aceita_trecho_que_esta_no_texto()
    {
        var folha = ExtractSchema.Parse("""{ "evidence": true, "fields": [ { "name": "local", "options": ["casa", "rua"] }, { "name": "alcool", "kind": "yesno" } ] }""");
        var (v, d) = Extractor.Parse("""
            {"local": {"valor": "casa", "trecho": "em CASA,"}, "alcool": {"valor": "sim", "trecho": "tomou três cervejas"}}
            """, folha, Texto);
        Assert.Equal("casa", v["local"].Value);
        Assert.Equal("em CASA,", v["local"].Evidence);     // acento, caixa e pontuação não importam
        Assert.False(v.ContainsKey("alcool"));            // o trecho foi inventado
        Assert.Contains(d, x => x.StartsWith("alcool: trecho"));
        Assert.Contains("\"trecho\"", Extractor.BuildInstructions(folha));
    }

    [Theory]
    [InlineData("42", 42)]
    [InlineData("1,5", 1.5)]
    [InlineData("R$ 1.234,50", 1234.5)]
    [InlineData("1.234", 1234)]
    [InlineData("tem 7 anos", 7)]
    public void Le_numeros_do_jeito_brasileiro(string texto, double esperado)
    {
        Assert.True(ExtractText.TryNumber(texto, out var n));
        Assert.Equal(esperado, n, 3);
    }

    // ─────────── "o código decide" ───────────

    private static FormValue[] Tela(string local = "Residência", string alcool = "Sim", string idade = "34", string data = "2026-12-03") =>
    [
        new("Local", "Local da ocorrência", local),
        new("Alcool", "Uso de álcool", alcool),
        new("Idade", "Idade", idade),
        new("Data", "Data da ocorrência", data),
    ];

    private static IReadOnlyDictionary<string, ExtractedValue> Fatos() =>
        Extractor.Parse("""{"local":"casa","alcool":"sim","idade":"34","data":"2026-12-03","objeto":"escada"}""", Folha, Texto).Values;

    [Fact]
    public void Tudo_coerente_nao_aponta_nada()
    {
        Assert.Empty(Decider.Decide(Folha, Fatos(), Tela()));
        Assert.Empty(Decider.Decide(Folha, Fatos(), Tela(idade: "35", data: "03/12/2026")));   // dentro da tolerância; data em outro formato
    }

    [Fact]
    public void Aponta_cada_contradicao_com_o_tipo_certo()
    {
        var r = Decider.Decide(Folha, Fatos(), Tela(local: "Via pública", alcool: "Não", idade: "43", data: "01/12/2026"));
        Assert.Equal(new[] { "Local", "Alcool", "Idade", "Data" }, r.Select(x => x.Field));
        Assert.Contains("a pessoa bebeu", r[1].Problem);
        Assert.Contains("34", r[2].Problem);
        Assert.Contains("03/12/2026", r[3].Problem);
        Assert.Equal("erro", r[3].Severity);
        Assert.Equal("atencao", r[0].Severity);
    }

    [Fact]
    public void Campo_vazio_ou_resposta_sem_expectativa_nao_aponta()
    {
        Assert.Empty(Decider.Decide(Folha, Fatos(), Tela(local: "", idade: " ", alcool: "Sim")).Where(x => x.Field is "Local" or "Idade"));
        var semBebida = Extractor.Parse("""{"alcool":"nao"}""", Folha, Texto).Values;     // "nao" não tem expectativa na folha
        Assert.Empty(Decider.Decide(Folha, semBebida, Tela(alcool: "Sim")));
    }

    // ─────────── ponta a ponta com um modelo falso: LGPD e fila ───────────

    [Fact]
    public async Task Extrator_oculta_cpf_antes_do_modelo_e_valida_a_resposta()
    {
        var chat = new ChatFixo("""{"local":"casa","alcool":"sim","idade":"34","data":"2026-12-03","objeto":"escada"}""");
        var ex = new Extractor(chat, new BrazilianPiiRedactor(), NullLogger<Extractor>.Instance);
        var r = await ex.ExtractAsync(Folha, Texto + " CPF 529.982.247-25.");

        Assert.Equal(5, r.Values.Count);
        Assert.DoesNotContain("529.982.247-25", chat.Recebido);
        Assert.Contains("\"objeto\": \"...\"", chat.Instrucoes);
    }

    [Fact]
    public async Task FactChecker_usa_o_extract_e_mantem_a_saida()
    {
        var folha = new FactSheet
        {
            Facts = [new() { Name = "local", Field = "Local", Options = new() { ["casa"] = ["RESIDÊNCIA"], ["rua"] = ["VIA PÚBLICA"] } }],
        };
        var gate = new AssistantGate(Microsoft.Extensions.Options.Options.Create(new AssistantOptions()));
        var checker = new FactChecker(new ChatFixo("""{"local":"casa"}"""), new BrazilianPiiRedactor(), gate, NullLogger<FactChecker>.Instance);
        var r = await checker.CheckAsync(folha, [new ReviewField("Local", "Local da ocorrência", "VIA PÚBLICA")], "Caiu em casa.");

        Assert.Equal("casa", r.Extracted["local"]);
        var achado = Assert.Single(r.Findings);
        Assert.Equal("O texto indica \"casa\", mas local da ocorrência está \"VIA PÚBLICA\".", achado.Problema);
        Assert.Equal("Confira: o esperado é \"RESIDÊNCIA\".", achado.Sugestao);
        Assert.Equal("ia", achado.Origin);
    }

    private sealed class ChatFixo(string resposta) : IChatClient
    {
        public string Recebido { get; private set; } = "";
        public string Instrucoes { get; private set; } = "";

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            Instrucoes = list[0].Text;
            Recebido = list[^1].Text;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, resposta)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

public class RevisaoSegundoPlanoTests
{
    private static SharedWork<string> Novo() => new(new MemoryCache(new MemoryCacheOptions()), TimeSpan.FromMinutes(5));

    [Fact]
    public async Task Pedidos_iguais_ao_mesmo_tempo_chamam_a_IA_uma_vez()
    {
        var work = Novo();
        var chamadas = 0;
        var libera = new TaskCompletionSource();
        async Task<string> Ia(CancellationToken ct) { Interlocked.Increment(ref chamadas); await libera.Task.WaitAsync(ct); return "fatos"; }

        var a = work.GetAsync("texto", Ia, CancellationToken.None);
        var b = work.GetAsync("texto", Ia, CancellationToken.None);
        libera.SetResult();
        var ra = await a;
        var rb = await b;

        Assert.Equal(1, chamadas);
        Assert.Equal("fatos", ra.Value);
        Assert.Equal("fatos", rb.Value);

        var depois = await work.GetAsync("texto", Ia, CancellationToken.None);   // pronto: vem do cache
        Assert.True(depois.Cached);
        Assert.Equal(1, chamadas);
    }

    [Fact]
    public async Task Se_todos_desistem_a_chamada_e_cancelada()
    {
        var work = Novo();
        var cancelada = new TaskCompletionSource();
        async Task<string> Ia(CancellationToken ct)
        {
            ct.Register(() => cancelada.TrySetResult());
            await Task.Delay(Timeout.Infinite, ct);
            return "nunca";
        }

        using var operador = new CancellationTokenSource();
        var pedido = work.GetAsync("texto velho", Ia, operador.Token);
        await Task.Delay(50);
        operador.Cancel();   // o operador continuou digitando: o navegador cancelou

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pedido);
        await cancelada.Task.WaitAsync(TimeSpan.FromSeconds(5));   // a chamada à IA foi cancelada (libera a fila)
        Assert.Equal(0, work.Running);
    }

    [Fact]
    public async Task Se_um_desiste_e_outro_espera_a_chamada_continua()
    {
        var work = Novo();
        var libera = new TaskCompletionSource();
        async Task<string> Ia(CancellationToken ct) { await libera.Task.WaitAsync(ct); return "fatos"; }

        using var primeiro = new CancellationTokenSource();
        var a = work.GetAsync("texto", Ia, primeiro.Token);
        var b = work.GetAsync("texto", Ia, CancellationToken.None);
        primeiro.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);

        libera.SetResult();
        Assert.Equal("fatos", (await b).Value);
    }

    [Fact]
    public void Widget_do_revisor_vai_dentro_do_pacote()
    {
        using var s = typeof(FactChecker).Assembly.GetManifestResourceStream("AiKit.AspNetCore.aikit-review.js");
        Assert.NotNull(s);
    }
}
