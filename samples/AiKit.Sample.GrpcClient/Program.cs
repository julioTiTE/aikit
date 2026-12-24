// Cliente gRPC de exemplo: um serviço interno que usa as ferramentas e o assistente do AiKit.Sample.Api.
//
//   1ª janela: dotnet run --project samples/AiKit.Sample.Api --launch-profile grpc
//   2ª janela: dotnet run --project samples/AiKit.Sample.GrpcClient                          (lista as ferramentas)
//              dotnet run --project samples/AiKit.Sample.GrpcClient -- ferramenta data_hora_atual
//              dotnet run --project samples/AiKit.Sample.GrpcClient -- perguntar "sua dúvida sobre os documentos"
//
// Outro endereço: AIKIT_GRPC_URL. Chave (só variável de ambiente): AIKIT_GRPC_KEY.

using AiKit.Grpc.V1;
using Grpc.Core;
using Grpc.Net.Client;

Console.OutputEncoding = System.Text.Encoding.UTF8;
using var channel = GrpcChannel.ForAddress(Environment.GetEnvironmentVariable("AIKIT_GRPC_URL") ?? "http://localhost:5281");
var headers = new Metadata();
if (Environment.GetEnvironmentVariable("AIKIT_GRPC_KEY") is { Length: > 0 } key) headers.Add("authorization", "Bearer " + key);

try
{
    switch (args)
    {
        case []:
            var list = await new ToolsService.ToolsServiceClient(channel)
                .ListToolsAsync(new ListToolsRequest(), headers, Deadline(10));
            foreach (var t in list.Tools) Console.WriteLine($"{t.Name}: {t.Description}\n    {t.InputSchemaJson}");
            return 0;

        case ["ferramenta", var name, .. var rest]:
            var result = await new ToolsService.ToolsServiceClient(channel)
                .CallToolAsync(new CallToolRequest { Name = name, ArgumentsJson = rest.FirstOrDefault() ?? "" }, headers, Deadline(30));
            Console.WriteLine(result.Text);
            return 0;

        case ["perguntar", var question]:
            // Streaming: cada pedaço chega assim que o modelo escreve
            using (var call = new AssistantService.AssistantServiceClient(channel).Ask(new AskRequest { Question = question }, headers, Deadline(600)))
                await foreach (var ev in call.ResponseStream.ReadAllAsync())
                    switch (ev.EventCase)
                    {
                        case AskResponse.EventOneofCase.Token: Console.Write(ev.Token); break;
                        case AskResponse.EventOneofCase.Stage: Console.WriteLine($"[{ev.Stage}]"); break;
                        case AskResponse.EventOneofCase.Privacy: Console.WriteLine($"[mascarado: {string.Join(", ", ev.Privacy.Types_)}]"); break;
                        case AskResponse.EventOneofCase.Sources:
                            foreach (var s in ev.Sources.Items) Console.WriteLine($"[{s.Number}] {s.Name}");
                            break;
                        case AskResponse.EventOneofCase.Done: Console.WriteLine(); break;
                    }
            return 0;

        default:
            Console.Error.WriteLine("Uso: (nada) | ferramenta <nome> ['{\"argumento\":\"valor\"}'] | perguntar \"<dúvida>\"");
            return 2;
    }
}
catch (RpcException ex)
{
    // O código diz o que fazer: Unavailable = tentar de novo; Unauthenticated = conferir a chave
    Console.Error.WriteLine($"{ex.StatusCode}: {ex.Status.Detail}");
    return 1;
}

// Prazo (deadline): viaja com a chamada, e o servidor para de trabalhar quando ele vence
static DateTime Deadline(int seconds) => DateTime.UtcNow.AddSeconds(seconds);
