using System.ClientModel;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;

namespace AiKit.Core;

/// <summary>
/// Cria clientes de IA a partir da configuração. Todo o resto do kit (e dos seus sistemas)
/// depende só de <see cref="IChatClient"/> / <see cref="IEmbeddingGenerator{TInput,TEmbedding}"/>,
/// então trocar de fornecedor é só mudar o appsettings.
/// </summary>
public static class AiProviderFactory
{
    private const string DefaultOllama = "http://localhost:11434";

    public static IChatClient CreateChatClient(ProviderOptions o) => o.Provider switch
    {
        AiProvider.Ollama => new LostToolCallChatClient(CreateOllama(o)),
        AiProvider.OpenAICompatible => CreateOpenAI(o).GetChatClient(o.Model).AsIChatClient(),
        _ => throw new NotSupportedException($"Provedor não suportado: {o.Provider}")
    };

    public static IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ProviderOptions o) => o.Provider switch
    {
        AiProvider.Ollama => (IEmbeddingGenerator<string, Embedding<float>>)CreateOllama(o),
        AiProvider.OpenAICompatible => CreateOpenAI(o).GetEmbeddingClient(o.Model).AsIEmbeddingGenerator(),
        _ => throw new NotSupportedException($"Provedor não suportado: {o.Provider}")
    };

    /// <summary>
    /// Ollama com HttpClient próprio: tempo máximo configurável (o padrão do .NET é 100 s) e,
    /// se houver ApiKey, o cabeçalho Bearer para um proxy reverso na frente do Ollama.
    /// </summary>
    private static OllamaApiClient CreateOllama(ProviderOptions o)
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri(string.IsNullOrWhiteSpace(o.Endpoint) ? DefaultOllama : o.Endpoint),
            Timeout = TimeSpan.FromSeconds(o.TimeoutSeconds > 0 ? o.TimeoutSeconds : 300),
        };
        if (!string.IsNullOrWhiteSpace(o.ApiKey))
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", o.ApiKey);
        return new OllamaApiClient(http, o.Model);
    }

    private static OpenAIClient CreateOpenAI(ProviderOptions o)
    {
        var key = o.ApiKey
                  ?? Environment.GetEnvironmentVariable("AIKIT_API_KEY")
                  ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY")
                  ?? throw new InvalidOperationException(
                      "Defina AiKit:*:ApiKey (user-secrets) ou a variável de ambiente AIKIT_API_KEY.");

        var clientOptions = new OpenAIClientOptions();
        if (!string.IsNullOrWhiteSpace(o.Endpoint))
            clientOptions.Endpoint = new Uri(o.Endpoint);
        clientOptions.NetworkTimeout = TimeSpan.FromSeconds(o.TimeoutSeconds > 0 ? o.TimeoutSeconds : 300);

        return new OpenAIClient(new ApiKeyCredential(key), clientOptions);
    }
}
