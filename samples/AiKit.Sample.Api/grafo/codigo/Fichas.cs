// Sistema FICTÍCIO de laboratório do grafo. Só lido pelo Roslyn (não compila no exemplo).
using System.Data;
using Dapper;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;

namespace Exemplo.Fichas;

/// <summary>Acesso ao banco com SQL escrito à mão (o AiKit acha as tabelas e colunas dentro das strings).</summary>
public class FichaRepository(IDbConnection db)
{
    public Task<Ficha?> Buscar(int id) =>
        db.QueryFirstOrDefaultAsync<Ficha>("SELECT id, numero, data_nascimento, unidade_id FROM ficha WHERE id = @id", new { id });

    public Task<int> Salvar(Ficha f) =>
        db.ExecuteScalarAsync<int>(
            """
            INSERT INTO ficha (numero, data_nascimento, unidade_id)
            VALUES (@Numero, @DataNascimento, @UnidadeId)
            RETURNING id
            """, f);

    // SQL montado com + (o AiKit junta as partes)
    public Task<IEnumerable<Retorno>> ListarRetornos(int fichaId) =>
        db.QueryAsync<Retorno>("SELECT r.id, r.data, r.observacao " +
                               "FROM retorno r WHERE r.ficha_id = @fichaId", new { fichaId });

    // SQL interpolado
    public Task AtualizarSituacao(int id, string situacao) =>
        db.ExecuteAsync($"UPDATE ficha SET situacao = @situacao WHERE id = {id}", new { situacao });
}

public class FichaService(FichaRepository repo)
{
    public async Task<int> CriarAsync(Ficha ficha)
    {
        if (ficha.DataNascimento.Year < 1900) throw new ArgumentException("Data de nascimento inválida.");
        return await repo.Salvar(ficha);
    }

    public Task<Ficha?> Abrir(int id) => repo.Buscar(id);

    public Task Encerrar(int id) => repo.AtualizarSituacao(id, "encerrada");
}

/// <summary>Regras com FluentValidation: cada RuleFor vira uma regra; WithMessage vira a mensagem de erro.</summary>
public class FichaValidator : AbstractValidator<Ficha>
{
    public FichaValidator()
    {
        RuleFor(f => f.DataNascimento)
            .LessThanOrEqualTo(DateOnly.FromDateTime(DateTime.Today))
            .WithMessage("A data de nascimento não pode ser no futuro.");
        RuleFor(f => f.UnidadeId).GreaterThan(0).WithMessage("Escolha a unidade da ficha.");
    }
}

/// <summary>Telas do MVC: cada ação é uma tela ("Fichas/Editar" é a mesma de Views/Fichas/Editar.cshtml).</summary>
public class FichasController(FichaService service) : Controller
{
    public async Task<IActionResult> Editar(int id) => View(await service.Abrir(id));

    [HttpPost]
    public async Task<IActionResult> Salvar(Ficha ficha)
    {
        if (!ModelState.IsValid) return View("Editar", ficha);
        await service.CriarAsync(ficha);
        return RedirectToAction("Editar", new { id = ficha.Id });
    }

    [HttpPost]
    public async Task<IActionResult> Encerrar(int id)
    {
        await service.Encerrar(id);
        return RedirectToAction("Editar", new { id });
    }
}
