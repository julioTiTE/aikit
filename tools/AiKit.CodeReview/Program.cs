// Revisor de código do AiKit (R9): lê o diff de um PR, aponta possíveis defeitos com um modelo local e, com --publicar,
// comenta nas linhas. Nunca aprova nem reprova: quem decide é a pessoa.
//
//   gh pr diff 46 > pr.diff
//   dotnet run --project tools/AiKit.CodeReview -- --diff pr.diff [--sarif pasta] [--resumo resumo.md]
//   ... --publicar dono/repo --pr 46 --commit <sha>     (token em GITHUB_TOKEN)
//   dotnet run --project tools/AiKit.CodeReview -- --avaliar tools/AiKit.CodeReview/exemplos/casos.json
//
// Opções: --max-trechos 40 · --minutos 25 · --sem-conferencia (pula a segunda leitura) · --min-precisao N · --min-cobertura N
//         --so sql,ok- (só os casos com esses começos) · --detalhes (mostra as respostas cruas do modelo; só para casos fictícios)
// Modelo: AiKit:Chat (AiKit__Chat__Model etc.); padrão Ollama local com qwen2.5:7b.

using System.Globalization;
using System.Text;
using AiKit.CodeReview;
using AiKit.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

Console.OutputEncoding = Encoding.UTF8;
var flags = new HashSet<string> { "--sem-conferencia", "--detalhes" };
var known = new HashSet<string> { "--diff", "--sarif", "--resumo", "--publicar", "--pr", "--commit", "--avaliar", "--saida", "--max-trechos", "--minutos", "--min-precisao", "--min-cobertura", "--so" };
var opts = new Dictionary<string, string>();
for (var i = 0; i < args.Length; i++)
{
    if (flags.Contains(args[i])) opts[args[i]] = "";
    else if (known.Contains(args[i]) && i + 1 < args.Length) opts[args[i]] = args[++i];
    else { Console.Error.WriteLine($"Opção desconhecida ou sem valor: {args[i]}"); return 2; }
}
string? Opt(string name) => opts.GetValueOrDefault(name);
double? Number(string name) => Opt(name) is { } v ? double.Parse(v, CultureInfo.InvariantCulture) : null;
if (Opt("--diff") is null == Opt("--avaliar") is null) { Console.Error.WriteLine("Informe --diff <arquivo> ou --avaliar <casos.json>."); return 2; }

var config = new ConfigurationBuilder()
    .AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["AiKit:Chat:Provider"] = "Ollama", ["AiKit:Chat:Model"] = "qwen2.5:7b",
        ["AiKit:Embeddings:Provider"] = "Ollama", ["AiKit:Embeddings:Model"] = "bge-m3",   // exigido pela configuração; não é usado aqui
    })
    .AddEnvironmentVariables().Build();
var services = new ServiceCollection();
services.AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
services.AddAiKit(config);
await using var sp = services.BuildServiceProvider();
var model = config["AiKit:Chat:Model"];
var revisor = new Revisor(sp.GetRequiredService<IChatClient>(), verify: Opt("--sem-conferencia") is null, trace: Opt("--avaliar") is not null && Opt("--detalhes") is not null ? Console.WriteLine : null);

if (Opt("--avaliar") is { } casos)
    return await Avaliacao.RodarAsync(casos, revisor, Opt("--saida"), model, Number("--min-precisao"), Number("--min-cobertura"), Opt("--so"));

var hunks = DiffParser.Parse(await File.ReadAllTextAsync(Opt("--diff")!));
var sarif = new List<SarifResult>();
var sarifFiles = Opt("--sarif") is { } folder && Directory.Exists(folder) ? Directory.GetFiles(folder, "*.sarif", SearchOption.AllDirectories) : [];
foreach (var file in sarifFiles) sarif.AddRange(SarifReader.Parse(await File.ReadAllTextAsync(file)));
sarif = SarifReader.InDiff(sarif, hunks);

var result = await revisor.ReviewAsync(hunks, (int)(Number("--max-trechos") ?? 40), TimeSpan.FromMinutes(Number("--minutos") ?? 25));
// O CodeQL já comenta nas linhas dele (regra certa, sem IA): não repetir na mesma linha
var findings = result.Findings.Where(f => !sarif.Any(s => s.File == f.File && s.Line == f.Line)).ToList();

var md = new StringBuilder("## Revisor de código (IA local)\n\n");
md.AppendLine($"Modelo `{model}` · {result.Reviewed} trecho(s) lido(s) · {findings.Count} ponto(s) para conferir. É só sugestão: não aprova nem reprova.\n");
if (result.Skipped > 0) md.AppendLine($"⚠️ {result.Skipped} trecho(s) **não foram lidos** (limite de quantidade ou de tempo).\n");
if (result.Failed > 0) md.AppendLine($"⚠️ {result.Failed} trecho(s) falharam (modelo fora do ar ou lento demais).\n");
foreach (var f in findings) md.AppendLine($"- `{f.File}:{f.Line}` **{Revisor.Kinds[f.Kind].Title}**{(f.Kind == "segredo_no_codigo" ? "" : ": " + f.Problem)}");
md.AppendLine(sarifFiles.Length == 0 ? "\nCodeQL: resultado não disponível nesta execução." : $"\nCodeQL: {sarif.Count} achado(s) em linhas novas.");
foreach (var s in sarif) md.AppendLine($"- `{s.File}:{s.Line}` {s.Rule}");
if (result.Suspicious.Count > 0) md.AppendLine($"\n⚠️ Texto que parece uma ordem para a IA em: {string.Join(", ", result.Suspicious.Select(x => $"`{x}`"))}. Confira à mão.");
Console.WriteLine(md);
if (Opt("--resumo") is { } summary) await File.AppendAllTextAsync(summary, md.ToString());

// Nenhum trecho lido de verdade: o verde não pode parecer "sem problemas"
if (result.Reviewed > 0 && result.Failed == result.Reviewed) { Console.Error.WriteLine("Nenhum trecho foi revisado."); return 1; }

if (Opt("--publicar") is { } repo)
{
    var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
    if (string.IsNullOrEmpty(token) || Opt("--pr") is not { } pr || Opt("--commit") is not { } commit)
    { Console.Error.WriteLine("--publicar exige --pr, --commit e o GITHUB_TOKEN no ambiente."); return 2; }
    using var http = GitHubPublisher.CreateClient(token);
    Console.WriteLine($"Comentários novos: {await new GitHubPublisher(http, repo, int.Parse(pr), commit).PublishAsync(findings)}");
}
return 0;
