#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Unified verification, G-Sync audit, and GPU benchmark runner for InkStone Windows.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$VerifyOnly,
    [switch]$BenchOnly,
    [switch]$AuditOnly,
    [switch]$SkipBench,
    [switch]$SkipAppBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Enforce UTF-8 for console I/O and redirected streams
[Console]::InputEncoding = [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$RepoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$CoreDir = Join-Path $RepoRoot 'core'
$CoreManifest = Join-Path $CoreDir 'Cargo.toml'

function Find-DxcExecutable {
    if ($env:INKSTONE_DXC -and (Test-Path -LiteralPath $env:INKSTONE_DXC)) {
        return $env:INKSTONE_DXC
    }

    $preferred = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\dxc.exe'
    if (Test-Path -LiteralPath $preferred) {
        return $preferred
    }

    $kitsRoot = 'C:\Program Files (x86)\Windows Kits\10\bin'
    if (Test-Path -LiteralPath $kitsRoot) {
        $found = Get-ChildItem -LiteralPath $kitsRoot -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending |
            ForEach-Object { Join-Path $_.FullName 'x64\dxc.exe' } |
            Where-Object { Test-Path -LiteralPath $_ } |
            Select-Object -First 1
        if ($found) { return $found }
    }

    $cmd = Get-Command 'dxc.exe' -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    throw 'Unable to locate dxc.exe. Install Windows 11 SDK (10.0.26100.0) or set INKSTONE_DXC.'
}

function Invoke-Checked {
    param(
        [Parameter(Mandatory)] [string]$FilePath,
        [Parameter(Mandatory)] [string[]]$ArgumentList,
        [string]$WorkingDirectory = $RepoRoot
    )
    Write-Host ">> $FilePath $($ArgumentList -join ' ')" -ForegroundColor Cyan
    Push-Location -LiteralPath $WorkingDirectory
    try {
        & $FilePath @ArgumentList
        if ($LASTEXITCODE -ne 0) {
            throw "Command failed with exit code ${LASTEXITCODE}: $FilePath $($ArgumentList -join ' ')"
        }
    }
    finally {
        Pop-Location
    }
}

$dxcPath = Find-DxcExecutable
$env:INKSTONE_DXC = $dxcPath

Write-Host "InkStone Windows Test & Benchmark Suite ($Configuration)" -ForegroundColor Green
Write-Host "  RepoRoot : $RepoRoot"
Write-Host "  DXC      : $dxcPath"

$cargoFlags = @('--locked', '--manifest-path', $CoreManifest)
if ($Configuration -eq 'Release') {
    $cargoFlags += '--release'
}

if (-not $BenchOnly -and -not $AuditOnly) {
    & (Join-Path $PSScriptRoot 'check-governance.ps1')
    if ($LASTEXITCODE -ne 0) {
        throw "Engineering governance checks failed with exit code $LASTEXITCODE."
    }

    Invoke-Checked -FilePath 'cargo' -ArgumentList (@('test') + $cargoFlags + @('--workspace'))

    $testsProj = Join-Path $RepoRoot 'app\InkStone.Tests\InkStone.Tests.csproj'
    $appProj = Join-Path $RepoRoot 'app\InkStone.App\InkStone.App.csproj'
    if ((Test-Path -LiteralPath $testsProj) -or (-not $SkipAppBuild -and (Test-Path -LiteralPath $appProj))) {
        Invoke-Checked -FilePath 'cargo' -ArgumentList (@('build') + $cargoFlags + @('-p', 'inkstone-ffi'))
    }
    if (-not $SkipAppBuild -and (Test-Path -LiteralPath $appProj)) {
        Invoke-Checked -FilePath 'dotnet' -ArgumentList @(
            'build', $appProj,
            '-c', $Configuration,
            '-p:Platform=x64',
            '--verbosity', 'minimal'
        )
    }
    if (Test-Path -LiteralPath $testsProj) {
        Invoke-Checked -FilePath 'dotnet' -ArgumentList @(
            'test', $testsProj,
            '-c', $Configuration,
            '-p:Platform=x64',
            '--verbosity', 'minimal'
        )
    }
}

$benchArgs = @('run') + $cargoFlags + @('-p', 'inkstone-bench', '--')
if ($AuditOnly) {
    $benchArgs += '--audit-gsync'
}
elseif ($BenchOnly) {
    $benchArgs += '--bench'
}
elseif ($VerifyOnly -or $SkipBench) {
    $benchArgs += @('--verify', '--audit-gsync')
}
else {
    $benchArgs += '--all'
}

Invoke-Checked -FilePath 'cargo' -ArgumentList $benchArgs

Write-Host 'All selected InkStone tests and checks passed.' -ForegroundColor Green
