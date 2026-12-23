<#
.SYNOPSIS
  Installs the local AI assets LawHive needs: Tesseract language data and Ollama models.

.EXAMPLE
  ./scripts/setup-models.ps1                       # English, best-accuracy OCR model + default Ollama models
  ./scripts/setup-models.ps1 -Languages eng,hin,fra -Quality fast
  ./scripts/setup-models.ps1 -SkipOllama
#>
param(
    [string[]] $Languages = @("eng"),
    [ValidateSet("best", "fast")] [string] $Quality = "best",
    [string[]] $OllamaModels = @("qwen2.5:3b", "nomic-embed-text", "qwen2.5vl:7b"),
    [switch] $SkipOllama
)

$ErrorActionPreference = "Stop"
# Windows PowerShell 5.1: GitHub needs TLS 1.2, and the progress bar slows Invoke-WebRequest drastically.
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$ProgressPreference = "SilentlyContinue"
$root = Split-Path -Parent $PSScriptRoot
$tessdata = Join-Path $root "src/Services/LawHive.Extraction.Api/tessdata"
New-Item -ItemType Directory -Force $tessdata | Out-Null

# tessdata_best = LSTM float models (most accurate, best for degraded/historic scans); tessdata_fast = int8, ~3x faster.
$repo = "https://github.com/tesseract-ocr/tessdata_$Quality/raw/main"
foreach ($lang in $Languages) {
    $target = Join-Path $tessdata "$lang.traineddata"
    if (Test-Path $target) { Write-Host "[ok] $lang.traineddata already present"; continue }
    Write-Host "[download] Downloading $lang.traineddata ($Quality) from $repo ..."
    Invoke-WebRequest -Uri "$repo/$lang.traineddata" -OutFile $target -UseBasicParsing
    Write-Host ("[ok] {0} ({1:N1} MB)" -f $target, ((Get-Item $target).Length / 1MB))
}
if ($Languages.Count -gt 1) {
    Write-Host "Set Extraction:Languages to '$($Languages -join '+')' in src/Services/LawHive.Extraction.Api/appsettings.json"
}

if (-not $SkipOllama) {
    if (-not (Get-Command ollama -ErrorAction SilentlyContinue)) {
        Write-Warning "Ollama not found on PATH. Install it from https://ollama.com and re-run, or use -SkipOllama."
    } else {
        foreach ($model in $OllamaModels) {
            Write-Host "[download] ollama pull $model"
            ollama pull $model
        }
    }
}
Write-Host "Done. Start everything with ./scripts/run-all.ps1"
