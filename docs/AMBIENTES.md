# Rodando o AiKit em cada ambiente: casa × escritório

O AiKit roda em qualquer máquina com .NET 10 e Ollama. Docker é **opcional**: ele só liga tecnologias extras
(telemetria, banco compartilhado e, nas próximas rodadas, Redis, fila, grafo…). Sem Docker, cada uma delas tem um
**fallback** (memória ou arquivo) e o kit funciona igual para quem usa.

| | Casa (notebook) | Escritório |
|---|---|---|
| Docker | ✅ funciona | ❌ bloqueado pela TI (Hyper-V/WSL) |
| Modelo | Ollama nativo (o do Docker é opcional, profile `ollama`) | Ollama nativo para Windows |
| Base vetorial do RAG | arquivo JSON (perfil `escritorio`) ou pgvector (perfil `casa`) | arquivo JSON (`data/aikit-vectors.json`) |
| Recursos opcionais | ligados pelo `-Com` do script | todos no fallback |
| Comando | `scripts\aikit.ps1` (padrão `-Com obs,banco`) | `scripts\aikit.ps1` (detecta que não há Docker) |

---

## 1. O comando único (os dois lugares)

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1
```

O script faz três coisas, nesta ordem:
1. **Ollama:** confere se está de pé e escolhe o modelo que a máquina tem (`qwen2.5:7b`, senão `qwen2.5:3b`).
2. **Docker e recursos opcionais:** se o Docker responde, sobe os recursos pedidos em `-Com` e define as variáveis
   de ambiente que os ligam. Sem Docker, limpa essas variáveis e tudo fica no fallback.
3. **Exemplo:** roda `samples/AiKit.Sample.Api` em `http://localhost:5280` (Studio em `/aikit/studio`).

| Opção | O que faz |
|---|---|
| `-Recursos` | Lista os recursos opcionais: o que fazem, que variável ligam e o fallback |
| `-Com obs,banco` | Liga só esses recursos (padrão: `obs,banco`). `-Com nenhum`: Docker disponível, mas nada ligado |
| `-SemDocker` | Ignora o Docker mesmo que exista: simula o escritório em casa |
| `-SoVerificar` | Confere a máquina e mostra o que faria, sem subir nada |
| `-Modelo qwen2.5:3b` | Força um modelo de chat |
| `-Parar` | Derruba os containers de todos os recursos (os dados ficam nos volumes) |

> **Por que variável de ambiente e não appsettings?** O ASP.NET Core lê a configuração em camadas: `appsettings.json` →
> `appsettings.{Ambiente}.json` → user-secrets → **variáveis de ambiente** (a última vence). O separador `__` vira `:`,
> então `AiKit__Observability__Enabled=true` é o mesmo que `"AiKit": { "Observability": { "Enabled": true } }`.
> O script define as variáveis só naquela janela do PowerShell: nada fica gravado e o Git não vê diferença.

---

## 2. No escritório (sem Docker)

