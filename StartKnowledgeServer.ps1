# Starts the read-only knowledge-base web server (safe to expose publicly: no game control).
#   .\StartKnowledgeServer.ps1            # 0.0.0.0:17819
#   .\StartKnowledgeServer.ps1 -Port 8080
param([int]$Port = 17819, [string]$BindHost = "0.0.0.0")
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$py = Join-Path $root ".venv\Scripts\python.exe"
if (-not (Test-Path $py)) { $py = "python" }
Set-Location $root
& $py -m melvor2_mcp.kb_server --host $BindHost --port $Port
