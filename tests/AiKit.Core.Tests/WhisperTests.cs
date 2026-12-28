using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using AiKit.Core.Pii;
using AiKit.Rag;
using AiKit.Rag.Whisper;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

public sealed class WhisperTests : IDisposable
{
    private readonly string _raiz = Path.Combine(Path.GetTempPath(), $"aikit-midia-{Guid.NewGuid():N}");
    private readonly string _pasta;
    private readonly FalaFalsa _fala = new();

    public WhisperTests() => Directory.CreateDirectory(_pasta = Path.Combine(_raiz, "docs"));

    // ─────────── LGPD: como o Whisper escreve números ditados (casos vistos com áudio de verdade) ───────────

    [Theory]
    [InlineData("O CPF é 529.982.247-25.", "O CPF é [CPF].")]
    [InlineData("O CPF é 529.982.247 Ifem-25, inventado.", "O CPF é [CPF], inventado.")]         // "hífen" de ouvido
    [InlineData("O CPF é 529 ponto 982 ponto 247 traço 25.", "O CPF é [CPF].")]
    [InlineData("O documento é 529, 982, 247-25.", "O documento é [CPF].")]
    [InlineData("O documento é 529.982.247-26.", "O documento é [CPF].")]                        // dígito ouvido errado
    [InlineData("O cartão é 5, 2, 9, 9, 8, 2, 2, 4, 7, 2, 5. Agora", "O cartão é [NUMERO]. Agora")]
    [InlineData("O telefone é 11 98765-4321.", "O telefone é [TELEFONE].")]
    [InlineData("O telefone é 19.087654.321.", "O telefone é [NUMERO].")]                       // agrupado errado
    [InlineData("Escreva para maria@exemplo.com hoje.", "Escreva para [EMAIL] hoje.")]
    public void Documento_ditado_e_mascarado(string fala, string esperado) => Assert.Equal(esperado, Passages.Mask(fala, new BrazilianPiiRedactor()));

    [Theory]
    [InlineData("Marque em até 30 dias, das 8 às 17 horas, em 24 de dezembro de 2026.")]
    [InlineData("Vale para 2024, 2025, 2026 e 2027.")]
    [InlineData("A portaria 1.234 de 2026, artigo 5, inciso 2.")]
    [InlineData("Passos 1, 2, 3 e 4 do menu 10.")]
    [InlineData("O orçamento foi de 1.250.000 reais.")]
    public void Numero_comum_do_treinamento_fica(string fala) => Assert.Equal(fala, Passages.Mask(fala, new BrazilianPiiRedactor()));

    // ─────────── trechos ───────────

    [Fact]
    public void Trecho_comeca_no_segundo_exato_e_repete_a_ultima_fala()
    {
        var t = Passages.Build([Fala(3, 20, "Primeira parte."), Fala(20, 30, "Segunda parte."), Fala(30, 41, "Terceira parte."), Fala(41, 60, "Quarta parte.")], 45, new BrazilianPiiRedactor());
        Assert.Equal([(3, "Primeira parte. Segunda parte. Terceira parte."), (30, "Terceira parte. Quarta parte.")], t.Select(p => (p.StartSeconds, p.Text)));
    }

    [Fact]
    public void Numero_dividido_em_duas_falas_nao_e_cortado()
    {
        var t = Passages.Build([Fala(0, 44, "O CPF é 529.982."), Fala(44, 50, "247-25, inventado."), Fala(50, 60, "Fim.")], 45, new BrazilianPiiRedactor());
        Assert.DoesNotContain(t, p => p.Text.Any(char.IsDigit));
        Assert.Contains("[CPF]", t[0].Text);
    }

    [Fact]
    public void Invencao_do_silencio_sai()
    {
        var t = Passages.Build([Fala(0, 5, "[Música]"), Fala(5, 9, "Abra a ficha."), Fala(9, 12, "Abra a ficha."), Fala(12, 20, "Legendas pela comunidade Amara.org"), Fala(20, 22, " ... ")], 45, new BrazilianPiiRedactor());
        Assert.Equal("Abra a ficha.", Assert.Single(t).Text);
        Assert.Equal(5, t[0].StartSeconds);
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(754, "12:34")]
    [InlineData(3723, "1:02:03")]
    public void Tempo_da_citacao(int segundos, string esperado) => Assert.Equal(esperado, Passages.Time(segundos));

    // ─────────── leitor e transcrição guardada ───────────

    [Fact]
    public async Task Transcreve_uma_vez_e_guarda_so_o_texto_mascarado()
    {
        var arquivo = Wav("aula.wav", 2);
        _fala.Falas = [Fala(65, 70, "O CPF é 529.982.247-25.")];

        var partes = await Ler(Leitor(), arquivo);
        Assert.Equal([new DocumentPart("aula.wav · 01:05", "O CPF é [CPF].")], partes);

        File.Copy(arquivo, Path.Combine(_pasta, "copia.wav"));   // mesmo conteúdo, outro nome: não transcreve de novo
        Assert.Equal("copia.wav · 01:05", Assert.Single(await Ler(Leitor(), Path.Combine(_pasta, "copia.wav"))).Source);
        Assert.Equal(1, _fala.Vezes);

        var guardado = Assert.Single(Directory.GetFiles(Path.Combine(_raiz, "cache")));
        Assert.DoesNotContain("529", await File.ReadAllTextAsync(guardado));

        _fala.Signature = "outro-modelo";
        await Ler(Leitor(), arquivo);
        Assert.Equal(2, _fala.Vezes);
    }

