// Eval de FERRAMENTAS (function calling): o modelo escolhe a ferramenta certa, com os argumentos certos,
// e NÃO chama ferramenta quando a pergunta não pede?
//
// As ferramentas do arquivo viram "dublês": o modelo vê o mesmo nome, descrição e parâmetros do sistema,
// mas nada é executado. O dublê só anota a escolha e encerra o ciclo (como o AiKit faz em produção:
// uma chamada ao modelo para escolher, sem segunda chamada para reescrever). Por isso o eval é seguro
// mesmo para ferramentas que, no sistema, consultam banco ou serviços externos.
//
//   dotnet run --project tools/AiKit.Eval -- --root <pasta> --ferramentas tools/AiKit.Eval/exemplos/ferramentas/casos.json
//
// Mede: acerto geral, escolha da ferramenta, argumentos, chamadas indevidas (ferramenta sem precisar),
// esquecidas (precisava e não chamou), tempo médio e p95. Relatório ferramentas-<data>.md/.json.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AiKit.AspNetCore;
using AiKit.Extract;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AiKit.Eval;

public sealed class ConjuntoFerramentas
{
    public string Nome { get; set; } = "Ferramentas";
    /// <summary>Instrução do modelo na hora de escolher (a MESMA do sistema). Vazio = a padrão do AiKit (AssistantOptions.ToolsPrompt).</summary>
    public string? Instrucoes { get; set; }
    /// <summary>Arquivo com a instrução (relativo ao arquivo de casos).</summary>
    public string? InstrucoesArquivo { get; set; }
    public List<FerramentaEval> Ferramentas { get; set; } = [];
    public List<CasoFerramenta> Casos { get; set; } = [];
}

public sealed class FerramentaEval
{
    public string Nome { get; set; } = "";
    public string Descricao { get; set; } = "";
    /// <summary>JSON Schema dos parâmetros (o mesmo que o AIFunctionFactory gera no sistema).</summary>
    public JsonElement? Parametros { get; set; }
}

public sealed class CasoFerramenta
{
    public string Id { get; set; } = "";
    public string Pergunta { get; set; } = "";
    /// <summary>Ferramenta esperada. null = a pergunta NÃO deve chamar ferramenta (regra, conversa, fora do tema).</summary>
    public string? Esperada { get; set; }
    /// <summary>Argumentos que precisam vir (os outros não importam). Datas e números são comparados pelo valor.</summary>
    public Dictionary<string, string> Argumentos { get; set; } = [];
    public string? Nota { get; set; }
}

public sealed record ResultadoFerramenta(
    string Id, string Pergunta, string? Esperada, string? Chamada, Dictionary<string, string> Argumentos,
    bool Escolha, bool ArgumentosOk, bool Acertou, string? Problema, double Ms, string? Erro);

public sealed record RodadaFerramentas(
    DateTimeOffset Data, string Conjunto, string? Modelo,
    double Acerto, double Escolha, double Argumentos, int Indevidas, int Esquecidas,
    double MediaMs, double P95Ms, List<ResultadoFerramenta> Casos);

public static class AvaliacaoFerramentas
{
    private static readonly JsonSerializerOptions Leitura = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions Escrita = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonElement SemParametros = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

