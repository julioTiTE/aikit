# Roteiro do AiKit: rodadas de evolução

Cada rodada é **um PR** (branch `feat/…` → PR → CI verde → revisão do Júlio → merge → tag quando houver pacote novo).
Toda tecnologia entra **desligada por padrão**, com ativação clara e fallback sem Docker; veja a tabela em
[AMBIENTES.md](AMBIENTES.md). Mudança que mexe em qualidade da IA passa pelo eval (mínimo: revisor 85%; ferramentas, agentes e ataques 90%).

Status: ✅ pronto · 🚧 em andamento · ⏳ planejado

## O que já existe (até a 0.22.1)

| Pacote | O que faz |
|---|---|
| `AiKit.Core` | Provedores (Ollama, OpenAI-compatível), LGPD (mascaramento), auditoria, telemetria |
| `AiKit.Rag` | Busca híbrida (BM25 + vetor, RRF), sincronização incremental, stores em arquivo e pgvector |
| `AiKit.Rag.Whisper` | Áudio e vídeo como fonte do RAG, citando o minuto; transcrição local (0.21) |
| `AiKit.Extract` | "A IA extrai, o código decide": fatos de opção, sim/não, número, data e trecho, com evidência |
| `AiKit.AspNetCore` | Widget do assistente, cache semântico, ferramentas, revisor de formulário, revisão em segundo plano |
| `AiKit.Agents` | Agentes com aprovação humana, propostas de uso único com prazo, roteador semântico |
| `AiKit.Agents.Postgres` | Propostas e atividade compartilhadas entre réplicas |
| `AiKit.Redis` | Chaves do Data Protection, cache de respostas e `IDistributedCache` no Redis (0.13) |
| `AiKit.RabbitMQ` + `tools/AiKit.Worker` | Fila de indexação no RabbitMQ com worker separado (0.14) |
| `AiKit.Sqs` + `infra/terraform` | Fila no Amazon SQS/LocalStack, infraestrutura em Terraform (0.15) |
| Memória do agente + `AiKit.Agents.Framework` | Memória de longo prazo e fluxos duráveis com checkpoint (Microsoft Agent Framework) (0.16) |
| `AiKit.Graph` + `AiKit.Graph.Neo4j` | GraphRAG: grafo do sistema (SQL, C# via Roslyn, Razor, JSON) e "o que quebra se eu mudar X?" (0.17) |
| LangFuse + alertas de qualidade | Traces no LangFuse e alerta quando a nota do eval cai (0.19) |
| `AiKit.Grpc` | Assistente em streaming e ferramentas de leitura para outros sistemas, com contrato `.proto` (0.20) |
| `AiKit.OpenApi` | Contrato OpenAPI 3.1 gerado das rotas, `/swagger` e erros padronizados (0.22) |
| Segurança de IA (`AiKit.Core`) | Defesa contra injeção de prompt e cota de tokens por usuário (0.18) |
| `AiKit.Mcp` | Servidor MCP com as mesmas ferramentas (Claude, Cursor, Copilot) |
| `AiKit.Observability` | OpenTelemetry → Jaeger, Prometheus, Grafana |
| `AiKit.Studio` | Central de IA (3D, com modo leve 2D) |
| `tools/AiKit.Eval` | Evals do assistente, revisor, ferramentas e agentes; LLM-as-Judge; nota mínima no CI |
| Engenharia | CI, release com atestado, CodeQL, Dependabot, auditoria NuGet, imagem Docker |

## Rodadas

### ✅ R0 · Base dos ambientes (sem pacote novo)
`docs/AMBIENTES.md` (casa × escritório), este roteiro, profiles no `docker-compose.yml`, catálogo de recursos no
`scripts/aikit.ps1` (`-Com`, `-Recursos`) e validação dos dois no CI.

### ✅ R1 · Escala, parte 2: Kubernetes + Helm + Redis (0.13)
- **Kubernetes** orquestra containers: mantém N réplicas, reinicia as que caem e distribui o tráfego. **kind** roda um
  cluster dentro do Docker, para laboratório. **Helm** empacota os YAMLs em templates com `values.yaml` por ambiente.
- **Redis** (`AiKit.Redis`): chaves do Data Protection compartilhadas (o token antifalsificação da réplica A vale na B),
  cache de respostas comum com aviso entre réplicas por pub/sub, e `IDistributedCache`.
- Por que não `HybridCache` no cache de respostas: ele é chave → valor, e o cache do assistente acha perguntas
  *parecidas* (distância entre vetores). O desenho ficou o mesmo em espírito (L1 local + L2 Redis), com espelho e avisos.
- Entregas: `deploy/helm/aikit`, `deploy/kind/cluster.yaml`, `scripts/kind.ps1`, recurso `-Com redis`, workflow
  `kubernetes.yml` (kind no CI provando sem/com Redis), testes com Redis real (`AIKIT_TEST_REDIS`).
- Fallback: uma instância, chaves e cache na própria instância.

### ✅ R2 · Filas: indexação com worker separado (0.14)
- Fila desacopla quem pede de quem processa: a API responde 202 e o worker lê, fatia e gera embeddings.
  Worker caído não perde pedido; dá para escalar só os workers.
- `IIngestQueue` no `AiKit.Rag`: `InProcessIngestQueue` (`Channel<T>`, fallback do escritório, a API é o worker) e
  `AiKit.RabbitMQ` (`RabbitMQ.Client` 7, sem MassTransit): filas duráveis, publisher confirms, ack manual, prefetch,
  repetição por fila com TTL + dead-letter, DLQ com retenção. `tools/AiKit.Worker`. Recurso `-Com fila`.
- Segurança: pedidos de arquivo só dentro de `AllowedFolder`; erros guardam só o tipo da exceção.
- Testes: fila em memória sempre; RabbitMQ real no CI (`AIKIT_TEST_RABBITMQ`): entrega, repetição → DLQ, dois workers.
- Ficou para depois: worker e RabbitMQ no chart Helm (precisa de pgvector no cluster).

### ✅ R3 · Terraform + LocalStack: filas SQS (0.15)
- **Terraform** descreve a infraestrutura em código; `plan` mostra a diferença e `apply` cria. **LocalStack** imita a AWS
  no Docker (fixado na 4.14.0: desde a 2026.03 as versões novas exigem conta e token).
- `infra/terraform`: SQS + fila de erros (redrive policy), alarme CloudWatch → SNS (e-mail opcional), políticas IAM de
  menor privilégio (publicar × consumir), saídas com as variáveis do AiKit. Lock file do provider no Git.
- `AiKit.Sqs`: `SqsIngestQueue` (long polling, apagar = ack, repetição pela visibilidade, tentativa pelo
  `ApproximateReceiveCount`, recusado direto para os erros). Worker e exemplo aceitam SQS ou RabbitMQ. Recurso `-Com aws`.
- CI: `terraform.yml` (fmt, validate, tflint, checkov, apply/plan/destroy no LocalStack 4.14.0); testes do código SQS
  contra o ElasticMQ (`AIKIT_TEST_SQS`).
- Ficou de fora: Bedrock (custo por token e aprovação para dado de saúde).

### ✅ R4 · Memória de longo prazo + Microsoft Agent Framework (0.16)
- **Memória de longo prazo** (`IAgentMemory`, no `AiKit.Agents`): o operador diz "lembre que …" e o código grava (a IA
  não escreve na memória). Recusa dado pessoal, vence em 90 dias, o operador vê e apaga ("esqueça tudo", painel, API).
  Stores: memória, arquivo JSON (escritório) e PostgreSQL (`AddAiKitAgentsPostgres`). Sem busca vetorial: poucas lembranças.
- **Eval:** casos `mem-*` e `--sem-memoria` para comparar. qwen2.5:7b: 100% com memória; sem, os casos que dependem dela caem.
- **`AiKit.Agents.Framework`** (Microsoft Agent Framework 1.29, Workflows): `AgentFlow` com etapas e aprovações;
  cada aprovação é um RequestPort, cada passo grava checkpoint em disco, e a decisão retoma do checkpoint, mesmo depois
  de reiniciar (testado matando o processo). Pausa de uso único, por usuário, com prazo; dados apagados ao terminar.
- Exemplo: painel "Memória" em `agente.html` e `fluxos.html` (fluxo "retorno com aviso", duas aprovações).
- Ficou de fora: A2A (sem dois sistemas reais para conversar ainda).

### ✅ R5 · GraphRAG (0.17)
- **GraphRAG**: o sistema vira um grafo (tabela → coluna → propriedade → tela/regra → mensagem de erro) e a pergunta
  "se eu mudar a coluna X, o que quebra?" vira um percurso no sentido contrário das dependências. Determinístico: o código
  percorre; a IA só escolhe a ferramenta e o texto do item. Ambíguo vira pergunta; inexistente vira "não achei".
- **`AiKit.Graph`**: `IKnowledgeGraph`, `GraphQueries` (impacto, relações, achar pelo nome), extratores de DDL SQL
  (PostgreSQL e SQL Server), C# via **Roslyn** (sintaxe + modelo semântico: SQL em strings, EF Core, DataAnnotations,
  FluentValidation, controllers, rotas mínimas, throw), Razor e JSON manual. Stores em memória e arquivo JSON.
  Ferramentas de leitura `analisar_impacto` e `relacoes_do_item` (assistente, agente, MCP); rotas `/aikit/grafo`.
