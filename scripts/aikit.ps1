<#
.SYNOPSIS
  Sobe o exemplo do AiKit NESTA máquina, com ou sem Docker. Um comando só, no escritório ou em casa.

.DESCRIPTION
  1. Confere o Ollama e escolhe o modelo que esta máquina TEM (qwen2.5:7b, senão qwen2.5:3b). Se faltar, oferece baixar.
  2. Docker funcionando? Liga os RECURSOS OPCIONAIS pedidos em -Com (padrão: obs,banco). Cada recurso sobe seus
     containers (um "profile" do Docker Compose) e define as variáveis de ambiente que ligam a tecnologia no AiKit.
     Sem Docker (ex.: bloqueio de TI), nenhum recurso liga e o kit usa o fallback de cada um (memória ou arquivo).
  3. Roda o exemplo em http://localhost:5280.
  Nada é gravado no appsettings: tudo vai por variável de ambiente, só nesta janela do PowerShell.
  Tabela completa (tecnologia → como ligar → fallback): docs/AMBIENTES.md.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -Com obs
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -Recursos
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -SemDocker
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -Parar
#>
param(
    # Modelo de chat. Vazio: o melhor que esta máquina já tem (qwen2.5:7b, depois qwen2.5:3b).
    [string]$Modelo = "",
    # Modelo de embeddings (roteador e busca). Precisa ser o mesmo que indexou a base local.
    [string]$Embeddings = "nomic-embed-text",
    # Recursos opcionais a ligar (precisam de Docker), separados por vírgula. Ex.: -Com obs  |  -Com obs,banco
    # Vazio: o padrão (obs,banco). "nenhum": Docker disponível, mas não liga nada. Lista: -Recursos.
    [string[]]$Com = @(),
    # Não usar Docker mesmo que esteja disponível (igual ao escritório).
    [switch]$SemDocker,
    # Derruba os containers do AiKit e sai.
    [switch]$Parar,
    # Só confere a máquina e mostra o que faria (não sobe nada).
    [switch]$SoVerificar,
    # Lista os recursos opcionais (o que cada um faz, o que liga e o fallback) e sai.
    [switch]$Recursos
)

$ErrorActionPreference = "Continue"
$raiz = Split-Path -Parent $PSScriptRoot
$obs = Join-Path $raiz "deploy\observability\docker-compose.yml"
$infra = Join-Path $raiz "docker-compose.yml"
$ollama = "http://localhost:11434"

function Titulo([string]$t) { Write-Host ""; Write-Host "== $t" -ForegroundColor Cyan }
function Ok([string]$t) { Write-Host "  [ok] $t" -ForegroundColor Green }
function Aviso([string]$t) { Write-Host "  [!]  $t" -ForegroundColor Yellow }
function Erro([string]$t) { Write-Host "  [x]  $t" -ForegroundColor Red }

# Abre o worker de indexação (tools/AiKit.Worker) numa janela própria; ele herda as variáveis desta janela.
$abrirWorker = {
    $cmd = "`$host.UI.RawUI.WindowTitle = 'AiKit Worker'; dotnet run --project '" + (Join-Path $raiz "tools\AiKit.Worker") + "'"
    Start-Process powershell -ArgumentList "-NoExit", "-Command", $cmd | Out-Null
    Ok "Worker aberto em outra janela (feche-a para parar o worker)."
}
$terraform = Join-Path $raiz "infra\terraform"