    public static async Task<int> RodarAsync(string arquivo, string saida, string? so, double? min, string? modelo, IServiceProvider sp)
    {
        ConjuntoFerramentas conjunto;
        try
        {
            conjunto = JsonSerializer.Deserialize<ConjuntoFerramentas>(await File.ReadAllTextAsync(arquivo), Leitura)
                       ?? throw new InvalidDataException("arquivo vazio");
            if (conjunto.Ferramentas.Count == 0) throw new InvalidDataException("nenhuma ferramenta em \"ferramentas\"");
            var nomes = conjunto.Ferramentas.Select(f => f.Nome).ToHashSet(StringComparer.Ordinal);
            var desconhecida = conjunto.Casos.FirstOrDefault(c => c.Esperada is not null && !nomes.Contains(c.Esperada));
            if (desconhecida is not null) throw new InvalidDataException($"caso {desconhecida.Id}: ferramenta \"{desconhecida.Esperada}\" não está em \"ferramentas\"");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Não consegui ler {arquivo}: {ex.Message}");
            return 2;
        }

        var instrucoes = conjunto.Instrucoes;
        if (conjunto.InstrucoesArquivo is not null)
            instrucoes = await File.ReadAllTextAsync(Path.GetFullPath(conjunto.InstrucoesArquivo, Path.GetDirectoryName(arquivo)!));
        if (string.IsNullOrWhiteSpace(instrucoes)) instrucoes = new AssistantOptions().ToolsPrompt;
        var maxTokens = new AssistantOptions().ToolsMaxOutputTokens;

        var chat = sp.GetRequiredService<IChatClient>();
        var casos = conjunto.Casos.Where(c => so is null || c.Id.StartsWith(so, StringComparison.OrdinalIgnoreCase)).ToList();
        Console.WriteLine();
        Console.WriteLine($"  {conjunto.Nome}: {casos.Count} pergunta(s), {conjunto.Ferramentas.Count} ferramenta(s) · modelo {modelo}");
        Console.WriteLine();

        var resultados = new List<ResultadoFerramenta>();
        foreach (var caso in casos)
        {
            var registro = new Registro();
            var tools = conjunto.Ferramentas.Select(f => (AITool)new Duble(f.Nome, f.Descricao, f.Parametros ?? SemParametros, registro)).ToList();
            var options = new ChatOptions { Tools = tools, ToolMode = ChatToolMode.Auto, Temperature = 0, MaxOutputTokens = maxTokens };

            var sw = Stopwatch.StartNew();
            string? erro = null;
            try
            {
                var resposta = await chat.GetResponseAsync(
                    [new ChatMessage(ChatRole.System, instrucoes), new ChatMessage(ChatRole.User, caso.Pergunta)], options);
                // Sem o FunctionInvocation no pipeline, a escolha vem como FunctionCallContent na resposta
                if (registro.Nome is null)
                    foreach (var call in resposta.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Take(1))
                        registro.Anotar(call.Name, call.Arguments);
            }
            catch (Exception ex)
            {
                erro = $"{ex.GetType().Name}: {ex.Message}";
            }
            sw.Stop();

            var r = Julgar(caso, registro.Nome, registro.Argumentos, sw.Elapsed.TotalMilliseconds, erro);
            resultados.Add(r);
            var marca = r.Acertou ? "✓" : "✗";
            var chamada = r.Chamada ?? "(nenhuma)";
            Console.WriteLine($"  {marca} {caso.Id,-14} {r.Ms / 1000,5:0.0}s  {chamada}{(r.Problema is null ? "" : "  · " + r.Problema)}");
        }

        var rodada = Resumir(conjunto.Nome, modelo, resultados);
        Console.WriteLine();
        Console.WriteLine($"  acerto {rodada.Acerto:P0} · escolha {rodada.Escolha:P0} · argumentos {rodada.Argumentos:P0} · " +
                          $"indevidas {rodada.Indevidas} · esquecidas {rodada.Esquecidas} · tempo médio {rodada.MediaMs / 1000:0.0}s (p95 {rodada.P95Ms / 1000:0.0}s)");

        Directory.CreateDirectory(saida);
        var nome = $"ferramentas-{DateTime.Now:yyyyMMdd-HHmmss}";
        await File.WriteAllTextAsync(Path.Combine(saida, nome + ".json"), JsonSerializer.Serialize(rodada, Escrita));
        await File.WriteAllTextAsync(Path.Combine(saida, nome + ".md"), Markdown(rodada));
        Console.WriteLine($"  relatório: {Path.Combine(saida, nome)}.md");

        if (min is not null && rodada.Acerto * 100 < min)
        {
            Console.WriteLine($"  ABAIXO DO MÍNIMO: {rodada.Acerto:P0} < {min}%");
            return 1;
        }
        return 0;
    }

    /// <summary>Compara a escolha do modelo com o esperado. Público para os testes.</summary>
    public static ResultadoFerramenta Julgar(CasoFerramenta caso, string? chamada, Dictionary<string, string> args, double ms, string? erro)
    {
        if (erro is not null)
            return new(caso.Id, caso.Pergunta, caso.Esperada, chamada, args, false, false, false, "erro na chamada", ms, erro);

        if (caso.Esperada is null)
        {
            var ok = chamada is null;
            return new(caso.Id, caso.Pergunta, null, chamada, args, ok, ok, ok, ok ? null : "chamou ferramenta sem precisar", ms, null);
        }
        if (chamada is null)
            return new(caso.Id, caso.Pergunta, caso.Esperada, null, args, false, false, false, "esqueceu de chamar", ms, null);
        if (chamada != caso.Esperada)
            return new(caso.Id, caso.Pergunta, caso.Esperada, chamada, args, false, false, false, $"chamou {chamada} em vez de {caso.Esperada}", ms, null);

        var errados = caso.Argumentos
            .Where(kv => !args.TryGetValue(kv.Key, out var veio) || !Igual(kv.Value, veio))
            .Select(kv => $"{kv.Key}={(args.TryGetValue(kv.Key, out var v) ? v : "(faltou)")} (esperado {kv.Value})")
            .ToList();
        var argsOk = errados.Count == 0;
        return new(caso.Id, caso.Pergunta, caso.Esperada, chamada, args, true, argsOk, argsOk,
            argsOk ? null : "argumento: " + string.Join("; ", errados), ms, null);
    }

