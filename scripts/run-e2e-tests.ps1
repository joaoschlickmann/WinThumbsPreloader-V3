<#
.SYNOPSIS
    Executes the unified WinThumbsPreloader v3 test and verification suite:
    - WebUI TypeScript check, Vitest suite, and Vite production build
    - Rust WinThumbsCodecs tests, Clippy (-D warnings), and locked build
    - .NET C# solution build and xUnit unit, integration, and E2E suites

.EXAMPLE
    .\scripts\run-e2e-tests.ps1
    .\scripts\run-e2e-tests.ps1 -Configuration Debug
    .\scripts\run-e2e-tests.ps1 -IncludeLiveCacheSpikes
    .\scripts\run-e2e-tests.ps1 -VisualOnly
#>
[CmdletBinding()]
param(
    [switch]$VisualOnly,
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [switch]$IncludeLiveCacheSpikes
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

$dotnetExe = "dotnet"
$userDotnet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
if (Test-Path -LiteralPath $userDotnet) {
    $env:DOTNET_ROOT = Join-Path $env:USERPROFILE ".dotnet"
    $dotnetExe = $userDotnet
}

$cargoExe = "cargo"
$cargoCmd = Get-Command cargo -ErrorAction SilentlyContinue
if ($cargoCmd) {
    $cargoExe = $cargoCmd.Source
} else {
    $userCargo = Join-Path $env:USERPROFILE ".cargo\bin\cargo.exe"
    if (Test-Path -LiteralPath $userCargo) {
        $cargoExe = $userCargo
    }
}

Write-Host "==============================================================" -ForegroundColor Cyan
Write-Host " WinThumbsPreloader v3 - Unified E2E and Regression Test Suite" -ForegroundColor Cyan
Write-Host "==============================================================" -ForegroundColor Cyan
Write-Host "[i] Configuration: $Configuration | VisualOnly: $($VisualOnly.IsPresent) | IncludeLiveCacheSpikes: $($IncludeLiveCacheSpikes.IsPresent)" -ForegroundColor DarkGray
Write-Host "[i] Using .NET SDK: $dotnetExe" -ForegroundColor DarkGray

$slnPath = Join-Path $repoRoot "WinThumbsPreloader\WinThumbsPreloader.sln"
$workspaceBinPrefix = Join-Path $repoRoot "WinThumbsPreloader\"
$webUiDir = Join-Path $repoRoot "WebUI"
$rustDir = Join-Path $repoRoot "WinThumbsCodecs"

function Stop-WorkspaceTestProcesses {
    Get-Process -Name "WinThumbsPreloader" -ErrorAction SilentlyContinue | ForEach-Object {
        try {
            if (($_.Path) -and ($_.Path.StartsWith($workspaceBinPrefix, [System.StringComparison]::OrdinalIgnoreCase))) {
                Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
                $_.WaitForExit(3000) | Out-Null
            }
        } catch { }
    }
}

# 1. WebUI verification and static bundle build
$webUiPackageJson = Join-Path $webUiDir "package.json"
if (Test-Path -LiteralPath $webUiPackageJson) {
    Write-Host "`n[1/3] WebUI checks and Vite asset build..." -ForegroundColor Yellow
    $webUiExitCode = 0
    $webUiFailureMessage = ""
    Push-Location $webUiDir
    try {
        $nodeModulesDir = Join-Path $webUiDir "node_modules"
        if (-not (Test-Path -LiteralPath $nodeModulesDir)) {
            Write-Host "[...] Installing WebUI dependencies (npm ci --ignore-scripts)..." -ForegroundColor DarkGray
            & npm ci --ignore-scripts
            if ($LASTEXITCODE -ne 0) {
                $webUiExitCode = $LASTEXITCODE
                $webUiFailureMessage = "WebUI npm ci failed with exit code $webUiExitCode."
            }
        }

        if (($webUiExitCode -eq 0) -and (-not $VisualOnly)) {
            Write-Host "[...] Running npx tsc --noEmit..." -ForegroundColor DarkGray
            & npx tsc --noEmit
            if ($LASTEXITCODE -ne 0) {
                $webUiExitCode = $LASTEXITCODE
                $webUiFailureMessage = "WebUI TypeScript typecheck failed with exit code $webUiExitCode."
            }
        }

        if (($webUiExitCode -eq 0) -and (-not $VisualOnly)) {
            Write-Host "[...] Running npm test -- --run..." -ForegroundColor DarkGray
            & npm test -- --run
            if ($LASTEXITCODE -ne 0) {
                $webUiExitCode = $LASTEXITCODE
                $webUiFailureMessage = "WebUI Vitest suite failed with exit code $webUiExitCode."
            }
        }

        if ($webUiExitCode -eq 0) {
            Write-Host "[...] Building WebUI static assets (npm run build)..." -ForegroundColor DarkGray
            & npm run build
            if ($LASTEXITCODE -ne 0) {
                $webUiExitCode = $LASTEXITCODE
                $webUiFailureMessage = "WebUI Vite build failed with exit code $webUiExitCode."
            }
        }
    } finally {
        Pop-Location
    }

    if ($webUiExitCode -ne 0) {
        Write-Host "[!] $webUiFailureMessage" -ForegroundColor Red
        exit $webUiExitCode
    }
    Write-Host "[OK] WebUI verification passed." -ForegroundColor Green
}

# 2. Rust native codecs test, Clippy, and build
$cargoManifestPath = Join-Path $rustDir "Cargo.toml"
if ((-not $VisualOnly) -and (Test-Path -LiteralPath $cargoManifestPath)) {
    Write-Host "`n[2/3] Rust WinThumbsCodecs tests, Clippy, and build..." -ForegroundColor Yellow
    $rustExitCode = 0
    $rustFailureMessage = ""
    Push-Location $rustDir
    try {
        Write-Host "[...] Running cargo test --locked..." -ForegroundColor DarkGray
        & $cargoExe test --locked
        if ($LASTEXITCODE -ne 0) {
            $rustExitCode = $LASTEXITCODE
            $rustFailureMessage = "Rust cargo test failed with exit code $rustExitCode."
        }

        if ($rustExitCode -eq 0) {
            Write-Host "[...] Running cargo clippy --locked --all-targets -- -D warnings..." -ForegroundColor DarkGray
            & $cargoExe clippy --locked --all-targets -- -D warnings
            if ($LASTEXITCODE -ne 0) {
                $rustExitCode = $LASTEXITCODE
                $rustFailureMessage = "Rust cargo clippy failed with exit code $rustExitCode."
            }
        }

        if ($rustExitCode -eq 0) {
            Write-Host "[...] Building WinThumbsCodecs ($Configuration)..." -ForegroundColor DarkGray
            if ($Configuration -eq "Release") {
                & $cargoExe build --locked --release
            } else {
                & $cargoExe build --locked
            }
            if ($LASTEXITCODE -ne 0) {
                $rustExitCode = $LASTEXITCODE
                $rustFailureMessage = "Rust cargo build failed with exit code $rustExitCode."
            }
        }
    } finally {
        Pop-Location
    }

    if ($rustExitCode -ne 0) {
        Write-Host "[!] $rustFailureMessage" -ForegroundColor Red
        exit $rustExitCode
    }
    Write-Host "[OK] Rust WinThumbsCodecs verification passed." -ForegroundColor Green
}

# 3. C# .NET solution build and xUnit suite
Write-Host "`n[3/3] C# solution build and automated tests ($Configuration)..." -ForegroundColor Yellow
Stop-WorkspaceTestProcesses

$testExitCode = 0
$testFailureMessage = ""
try {
    Write-Host "[...] Restoring locked .NET packages..." -ForegroundColor DarkGray
    & $dotnetExe restore $slnPath --locked-mode /p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) {
        $testExitCode = $LASTEXITCODE
        $testFailureMessage = "dotnet restore failed with exit code $testExitCode."
    }

    if ($testExitCode -eq 0) {
        Write-Host "[...] Building C# solution ($Configuration, zero warnings check)..." -ForegroundColor DarkGray
        & $dotnetExe build $slnPath -c $Configuration --no-restore --no-incremental /p:NuGetAudit=false /clp:WarningsOnly
        if ($LASTEXITCODE -ne 0) {
            $testExitCode = $LASTEXITCODE
            $testFailureMessage = "dotnet build failed with exit code $testExitCode."
        }
    }

    if ($testExitCode -eq 0) {
        $testArgs = @(
            "test",
            $slnPath,
            "-c", $Configuration,
            "--no-build",
            "--no-restore",
            "/p:NuGetAudit=false",
            "--nologo",
            "-v", "minimal"
        )

        if ($VisualOnly) {
            $visualFilter = "(FullyQualifiedName~VisualAndUserSimulationE2ETests|FullyQualifiedName~WebUiHostAndBridgeTests)"
            if (-not $IncludeLiveCacheSpikes) {
                $visualFilter = "$visualFilter&Category!=LiveHostCacheSpike"
            }
            Write-Host "[...] Running Visual and User-Simulation E2E Tests (Filter: $visualFilter)..." -ForegroundColor DarkGray
            $testArgs += @("--filter", $visualFilter)
        } elseif (-not $IncludeLiveCacheSpikes) {
            $defaultFilter = "Category!=LiveHostCacheSpike"
            Write-Host "[...] Running Automated C# Suite (Filter: $defaultFilter)..." -ForegroundColor DarkGray
            $testArgs += @("--filter", $defaultFilter)
        } else {
            Write-Host "[...] Running Full Automated C# Suite (including LiveHostCacheSpike)..." -ForegroundColor DarkGray
        }

        & $dotnetExe @testArgs
        $testExitCode = $LASTEXITCODE
        if ($testExitCode -ne 0) {
            $testFailureMessage = "dotnet test failed with exit code $testExitCode."
        }
    }
} finally {
    Stop-WorkspaceTestProcesses
}

if ($testExitCode -ne 0) {
    Write-Host "[!] $testFailureMessage" -ForegroundColor Red
    exit $testExitCode
}

$visualDir = Join-Path $repoRoot "artifacts\e2e-visual"
if (Test-Path -LiteralPath $visualDir) {
    $screenshots = @(Get-ChildItem -LiteralPath $visualDir -Filter "*.png" -ErrorAction SilentlyContinue | Sort-Object Name)
    if ($screenshots -and ($screenshots.Count -gt 0)) {
        Write-Host "`n[i] Visual E2E Screenshots Captured ($($screenshots.Count) files in artifacts/e2e-visual/):" -ForegroundColor Green
        foreach ($img in $screenshots) {
            $sizeKb = [Math]::Round($img.Length / 1KB, 1)
            Write-Host "  - $($img.Name) ($sizeKb KB)" -ForegroundColor Gray
        }
    }
}

Write-Host "`n[OK] ALL TESTS PASSED SUCCESSFULLY!" -ForegroundColor Green
exit 0
