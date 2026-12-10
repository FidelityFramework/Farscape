#Requires -Version 7.0
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$clefDir = $PSScriptRoot
$repoRoot = Split-Path -Parent $clefDir
$defaultClef = 'C:\Users\shaya\AppData\Local\Clef\bin\clef.exe'
$clefExe = if ($env:CLEF_EXE) { $env:CLEF_EXE } elseif (Test-Path -LiteralPath $defaultClef) { $defaultClef } else { 'C:\wk\ClefWorkspace\Composer\.artifacts\clef.exe' }

if (-not (Test-Path -LiteralPath $clefExe)) {
    throw "Clef compiler not found at: $clefExe"
}

$cliProj  = Join-Path $clefDir 'Farscape.fidproj'
$testProj = Join-Path $clefDir 'Farscape.C.Tests.fidproj'
$outDir   = Join-Path $clefDir 'artifacts'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$cliExe   = Join-Path $outDir 'Farscape.exe'
$testExe  = Join-Path $outDir 'Farscape.C.Tests.exe'
$mathOut  = Join-Path $outDir 'Math.smoke.clef'
$mathBare = Join-Path $outDir 'Math.smoke.fbare'
$overlaysDir = Join-Path $repoRoot 'overlays'
$mathOverlay = Join-Path $overlaysDir 'math.farscape.toml'

Write-Host "==> Checking & analyzing Farscape.fidproj (0 errors, 0 violated contracts, sat: 0): $cliProj"
$analysisOut = & $clefExe compile $cliProj --check-only --analysis 2>&1 | Out-String
Write-Host $analysisOut.TrimEnd()
if ($LASTEXITCODE -ne 0) {
    throw "Farscape.fidproj --check-only --analysis failed with exit code $LASTEXITCODE"
}
if ($analysisOut -match '\b[1-9]\d*\s+violated\b' -or $analysisOut -match 'sat:\s*[1-9]') {
    throw "Farscape.fidproj proof analysis gate failed (violated contracts or sat > 0)"
}

Write-Host "==> Compiling native Farscape CLI executable: $cliProj -> $cliExe"
& $clefExe compile $cliProj -o $cliExe
if ($LASTEXITCODE -ne 0) {
    throw "Farscape.fidproj compile failed with exit code $LASTEXITCODE"
}
if (-not (Test-Path -LiteralPath $cliExe)) {
    throw "Expected compiled executable not found at: $cliExe"
}

Write-Host "==> Smoke-testing Farscape.exe on math.farscape.toml and checking emitted .clef"
& $cliExe generate $mathOverlay --out $mathOut --bare-out $mathBare
if ($LASTEXITCODE -ne 0) {
    throw "Farscape.exe generate math.farscape.toml failed with exit code $LASTEXITCODE"
}
& $clefExe compile $mathOut --check-only --analysis
if ($LASTEXITCODE -ne 0) {
    throw "Emitted Math.smoke.clef failed clef.exe --check-only with exit code $LASTEXITCODE"
}

Write-Host "==> Compiling native test executable: $testProj -> $testExe"
& $clefExe compile $testProj -o $testExe
if ($LASTEXITCODE -ne 0) {
    throw "Farscape.C.Tests.fidproj compile failed with exit code $LASTEXITCODE"
}
if (-not (Test-Path -LiteralPath $testExe)) {
    throw "Expected compiled test executable not found at: $testExe"
}

Write-Host "==> Running native test executable: $testExe"
& $testExe $overlaysDir
$runExit = $LASTEXITCODE
if ($runExit -ne 0) {
    throw "Farscape.C.Tests.exe failed with exit code $runExit"
}

Remove-Item -Force $mathOut, $mathBare -ErrorAction SilentlyContinue
Write-Host "==> Farscape.C.Tests PASSED (exit code 0)"
exit 0
