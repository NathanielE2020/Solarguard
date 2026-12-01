param(
    [string]$BaseUrl = 'http://localhost:5080',
    [switch]$RequireEmptyDatabase
)

$ErrorActionPreference = 'Stop'
$passed = [System.Collections.Generic.List[string]]::new()

foreach ($route in @('/', '/Dashboard/Analytics', '/Dashboard/Control', '/Dashboard/Monitoring', '/Dashboard/Events', '/Dashboard/Settings')) {
    $response = Invoke-WebRequest "$BaseUrl$route"
    if ($response.StatusCode -ne 200) { throw "Dashboard route $route returned $($response.StatusCode)." }
    if ($route -eq '/' -and ($response.Content -notmatch 'Waiting for real device telemetry' -or $response.Content -notmatch 'No reading')) {
        throw 'Overview does not provide explicit no-telemetry states.'
    }
    if ($response.Content -match 'SIMULATED DATA|DEMO DATA') { throw "Dashboard route $route contains a demo indicator." }
    $passed.Add("Dashboard $route")
}

$deviceResponse = Invoke-RestMethod "$BaseUrl/api/devices"
$devices = if ($null -eq $deviceResponse) { @() } else { @($deviceResponse) }
if ($RequireEmptyDatabase -and $devices.Count -ne 0) { throw 'A device was automatically created in the empty database.' }
if ($devices.Count -eq 0) {
    $passed.Add('Empty device list remains empty; startup does not seed a device')
} else {
    $deviceId = $devices[0].deviceIdentifier
    if ($deviceId -notmatch '^[A-Za-z0-9_-]{1,64}$') { throw 'Device list contains an invalid identity.' }
    $null = Invoke-RestMethod "$BaseUrl/api/devices/$deviceId/configuration"

    $invalidCommand = @{ deviceId = $deviceId; command = 'SET_BRIGHTNESS'; value = 150 } | ConvertTo-Json
    try {
        $null = Invoke-RestMethod "$BaseUrl/api/devices/$deviceId/commands" -Method Post -ContentType 'application/json' -Body $invalidCommand
        throw 'Invalid brightness command was accepted.'
    } catch {
        $statusCode = [int]$_.Exception.Response.StatusCode
        if ($statusCode -ne 400) { throw "Invalid command returned HTTP $statusCode instead of 400." }
    }
    $passed.Add('Device/configuration APIs and command validation')

    $csv = Invoke-WebRequest "$BaseUrl/api/reports/$deviceId/telemetry.csv"
    if ($csv.StatusCode -ne 200 -or $csv.Content -notmatch 'batteryVoltageV,solarVoltageV' -or $csv.Content -match 'isSimulated') {
        throw 'Telemetry CSV export is missing, malformed, or contains a legacy simulation field.'
    }
    $passed.Add('Physical telemetry CSV export')
}

$null = Invoke-RestMethod "$BaseUrl/api/system/status"
$null = Invoke-RestMethod "$BaseUrl/api/devices"
$passed.Add('System and device APIs')

$null = Invoke-RestMethod "$BaseUrl/hubs/devices/negotiate?negotiateVersion=1" -Method Post
$null = Invoke-WebRequest "$BaseUrl/js/vendor/signalr.min.js"
$null = Invoke-WebRequest "$BaseUrl/js/vendor/chart.umd.min.js"
$passed.Add('SignalR negotiate endpoint and local browser bundles')

Write-Output "PASS: $($passed.Count) smoke checks"
$passed | ForEach-Object { Write-Output "  - $_" }
