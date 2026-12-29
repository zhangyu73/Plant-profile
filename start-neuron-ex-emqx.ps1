$ErrorActionPreference = 'Stop'

$docker = (Get-Command docker.exe -ErrorAction SilentlyContinue).Source
if (-not $docker) {
  $docker = "$env:ProgramFiles\Docker\Docker\resources\bin\docker.exe"
}

Write-Host "[1/3] Pulling images..."
& $docker compose -p edge-neuron -f .\docker-compose.neuronex-emqx.yml pull

Write-Host "[2/3] Start stack..."
& $docker compose -p edge-neuron -f .\docker-compose.neuronex-emqx.yml up -d

Write-Host "[3/3] Check running status"
& $docker compose -p edge-neuron -f .\docker-compose.neuronex-emqx.yml ps
Write-Host "`r`n访问地址："
Write-Host "NeuronEX UI: http://localhost:8085 (admin / 000000)"
Write-Host "EMQX Dashboard: http://localhost:18083 (admin / emqx_admin_0000)"
