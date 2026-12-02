using AiKit.Core.Pii;
using AiKit.Rag;

namespace AiKit.Core.Tests;

public class PiiRedactorTests
{
    private readonly BrazilianPiiRedactor _redactor = new();

    [Theory]
    [InlineData("529.982.247-25")]
    [InlineData("52998224725")]
    public void Mascara_cpf_valido(string cpf)
    {
        var s = _redactor.CreateSession();
        var r = s.Redact($"Paciente CPF {cpf} chegou.");
        Assert.Equal("Paciente CPF [CPF_1] chegou.", r);
        Assert.Contains("CPF", s.DetectedTypes);
    }

    [Fact]
    public void Nao_mascara_cpf_com_digito_invalido()
    {
        var s = _redactor.CreateSession();
        Assert.Equal("Protocolo 529.982.247-26", s.Redact("Protocolo 529.982.247-26"));
        Assert.False(s.HasPii);
    }

    [Theory]
    [InlineData("700000000000005")]
    [InlineData("700 0000 0000 0005")]
    public void Mascara_cns_valido(string cns)
    {
        var s = _redactor.CreateSession();
        Assert.Equal("CNS [CNS_1]", s.Redact($"CNS {cns}"));
    }

    [Fact]
    public void Mascara_email_telefone_cep()
    {
        var s = _redactor.CreateSession();
        var r = s.Redact("Contato: maria@exemplo.com, (11) 98765-4321, CEP 01310-100");
        Assert.Equal("Contato: [EMAIL_1], [TELEFONE_1], CEP [CEP_1]", r);
    }

    [Fact]
    public void Mesmo_valor_recebe_mesmo_marcador_e_restaura()
    {
        var s = _redactor.CreateSession();
        var original = "CPF 529.982.247-25 e de novo 529.982.247-25";
        var redacted = s.Redact(original);
        Assert.Equal("CPF [CPF_1] e de novo [CPF_1]", redacted);
        Assert.Equal(original, s.Restore(redacted));
    }

    [Fact]
    public void Mascara_termo_conhecido_como_nome()
    {
        var s = _redactor.CreateSession().AddTerm("Maria da Silva");
        Assert.Equal("A paciente [NOME_1] foi atendida", s.Redact("A paciente MARIA DA SILVA foi atendida"));
    }

    [Fact]
    public void Restaura_marcador_quebrado_no_streaming()
    {
        var s = _redactor.CreateSession();
        s.Redact("529.982.247-25");
        var restorer = new StreamingRestorer(s);

        var output = restorer.Push("O CPF ") + restorer.Push("[CP") + restorer.Push("F_1] é válido") + restorer.Flush();

        Assert.Equal("O CPF 529.982.247-25 é válido", output);
    }

    [Fact]
    public void Chunker_respeita_tamanho_maximo_aproximado()
    {
        var text = string.Join("\n\n", Enumerable.Range(1, 50).Select(i => $"Parágrafo {i} " + new string('x', 100)));
        var chunks = TextChunker.Chunk(text, maxChars: 500, overlap: 50);
        Assert.True(chunks.Count > 5);
        Assert.All(chunks, c => Assert.True(c.Length <= 500 + 50 + 4));
    }
}

public class ChunkerTests
{
    private const string Md = """
        # Regras
        ## Etapa 2: Paciente
        ### Documento
        - Carteira de Trabalho: número, série e data de emissão.
        ### Endereço
        - Logradouro, número e cidade são obrigatórios.
        ## Etapa 4: Lesão
        - Caracterize a lesão mais relevante.
        """;

    [Fact]
    public void Markdown_vira_um_trecho_por_secao_com_caminho()
    {
        var chunks = AiKit.Rag.TextChunker.ChunkAuto(Md);
        Assert.Equal(3, chunks.Count);
        Assert.StartsWith("Seção: Regras > Etapa 2: Paciente > Documento", chunks[0]);
        Assert.Contains("série", chunks[0]);
        Assert.StartsWith("Seção: Regras > Etapa 4: Lesão", chunks[2]);
    }

    [Fact]
    public void Corte_nunca_cai_no_meio_da_palavra()
    {
        var texto = string.Join(" ", Enumerable.Repeat("logradouro prontuário notificação", 200));
        var chunks = AiKit.Rag.TextChunker.Chunk(texto, maxChars: 300, overlap: 60);
        var palavras = new HashSet<string> { "logradouro", "prontuário", "notificação" };
        Assert.All(chunks, c => Assert.All(c.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), p => Assert.Contains(p, palavras)));
    }
}
