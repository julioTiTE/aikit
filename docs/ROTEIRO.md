# Roteiro do AiKit: rodadas de evolução

Cada rodada é **um PR** (branch `feat/…` → PR → CI verde → revisão do Júlio → merge → tag quando houver pacote novo).
Toda tecnologia entra **desligada por padrão**, com ativação clara e fallback sem Docker; veja a tabela em
[AMBIENTES.md](AMBIENTES.md). Mudança que mexe em qualidade da IA passa pelo eval (nota mínima 85%).

Status: ✅ pronto · 🚧 em andamento · ⏳ planejado

## O que já existe (até a 0.13.0)

| Pacote | O que faz |
|---|---|
| `AiKit.Core` | Provedores (Ollama, OpenAI-compatível), LGPD (mascaramento), auditoria, telemetria |
| `AiKit.Rag` | Busca híbrida (BM25 + vetor, RRF), sincronização incremental, stores em arquivo e pgvector |
| `AiKit.Extract` | "A IA extrai, o código decide": fatos de opção, sim/não, número, data e trecho, com evidência |
| `AiKit.AspNetCore` | Widget do assistente, cache semântico, ferramentas, revisor de formulário, revisão em segundo plano |
| `AiKit.Agents` | Agentes com aprovação humana, propostas de uso único com prazo, roteador semântico |
| `AiKit.Agents.Postgres` | Propostas e atividade compartilhadas entre réplicas |
| `AiKit.Redis` | Chaves do Data Protection, cache de respostas e `IDistributedCache` no Redis (0.13) |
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

### ⏳ R2 · Filas: ingestão com worker separado (0.14)
- Fila desacopla quem pede de quem processa: a API responde "recebido" e o worker extrai, fatia e gera embeddings.
  Worker caído não perde mensagem; dá para escalar só o worker.
- `IIngestQueue`: `Channel<T>` no processo (fallback) e RabbitMQ (`RabbitMQ.Client` direto). Fila de erros (DLQ),
  repetição com espera crescente. `tools/AiKit.Worker`. Recurso `-Com fila`.

### ⏳ R3 · Terraform + LocalStack (IaC)
- **Terraform** descreve a infraestrutura em código; `plan` mostra a diferença e `apply` cria. **LocalStack** imita a AWS
  no Docker: SQS/SNS sem conta nem custo.
- `infra/terraform` (SQS + DLQ, SNS, IAM mínimo), `AiKit.Queue.Sqs`, CI com `fmt`/`validate`/`tflint`/`checkov`.
  Bedrock como provedor opcional, com aviso de custo. Recurso `-Com aws`.

### ⏳ R4 · Memória de longo prazo + Microsoft Agent Framework (0.15)
- `IAgentMemory`: preferências e fatos entre conversas; arquivo JSON (fallback) ou pgvector. Passa pelo mascaramento,
  tem prazo, o usuário vê e apaga (direito ao esquecimento), sem dado de paciente. O eval mede se ajuda.
- `AiKit.Agents.Framework`: workflows com checkpoint (pausar esperando aprovação e retomar após reiniciar). Bônus: A2A.

### ⏳ R5 · GraphRAG (0.16)
- Grafo de relações (tabela → coluna → tela → regra → erro) para responder "se eu mudar a coluna X, o que quebra?".
- O kit traz o modelo genérico (`IKnowledgeGraph`, extratores de schema SQL e de C# via Roslyn). O grafo de cada
  sistema fica no sistema. Grafo em memória/JSON (fallback) ou Neo4j (`-Com grafo`). Ferramenta `analisar_impacto` via MCP.

### ⏳ R6 · Observabilidade de IA: LangFuse + alertas de qualidade (0.17)
- LangFuse mostra qualidade de LLM (notas, custo, versões de prompt, datasets); entra como destino OTLP no coletor,
  com o mesmo filtro LGPD. Regras de alerta no Prometheus (aprovação baixa, 👎, p95). Nota do eval como métrica.

### ⏳ R7 · gRPC (0.18)
- RPC binário (Protobuf sobre HTTP/2) com contrato tipado, para serviços internos. `AiKit.Grpc` expõe o assistente e as
  ferramentas de leitura com as mesmas regras de auditoria e LGPD do MCP. Não precisa de Docker.

### ⏳ R8 · Whisper: áudio e vídeo → RAG (0.19)
- `Whisper.net` (whisper.cpp nativo, offline). Vídeos de treinamento viram fontes citando o tempo exato. Mascaramento
  LGPD na transcrição. Não precisa de Docker.

### ⏳ R9 · Agente revisor de código
- PR → `revisor-codigo.yml` → `tools/AiKit.CodeReview` (diff + SARIF do CodeQL) → comentários nas linhas pela API do
  GitHub. Modelo: Ollama no runner ou API com secret. Eval com PRs antigos de defeitos conhecidos.

### ⏳ R10 · Segurança de IA
- Defesa contra prompt injection em documentos e resultados de ferramentas; cota de tokens por usuário
  (`RateLimiter`); casos de red team no eval com nota mínima.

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
