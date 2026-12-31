param(
    [string]$Firmware,
    [string]$DriverDll,
    [int]$Port = 32324
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$server = Join-Path $root 'src\Qhy5t.Alpaca.Server\bin\Release\net10.0\Qhy5t.Alpaca.Server.exe'
$firmwareTool = Join-Path $root 'tools\Qhy5t.Firmware\bin\Release\net10.0\Qhy5t.Firmware.exe'
$generatedFirmware = Join-Path $root 'firmware\qhy5t.hex'

function Find-FirmwareFile {
    if (-not [string]::IsNullOrWhiteSpace($Firmware)) {
        $full = [IO.Path]::GetFullPath($Firmware)
        if (-not (Test-Path -LiteralPath $full)) {
            throw "Firmware file was not found: $full"
        }
        return $full
    }

    if (Test-Path -LiteralPath $generatedFirmware) {
        return [IO.Path]::GetFullPath($generatedFirmware)
    }

    return $null
}

function Find-FallbackFirmwareFile {
    $directory = Get-Item -LiteralPath $root
    while ($null -ne $directory) {
        $candidate = Join-Path $directory.FullName 'qhy5tviewer-master\etc\qhyccd\qhy5t.hex'
        if (Test-Path -LiteralPath $candidate) {
            return [IO.Path]::GetFullPath($candidate)
        }
        $directory = $directory.Parent
    }
    return $null
}

function Build-Release {
    Write-Host 'Building the Release Alpaca server...'
    & dotnet build (Join-Path $root 'Qhy5t.sln') -c Release
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
}

function New-FirmwareFile {
    if (-not (Test-Path -LiteralPath $firmwareTool)) {
        Build-Release
    }

    $arguments = @('--out', $generatedFirmware)
    if (-not [string]::IsNullOrWhiteSpace($DriverDll)) {
        $arguments += @('--dll', [IO.Path]::GetFullPath($DriverDll))
    }

    Write-Host 'Generating firmware\qhy5t.hex from the installed QHY5T driver...'
    & $firmwareTool @arguments
    if ($LASTEXITCODE -ne 0) { throw "Firmware generation failed with exit code $LASTEXITCODE." }
    if (-not (Test-Path -LiteralPath $generatedFirmware)) {
        throw "Firmware generation did not create $generatedFirmware"
    }
    return [IO.Path]::GetFullPath($generatedFirmware)
}

if (-not (Test-Path -LiteralPath $server)) {
    Build-Release
}

$firmwareFile = Find-FirmwareFile
if ($null -eq $firmwareFile) {
    try {
        $firmwareFile = New-FirmwareFile
    }
    catch {
        $firmwareFile = Find-FallbackFirmwareFile
        if ($null -eq $firmwareFile) { throw }
        Write-Host "Firmware generation failed: $($_.Exception.Message)"
        Write-Host "Using local fallback firmware: $firmwareFile"
    }
}

Write-Host "Firmware: $firmwareFile"
Write-Host "QHY5T Alpaca: http://127.0.0.1:$Port/"
Write-Host "Server setup: http://127.0.0.1:$Port/setup"
Write-Host "Camera setup: http://127.0.0.1:$Port/setup/v1/camera/0/setup"
Write-Host 'Discovery: UDP 32227'
Write-Host 'Press Ctrl+C to stop the server.'
Set-Location -LiteralPath $root
& $server --firmware $firmwareFile --port $Port
exit $LASTEXITCODE
