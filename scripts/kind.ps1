<#
.SYNOPSIS
  Laboratório de Kubernetes do AiKit: cluster kind no Docker, imagem do exemplo e o chart Helm com 2 réplicas + Redis.

.DESCRIPTION
  Só na máquina com Docker (casa). No escritório use scripts\aikit.ps1: uma instância, sem Kubernetes.
  1. Confere Docker, kind, kubectl e helm (mostra como instalar o que faltar).
  2. Cria o cluster "aikit" (deploy/kind/cluster.yaml) se ainda não existir.
  3. Constrói a imagem do exemplo com uma tag nova e carrega no cluster (o kind não enxerga as imagens do Docker local).
  4. Instala/atualiza o chart deploy/helm/aikit e espera as réplicas ficarem prontas.
  Tudo vai no contexto "kind-aikit": não mexe em outros clusters do seu kubectl.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\kind.ps1
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\kind.ps1 -SemRedis       # ver o problema: token de uma réplica falha na outra
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\kind.ps1 -ComPostgres -Replicas 3
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\kind.ps1 -Remover
#>
param(
    # Quantas réplicas do exemplo.
    [int]$Replicas = 2,
    # Sem o Redis do laboratório: cada réplica com as próprias chaves (para ver o problema que o Redis resolve).
    [switch]$SemRedis,
    # Liga também o PostgreSQL do laboratório (propostas dos agentes entre réplicas).
    [switch]$ComPostgres,
    # Apaga o cluster e sai.
    [switch]$Remover,
    # Só confere as ferramentas e mostra o que faria.
    [switch]$SoVerificar
)

$ErrorActionPreference = "Continue"
$raiz = Split-Path -Parent $PSScriptRoot
$cluster = "aikit"
$contexto = "kind-$cluster"

function Titulo([string]$t) { Write-Host ""; Write-Host "== $t" -ForegroundColor Cyan }
function Ok([string]$t) { Write-Host "  [ok] $t" -ForegroundColor Green }
function Aviso([string]$t) { Write-Host "  [!]  $t" -ForegroundColor Yellow }
function Erro([string]$t) { Write-Host "  [x]  $t" -ForegroundColor Red }

# ── 1. Ferramentas ──
Titulo "Ferramentas"
$faltando = @()
$null = & docker info --format "{{.ServerVersion}}" 2>$null
if ($LASTEXITCODE -eq 0) { Ok "Docker funcionando." } else {
    Erro "Docker indisponível. O Kubernetes local (kind) roda DENTRO do Docker: só na máquina de casa."
    exit 1
}
$instalar = [ordered]@{ kind = "Kubernetes.kind"; kubectl = "Kubernetes.kubectl"; helm = "Helm.Helm" }
foreach ($f in $instalar.Keys) {
    if (Get-Command $f -ErrorAction SilentlyContinue) { Ok "$f encontrado." }
    else { Aviso "$f não encontrado. Instale: winget install $($instalar[$f])"; $faltando += $f }
}
if ($faltando.Count -gt 0) {
    Erro "Instale o que falta (e abra um PowerShell novo para o PATH valer)."
    exit 1
}

$existe = @(& kind get clusters 2>$null) -contains $cluster

if ($Remover) {
    Titulo "Removendo o cluster"
    if ($existe) { & kind delete cluster --name $cluster; Ok "Cluster '$cluster' apagado." } else { Aviso "Cluster '$cluster' não existe." }
    exit 0
}

$redis = -not $SemRedis
$tag = "local-" + (Get-Date -Format "yyyyMMddHHmmss")
Titulo "Plano"
Write-Host "  Cluster:   $cluster ($(if ($existe) { 'já existe' } else { 'será criado' }))"
Write-Host "  Imagem:    aikit-exemplo:$tag"
Write-Host "  Réplicas:  $Replicas   Redis: $redis   PostgreSQL: $([bool]$ComPostgres)"
if ($SoVerificar) { Ok "Só verificação (-SoVerificar): nada foi feito."; exit 0 }

# ── 2. Cluster ──
if (-not $existe) {
    Titulo "Criando o cluster (1 a 2 minutos na primeira vez)"
    & kind create cluster --config (Join-Path $raiz "deploy\kind\cluster.yaml")
    if ($LASTEXITCODE -ne 0) { Erro "Não consegui criar o cluster. A porta 8080 está livre?"; exit 1 }
}

# ── 3. Imagem ──
Titulo "Imagem do exemplo"
Set-Location $raiz
& docker build -f samples\AiKit.Sample.Api\Dockerfile -t "aikit-exemplo:$tag" .
if ($LASTEXITCODE -ne 0) { Erro "Falhou o docker build."; exit 1 }
& kind load docker-image "aikit-exemplo:$tag" --name $cluster
if ($LASTEXITCODE -ne 0) { Erro "Falhou o kind load."; exit 1 }
Ok "Imagem carregada no cluster."

# ── 4. Helm ──
Titulo "Instalando o chart (helm upgrade --install)"
& helm upgrade --install aikit (Join-Path $raiz "deploy\helm\aikit") --kube-context $contexto `
    --set "image.tag=$tag" --set "replicaCount=$Replicas" `
    --set "redis.enabled=$($redis.ToString().ToLowerInvariant())" --set "postgres.enabled=$(([bool]$ComPostgres).ToString().ToLowerInvariant())" `
    --wait --timeout 5m
if ($LASTEXITCODE -ne 0) {
    Erro "As réplicas não ficaram prontas. Veja: kubectl --context $contexto get pods; kubectl --context $contexto describe pod <nome>"
    exit 1
}

Titulo "Pronto"
& kubectl --context $contexto get pods -o wide
Write-Host ""
Write-Host "  Tela (balanceada entre as réplicas): http://localhost:8080"
Write-Host "  Agente/Studio (só 'na própria máquina'): kubectl --context $contexto port-forward deploy/aikit 5280:8080"
Write-Host "  Logs de todas as réplicas:  kubectl --context $contexto logs -l app.kubernetes.io/component=app --prefix -f"
Write-Host "  Derrubar uma réplica:       kubectl --context $contexto delete pod <nome>   (o Kubernetes sobe outra)"
Write-Host "  Apagar tudo:                .\scripts\kind.ps1 -Remover"
