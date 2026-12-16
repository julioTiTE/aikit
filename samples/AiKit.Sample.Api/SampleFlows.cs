using System.Collections.Concurrent;
using AiKit.Agents.Framework;

namespace AiKit.Sample.Api;

/// <summary>
/// Fluxo durável de EXEMPLO (Microsoft Agent Framework): duas aprovações, e entre elas o sistema pode reiniciar.
/// Dados fictícios. Teste: inicie em /fluxos.html, pare o exemplo (Ctrl+C), suba de novo e aprove: continua de onde parou.
/// </summary>
public static class SampleFlows
{
    /// <summary>Avisos "enviados" (fictício: só fica na memória do exemplo).</summary>
    public static readonly ConcurrentQueue<string> Avisos = new();

    public static readonly AgentFlow[] Todos =
    [
        new AgentFlow("retorno_com_aviso", "Confere a unidade, agenda o retorno e avisa a unidade, com sua aprovação em cada alteração.")
            .Requires("ficha", "unidade", "data")
            .Step("conferir", (d, _) =>
            {
                // Etapa automática (só leitura): barra antes de pedir aprovação
                if (!SampleActions.UnidadeExiste(d["unidade"])) throw new InvalidOperationException("unidade inexistente");
                if (!DateOnly.TryParse(d["data"], out var data) || data < DateOnly.FromDateTime(DateTime.Today))
                    throw new InvalidOperationException("data inválida ou no passado");
                d["data_br"] = data.ToString("dd/MM/yyyy");
                return Task.CompletedTask;
            })
            .Approval("agendar", d => $"Agendar o retorno da ficha {d["ficha"]} na {d["unidade"]} em {d["data_br"]}")
            .Step("agendar", (d, _) => { d["agendado"] = SampleActions.AgendarRetorno(d["ficha"], d["unidade"], d["data"]); return Task.CompletedTask; })
            .Approval("avisar", d => $"Enviar aviso à {d["unidade"]} sobre o retorno da ficha {d["ficha"]} em {d["data_br"]}")
            .Step("avisar", (d, _) => { Avisos.Enqueue($"{d["unidade"]}: retorno da ficha {d["ficha"]} em {d["data_br"]}"); return Task.CompletedTask; }),
    ];
}
