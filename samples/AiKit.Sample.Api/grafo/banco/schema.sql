-- Sistema FICTÍCIO de laboratório do grafo (R5 · GraphRAG). Nada aqui é de sistema real.
-- O AiKit lê este DDL e monta tabelas, colunas, chaves estrangeiras, CHECKs (regras), views e funções.

create table unidade (
    id      serial primary key,
    nome    varchar(120) not null,
    regiao  varchar(20)  not null check (regiao in ('norte', 'sul', 'leste', 'oeste', 'centro')),
    ativa   boolean      not null default true
);

create table ficha (
    id               serial primary key,
    numero           varchar(20) not null unique,
    data_nascimento  date        not null,
    unidade_id       int         not null references unidade (id),
    situacao         varchar(20) not null default 'aberta',
    criada_em        timestamp   not null default now(),
    constraint ck_ficha_nascimento check (data_nascimento <= current_date)
);

create table retorno (
    id          serial primary key,
    ficha_id    int          not null,
    data        date         not null,
    unidade_id  int          not null,
    observacao  varchar(300),
    constraint fk_retorno_ficha   foreign key (ficha_id)   references ficha (id),
    constraint fk_retorno_unidade foreign key (unidade_id) references unidade (id)
);

-- Retornos de hoje em diante, com o número da ficha e o nome da unidade (usada pelo painel e pela rota da API)
create view vw_retornos_pendentes as
    select r.id, f.numero, r.data, u.nome as unidade
      from retorno r
      join ficha f   on f.id = r.ficha_id
      join unidade u on u.id = r.unidade_id
     where r.data >= current_date;

-- Rotina noturna: fecha fichas abertas há mais de um ano
create or replace function fn_fechar_fichas_antigas() returns int as $$
begin
    update ficha set situacao = 'fechada'
     where criada_em < now() - interval '1 year' and situacao = 'aberta';
    return 0;
end;
$$ language plpgsql;
