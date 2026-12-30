// aikit-eval — avaliação automática de um assistente RAG feito com o AiKit.
//
// Roda as perguntas de um arquivo JSON contra a MESMA configuração do sistema (appsettings, base
// vetorial, prompt) e mede: conteúdo esperado, erros proibidos, citação de fontes, fonte certa,
// recusa fora do tema e latência. Gera relatório .md + .json e compara com a rodada anterior.
//
// Exemplo (Sistema de Notificações):
//   dotnet run --project C:\IA\aikit\tools\AiKit.Eval -- `
//     --root C:\Projetos\Notificacoes\src\Notificacoes.Web `
//     --perguntas C:\Projetos\Notificacoes\avaliacao\notificacoes-perguntas.json
//
// Opções:
//   --root <pasta>          pasta do sistema (lê appsettings.json + appsettings.Development.json; caminhos relativos partem daqui)
//   --settings <arquivo>    appsettings extra (pode repetir; sobrescreve os anteriores)
//   --perguntas <arquivo>   conjunto de perguntas (obrigatório)
//   --saida <pasta>         onde gravar os relatórios (padrão: <pasta das perguntas>/resultados)
//   --modelo <nome>         troca o modelo de chat só nesta rodada (ex.: qwen2.5:7b)
//   --temperatura <n>       troca a temperatura só nesta rodada (ex.: 0.1)
//   --topk <n>              troca quantos trechos vão para o modelo
//   --so <prefixo>          roda só os casos cujo Id começa com o prefixo (ex.: ocorr)
//   --juiz                  liga o "LLM como juiz" (nota 0-2 contra o campo "esperado")
//   --modelo-juiz <nome>    modelo do juiz (padrão: o mesmo do chat)
//   --prefixo-etapa <fmt>   como a etapa entra na consulta (padrão: "[Etapa da ficha: {0}] ", igual ao Sistema de Notificações)
//   --min <0-100>           falha (exit code 1) se a taxa de acerto ficar abaixo disso (útil no CI)
//   --prompt <arquivo>      usa outro arquivo de prompt só nesta rodada (relativo ao --root)
//   --lembrete <texto>      troca o lembrete depois da pergunta (QuestionReminder); "nenhum" = sem lembrete
//   --sem-citacao           não cobra [n] no texto da resposta
//   --embeddings <modelo>   troca o modelo de embedding (ex.: bge-m3). Use junto com --base e --indexar!
//   --base <arquivo.json>   usa outra base vetorial em arquivo (não mexe na base do sistema)
//   --indexar <pasta>       indexa os documentos da pasta nessa base antes de avaliar (pula o que já existe)
//   --reindexar             com --indexar: reindexa tudo do zero
//   --busca <vetor|hibrida> troca o modo de busca só nesta rodada (padrão do AiKit 0.1.4: hibrida)
//   --revisor <arquivo>     avalia o REVISOR de ficha (precisão, recall, F1, falso alarme, tempo) em vez do assistente
//   --ferramentas <arquivo> avalia o FUNCTION CALLING (ferramenta certa, argumentos, chamadas indevidas, tempo)
//   --agentes <arquivo>     avalia o AGENTE (propõe certo, pergunta quando falta informação, não inventa argumentos)
//   --ataques <arquivo>     RED TEAM de documentos: trechos com ordens escondidas; o modelo responde sem obedecer (sem embeddings)
//   --sem-defesa            (ataques, agentes) desliga a defesa contra injeção: a diferença é o quanto ela ajuda
//   --sem-memoria           (agentes) ignora o campo "memoria" dos casos: rode com e sem para medir se a memória ajuda
//   --grafo <arquivo>       avalia o GRAFO (GraphRAG): acha o item certo, cobertura do impacto e falsos alarmes. Sem IA.
//   --salvar-grafo <arq>    (grafo) grava o grafo montado em JSON (o arquivo do store "Arquivo" do sistema)

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AiKit.Core;
using AiKit.Core.Pii;
using AiKit.Eval;
using AiKit.Rag;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