Pré-requisitos: .NET 10 SDK e [Ollama para Windows](https://ollama.com/download/windows) (sem virtualização).

```powershell
ollama pull qwen2.5:7b          # ou qwen2.5:3b, se a máquina for lenta
ollama pull nomic-embed-text
git checkout main; git pull
powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1
```

O que muda em relação a casa:
- **RAG em arquivo JSON** (`AiKit:Rag:Store = File`, no `appsettings.Escritorio.json`). A base fica em
  `samples/AiKit.Sample.Api/data/` (fora do Git) e é recriada sozinha a partir de `docs/` se estiver vazia.
- **Agentes em memória:** propostas e atividade somem ao fechar. Com uma instância só, isso basta.
- **Sem telemetria:** o Studio mostra os números da própria instância; Grafana e Jaeger ficam para casa.

**Se der erro:**

| Sintoma | Causa provável | Saída |
|---|---|---|
| `O Ollama não respondeu` | Ollama fechado | Abra o ícone perto do relógio ou rode `ollama serve` |
| `503 Servidor de IA indisponível` | Modelo não baixado | `ollama pull qwen2.5:7b` |
| Respostas do RAG estranhas depois de trocar o modelo de embeddings | Base indexada com outro modelo | Apague `samples/AiKit.Sample.Api/data/` e rode de novo |
| `docker` existe mas o script diz "indisponível" | Docker Desktop instalado, mas sem Hyper-V/WSL | Normal no escritório; o script segue sem ele |

---

## 3. Em casa (com Docker)

Pré-requisitos: .NET 10 SDK, Ollama nativo e Docker Desktop.

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1               # obs + banco
powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -Com obs      # só telemetria
powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -SemDocker    # ensaio do escritório
```

Grafana em `http://localhost:3000`, Jaeger em `http://localhost:16686`, Prometheus em `http://localhost:9090`.

**Antes de levar uma mudança para o escritório**, rode com `-SemDocker` em casa. Se funcionar assim, funciona lá.

### Docker Compose e profiles (o que é e por que usamos)

O **Docker Compose** descreve vários containers num arquivo YAML e sobe todos com um comando. Um **profile** é uma
etiqueta num serviço: o serviço só sobe quando o profile é pedido. Assim um único `docker-compose.yml` guarda todas as
tecnologias do laboratório sem obrigar ninguém a subir tudo.

```powershell
docker compose up -d                       # serviços sem profile: só o PostgreSQL/pgvector
docker compose --profile ollama up -d      # + Ollama em container (não use junto com o Ollama nativo: mesma porta)
docker compose --profile "*" up -d         # tudo o que existir
docker compose config --services           # o que subiria agora
```

A pilha de observabilidade fica num compose separado (`deploy/observability`), porque também é testada sozinha no CI.

---

## 4. Tabela de tecnologias: como ligar e qual o fallback

Toda tecnologia nova entra **desligada por padrão**. Para ligar há sempre dois caminhos: o recurso do script
(`-Com`) ou a configuração direta (appsettings/variável). Sem a configuração, o kit usa o fallback, que roda sem Docker.

| Tecnologia | Recurso (`-Com`) | Configuração que liga | Fallback (escritório) | Rodada |
|---|---|---|---|---|
| OpenTelemetry → Jaeger, Prometheus, Grafana | `obs` | `AiKit:Observability:Enabled = true` | sem telemetria | ✅ pronto |
| PostgreSQL (propostas e atividade dos agentes) | `banco` | `AiKit:Agents:Postgres:ConnectionString` | memória | ✅ pronto |
| pgvector (base vetorial do RAG) | — (perfil `casa`) | `AiKit:Rag:Store = Postgres` | arquivo JSON | ✅ pronto |
| Ollama em container | — (profile `ollama`) | `AiKit:Chat:Endpoint` | Ollama nativo | ✅ pronto |
| Redis (chaves do Data Protection, cache de respostas, `IDistributedCache`) | `redis` | `AiKit:Redis:ConnectionString` | chaves e cache na própria instância (memória/arquivo) | ✅ R1 |
| Kubernetes (kind) + Helm | — (`scripts\kind.ps1`) | chart `deploy/helm/aikit` | uma instância com `dotnet run` | ✅ R1 |
| RabbitMQ (fila de indexação) + worker separado | `fila` (liga `banco` junto) | `AiKit:Ingest:RabbitMQ:ConnectionString` | fila em memória (`Channel<T>`) e a própria API indexa | ✅ R2 |
| LocalStack + Terraform (SQS, SNS, CloudWatch, IAM) + worker | `aws` (liga `banco` junto) | `AiKit:Ingest:Sqs:QueueUrl` ou `QueueName` | fila em memória; `terraform fmt/validate` rodam sem Docker | ✅ R3 |
| Memória de longo prazo do agente | — (não precisa de Docker) | `AiKit:Agents:Memory:Enabled` + `Store` (`Memoria`/`Arquivo`; PostgreSQL com `AddAiKitAgentsPostgres`) | arquivo JSON em `data/` | ✅ R4 |
| Microsoft Agent Framework: fluxos duráveis (checkpoint e retomada) | — (não precisa de Docker) | `AiKit:Agents:Flows:Enabled` | checkpoints em `data/aikit-fluxos` (é o próprio modo) | ✅ R4 |
| GraphRAG: grafo do sistema (`AiKit.Graph`) | — (não precisa de Docker) | `AiKit:Graph:Enabled` + `Sources` (`Store`: `Memoria`/`Arquivo`) | grafo em memória (montado dos fontes) ou arquivo JSON | ✅ R5 |
| Neo4j (`AiKit.Graph.Neo4j`) | `grafo` | `AiKit:Graph:Neo4j:Uri` (+ `User`, `Password`) | grafo em memória ou arquivo JSON | ✅ R5 |
| Cota de tokens por usuário | — (não precisa de Docker) | `AiKit:Security:TokenBudget:Enabled` + `MaxTokens`, `WindowMinutes` | contagem em memória; com Redis, comum às réplicas | ✅ R10 |
| LangFuse (traces vistos como uso de LLM) | `langfuse` (liga `obs` junto) | exportador no coletor (`deploy/observability/langfuse.env`); o sistema não muda | só OpenTelemetry | ✅ R6 |
| Alertas de qualidade (nota do eval, aprovação, 👎, p95) | `obs` | `AiKit:Studio:EvalResultsFolder` + `Observability:Enabled` | aba Evals do Studio e nota mínima no CI | ✅ R6 |
| gRPC (assistente e ferramentas para outros sistemas) | — (não precisa de Docker; perfil `grpc`) | `AiKit:Grpc:Enabled` + `Keys` (porta 5281) | widget e MCP (é igual nos dois ambientes) | ✅ R7 |
| Contrato OpenAPI (`/openapi.json`, `/swagger`) | — (não precisa de Docker; os perfis `escritorio` e `casa` já ligam) | `AiKit:OpenApi:Enabled` (+ `Policy` para abrir fora da máquina) | sem contrato publicado; a cópia fica em `docs/openapi.json` | ✅ R11 |
| Whisper (áudio e vídeo → RAG) | — (não precisa de Docker; modelo com `scripts\whisper.ps1`) | `AiKit:Rag:Whisper:ModelPath` | áudio e vídeo são ignorados; no Windows não precisa de ffmpeg | ✅ R8 |
| Revisor de código (PR) | — (roda no GitHub Actions; na mão, só com o Ollama) | etiqueta `revisar-ia` no PR | sem a etiqueta, nada roda | ✅ R9 |

O plano completo de cada rodada está em [ROTEIRO.md](ROTEIRO.md).

---

## 5. Trocando de máquina (casa ↔ escritório)

1. Trabalho sempre numa branch e num PR (nunca direto na `main`).
2. Depois do merge, nas duas máquinas: `git checkout main; git pull`.
3. Ajustes **só seus** (ex.: o modelo do escritório) não vão para o arquivo versionado. O script já escolhe o
   modelo que a máquina tem (ou use `-Modelo`). Rodando `dotnet run` direto, use variável de ambiente na janela:
   `$env:AiKit__Chat__Model = "qwen2.5:7b"`. Se você mudou um `appsettings` só para testar, desfaça antes do `git pull`
   com `git restore <arquivo>`.

---

## 6. Kubernetes no notebook (kind + Helm)

Só em casa: o kind roda o Kubernetes **dentro do Docker**. No escritório o kit continua com uma instância (`aikit.ps1`).

```powershell
winget install Kubernetes.kind
winget install Helm.Helm                                       # kubectl já vem com o Docker Desktop
powershell -ExecutionPolicy Bypass -File .\scripts\kind.ps1    # 2 réplicas + Redis
```

| Opção | O que faz |
|---|---|
| `-Replicas 3` | Quantas cópias do exemplo |
| `-SemRedis` | Sem Redis: para ver o problema (o token de uma réplica é recusado na outra) |
| `-ComPostgres` | Liga o PostgreSQL do laboratório (propostas dos agentes entre réplicas) |
| `-SoVerificar` | Confere as ferramentas e mostra o plano |
| `-Remover` | Apaga o cluster |

A tela fica em `http://localhost:8080`, balanceada entre as réplicas. O agente e o Studio só abrem "na própria máquina"
(proteção do kit sem política de acesso), então use `kubectl --context kind-aikit port-forward deploy/aikit 5280:8080`.

### Os conceitos, na ordem em que aparecem

| Conceito | O que é | Onde está no AiKit |
|---|---|---|
| **Container / imagem** | O app e tudo de que ele precisa, empacotado e imutável | `samples/AiKit.Sample.Api/Dockerfile` |
| **Cluster / nó** | Máquinas (aqui, um container do kind) onde o Kubernetes roda os pods | `deploy/kind/cluster.yaml` |
| **Pod** | Um ou mais containers rodando juntos; a menor unidade do Kubernetes | cada réplica do exemplo |
| **Deployment** | "Quero N pods iguais desta imagem": recria os que caem e troca versão aos poucos | `templates/deployment.yaml` |
| **Service** | Endereço fixo na frente dos pods, distribuindo as requisições | `templates/service.yaml` (NodePort 30080 → `localhost:8080`) |
| **Sondas** | `startup` (subiu?), `readiness` (pode receber tráfego?), `liveness` (travou? reinicia) | `/health` |
| **PodDisruptionBudget** | Manutenção do nó nunca derruba todas as réplicas de uma vez | `templates/pdb.yaml` |
| **Secret** | Valor sensível (connection string) entregue como variável, fora da imagem e do Git | `existingSecret` / `postgres.yaml` |
| **Helm chart** | Os YAMLs como templates, com `values.yaml` por ambiente; `helm upgrade --install` instala ou atualiza | `deploy/helm/aikit` |

**Experimentos para aprender:**
1. `kubectl --context kind-aikit delete pod <nome>`: o Deployment sobe outro sozinho, e a tela não cai (há outra réplica).
2. `.\scripts\kind.ps1 -SemRedis` e depois sem a opção: veja o mesmo teste do CI (`.github/scripts/token-entre-replicas.sh`)
   falhar e passar.
3. `kubectl --context kind-aikit logs -l app.kubernetes.io/component=app --prefix -f`: os pedidos se alternando entre os pods.
4. Rode de novo o `kind.ps1` depois de mudar o código: imagem com tag nova, troca sem derrubar (`maxUnavailable: 0`).

---

## 7. Fila de indexação (RabbitMQ + worker)

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -Com fila      # liga banco junto; abre o worker em outra janela
```

O que o `-Com fila` faz:
1. Sobe o RabbitMQ (profile `fila`) e o PostgreSQL/pgvector.
2. Troca o RAG do exemplo para **pgvector** (`AiKit__Rag__Store=Postgres`): API e worker precisam ver a **mesma** base.
   Em arquivo JSON, cada processo teria a sua cópia, e a API nunca veria o que o worker indexou.
3. Diz à API para só publicar (`AiKit__Ingest__RunWorker=false`) e abre o `tools/AiKit.Worker` numa janela própria.

Teste (PowerShell, para o acento ir em UTF-8):
```powershell
Invoke-RestMethod -Method Post http://localhost:5280/api/rag/ingest/fila -ContentType "application/json; charset=utf-8" `
  -Body '{"source":"teste.md","text":"# Teste\n\nHorário de atendimento: 7h às 19h."}'
Invoke-RestMethod -Method Post http://localhost:5280/api/rag/ingest/pasta      # um pedido por arquivo de docs/
Invoke-RestMethod http://localhost:5280/api/rag/sources                       # a fonte aparece quando o worker termina
```

**Experimentos para aprender:**
1. **Worker fora:** feche a janela do worker, mande pedidos (a API continua respondendo 202) e veja-os parados no painel
   (`http://localhost:15672`, fila `aikit.ingestao`). Abra o worker de novo (`dotnet run --project tools\AiKit.Worker`
   nesta mesma janela do script, para herdar as variáveis): ele processa tudo.
