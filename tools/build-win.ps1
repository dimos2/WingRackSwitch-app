# Windows build from a source folder that may be a network share (Parallels: \\Mac\Home\...).
# Copies the sources to a local folder first: building on the share is slow and leaves bin/obj there.
# Same steps as CI: logic checks, then a self-contained single-file exe.
#
#   powershell -ExecutionPolicy Bypass -File build-win.ps1 -Source <repo> -Out <folder for the exe>
param(
    [Parameter(Mandatory)] [string] $Source,
    [Parameter(Mandatory)] [string] $Out,
    [switch] $NoTests
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe" }
if (-not (Test-Path $dotnet)) { throw ".NET 8 SDK not found: install it or put it into $env:LOCALAPPDATA\Microsoft\dotnet" }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$work = "$env:LOCALAPPDATA\WingRackSwitch-build"
$src = "$work\src"
foreach ($dir in 'WingRackSwitch', 'WingRackSwitch.Tests') {
    # /MIR keeps bin/obj from the last build (they are excluded), so rebuilds are incremental.
    robocopy "$Source\$dir" "$src\$dir" /MIR /XD bin obj /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy ${dir}: code $LASTEXITCODE" }
}
Copy-Item "$Source\*.props", "$Source\*.targets", "$Source\global.json" $src -ErrorAction SilentlyContinue

if (-not $NoTests) {
    Write-Host '→ checks'
    & $dotnet test "$src\WingRackSwitch.Tests\WingRackSwitch.Tests.csproj" -c Release --nologo -v q
    if ($LASTEXITCODE) { throw 'checks failed' }
}

Write-Host '→ build'
& $dotnet publish "$src\WingRackSwitch\WingRackSwitch.csproj" -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -o "$work\publish" --nologo -v q
if ($LASTEXITCODE) { throw 'build failed' }

New-Item -ItemType Directory -Force $Out | Out-Null
Copy-Item "$work\publish\WingRackSwitch.exe" $Out -Force
Write-Host "Done: $Out\WingRackSwitch.exe"
