// Sistema FICTÍCIO de laboratório do grafo (R5 · GraphRAG). Este código NÃO é compilado no exemplo:
// o AiKit só o LÊ com o Roslyn para montar o grafo (veja <Compile Remove="grafo\**" /> no .csproj).
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Exemplo.Fichas;

[Table("ficha")]
public class Ficha
{
    public int Id { get; set; }

    [Required(ErrorMessage = "Informe o número da ficha.")]
    [StringLength(20)]
    public string Numero { get; set; } = "";

    [Required(ErrorMessage = "Informe a data de nascimento.")]
    public DateOnly DataNascimento { get; set; }

    [Column("unidade_id")]
    public int UnidadeId { get; set; }

    public string Situacao { get; set; } = "aberta";
}

// Sem [Table]: o nome da classe já é o da tabela (unidade)
public class Unidade
{
    public int Id { get; set; }
    public string Nome { get; set; } = "";
    public string Regiao { get; set; } = "";
    public bool Ativa { get; set; }
}

public class Retorno
{
    public int Id { get; set; }
    public int FichaId { get; set; }
    public DateOnly Data { get; set; }
    public int UnidadeId { get; set; }

    [MaxLength(300, ErrorMessage = "A observação passa de 300 caracteres.")]
    public string? Observacao { get; set; }
}