# ── Catálogo de recursos opcionais ──
# Cada recurso: o que é, o que sobe no Docker, as variáveis que liga e o fallback sem Docker.
# Para acrescentar uma tecnologia (próximas rodadas, docs/ROTEIRO.md): uma entrada nova aqui + um profile no compose.
$catalogo = [ordered]@{
    obs = @{
        Nome      = "Observabilidade (OpenTelemetry → Jaeger, Prometheus, Grafana)"
        Fallback  = "sem telemetria (o kit funciona igual)"
        Subir     = { & docker compose -f $obs up -d }
        Parar     = { & docker compose -f $obs --profile "*" down }   # "*": inclui o LangFuse
        Variaveis = @{ "AiKit__Observability__Enabled" = "true" }
        Links     = @("Grafana:      http://localhost:3000", "Jaeger:       http://localhost:16686", "Prometheus:   http://localhost:9090")
    }
    langfuse = @{
        Nome      = "LangFuse (os traces vistos como uso de LLM: modelo, tokens, tempo); pede uns 4 GB de memória"
        Fallback  = "só OpenTelemetry (Jaeger, Prometheus, Grafana)"
        Requer    = @("obs")   # quem envia é o coletor, depois do filtro LGPD; o sistema não muda
        Liga      = "exportador no coletor (deploy\observability\langfuse.env)"
        Subir     = {
            & docker compose -f $obs --env-file (Join-Path $raiz "deploy\observability\langfuse.env") up -d --wait --wait-timeout 300
            if ($LASTEXITCODE -ne 0) { Aviso "O LangFuse não ficou pronto a tempo (a primeira vez baixa e cria tudo); veja: docker compose -f deploy\observability\docker-compose.yml --profile langfuse logs" }
        }
        Parar     = { }        # cai junto com o "obs"
        Variaveis = @{}
        # Laboratório: usuário criado na primeira subida, porta só em 127.0.0.1
        Links     = @("LangFuse:     http://localhost:3001 (aikit@exemplo.com / aikit-laboratorio)")
    }
    banco = @{
        Nome      = "PostgreSQL (estado compartilhado dos agentes: propostas e atividade)"
        Fallback  = "propostas e atividade em memória (somem ao fechar)"
        Subir     = {
            & docker compose -f $infra up -d --wait postgres
            if ($LASTEXITCODE -ne 0) { Aviso "O PostgreSQL não ficou pronto a tempo; veja: docker logs aikit-postgres" }
        }
        Parar     = { & docker compose -f $infra stop postgres }
        # Banco LOCAL e descartável do docker-compose.yml da raiz (mesma senha que já está lá). Nunca use em servidor.
        Variaveis = @{ "AiKit__Agents__Postgres__ConnectionString" = "Host=localhost;Port=5433;Database=aikit;Username=aikit;Password=aikit" }
        Links     = @("PostgreSQL:   localhost:5433 (agentes)")
    }
    redis = @{
        Nome      = "Redis (várias réplicas: chaves do Data Protection e cache de respostas comuns)"
        Fallback  = "chaves e cache de respostas na própria instância (memória/arquivo)"
        Subir     = {
            & docker compose -f $infra --profile redis up -d --wait redis
            if ($LASTEXITCODE -ne 0) { Aviso "O Redis não ficou pronto a tempo; veja: docker logs aikit-redis" }
        }
        Parar     = { & docker compose -f $infra --profile redis stop redis }
        # Redis LOCAL do docker-compose.yml (porta só em 127.0.0.1, sem senha). Em servidor: senha e TLS.
        Variaveis = @{ "AiKit__Redis__ConnectionString" = "localhost:6379" }
        Links     = @("Redis:        localhost:6379 (docker exec -it aikit-redis redis-cli)")
    }
    fila = @{
        Nome      = "RabbitMQ (fila de indexação) + worker separado numa janela própria"
        Fallback  = "fila em memória; a própria API indexa"
        Requer    = @("banco")   # API e worker precisam ver a mesma base vetorial (pgvector)
        Subir     = {
            & docker compose -f $infra --profile fila up -d --wait rabbitmq
            if ($LASTEXITCODE -ne 0) { Aviso "O RabbitMQ não ficou pronto a tempo; veja: docker logs aikit-rabbitmq" }
        }
        Parar     = { & docker compose -f $infra --profile fila stop rabbitmq }
        # Laboratório: usuário/senha do docker-compose.yml, porta só em 127.0.0.1. Em servidor: usuário próprio e TLS (amqps).
        Variaveis = @{
            "AiKit__Ingest__RabbitMQ__ConnectionString" = "amqp://aikit:aikit@localhost:5672/"
            "AiKit__Ingest__RunWorker"                  = "false"   # a API só publica; o worker consome
            "AiKit__Ingest__AllowedFolder"              = (Join-Path $raiz "samples\AiKit.Sample.Api\docs")
            "AiKit__Rag__Store"                         = "Postgres"
            "AiKit__Rag__ConnectionString"              = "Host=localhost;Port=5433;Database=aikit;Username=aikit;Password=aikit"
        }
        # Depois das variáveis: o worker herda o ambiente desta janela
        Depois    = $abrirWorker
        Links     = @("RabbitMQ:     http://localhost:15672 (aikit / aikit)", "Fila:         POST /api/rag/ingest/fila e /api/rag/ingest/pasta (resposta 202)")
    }
    aws = @{
        Nome      = "LocalStack + Terraform (filas SQS, alerta SNS, IAM) + worker separado"
        Fallback  = "fila em memória; a própria API indexa"
        Requer    = @("banco")
        Subir     = {
            if (-not (Get-Command terraform -ErrorAction SilentlyContinue)) {
                Aviso "Terraform não encontrado. Instale: winget install Hashicorp.Terraform (e abra um PowerShell novo)."
                $script:falhou = $true; return
            }
            & docker compose -f $infra --profile aws up -d --wait localstack
            if ($LASTEXITCODE -ne 0) { Aviso "O LocalStack não ficou pronto; veja: docker logs aikit-localstack"; $script:falhou = $true; return }
            # Credenciais de mentira (o LocalStack aceita qualquer uma), só nesta janela
            $env:AWS_ACCESS_KEY_ID = "test"; $env:AWS_SECRET_ACCESS_KEY = "test"; $env:AWS_REGION = "us-east-1"
            & terraform "-chdir=$terraform" init -input=false | Out-Null
            & terraform "-chdir=$terraform" apply -auto-approve -input=false -var "localstack=true" -var "alarme=false"   # CloudWatch do LocalStack 4.14.0 falha
            if ($LASTEXITCODE -ne 0) { Aviso "O terraform apply falhou (veja acima)."; $script:falhou = $true; return }
            Ok "Filas criadas pelo Terraform (terraform output, em infra\terraform, mostra os endereços)."
        }
        Parar     = { & docker compose -f $infra --profile aws stop localstack }
        Variaveis = @{
            "AWS_ACCESS_KEY_ID"                = "test"
            "AWS_SECRET_ACCESS_KEY"            = "test"
            "AWS_REGION"                       = "us-east-1"
            "AiKit__Ingest__Sqs__QueueName"    = "aikit-ingestao"
            "AiKit__Ingest__Sqs__ServiceUrl"   = "http://localhost:4566"
            "AiKit__Ingest__RunWorker"         = "false"
            "AiKit__Ingest__AllowedFolder"     = (Join-Path $raiz "samples\AiKit.Sample.Api\docs")
            "AiKit__Rag__Store"                = "Postgres"
            "AiKit__Rag__ConnectionString"     = "Host=localhost;Port=5433;Database=aikit;Username=aikit;Password=aikit"
        }
        Depois    = $abrirWorker
        Links     = @("LocalStack:   http://localhost:4566 (aws --endpoint-url http://localhost:4566 sqs list-queues)", "Fila:         POST /api/rag/ingest/fila e /api/rag/ingest/pasta (resposta 202)")
    }
    grafo = @{
        Nome      = "Neo4j (grafo do sistema para o GraphRAG: o que quebra se eu mudar X)"
        Fallback  = "grafo em memória (montado dos fontes a cada início) ou em arquivo JSON"
        Subir     = {
            & docker compose -f $infra --profile grafo up -d --wait neo4j
            if ($LASTEXITCODE -ne 0) { Aviso "O Neo4j não ficou pronto a tempo; veja: docker logs aikit-neo4j" }
        }
        Parar     = { & docker compose -f $infra --profile grafo stop neo4j }
        # Laboratório: usuário/senha do docker-compose.yml, porta só em 127.0.0.1. Em servidor: senha própria e neo4j+s:// (TLS).
        Variaveis = @{
            "AiKit__Graph__Neo4j__Uri"      = "bolt://localhost:7687"
            "AiKit__Graph__Neo4j__User"     = "neo4j"
            "AiKit__Graph__Neo4j__Password" = "aikit-lab-123"
        }
        Links     = @("Neo4j:        http://localhost:7474 (neo4j / aikit-lab-123)", "Grafo:        http://localhost:5280/grafo.html")
    }
}
$padrao = @("obs", "banco")

