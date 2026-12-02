using AiKit.Rag;

namespace AiKit.Sample.Api;

/// <summary>Na primeira execução, indexa os .md/.txt de docs/ para o modo RAG já ter o que responder.</summary>
public static class RagSeeder
{
    public static async Task SeedAsync(WebApplication app)
    {
        var log = app.Logger;
        try
        {
            var store = app.Services.GetRequiredService<IVectorStore>();
            await store.EnsureCreatedAsync();
            if ((await store.ListSourcesAsync()).Count > 0) return;

            var dir = Path.Combine(app.Environment.ContentRootPath, "docs");
            if (!Directory.Exists(dir)) return;

            var rag = app.Services.GetRequiredService<RagService>();
            var files = Directory.EnumerateFiles(dir, "*.*")
                .Where(f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));

            foreach (var file in files)
            {
                var chunks = await rag.IngestAsync(Path.GetFileName(file), await File.ReadAllTextAsync(file));
                log.LogInformation("RAG: {File} indexado ({Chunks} trechos)", Path.GetFileName(file), chunks);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "RAG: não foi possível indexar docs/ (modelo de embedding ou base vetorial indisponível). Chat e agente seguem funcionando.");
        }
    }
}