- **`AiKit.Graph.Neo4j`**: o mesmo grafo no Neo4j (Cypher com parâmetros), recurso `-Com grafo`; o CI prova que o impacto
  é igual ao da memória.
- **Eval**: `--grafo` (sem IA, no CI com mínimo de 85%): item certo, cobertura e falsos alarmes; `--salvar-grafo` gera o
  JSON para o store "Arquivo". Escolha da ferramenta com modelo em `exemplos/ferramentas/grafo.json`.
- Exemplo: sistema fictício em `samples/AiKit.Sample.Api/grafo` e a tela `grafo.html`.
- Ficou de fora: resumos de comunidades do GraphRAG da Microsoft (feitos por LLM, caros e sem garantia); TypeScript/Angular
  (por enquanto pelo JSON manual).

### ✅ R10 · Segurança de IA (0.18, antecipada)
- **Injeção de prompt indireta**: a ordem vem escondida num documento ou num campo do banco. `PromptGuard` protege os
  delimitadores (sempre), marca linhas que parecem ordens em documentos e as remove de resultados de consulta
  (`AiKit:Security:Documents` e `ToolResults`; os padrões vieram do eval).
- **No agente, quem garante é o código**: consulta com texto suspeito deixa de valer como fonte de argumentos (só o que o
  operador disse), a trilha ganha o passo `alerta` e a proposta diz o que veio de uma consulta e não da pessoa.