if ($Recursos) {
    Titulo "Recursos opcionais (precisam de Docker; sem Docker, vale o fallback)"
    foreach ($k in $catalogo.Keys) {
        $r = $catalogo[$k]
        $marca = if ($padrao -contains $k) { " (padrão)" } else { "" }
        Write-Host ("  {0,-10}{1}{2}" -f $k, $r.Nome, $marca)
        Write-Host ("  {0,-10}liga: {1}" -f "", $(if ($r.Liga) { $r.Liga } else { ($r.Variaveis.Keys | Sort-Object) -join ", " })) -ForegroundColor DarkGray
        if ($r.Requer) { Write-Host ("  {0,-10}precisa de: {1}" -f "", ($r.Requer -join ", ")) -ForegroundColor DarkGray }
        Write-Host ("  {0,-10}sem Docker: {1}" -f "", $r.Fallback) -ForegroundColor DarkGray
    }
    Write-Host ""
    Write-Host "  Uso: -Com obs,banco  |  -Com nenhum  |  -SemDocker. Detalhes: docs\AMBIENTES.md"
    exit 0
}

# "-Com obs,banco" chega como UM texto quando o script roda com -File: separa nas vírgulas.
$pedidos = @($Com | ForEach-Object { $_ -split "," } | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ -ne "" })
if ($pedidos.Count -eq 0) { $pedidos = $padrao }
elseif ($pedidos -contains "nenhum") { $pedidos = @() }
$desconhecidos = @($pedidos | Where-Object { -not $catalogo.Contains($_) })
if ($desconhecidos.Count -gt 0) {
    Erro ("Recurso desconhecido em -Com: " + ($desconhecidos -join ", ") + ". Disponíveis: " + (@($catalogo.Keys) -join ", ") + ", nenhum.")
    exit 1
}
# Dependências: um recurso pode precisar de outro (ex.: fila precisa do banco). Liga junto e avisa.
foreach ($k in @($pedidos)) {
    foreach ($r in @($catalogo[$k].Requer)) {
        if ($r -and $pedidos -notcontains $r) { $pedidos += $r; Aviso "'$k' precisa de '$r': ligado junto." }
    }
}
if ($pedidos -contains "fila" -and $pedidos -contains "aws") {
    Erro "Escolha uma fila externa: 'fila' (RabbitMQ) ou 'aws' (SQS no LocalStack), não as duas."
    exit 1
}

