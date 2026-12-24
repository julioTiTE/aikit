using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiKit.Eval;

/// <summary>
/// Grava o relatório .json com a identificação da rodada: de que arquivo de casos ela veio (<c>suite</c>) e se foi um
/// experimento. O Studio usa isso para publicar a nota como métrica sem misturar conjuntos nem disparar alerta por teste.
/// </summary>
public static class Gravacao
{
    /// <summary>Pasta e nome do arquivo de casos, ex.: "ataques/agente".</summary>
    public static string Suite { get; set; } = "";

    /// <summary>Rodada com opção "só desta vez" (outro modelo, parte dos casos, sem defesa…): não vale como nota oficial.</summary>
    public static bool Experimento { get; set; }

    public static string SuiteDe(string arquivoDeCasos) =>
        $"{Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(arquivoDeCasos)))}/{Path.GetFileNameWithoutExtension(arquivoDeCasos)}";

    public static Task JsonAsync<T>(string caminho, T rodada, JsonSerializerOptions opcoes) =>
        File.WriteAllTextAsync(caminho, Montar(rodada, opcoes, Suite, Experimento));

    public static string Montar<T>(T rodada, JsonSerializerOptions opcoes, string suite, bool experimento)
    {
        var no = JsonSerializer.SerializeToNode(rodada, opcoes)!.AsObject();
        no["suite"] = suite;
        no["experimento"] = experimento;
        return no.ToJsonString(opcoes);
    }
}
