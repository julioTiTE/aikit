namespace AiKit.Rag.Whisper;

/// <summary>Seção "AiKit:Rag:Whisper" do appsettings.</summary>
public sealed class WhisperOptions
{
    public const string SectionName = "AiKit:Rag:Whisper";

    /// <summary>
    /// Arquivo do modelo (ggml-*.bin; baixe com scripts/whisper.ps1). É o que liga o recurso: vazio (padrão), áudio e
    /// vídeo são ignorados, como antes.
    /// </summary>
    public string ModelPath { get; set; } = "";

    /// <summary>Idioma falado ("pt", "en"…). "auto" detecta, mas erra mais em áudio curto.</summary>
    public string Language { get; set; } = "pt";

    /// <summary>
    /// Palavras que o modelo não conhece e costuma escrever errado: siglas e nomes de sistemas ("SIVA, CNES, DNV").
    /// Nunca coloque nome de pessoa.
    /// </summary>
    public string? Vocabulary { get; set; }

    /// <summary>Tamanho aproximado de cada trecho, em segundos. A citação aponta para o começo do trecho.</summary>
    public int PassageSeconds { get; set; } = 45;

    /// <summary>
    /// Onde guardar as transcrições prontas (já mascaradas), relativa à pasta do app ou absoluta. O arquivo só é
    /// transcrito de novo se mudar, ou se mudar o modelo. Trate como os documentos: é o conteúdo dos vídeos.
    /// </summary>
    public string CacheFolder { get; set; } = "data/aikit-transcricoes";

    /// <summary>
    /// Executável do ffmpeg. Vazio: procura no PATH; sem ele, no Windows usa o decodificador do sistema (MP4, MP3, M4A, WMV).
    /// </summary>
    public string? FfmpegPath { get; set; }

    /// <summary>Núcleos usados na transcrição. 0 = metade da máquina, para não travar quem está atendendo.</summary>
    public int Threads { get; set; }

    /// <summary>Arquivo mais longo que isto é recusado (o áudio inteiro fica na memória: cerca de 230 MB por hora).</summary>
    public int MaxMinutes { get; set; } = 120;
}
