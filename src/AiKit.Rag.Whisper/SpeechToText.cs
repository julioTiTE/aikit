using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using Whisper.net;

namespace AiKit.Rag.Whisper;

/// <summary>Um pedaço de fala com o tempo em que foi dito.</summary>
public sealed record SpeechSegment(TimeSpan Start, TimeSpan End, string Text);

/// <summary>Fala → texto. O padrão é o Whisper local; troque registrando outra implementação antes do AddAiKitRagWhisper.</summary>
public interface ISpeechToText
{
    /// <summary>Muda quando o resultado pode mudar (modelo, idioma…): entra na chave da transcrição guardada.</summary>
    string Signature { get; }

    /// <param name="samples">Áudio mono, 16 kHz, de -1 a 1.</param>
    IAsyncEnumerable<SpeechSegment> TranscribeAsync(float[] samples, CancellationToken ct = default);
}

/// <summary>Whisper (OpenAI) rodando nesta máquina pelo whisper.cpp: o áudio não sai daqui.</summary>
internal sealed class WhisperSpeechToText(IOptions<WhisperOptions> options) : ISpeechToText
{
    private readonly WhisperOptions _o = options.Value;

    public string Signature
    {
        get
        {
            var model = new FileInfo(_o.ModelPath);
            return $"{model.Name}|{(model.Exists ? model.Length : 0)}|{_o.Language}|{_o.Vocabulary}";
        }
    }

    public async IAsyncEnumerable<SpeechSegment> TranscribeAsync(float[] samples, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!File.Exists(_o.ModelPath))
            throw new DocumentUnreadableException("Modelo do Whisper não encontrado (AiKit:Rag:Whisper:ModelPath). Baixe com scripts/whisper.ps1.");

        // Carregado por arquivo e solto no fim: o modelo ocupa de 0,3 a 1 GB, e transcrever é raro
        using var factory = Load();
        await using var processor = Build(factory);
        await foreach (var s in processor.ProcessAsync(samples, ct))
            yield return new SpeechSegment(s.Start, s.End, s.Text);
    }

    private WhisperFactory Load() => Try(() => WhisperFactory.FromPath(_o.ModelPath));

    private WhisperProcessor Build(WhisperFactory factory) => Try(() =>
    {
        var builder = factory.CreateBuilder()
            .WithLanguage(_o.Language)
            .WithThreads(_o.Threads > 0 ? _o.Threads : Math.Max(1, Environment.ProcessorCount / 2));
        if (!string.IsNullOrWhiteSpace(_o.Vocabulary)) builder = builder.WithPrompt(_o.Vocabulary);
        return builder.Build();
    });

    // Modelo estragado ou biblioteca nativa que não carrega: os outros documentos da pasta continuam sendo indexados
    private static T Try<T>(Func<T> start)
    {
        try { return start(); }
        catch (Exception ex)
        {
            throw new DocumentUnreadableException("O Whisper não iniciou: confira o arquivo do modelo e, no Linux, instale a libgomp1.", ex);
        }
    }
}
