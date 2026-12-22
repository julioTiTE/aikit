using AiKit.Graph;
using AiKit.Graph.Neo4j;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace AiKit.Core.Tests;

/// <summary>Só roda com um Neo4j: AIKIT_TEST_NEO4J=bolt://usuario:senha@localhost:7687. O CI sobe um Neo4j Community.</summary>
public sealed class Neo4jFactAttribute : FactAttribute
{
    public Neo4jFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AIKIT_TEST_NEO4J")))
            Skip = "Sem Neo4j: defina AIKIT_TEST_NEO4J (ex.: bolt://neo4j:senha@localhost:7687) para rodar.";
    }
}

/// <summary>GraphRAG: extratores (SQL, C#/Roslyn, Razor, JSON), consultas de impacto e stores.</summary>
public class GrafoTests
{
    // ─────────── apoio ───────────

    internal static string Exemplo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AiKit.slnx"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "samples", "AiKit.Sample.Api");
    }

    internal static readonly GraphSource[] Fontes =
    [
        new() { Type = "sql", Path = "grafo/banco" },
        new() { Type = "csharp", Path = "grafo/codigo" },
        new() { Type = "razor", Path = "grafo/telas" },
        new() { Type = "json", Path = "grafo/manual.json" },
    ];

    internal static GraphBuild Amostra() => GraphBuilder.Build(Fontes, Exemplo());

    private static async Task<(GraphQueries Q, InMemoryKnowledgeGraph G)> GrafoAsync(GraphSnapshot? s = null)
    {
        var g = new InMemoryKnowledgeGraph();
        await g.ReplaceAsync(s ?? Amostra().Snapshot);
        return (new GraphQueries(g), g);
    }

    private static GraphSnapshot Montar(GraphParts parts) => GraphBuilder.Finish(parts, TimeProvider.System, out _);

    private static bool Tem(GraphSnapshot s, string de, string tipo, string para) =>
        s.Edges.Any(e => e.From == de && e.To == para && e.Kind == tipo);

    // ─────────── SQL ───────────

    [Fact]
    public void Sql_postgres_monta_tabelas_colunas_chaves_checks_view_e_funcao()
    {
        var s = Amostra().Snapshot;
        Assert.Contains(s.Nodes, n => n.Id == "tabela:ficha");
        Assert.Equal("date", s.Nodes.Single(n => n.Id == "coluna:ficha.data_nascimento").Detail);
        Assert.True(Tem(s, "coluna:ficha.data_nascimento", "pertence_a", "tabela:ficha"));
        // FK em linha (references) e com nome (constraint … foreign key)
        Assert.True(Tem(s, "coluna:ficha.unidade_id", "referencia", "coluna:unidade.id"));
        Assert.True(Tem(s, "coluna:retorno.ficha_id", "referencia", "coluna:ficha.id"));
        // CHECK vira regra (só com colunas da tabela: current_date fica de fora)
        Assert.True(Tem(s, "regra:ficha.ck_ficha_nascimento", "valida", "coluna:ficha.data_nascimento"));
        Assert.True(Tem(s, "regra:unidade.regiao.check", "valida", "coluna:unidade.regiao"));
        // View com apelidos e função com bloco $$ … $$ (o ";" dentro não corta o comando)
        Assert.True(Tem(s, "visao:vw_retornos_pendentes", "le", "coluna:retorno.data"));
        Assert.True(Tem(s, "visao:vw_retornos_pendentes", "le", "coluna:unidade.nome"));
        Assert.True(Tem(s, "procedimento:fn_fechar_fichas_antigas", "grava", "coluna:ficha.situacao"));
        Assert.True(Tem(s, "procedimento:fn_fechar_fichas_antigas", "le", "coluna:ficha.criada_em"));
        Assert.False(Tem(s, "procedimento:fn_fechar_fichas_antigas", "grava", "coluna:ficha.criada_em"));
    }

    [Fact]
    public void Sql_server_com_colchetes_go_alter_table_e_procedure()
    {
        const string ddl = """
            /* esquema de teste */
            CREATE TABLE [dbo].[Unidade] ([Id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY, [Nome] NVARCHAR(120) NOT NULL);
            GO
            CREATE TABLE dbo.Atendimento (
                Id INT NOT NULL, -- chave
                UnidadeId INT NOT NULL,
                Inicio DATETIME2 NOT NULL,
                CONSTRAINT PK_Atendimento PRIMARY KEY (Id)
            );
            GO
            ALTER TABLE dbo.Atendimento ADD CONSTRAINT FK_At_Unid FOREIGN KEY (UnidadeId) REFERENCES dbo.Unidade (Id);
            GO
            ALTER TABLE dbo.Atendimento ADD Fim DATETIME2 NULL;
            GO
            CREATE PROCEDURE dbo.usp_Encerrar @Id INT AS
            BEGIN
                UPDATE a SET a.Fim = SYSDATETIME() FROM dbo.Atendimento a WHERE a.Id = @Id;
                SELECT u.Nome FROM dbo.Unidade u JOIN dbo.Atendimento a ON a.UnidadeId = u.Id WHERE a.Id = @Id;
            END
            GO
            """;
        var s = Montar(SqlSchemaExtractor.Extract([("t.sql", ddl)]));
        Assert.True(Tem(s, "coluna:atendimento.unidadeid", "referencia", "coluna:unidade.id"));
        Assert.Contains(s.Nodes, n => n.Id == "coluna:atendimento.fim");
        Assert.True(Tem(s, "procedimento:usp_encerrar", "grava", "coluna:atendimento.fim"));
        Assert.True(Tem(s, "procedimento:usp_encerrar", "le", "coluna:unidade.nome"));
        Assert.True(Tem(s, "procedimento:usp_encerrar", "le", "coluna:atendimento.unidadeid"));
        // "PK_Atendimento PRIMARY KEY (Id)" não vira coluna; comentário não vira nada
        Assert.DoesNotContain(s.Nodes, n => n.Id.Contains("pk_atendimento") || n.Id.Contains("chave"));
    }

    // ─────────── C# (Roslyn) ───────────

    [Fact]
    public void CSharp_acha_sql_em_string_simples_concatenada_interpolada_e_bruta()
    {
        var s = Amostra().Snapshot;
        Assert.True(Tem(s, "metodo:FichaRepository.Buscar", "le", "coluna:ficha.data_nascimento"));          // simples
        Assert.True(Tem(s, "metodo:FichaRepository.Salvar", "grava", "coluna:ficha.data_nascimento"));        // bruta """…"""
        Assert.True(Tem(s, "metodo:FichaRepository.ListarRetornos", "le", "coluna:retorno.observacao"));      // concatenada com +
        Assert.True(Tem(s, "metodo:FichaRepository.AtualizarSituacao", "grava", "coluna:ficha.situacao"));    // interpolada
        Assert.True(Tem(s, "metodo:FichaRepository.AtualizarSituacao", "le", "coluna:ficha.id"));             // o WHERE só lê
        Assert.False(Tem(s, "metodo:FichaRepository.AtualizarSituacao", "grava", "coluna:ficha.id"));
    }

    [Fact]
    public void CSharp_mapeia_entidades_regras_mensagens_e_telas()
    {
        var s = Amostra().Snapshot;
        // [Table("ficha")], [Column("unidade_id")] e pelo nome (Unidade → unidade, DataNascimento → data_nascimento)
        Assert.True(Tem(s, "classe:Ficha", "mapeia", "tabela:ficha"));
        Assert.True(Tem(s, "propriedade:Ficha.UnidadeId", "mapeia", "coluna:ficha.unidade_id"));
        Assert.True(Tem(s, "classe:Unidade", "mapeia", "tabela:unidade"));
        Assert.True(Tem(s, "propriedade:Ficha.DataNascimento", "mapeia", "coluna:ficha.data_nascimento"));
        // DataAnnotations e FluentValidation, com as mensagens
        Assert.True(Tem(s, "regra:Ficha.DataNascimento.Required", "valida", "propriedade:Ficha.DataNascimento"));
        Assert.True(Tem(s, "regra:FichaValidator.DataNascimento", "valida", "propriedade:Ficha.DataNascimento"));
        Assert.Contains(s.Nodes, n => n.Kind == "erro" && n.Name == "A data de nascimento não pode ser no futuro.");
        Assert.Contains(s.Nodes, n => n.Kind == "erro" && n.Name == "Data de nascimento inválida.");   // throw
        // Modelo semântico: "repo.Salvar(ficha)" é FichaRepository.Salvar; "ficha.DataNascimento" é a propriedade
        Assert.True(Tem(s, "metodo:FichaService.CriarAsync", "chama", "metodo:FichaRepository.Salvar"));
        Assert.True(Tem(s, "metodo:FichaService.CriarAsync", "usa", "propriedade:Ficha.DataNascimento"));
        // Ação de controller = tela; rota mínima = tela (e o corpo do lambda é da rota, não do método que registra)
        Assert.True(Tem(s, "tela:Fichas/Salvar", "chama", "metodo:FichaService.CriarAsync"));
        Assert.True(Tem(s, "tela:POST /api/retornos", "chama", "metodo:RetornoService.Agendar"));
        Assert.True(Tem(s, "tela:GET /api/retornos/pendentes", "le", "visao:vw_retornos_pendentes"));
        Assert.False(Tem(s, "metodo:RetornoEndpoints.MapRetornos", "le", "visao:vw_retornos_pendentes"));
        // Parâmetro de construtor primário de classe não é propriedade (só em record)
        Assert.DoesNotContain(s.Nodes, n => n.Id == "propriedade:FichaRepository.db");
    }

    [Fact]
    public void CSharp_efcore_por_codigo_e_plano_b_so_com_nome_unico()
    {
        const string sql = "create table tb_paciente_ficticio (cod int, dt_nasc date, nome varchar(50)); create table outra (nome varchar(10));";
        const string cs = """
            public class PacienteFicticio { public int Codigo { get; set; } public DateOnly Nascimento { get; set; } public string Nome { get; set; } }
            public class Outra { public string Nome { get; set; } }
            public class Config : IEntityTypeConfiguration<PacienteFicticio>
            {
                public void Configure(EntityTypeBuilder<PacienteFicticio> b)
                {
                    b.ToTable("tb_paciente_ficticio");
                    b.Property(p => p.Nascimento).HasColumnName("dt_nasc");
                }
            }
            public class Telas
            {
                // "db" não resolve (tipo de fora): Nascimento é nome único → liga; Nome existe em 2 classes → não chuta
                public object Ver(dynamic db) => db.Pacientes.Select(p => new { p.Nascimento, p.Nome });
            }
            """;
        var parts = SqlSchemaExtractor.Extract([("a.sql", sql)]);
        parts.Add(CSharpExtractor.Extract([("a.cs", cs)], SqlSchema.From(parts)));
        var s = Montar(parts);
        Assert.True(Tem(s, "classe:PacienteFicticio", "mapeia", "tabela:tb_paciente_ficticio"));
        Assert.True(Tem(s, "propriedade:PacienteFicticio.Nascimento", "mapeia", "coluna:tb_paciente_ficticio.dt_nasc"));
        Assert.True(Tem(s, "metodo:Telas.Ver", "usa", "propriedade:PacienteFicticio.Nascimento"));
        Assert.DoesNotContain(s.Edges, e => e.From == "metodo:Telas.Ver" && e.To.EndsWith(".Nome", StringComparison.Ordinal));
    }

    // ─────────── Razor e JSON ───────────

    [Fact]
    public void Razor_view_e_a_mesma_tela_da_acao_e_exibe_as_propriedades()
    {
        var s = Amostra().Snapshot;
        Assert.Single(s.Nodes, n => n.Id == "tela:Fichas/Editar");
        Assert.True(Tem(s, "tela:Fichas/Editar", "chama", "metodo:FichaService.Abrir"));       // da ação (C#)
        Assert.True(Tem(s, "tela:Fichas/Editar", "exibe", "propriedade:Ficha.DataNascimento")); // da view (asp-for)
    }

    [Fact]
    public void Razor_pages_liga_a_pagina_aos_handlers_e_segue_o_tipo_das_propriedades()
    {
        const string cs = """
            public class Endereco { public string Cep { get; set; } }
            public class Cadastro { public Endereco Endereco { get; set; } }
            public class EditarModel : PageModel
            {
                public Cadastro Cadastro { get; set; }
                public void OnGet() { }
                public void OnPostSalvar() { }
                private void Ajudante() { }
            }
            """;
        var parts = CSharpExtractor.Extract([("p.cs", cs)], SqlSchema.From(new GraphParts()));
        parts.Add(RazorExtractor.Extract([("Pages/Cadastro/Editar.cshtml", "@model EditarModel\n<input asp-for=\"Cadastro.Endereco.Cep\" />")], parts));
        var s = Montar(parts);
        Assert.True(Tem(s, "tela:Pages/Cadastro/Editar", "chama", "metodo:EditarModel.OnPostSalvar"));
        Assert.False(Tem(s, "tela:Pages/Cadastro/Editar", "chama", "metodo:EditarModel.Ajudante"));
        Assert.True(Tem(s, "tela:Pages/Cadastro/Editar", "exibe", "propriedade:Endereco.Cep"));
    }

    [Fact]
    public void Json_manual_completa_o_grafo_e_relacao_solta_e_contada()
    {
        var parts = SqlSchemaExtractor.Extract([("a.sql", "create table t (c int);")]);
        parts.Add(JsonGraphSource.Parse("""
            { // comentário é aceito
              "nos": [ { "id": "tela:bi", "tipo": "tela", "nome": "Painel BI" } ],
              "relacoes": [ { "de": "tela:bi", "para": "coluna:t.c", "tipo": "le" }, { "de": "tela:bi", "para": "coluna:t.nao_existe", "tipo": "le" } ]
            }
            """, "m.json"));
        var s = GraphBuilder.Finish(parts, TimeProvider.System, out var dropped);
        Assert.True(Tem(s, "tela:bi", "le", "coluna:t.c"));
        Assert.Equal(1, dropped);
        Assert.Throws<InvalidDataException>(() => JsonGraphSource.Parse("""{ "nos": [ { "id": "x" } ] }""", "m.json"));
    }

    [Fact]
    public void Montagem_e_deterministica_e_recusa_fonte_desconhecido_ou_inexistente()
    {
        var a = Amostra();
        var b = Amostra();
        Assert.Equal(6, a.Files);
        Assert.Equal(0, a.DroppedEdges);
        Assert.Equal(a.Snapshot.Nodes, b.Snapshot.Nodes);
        Assert.Equal(a.Snapshot.Edges, b.Snapshot.Edges);
        Assert.Throws<InvalidOperationException>(() => GraphBuilder.Build([new() { Type = "cobol", Path = "x" }], Exemplo()));
        Assert.Throws<DirectoryNotFoundException>(() => GraphBuilder.Build([new() { Type = "sql", Path = "nao/existe" }], Exemplo()));
    }

    // ─────────── consultas ───────────

    [Fact]
    public async Task Impacto_da_coluna_pega_tela_regra_mensagem_e_codigo_e_nada_alheio()
    {
        var (q, _) = await GrafoAsync();
        var alvo = (await q.ResolveAsync("ficha.data_nascimento")).Node!;
        Assert.Equal("coluna:ficha.data_nascimento", alvo.Id);
        var r = await q.ImpactAsync(alvo);
        var ids = r.Items.Select(i => i.Node.Id).ToHashSet();
        string[] esperados =
        [
            "regra:ficha.ck_ficha_nascimento", "propriedade:Ficha.DataNascimento", "metodo:FichaRepository.Buscar",
            "metodo:FichaRepository.Salvar", "tela:Relatório mensal de nascimentos", "regra:Ficha.DataNascimento.Required",
            "regra:FichaValidator.DataNascimento", "metodo:FichaService.CriarAsync", "tela:Fichas/Editar", "metodo:FichaService.Abrir",
            "tela:Fichas/Salvar", "erro:regra:FichaValidator.DataNascimento:A data de nascimento não pode ser no futuro.",
        ];
        foreach (var e in esperados) Assert.Contains(e, ids);
        foreach (var p in new[] { "tela:GET /api/retornos/pendentes", "metodo:FichaRepository.AtualizarSituacao", "coluna:ficha.numero", "tabela:ficha", "tela:Fichas/Encerrar" })
            Assert.DoesNotContain(p, ids);
        // Caminho legível até o alvo: a tela Salvar chega pela ação → serviço → repositório
        var salvar = r.Items.Single(i => i.Node.Id == "tela:Fichas/Salvar");
        Assert.Equal("coluna:ficha.data_nascimento", salvar.Path[^1].Via);
        Assert.Equal(salvar.Depth, salvar.Path.Count);
    }

    [Fact]
    public async Task Impacto_da_tabela_chega_nas_colunas_e_respeita_profundidade_e_limite()
    {
        var (q, _) = await GrafoAsync();
        var tabela = (await q.ResolveAsync("tabela unidade")).Node!;
        Assert.Equal("tabela:unidade", tabela.Id);
        var raso = await q.ImpactAsync(tabela, maxDepth: 1);
        Assert.All(raso.Items, i => Assert.Equal(1, i.Depth));
        Assert.Contains(raso.Items, i => i.Node.Id == "coluna:unidade.regiao");
        var fundo = await q.ImpactAsync(tabela, maxDepth: 6);
        Assert.Contains(fundo.Items, i => i.Node.Id == "tela:GET /api/unidades/{regiao}");
        Assert.True(fundo.Items.Count > raso.Items.Count);
        var cortado = await q.ImpactAsync(tabela, maxDepth: 6, maxItems: 3);
        Assert.True(cortado.Truncated);
        Assert.Equal(3, cortado.Items.Count);
    }

    [Theory]
    [InlineData("coluna:ficha.data_nascimento", "coluna:ficha.data_nascimento")]
    [InlineData("data de nascimento da ficha", "coluna:ficha.data_nascimento")]   // coluna antes de propriedade
    [InlineData("a propriedade DataNascimento da Ficha", "propriedade:Ficha.DataNascimento")]   // dica de tipo
    [InlineData("fichas", "tabela:ficha")]                                          // plural e tabela antes de classe
    [InlineData("tela Fichas/Editar", "tela:Fichas/Editar")]
    [InlineData("FichaRepository.Salvar", "metodo:FichaRepository.Salvar")]
    [InlineData("RELATÓRIO mensal de nascimentos", "tela:Relatório mensal de nascimentos")]   // acento e maiúscula
    public async Task Acha_o_item_pelo_texto(string texto, string id)
    {
        var (q, _) = await GrafoAsync();
        Assert.Equal(id, (await q.ResolveAsync(texto)).Node?.Id);
    }

    [Fact]
    public async Task Nome_ambiguo_devolve_opcoes_e_inexistente_explica()
    {
        var (q, _) = await GrafoAsync();
        var amb = await q.ResolveAsync("coluna unidade_id");   // ficha.unidade_id e retorno.unidade_id
        Assert.Null(amb.Node);
        Assert.Contains(amb.Candidates, c => c.Id == "coluna:ficha.unidade_id");
        Assert.Contains(amb.Candidates, c => c.Id == "coluna:retorno.unidade_id");
        Assert.Contains("Qual deles", GraphQueries.Text(amb, "coluna unidade_id"));
        var nada = await q.ResolveAsync("tabela_que_nao_existe");
        Assert.Null(nada.Node);
        Assert.Empty(nada.Candidates);
        Assert.Contains("Não achei", GraphQueries.Text(nada, "tabela_que_nao_existe"));
    }

    [Fact]
    public async Task Relacoes_mostram_os_dois_lados_e_texto_agrupa_por_tipo()
    {
        var (q, _) = await GrafoAsync();
        var salvar = (await q.ResolveAsync("FichaRepository.Salvar")).Node!;
        var rel = await q.RelationsAsync(salvar);
        Assert.Contains(rel.DependsOn, x => x.Other.Id == "coluna:ficha.data_nascimento" && x.Edge.Kind == "grava");
        Assert.Contains(rel.UsedBy, x => x.Other.Id == "metodo:FichaService.CriarAsync");
        Assert.Contains("grava a coluna ficha.data_nascimento", GraphQueries.Text(rel));

        var texto = GraphQueries.Text(await q.ImpactAsync((await q.ResolveAsync("ficha.data_nascimento")).Node!));
        Assert.StartsWith("Se a coluna ficha.data_nascimento mudar", texto);
        Assert.Contains("Telas (", texto);
        Assert.Contains("Mensagens de erro (", texto);
        Assert.Contains("- Fichas/Salvar  (via ", texto);
        Assert.True(texto.IndexOf("Telas (", StringComparison.Ordinal) < texto.IndexOf("Métodos (", StringComparison.Ordinal));
    }

    // ─────────── stores e ferramenta ───────────

    [Fact]
    public async Task Arquivo_guarda_e_recarrega_o_mesmo_grafo()
    {
        var pasta = Directory.CreateTempSubdirectory("aikit-grafo-");
        try
        {
            var path = Path.Combine(pasta.FullName, "sub", "grafo.json");
            var snap = Amostra().Snapshot;
            await new FileKnowledgeGraph(path).ReplaceAsync(snap);
            Assert.False(File.Exists(path + ".tmp"));
            var lido = new FileKnowledgeGraph(path);
            var st = await lido.StatsAsync();
            Assert.Equal(snap.Nodes.Count, st.Nodes);
            Assert.Equal(snap.Edges.Count, st.Edges);
            var r = await new GraphQueries(lido).ImpactAsync((await new GraphQueries(lido).ResolveAsync("ficha.data_nascimento")).Node!);
            Assert.Contains(r.Items, i => i.Node.Id == "tela:Fichas/Salvar");
        }
        finally { pasta.Delete(recursive: true); }
    }

    [Fact]
    public async Task Ferramenta_responde_impacto_explica_quando_carregando_e_filtra_perguntas()
    {
        var g = new InMemoryKnowledgeGraph();
        await g.ReplaceAsync(Amostra().Snapshot);
        var state = new GraphState();
        var tools = new GraphToolset(g, state, Options.Create(new GraphOptions()));
        Assert.True(tools.Handles("Se eu mudar a coluna data_nascimento, o que quebra?"));
        Assert.True(tools.Handles("Quem usa a tabela unidade?"));
        Assert.False(tools.Handles("Quais unidades existem na zona norte?"));
        var impacto = tools.CreateTools().Single(t => t.Name == "analisar_impacto");

        var carregando = AiKit.AspNetCore.AssistantTools.ResultText(await impacto.InvokeAsync(new AIFunctionArguments { ["alvo"] = "ficha.data_nascimento" }));
        Assert.Contains("sendo montado", carregando);

        state.Ready = true;
        var texto = AiKit.AspNetCore.AssistantTools.ResultText(await impacto.InvokeAsync(new AIFunctionArguments { ["alvo"] = "ficha.data_nascimento" }));
        Assert.Contains("Fichas/Salvar", texto);
        var rel = tools.CreateTools().Single(t => t.Name == "relacoes_do_item");
        Assert.Contains("Usado por", AiKit.AspNetCore.AssistantTools.ResultText(await rel.InvokeAsync(new AIFunctionArguments { ["alvo"] = "tabela ficha" })));
    }

    // ─────────── Neo4j (CI) ───────────

    private static Neo4jKnowledgeGraph Neo4j(string nome)
    {
        var uri = new Uri(Environment.GetEnvironmentVariable("AIKIT_TEST_NEO4J")!);
        var cred = Uri.UnescapeDataString(uri.UserInfo).Split(':', 2);
        return new Neo4jKnowledgeGraph(Options.Create(new Neo4jGraphOptions
        {
            Uri = $"{uri.Scheme}://{uri.Host}:{uri.Port}", User = cred[0], Password = cred.Length > 1 ? cred[1] : "", Name = nome,
        }));
    }

    [Neo4jFact]
    public async Task Neo4j_da_o_mesmo_impacto_que_a_memoria_e_isola_grafos()
    {
        var snap = Amostra().Snapshot;
        var nome = "teste-" + Guid.NewGuid().ToString("N")[..8];
        await using var neo = Neo4j(nome);
        await using var outro = Neo4j(nome + "-b");
        await neo.ReplaceAsync(snap);
        await neo.ReplaceAsync(snap);   // trocar de novo não duplica
        await outro.ReplaceAsync(GraphSnapshot.Empty);

        var st = await neo.StatsAsync();
        Assert.Equal(snap.Nodes.Count, st.Nodes);
        Assert.Equal(snap.Edges.Count, st.Edges);
        Assert.Equal(0, (await outro.StatsAsync()).Nodes);

        var (memoria, _) = await GrafoAsync(snap);
        var qn = new GraphQueries(neo);
        foreach (var alvo in new[] { "ficha.data_nascimento", "tabela unidade", "FichaRepository.Salvar", "coluna unidade_id" })
        {
            var a = await memoria.ResolveAsync(alvo);
            var b = await qn.ResolveAsync(alvo);
            Assert.Equal(a.Node?.Id, b.Node?.Id);
            Assert.Equal(a.Candidates.Select(c => c.Id), b.Candidates.Select(c => c.Id));
            if (a.Node is null) continue;
            var ia = await memoria.ImpactAsync(a.Node);
            var ib = await qn.ImpactAsync(b.Node!);
            Assert.Equal(ia.Items.Select(i => (i.Node, i.Depth, string.Join("|", i.Path))), ib.Items.Select(i => (i.Node, i.Depth, string.Join("|", i.Path))));
        }
        await neo.ReplaceAsync(GraphSnapshot.Empty);   // limpa o que o teste criou
    }
}
