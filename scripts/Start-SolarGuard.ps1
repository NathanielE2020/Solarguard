[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$projectPath = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\SolarGuard\SolarGuard.csproj'))
$projectDirectory = Split-Path -Parent $projectPath

if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
    throw "SolarGuard project was not found at $projectPath"
}
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET SDK was not found. Install the .NET 8 SDK, then run this script again.'
}

$previousPassword = [Environment]::GetEnvironmentVariable('Mqtt__Password', 'Process')
$securePassword = $null
$exitCode = 0

try {
    $securePassword = Read-Host 'Mosquitto password for solarguard_device' -AsSecureString
    if ($securePassword.Length -eq 0) {
        throw 'The MQTT password cannot be empty.'
    }

    $env:Mqtt__Password = [System.Net.NetworkCredential]::new('', $securePassword).Password
    $securePassword.Dispose()
    $securePassword = $null

    Push-Location $projectDirectory
    try {
        & dotnet run --project $projectPath
        $exitCode = $LASTEXITCODE
    }
    finally {
        Pop-Location
    }
}
finally {
    if ($null -ne $securePassword) {
        $securePassword.Dispose()
    }

    [Environment]::SetEnvironmentVariable('Mqtt__Password', $previousPassword, 'Process')
}

if ($exitCode -ne 0) {
    throw "SolarGuard exited with code $exitCode."
}