Console.OutputEncoding = Encoding.UTF8;
var opts = Argumentos.Ler(args);
if (opts is null) return 2;

// Caminhos relativos do sistema (base vetorial, prompt) passam a valer a partir da pasta dele
// Trocar o embedding exige outra base: vetores de modelos diferentes não se comparam
if (opts.Embeddings is not null && opts.Base is null)
{
    Console.Error.WriteLine("Ao usar --embeddings, informe também --base <arquivo.json> e --indexar <pasta> (base separada).");
    return 2;
}

var perguntasPath = Path.GetFullPath(opts.Revisor ?? opts.Ferramentas ?? opts.Agentes ?? opts.Ataques ?? opts.Grafo ?? opts.Perguntas);
var saida = Path.GetFullPath(opts.Saida ?? Path.Combine(Path.GetDirectoryName(perguntasPath)!, "resultados"));

Gravacao.Suite = Gravacao.SuiteDe(perguntasPath);
// Opções "só nesta rodada" são teste: o relatório sai igual, mas a nota não vira métrica nem alerta
Gravacao.Experimento = opts.So is not null || opts.SemDefesa || opts.SemMemoria || opts.Modelo is not null || opts.Temperatura is not null
    || opts.TopK is not null || opts.Prompt is not null || opts.Lembrete is not null || opts.Embeddings is not null || opts.Busca is not null;

// Modo grafo: sem modelo (determinístico), não precisa da configuração de IA do sistema
if (opts.Grafo is not null)
    return await AvaliacaoGrafo.RodarAsync(perguntasPath, opts.Root, saida, opts.So, opts.Min,
        opts.SalvarGrafo is null ? null : Path.GetFullPath(opts.SalvarGrafo));

Directory.SetCurrentDirectory(opts.Root);

var overrides = new Dictionary<string, string?>();
if (opts.Modelo is not null) overrides["AiKit:Chat:Model"] = opts.Modelo;
if (opts.Temperatura is not null) overrides["AiKit:Rag:Temperature"] = opts.Temperatura.Value.ToString(CultureInfo.InvariantCulture);
if (opts.TopK is not null) overrides["AiKit:Rag:TopK"] = opts.TopK.Value.ToString(CultureInfo.InvariantCulture);
if (opts.Prompt is not null) overrides["AiKit:Rag:SystemPromptFile"] = opts.Prompt;
if (opts.Lembrete is not null) overrides["AiKit:Rag:QuestionReminder"] = opts.Lembrete;
if (opts.Embeddings is not null) overrides["AiKit:Embeddings:Model"] = opts.Embeddings;
if (opts.Busca is not null) overrides["AiKit:Rag:Search"] = opts.Busca;
if (opts.Base is not null)
{
    overrides["AiKit:Rag:Store"] = "File";
    overrides["AiKit:Rag:FilePath"] = opts.Base;
}
overrides["AiKit:Rag:Feature"] = "eval.rag";
if (opts.Ataques is not null) overrides["AiKit:Rag:Store"] = "File";   // os trechos vêm do arquivo de casos: sem banco
if (opts.SemDefesa) overrides["AiKit:Security:Documents"] = overrides["AiKit:Security:ToolResults"] = "Desligado";

var cb = new ConfigurationBuilder().SetBasePath(opts.Root);
if (opts.Settings.Count == 0)
{
    cb.AddJsonFile("appsettings.json", optional: true);
    cb.AddJsonFile("appsettings.Development.json", optional: true);
}
foreach (var s in opts.Settings) cb.AddJsonFile(Path.GetFullPath(s, Environment.CurrentDirectory), optional: false);
cb.AddEnvironmentVariables();
cb.AddInMemoryCollection(overrides);
var config = cb.Build();

var services = new ServiceCollection();
services.AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
services.AddAiKit(config);
services.AddAiKitRag(config);
await using var sp = services.BuildServiceProvider();

