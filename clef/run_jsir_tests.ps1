#Requires -Version 7.0
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$clefDir = $PSScriptRoot
$clefExe = if ($env:CLEF_EXE) { $env:CLEF_EXE } else { 'C:\wk\ClefWorkspace\Composer\.artifacts\clef.exe' }

if (-not (Test-Path -LiteralPath $clefExe)) {
    throw "Clef compiler not found at: $clefExe"
}

$libProj  = Join-Path $clefDir 'Farscape.Jsir.fidproj'
$testProj = Join-Path $clefDir 'Farscape.Jsir.Tests.fidproj'
$outDir   = Join-Path $clefDir 'artifacts'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$testExe  = Join-Path $outDir 'farscape_jsir_tests.exe'

Write-Host "==> Checking library (including compile-time proof guards): $libProj"
& $clefExe compile $libProj --check-only
if ($LASTEXITCODE -ne 0) {
    throw "Farscape.Jsir.fidproj --check-only failed with exit code $LASTEXITCODE"
}

Write-Host "==> Compiling native test executable: $testProj -> $testExe"
& $clefExe compile $testProj -o $testExe
if ($LASTEXITCODE -ne 0) {
    throw "Farscape.Jsir.Tests.fidproj compile failed with exit code $LASTEXITCODE"
}

if (-not (Test-Path -LiteralPath $testExe)) {
    throw "Expected compiled executable not found at: $testExe"
}

Write-Host "==> Running native test executable: $testExe"
& $testExe
$runExit = $LASTEXITCODE
if ($runExit -ne 0) {
    throw "farscape_jsir_tests.exe failed with exit code $runExit"
}

Write-Host "==> Farscape.Jsir.Tests PASSED (exit code 0)"
exit 0