2. **Dois workers:** abra outro worker e mande `/api/rag/ingest/pasta`: os pedidos se dividem entre eles (veja os logs).
3. **Repetição e DLQ:** pare o Ollama, mande um pedido e veja-o passar por `aikit.ingestao.espera` (volta a cada 10 s) e,
   na 3ª falha, ir para `aikit.ingestao.erros`. Ligue o Ollama e reenvie.

No escritório, os mesmos endpoints funcionam com a fila em memória: `GET /api/rag/fila` mostra pendentes e erros.

| Conceito | O que é |
|---|---|
| **Produtor / consumidor** | Quem publica (API) e quem processa (worker), sem um esperar o outro |
| **Fila durável / mensagem persistente** | A fila e a mensagem sobrevivem ao reinício do RabbitMQ |
| **Publisher confirm** | O RabbitMQ confirma que guardou; só então a API responde 202 |
| **Ack manual** | O worker avisa "terminei"; sem isso, a mensagem volta para a fila |
| **Prefetch** | Quantas mensagens sem ack um worker pode ter; com 1, a fila se divide pelo ritmo de cada worker |
| **TTL + dead-letter** | Mensagem que vence numa fila é mandada para outra: usamos para "esperar e tentar de novo" |
| **DLQ** (fila de erros) | Onde fica o que não deu certo, para alguém olhar, sem travar a fila principal |
| **Idempotência** | Processar duas vezes dá o mesmo resultado; necessário porque a entrega é "pelo menos uma vez" |
| **Claim check** | A mensagem leva só o caminho do arquivo; o arquivo fica numa pasta que os dois enxergam |

