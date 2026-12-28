<#
.SYNOPSIS
  Baixa um modelo do Whisper (fala → texto) para o AiKit transcrever áudio e vídeo NESTA máquina, sem nuvem.

.DESCRIPTION
  Baixa uma vez, confere o SHA-256 (o arquivo é exatamente o esperado) e mostra a variável que liga o recurso.
  Depois disso, a transcrição roda sem internet: o áudio nunca sai da máquina.
  Origem: huggingface.co/ggerganov/whisper.cpp (modelos da OpenAI convertidos, licença MIT), numa revisão fixa.
  Sem acesso à internet: baixe em outra máquina e copie o arquivo.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\whisper.ps1
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\whisper.ps1 -Modelo base
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\whisper.ps1 -Listar
#>
param(
    # tiny, base, small (padrão) ou turbo. Maior = acerta mais e demora mais.
    [string]$Modelo = "small",
    # Onde guardar. Padrão: fora do repositório, para não ir parar no Git.
    [string]$Pasta = (Join-Path $env:LOCALAPPDATA "AiKit\modelos"),
    # Mostra os modelos e sai.
    [switch]$Listar
)

$ErrorActionPreference = "Stop"
$revisao = "5359861c739e955e79d9a303bcbc70fb988958b1"
$modelos = [ordered]@{
    tiny  = @{ Arquivo = "ggml-tiny.bin";                MB = 74;  Sha = "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21"; Uso = "só para testar a instalação" }
    base  = @{ Arquivo = "ggml-base.bin";                MB = 141; Sha = "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe"; Uso = "máquina fraca" }
    small = @{ Arquivo = "ggml-small.bin";               MB = 465; Sha = "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b"; Uso = "recomendado para português sem GPU" }
    turbo = @{ Arquivo = "ggml-large-v3-turbo-q5_0.bin"; MB = 547; Sha = "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2"; Uso = "o que mais acerta; lento sem GPU" }
}

if ($Listar) {
    foreach ($k in $modelos.Keys) { Write-Host ("  {0,-6} {1,4} MB  {2}" -f $k, $modelos[$k].MB, $modelos[$k].Uso) }
    exit 0
}
if (-not $modelos.Contains($Modelo)) {
    Write-Host ("  [x]  Modelo desconhecido: $Modelo. Disponíveis: " + (@($modelos.Keys) -join ", ")) -ForegroundColor Red
    exit 1
}

$m = $modelos[$Modelo]
$destino = Join-Path $Pasta $m.Arquivo
function Confere([string]$arquivo) { (Get-FileHash -Algorithm SHA256 -LiteralPath $arquivo).Hash -eq $m.Sha }

if ((Test-Path -LiteralPath $destino) -and (Confere $destino)) {
    Write-Host "  [ok] $($m.Arquivo) já está aqui e confere." -ForegroundColor Green
} else {
    New-Item -ItemType Directory -Force -Path $Pasta | Out-Null
    $parte = "$destino.parte"   # só ganha o nome final depois de conferido
    Write-Host "  Baixando $($m.Arquivo) ($($m.MB) MB)..."
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $ProgressPreference = "SilentlyContinue"   # no PowerShell 5.1, a barra de progresso deixa o download muito lento
    try {
        Invoke-WebRequest -UseBasicParsing -Uri "https://huggingface.co/ggerganov/whisper.cpp/resolve/$revisao/$($m.Arquivo)" -OutFile $parte
    } catch {
        Write-Host "  [x]  Não consegui baixar: $($_.Exception.Message)" -ForegroundColor Red
        Write-Host "       Se a rede bloqueia o site, baixe em casa e copie para $destino"
        if (Test-Path -LiteralPath $parte) { Remove-Item -LiteralPath $parte -Force }
        exit 1
    }
    if (-not (Confere $parte)) {
        Remove-Item -LiteralPath $parte -Force
        Write-Host "  [x]  O arquivo baixado não confere com o SHA-256 esperado e foi apagado. Tente de novo." -ForegroundColor Red
        exit 1
    }
    Move-Item -LiteralPath $parte -Destination $destino -Force
    Write-Host "  [ok] $($m.Arquivo) baixado e conferido." -ForegroundColor Green
}

Write-Host ""
Write-Host "  Para ligar nesta janela do PowerShell:"
Write-Host "    `$env:AiKit__Rag__Whisper__ModelPath = `"$destino`"" -ForegroundColor Cyan
