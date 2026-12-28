using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiKit.CodeReview;

/// <summary>
/// Publica os achados como comentários nas linhas do PR. É a única escrita da ferramenta, e só com --publicar.
/// O evento é sempre COMMENT: nunca aprova, nunca pede mudanças e nunca faz merge. Quem decide é a pessoa.
/// </summary>
public sealed partial class GitHubPublisher(HttpClient http, string repo, int pr, string commit)
{
    public static HttpClient CreateClient(string token)
    {
        var http = new HttpClient { BaseAddress = new Uri("https://api.github.com/"), Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("aikit-codereview");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return http;
    }

    public static string Body(Finding f)
    {
        var (title, hint) = Revisor.Kinds[f.Kind];
        // Segredo: não repete o texto do modelo, que pode copiar o valor
        var problem = f.Kind == "segredo_no_codigo" || f.Problem.Length == 0 ? "" : f.Problem + "\n\n";
        return $"**{title}**\n\n{problem}{hint}\n\n<sub>Sugestão de uma IA local; pode estar errada. Quem decide é você.</sub>\n<!-- aikit-revisor:{f.Id} -->";
    }

    /// <summary>Quantos comentários novos publicou. O que já foi comentado neste PR (mesmo resolvido) não se repete.</summary>
    public async Task<int> PublishAsync(IReadOnlyList<Finding> findings, CancellationToken ct = default)
    {
        var known = await KnownAsync(ct);
        var fresh = findings.Where(f => !known.Contains(f.Id)).ToList();
        if (fresh.Count == 0) return 0;
        using var response = await http.PostAsJsonAsync($"repos/{repo}/pulls/{pr}/reviews", new
        {
            commit_id = commit,
            @event = "COMMENT",
            body = $"Revisão automática por IA local: {fresh.Count} ponto(s) para você conferir.",
            comments = fresh.Select(f => new { path = f.File, line = f.Line, side = "RIGHT", body = Body(f) }),
        }, ct);
        response.EnsureSuccessStatusCode();
        return fresh.Count;
    }

    private async Task<HashSet<string>> KnownAsync(CancellationToken ct)
    {
        var known = new HashSet<string>();
        for (var page = 1; page <= 20; page++)
        {
            var list = await http.GetFromJsonAsync<JsonElement>($"repos/{repo}/pulls/{pr}/comments?per_page=100&page={page}", ct);
            foreach (var c in list.EnumerateArray())
                if (Marker().Match(c.GetProperty("body").GetString() ?? "") is { Success: true } m) known.Add(m.Groups[1].Value);
            if (list.GetArrayLength() < 100) break;
        }
        return known;
    }

    [GeneratedRegex("<!-- aikit-revisor:([0-9a-f]{12}) -->")]
    private static partial Regex Marker();
}