    [Fact]
    public async Task Recusa_audio_longo_demais()
    {
        var ex = await Assert.ThrowsAsync<DocumentUnreadableException>(() => Ler(Leitor(maxMinutes: 1), Wav("longo.wav", 61)));
        Assert.Contains("MaxMinutes", ex.Message);
        Assert.Equal(0, _fala.Vezes);
    }

    // ─────────── no RAG ───────────

    [Fact]
    public async Task Arquivo_ruim_nao_impede_os_outros_nem_apaga_o_que_ja_valia()
    {
        Wav("aula.wav", 1);
        File.WriteAllText(Path.Combine(_pasta, "z.txt"), "Documento comum.");
        _fala.Falas = [Fala(5, 9, "Como abrir a ficha.")];
        var (rag, store) = Rag(Leitor());
        await rag.SyncFolderAsync(_pasta);
        Assert.Equal(["aula.wav · 00:05", "z.txt"], await Fontes(store));

        _fala.Signature = "modelo-quebrado";
        _fala.Falha = new DocumentUnreadableException("Modelo não encontrado.");
        File.WriteAllText(Path.Combine(_pasta, "novo.txt"), "Outro documento.");
        var r = await rag.SyncFolderAsync(_pasta);

        Assert.Equal(["aula.wav · 00:05", "novo.txt", "z.txt"], await Fontes(store));
        Assert.Equal("Modelo não encontrado.", r.Files.Single(f => f.File == "aula.wav").Error);
        Assert.Equal("aula.wav", r.Files[^1].File);   // documentos primeiro: transcrever demora
    }

    [Fact]
    public async Task Video_refeito_tira_da_base_os_tempos_antigos()
    {
        var arquivo = Wav("aula.wav", 1);
        Wav("aula.wav.wav", 1);   // nome parecido: não pode ser confundido
        _fala.Falas = [Fala(5, 9, "Versão antiga.")];
        var (rag, store) = Rag(Leitor());
        await rag.IngestFolderAsync(_pasta);

        Wav("aula.wav", 2);
        _fala.Falas = [Fala(8, 12, "Versão nova.")];
        await rag.IngestFileAsync(arquivo, skipExisting: false);
        Assert.Equal(["aula.wav · 00:08", "aula.wav.wav · 00:05"], await Fontes(store));
    }

    [Fact]
    public void Sem_modelo_configurado_audio_e_ignorado_como_antes()
    {
        using var sp = Servicos(null);
        Assert.Empty(sp.GetServices<IDocumentReader>());
        Assert.False(Rag().Rag.IsSupported("aula.mp4"));
        Assert.True(Rag(Leitor()).Rag.IsSupported("AULA.MP4"));
        Assert.False(Rag(Leitor()).Rag.IsSupported("planilha.xlsx"));
    }

    [Fact]
    public async Task Modelo_ausente_avisa_o_que_fazer()
    {
        using var sp = Servicos(Path.Combine(_raiz, "nao-existe.bin"));
        var ex = await Assert.ThrowsAsync<DocumentUnreadableException>(() => Ler(sp.GetRequiredService<IDocumentReader>(), Wav("a.wav", 1)));
        Assert.Contains("whisper.ps1", ex.Message);
    }

    // ─────────── de verdade (CI, ou com as variáveis na sua máquina) ───────────

