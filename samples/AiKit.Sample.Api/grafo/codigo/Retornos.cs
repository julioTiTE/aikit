// Sistema FICTÍCIO de laboratório do grafo. Só lido pelo Roslyn (não compila no exemplo).
using System.Data;
using Dapper;
using Exemplo.Fichas;

namespace Exemplo.Retornos;

public class RetornoService(IDbConnection db)
{
    public Task<int> Agendar(Retorno r)
    {
        if (r.Data < DateOnly.FromDateTime(DateTime.Today))
            throw new InvalidOperationException("O retorno não pode ser no passado.");
        return db.ExecuteScalarAsync<int>(
            "INSERT INTO retorno (ficha_id, data, unidade_id, observacao) VALUES (@FichaId, @Data, @UnidadeId, @Observacao) RETURNING id", r);
    }

    public Task<IEnumerable<string>> UnidadesAtivas(string regiao) =>
        db.QueryAsync<string>("SELECT u.nome FROM unidade u WHERE u.regiao = @regiao AND u.ativa", new { regiao });
}

// Rotas mínimas (minimal API): cada MapGet/MapPost vira uma tela ("GET /api/retornos/pendentes")
public static class RetornoEndpoints
{
    public static void MapRetornos(this WebApplication app)
    {
        app.MapGet("/api/retornos/pendentes", (IDbConnection db) =>
            db.QueryAsync("SELECT * FROM vw_retornos_pendentes ORDER BY data"));
        app.MapPost("/api/retornos", (Retorno r, RetornoService s) => s.Agendar(r));
        app.MapGet("/api/unidades/{regiao}", (string regiao, RetornoService s) => s.UnidadesAtivas(regiao));
    }
}
