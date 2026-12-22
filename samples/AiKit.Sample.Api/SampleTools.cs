using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace AiKit.Sample.Api;

/// <summary>
/// Ferramentas de exemplo (dados FICTÍCIOS). No sistema real, troque o corpo pelos seus
/// repositórios/serviços: o agente chama exatamente o mesmo código C# que você já tem.
/// Regra de ouro: ferramentas de LEITURA primeiro; ações que alteram dados só com confirmação humana.
/// </summary>
public static class SampleTools
{
    public static readonly IList<AITool> All =
    [
        AIFunctionFactory.Create(DataHoraAtual, "data_hora_atual", "Informa que horas são agora e qual é a data de hoje (São Paulo)."),
        AIFunctionFactory.Create(BuscarUnidades, "buscar_unidades_saude", "Lista unidades de saúde fictícias por região (norte, sul, leste, oeste, centro)."),
        AIFunctionFactory.Create(IdadeGestacional, "calcular_idade_gestacional", "Calcula a idade gestacional a partir da data da última menstruação (DUM)."),
    ];

    private static string DataHoraAtual() =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo"))
            .ToString("dd/MM/yyyy HH:mm");

    /// <summary>Unidades fictícias por região (também usadas para validar o agendamento de exemplo).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Unidades = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["norte"] = ["UBS Exemplo Norte I", "AMA Exemplo Norte"],
        ["sul"] = ["UBS Exemplo Sul", "Hospital Dia Exemplo Sul"],
        ["leste"] = ["UBS Exemplo Leste", "UPA Exemplo Leste"],
        ["oeste"] = ["UBS Exemplo Oeste"],
        ["centro"] = ["UBS Exemplo Centro", "AMA Especialidades Exemplo"],
    };

    private static object BuscarUnidades([Description("Região: norte, sul, leste, oeste ou centro")] string regiao)
    {
        return Unidades.TryGetValue(regiao.Trim(), out var u)
            ? new { regiao, unidades = u }
            : new { regiao, unidades = Array.Empty<string>(), aviso = "Região não encontrada" };
    }

    private static object IdadeGestacional([Description("DUM no formato yyyy-MM-dd")] string dum)
    {
        if (!DateOnly.TryParse(dum, out var d))
            return new { erro = "Data inválida. Use yyyy-MM-dd." };

        var dias = DateOnly.FromDateTime(DateTime.Today).DayNumber - d.DayNumber;
        if (dias < 0 || dias > 320) return new { erro = "DUM fora do intervalo plausível." };

        return new
        {
            semanas = dias / 7,
            dias = dias % 7,
            dataProvavelParto = d.AddDays(280).ToString("dd/MM/yyyy")
        };
    }
}
