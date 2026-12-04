namespace AiKit.Mcp;

/// <summary>Configuração do servidor MCP (seção "AiKit:Mcp" do appsettings).</summary>
public sealed class AiKitMcpOptions
{
    public const string Section = "AiKit:Mcp";

    public bool Enabled { get; set; } = true;

    /// <summary>Endereço do servidor MCP no sistema.</summary>
    public string Path { get; set; } = "/aikit/mcp";

    /// <summary>Nome que os clientes (Claude, Copilot…) mostram.</summary>
    public string ServerName { get; set; } = "AiKit";

    /// <summary>
    /// Uma chave por cliente: nome → chave (mínimo 24 caracteres). O cliente manda "Authorization: Bearer &lt;chave&gt;".
    /// Guarde as chaves em variável de ambiente ou user-secrets, nunca no git (ex.: AiKit__Mcp__Keys__copilot-julio).
    /// </summary>
    public Dictionary<string, string> Keys { get; set; } = [];

    /// <summary>Aceita chamadas sem chave quando vêm da própria máquina (para testar no desenvolvimento). Padrão: não.</summary>
    public bool AllowLocalhostWithoutKey { get; set; }

    /// <summary>Só expõe estas ferramentas (pelo nome). Vazio = todas as registradas.</summary>
    public List<string> Tools { get; set; } = [];

    /// <summary>Quantas ferramentas podem rodar ao mesmo tempo (protege o banco do sistema).</summary>
    public int MaxConcurrent { get; set; } = 4;
}
