namespace AiKit.OpenApi;

/// <summary>Configuração em "AiKit:OpenApi".</summary>
public sealed class AiKitOpenApiOptions
{
    public const string Section = "AiKit:OpenApi";

    /// <summary>Desligado por padrão: o contrato descreve a estrutura do sistema.</summary>
    public bool Enabled { get; set; }

    public string Title { get; set; } = "AiKit";

    /// <summary>Endereço do contrato.</summary>
    public string Path { get; set; } = "/openapi.json";

    /// <summary>Endereço da tela (Swagger UI). Vazio = sem tela.</summary>
    public string UiPath { get; set; } = "/swagger";

    /// <summary>Política de autorização para ver o contrato e a tela. Sem política: só na própria máquina.</summary>
    public string? Policy { get; set; }

    /// <summary>Como as políticas do sistema identificam a pessoa: "Cookie" (login na tela) ou "Bearer" (token). Só documentação.</summary>
    public string Login { get; set; } = "Cookie";

    /// <summary>Nome do cookie de login (com Login = "Cookie").</summary>
    public string CookieName { get; set; } = ".AspNetCore.Cookies";
}