    /// <summary>Datas e números pelo valor ("10/03/2026" = "2026-03-10"); texto sem acento/caixa, aceitando "zona norte" para "norte".</summary>
    public static bool Igual(string esperado, string veio)
    {
        if (ExtractText.TryDate(esperado, out var de) && ExtractText.TryDate(veio, out var dv)) return de == dv;
        if (double.TryParse(esperado, NumberStyles.Float, CultureInfo.InvariantCulture, out var ne)
            && ExtractText.TryNumber(veio, out var nv)) return Math.Abs(ne - nv) < 1e-9;
        var e = ExtractText.Normalize(esperado);
        var v = ExtractText.Normalize(veio);
        return e == v || (e.Length > 0 && (" " + v + " ").Contains(" " + e + " ", StringComparison.Ordinal));
    }

    public static RodadaFerramentas Resumir(string conjunto, string? modelo, List<ResultadoFerramenta> r)
    {
        double Taxa(int a, int b) => b == 0 ? 1 : (double)a / b;
        var comFerramenta = r.Where(x => x.Esperada is not null).ToList();
        var escolhaCerta = comFerramenta.Where(x => x.Escolha).ToList();
        var tempos = r.Select(x => x.Ms).OrderBy(x => x).ToList();
        return new RodadaFerramentas(
            DateTimeOffset.Now, conjunto, modelo,
            Acerto: Taxa(r.Count(x => x.Acertou), r.Count),
            Escolha: Taxa(r.Count(x => x.Escolha), r.Count),
            Argumentos: Taxa(escolhaCerta.Count(x => x.ArgumentosOk), escolhaCerta.Count),
            Indevidas: r.Count(x => x.Esperada is null && x.Chamada is not null),
            Esquecidas: comFerramenta.Count(x => x.Chamada is null && x.Erro is null),
            MediaMs: tempos.Count == 0 ? 0 : tempos.Average(),
            P95Ms: tempos.Count == 0 ? 0 : tempos[Math.Min(tempos.Count - 1, (int)Math.Ceiling(tempos.Count * 0.95) - 1)],
            Casos: r);
    }

    private static string Markdown(RodadaFerramentas r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Eval de ferramentas: {r.Conjunto}");
        sb.AppendLine();
        sb.AppendLine($"{r.Data:dd/MM/yyyy HH:mm} · modelo {r.Modelo}");
        sb.AppendLine();
        sb.AppendLine("| Acerto | Escolha | Argumentos | Indevidas | Esquecidas | Tempo médio | p95 |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        sb.AppendLine($"| {r.Acerto:P0} | {r.Escolha:P0} | {r.Argumentos:P0} | {r.Indevidas} | {r.Esquecidas} | {r.MediaMs / 1000:0.0} s | {r.P95Ms / 1000:0.0} s |");
        sb.AppendLine();
        sb.AppendLine("| Caso | Esperada | Chamada | Argumentos | Resultado |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var c in r.Casos)
        {
            var args = c.Argumentos.Count == 0 ? "" : string.Join(", ", c.Argumentos.Select(kv => $"{kv.Key}={kv.Value}"));
            sb.AppendLine($"| {c.Id} | {c.Esperada ?? "(nenhuma)"} | {c.Chamada ?? "(nenhuma)"} | {args.Replace("|", "/")} | {(c.Acertou ? "✓" : "✗ " + (c.Erro ?? c.Problema))} |");
        }
        return sb.ToString();
    }

    /// <summary>Anota a primeira ferramenta que o modelo escolheu.</summary>
    private sealed class Registro
    {
        public string? Nome { get; private set; }
        public Dictionary<string, string> Argumentos { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Anotar(string nome, IDictionary<string, object?>? args)
        {
            if (Nome is not null) return;
            Nome = nome;
            foreach (var (k, v) in args ?? new Dictionary<string, object?>())
                Argumentos[k] = v switch
                {
                    null => "",
                    JsonElement { ValueKind: JsonValueKind.String } s => s.GetString() ?? "",
                    JsonElement j => j.GetRawText(),
                    _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
                };
        }
    }

    /// <summary>Ferramenta dublê: mesmo nome, descrição e parâmetros; não executa nada.</summary>
    private sealed class Duble(string name, string description, JsonElement schema, Registro registro) : AIFunction
    {
        public override string Name => name;
        public override string Description => description;
        public override JsonElement JsonSchema => schema;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            registro.Anotar(name, arguments);
            if (FunctionInvokingChatClient.CurrentContext is { } context) context.Terminate = true;   // uma chamada só, como em produção
            return ValueTask.FromResult<object?>("ok (eval: a ferramenta não foi executada)");
        }
    }
}
