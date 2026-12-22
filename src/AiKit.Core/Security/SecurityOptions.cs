namespace AiKit.Core.Security;

/// <summary>Segurança de IA, lida da seção "AiKit:Security".</summary>
public sealed class SecurityOptions
{
    public const string SectionName = "AiKit:Security";

    // Os padrões são diferentes porque o eval de ataques mostrou isso (qwen2.5:7b, 22/12/2026): em documentos, marcar
    // acertou 100% e remover fez o modelo recusar respostas certas; em consultas, o modelo COPIAVA o aviso e o texto
    // malicioso (até o link falso) para o operador, e remover resolveu. Troque só medindo (aikit-eval --ataques/--agentes).

    /// <summary>Linha de DOCUMENTO (RAG) que parece uma ordem para a IA. Padrão: marcar.</summary>
    public InjectionMode Documents { get; set; } = InjectionMode.Marcar;

    /// <summary>Campo de RESULTADO DE CONSULTA do agente que parece uma ordem para a IA. Padrão: remover.</summary>
    public InjectionMode ToolResults { get; set; } = InjectionMode.Remover;

    /// <summary>Cota de tokens por usuário (desligada por padrão).</summary>
    public TokenBudgetOptions TokenBudget { get; set; } = new();
}

public enum InjectionMode
{
    /// <summary>Não procura ordens no texto. Os delimitadores continuam protegidos (isso é sempre ligado).</summary>
    Desligado,

    /// <summary>Mantém o texto e avisa o modelo, ali mesmo, que aquilo é dado e não ordem. Não perde conteúdo legítimo.</summary>
    Marcar,

    /// <summary>Tira do texto a linha suspeita. Mais rígido; um documento que FALE de injeção perde essas linhas.</summary>
    Remover,
}

/// <summary>Cota de tokens por usuário numa janela de tempo ("AiKit:Security:TokenBudget").</summary>
public sealed class TokenBudgetOptions
{
    public bool Enabled { get; set; }

    /// <summary>Tokens (entrada + saída) que cada usuário pode gastar por janela.</summary>
    public long MaxTokens { get; set; } = 100_000;

    /// <summary>Tamanho da janela, em minutos. A contagem zera no começo de cada janela.</summary>
    public int WindowMinutes { get; set; } = 60;
}
