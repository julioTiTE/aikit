using System.Security.Claims;
using AiKit.AspNetCore;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Options;

namespace AiKit.Grpc;

/// <summary>
/// Porteiro do gRPC: sem chave válida, UNAUTHENTICATED. Com chave, o sistema vira o "usuário" da requisição
/// ("grpc:nome"), e a auditoria e a cota de tokens (AiKit:Security:TokenBudget) passam a valer por sistema.
/// </summary>
internal sealed class KeyInterceptor(IOptions<AiKitGrpcOptions> options) : Interceptor
{
    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        Identify(context);
        return continuation(request, context);
    }

    public override Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Identify(context);
        return continuation(request, responseStream, context);
    }

    // O contrato v1 não tem streaming do cliente. Se um dia tiver, sem isto a chamada entraria sem chave.
    public override Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, ServerCallContext context,
        ClientStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Identify(context);
        return continuation(requestStream, context);
    }

    public override Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
        DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Identify(context);
        return continuation(requestStream, responseStream, context);
    }

    private void Identify(ServerCallContext context)
    {
        var o = options.Value;
        var http = context.GetHttpContext();
        var client = ClientKeys.Authenticate(http.Request.Headers.Authorization, o.Keys)
            ?? (o.AllowLocalhostWithoutKey && ClientKeys.IsLocal(http) ? "localhost" : null)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated,
                "Chave ausente ou inválida (metadado authorization: Bearer <chave>)."));
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "grpc:" + client)], "aikit-chave"));
    }
}
