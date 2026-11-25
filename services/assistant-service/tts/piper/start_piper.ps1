# Runs Piper TTS (Vietnamese voice, self-hosted) for assistant-service on a dev machine: http://localhost:5002
# First run: creates .venv, installs piper-tts, downloads the voice (~63 MB) into .\voices. Later runs only start the server.
#   .\start_piper.ps1                       # default voice vi_VN-vais1000-medium
#   .\start_piper.ps1 -Port 5002 -Voice vi_VN-vais1000-medium
param(
    [int]$Port = 5002,
    [string]$Voice = "vi_VN-vais1000-medium"
)
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

if (-not (Test-Path ".venv\Scripts\python.exe")) {
    python -m venv .venv
    .venv\Scripts\python -m pip install --disable-pip-version-check -q -r requirements.txt
}
New-Item -ItemType Directory -Force voices | Out-Null
if (-not (Test-Path "voices\$Voice.onnx")) {
    .venv\Scripts\python -m piper.download_voices $Voice --data-dir voices
}

# Listen on localhost only: the Piper server has no authentication, never expose it to the network.
.venv\Scripts\python -m piper.http_server --host 127.0.0.1 --port $Port --data-dir voices -m $Voice