# Docker de pé? (comando existe E o serviço responde; no escritório o Hyper-V pode estar bloqueado)
function Test-Docker {
    if ($SemDocker) { return $false }
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { return $false }
    $null = & docker info --format "{{.ServerVersion}}" 2>$null
    return ($LASTEXITCODE -eq 0)
}

if ($Parar) {
    Titulo "Parando os containers do AiKit"
    if (Test-Docker) {
        foreach ($k in $catalogo.Keys) { & $catalogo[$k].Parar }
        Ok "Containers parados (os dados ficam guardados; para apagar: docker compose -f deploy\observability\docker-compose.yml down -v)."
    } else { Aviso "Docker indisponível: nada para parar." }
    exit 0
}

# ── 1. Ollama e modelos ──
Titulo "Ollama"
try {
    $tags = Invoke-RestMethod -Uri "$ollama/api/tags" -TimeoutSec 5
    $instalados = @($tags.models | ForEach-Object { $_.name })
    Ok ("Respondendo em $ollama. Modelos: " + ($instalados -join ", "))
} catch {
    Erro "O Ollama não respondeu em $ollama."
    Write-Host "       Abra o Ollama (ícone perto do relógio) ou rode 'ollama serve' em outra janela, e tente de novo."
    if ($SoVerificar) { exit 0 } else { exit 1 }
}

function Tem([string]$nome) {
    # "qwen2.5:7b" casa com "qwen2.5:7b"; "nomic-embed-text" casa com "nomic-embed-text:latest"
    foreach ($m in $instalados) { if ($m -eq $nome -or $m -eq "$nome`:latest") { return $true } }
    return $false
}