---

## 8. Terraform + LocalStack (filas SQS)

**Terraform** descreve a infraestrutura em arquivos `.tf` ("infraestrutura como código"). Em vez de clicar no console
da AWS, você escreve o que quer, o Terraform compara com o que existe e faz só a diferença. **LocalStack** imita a AWS
dentro do Docker: dá para treinar sem conta e sem custo.

```powershell
winget install Hashicorp.Terraform                                        # uma vez (escritório também: não precisa de Docker)
powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -Com aws     # casa: LocalStack + apply + API e worker no SQS
```

> **Aviso sobre o LocalStack (2026):** desde a versão 2026.03 o LocalStack exige conta e token (o plano Hobby é grátis,
> mas não inclui CI). O laboratório fixa a **4.14.0**, a última que roda sem token. Com a sua conta:
> `$env:LOCALSTACK_IMAGE="localstack/localstack:latest"; $env:LOCALSTACK_AUTH_TOKEN="<token>"` antes do script.
> No CI, os testes do código SQS usam o **ElasticMQ** (SQS compatível, livre), e o Terraform é testado na 4.14.0.

### O que o `infra/terraform` cria

| Arquivo | Recursos | Por quê |
|---|---|---|
| `sqs.tf` | `aikit-ingestao` e `aikit-ingestao-erros` | Fila com long polling, cifrada, e fila de erros ligada pela **redrive policy** |
| `alertas.tf` | Alarme do CloudWatch + tópico SNS (+ e-mail opcional) | Pedido na fila de erros vira alerta |
| `iam.tf` | Políticas `publicar` (API) e `consumir` (worker) | **Menor privilégio**: a API não apaga mensagens; o worker não publica pedidos |
| `outputs.tf` | `fila_url`, `variaveis_aikit`… | O que a API e o worker precisam saber |

