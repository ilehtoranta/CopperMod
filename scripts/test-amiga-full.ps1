#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Kickstart31 = $env:COPPER_AMIGA_KICKSTART_ROM,
    [string]$Kickstart30 = $env:COPPER_AMIGA_A1200_KICKSTART_30_ROM,
    [string]$CopperStartRoot,
    [string]$CopperFSRoot,
    [string]$CopperSharp68kRoot
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

function Resolve-KickstartImage([string]$Path, [int]$Version, [int]$Revision) {
    if ([string]::IsNullOrWhiteSpace($Path) -or !(Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Missing Kickstart $Version.$Revision ROM. Supply both -Kickstart31 and -Kickstart30."
    }
    $file = Get-Item -LiteralPath $Path
    if ($file.Length -ne 524288) { throw "Expected a 512 KiB raw Kickstart $Version.$Revision ROM." }
    $bytes = [IO.File]::ReadAllBytes($file.FullName)
    if (($bytes[12] * 256 + $bytes[13]) -ne $Version -or
        ($bytes[14] * 256 + $bytes[15]) -ne $Revision) {
        throw "Expected Kickstart $Version.$Revision. Check the ROM selection."
    }
    return $file.FullName
}

$a500 = Resolve-KickstartImage $Kickstart31 40 63
$a1200 = Resolve-KickstartImage $Kickstart30 39 106
$project = Join-Path $root 'CopperMod.Amiga.Tests/CopperMod.Amiga.Tests.csproj'
# Isolate each run so an interrupted test host cannot leave a stale passing report.
$results = Join-Path $root "artifacts/amiga-full/$([guid]::NewGuid())"
$arguments = @(
    'test', $project, '--configuration', 'Release', '-m:4', '-p:UseSharedCompilation=false'
    '--environment', "COPPER_AMIGA_KICKSTART_ROM=$a500"
    '--environment', 'COPPER_AMIGA_KICKSTART_VERSION=3.1'
    '--environment', "COPPER_AMIGA_A1200_KICKSTART_30_ROM=$a1200"
    '--results-directory', $results, '--logger', 'trx;LogFileName=full.trx'
)
foreach ($name in 'CopperStartRoot', 'CopperFSRoot', 'CopperSharp68kRoot') {
    if ($PSBoundParameters[$name]) {
        $path = (Resolve-Path -LiteralPath $PSBoundParameters[$name]).Path
        $arguments += "-p:$name=$path"
    }
}

Write-Host "Running the full Amiga Release suite with Kickstart 40.63 and 39.106. Results in $results"
& dotnet @arguments
if ($LASTEXITCODE -ne 0) { throw "dotnet test failed with exit code $LASTEXITCODE." }
& "$PSScriptRoot/assert-amiga-results.ps1" -Report (Join-Path $results 'full.trx')
