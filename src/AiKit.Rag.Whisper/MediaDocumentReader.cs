using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AiKit.Core;
using AiKit.Core.Pii;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiKit.Rag.Whisper;

/// <summary>Áudio e vídeo como documentos do RAG: "aula.mp4 · 12:34" é a fonte de cada trecho.</summary>
internal sealed class MediaDocumentReader(
    ISpeechToText speech, IPiiRedactor redactor, IOptions<WhisperOptions> options, IHostEnvironment env, ILogger<MediaDocumentReader> log) : IDocumentReader
{
    /// <summary>Suba quando mudar o corte dos trechos ou o mascaramento: força transcrever de novo.</summary>
    private const string Version = "1";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly WhisperOptions _o = options.Value;
    private readonly SemaphoreSlim _one = new(1, 1);   // uma transcrição por vez: ela já usa vários núcleos

    public IReadOnlyCollection<string> Extensions { get; } =
        [".mp3", ".mp4", ".m4a", ".wav", ".wma", ".wmv", ".ogg", ".flac", ".mkv", ".webm", ".mov", ".avi", ".aac"];

    public async IAsyncEnumerable<DocumentPart> ReadAsync(string path, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var name = Path.GetFileName(path);
        foreach (var p in await TranscribeAsync(path, ct))
            yield return new DocumentPart($"{name} · {Passages.Time(p.StartSeconds)}", p.Text);
    }

    private async Task<IReadOnlyList<Passage>> TranscribeAsync(string path, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var cache = Path.Combine(CacheFolder(), await KeyAsync(path, ct) + ".json");
            if (await ReadCacheAsync(cache, ct) is { } ready) return ready;

            using var span = AiKitTelemetry.Start("aikit.rag.transcribe");
            var sw = Stopwatch.StartNew();
            log.LogInformation("Whisper: transcrevendo {Arquivo}. Sem GPU, pode levar tanto quanto a duração dele.", Path.GetFileName(path));
            try
            {
                var samples = await AudioDecoder.DecodeAsync(path, _o.FfmpegPath, _o.MaxMinutes, ct);
                var seconds = samples.Length / AudioDecoder.SampleRate;
                span?.SetTag("aikit.audio.seconds", seconds);

                var segments = new List<SpeechSegment>();
                await foreach (var s in speech.TranscribeAsync(samples, ct)) segments.Add(s);
                var passages = Passages.Build(segments, _o.PassageSeconds, redactor);

                // Só daqui para baixo algo é gravado, e já mascarado
                await WriteCacheAsync(cache, passages, ct);
                log.LogInformation("Whisper: {Arquivo} transcrito ({Duracao} de áudio em {Segundos} s, {Trechos} trechos).",
                    Path.GetFileName(path), Passages.Time(seconds), (int)sw.Elapsed.TotalSeconds, passages.Count);
                return passages;
            }
            catch (Exception ex)
            {
                span.Fail(ex);
                throw;
            }
        }
        finally
        {
            _one.Release();
        }
    }

    private string CacheFolder() =>
        Path.IsPathRooted(_o.CacheFolder) ? _o.CacheFolder : Path.Combine(env.ContentRootPath, _o.CacheFolder);

    /// <summary>Pelo conteúdo, e não pelo nome ou data: um deploy que recopia os arquivos não transcreve tudo de novo.</summary>
    private async Task<string> KeyAsync(string path, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{Version}|{_o.PassageSeconds}|{speech.Signature}\n"));
        await using var file = File.OpenRead(path);
        hash.AppendData(await SHA256.HashDataAsync(file, ct));
        return Convert.ToHexString(hash.GetHashAndReset())[..32].ToLowerInvariant();
    }

    private static async Task<IReadOnlyList<Passage>?> ReadCacheAsync(string file, CancellationToken ct)
    {
        if (!File.Exists(file)) return null;
        try { return JsonSerializer.Deserialize<List<Passage>>(await File.ReadAllTextAsync(file, ct), Json); }
        catch (JsonException) { return null; }   // estragado: transcreve de novo
    }

    private static async Task WriteCacheAsync(string file, IReadOnlyList<Passage> passages, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(passages, Json), ct);
        File.Move(temp, file, overwrite: true);   // quem lê nunca vê o arquivo pela metade
    }
}
