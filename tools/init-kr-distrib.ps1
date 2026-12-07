#requires -Version 5.1
<#
.SYNOPSIS
    Creates the pulip/dalamud-distrib repository layout used by the KR CI.

.DESCRIPTION
    The deploy_kr job in Dalamud publishes kr/latest.zip and kr/version into a
    separate repository. This script seeds that repository (README + .nojekyll),
    optionally wires the remote and pushes the first commit. CI creates the kr/
    directory on the first successful build.

.EXAMPLE
    .\tools\init-kr-distrib.ps1 -Path C:\dev\dalamud-distrib `
        -Remote git@github.com:pulip/dalamud-distrib.git
#>
param(
    [Parameter(Mandatory = $true)]
    [string] $Path,

    # SSH URL of the distrib repository. Omit to only create the local layout.
    [string] $Remote = "",

    [string] $Branch = "main"
)

$ErrorActionPreference = "Stop"

$template = Join-Path $PSScriptRoot "kr-distrib-template"
if (-not (Test-Path $template)) {
    throw "Template not found: $template"
}

New-Item -ItemType Directory -Force -Path $Path | Out-Null
$Path = (Resolve-Path $Path).Path

foreach ($file in @("README.md", ".nojekyll")) {
    $source = Join-Path $template $file
    $target = Join-Path $Path $file
    if (-not (Test-Path $target)) {
        Copy-Item $source $target
        Write-Host "created $file"
    }
}

Push-Location $Path
try {
    if (-not (Test-Path (Join-Path $Path ".git"))) {
        git init -b $Branch | Out-Null
    }

    if (-not (git config user.name)) { git config user.name "Dalamud KR" }
    if (-not (git config user.email)) { git config user.email "dalamud-kr@users.noreply.github.com" }

    if ($Remote) {
        $existing = git remote get-url origin 2>$null
        if ($existing) {
            git remote set-url origin $Remote
        } else {
            git remote add origin $Remote
        }
    }

    git add .
    git commit -m "Initial KR dalamud-distrib" 2>$null

    if ($Remote) {
        git push -u origin $Branch
    }
}
finally {
    Pop-Location
}

Write-Host ""
Write-Host "Next steps:"
Write-Host "  1. Create the repository on GitHub (public, branch '$Branch')."
Write-Host "  2. Settings -> Pages -> Deploy from a branch -> '$Branch' / root."
Write-Host '  3. Generate a deploy key: ssh-keygen -t ed25519 -f dalamud-kr-deploy -N ""'
Write-Host "     - public key -> distrib repo Settings -> Deploy keys (write access)"
Write-Host "     - private key -> Dalamud repo secret DEPLOY_SSH"
Write-Host "  4. Push the kr branch; deploy_kr creates kr/latest.zip + kr/version."
