using AiKit.AspNetCore;

namespace AiKit.Core.Tests;

public class FatosTests
{
    private static readonly FactSheet Ficha = new()
    {
        Facts =
        [
            new() { Name = "local", Field = "Local", Options = new() { ["casa"] = ["RESIDÊNCIA"], ["rua"] = ["VIA PÚBLICA"] } },
            new() { Name = "alcool", Field = "Alcool", Options = new() { ["sim"] = ["Sim"] } },
            new()
            {
                Name = "tipo_de_acidente", Field = "Cid", Prefix = true, SkipFieldPrefixes = ["S", "T"],
                Options = new() { ["moto"] = ["V2"], ["queda"] = ["W0", "W1"] },
            },
        ],
    };

    private static ReviewField[] Campos(string local, string alcool, string cid) =>
    [
        new("Local", "Local da ocorrência", local),
        new("Alcool", "Uso de álcool", alcool),
        new("Cid", "CID", cid),
    ];

    [Fact]
    public void Le_so_opcoes_que_existem()
    {
        var f = FactChecker.ParseFacts("""{"local":"Rua","alcool":"talvez","tipo_de_acidente":"nao_informado"}""", Ficha);
        Assert.Equal("rua", f["local"]);          // maiúscula/acento não importam
        Assert.False(f.ContainsKey("alcool"));    // "talvez" não é opção: ignora
        Assert.False(f.ContainsKey("tipo_de_acidente"));
        Assert.Empty(FactChecker.ParseFacts("sem json", Ficha));
    }

    [Fact]
    public void Aponta_so_o_que_contradiz()
    {
        var fatos = new Dictionary<string, string> { ["local"] = "casa", ["alcool"] = "sim", ["tipo_de_acidente"] = "moto" };
        var r = FactChecker.Compare(Ficha, fatos, Campos("VIA PÚBLICA", "Não", "W100 - Queda em ou de escadas"));

        Assert.Equal(new[] { "Local", "Alcool", "Cid" }, r.Select(x => x.Campo));
        Assert.Contains("casa", r[0].Problema);
    }

    [Fact]
    public void Coerente_ou_nao_informado_nao_aponta()
    {
        var fatos = new Dictionary<string, string> { ["local"] = "rua", ["tipo_de_acidente"] = "queda" };   // álcool: não informado
        Assert.Empty(FactChecker.Compare(Ficha, fatos, Campos("Via pública", "Não", "W010 - Queda no mesmo nível")));
    }

    [Fact]
    public void Cid_de_lesao_nao_e_comparado_com_o_tipo_de_acidente()
    {
        var fatos = new Dictionary<string, string> { ["tipo_de_acidente"] = "moto" };
        Assert.Empty(FactChecker.Compare(Ficha, fatos, Campos("VIA PÚBLICA", "Não", "S720 - Fratura do colo do fêmur")));
    }
}