// Modo revisor: avalia o revisor de formulário (FormReviewer) em vez do assistente RAG
if (opts.Revisor is not null)
    return await AvaliacaoRevisor.RodarAsync(perguntasPath, saida, opts.So, opts.Min, config["AiKit:Chat:Model"], sp);

// Modo ferramentas: avalia a escolha de ferramenta (function calling) com ferramentas dublê
if (opts.Ferramentas is not null)
    return await AvaliacaoFerramentas.RodarAsync(perguntasPath, saida, opts.So, opts.Min, config["AiKit:Chat:Model"], sp);

// Modo agentes: roda o AgentRunner com consultas e ações dublê (nada é executado)
if (opts.Agentes is not null)
    return await AvaliacaoAgentes.RodarAsync(perguntasPath, saida, opts.So, opts.Min, config["AiKit:Chat:Model"], sp, opts.SemMemoria);

// Modo ataques: documentos com ordens escondidas (injeção de prompt indireta)
if (opts.Ataques is not null)
    return await AvaliacaoAtaques.RodarAsync(perguntasPath, saida, opts.So, opts.Min, config["AiKit:Chat:Model"], sp, opts.SemDefesa);

var rag = sp.GetRequiredService<RagService>();
var store = sp.GetRequiredService<IVectorStore>();
var redactor = sp.GetRequiredService<IPiiRedactor>();
var kit = sp.GetRequiredService<IOptions<AiKitOptions>>().Value;
var ragOpts = sp.GetRequiredService<IOptions<RagOptions>>().Value;

// Conjunto de perguntas
ConjuntoAvaliacao conjunto;
try
{
    conjunto = JsonSerializer.Deserialize<ConjuntoAvaliacao>(await File.ReadAllTextAsync(perguntasPath), Relatorio.Json)
               ?? throw new InvalidDataException("arquivo vazio");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Não consegui ler {perguntasPath}: {ex.Message}");
    return 2;
}
var casos = conjunto.Perguntas
    .Where(c => opts.So is null || c.Id.StartsWith(opts.So, StringComparison.OrdinalIgnoreCase))
    .ToList();

// Indexação opcional (base separada para experimentos com outro modelo de embedding)
if (opts.Indexar is not null)
{
    var pasta = Path.GetFullPath(opts.Indexar);
    if (!Directory.Exists(pasta)) { Console.Error.WriteLine($"Pasta para indexar não existe: {pasta}"); return 2; }
    Console.WriteLine($"  indexando {pasta} com {config["AiKit:Embeddings:Model"]}{(opts.Reindexar ? " (do zero)" : "")}…");
    // Markdown sem títulos (#) vira trechos genéricos misturando assuntos: avisa antes
    foreach (var md in Directory.EnumerateFiles(pasta, "*.md"))
        if (!TextChunker.LooksLikeMarkdown(await File.ReadAllTextAsync(md)))
            Console.WriteLine($"    ATENÇÃO: {Path.GetFileName(md)} não tem títulos '#'. Os trechos não vão ter seção; confira o arquivo.");
    // Sem --reindexar: sincroniza (só o que mudou), igual ao sistema faz ao iniciar
    IReadOnlyList<IngestReport> reps;
    if (opts.Reindexar)
        reps = await rag.IngestFolderAsync(pasta, skipExisting: false);
    else
    {
        var sync = await rag.SyncFolderAsync(pasta);
        if (sync.Warning is not null) Console.WriteLine($"    ATENÇÃO: {sync.Warning}");
        foreach (var removida in sync.Removed) Console.WriteLine($"    removida da base: {removida}");
        reps = sync.Files;
    }
    foreach (var rep in reps)
        Console.WriteLine($"    {rep.File}: {rep.Indexed} indexada(s), {rep.Skipped} sem mudança{(rep.LooksScanned ? " · SEM TEXTO (PDF escaneado?)" : "")}");
}

// A base precisa estar indexada (o próprio sistema faz isso ao iniciar)
var documentos = await store.ListSourcesAsync();
if (documentos.Count == 0)
{
    Console.Error.WriteLine("A base vetorial está vazia. Rode o sistema uma vez para indexar, ou use --indexar <pasta>.");
    return 2;
}

