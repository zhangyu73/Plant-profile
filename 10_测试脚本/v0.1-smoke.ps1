param([string]$BaseUrl = "http://127.0.0.1:5180")
$ErrorActionPreference = "Stop"
$health = Invoke-RestMethod "$BaseUrl/api/health"
if ($health.status -ne "healthy") { throw "Health check failed." }
$version = Invoke-RestMethod "$BaseUrl/api/config/version"
$headers = @{ "X-Edge-Api-Key" = "local-v0.1-change-me"; "X-Config-Version" = [string]$version.version; "X-Edge-Actor" = "smoke-test" }
$body = @{ code = "SIM-001"; name = "V0.1 模拟设备"; protocol = "none"; host = "127.0.0.1"; port = 0; enabled = $true } | ConvertTo-Json
$device = Invoke-RestMethod "$BaseUrl/api/devices" -Method Post -Headers $headers -Body $body -ContentType "application/json"
$status = Invoke-RestMethod "$BaseUrl/api/collectors/$($device.id)/start" -Method Post
Write-Output ("PASS: {0}; collector={1}" -f $health.status, $status.state)
