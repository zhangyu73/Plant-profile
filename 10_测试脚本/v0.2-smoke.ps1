param([string]$BaseUrl = "http://127.0.0.1:5180")
$ErrorActionPreference = "Stop"
$scriptFolder = Get-ChildItem -Directory | Where-Object { $_.Name -like "10_*" } | Select-Object -First 1
$simulatorPath = Join-Path $scriptFolder.FullName "modbus-simulator.py"
$sim = Start-Process -FilePath "python" -ArgumentList @($simulatorPath, "--port", "1502") -WorkingDirectory (Get-Location).Path -WindowStyle Hidden -PassThru
try {
    Start-Sleep -Seconds 1
    $code = "SIM-MODBUS-" + (Get-Date -Format "HHmmss")
    $version = (Invoke-RestMethod "$BaseUrl/api/config/version").version
    $headers = @{ "X-Edge-Api-Key" = "local-v0.1-change-me"; "X-Config-Version" = [string]$version; "X-Edge-Actor" = "v0.2-smoke" }
    $deviceBody = @{ code = $code; name = "V0.2 Modbus 模拟设备"; protocol = "modbus-tcp"; host = "127.0.0.1"; port = 1502; enabled = $true } | ConvertTo-Json
    $device = Invoke-RestMethod "$BaseUrl/api/devices" -Method Post -Headers $headers -Body $deviceBody -ContentType "application/json"
    foreach ($point in @(
        @{ code = "temperature"; address = "hr:0"; dataType = "UInt16"; scanIntervalMs = 200 },
        @{ code = "pressure"; address = "hr:1"; dataType = "Int16"; scanIntervalMs = 200 },
        @{ code = "flow"; address = "hr:2"; dataType = "Float32"; scanIntervalMs = 200 }
    )) {
        $version = (Invoke-RestMethod "$BaseUrl/api/config/version").version
        $headers["X-Config-Version"] = [string]$version
        Invoke-RestMethod "$BaseUrl/api/devices/$($device.id)/points" -Method Post -Headers $headers -Body ($point | ConvertTo-Json) -ContentType "application/json" | Out-Null
    }
    Invoke-RestMethod "$BaseUrl/api/collectors/$($device.id)/start" -Method Post | Out-Null
    Start-Sleep -Seconds 2
    $latestResponse = Invoke-WebRequest "$BaseUrl/api/devices/$($device.id)/latest" -UseBasicParsing
    $latest = $latestResponse.Content | ConvertFrom-Json
    if ($latest.Count -ne 3) { throw "Expected 3 samples, got $($latest.Count)." }
    Write-Output ($latest | ConvertTo-Json -Depth 5)
    Write-Output "PASS: Modbus TCP read loop returned $($latest.Count) points."
    Invoke-RestMethod "$BaseUrl/api/collectors/$($device.id)/stop" -Method Post | Out-Null
} finally {
    if ($sim -and -not $sim.HasExited) { Stop-Process -Id $sim.Id -Force -ErrorAction SilentlyContinue }
}