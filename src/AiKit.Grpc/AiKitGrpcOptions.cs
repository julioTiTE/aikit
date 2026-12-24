namespace AiKit.Grpc;

/// <summary>Configuração do gRPC (seção "AiKit:Grpc" do appsettings).</summary>
public sealed class AiKitGrpcOptions
{
    public const string Section = "AiKit:Grpc";

    /// <summary>Liga o gRPC. Padrão: desligado (nenhuma porta nova, nenhum endpoint).</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Porta só do gRPC, em HTTP/2 sem TLS. Precisa ser separada porque, sem TLS, o Kestrel não consegue negociar
    /// HTTP/1.1 e HTTP/2 na mesma porta. 0 = não abre porta: o gRPC responde nas portas HTTPS que o sistema já tem.
    /// </summary>
    public int Port { get; set; } = 5281;

    /// <summary>
    /// Onde a porta escuta. Padrão: só esta máquina. Num container, "0.0.0.0". Fora da máquina, a chave viaja sem
    /// criptografia: use só em rede interna protegida (service mesh, proxy com TLS) ou Port = 0 com HTTPS.
    /// </summary>
    public string Host { get; set; } = "localhost";

    /// <summary>
    /// Uma chave por sistema: nome → chave (mínimo 24 caracteres), no metadado "authorization: Bearer &lt;chave&gt;".
    /// Só em variável de ambiente ou user-secrets, nunca no git (ex.: AiKit__Grpc__Keys__faturamento).
    /// </summary>
    public Dictionary<string, string> Keys { get; set; } = [];

    /// <summary>Aceita chamadas sem chave quando vêm da própria máquina (desenvolvimento). Padrão: não.</summary>
    public bool AllowLocalhostWithoutKey { get; set; }

    /// <summary>
    /// Expõe o assistente (Ask). Independe de AiKit:Assistant:Enabled, que liga o painel da tela: um serviço interno
    /// de IA pode ter só o gRPC. Precisa do AddAiKitAssistant registrado.
    /// </summary>
    public bool Assistant { get; set; } = true;

    /// <summary>Perguntas por minuto de cada sistema (no assistente da tela o limite é por usuário).</summary>
    public int AsksPerMinute { get; set; } = 60;

    /// <summary>Só expõe estas ferramentas (pelo nome). Vazio = todas as registradas.</summary>
    public List<string> Tools { get; set; } = [];

    /// <summary>Quantas ferramentas podem rodar ao mesmo tempo (protege o banco do sistema).</summary>
    public int MaxConcurrent { get; set; } = 4;
}
