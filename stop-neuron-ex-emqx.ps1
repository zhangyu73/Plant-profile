$ErrorActionPreference = 'Stop'

$docker = (Get-Command docker.exe -ErrorAction SilentlyContinue).Source
if (-not $docker) {
  $docker = "$env:ProgramFiles\Docker\Docker\resources\bin\docker.exe"
}

& $docker compose -p edge-neuron -f .\docker-compose.neuronex-emqx.yml down
