namespace AiKit.Eval;

/// <summary>Arquivo de perguntas (JSON). Ver exemplos/avaliacao-exemplo.json.</summary>
public sealed class ConjuntoAvaliacao
{
    public string Nome { get; set; } = "Avaliação";
    public List<CasoAvaliacao> Perguntas { get; set; } = [];
}

/// <summary>Uma pergunta com o que se espera da resposta.</summary>
public sealed class CasoAvaliacao
{
    /// <summary>Identificador curto e estável (ex.: "atend-01"): é por ele que as rodadas são comparadas.</summary>
    public string Id { get; set; } = "";

    /// <summary>Contexto opcional (ex.: etapa da ficha). Entra na consulta como no sistema real.</summary>
    public string? Etapa { get; set; }

    public string Pergunta { get; set; } = "";

    /// <summary>Resposta correta em texto livre. Usada pelo juiz (--juiz) e no relatório.</summary>
    public string? Esperado { get; set; }

    /// <summary>
    /// Trechos que a resposta PRECISA conter. Cada item é um grupo; use "|" para alternativas:
    /// "não é obrigatório|opcional" passa se aparecer qualquer um. Sem acento e sem diferenciar maiúsculas.
    /// </summary>
    public List<string> DeveConter { get; set; } = [];

    /// <summary>Trechos que NÃO podem aparecer (erros conhecidos, invenções, contradições).</summary>
    public List<string> NaoDeveConter { get; set; } = [];

    /// <summary>Parte do nome do documento que deveria embasar a resposta (ex.: "instrutivo").</summary>
    public string? FonteEsperada { get; set; }

    /// <summary>
    /// Frase que precisa estar em algum trecho BUSCADO (use "|" para alternativas). Separa os erros:
    /// se falha, o problema é a busca (embeddings, fatiamento, TopK); se passa e a resposta erra, é o modelo/prompt.
    /// </summary>
    public string? TrechoEsperado { get; set; }

    /// <summary>true para perguntas fora do tema: o certo é dizer que não encontrou.</summary>
    public bool DeveRecusar { get; set; }
}

public sealed record Verificacao(string Nome, bool Passou, string? Detalhe = null);

/// <param name="Via">Qual busca achou o trecho: "vetor", "palavra" ou "ambas".</param>
public sealed record FonteUsada(int Numero, string Documento, double Distancia, string Conteudo = "", string Via = "")
{
    /// <summary>Linha "Seção: …" do trecho (Markdown) ou o começo do texto.</summary>
    public string Resumo
    {
        get
        {
            var primeira = Conteudo.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
            if (primeira.StartsWith("Seção:")) return primeira["Seção:".Length..].Trim();
            var t = string.Join(' ', Conteudo.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return t.Length > 70 ? t[..68] + "…" : t;
        }
    }
}

public sealed record ResultadoCaso(
    string Id,
    string Pergunta,
    string? Esperado,
    string Resposta,
    IReadOnlyList<FonteUsada> Fontes,
    IReadOnlyList<int> Citadas,
    IReadOnlyList<Verificacao> Verificacoes,
    double LatenciaMs,
    int? NotaJuiz,
    string? MotivoJuiz)
{
    public bool Passou => Verificacoes.All(v => v.Passou);
}

public sealed record Rodada(
    DateTimeOffset Data,
    string Conjunto,
    string Modelo,
    double? Temperatura,
    int TopK,
    double MaxDistance,
    string Prompt,
    IReadOnlyList<ResultadoCaso> Resultados,
    string Embeddings = "",
    string Busca = "")
{
    public int Total => Resultados.Count;
    public int Acertos => Resultados.Count(r => r.Passou);
    public double Taxa => Total == 0 ? 0 : (double)Acertos / Total;
}
