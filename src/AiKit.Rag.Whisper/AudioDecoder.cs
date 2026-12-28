using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;
using NAudio.Wave;

namespace AiKit.Rag.Whisper;

/// <summary>
/// Abre áudio ou vídeo e devolve o que o Whisper espera: mono, 16 kHz. Ordem: WAV já nesse formato (sem depender de
/// nada), ffmpeg (se houver) e, no Windows, o decodificador do sistema (Media Foundation).
/// </summary>
internal static class AudioDecoder
{
    public const int SampleRate = 16000;

    // Só arquivos de mídia. Sem isto, um "aula.mp4" que na verdade é uma playlist faria o ffmpeg abrir outros
    // arquivos do servidor ou endereços da rede.
    private const string Formats = "mov,mp3,wav,ogg,flac,matroska,webm,asf,avi,aac";

    public static async Task<float[]> DecodeAsync(string path, string? ffmpegPath, int maxMinutes, CancellationToken ct)
    {
        var limit = (long)Math.Max(1, maxMinutes) * 60 * SampleRate;
        if (Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase) && TryReadPlainWav(path, limit) is { } plain)
            return plain;
        if (FindFfmpeg(ffmpegPath) is { } ffmpeg)
            return await WithFfmpegAsync(ffmpeg, path, limit, ct);
        if (OperatingSystem.IsWindows())
            return await Task.Run(() => OperatingSystem.IsWindows() ? WithWindows(path, limit, ct) : [], ct);
        throw new DocumentUnreadableException("Para ler este áudio ou vídeo, instale o ffmpeg ou informe AiKit:Rag:Whisper:FfmpegPath.");
    }

    internal static string? FindFfmpeg(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? configured
                : throw new DocumentUnreadableException("ffmpeg não encontrado em AiKit:Rag:Whisper:FfmpegPath.");
        // Só pastas do PATH, nunca a pasta atual: um ffmpeg.exe deixado ao lado dos documentos não pode ser executado
        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Path.IsPathFullyQualified)
            .Select(d => Path.Combine(d, name))
            .FirstOrDefault(File.Exists);
    }

    private static async Task<float[]> WithFfmpegAsync(string ffmpeg, string path, long limit, CancellationToken ct)
    {
        var start = new ProcessStartInfo(ffmpeg) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        // ArgumentList: cada item é um argumento, então nome de arquivo com espaço ou aspas não vira outro comando
        foreach (var a in new[] { "-nostdin", "-v", "error", "-protocol_whitelist", "file,pipe", "-format_whitelist", Formats,
                                  "-i", "file:" + Path.GetFullPath(path), "-vn", "-ac", "1", "-ar", SampleRate.ToString(), "-f", "s16le", "pipe:1" })
            start.ArgumentList.Add(a);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg não iniciou.");
        try
        {
            process.StandardInput.Close();
            var errors = process.StandardError.ReadToEndAsync(ct);   // lido junto: cheio, ele travaria o ffmpeg
            var samples = new SampleBuffer(limit);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await process.StandardOutput.BaseStream.ReadAsync(buffer, ct)) > 0) samples.Add(buffer.AsSpan(0, read));
            await process.WaitForExitAsync(ct);
            await errors;
            // O texto do ffmpeg fica de fora: pode trazer metadados do arquivo (autor, título)
            if (process.ExitCode != 0) throw new DocumentUnreadableException($"O ffmpeg não conseguiu ler o arquivo (código {process.ExitCode}). Ele tem áudio?");
            return samples.ToArray();
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);   // cancelado ou longo demais
        }
    }

    [SupportedOSPlatform("windows")]
    private static float[] WithWindows(string path, long limit, CancellationToken ct)
    {
        try
        {
            using var reader = new MediaFoundationReader(path);
            using var resampler = new MediaFoundationResampler(reader, new WaveFormat(SampleRate, 16, 1));
            var samples = new SampleBuffer(limit);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = resampler.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                samples.Add(buffer.AsSpan(0, read));
            }
            return samples.ToArray();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
        {
            throw new DocumentUnreadableException("O Windows não conseguiu ler este áudio ou vídeo. Converta para MP4 ou MP3, ou instale o ffmpeg.", ex);
        }
    }

    /// <summary>WAV PCM 16 bits, mono, 16 kHz: é só copiar. Qualquer outro formato devolve null.</summary>
    internal static float[]? TryReadPlainWav(string path, long limit)
    {
        using var file = File.OpenRead(path);
        Span<byte> head = stackalloc byte[12];
        if (file.ReadAtLeast(head, 12, false) < 12 || !head[..4].SequenceEqual("RIFF"u8) || !head[8..].SequenceEqual("WAVE"u8)) return null;
        var ok = false;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> format = stackalloc byte[16];
        while (file.ReadAtLeast(chunk, 8, false) == 8)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var next = file.Position + size + (size & 1);
            if (chunk[..4].SequenceEqual("fmt "u8) && size >= 16)
            {
                file.ReadExactly(format);
                ok = BinaryPrimitives.ReadUInt16LittleEndian(format) == 1
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[2..]) == 1
                    && BinaryPrimitives.ReadUInt32LittleEndian(format[4..]) == SampleRate
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[14..]) == 16;
                if (!ok) return null;
            }
            else if (chunk[..4].SequenceEqual("data"u8))
            {
                if (!ok) return null;
                var samples = new SampleBuffer(limit);
                var buffer = new byte[64 * 1024];
                var left = Math.Min(size, file.Length - file.Position);
                int read;
                while (left > 0 && (read = file.Read(buffer, 0, (int)Math.Min(left, buffer.Length))) > 0)
                {
                    samples.Add(buffer.AsSpan(0, read));
                    left -= read;
                }
                return samples.ToArray();
            }
            if (next > file.Length) return null;
            file.Position = next;
        }
        return null;
    }

    /// <summary>Junta PCM de 16 bits (que pode chegar cortado no meio de uma amostra) e para no limite de duração.</summary>
    private sealed class SampleBuffer(long limit)
    {
        private readonly List<float> _samples = [];
        private int _pending = -1;

        public void Add(ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
            {
                if (_pending < 0) { _pending = b; continue; }
                _samples.Add((short)(_pending | b << 8) / 32768f);
                _pending = -1;
            }
            if (_samples.Count > limit)
                throw new DocumentUnreadableException($"Áudio com mais de {limit / 60 / SampleRate} minutos (AiKit:Rag:Whisper:MaxMinutes). Divida o arquivo ou aumente o limite.");
        }

        public float[] ToArray() => _samples.Count > 0 ? [.. _samples]
            : throw new DocumentUnreadableException("O arquivo não tem áudio.");
    }
}