    [WhisperFact]
    public async Task Whisper_de_verdade_transcreve_o_audio_publico()
    {
        using var sp = Servicos(Environment.GetEnvironmentVariable("AIKIT_TEST_WHISPER"));
        var partes = await Ler(sp.GetRequiredService<IDocumentReader>(), Environment.GetEnvironmentVariable("AIKIT_TEST_WHISPER_AUDIO")!);
        Assert.Contains("your country", string.Join(' ', partes.Select(p => p.Text)), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("jfk.wav · 00:00", partes[0].Source);
    }

    [WhisperFact(Ffmpeg = true)]
    public async Task Ffmpeg_le_mp4_e_recusa_playlist_disfarcada()
    {
        var ffmpeg = Environment.GetEnvironmentVariable("AIKIT_TEST_FFMPEG")!;
        var audio = Environment.GetEnvironmentVariable("AIKIT_TEST_WHISPER_AUDIO")!;
        var video = Path.Combine(_pasta, "aula 'com' espaço.mp4");
        var p = new ProcessStartInfo(ffmpeg);
        foreach (var a in new[] { "-v", "error", "-f", "lavfi", "-i", "color=s=160x120:d=11", "-i", audio, "-shortest", "-c:a", "aac", video }) p.ArgumentList.Add(a);
        using (var processo = Process.Start(p)!) await processo.WaitForExitAsync();

        var amostras = await AudioDecoder.DecodeAsync(video, ffmpeg, 5, CancellationToken.None);
        Assert.InRange(amostras.Length / (double)AudioDecoder.SampleRate, 10, 12);

        // Aponta para um arquivo que existe: se o ffmpeg seguisse a playlist, leria
        var playlist = Path.Combine(_pasta, "playlist.mp4");
        File.WriteAllText(playlist, $"#EXTM3U\n#EXT-X-TARGETDURATION:12\n#EXTINF:11,\n{audio}\n#EXT-X-ENDLIST\n");
        await Assert.ThrowsAsync<DocumentUnreadableException>(() => AudioDecoder.DecodeAsync(playlist, ffmpeg, 5, CancellationToken.None));
    }

    // ─────────── apoio ───────────

    private static SpeechSegment Fala(double de, double ate, string texto) => new(TimeSpan.FromSeconds(de), TimeSpan.FromSeconds(ate), texto);

    private static async Task<List<DocumentPart>> Ler(IDocumentReader leitor, string arquivo)
    {
        var partes = new List<DocumentPart>();
        await foreach (var p in leitor.ReadAsync(arquivo)) partes.Add(p);
        return partes;
    }

    private MediaDocumentReader Leitor(int maxMinutes = 120) => new(_fala, new BrazilianPiiRedactor(),
        Options.Create(new WhisperOptions { CacheFolder = "cache", MaxMinutes = maxMinutes }), new Ambiente(_raiz), NullLogger<MediaDocumentReader>.Instance);

    private (RagService Rag, FileVectorStore Store) Rag(params IDocumentReader[] leitores)
    {
        var o = Options.Create(new RagOptions { FilePath = Path.Combine(_raiz, "base.json"), SystemPrompt = "teste" });
        var store = new FileVectorStore(o);
        return (new RagService(null!, new EmbeddingFixo(), store, o, readers: leitores), store);
    }

    private static async Task<string[]> Fontes(IVectorStore store) => [.. (await store.ListSourcesAsync()).Select(s => s.Source).Order(StringComparer.Ordinal)];

    private ServiceProvider Servicos(string? modelo)
    {
        var c = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AiKit:Rag:Whisper:ModelPath"] = modelo,
            ["AiKit:Rag:Whisper:Language"] = "en",
            ["AiKit:Rag:Whisper:CacheFolder"] = Path.Combine(_raiz, "cache"),
        }).Build();
        return new ServiceCollection().AddLogging().AddSingleton<IHostEnvironment>(new Ambiente(_raiz))
            .AddSingleton<IPiiRedactor>(new BrazilianPiiRedactor()).AddAiKitRagWhisper(c).BuildServiceProvider();
    }

    /// <summary>WAV de silêncio no formato que dispensa ffmpeg: PCM 16 bits, mono, 16 kHz.</summary>
    private string Wav(string nome, int segundos)
    {
        var caminho = Path.Combine(_pasta, nome);
        using var w = new BinaryWriter(File.Create(caminho));
        var bytes = segundos * 32000;
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + bytes); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(bytes); w.Write(new byte[bytes]);
        return caminho;
    }

    public void Dispose()
    {
        try { Directory.Delete(_raiz, true); } catch { }
    }

    private sealed class FalaFalsa : ISpeechToText
    {
        public string Signature { get; set; } = "falso";
        public SpeechSegment[] Falas { get; set; } = [];
        public Exception? Falha { get; set; }
        public int Vezes { get; private set; }

        public async IAsyncEnumerable<SpeechSegment> TranscribeAsync(float[] samples, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Vezes++;
            await Task.Yield();
            if (Falha is not null) throw Falha;
            foreach (var f in Falas) yield return f;
        }
    }

    private sealed class Ambiente(string raiz) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testes";
        public string ApplicationName { get; set; } = "AiKit.Testes";
        public string ContentRootPath { get; set; } = raiz;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class EmbeddingFixo : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

/// <summary>Roda só com AIKIT_TEST_WHISPER (modelo), AIKIT_TEST_WHISPER_AUDIO (jfk.wav) e, se pedido, AIKIT_TEST_FFMPEG.</summary>
public sealed class WhisperFactAttribute : FactAttribute
{
    public WhisperFactAttribute() => Conferir();

    public bool Ffmpeg { get => false; set { if (value && Falta("AIKIT_TEST_FFMPEG")) Skip = "Defina AIKIT_TEST_FFMPEG."; } }

    private void Conferir()
    {
        if (Falta("AIKIT_TEST_WHISPER") || Falta("AIKIT_TEST_WHISPER_AUDIO")) Skip = "Defina AIKIT_TEST_WHISPER e AIKIT_TEST_WHISPER_AUDIO.";
    }

    private static bool Falta(string nome) => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(nome));
}
