namespace AiKit.Core;

/// <summary>Configuração raiz, lida da seção "AiKit" do appsettings.json.</summary>
public sealed class AiKitOptions
{
    public const string SectionName = "AiKit";

    /// <summary>Modelo principal de chat (pode ser nuvem ou local).</summary>
    public ProviderOptions Chat { get; set; } = new();

    /// <summary>
    /// Modelo local opcional. Quando <see cref="PiiOptions.Policy"/> = RouteToLocal e houver dado pessoal
    /// na conversa, a chamada vai para cá e o dado não sai da rede.
    /// </summary>
    public ProviderOptions? LocalChat { get; set; }

    /// <summary>Modelo de embeddings (RAG / busca semântica).</summary>
    public ProviderOptions Embeddings { get; set; } = new() { Model = "nomic-embed-text" };

    public PiiOptions Pii { get; set; } = new();
}

public enum AiProvider
{
    /// <summary>Modelo rodando local via Ollama (dados não saem da máquina/rede).</summary>
    Ollama,

    /// <summary>
    /// Qualquer API compatível com OpenAI: OpenAI, Azure OpenAI (endpoint /openai/v1/),
    /// Gemini (endpoint OpenAI-compatível), vLLM, LM Studio etc.
    /// </summary>
    OpenAICompatible
}

public sealed class ProviderOptions
{
    public AiProvider Provider { get; set; } = AiProvider.Ollama;

    /// <summary>URL do serviço. Vazio = padrão do provedor.</summary>
    public string? Endpoint { get; set; }

    public string Model { get; set; } = "qwen3:8b";

    /// <summary>
    /// Chave de API. Prefira variável de ambiente / user-secrets a deixar no appsettings.
    /// No Ollama, se preenchida, vai como "Authorization: Bearer ..." (útil com o Ollama atrás de um proxy reverso).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Tempo máximo de uma chamada ao serviço, em segundos (padrão 300). No processador, sem GPU, uma resposta
    /// longa do 7B passa de 1 minuto; com o modelo em outro servidor, conte também a rede.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 300;
}

public enum PiiPolicy
{
    /// <summary>Não faz nada (só para desenvolvimento com dados fictícios).</summary>
    Off,

    /// <summary>Troca dados pessoais por marcadores ([CPF_1]) antes de enviar e restaura na resposta.</summary>
    Mask,

    /// <summary>Se houver dado pessoal, usa o modelo local (LocalChat). Sem LocalChat, cai para Mask.</summary>
    RouteToLocal,

    /// <summary>Se houver dado pessoal, recusa a chamada.</summary>
    Block
}

public sealed class PiiOptions
{
    public PiiPolicy Policy { get; set; } = PiiPolicy.Mask;

    /// <summary>Restaura os valores reais na resposta do modelo (o modelo só viu marcadores).</summary>
    public bool RestoreInResponse { get; set; } = true;

    /// <summary>Padrões extras: tipo => regex. Ex.: { "PRONTUARIO": "PRT-\\d{6}" }.</summary>
    public Dictionary<string, string> ExtraPatterns { get; set; } = new();
}
