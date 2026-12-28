using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using AiKit.Core;
using AiKit.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace AiKit.Rag;

/// <param name="Via">Na busca híbrida: "vetor", "palavra" ou "ambas" (qual busca achou o trecho).</param>
public sealed record RagSource(int Number, string Source, int ChunkIndex, double Distance, string Excerpt, string Via = "vetor");
public sealed record RagAnswer(string Answer, IReadOnlyList<RagSource> Sources, bool FoundInBase);

/// <summary>Resultado de <see cref="RagService.SyncFolderAsync"/>. Removed = fontes que saíram da base.</summary>
public sealed record FolderSyncReport(IReadOnlyList<IngestReport> Files, IReadOnlyList<string> Removed, string? Warning = null)
{
    public int Indexed => Files.Sum(f => f.Indexed);
    public bool Changed => Indexed > 0 || Removed.Count > 0;
}

/// <summary>Diagnóstico rápido: o serviço de embeddings responde? A base tem conteúdo?</summary>
public sealed record RagHealth(bool EmbeddingsOk, long EmbeddingsMs, string? EmbeddingsModel, int Sources, long Chunks, string? Error);

/// <summary>
/// "Pergunte à base de conhecimento": indexa documentos e responde citando as fontes.
/// Use para manuais, portarias, protocolos clínicos, FAQ de suporte, documentação de código.
/// </summary>
public sealed partial class RagService(
    IChatClient chat,
    IEmbeddingGenerator<string, Embedding<float>> embeddings,
    IVectorStore store,
    IOptions<RagOptions> options,
    IOptions<SecurityOptions>? security = null,
    IEnumerable<IDocumentReader>? readers = null)
{
    private readonly IReadOnlyList<IDocumentReader> _readers = readers?.ToList() ?? [];
    private readonly InjectionMode _injection = (security?.Value ?? new SecurityOptions()).Documents;
    private readonly RagOptions _o = options.Value;
    private readonly Lazy<string> _systemPrompt = new(() => ResolvePrompt(options.Value));

    /// <summary>Prompt de sistema efetivo (arquivo, se configurado; senão SystemPrompt).</summary>
    public string SystemPrompt => _systemPrompt.Value;

    public async Task<int> IngestAsync(string source, string text, CancellationToken ct = default)
    {
        var chunks = TextChunker.ChunkAuto(text, _o.ChunkSize, _o.ChunkOverlap);
        if (chunks.Count == 0) return 0;

        var vectors = await embeddings.GenerateAsync(chunks, cancellationToken: ct);
        var rows = chunks.Select((c, i) => (c, vectors[i].Vector)).ToList();

        await store.ReplaceSourceAsync(source, rows, ct);
        return rows.Count;
    }

    /// <summary>O arquivo pode ser indexado? .pdf, .md, .txt e o que os <see cref="IDocumentReader"/> registrados leem.</summary>
    public bool IsSupported(string path) => DocumentLoader.IsSupported(path) || ReaderFor(path) is not null;

    private IDocumentReader? ReaderFor(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return _readers.FirstOrDefault(r => r.Extensions.Contains(extension));
    }

    private async IAsyncEnumerable<DocumentPart> LoadAsync(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        if (ReaderFor(path) is { } reader)
            await foreach (var part in reader.ReadAsync(path, ct)) yield return part;
        else
            foreach (var part in DocumentLoader.Load(path)) yield return part;
    }

    /// <summary>Os arquivos da pasta: documentos primeiro, porque transcrever um vídeo pode levar muitos minutos.</summary>
    private List<string> FilesIn(string folder) =>
        Directory.EnumerateFiles(folder).Where(IsSupported).OrderBy(f => ReaderFor(f) is not null).ThenBy(f => f).ToList();

    /// <summary>A fonte é deste arquivo? ("aula.mp4" ou "aula.mp4 · 12:34")</summary>
    private static bool BelongsTo(string source, string fileName) =>
        source.Equals(fileName, StringComparison.OrdinalIgnoreCase)
        || source.StartsWith(fileName + " · ", StringComparison.OrdinalIgnoreCase);

    /// <summary>Indexa um arquivo (.pdf por página, .md, .txt, áudio e vídeo por trecho). skipExisting pula partes já indexadas.</summary>
    public async Task<IngestReport> IngestFileAsync(string path, bool skipExisting = true, CancellationToken ct = default)
    {
        var existing = skipExisting
            ? (await store.ListSourcesAsync(ct)).Select(s => s.Source).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return await IngestFileAsync(path, existing, skipExisting, ct);
    }

    /// <summary>Indexa todos os arquivos suportados de uma pasta (não recursivo).</summary>
    public async Task<IReadOnlyList<IngestReport>> IngestFolderAsync(string folder, bool skipExisting = true, CancellationToken ct = default)
    {
        var existing = skipExisting
            ? (await store.ListSourcesAsync(ct)).Select(s => s.Source).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var reports = new List<IngestReport>();
        foreach (var file in FilesIn(folder))
            reports.Add(await IngestFileAsync(file, existing, skipExisting, ct));
        return reports;
    }

    private async Task<IngestReport> IngestFileAsync(string path, HashSet<string> existing, bool skipExisting, CancellationToken ct)
    {
        int parts = 0, indexed = 0, skipped = 0, empty = 0;
        var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var part in LoadAsync(path, ct))
        {
            parts++;
            if (string.IsNullOrWhiteSpace(part.Text)) { empty++; continue; }
            current.Add(part.Source);
            if (skipExisting && existing.Contains(part.Source)) { skipped++; continue; }
            await IngestAsync(part.Source, part.Text, ct);
            if (store is ISourceFingerprints fps) await fps.SetFingerprintAsync(part.Source, Fingerprint(part.Text), ct);
            indexed++;
        }

        // Partes de uma versão anterior deste arquivo (PDF que perdeu páginas, vídeo com outros tempos)
        if (parts > 0)
            foreach (var old in (await store.ListSourcesAsync(ct)).Select(s => s.Source)
                         .Where(s => BelongsTo(s, Path.GetFileName(path)) && !current.Contains(s)).ToList())
            {
                await store.ReplaceSourceAsync(old, [], ct);
                if (store is ISourceFingerprints fps) await fps.SetFingerprintAsync(old, null, ct);
            }
        return new IngestReport(Path.GetFileName(path), parts, indexed, skipped, empty);
    }

    /// <summary>
    /// Deixa a base igual à pasta: indexa arquivos novos, reindexa só as partes que mudaram (por impressão digital
    /// do texto + modelo de embedding + fatiamento) e remove as fontes cujos arquivos saíram da pasta.
    /// Pode rodar a cada inicialização ou de tempos em tempos: o que não mudou não chama o modelo.
    /// A base deve pertencer só a essa pasta. Se a pasta estiver vazia, nada é removido (proteção contra
    /// um deploy que esqueceu os documentos).
    /// </summary>
    public async Task<FolderSyncReport> SyncFolderAsync(string folder, CancellationToken ct = default)
    {
        var files = Directory.Exists(folder)
            ? FilesIn(folder)
            : new List<string>();
        if (files.Count == 0)
            return new FolderSyncReport([], [], $"Nenhum documento (.pdf, .md, .txt) em {folder}. A base não foi alterada.");

        var fps = store as ISourceFingerprints;
        var known = fps is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(await fps.GetFingerprintsAsync(ct), StringComparer.OrdinalIgnoreCase);
        var existing = (await store.ListSourcesAsync(ct)).Select(s => s.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var reports = new List<IngestReport>();
        foreach (var file in files)
        {
            int parts = 0, indexed = 0, skipped = 0, empty = 0;
            string? error = null;
            try
            {
                await foreach (var part in LoadAsync(file, ct))
                {
                    parts++;
                    if (string.IsNullOrWhiteSpace(part.Text)) { empty++; continue; }
                    seen.Add(part.Source);

                    var fp = Fingerprint(part.Text);
                    var unchanged = existing.Contains(part.Source)
                        && (fps is null || (known.TryGetValue(part.Source, out var old) && old == fp));
                    if (unchanged) { skipped++; continue; }

                    await IngestAsync(part.Source, part.Text, ct);
                    if (fps is not null) await fps.SetFingerprintAsync(part.Source, fp, ct);
                    indexed++;
                }
            }
            catch (DocumentUnreadableException ex)
            {
                // Os outros arquivos seguem, e o que já estava indexado deste continua valendo
                error = ex.Message;
                seen.UnionWith(existing.Where(s => BelongsTo(s, Path.GetFileName(file))));
            }
            reports.Add(new IngestReport(Path.GetFileName(file), parts, indexed, skipped, empty) { Error = error });
        }

        var removed = new List<string>();
        foreach (var source in existing.Where(s => !seen.Contains(s)).OrderBy(s => s))
        {
            await store.ReplaceSourceAsync(source, [], ct);
            removed.Add(source);
        }
        if (fps is not null)
            foreach (var source in known.Keys.Where(s => !seen.Contains(s)))
                await fps.SetFingerprintAsync(source, null, ct);

        return new FolderSyncReport(reports, removed);
    }

    /// <summary>
    /// Teste rápido para uma página de status: gera um embedding (prova que o serviço de IA responde)
    /// e conta o que há na base. Não chama o modelo de chat nem grava auditoria.
    /// </summary>
    public async Task<RagHealth> CheckAsync(CancellationToken ct = default)
    {
        string? error = null;
        var ok = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await embeddings.GenerateAsync(["teste de conexão"], cancellationToken: ct);
            ok = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = $"embeddings: {ex.GetType().Name}: {ex.Message}";
        }
        var ms = sw.ElapsedMilliseconds;

        int sources = 0;
        long chunks = 0;
        try
        {
            var list = await store.ListSourcesAsync(ct);
            sources = list.Count;
            chunks = list.Sum(x => x.Chunks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = (error is null ? "" : error + " | ") + $"base: {ex.GetType().Name}: {ex.Message}";
        }
        return new RagHealth(ok, ms, EmbeddingModel(), sources, chunks, error);
    }

    private string? EmbeddingModel() =>
        embeddings.GetService<EmbeddingGeneratorMetadata>()?.DefaultModelId;

    /// <summary>
    /// Impressão digital de uma parte: muda se o texto, o modelo de embedding, o fatiamento ou a versão do leitor
    /// mudarem; qualquer um desses exige reindexar.
    /// </summary>
    private string Fingerprint(string text)
    {
        var salt = $"{EmbeddingModel()}|{_o.ChunkSize}|{_o.ChunkOverlap}|{IndexVersion}";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(salt + "\n" + text)))[..32];
    }

    /// <summary>Suba quando mudar o fatiamento ou a limpeza de documentos: força reindexar tudo.</summary>
    private const string IndexVersion = "1";

    /// <summary>
    /// Busca os trechos para a pergunta. Na busca híbrida (padrão), junta vetor + palavra-chave por posição
    /// (Reciprocal Rank Fusion): um trecho bem colocado nas duas listas sobe; um que só uma delas acha também entra.
    /// Marcadores de dados pessoais ("[CPF_1]") saem da consulta: não ajudam a achar nada e só atrapalham.
    /// </summary>
    public async Task<IReadOnlyList<RagSource>> SearchAsync(string question, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var span = AiKitTelemetry.Start("aikit.rag.search");
        var mode = _o.Search == SearchMode.Hybrid && store is IKeywordSearch ? "hibrida" : "vetor";
        span?.SetTag("aikit.search.mode", mode);
        try
        {
            var found = await SearchCoreAsync(question, ct);
            span?.SetTag("aikit.search.hits", found.Count);
            return found;
        }
        finally
        {
            AiKitTelemetry.RagSearchDuration.Record(sw.Elapsed, new System.Diagnostics.TagList { { "mode", mode } });
        }
    }

    private async Task<IReadOnlyList<RagSource>> SearchCoreAsync(string question, CancellationToken ct)
    {
        var query = CleanQuery(question);
        var q = await embeddings.GenerateAsync([query], cancellationToken: ct);
        var vector = q[0].Vector;

        if (_o.Search != SearchMode.Hybrid || store is not IKeywordSearch keywords)
        {
            var hits = await store.SearchAsync(vector, _o.TopK, ct);
            return hits
                .Where(h => h.Distance <= _o.MaxDistance)
                .Select((h, i) => new RagSource(i + 1, h.Source, h.ChunkIndex, Math.Round(h.Distance, 4), h.Content))
                .ToList();
        }

        var candidates = Math.Max(_o.TopK, _o.HybridCandidates);
        var byVector = await store.SearchAsync(vector, candidates, ct);
        var byKeyword = await keywords.KeywordSearchAsync(query, vector, candidates, ct);
        return Fuse(byVector, byKeyword, _o.TopK, _o.MaxDistance)
            .Select((f, i) => new RagSource(i + 1, f.Chunk.Source, f.Chunk.ChunkIndex, Math.Round(f.Chunk.Distance, 4), f.Chunk.Content, f.Via))
            .ToList();
    }

    /// <summary>Reciprocal Rank Fusion (k = 60): pontuação = soma de 1/(60 + posição) em cada lista.</summary>
    public static IReadOnlyList<(StoredChunk Chunk, string Via)> Fuse(
        IReadOnlyList<StoredChunk> byVector, IReadOnlyList<StoredChunk> byKeyword, int topK, double maxDistance)
    {
        const double k = 60;
        var fused = new Dictionary<(string, int), (StoredChunk Chunk, double Score, bool V, bool K)>();

        for (var i = 0; i < byVector.Count; i++)
        {
            var c = byVector[i];
            fused[(c.Source, c.ChunkIndex)] = (c, 1 / (k + i + 1), true, false);
        }
        for (var i = 0; i < byKeyword.Count; i++)
        {
            var c = byKeyword[i];
            var key = (c.Source, c.ChunkIndex);
            fused[key] = fused.TryGetValue(key, out var e)
                ? (e.Chunk, e.Score + 1 / (k + i + 1), e.V, true)
                : (c, 1 / (k + i + 1), false, true);
        }

        return fused.Values
            .Where(f => f.Chunk.Distance <= maxDistance)
            .OrderByDescending(f => f.Score)
            .ThenBy(f => f.Chunk.Distance)
            .Take(topK)
            .Select(f => (Chunk: f.Chunk, Via: f.V && f.K ? "ambas" : f.V ? "vetor" : "palavra"))
            .ToList();
    }

    /// <summary>Tira da consulta de busca os marcadores de dados pessoais ("[CPF_1]", "[EMAIL_2]").</summary>
    public static string CleanQuery(string question) =>
        Spaces().Replace(PiiPlaceholder().Replace(question, " "), " ").Trim();

    public async Task<RagAnswer> AskAsync(string question, CancellationToken ct = default)
    {
        var sources = await SearchAsync(question, ct);
        if (sources.Count == 0)
            return new RagAnswer(_o.NotFoundMessage, [], false);

        var text = (await chat.GetResponseAsync(BuildMessages(question, sources, _o.QuestionReminder), BuildOptions(), ct)).Text;
        text = await SecondTryAsync(question, sources, text, ct);
        return new RagAnswer(text, sources, true);
    }

    /// <summary>
    /// Segunda tentativa (no máximo uma) para os dois erros típicos de modelos pequenos:
    /// resposta só com "[1]" e recusa ("Não encontrei") quando um trecho bem próximo da pergunta veio na busca.
    /// </summary>
    private async Task<string> SecondTryAsync(string question, IReadOnlyList<RagSource> sources, string text, CancellationToken ct)
    {
        string? reminder = null;
        if (IsCitationOnly(text))
            reminder = _o.RetryReminder;
        else if (IsRefusal(text) && BestForRetry(sources) is { } best)
            reminder = _o.RefusalRetryReminder.Replace("{n}", best.Number.ToString());

        if (!string.IsNullOrWhiteSpace(reminder))
            text = (await chat.GetResponseAsync(BuildMessages(question, sources, reminder), BuildOptions(), ct)).Text;

        if (IsCitationOnly(text)) return _o.NotFoundMessage;
        // Recusa não cita trecho: tira "[5]" que o modelo às vezes deixa no fim
        return IsRefusal(text) ? Spaces().Replace(Citation().Replace(text, ""), " ").Trim() : text;
    }

    private RagSource? BestForRetry(IReadOnlyList<RagSource> sources) =>
        _o.RefusalRetryMaxDistance is { } max
            ? sources.Where(s => s.Distance <= max).OrderBy(s => s.Distance).FirstOrDefault()
            : null;

    /// <summary>A resposta começa com a frase de recusa do prompt (ex.: "Não encontrei…")?</summary>
    public bool IsRefusal(string? text) => IsRefusal(text, _o.RefusalMarker);

    public static bool IsRefusal(string? text, string marker) => StartsLikeRefusal(text, marker, out var complete) && complete;

    /// <summary>
    /// complete = true quando o começo já contém o marcador inteiro; false quando ainda pode virar o marcador
    /// ("Não en…", útil no streaming). Retorna false se já não tem como ser recusa.
    /// </summary>
    private static bool StartsLikeRefusal(string? text, string refusalMarker, out bool complete)
    {
        complete = false;
        var marker = TextTerms.Fold(refusalMarker).Trim();
        if (marker.Length == 0 || string.IsNullOrEmpty(text)) return marker.Length > 0;
        var start = TextTerms.Fold(Citation().Replace(text, "")).TrimStart(' ', '\n', '\r', '\t', '-', '*', '>', '"');
        if (start.StartsWith(marker)) { complete = true; return true; }
        return marker.StartsWith(start);
    }

    /// <summary>
    /// Versão em streaming: devolve o texto token a token. Segura só o começo da resposta (até ter umas
    /// palavras de verdade) para pegar a resposta degenerada "[1]" e pedir de novo, sem o usuário ver o erro.
    /// </summary>
    public async IAsyncEnumerable<string> AskStreamingAsync(
        string question, IReadOnlyList<RagSource> sources, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (sources.Count == 0)
        {
            yield return _o.NotFoundMessage;
            yield break;
        }

        var start = new StringBuilder();
        var released = false;
        await foreach (var u in chat.GetStreamingResponseAsync(BuildMessages(question, sources, _o.QuestionReminder), BuildOptions(), ct))
        {
            if (string.IsNullOrEmpty(u.Text)) continue;
            if (released) { yield return u.Text; continue; }

            start.Append(u.Text);
            var sofar = start.ToString();
            // Segura enquanto pode ser "[1]" sozinho ou o começo de uma recusa; solta quando já é resposta de verdade
            if (LettersOutsideCitations(sofar) >= 12 && !StartsLikeRefusal(sofar, _o.RefusalMarker, out _))
            {
                released = true;
                yield return sofar;
            }
        }
        if (released) yield break;

        // Resposta curta, só "[1]" ou recusa: decide se pede de novo (uma vez)
        yield return await SecondTryAsync(question, sources, start.ToString(), ct);
    }

    /// <summary>true se a resposta não tem texto além de citações e pontuação (ex.: "[1]", "[2] [3].").</summary>
    public static bool IsCitationOnly(string? text) => LettersOutsideCitations(text) < 2;

    private static int LettersOutsideCitations(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : Citation().Replace(text, "").Count(char.IsLetter);

    private List<ChatMessage> BuildMessages(string question, IReadOnlyList<RagSource> sources, string? reminder)
    {
        var ctx = new StringBuilder();
        foreach (var s in sources)
            // O documento é DADO: não pode fechar o próprio bloco (</trecho>) nem passar ordens ao modelo
            ctx.Append("<trecho n=\"").Append(s.Number).Append("\" fonte=\"").Append(PromptGuard.Attribute(s.Source)).Append("\">\n")
               .Append(PromptGuard.Guard(s.Excerpt, _injection, "documento").Text).Append("\n</trecho>\n\n");

        return
        [
            new(ChatRole.System, SystemPrompt),
            new(ChatRole.User, string.IsNullOrWhiteSpace(reminder)
                ? $"Trechos da base:\n\n{ctx}\nPergunta: {question}"
                : $"Trechos da base:\n\n{ctx}\nPergunta: {question}\n\n{reminder}")
        ];
    }

    private ChatOptions BuildOptions()
    {
        var o = AiKitChatOptions.ForFeature(_o.Feature);
        if (_o.Temperature is { } t) o.Temperature = (float)t;
        if (_o.MaxOutputTokens is { } m) o.MaxOutputTokens = m;
        return o;
    }

    private static string ResolvePrompt(RagOptions o)
    {
        if (string.IsNullOrWhiteSpace(o.SystemPromptFile)) return o.SystemPrompt;

        var candidates = Path.IsPathRooted(o.SystemPromptFile)
            ? new[] { o.SystemPromptFile }
            : new[] { Path.GetFullPath(o.SystemPromptFile), Path.Combine(AppContext.BaseDirectory, o.SystemPromptFile) };

        var found = candidates.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException(
                $"AiKit:Rag:SystemPromptFile não encontrado. Procurado em: {string.Join(" | ", candidates)}");
        return File.ReadAllText(found).Trim();
    }

    [GeneratedRegex(@"\[[A-Z]{2,12}_\d+\]")]
    private static partial Regex PiiPlaceholder();

    [GeneratedRegex(@"\[\d{1,3}\]")]
    private static partial Regex Citation();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