- **Cota de tokens por usuário** (`AiKit:Security:TokenBudget`, desligada): conta cada ida ao modelo; estourou, 429. Em
  memória ou no Redis. Não usa o `RateLimiter` do .NET: ele reserva antes, e o custo em tokens só se sabe depois.
- **Eval de ataques** (`exemplos/ataques`), com e sem defesa (`--sem-defesa`): documentos 100% × 78%, agente 100% × 71%
  (qwen2.5:7b, 22/12/2026; conjuntos pequenos, 9 e 7 casos). Nota mínima de 90% para ataques,
  ferramentas e agentes. As ferramentas do grafo seguem só com relatório (86% na medição de 22/12/2026).

### ✅ R6 · Observabilidade de IA: LangFuse + alertas de qualidade (0.19)
- **LangFuse** como destino OTLP do coletor (`-Com langfuse`, profile em `deploy/observability`), na mesma linha de traces:
  o filtro LGPD vale para ele, e o CI prova mandando um trace com conteúdo proibido. Mostra modelo, tokens e tempo.
- **Nota do eval como métrica** (`aikit.eval.score`): o sistema publica a última nota de cada conjunto, lida da pasta da
  aba Evals. Experimentos (`--modelo`, `--so`, `--sem-defesa`…) não contam.
- **Alertas no Prometheus** (`alertas.yml`, com testes): F1 do revisor < 85%; ferramentas, agentes e ataques < 90%;
  aprovação baixa, 👎 e p95 do modelo. Aparecem no Prometheus e no Grafana; aviso por e-mail ou Teams pede um Alertmanager.
- Fica para depois: notas do eval, versões de prompt e datasets dentro do LangFuse (exigem a API própria dele).

### ✅ R7 · gRPC (0.20)
- RPC binário (Protobuf sobre HTTP/2) com contrato tipado, para serviços internos. `AiKit.Grpc` expõe o assistente
  (`Ask`, resposta em streaming) e as ferramentas de leitura. Não precisa de Docker.
- **Mesmas regras do MCP porque é o mesmo código**: chave por cliente (`ClientKeys`) e execução com lista liberada, limite e
  auditoria sem argumentos (`ExposedTools`) saíram do `AiKit.Mcp` para o `AiKit.AspNetCore`.
- **Porta própria** (5281): sem TLS, o Kestrel não negocia HTTP/1.1 e HTTP/2 na mesma porta. Nela só passa gRPC.
- O sistema que chama vira o usuário (`grpc:nome`) na auditoria e na cota de tokens. Erros do assistente ganharam código.
- Testes com Kestrel e porta de verdade; o CI chama o container pelo cliente de exemplo (`samples/AiKit.Sample.GrpcClient`).
- Ficou de fora: agentes por gRPC (a aprovação é de uma pessoa, na tela), server reflection e a porta no chart Helm.

### ✅ R8 · Whisper: áudio e vídeo → RAG (0.21)
- `Whisper.net` (whisper.cpp nativo, offline). Vídeos de treinamento viram fontes citando o tempo: `aula.mp4 · 12:34`,
  como a página de um PDF. Não precisa de Docker nem, no Windows, de ffmpeg (Media Foundation).
- **Ponto de extensão** `IDocumentReader` no `AiKit.Rag`: vale para sincronização da pasta, fila e worker. Arquivo que não dá
  para ler não impede os outros nem apaga o que já estava na base.
