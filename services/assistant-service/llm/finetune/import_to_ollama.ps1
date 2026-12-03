<#
  Imports the fine-tuned model (GGUF file downloaded from the notebook) into Ollama.

  Usage:
    .\import_to_ollama.ps1 -Gguf "D:\Downloads\smartparking-qwen-gguf\unsloth.Q4_K_M.gguf"
  Then set appsettings LocalLlm:Model = "smartparking-qwen-ft" and run ..\eval\run_eval.py to compare.

  The chat template (prompt layout + <tool_call> format) is copied from the base qwen2.5 model in Ollama,
  so the fine-tuned model gets prompts IDENTICAL to training (Qwen's official template).
#>
param(
    [Parameter(Mandatory = $true)][string]$Gguf,
    [string]$Name = "smartparking-qwen-ft",
    [string]$BaseModel = "qwen2.5:7b",
    [int]$NumCtx = 8192
)

$ErrorActionPreference = "Stop"
# Ollama writes log lines to stderr (e.g. "starting Ollama" when it starts the server); under "Stop" PowerShell 5.1 turns
# that into a terminating error (29/11: the v7 import died at `ollama list`), so its reads below discard stderr.
$ollama = Join-Path $env:LOCALAPPDATA "Programs\Ollama\ollama.exe"
if (-not (Test-Path $ollama)) { $ollama = (Get-Command ollama).Source }
if (-not (Test-Path $Gguf)) { throw "GGUF file not found: $Gguf" }

# Take the base model's Modelfile (TEMPLATE, stop tokens...) and replace the FROM line with the fine-tuned GGUF.
# Pull the base model only when missing (pull always queries the registry → can hang on a slow network).
$installed = (& $ollama list 2>$null) -join "`n"
if ($installed -notmatch [regex]::Escape($BaseModel)) { & $ollama pull $BaseModel 2>$null | Out-Null }
$base = (& $ollama show $BaseModel --modelfile 2>$null) -join "`n"
$lines = $base -split "`n" | Where-Object { $_ -notmatch '^\s*FROM\s' -and $_ -notmatch '^\s*PARAMETER\s+(num_ctx|temperature)\s' }
$modelfile = @("FROM $((Resolve-Path $Gguf).Path)") + $lines + @("PARAMETER num_ctx $NumCtx", "PARAMETER temperature 0.2")

$tmp = Join-Path $env:TEMP "Modelfile.$Name"
# UTF-8 WITHOUT BOM: PowerShell 5.1 Set-Content -Encoding utf8 adds a BOM → Ollama doesn't recognise the FROM line.
[IO.File]::WriteAllText($tmp, ($modelfile -join "`n"), (New-Object System.Text.UTF8Encoding($false)))
& $ollama create $Name -f $tmp
Remove-Item $tmp

Write-Host "`nCreated model '$Name'. Quick test:" -ForegroundColor Green
& $ollama run $Name "xin chào"
Write-Host "`nNext: set LocalLlm:Model = `"$Name`" and run: python ..\eval\run_eval.py --providers Local" -ForegroundColor Cyan
