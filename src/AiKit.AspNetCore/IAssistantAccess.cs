using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace AiKit.AspNetCore;

/// <summary>
/// Quem pode usar o assistente. O padrão exige usuário logado (e a AccessPolicy, se houver).
/// Cada sistema pode trocar por sua regra (ex.: RBAC por tela) registrando a própria implementação
/// DEPOIS do AddAiKitAssistant: services.AddScoped&lt;IAssistantAccess, MinhaRegra&gt;();
/// </summary>
public interface IAssistantAccess
{
    ValueTask<bool> CanUseAsync(HttpContext context);
}

public sealed class DefaultAssistantAccess(IAuthorizationService authorization, IOptions<AssistantOptions> options) : IAssistantAccess
{
    public async ValueTask<bool> CanUseAsync(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated != true) return false;
        var policy = options.Value.AccessPolicy;
        if (string.IsNullOrWhiteSpace(policy)) return true;
        return (await authorization.AuthorizeAsync(context.User, policy)).Succeeded;
    }
}