function Garantir([string]$nome) {
    if (Tem $nome) { Ok "$nome instalado."; return $true }
    Aviso "$nome não está instalado nesta máquina."
    if ($SoVerificar) { return $false }
    $r = Read-Host "       Baixar agora com 'ollama pull $nome'? (S/n)"
    if ($r -eq "" -or $r -match "^[sS]") {
        & ollama pull $nome
        if ($LASTEXITCODE -eq 0) { Ok "$nome baixado."; return $true }
        Erro "Não consegui baixar $nome."
    }
    return $false
}

if ($Modelo -eq "") {
    if (Tem "qwen2.5:7b") { $Modelo = "qwen2.5:7b" }
    elseif (Tem "qwen2.5:3b") { $Modelo = "qwen2.5:3b"; Aviso "Usando qwen2.5:3b (mais rápido, erra mais). Se der, baixe o 7b: ollama pull qwen2.5:7b" }
    else { $Modelo = "qwen2.5:7b" }
}
$okChat = Garantir $Modelo
$okEmb = Garantir $Embeddings
if (-not $SoVerificar -and (-not $okChat -or -not $okEmb)) {
    Erro "Sem o modelo, o agente responderia '503 Servidor de IA indisponível'. Baixe e rode de novo."
    exit 1
}

# ── 2. Docker e recursos opcionais ──
Titulo "Docker e recursos opcionais"
# Começa do zero: limpa as variáveis de TODOS os recursos (vale o fallback), depois liga só os ativos.
foreach ($k in $catalogo.Keys) {
    foreach ($v in $catalogo[$k].Variaveis.Keys) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue }
}
$comDocker = Test-Docker
$ativos = @()
if ($comDocker) {
    Ok "Docker funcionando."
    $ativos = $pedidos
    if ($ativos.Count -eq 0) { Aviso "Nenhum recurso pedido (-Com nenhum): roda como no escritório." }
} elseif ($SemDocker) {
    Aviso "Sem Docker (-SemDocker): roda como no escritório."
} else {
    Aviso "Docker indisponível nesta máquina (não instalado, parado ou bloqueado). Tudo bem: roda como no escritório."
}
$ligados = @()
foreach ($k in $catalogo.Keys) {
    $r = $catalogo[$k]
    if ($ativos -contains $k) {
        Ok ("{0,-9} ligado: {1}" -f $k, $r.Nome)
        if (-not $SoVerificar) {
            $script:falhou = $false
            & $r.Subir
            if ($script:falhou) {
                # Não subiu: fica no fallback (sem as variáveis), e o resto segue
                Aviso ("{0} não subiu: segue no fallback ({1})." -f $k, $r.Fallback)
                foreach ($v in $r.Variaveis.Keys) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue }
                continue
            }
            foreach ($v in $r.Variaveis.Keys) { Set-Item "Env:\$v" $r.Variaveis[$v] }
        }
        $ligados += $k
    } else {
        Write-Host ("  [-]  {0,-9} desligado: {1}" -f $k, $r.Fallback) -ForegroundColor DarkGray
    }
}

$env:AiKit__Chat__Model = $Modelo
$env:AiKit__Embeddings__Model = $Embeddings
$ativos = $ligados
if (-not $SoVerificar) { foreach ($k in $ativos) { if ($catalogo[$k].Depois) { & $catalogo[$k].Depois } } }

# ── 3. Resumo e execução ──
Titulo "Pronto"
Write-Host "  Modelo:       $Modelo  (embeddings: $Embeddings)"
Write-Host "  Exemplo:      http://localhost:5280  (agente: /agente.html, Studio: /aikit/studio, contrato: /swagger)"
foreach ($k in $ativos) { foreach ($l in $catalogo[$k].Links) { Write-Host "  $l" } }
if ($SoVerificar) { Write-Host ""; Ok "Só verificação (-SoVerificar): nada foi iniciado."; exit 0 }

Write-Host ""
Write-Host "  Para parar: Ctrl+C. Containers: .\scripts\aikit.ps1 -Parar" -ForegroundColor DarkGray
Set-Location $raiz
& dotnet run --project samples\AiKit.Sample.Api --launch-profile escritorio
