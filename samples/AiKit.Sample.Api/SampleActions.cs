using System.Collections.Concurrent;
using System.ComponentModel;
using AiKit.Agents;
using Microsoft.Extensions.AI;

namespace AiKit.Sample.Api;

/// <summary>
/// Ação de EXEMPLO que altera dados (agenda fictícia em memória). O agente nunca a executa direto:
/// quando o modelo a chama, vira uma proposta; só o clique em "Aprovar" roda o código abaixo.
/// </summary>
public static class SampleActions
{
    private static readonly ConcurrentQueue<(string Ficha, string Unidade, string Data)> Agenda = new();

    public static readonly AgentAction[] All =
    [
        AgentAction.Create(AgendarRetorno, "agendar_retorno",
            "Agenda o retorno de uma ficha (código fictício, ex.: F-001) numa unidade de saúde, na data informada.",
            a => $"Agendar retorno da ficha {a["ficha"]} na {a["unidade"]} em {Data(a["data"])}",
            // Conferido ANTES de virar proposta: ficha e unidade precisam ter sido ditas pelo operador
            // (ou vindas de uma consulta), a data não pode ter passado e a unidade tem de existir.
            grounded: ["ficha", "unidade"],
            futureDates: ["data"],
            validate: a => UnidadeExiste(a["unidade"]) ? null : $"a unidade \"{a["unidade"]}\" não existe (consulte as unidades da região)"),
    ];

    /// <summary>Consulta (leitura): entra junto com as outras ferramentas do kit.</summary>
    public static readonly AITool[] Consultas =
    [
        AIFunctionFactory.Create(ListarRetornos, "listar_retornos", "Lista os retornos já agendados (agenda fictícia)."),
    ];

    /// <summary>Usada também pelo fluxo durável de exemplo (SampleFlows).</summary>
    internal static string AgendarRetorno(
        [Description("Código da ficha, ex.: F-001")] string ficha,
        [Description("Nome da unidade de saúde")] string unidade,
        [Description("Data do retorno no formato yyyy-MM-dd")] string data)
    {
        if (!DateOnly.TryParse(data, out var d)) return "Data inválida: use yyyy-MM-dd.";
        Agenda.Enqueue((ficha.Trim().ToUpperInvariant(), unidade.Trim(), d.ToString("dd/MM/yyyy")));
        return $"Retorno da ficha {ficha.Trim().ToUpperInvariant()} agendado na {unidade.Trim()} em {d:dd/MM/yyyy}.";
    }

    private static object ListarRetornos() =>
        Agenda.IsEmpty
            ? new { retornos = Array.Empty<object>(), aviso = "Nenhum retorno agendado ainda." }
            : (object)new { retornos = Agenda.Select(r => new { r.Ficha, r.Unidade, r.Data }).ToArray() };

    internal static bool UnidadeExiste(string nome) =>
        SampleTools.Unidades.Values.SelectMany(u => u).Any(u => string.Equals(u, nome.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string Data(string iso) => DateOnly.TryParse(iso, out var d) ? d.ToString("dd/MM/yyyy") : iso;
}
