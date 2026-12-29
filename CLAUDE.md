# AiKit · instruções para o Claude

Kit de IA em .NET 10 para qualquer sistema ASP.NET Core: assistente com RAG, ferramentas,
revisor de formulário, servidor MCP e avaliação. É público e genérico: **nenhum dado nem código
de sistemas da SMS-SP entra aqui** (prompts, documentos e fatos de cada sistema ficam no sistema).

## Estrutura
- `src/AiKit.Core`: provedores (Ollama, OpenAI-compatível), LGPD (mascaramento), auditoria, OpenTelemetry. `Security/`: injeção de prompt (`PromptGuard`) e cota de tokens por usuário (`TokenBudgetChatClient`, `ITokenBudgetStore`). `LostToolCallChatClient`: repete uma vez quando o Ollama descarta uma chamada de ferramenta malformada e devolve vazio.
- `src/AiKit.Rag`: busca híbrida (BM25 + vetor, RRF), sincronização incremental, stores (arquivo, pgvector).
- `src/AiKit.Rag.Whisper`: áudio e vídeo como documentos (`AddAiKitRagWhisper`, liga com `AiKit:Rag:Whisper:ModelPath`), pelo ponto de extensão `IDocumentReader` do AiKit.Rag. Mascara antes de gravar; os casos de número ditado em `WhisperTests` vieram de áudio real: ao achar outro, acrescente lá. Testes de verdade com `AIKIT_TEST_WHISPER`, `AIKIT_TEST_WHISPER_AUDIO` e `AIKIT_TEST_FFMPEG` (o CI define). Modelo: `scripts/whisper.ps1`, com SHA-256 fixo.
- `src/AiKit.Extract`: extração estruturada genérica ("a IA extrai, o código decide"): `ExtractSchema` (folha JSON),
  `Extractor` (IA + validação/ancoragem) e `Decider` (comparação em C#).
- `src/AiKit.AspNetCore`: widget do assistente, cache semântico, ferramentas (`IAssistantToolset`),
  `FormReviewer` (IA juíza), `FactChecker` (sobre o AiKit.Extract) e revisão em segundo plano (`MapAiKitReview`, `aikit-review.js`).
- `src/AiKit.Agents`: agentes com aprovação humana: consultas (mesmas ferramentas), ações que viram propostas
  (`AgentAction`, `IApprovalStore`), atividade só com metadados (`IAgentActivity`), roteador semântico (`SemanticRouter`), `AgentRunner` e `MapAiKitAgents`.
- `src/AiKit.Agents.Framework`: fluxos duráveis com aprovação (`AgentFlow`, `AgentFlowHost`, `MapAiKitAgentFlows`) sobre o Microsoft Agent Framework (Workflows): RequestPort por aprovação, checkpoint em disco, retomada após reiniciar. A memória de longo prazo (`IAgentMemory`, "lembre que…" reconhecido pelo código) fica no `AiKit.Agents`.
- `src/AiKit.Graph`: GraphRAG (`IKnowledgeGraph`, `GraphQueries`): grafo do sistema extraído do DDL SQL, do C# via Roslyn (`CSharpExtractor`), do Razor e de JSON manual; ferramentas de leitura `analisar_impacto` e `relacoes_do_item`; rotas `/aikit/grafo`. Store em memória ou arquivo. `src/AiKit.Graph.Neo4j`: o mesmo grafo no Neo4j (testes com `AIKIT_TEST_NEO4J`). Sistema fictício de laboratório em `samples/AiKit.Sample.Api/grafo` (só lido, nunca compilado).
- `src/AiKit.Agents.Postgres`: propostas (uso único entre réplicas, `DELETE … RETURNING`) e atividade em PostgreSQL. Testes com `AIKIT_TEST_PG` (o CI sobe um Postgres).
- `src/AiKit.Redis`: várias réplicas com Redis (`AddAiKitRedis`): chaves do Data Protection, cache de respostas (`IAnswerCacheStore`, espelho local + pub/sub) e `IDistributedCache`. Testes com `AIKIT_TEST_REDIS`.
- `src/AiKit.RabbitMQ`: fila de indexação no RabbitMQ (`AddAiKitIngestRabbitMq`); a fila em memória e o worker (`AddAiKitIngest`, `IIngestQueue`, `IngestProcessor`) ficam no `AiKit.Rag`. Testes com `AIKIT_TEST_RABBITMQ`.
- `src/AiKit.Sqs`: fila de indexação no Amazon SQS/LocalStack (`AddAiKitIngestSqs`); filas criadas pelo Terraform. Testes com `AIKIT_TEST_SQS` (ElasticMQ no CI).
- `src/AiKit.Mcp`: servidor MCP genérico (SDK oficial C#); expõe as mesmas ferramentas do `IAssistantToolset`.
- `src/AiKit.Grpc`: o assistente (`Ask`, streaming) e as ferramentas de leitura por gRPC (`AddAiKitGrpc`, desligado por padrão, porta 5281 só dele). Contrato em `protos/aikit/v1/aikit.proto`: número de campo nunca muda nem é reaproveitado. Chave e execução de ferramentas são comuns ao MCP: `ClientKeys` e `ExposedTools` (AiKit.AspNetCore). Mensagem de erro do gRPC vai para o log: nunca repetir nela texto de quem chamou. Cliente de exemplo em `samples/AiKit.Sample.GrpcClient`.
- `src/AiKit.OpenApi`: contrato OpenAPI 3.1 das rotas HTTP (`AddAiKitOpenApi`, `MapAiKitOpenApi`: `/openapi.json` e `/swagger`, desligado por padrão). Rota nova: `.Protect(...)` ou `.WithAccess(...)`, mais `.Operation(id, resumo)`, `.Produces<Tipo>()` e `.Fails(status)` (`ApiContract`, no AiKit.AspNetCore); o id não muda depois de publicado. Rota só da tela: `.ExcludeFromDescription()` e a lista `ForaDoContrato` em `ContratoTests`. Mudou o contrato de propósito: rode os testes com `AIKIT_GRAVAR_CONTRATO=1`, que regravam `docs/openapi.json`.
- `src/AiKit.Observability`: OpenTelemetry (OTLP) em uma linha (`AddAiKitObservability`). Fonte e medidor "AiKit" em `AiKitTelemetry` (AiKit.Core).
- `deploy/helm/aikit` + `deploy/kind/cluster.yaml` + `scripts/kind.ps1`: Kubernetes de laboratório (2 réplicas, Redis/PostgreSQL opcionais); testado no `kubernetes.yml`.
- `infra/terraform`: SQS + DLQ, alarme → SNS, IAM de menor privilégio; testado no `terraform.yml` (fmt, validate, tflint, checkov, apply no LocalStack 4.14.0).
- `deploy/observability`: pilha local (coletor com filtro LGPD, Jaeger, Prometheus, Grafana com painel); testada no `observabilidade.yml`. LangFuse opcional (`langfuse.env`, sempre na mesma linha de traces, depois do filtro). Alertas de qualidade em `alertas.yml` (mínimos iguais aos do `eval.yml`; testes em `alertas.teste.yml`); a nota vem do `EvalMetrics` (AiKit.Studio).
- `src/AiKit.Studio`: painel de administração embutido (`/aikit/studio`): status, assistente e feedback, ferramentas, agentes (trilhas, propostas, taxa de aprovação via `IAgentActivity`), revisor, evals. Tela em `Assets/` (HTML/CSS/JS puro, recurso embutido).
- `tools/AiKit.Eval`: avaliação do assistente (`--perguntas`), do revisor (`--revisor`), de ferramentas, agentes, ataques (`--ataques`; ao agente, `--agentes exemplos/ataques/agente.json`) e do grafo (`--grafo`, sem IA, no CI); exemplos públicos em `exemplos/`.
- `tools/AiKit.CodeReview`: revisor de código de PR com modelo local (`revisor-codigo.yml`, só com a etiqueta `revisar-ia`). A IA aponta (JSON Schema com número da linha e tipo fechado); o código exige indício na linha nova (`Evidence`), faz uma segunda leitura e só então comenta. Só comenta, nunca aprova. Eval em `exemplos/`: ajuste pelo `casos.json`; `conferencia.json` é a prova e não serve para ajustar.
- `tools/AiKit.Worker`: worker de indexação separado (RabbitMQ + pgvector); sem fila externa, a API é o worker.
- `tools/AiKit.Gateway`: proxy com chave por sistema na frente do Ollama.
- `samples/AiKit.Sample.Api/Dockerfile`: imagem multi-stage (construir da raiz), usuário sem privilégios, `/health`.
- `samples/AiKit.Sample.Api`: exemplo e playground (tela 3D em `wwwroot`; o Studio fica em `/aikit/studio`). Ferramentas de exemplo em `SampleTools.cs`.
- `tests/AiKit.Core.Tests`: xUnit.
- `docs/AMBIENTES.md` (casa com Docker × escritório sem Docker) e `docs/ROTEIRO.md` (rodadas R1…R10, status de cada uma).
- `docker-compose.yml`: cada tecnologia opcional num profile; `scripts/aikit.ps1` tem o catálogo de recursos (`-Com`, `-Recursos`).

## Regras
- Toda mudança que afete a qualidade da IA passa pelo eval; não aceite piora de F1/acerto sem justificar.
- Ferramentas expostas são de leitura; ações que alteram dados só com confirmação humana.
- Texto de fora (documento, resultado de ferramenta) passa pelo `PromptGuard` antes de ir ao modelo, e nunca conta como dito pelo operador quando é suspeito.
- Telemetria (spans, métricas): rótulos só com nomes do código (ferramenta, ação, rota, desfecho). Nunca texto, argumento ou usuário.
- Ferramentas, ações, fichas e unidades do `samples/` são laboratório fictício; cada sistema registra as suas.
- Nunca registrar argumentos de ferramentas nem perguntas em log (podem ter dado pessoal); auditar só quem, o quê e quanto tempo.
- Segredos (chaves do MCP/gateway, connection strings) só em variáveis de ambiente ou user-secrets.
- Comentários e mensagens ao usuário em português do Brasil.
- Ao mudar pacotes publicados, suba `<Version>` em `Directory.Build.props`.
- Erro de rota HTTP sai sempre por `ApiProblems.Problem(status, código, texto)` (Problem Details); código novo entra em `ApiErrors` e em `docs/ERROS.md`. Mensagem de exceção interna nunca vai na resposta.
- Versão de pacote NuGet só em `Directory.Packages.props`, exata (nunca `5.*`); o `.csproj` traz só o nome. Versão nova entra por PR do Dependabot, com CI verde.
- Tecnologia nova entra desligada por padrão: ativação por appsettings/variável (e recurso no `aikit.ps1` + profile no compose se precisar de Docker) e fallback que roda sem Docker (modo escritório). Atualize a tabela de `docs/AMBIENTES.md` e o status em `docs/ROTEIRO.md`.

## Comandos
```bash
dotnet build AiKit.slnx
dotnet test AiKit.slnx
dotnet run --project samples/AiKit.Sample.Api --launch-profile escritorio   # http://localhost:5280
powershell -ExecutionPolicy Bypass -File scripts/aikit.ps1                   # Windows: detecta modelo e Docker sozinho
dotnet run --project tools/AiKit.Eval -- --root <pasta> --revisor tools/AiKit.Eval/exemplos/revisor/casos.json
```

## Fluxo de trabalho
Branch por funcionalidade → PR → CI (`.github/workflows/ci.yml`) verde → revisão do Júlio → merge.
O eval com modelo (`eval.yml`) roda às segundas, em PR que mexe no revisor e manualmente.
Publicação: subir `<Version>` num PR → merge → `git tag vX.Y.Z && git push origin vX.Y.Z` (`release.yml` testa,
empacota, atesta e publica no GitHub Packages). CodeQL e auditoria NuGet rodam no CI; Dependabot abre PRs às segundas.
