<#
.SYNOPSIS
  Sobe o exemplo do AiKit NESTA máquina, com ou sem Docker. Um comando só, no escritório ou em casa.

.DESCRIPTION
  1. Confere o Ollama e escolhe o modelo que esta máquina TEM (qwen2.5:7b, senão qwen2.5:3b). Se faltar, oferece baixar.
  2. Docker funcionando? Sobe a pilha de observabilidade (Grafana, Jaeger, Prometheus) e o PostgreSQL local, e liga a
     telemetria e o estado compartilhado dos agentes. Sem Docker (ex.: bloqueio de TI), roda do mesmo jeito, em memória.
  3. Roda o exemplo em http://localhost:5280.
  Nada é gravado no appsettings: tudo vai por variável de ambiente, só nesta janela do PowerShell.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -SemDocker
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -Modelo qwen2.5:3b
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\aikit.ps1 -Parar
#>
param(
    # Modelo de chat. Vazio: o melhor que esta máquina já tem (qwen2.5:7b, depois qwen2.5:3b).
    [string]$Modelo = "",
    # Modelo de embeddings (roteador e busca). Precisa ser o mesmo que indexou a base local.
    [string]$Embeddings = "nomic-embed-text",
    # Não usar Docker mesmo que esteja disponível.
    [switch]$SemDocker,
    # Derruba os containers do AiKit (observabilidade e PostgreSQL) e sai.
    [switch]$Parar,
    # Só confere a máquina e mostra o que faria (não sobe nada).
    [switch]$SoVerificar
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
        & docker compose -f $obs down
        & docker compose -f $infra stop postgres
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

# ── 2. Docker (opcional) ──
Titulo "Docker"
$comDocker = Test-Docker
if ($comDocker) {
    Ok "Docker funcionando: telemetria (Grafana, Jaeger) e estado dos agentes em PostgreSQL."
    if (-not $SoVerificar) {
        & docker compose -f $obs up -d
        & docker compose -f $infra up -d postgres
        Write-Host "       Esperando o PostgreSQL..." -NoNewline
        for ($i = 0; $i -lt 30; $i++) {
            $null = & docker exec aikit-postgres pg_isready -U aikit 2>$null
            if ($LASTEXITCODE -eq 0) { break }
            Start-Sleep -Seconds 1; Write-Host "." -NoNewline
        }
        Write-Host ""
        $env:AiKit__Observability__Enabled = "true"
        # Banco LOCAL e descartável do docker-compose.yml da raiz (mesma senha que já está lá). Nunca use em servidor.
        $env:AiKit__Agents__Postgres__ConnectionString = "Host=localhost;Port=5433;Database=aikit;Username=aikit;Password=aikit"
    }
} else {
    if ($SemDocker) { Aviso "Sem Docker (-SemDocker)." }
    else { Aviso "Docker indisponível nesta máquina (não instalado, parado ou bloqueado). Tudo bem: roda sem telemetria e em memória." }
    Remove-Item Env:\AiKit__Observability__Enabled -ErrorAction SilentlyContinue
    Remove-Item Env:\AiKit__Agents__Postgres__ConnectionString -ErrorAction SilentlyContinue
}

$env:AiKit__Chat__Model = $Modelo
$env:AiKit__Embeddings__Model = $Embeddings

# ── 3. Resumo e execução ──
Titulo "Pronto"
Write-Host "  Modelo:       $Modelo  (embeddings: $Embeddings)"
Write-Host "  Exemplo:      http://localhost:5280  (agente: /agente.html, Studio: /aikit/studio)"
if ($comDocker) {
    Write-Host "  Grafana:      http://localhost:3000"
    Write-Host "  Jaeger:       http://localhost:16686"
    Write-Host "  Agentes:      propostas e atividade no PostgreSQL (localhost:5433)"
} else {
    Write-Host "  Agentes:      propostas e atividade em memória (somem ao fechar)"
}
if ($SoVerificar) { Write-Host ""; Ok "Só verificação (-SoVerificar): nada foi iniciado."; exit 0 }

Write-Host ""
Write-Host "  Para parar: Ctrl+C. Containers: .\scripts\aikit.ps1 -Parar" -ForegroundColor DarkGray
Set-Location $raiz
& dotnet run --project samples\AiKit.Sample.Api --launch-profile escritorio