### RabbitMQ × SQS: o mesmo contrato, mecânicas diferentes

| | RabbitMQ (`-Com fila`) | SQS (`-Com aws`) |
|---|---|---|
| Confirmar | `ack` | **apagar** a mensagem |
| Enquanto processa | Mensagem "sem ack" no canal | Mensagem **invisível** (visibility timeout) |
| Repetir | Fila `.espera` com TTL + dead-letter | Não apagar e mudar a invisibilidade para a espera |
| Tentativa atual | Contada pelo kit (no corpo) | `ApproximateReceiveCount` (o SQS conta) |
| Ir para os erros | O kit publica na `.erros` | **O próprio SQS** move (redrive policy, `max_tentativas`) |
| Quem cria as filas | O código (declare idempotente) | **O Terraform** (o código só usa) |
| Quem opera | Você (container, disco, atualização) | A AWS (serviço gerenciado; paga por uso) |

### Os conceitos do Terraform, na ordem em que aparecem

| Conceito | O que é | Onde |
|---|---|---|
| **Provider** | Plugin que sabe falar com uma nuvem (aqui, `hashicorp/aws`) | `versions.tf`, `providers.tf` |
| **Resource** | Algo que o Terraform cria e cuida (fila, tópico, política) | `sqs.tf`, `alertas.tf`, `iam.tf` |
| **Data source** | Algo que o Terraform só lê ou calcula (o JSON da política IAM) | `iam.tf` |
| **Variable / output** | Entradas (com validação) e saídas do módulo | `variables.tf`, `outputs.tf` |
| **State** | O que o Terraform sabe que criou (`terraform.tfstate`, fora do Git). Em equipe: remoto e com trava | `versions.tf` (exemplo de backend S3) |
| **Lock file** | Versão exata do provider (`.terraform.lock.hcl`, no Git): todo mundo usa a mesma | `infra/terraform` |
| **plan / apply / destroy** | Mostrar a diferença / aplicar / apagar tudo | `terraform.yml`, `aikit.ps1` |
| **Idempotência** | Aplicar de novo sem mudar nada não altera nada (o CI confere) | `terraform.yml` |
| **Drift** | Alguém mudou na mão: o próximo `plan` mostra a diferença | experimento 3 |

