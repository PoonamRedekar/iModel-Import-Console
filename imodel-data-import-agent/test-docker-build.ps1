#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Locally build + test the iModel Data Import Service agent Docker image.

.DESCRIPTION
    Mirrors the changed-elements 'test-docker-build.ps1' approach: it builds the agent, builds
    the Docker image, verifies the image contents, and (optionally) runs the container to confirm
    the agent starts and initializes.

    This is how you test WITHOUT a real Job Framework. The framework normally runs the agent
    container and injects parameters via environment variables; here you play that role yourself
    with an '.env' file (copy '.env.template' -> '.env'). Point DIMES_STAGING_URL at the console
    app's 'serve' host so processed batches are staged to the DB - a complete local loop:

        Terminal 1 (repo root) :  dotnet run -- serve
        Terminal 2 (here)      :  .\test-docker-build.ps1

    Like the changed-elements reference, the image installs @bentley/imodeljs-native (a
    platform-specific native addon) from Bentley's private Azure Artifacts feed, so the Docker
    build authenticates 'npm ci' using your .npmrc - passed as a BuildKit secret, never baked
    into an image layer.

.PARAMETER SkipExecution
    Build and validate the image but skip the run/initialization test.

.PARAMETER Tag
    Image tag to build (default: imodel-data-import-agent:test).

.EXAMPLE
    .\test-docker-build.ps1

.EXAMPLE
    .\test-docker-build.ps1 -SkipExecution
#>

param(
    [switch]$SkipExecution,
    [string]$Tag = "imodel-data-import-agent:test"
)

$ErrorActionPreference = "Stop"

# The agent root (= Docker build context). This script lives at the agent root.
$agentRoot = $PSScriptRoot
Push-Location $agentRoot

function Write-Section($text) {
    Write-Host ""
    Write-Host "=== $text ===" -ForegroundColor Yellow
}

