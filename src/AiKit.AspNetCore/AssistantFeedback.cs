using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AiKit.AspNetCore;

/// <summary>
/// Uma avaliação de resposta (👍/👎). Pergunta, resposta e comentário chegam aqui JÁ MASCARADOS (LGPD).
/// Cada 👎 é uma pergunta real que o assistente errou: vira caso no avaliador e correção nos documentos.
/// </summary>
public sealed record AssistantFeedback(
    DateTime When,
    string? User,
    string? Stage,
    string Question,
    string Answer,
    bool Helpful,
    string? Comment,
    IReadOnlyList<string> Sources);

/// <summary>Onde as avaliações ficam. O padrão grava num arquivo; um sistema pode trocar por tabela no banco.</summary>
public interface IAssistantFeedbackSink
{
    Task SaveAsync(AssistantFeedback feedback, CancellationToken ct = default);

    /// <summary>As mais recentes primeiro.</summary>
    Task<IReadOnlyList<AssistantFeedback>> ListAsync(int max, CancellationToken ct = default);
}

/// <summary>Grava uma avaliação por linha (JSON Lines) em AssistantOptions.FeedbackFile.</summary>
public sealed class FileFeedbackSink(IOptions<AssistantOptions> options, IHostEnvironment env) : IAssistantFeedbackSink
{
    private static readonly SemaphoreSlim Lock = new(1, 1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private string FilePath
    {
        get
        {
            var f = options.Value.FeedbackFile;
            return Path.IsPathRooted(f) ? f : Path.Combine(env.ContentRootPath, f);
        }
    }

    public async Task SaveAsync(AssistantFeedback feedback, CancellationToken ct = default)
    {
        var line = JsonSerializer.Serialize(feedback, Json) + Environment.NewLine;
        await Lock.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            await File.AppendAllTextAsync(FilePath, line, ct);
        }
        finally { Lock.Release(); }
    }

    public async Task<IReadOnlyList<AssistantFeedback>> ListAsync(int max, CancellationToken ct = default)
    {
        if (!File.Exists(FilePath)) return [];
        string[] lines;
        await Lock.WaitAsync(ct);
        try { lines = await File.ReadAllLinesAsync(FilePath, ct); }
        finally { Lock.Release(); }

        var result = new List<AssistantFeedback>();
        for (var i = lines.Length - 1; i >= 0 && result.Count < max; i--)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            try
            {
                var f = JsonSerializer.Deserialize<AssistantFeedback>(lines[i], Json);
                if (f is not null) result.Add(f);
            }
            catch (JsonException) { /* linha corrompida: ignora */ }
        }
        return result;
    }
}