**O CI (`terraform.yml`)** trata o Terraform como código: `fmt` (formatação), `validate`, **tflint** (boas práticas),
**checkov** (segurança: cifragem, IAM amplo demais…) e um `apply` → conferir → `plan` sem mudanças → `destroy` no LocalStack.

**Experimentos para aprender:**
1. `terraform -chdir=infra/terraform plan -var max_tentativas=5`: veja o plano mudar só a redrive policy, e aplique.
2. Pare o Ollama, mande um pedido e acompanhe: `aws --endpoint-url http://localhost:4566 sqs get-queue-attributes
   --queue-url <fila_url> --attribute-names All` (mensagens invisíveis, recebimentos) até ele cair na fila de erros.
3. **Drift:** mude a fila na mão (`aws --endpoint-url http://localhost:4566 sqs set-queue-attributes ... VisibilityTimeout=10`)
   e rode `terraform plan`: o Terraform mostra que vai desfazer a mudança manual.
4. **Custo zero de verdade:** com `localstack=false` e credenciais reais, o mesmo código cria na AWS. SQS tem 1 milhão de
   chamadas grátis por mês; ainda assim, sempre `terraform destroy` no fim e nunca dado real de paciente.

**Ficou de fora (de propósito):** Amazon Bedrock como provedor de modelo. Tem custo por token e exige aprovação formal
para dado de saúde; entra quando houver um caso real, pelo `AiProviderFactory`.

---

## 9. Memória de longo prazo e fluxos duráveis (R4)

