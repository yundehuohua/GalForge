param(
    [string]$Compiler = "zig",
    [string]$OutputPath = (Join-Path $PSScriptRoot "..\native\win-x64\GalForge.Probe.dll")
)

$ErrorActionPreference = "Stop"
$source = Join-Path $PSScriptRoot "..\native\GalForge.Probe\probe.c"
$outputDirectory = Split-Path -Parent $OutputPath
New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null

$command = Get-Command $Compiler -ErrorAction SilentlyContinue
if (-not $command) {
    throw "Native C compiler '$Compiler' was not found. Install Zig or Visual Studio Build Tools and rerun this script."
}

& $command.Source cc -target x86_64-windows-gnu -shared -O2 -Wall -Wextra `
    -o $OutputPath $source -lpsapi -lkernel32
if ($LASTEXITCODE -ne 0) {
    throw "Native probe build failed with exit code $LASTEXITCODE."
}

$x86Directory = Join-Path $PSScriptRoot "..\native\win-x86"
New-Item -ItemType Directory -Force -Path $x86Directory | Out-Null
& $command.Source cc -target x86-windows-gnu -shared -O2 -Wall -Wextra `
    -o (Join-Path $x86Directory "GalForge.Probe.dll") $source -lpsapi -lkernel32
if ($LASTEXITCODE -ne 0) {
    throw "32-bit native probe build failed with exit code $LASTEXITCODE."
}

& $command.Source cc -target x86-windows-gnu -O2 -municode `
    -o (Join-Path $x86Directory "GalForge.Inject32.exe") `
    (Join-Path $PSScriptRoot "..\native\GalForge.Probe\inject32.c") -lpsapi -lkernel32
if ($LASTEXITCODE -ne 0) {
    throw "32-bit injector build failed with exit code $LASTEXITCODE."
}

foreach ($directory in @((Split-Path -Parent $OutputPath), $x86Directory)) {
    foreach ($sidecar in Get-ChildItem -LiteralPath $directory -File -ErrorAction SilentlyContinue |
                 Where-Object { $_.Extension -in ".pdb", ".lib" }) {
        Remove-Item -LiteralPath $sidecar.FullName -Force
    }
}

Write-Output "Built x64/x86 native probes and the 32-bit injector."
