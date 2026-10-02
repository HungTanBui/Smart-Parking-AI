<#
  Nạp model đã fine-tune (file GGUF tải về từ notebook) vào Ollama.

  Dùng:
    .\import_to_ollama.ps1 -Gguf "D:\Downloads\smartparking-qwen-gguf\unsloth.Q4_K_M.gguf"
  Sau đó đổi appsettings: LocalLlm:Model = "smartparking-qwen-ft", rồi chạy ..\eval\run_eval.py để so sánh.

  Chat template (cách dựng prompt + định dạng <tool_call>) được sao chép từ model gốc qwen2.5 trong Ollama,
  nên model fine-tune nhận prompt GIỐNG HỆT lúc train (template chính thức của Qwen).
#>
param(
    [Parameter(Mandatory = $true)][string]$Gguf,
    [string]$Name = "smartparking-qwen-ft",
    [string]$BaseModel = "qwen2.5:7b",
    [int]$NumCtx = 8192
)

$ErrorActionPreference = "Stop"
$ollama = Join-Path $env:LOCALAPPDATA "Programs\Ollama\ollama.exe"
if (-not (Test-Path $ollama)) { $ollama = (Get-Command ollama).Source }
if (-not (Test-Path $Gguf)) { throw "Không thấy file GGUF: $Gguf" }

# Lấy Modelfile của model gốc (TEMPLATE, stop token...) rồi thay dòng FROM bằng file GGUF đã fine-tune.
# Chỉ tải model gốc khi chưa có (pull luôn hỏi registry qua mạng → có thể treo khi mạng chậm).
$installed = (& $ollama list) -join "`n"
if ($installed -notmatch [regex]::Escape($BaseModel)) { & $ollama pull $BaseModel | Out-Null }
$base = (& $ollama show $BaseModel --modelfile) -join "`n"
$lines = $base -split "`n" | Where-Object { $_ -notmatch '^\s*FROM\s' -and $_ -notmatch '^\s*PARAMETER\s+(num_ctx|temperature)\s' }
$modelfile = @("FROM $((Resolve-Path $Gguf).Path)") + $lines + @("PARAMETER num_ctx $NumCtx", "PARAMETER temperature 0.2")

$tmp = Join-Path $env:TEMP "Modelfile.$Name"
# UTF-8 KHÔNG BOM: Set-Content -Encoding utf8 của PowerShell 5.1 thêm BOM → Ollama không nhận ra dòng FROM.
[IO.File]::WriteAllText($tmp, ($modelfile -join "`n"), (New-Object System.Text.UTF8Encoding($false)))
& $ollama create $Name -f $tmp
Remove-Item $tmp

Write-Host "`nĐã tạo model '$Name'. Thử nhanh:" -ForegroundColor Green
& $ollama run $Name "xin chào"
Write-Host "`nTiếp theo: đặt LocalLlm:Model = `"$Name`" rồi chạy: python ..\eval\run_eval.py --providers Local Gemini" -ForegroundColor Cyan