try {
    Write-Host "========================================" -ForegroundColor Yellow
    Write-Host "=== iModel Data Import - Docker Test ===" -ForegroundColor Yellow
    Write-Host "========================================" -ForegroundColor Yellow

    # -- Step 0: prerequisites ------------------------------------------------
    Write-Section "Step 0: Checking prerequisites"
    docker info *> $null
    if ($LASTEXITCODE -ne 0) {
        throw "Docker is not running. Start Docker Desktop and retry."
    }
    Write-Host "[OK] Docker is available" -ForegroundColor Green

    # -- Step 1: build the agent (TypeScript -> lib/) -------------------------
    Write-Section "Step 1: Building the agent (npm run build)"
    if (-not (Test-Path (Join-Path $agentRoot "node_modules"))) {
        Write-Host "Installing dependencies (npm ci)..."
        npm ci
        if ($LASTEXITCODE -ne 0) { throw "npm ci failed with exit code $LASTEXITCODE" }
    }
    npm run build
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }
    Write-Host "[OK] Agent built" -ForegroundColor Green

    # -- Step 2: build the Docker image ---------------------------------------
    # @bentley/imodeljs-native installs from Bentley's private Azure Artifacts feed, so the
    # container's `npm ci` needs auth. Pass your .npmrc as a BuildKit *secret* (mounted only
    # during npm ci, never stored in an image layer) - the same token your host already uses.
    Write-Section "Step 2: Building Docker image ($Tag)"
    $env:DOCKER_BUILDKIT = "1"
    $npmrc = Join-Path $agentRoot ".npmrc"
    if (-not (Test-Path $npmrc)) { $npmrc = Join-Path $HOME ".npmrc" }
    if (-not (Test-Path $npmrc)) {
        throw "No .npmrc found (looked in '$agentRoot' and '$HOME'). The @bentley feed needs auth - run 'npm install' once locally (or vsts-npm-auth) to generate it."
    }
    Write-Host "Using npm auth from: $npmrc" -ForegroundColor DarkGray
    docker build -f (Join-Path "deploy" "Dockerfile") --secret "id=npmrc,src=$npmrc" -t $Tag .
    if ($LASTEXITCODE -ne 0) { throw "Docker build failed with exit code $LASTEXITCODE" }
    Write-Host "[OK] Image built" -ForegroundColor Green

    # -- Step 3: verify image contents ----------------------------------------
    Write-Section "Step 3: Verifying image contents"

    Write-Host "Checking the agent entrypoint (/app/lib/agent/imodel-import-agent.js):"
    docker run --rm --entrypoint /bin/sh $Tag -c "test -f /app/lib/agent/imodel-import-agent.js"
    if ($LASTEXITCODE -eq 0) {
        Write-Host "[OK] agent entrypoint present" -ForegroundColor Green
    } else {
        throw "Image validation failed: agent entrypoint missing"
    }

    Write-Host "Checking node_modules (/app/node_modules):"
    docker run --rm --entrypoint /bin/sh $Tag -c "test -d /app/node_modules"
    if ($LASTEXITCODE -eq 0) {
        Write-Host "[OK] node_modules present" -ForegroundColor Green
    } else {
        throw "Image validation failed: node_modules missing"
    }

    Write-Host "Checking the iTwin.js native addon (imodeljs-native):"
    docker run --rm --entrypoint /bin/sh $Tag -c "test -d /app/node_modules/@bentley/imodeljs-native"
    if ($LASTEXITCODE -eq 0) {
        Write-Host "[OK] @bentley/imodeljs-native present" -ForegroundColor Green
    } else {
        Write-Host "[WARN] @bentley/imodeljs-native not found (checkpoint open will fail at runtime)" -ForegroundColor Yellow
    }

    Write-Host "Checking for CrashpadHandler (native crash reporter):"
    $crashpad = docker run --rm --entrypoint /bin/sh $Tag -c "find /app/node_modules/@bentley -name 'CrashpadHandler' -type f 2>/dev/null | head -n1"
    if ($crashpad -and $crashpad.Contains("CrashpadHandler")) {
        Write-Host "[OK] CrashpadHandler found" -ForegroundColor Green
    } else {
        Write-Host "[WARN] CrashpadHandler not found (usually fine)" -ForegroundColor Yellow
    }

    # -- Step 4: execution test (simulate the framework) ----------------------
    if (-not $SkipExecution) {
        Write-Section "Step 4: Testing agent execution (.env)"
        $envPath = Join-Path $agentRoot ".env"
        if (-not (Test-Path $envPath)) {
            Write-Host "[WARN] No .env file found - skipping execution test." -ForegroundColor Yellow
            Write-Host "  To run the agent against the console app's staging host:"
            Write-Host "    1. Copy .env.template to .env and fill in credentials + ids"
            Write-Host "    2. Set DIMES_STAGING_URL=http://host.docker.internal:5080"
            Write-Host "    3. In the repo root, run:  dotnet run -- serve"
            Write-Host "    4. Re-run this script, or:"
            Write-Host "         docker run --rm --env-file .env $Tag"
        } else {
            Write-Host "Found .env - starting the agent (15s window to confirm it initializes)..."
            Write-Host "(Ensure the console app is running:  dotnet run -- serve)" -ForegroundColor DarkGray

            # host.docker.internal lets the container reach a console app running on the host.
            $job = Start-Job -ScriptBlock {
                param($envPath, $tag)
                docker run --rm --env-file $envPath `
                    --add-host host.docker.internal:host-gateway `
                    $tag 2>&1 | Select-Object -First 40
            } -ArgumentList $envPath, $Tag

            Start-Sleep -Seconds 15
            $output = Receive-Job -Id $job.Id
            Stop-Job -Id $job.Id -ErrorAction SilentlyContinue
            Remove-Job -Id $job.Id -Force -ErrorAction SilentlyContinue

            $text = ($output | Out-String)
            Write-Host "----- agent output (first lines) -----" -ForegroundColor DarkGray
            Write-Host $text
            Write-Host "--------------------------------------" -ForegroundColor DarkGray

            if ($text -match "checkpoint open" -or $text -match "staged" -or $text -match "Processing \d+ class") {
                Write-Host "[OK] Agent initialized and started processing" -ForegroundColor Green
            } elseif ($text -match "iModel Data Import Service") {
                Write-Host "[OK] Agent started (booted; verify credentials/ids if it did not reach the checkpoint)" -ForegroundColor Green
            } else {
                Write-Host "[WARN] Agent did not reach a clear success marker - check the output above" -ForegroundColor Yellow
                Write-Host "  Common causes: bad credentials, wrong ITWIN_ENV, or DImES host unreachable." -ForegroundColor Yellow
            }
        }
    }

    Write-Section "Done"
    Write-Host "[OK] Build + image checks passed." -ForegroundColor Green
    docker images | Select-String ($Tag.Split(':')[0]) | Select-Object -First 1 | ForEach-Object { Write-Host $_ }
    Write-Host ""
    Write-Host "Run the full local loop:" -ForegroundColor Cyan
    Write-Host "  1. (repo root)  dotnet run -- serve"
    Write-Host "  2. (here)       docker run --rm --env-file .env --add-host host.docker.internal:host-gateway $Tag"
}
finally {
    Pop-Location
}
