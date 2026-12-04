using System.Text.Json;
using AiKit.Studio;

namespace AiKit.Core.Tests;

public class StudioTests
{
    [Fact]
    public void Le_rodadas_do_revisor_e_do_assistente_em_ordem()
    {
        var pasta = Directory.CreateTempSubdirectory("aikit-studio-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(pasta, "revisor-20261202-145704.json"),
                """{"data":"2026-12-02T14:57:04-03:00","conjunto":"Exemplo","modelo":"qwen2.5:7b","precisao":0.87,"recall":1,"f1":0.93,"mediaMs":17300,"casos":[{},{}]}""");
            File.WriteAllText(Path.Combine(pasta, "revisor-20261202-120829.json"),
                """{"data":"2026-12-02T12:08:29-03:00","modelo":"qwen2.5:7b","f1":0.63}""");
            File.WriteAllText(Path.Combine(pasta, "avaliacao-20261130-101010.json"),
                """{"data":"2026-11-30T10:10:10-03:00","modelo":"qwen2.5:7b","resultados":[{"verificacoes":[{"passou":true}]},{"verificacoes":[{"passou":false}]}]}""");
            File.WriteAllText(Path.Combine(pasta, "quebrado-ignorar.json"), "{ nao é json");
            File.WriteAllText(Path.Combine(pasta, "revisor-quebrado.json"), "{ nao é json");

            var runs = StudioEvals.Read(pasta);

            Assert.Equal(3, runs.Count);
            Assert.Equal("assistente", runs[0].Kind);
            Assert.Equal(0.5, runs[0].Score);           // 1 de 2 passou
            Assert.Equal(0.63, runs[1].Score);
            Assert.Equal(0.93, runs[2].Score);
            Assert.Equal(2, runs[2].Total);
            Assert.Equal(0.87, runs[2].Precision);
        }
        finally
        {
            Directory.Delete(pasta, recursive: true);
        }
    }

    [Fact]
    public void Pasta_inexistente_nao_quebra() =>
        Assert.Empty(StudioEvals.Read(Path.Combine(Path.GetTempPath(), "nao-existe-" + Guid.NewGuid())));

    [Fact]
    public void Exemplo_do_revisor_embutido_e_valido()
    {
        using var s = typeof(StudioOptions).Assembly.GetManifestResourceStream("AiKit.Studio.Assets.review-example.json");
        Assert.NotNull(s);
        using var doc = JsonDocument.Parse(s!);
        Assert.True(doc.RootElement.GetProperty("sheet").GetProperty("facts").GetArrayLength() > 0);
        foreach (var asset in new[] { "studio.html", "studio.css", "studio.js", "studio-fx.js", "studio-3d.js", "studio-2d.js", "lib-three.js", "lib-gsap.js", "lib-lenis.js" })
            Assert.NotNull(typeof(StudioOptions).Assembly.GetManifestResourceStream("AiKit.Studio.Assets." + asset));
    }
}
