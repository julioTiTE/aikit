using System.Diagnostics;
using AiKit.Core;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiKit.Rag;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AiKit.AspNetCore;

/// <summary>
/// Ferramentas que o assistente pode usar para consultar o sistema (function calling).
/// Cada sistema implementa as suas (ex.: Sistema de Notificações: CID e unidades; Sistema de Metas: procedimentos) com os serviços que já tem.
/// Regras: só LEITURA; nunca dado de paciente sem aprovação; o texto que a função devolve é mostrado ao usuário.
/// </summary>
public interface IAssistantToolset
{
    /// <summary>
    /// Filtro rápido, sem modelo: a pergunta tem cara de consulta (fala de "CID", "unidade", um código…)?
    /// Só nesse caso o modelo é consultado para escolher a ferramenta; o resto vai direto para os documentos.
    /// </summary>
    bool Handles(string question);

    /// <summary>As funções. Use AIFunctionFactory.Create(metodo, "nome_da_ferramenta", "o que ela faz").</summary>
    IEnumerable<AIFunction> CreateTools();
}

public static class AssistantTools
{
    /// <summary>Métrica de uma chamada de ferramenta: nome, origem (agente, assistente, mcp, studio), se deu certo e o tempo.</summary>
    public static void Measure(string tool, string origin, bool ok, TimeSpan elapsed)
    {
        var tags = new TagList { { "tool", tool }, { "origin", origin }, { "ok", ok } };
        AiKitTelemetry.ToolCalls.Add(1, tags);
        AiKitTelemetry.ToolDuration.Record(elapsed, tags);
    }

    /// <summary>A pergunta cita alguma destas palavras? Ignora acentos e maiúsculas; compara palavra inteira.</summary>
    public static bool Mentions(string? text, params string[] words)
    {
        var folded = " " + Normalize(text) + " ";
        return words.Any(w => Normalize(w) is { Length: > 0 } n && folded.Contains(" " + n + " ", StringComparison.Ordinal));
    }

    /// <summary>Texto do resultado de uma função (string, JSON ou objeto).</summary>
    public static string? ResultText(object? result) => result switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement e => e.GetRawText(),
        _ => result.ToString(),
    };

    private static string Normalize(string? text) =>
        Regex.Replace(TextTerms.Fold(text ?? ""), "[^a-z0-9]+", " ").Trim();
}

public static class AssistantToolsServiceCollectionExtensions
{
    /// <summary>Registra as ferramentas de um sistema. Pode chamar várias vezes (uma por conjunto).</summary>
    public static IServiceCollection AddAiKitAssistantTools<T>(this IServiceCollection services)
        where T : class, IAssistantToolset
    {
        services.AddScoped<IAssistantToolset, T>();
        return services;
    }

    /// <summary>
    /// Registra funções prontas (ex.: AIFunctionFactory.Create(...)) sem escrever uma classe.
    /// triggers: palavras que fazem o widget oferecer estas ferramentas; sem triggers, elas ficam só para MCP e agentes.
    /// </summary>
    public static IServiceCollection AddAiKitAssistantTools(this IServiceCollection services, IEnumerable<AIFunction> tools, params string[] triggers)
    {
        services.AddSingleton<IAssistantToolset>(new StaticToolset(tools.ToList(), triggers));
        return services;
    }
}

/// <summary>Conjunto fixo de funções (sem dependências por requisição).</summary>
public sealed class StaticToolset(IReadOnlyList<AIFunction> tools, string[] triggers) : IAssistantToolset
{
    public bool Handles(string question) => triggers.Length > 0 && AssistantTools.Mentions(question, triggers);
    public IEnumerable<AIFunction> CreateTools() => tools;
}

/// <summary>Guarda o que as ferramentas devolveram nesta pergunta.</summary>
internal sealed class ToolCapture
{
    private readonly ConcurrentQueue<(string Name, string Text)> items = new();

    public void Add(string name, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text)) items.Enqueue((name, text.Trim()));
    }

    public bool Any => !items.IsEmpty;
    public string Names => string.Join(",", items.Select(i => i.Name).Distinct());
    public string Text => string.Join("\n\n", items.Select(i => i.Text).Distinct());
}

/// <summary>
/// Embrulha a função do sistema: guarda o resultado e encerra o ciclo do agente logo depois
/// (Terminate). Assim o modelo é chamado UMA vez só (para escolher a ferramenta), e não de novo para
/// reescrever o resultado: no servidor sem GPU, isso economiza dezenas de segundos.
/// </summary>
internal sealed class CapturingFunction(AIFunction inner, ToolCapture capture, ILogger log) : AIFunction
{
    public override string Name => inner.Name;
    public override string Description => inner.Description;
    public override JsonElement JsonSchema => inner.JsonSchema;
    public override JsonSerializerOptions JsonSerializerOptions => inner.JsonSerializerOptions;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        object? result;
        var sw = Stopwatch.StartNew();
        try
        {
            result = await inner.InvokeAsync(arguments, cancellationToken);
            AssistantTools.Measure(Name, "assistente", true, sw.Elapsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            AssistantTools.Measure(Name, "assistente", false, sw.Elapsed);
            log.LogError(ex, "Assistente IA: falha na ferramenta {Tool}", Name);
            result = "Não consegui consultar o sistema agora. Tente de novo em instantes.";
        }

        capture.Add(Name, AssistantTools.ResultText(result));
        if (FunctionInvokingChatClient.CurrentContext is { } context)
            context.Terminate = true;
        return result;
    }
}