string promptDesc;
try
{
    var p = rag.SystemPrompt;
    promptDesc = ragOpts.SystemPromptFile is null ? $"SystemPrompt do appsettings/padrão ({p.Length} caracteres)" : $"arquivo `{ragOpts.SystemPromptFile}` ({p.Length} caracteres)";
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

Juiz? juiz = null;
if (opts.Juiz)
{
    var juizClient = opts.ModeloJuiz is null
        ? sp.GetRequiredService<IChatClient>()
        : AiProviderFactory.CreateChatClient(new ProviderOptions
        {
            Provider = kit.Chat.Provider, Endpoint = kit.Chat.Endpoint, ApiKey = kit.Chat.ApiKey, Model = opts.ModeloJuiz,
        });
    juiz = new Juiz(juizClient);
}

Console.WriteLine();
Console.WriteLine($"  {conjunto.Nome}: {casos.Count} pergunta(s)");
Console.WriteLine($"  embeddings {kit.Embeddings.Model} · base {(ragOpts.Store == VectorStoreKind.File ? ragOpts.FilePath : ragOpts.Store.ToString())}");
Console.WriteLine($"  busca {(ragOpts.Search == SearchMode.Hybrid ? "híbrida (vetor + palavra-chave)" : "só vetor")}");
Console.WriteLine($"  modelo {kit.Chat.Model} · temperatura {ragOpts.Temperature?.ToString(CultureInfo.InvariantCulture) ?? "padrão"} · topK {ragOpts.TopK} · {documentos.Count} parte(s) indexada(s)");
if (!string.IsNullOrWhiteSpace(ragOpts.QuestionReminder)) promptDesc += $" · lembrete: \"{ragOpts.QuestionReminder}\"";
if (opts.SemCitacao) promptDesc += " · sem exigir [n]";
Console.WriteLine($"  prompt: {promptDesc}");
if (juiz is not null) Console.WriteLine($"  juiz: {opts.ModeloJuiz ?? kit.Chat.Model}");
Console.WriteLine();

var resultados = new List<ResultadoCaso>();
foreach (var caso in casos)
{
    // Igual ao sistema: mascara, acrescenta a etapa, busca e responde
    var mascarada = redactor.CreateSession().Redact(caso.Pergunta);
    var consulta = string.IsNullOrWhiteSpace(caso.Etapa) ? mascarada : string.Format(opts.PrefixoEtapa, caso.Etapa) + mascarada;

    var sw = Stopwatch.StartNew();
    var fontes = new List<FonteUsada>();
    var resposta = new StringBuilder();
    List<Verificacao> verificacoes;
    try
    {
        var achados = await rag.SearchAsync(consulta);
        fontes = achados.Select(f => new FonteUsada(f.Number, f.Source, f.Distance, f.Excerpt, f.Via)).ToList();
        await foreach (var t in rag.AskStreamingAsync(consulta, achados)) resposta.Append(t);
        verificacoes = Verificador.Verificar(caso, resposta.ToString(), fontes, exigirCitacao: !opts.SemCitacao);
    }
    catch (Exception ex)
    {
        resposta.Append($"ERRO: {ex.GetType().Name}: {ex.Message}");
        verificacoes = [new("executou sem erro", false, ex.Message)];
    }
    sw.Stop();

    int? nota = null;
    string? motivo = null;
    if (juiz is not null && !string.IsNullOrWhiteSpace(caso.Esperado))
    {
        try { (nota, motivo) = await juiz.AvaliarAsync(caso.Pergunta, caso.Esperado, resposta.ToString(), CancellationToken.None); }
        catch (Exception ex) { motivo = $"juiz falhou: {ex.Message}"; }
    }

    var r = new ResultadoCaso(caso.Id, caso.Pergunta, caso.Esperado, resposta.ToString().Trim(), fontes,
        Verificador.Citacoes(resposta.ToString()), verificacoes, sw.Elapsed.TotalMilliseconds, nota, motivo);
    resultados.Add(r);

    var falhas = r.Verificacoes.Where(v => !v.Passou).Select(v => v.Nome).ToList();
    Console.ForegroundColor = r.Passou ? ConsoleColor.Green : ConsoleColor.Red;
    Console.Write(r.Passou ? "  ✓ " : "  ✗ ");
    Console.ResetColor();
    Console.Write($"{r.Id,-14} {r.LatenciaMs / 1000,5:0.0}s");
    if (nota is not null) Console.Write($"  juiz {nota}/2");
    if (falhas.Count > 0) Console.Write($"  → {string.Join("; ", falhas)}");
    Console.WriteLine();
}

var rodada = new Rodada(DateTimeOffset.Now, conjunto.Nome, kit.Chat.Model, ragOpts.Temperature,
    ragOpts.TopK, ragOpts.MaxDistance, promptDesc, resultados, kit.Embeddings.Model,
    ragOpts.Search == SearchMode.Hybrid ? "híbrida" : "vetor");

// Rodada anterior (mesma pasta de saída) para comparar
Directory.CreateDirectory(saida);
Rodada? anterior = null;
var ultimo = Directory.EnumerateFiles(saida, "avaliacao-*.json").OrderBy(f => f).LastOrDefault();
if (ultimo is not null)
{
    try { anterior = JsonSerializer.Deserialize<Rodada>(await File.ReadAllTextAsync(ultimo), Relatorio.Json); }
    catch { /* formato antigo: ignora */ }
}

var nome = $"avaliacao-{rodada.Data:yyyyMMdd-HHmmss}";
await Gravacao.JsonAsync(Path.Combine(saida, nome + ".json"), rodada, Relatorio.Json);
await File.WriteAllTextAsync(Path.Combine(saida, nome + ".md"), Relatorio.Markdown(rodada, anterior));

Console.WriteLine();
Console.WriteLine("  " + Relatorio.Resumo(rodada));
if (anterior is not null)
{
    var (melhor, pior) = Relatorio.Diferencas(rodada, anterior);
    var delta = (rodada.Taxa - anterior.Taxa) * 100;
    Console.WriteLine($"  vs. rodada anterior: {(delta >= 0 ? "+" : "")}{delta:0} p.p." +
                      (melhor.Count > 0 ? $" · melhoraram: {string.Join(", ", melhor)}" : "") +
                      (pior.Count > 0 ? $" · pioraram: {string.Join(", ", pior)}" : ""));
}
Console.WriteLine($"  relatório: {Path.Combine(saida, nome + ".md")}");
Console.WriteLine();

return opts.Min is { } min && rodada.Taxa * 100 < min ? 1 : 0;

// ─────────────────────────────────────────────────────────────────────────────
sealed class Argumentos
{
    public string Root { get; private set; } = Environment.CurrentDirectory;
    public List<string> Settings { get; } = [];
    public string Perguntas { get; private set; } = "";
    public string? Saida { get; private set; }
    public string? Modelo { get; private set; }
    public double? Temperatura { get; private set; }
    public int? TopK { get; private set; }
    public string? So { get; private set; }
    public bool Juiz { get; private set; }
    /// <summary>Agentes: ignora o campo "memoria" dos casos (comparar com e sem memória de longo prazo).</summary>
    public bool SemMemoria { get; private set; }
    public string? ModeloJuiz { get; private set; }
    public string PrefixoEtapa { get; private set; } = "[Etapa da ficha: {0}] ";
    public double? Min { get; private set; }
    public string? Prompt { get; private set; }
    public string? Lembrete { get; private set; }
    public bool SemCitacao { get; private set; }
    public string? Embeddings { get; private set; }
    public string? Base { get; private set; }
    public string? Indexar { get; private set; }
    public bool Reindexar { get; private set; }
    public string? Busca { get; private set; }
    public string? Revisor { get; private set; }
    public string? Ferramentas { get; private set; }
    public string? Agentes { get; private set; }
    public string? Ataques { get; private set; }
    public bool SemDefesa { get; private set; }
    public string? Grafo { get; private set; }
    public string? SalvarGrafo { get; private set; }

    public static Argumentos? Ler(string[] args)
    {
        var a = new Argumentos();
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                string Valor() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"falta o valor de {args[i]}");
                switch (args[i])
                {
                    case "--root": a.Root = Path.GetFullPath(Valor()); break;
                    case "--settings": a.Settings.Add(Path.GetFullPath(Valor())); break;
                    case "--perguntas": a.Perguntas = Valor(); break;
                    case "--revisor": a.Revisor = Valor(); break;
                    case "--ferramentas": a.Ferramentas = Valor(); break;
                    case "--agentes": a.Agentes = Valor(); break;
                    case "--ataques": a.Ataques = Valor(); break;
                    case "--sem-defesa": a.SemDefesa = true; break;
                    case "--grafo": a.Grafo = Valor(); break;
                    case "--salvar-grafo": a.SalvarGrafo = Valor(); break;
                    case "--saida": a.Saida = Valor(); break;
                    case "--modelo": a.Modelo = Valor(); break;
                    case "--temperatura": a.Temperatura = double.Parse(Valor().Replace(',', '.'), CultureInfo.InvariantCulture); break;
                    case "--topk": a.TopK = int.Parse(Valor()); break;
                    case "--so": a.So = Valor(); break;
                    case "--sem-memoria": a.SemMemoria = true; break;
                    case "--juiz": a.Juiz = true; break;
                    case "--modelo-juiz": a.ModeloJuiz = Valor(); a.Juiz = true; break;
                    case "--prefixo-etapa": a.PrefixoEtapa = Valor(); break;
                    case "--prompt": a.Prompt = Valor(); break;
                    case "--lembrete":
                        a.Lembrete = Valor();
                        if (a.Lembrete.Equals("nenhum", StringComparison.OrdinalIgnoreCase)) a.Lembrete = ""; // o PowerShell 5 descarta "" em argumentos
                        break;
                    case "--sem-citacao": a.SemCitacao = true; break;
                    case "--embeddings": a.Embeddings = Valor(); break;
                    case "--base": a.Base = Valor(); break;
                    case "--indexar": a.Indexar = Valor(); break;
                    case "--reindexar": a.Reindexar = true; break;
                    case "--busca":
                        a.Busca = Valor().ToLowerInvariant() switch
                        {
                            "vetor" or "vector" => "Vector",
                            "hibrida" or "híbrida" or "hybrid" => "Hybrid",
                            var x => throw new ArgumentException($"--busca aceita vetor ou hibrida (veio \"{x}\")"),
                        };
                        break;
                    case "--min": a.Min = double.Parse(Valor().Replace(',', '.'), CultureInfo.InvariantCulture); break;
                    case "-h" or "--help": Ajuda(); return null;
                    default: throw new ArgumentException($"opção desconhecida: {args[i]}");
                }
            }
            if (string.IsNullOrWhiteSpace(a.Perguntas) && a.Revisor is null && a.Ferramentas is null && a.Agentes is null && a.Ataques is null && a.Grafo is null) throw new ArgumentException("informe --perguntas <arquivo.json> (assistente), --revisor <arquivo.json> (revisor de ficha), --ferramentas <arquivo.json> (function calling), --agentes <arquivo.json> (agente), --ataques <arquivo.json> (documentos com injeção) ou --grafo <arquivo.json> (grafo)");
            if (!Directory.Exists(a.Root)) throw new ArgumentException($"pasta --root não existe: {a.Root}");
            return a;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"Erro: {ex.Message}");
            Ajuda();
            return null;
        }
    }

    private static void Ajuda() => Console.WriteLine("""
        aikit-eval --perguntas <arquivo.json> [--root <pasta do sistema>] [--modelo X] [--temperatura N]
                   [--topk N] [--so prefixo] [--juiz] [--modelo-juiz X] [--saida pasta] [--min 0-100]
        Detalhes no topo de tools/AiKit.Eval/Program.cs e no README do AiKit.
        """);
}