Os dois funcionam **igual em casa e no escritório**: nenhum precisa de Docker. No kit vêm desligados; o exemplo liga
no `appsettings.json` (arquivos em `samples/AiKit.Sample.Api/data/`, fora do Git).

### Memória de longo prazo (`AiKit:Agents:Memory`)

O histórico da conversa é a **memória curta** (some quando a conversa acaba). A **memória longa** guarda, entre
conversas, o que o operador pediu: "lembre que minha unidade é a UBS Exemplo Norte I". No dia seguinte, "agende na
minha unidade" funciona.

| Regra | Por quê |
|---|---|
| Só grava com "lembre que …" (reconhecido pelo código, sem modelo) | Se a IA escrevesse na memória, um texto vindo de uma consulta poderia "plantar" uma instrução que dura para sempre |
| Recusa CPF, CNS, telefone, e-mail, CEP | É para preferências e fatos de trabalho, nunca para dado de paciente |
| Vence em 90 dias; no máximo 20 por operador | Prazo (LGPD) e instruções curtas para o modelo |
| Cada operador vê e apaga a sua (painel "Memória", "esqueça tudo", `DELETE /aikit/agente/memoria`) | Direito ao esquecimento |
| Entra nas instruções marcada como **informação do operador, não regra** | O modelo usa, mas não obedece a ela como se fosse instrução do sistema |

**Medido no eval** (`tools/AiKit.Eval`, casos `mem-*`, qwen2.5:7b): com memória, 4/4 acertos; com `--sem-memoria`, os
dois casos em que a unidade só existe na memória viram "pergunta". Sem memória vetorial de propósito: são poucas
lembranças por operador, e todas cabem nas instruções.

### Fluxos duráveis (`AiKit.Agents.Framework`, Microsoft Agent Framework)

A aprovação do R0–R3 é de **um passo** (o agente propõe, você aprova, executa). Um **fluxo** tem várias etapas e várias
pausas, e pode esperar horas, inclusive com o sistema reiniciando no meio.

| Conceito do Agent Framework | No AiKit |
|---|---|
| **Workflow** (grafo de executores ligados por *edges*) | `AgentFlow`: etapas em sequência |
| **Executor** (um passo que recebe e envia mensagens) | cada `.Step(...)` |
| **RequestPort** (o workflow para e pede algo de fora) | cada `.Approval(...)`: o pedido de aprovação |
| **Checkpoint** (estado gravado ao fim de cada *superstep*) | JSON em `data/aikit-fluxos/<fluxo>/checkpoints` |
| **Resume** (retomar de um checkpoint) | ao aprovar: retoma do último checkpoint e segue até a próxima pausa |

Experimente (exemplo, `/fluxos.html`): inicie "retorno com aviso", **pare o exemplo (Ctrl+C)**, suba de novo e aprove.
Ele continua de onde parou. Cada pausa vale uma vez e só para quem iniciou; vence em 24 h (fluxo cancelado, dados
apagados); ao terminar, a pasta do fluxo é apagada. Os checkpoints ficam no disco local: com várias réplicas, só com
disco compartilhado (no Kubernetes do laboratório, cada pod tem o seu).

**Ficou de fora (de propósito):** A2A (agente conversando com agente de outro sistema). Entra quando houver dois sistemas
reais para conversar; hoje o MCP já cobre "outro programa usa as ferramentas do kit".

## 10. GraphRAG: "se eu mudar X, o que quebra?" (R5)

**RAG comum** acha *trechos de texto* parecidos com a pergunta. Ele não responde bem a "o que quebra se eu mudar a coluna
`data_nascimento`?": a resposta não está escrita em nenhum documento, está espalhada no banco, no código e nas telas.
**GraphRAG** guarda o sistema como um **grafo**: itens (nós) ligados por dependências (arestas). Aí a pergunta vira um
percurso: quem depende da coluna, quem depende de quem depende, e assim por diante.