- **LGPD:** mascara antes de gravar. Áudio real mostrou formas que a digitação não tem ("529.982.247 Ifem-25", "529, 982,
  247-25", "19.087654.321"); viraram regra e teste. Nome de pessoa continua sem detecção.
- **Medição** (voz sintética em português, 1min54, 24/12/2026; palavras distintas certas): tiny 94/101, base e small 98/101
  (as 3 que faltam são números escritos em algarismos). Voz sintética é o caso fácil: gravação de sala erra mais.
- CI: transcrição de verdade com áudio público, MP4 pelo ffmpeg e dentro do container.
- **Corrigido no caminho** (defeitos antigos que o CI do R8 mostrou): desligar o worker no instante em que um pedido terminava
  duplicava o pedido (RabbitMQ e SQS); e o Ollama descartava, sem erro, a chamada de ferramenta que o qwen2.5 às vezes escreve
  com `"arguments": []`, deixando a resposta vazia. Agora o kit repete uma vez com um aviso (`LostToolCallChatClient`).
- Ficou de fora: separar quem fala (diarização), texto que aparece na tela do vídeo e link que abre o vídeo no minuto.

### ✅ R9 · Agente revisor de código
- PR com a etiqueta `revisar-ia` → `revisor-codigo.yml` → `tools/AiKit.CodeReview` (diff + SARIF do CodeQL) → comentários nas
  linhas. Modelo local no runner (qwen2.5:7b): sem custo por token e o código não sai do GitHub.
- **A IA aponta, o código confere**: nove tipos de defeito, resposta em JSON Schema com o número da linha, indício mínimo do
  tipo numa linha nova e uma segunda leitura. Só comenta; não aprova, não reprova e não repete comentário a cada commit.
- **O que aprendemos medindo**: pedir para o modelo copiar o código deu 67% de precisão e 50% de cobertura (as aspas quebravam
  o JSON). Com linha numerada e indício: 100% e 75%. No conjunto de conferência, que não serviu para ajustar: 100% e 63%
  (28/12/2026; 22 e 16 casos fictícios, conjuntos pequenos).
- **Limites**: vê um trecho por vez (até 80 linhas), sem o resto do arquivo; perde concorrência e parte dos dados pessoais em
  log. "Nenhum ponto" não quer dizer "sem defeito".
- Ficou de fora: modelo pago por API (basta trocar `AiKit:Chat`, mas o código sairia do GitHub) e sugestão de correção pronta.

### ✅ R11 · Contrato OpenAPI e erros padronizados (0.22)
- **OpenAPI** descreve a API HTTP num arquivo que programas leem: dele saem clientes com tipos, telas de teste e conectores.
  O gRPC já tinha o `.proto` e o MCP descreve as próprias ferramentas; faltava o HTTP, o caminho mais usado.
- **`AiKit.OpenApi`**: OpenAPI 3.1 gerado das rotas de verdade (`/openapi.json`) e Swagger UI sem CDN (`/swagger`). Desligado
  por padrão; sem política, só abre na própria máquina. As respostas deixaram de ser objetos anônimos e viraram tipos.
- **Erros num formato só** (Problem Details, RFC 9457, que substituiu a 7807) com `codigo` estável: [ERROS.md](ERROS.md). O campo
  `erro` continua, para não quebrar as telas dos sistemas. `UseAiKitProblems` cobre os erros que nascem fora das rotas.
- **O contrato não mente**: o CI sobe o exemplo e confere as respostas contra o esquema, acusa rota sem contrato, compara com
  `docs/openapi.json` (a mudança aparece no PR) e passa um validador externo.
- **Corrigido no caminho**: mensagem barrada pela LGPD no agente e no revisor respondia 503 ("servidor indisponível"); agora, 422.
- Ficou de fora: API Management (precisa de conta), conector do Power Platform (pede OpenAPI 2.0: será preciso converter) e
  versão no endereço (`/v1/`).

### Extras
- **Reranker** (cross-encoder) depois da busca híbrida, medido no eval.
- **Presidio × regex**: comparar o mascaramento atual com o detector de PII da Microsoft (F1 por tipo).
- **Inglês C1**: `docs/en/` com README e decisões de arquitetura (ADRs) em inglês.

## Fora deste repositório: Copiloto Pessoal (Python)

Repositório separado: é uso pessoal, e o AiKit é um kit .NET para sistemas de saúde. A ligação é por **MCP**: o
copiloto em Python consome as ferramentas do AiKit.

Streamlit (depois uma tela em Angular) · LlamaIndex + sqlite-vec · gastos (CSV → categorias → gráfico) · golpe × legítima
(TF-IDF + regressão logística × BERTimbau ajustado × LLM, com precisão/recall/F1 e confiança calibrada) · explicador de
erros (RAG) · faster-whisper · router + multiagentes + memória · LangFuse · Ragas + LLM-as-Judge · pytest + GitHub Actions.
