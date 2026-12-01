$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
& (Join-Path $root 'build.ps1')

$dotnet = $null
$candidate = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (Test-Path -LiteralPath $candidate) {
    $sdks = @(& $candidate --list-sdks 2>$null)
    if ($LASTEXITCODE -eq 0 -and $sdks.Count -gt 0) { $dotnet = $candidate }
}
if (-not $dotnet) { $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source }
if (-not $dotnet) { throw '.NET 10 SDK not found.' }

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

# Pure logic tests: links the service/parser sources into a standalone console app.
$testOutput = Join-Path $root 'tests\bin\Release\net10.0-windows10.0.19041.0'
& $dotnet build (Join-Path $root 'tests\AdbDeviceVitals.Tests.csproj') -c Release -tl:off | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Test project build failed with exit code $LASTEXITCODE." }
& $dotnet (Join-Path $testOutput 'ParserTests.dll')
if ($LASTEXITCODE -ne 0) { throw "Parser tests failed with exit code $LASTEXITCODE." }

# Render smoke: real WPF windows with sample data, seven PNG screenshots.
# When the session is locked, CopyFromScreen only captures the wallpaper.
# Fall back to offscreen layout rendering so the screenshots stay usable.
if (@(Get-Process -Name LogonUI -ErrorAction SilentlyContinue).Count -gt 0) {
    $env:ADV_RENDER_OFFSCREEN = '1'
}
$artifacts = Join-Path $root 'artifacts'
New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
# New names avoid stale WinForms screenshots being mistaken for fresh output.
$mainPng = Join-Path $artifacts 'wpf-main.png'
$settingsPng = Join-Path $artifacts 'wpf-settings.png'
$smsPng = Join-Path $artifacts 'wpf-sms.png'
$detailsPng = Join-Path $artifacts 'wpf-network-details.png'
$hoverPng = Join-Path $artifacts 'wpf-main-hover.png'
# Screenshot taken while Alt is held: guards against the dark bar under the title bar.
$altPng = Join-Path $artifacts 'wpf-main-alt.png'
$batteryPng = Join-Path $artifacts 'wpf-battery-details.png'
$broadnetPng = Join-Path $artifacts 'wpf-broadnet-details.png'
$settingsDevicesPng = Join-Path $artifacts 'wpf-settings-devices.png'
$deviceEditorPng = Join-Path $artifacts 'wpf-device-editor.png'
$anomalyPng = Join-Path $artifacts 'wpf-anomaly-log.png'

& $dotnet build (Join-Path $root 'tests\AdbDeviceVitals.RenderTest.csproj') -c Release -tl:off | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Render project build failed with exit code $LASTEXITCODE." }
& $dotnet (Join-Path $testOutput 'RenderSmokeTest.dll') $mainPng $settingsPng $smsPng $detailsPng $hoverPng $altPng $batteryPng $broadnetPng $settingsDevicesPng $deviceEditorPng $anomalyPng
if ($LASTEXITCODE -ne 0) { throw "Render smoke test failed with exit code $LASTEXITCODE." }
$allPng = @($mainPng, $settingsPng, $smsPng, $detailsPng, $hoverPng, $altPng, $batteryPng, $broadnetPng, $settingsDevicesPng, $deviceEditorPng, $anomalyPng)
foreach ($png in $allPng) {
    if (-not (Test-Path -LiteralPath $png)) { throw "Missing render output: $png" }
}

Write-Output "Rendered: $($allPng -join ', ')"