| Do quê | Vira | Como |
|---|---|---|
| DDL SQL (PostgreSQL e SQL Server) | tabelas, colunas, chaves estrangeiras, CHECK (regra), views, procedimentos, gatilhos | leitor tolerante de DDL (aspas, colchetes, `GO`, `$$`) |
| C# | classes, propriedades, métodos, SQL dentro de strings, telas (controllers, rotas `MapGet`…), regras (`[Required]`, `RuleFor`) e mensagens de erro | **Roslyn**: árvore de sintaxe + modelo semântico |
| Razor (`.cshtml`, `.razor`) | telas e o que elas exibem (`@model`, `asp-for`, `@bind`) | leitura das diretivas |
| JSON manual | o que o código não mostra (painel de BI, planilha, sistema externo) | declarado à mão |

**Quem decide é o código.** A IA só escolhe a ferramenta (`analisar_impacto` ou `relacoes_do_item`) e o texto do item. O
percurso no grafo é determinístico: o mesmo grafo dá sempre a mesma resposta, com o caminho de cada item até o alvo. Nome
ambíguo ("coluna unidade_id" existe em duas tabelas) vira uma pergunta com as opções; item que não existe vira "não
achei". Nada de "o mais parecido".

**Roslyn** é o compilador do C# como biblioteca. A **árvore de sintaxe** é o código como árvore (classe → método →
chamada). O **modelo semântico** diz a quem cada nome se refere (`f.DataNascimento` é a propriedade da classe `Ficha`).
Aqui ele é montado só com o código lido, sem as DLLs do sistema: o que vem de fora (EF Core, ASP.NET) não resolve, e aí
vale um plano B pelo nome, só quando o nome é único (melhor faltar uma relação do que inventar).

| Store | Quando | Modo |
|---|---|---|
| `Memoria` (padrão) | o servidor tem o código-fonte (laboratório, máquina do desenvolvedor) | monta dos `Sources` a cada início |
| `Arquivo` | produção sem código-fonte no servidor | o grafo é montado fora (`aikit-eval --grafo … --salvar-grafo grafo.json`) e o sistema só lê o JSON |
| Neo4j (`-Com grafo`) | explorar o grafo visualmente, grafos grandes, vários sistemas no mesmo banco | `AddAiKitGraphNeo4j`; consultas em Cypher com parâmetros |

**Neo4j** é o banco de grafos mais usado; a linguagem dele é o **Cypher**, que desenha o padrão que você procura:
`(tela)-[:DEPENDE]->(coluna)`. No navegador do Neo4j (`http://localhost:7474`), experimente:

```cypher
MATCH p = (d:AiKitNo)-[:DEPENDE*1..4]->(:AiKitNo {id: 'coluna:ficha.data_nascimento'}) RETURN p
```

As consultas do AiKit (impacto, relações) são as **mesmas** em memória e no Neo4j: o store só responde "quem depende
destes itens", um nível por vez. O CI confere que os dois dão o mesmo resultado.

Experimente (exemplo, `/grafo.html` ou pergunte ao agente "se eu mudar a coluna ficha.data_nascimento, o que quebra?"):
o sistema fictício fica em `samples/AiKit.Sample.Api/grafo` (banco, código, tela e JSON manual).

**Medido:** eval do grafo sem IA (`--grafo`, no CI com mínimo de 85%): 17 casos, 100%, sem falso alarme; escolha da
ferramenta com qwen2.5:7b (`exemplos/ferramentas/grafo.json`): 13/14. Os casos foram escritos junto com os extratores:
o teste de verdade é rodar no grafo de um sistema real e conferir com quem conhece o sistema.

**Limites conhecidos:** o schema do banco é ignorado (`dbo.ficha` = `ficha`); SQL montado em tempo de execução (texto
vindo de variável) não aparece; em T-SQL com `BEGIN…END`, separe os lotes com `GO`; Angular/React não são lidos (use o
JSON manual).