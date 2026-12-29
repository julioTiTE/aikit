# Erros das rotas HTTP

Desde a 0.22, todo erro das rotas do AiKit tem o mesmo formato: **Problem Details** (RFC 9457, que substituiu a RFC 7807),
com `Content-Type: application/problem+json`.

```json
{
  "type": "https://github.com/julioTiTE/aikit/blob/main/docs/ERROS.md#nao_encontrado",
  "title": "Não encontrado",
  "status": 404,
  "detail": "Não achei \"ficha.nascimento\" no grafo do sistema.",
  "codigo": "nao_encontrado",
  "erro": "Não achei \"ficha.nascimento\" no grafo do sistema.",
  "candidatos": []
}
```

| Campo | Para quê |
|---|---|
| `type` | Endereço da explicação, nesta página |
| `title` | Título fixo daquele tipo de erro |
| `status` | O mesmo número do status HTTP |
| `detail` | O que aconteceu desta vez, em texto para a pessoa |
| `codigo` | **É por ele que o programa decide.** O texto pode mudar; o código, não |
| `erro` | Cópia de `detail`, para telas anteriores à 0.22. Não use em código novo |

Alguns erros trazem campos a mais: `candidatos` (grafo), `tipos` (LGPD), `message` (aprovações e fluxos), `ok`.

**Streaming (SSE):** depois que a resposta começa, o status HTTP já foi enviado. A falha vem no evento `error`.

**No seu sistema:** os erros que as rotas respondem já saem assim. Para os que nascem fora delas (JSON quebrado, 401 do login,
servidor de IA fora do ar), chame `app.UseAiKitProblems()` antes de `UseAuthentication`. As outras rotas do sistema não mudam,
exceto pelo bloqueio da LGPD e pela cota de tokens, que viram 422 e 429 em qualquer rota.

## Mudou na 0.22

- Quem lê `erro` continua funcionando.
- **Fluxos** (`/aikit/agente/fluxos`): num pedido inválido, `status` era o texto `"invalido"` e agora é o número do HTTP.
  Use o status da resposta ou o `codigo`. A `message` continua no corpo.
- Mensagem barrada pela LGPD no agente e no revisor respondia 503 ("servidor indisponível"); agora é 422 `lgpd`.

## Códigos

### invalida
400, 405, 413 ou 415. Falta um campo, o texto está vazio, o corpo não é o JSON esperado ou o método está errado. Repetir igual não resolve.

### sessao_expirada
400. O token antifalsificação não veio ou venceu. Chame o `/config` do módulo de novo e mande o token no cabeçalho, com o cookie.

### nao_autenticado
401. Falta o login do sistema ou, no MCP, a chave (`Authorization: Bearer …`).

### sem_permissao
403. A pessoa entrou, mas a política do sistema não deixa usar esta rota.

### so_local
403. O módulo está sem política de acesso (`AiKit:<Módulo>:Policy`), e por isso só responde na própria máquina.

### nao_encontrado
404. O item, a folha ou a lembrança não existe. No grafo, `candidatos` traz os nomes parecidos.

### nao_executado
409. A proposta ou a pausa não existe, é de outra pessoa, já foi decidida, venceu, ou a ação foi recusada. Leia o `detail` e consulte as pendências antes de tentar de novo.

### lgpd
422. A política de LGPD barrou o envio: há dado pessoal no texto. `tipos` diz quais (ex.: CPF), nunca o valor.

### cota
429. A cota de tokens da pessoa acabou nesta janela de tempo (`AiKit:Security:TokenBudget`).

### muitos_pedidos
429. Muitos pedidos em sequência. Aguarde e tente de novo.

### indisponivel
503. O servidor de IA, a base ou a fila não respondeu, ou o grafo ainda está sendo montado. Pode tentar de novo.

### interno
500. Falha inesperada. O detalhe fica só no log do servidor.
