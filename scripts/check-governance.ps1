#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Enforces InkStone Windows engineering governance invariants:
    1. Version parity (InkStone.App.csproj, core/Cargo.toml, app.manifest, THIRD-PARTY-NOTICES.txt)
    2. OS floor single source of truth (TargetPlatformMinVersion <-> installer/InkStone.iss MinVersion)
    3. FFI 3-way parity (inkstone-ffi Rust exports <-> inkstone_core.h <-> C# LibraryImport + ABI version)
    4. Pen-input boundary isolation (WinUiPenInput / NativePenSurface / NativeUiPen*)
    5. Installer localization/artwork assets & C# test hygiene
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

[Console]::InputEncoding = [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$RepoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$failures = [System.Collections.Generic.List[string]]::new()

function Add-Failure([string]$Message) {
    $failures.Add($Message)
    Write-Host "FAIL: $Message" -ForegroundColor Red
}

function Write-Pass([string]$Message) {
    Write-Host "PASS: $Message" -ForegroundColor Green
}

function Get-RelativeUnixPath([string]$BaseDir, [string]$FullPath) {
    $baseNorm = (Resolve-Path -LiteralPath $BaseDir).Path.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    $fullNorm = (Resolve-Path -LiteralPath $FullPath).Path
    if ($fullNorm.StartsWith($baseNorm, [StringComparison]::OrdinalIgnoreCase)) {
        return $fullNorm.Substring($baseNorm.Length).Replace('\', '/')
    }
    return $fullNorm.Replace('\', '/')
}

function Get-ParameterCount([string]$ParamList) {
    $clean = $ParamList.Trim()
    if ($clean -eq '' -or $clean -eq 'void') { return 0 }
    # Remove C# parameter attributes such as [MarshalAs(...)] before counting commas
    $clean = [regex]::Replace($clean, '\[[^\]]*\]', '')
    $clean = $clean.Trim().TrimEnd(',')
    if ($clean -eq '') { return 0 }
    return ($clean -split ',').Count
}

# ============================================================================
# 1. Version Parity
# ============================================================================
$csprojPath = Join-Path $RepoRoot 'app\InkStone.App\InkStone.App.csproj'
$manifestPath = Join-Path $RepoRoot 'app\InkStone.App\app.manifest'
$cargoTomlPath = Join-Path $RepoRoot 'core\Cargo.toml'
$noticesPath = Join-Path $RepoRoot 'THIRD-PARTY-NOTICES.txt'

$appVersion = (Select-Xml -LiteralPath $csprojPath -XPath '/Project/PropertyGroup/Version' |
    Select-Object -First 1 | ForEach-Object { $_.Node.InnerText.Trim() })
if ($appVersion -notmatch '^\d+\.\d+\.\d+$') {
    Add-Failure "app/InkStone.App/InkStone.App.csproj <Version> must be a 3-part SemVer (got '$appVersion')."
}

$versionOk = $true
# core/Cargo.toml [workspace.package] version
$cargoVersion = $null
$inWorkspacePkg = $false
foreach ($line in Get-Content -LiteralPath $cargoTomlPath -Encoding UTF8) {
    $trimmed = $line.Trim()
    if ($trimmed -match '^\[(.+)\]$') {
        $inWorkspacePkg = ($Matches[1].Trim() -eq 'workspace.package')
        continue
    }
    if ($inWorkspacePkg -and $trimmed -match '^version\s*=\s*"([^"]+)"') {
        $cargoVersion = $Matches[1].Trim()
        break
    }
}
if ($cargoVersion -ne $appVersion) {
    Add-Failure "Version mismatch: InkStone.App.csproj='$appVersion' vs core/Cargo.toml [workspace.package]='$cargoVersion'."
    $versionOk = $false
}

# app.manifest assemblyIdentity version
$manifestContent = Get-Content -Raw -LiteralPath $manifestPath -Encoding UTF8
$manifestVersion = if ($manifestContent -match '<assemblyIdentity[^>]*\bversion="([^"]+)"') { $Matches[1] } else { $null }
$expectedManifestVersion = "$appVersion.0"
if ($manifestVersion -ne $expectedManifestVersion) {
    Add-Failure "Version mismatch: InkStone.App.csproj='$appVersion' expects app.manifest='$expectedManifestVersion', got '$manifestVersion'."
    $versionOk = $false
}

# THIRD-PARTY-NOTICES.txt header version
$noticesHeader = (Get-Content -LiteralPath $noticesPath -TotalCount 10 -Encoding UTF8) -join "`n"
$noticesVersion = if ($noticesHeader -match 'Third-party notices for v(\d+\.\d+\.\d+)') { $Matches[1] } else { $null }
if ($noticesVersion -ne $appVersion) {
    Add-Failure "Version mismatch: InkStone.App.csproj='$appVersion' vs THIRD-PARTY-NOTICES.txt header='$noticesVersion'."
    $versionOk = $false
}

if ($versionOk -and $appVersion -match '^\d+\.\d+\.\d+$') {
    Write-Pass "Version parity verified at v$appVersion (csproj, Cargo.toml, app.manifest, THIRD-PARTY-NOTICES.txt)."
}

# ============================================================================
# 2. Minimum OS Floor Single Source of Truth
# ============================================================================
$issPath = Join-Path $RepoRoot 'installer\InkStone.iss'
$rawMinOs = (Select-Xml -LiteralPath $csprojPath -XPath '/Project/PropertyGroup/TargetPlatformMinVersion' |
    Select-Object -First 1 | ForEach-Object { $_.Node.InnerText.Trim() })
$osOk = $true
if ($rawMinOs -notmatch '^(\d+\.\d+\.\d+)(?:\.0)?$') {
    Add-Failure "InkStone.App.csproj <TargetPlatformMinVersion> has unexpected format: '$rawMinOs'."
    $osOk = $false
} else {
    $expectedMinOs = $Matches[1]
    $issContent = Get-Content -Raw -LiteralPath $issPath -Encoding UTF8
    $issDefinedMin = if ($issContent -match '(?m)^\s*#define\s+MinOsVersion\s+"([^"]+)"') { $Matches[1] } else { $null }
    $issLiteralMin = if ($issContent -match '(?m)^\s*MinVersion\s*=\s*([^\r\n]+)') { $Matches[1].Trim() } else { $null }

    if ($issLiteralMin -eq '{#MinOsVersion}') {
        if ($issDefinedMin -ne $expectedMinOs) {
            Add-Failure "OS floor mismatch: InkStone.App.csproj TargetPlatformMinVersion='$rawMinOs' ($expectedMinOs) vs installer/InkStone.iss default MinOsVersion='$issDefinedMin'."
            $osOk = $false
        }
    } elseif ($issLiteralMin -ne $expectedMinOs) {
        Add-Failure "OS floor mismatch: InkStone.App.csproj TargetPlatformMinVersion='$rawMinOs' ($expectedMinOs) vs installer/InkStone.iss MinVersion='$issLiteralMin'."
        $osOk = $false
    }
}
if ($osOk) {
    Write-Pass "Minimum OS floor SSOT verified at $expectedMinOs (TargetPlatformMinVersion <-> installer/InkStone.iss)."
}

# ============================================================================
# 3. FFI 3-Way Parity + ABI Version
# ============================================================================
$ffiSrcDir = Join-Path $RepoRoot 'core\crates\inkstone-ffi\src'
$headerPath = Join-Path $RepoRoot 'core\crates\inkstone-ffi\include\inkstone_core.h'
$nativeDir = Join-Path $RepoRoot 'app\InkStone.App\Native'
$csUnboundAllowlist = @('inkstone_stroke_push_samples')

$ffiOk = $true

# 3a. ABI version equality
$headerText = Get-Content -Raw -LiteralPath $headerPath -Encoding UTF8
$ffiTypesText = Get-Content -Raw -LiteralPath (Join-Path $ffiSrcDir 'ffi_types.rs') -Encoding UTF8
$nativeCsText = Get-Content -Raw -LiteralPath (Join-Path $nativeDir 'InkStoneNative.cs') -Encoding UTF8

$abiH = if ($headerText -match '#define\s+INKSTONE_ABI_VERSION\s+(\d+)u?') { $Matches[1] } else { $null }
$abiRs = if ($ffiTypesText -match 'pub\s+const\s+INKSTONE_ABI_VERSION\s*:\s*u32\s*=\s*(\d+)\s*;') { $Matches[1] } else { $null }
$abiCs = if ($nativeCsText -match 'public\s+const\s+uint\s+ExpectedAbiVersion\s*=\s*(\d+)\s*;') { $Matches[1] } else { $null }

if (-not $abiH -or $abiH -ne $abiRs -or $abiH -ne $abiCs) {
    Add-Failure "ABI version mismatch: inkstone_core.h=$abiH, ffi_types.rs=$abiRs, InkStoneNative.cs=$abiCs."
    $ffiOk = $false
}

# 3b. Rust exports
$rsFns = @{}
foreach ($f in Get-ChildItem -LiteralPath $ffiSrcDir -Filter '*.rs') {
    $text = Get-Content -Raw -LiteralPath $f.FullName -Encoding UTF8
    $ms = [regex]::Matches($text, '(?ms)#\[no_mangle\]\s*pub\s+(?:unsafe\s+)?extern\s+"C"\s+fn\s+([a-zA-Z0-9_]+)\s*\(([^)]*)\)')
    foreach ($m in $ms) {
        $name = $m.Groups[1].Value
        $rsFns[$name] = Get-ParameterCount $m.Groups[2].Value
    }
}

# 3c. C header declarations
$hFns = @{}
$hMs = [regex]::Matches($headerText, '(?ms)^\s*INKSTONE_API\s+[^;]*?\b(inkstone_[a-zA-Z0-9_]+)\s*\(([^;]*?)\)\s*;')
foreach ($m in $hMs) {
    $name = $m.Groups[1].Value
    $hFns[$name] = Get-ParameterCount $m.Groups[2].Value
}

# 3d. C# LibraryImport / DllImport bindings (supporting EntryPoint aliasing)
$csFns = @{}
foreach ($f in Get-ChildItem -LiteralPath $nativeDir -Filter 'InkStoneNative*.cs') {
    $text = Get-Content -Raw -LiteralPath $f.FullName -Encoding UTF8
    $ms = [regex]::Matches($text, '(?ms)\[(?:LibraryImport|DllImport)\(([^\]]+)\)\]\s*(?:\[[^\]]+\]\s*)*(?:public|internal|private)\s+static\s+(?:extern|partial)\s+[^\(\r\n]+?\s+([a-zA-Z0-9_]+)\s*\(([^;]*?)\)\s*;')
    foreach ($m in $ms) {
        $attrArgs = $m.Groups[1].Value
        if ($attrArgs -notmatch '\bDllName\b|"inkstone_core(?:\.dll)?"') { continue }
        $symbol = if ($attrArgs -match 'EntryPoint\s*=\s*"([^"]+)"') { $Matches[1] } else { $m.Groups[2].Value }
        $csFns[$symbol] = Get-ParameterCount $m.Groups[3].Value
    }
}

foreach ($sym in ($rsFns.Keys | Sort-Object)) {
    if (-not $hFns.ContainsKey($sym)) {
        Add-Failure "FFI parity: Rust export '$sym' is missing from inkstone_core.h."
        $ffiOk = $false
    } elseif ($hFns[$sym] -ne $rsFns[$sym]) {
        Add-Failure "FFI parity: '$sym' param count mismatch (Rust=$($rsFns[$sym]), inkstone_core.h=$($hFns[$sym]))."
        $ffiOk = $false
    }

    if (-not $csFns.ContainsKey($sym) -and ($sym -notin $csUnboundAllowlist)) {
        Add-Failure "FFI parity: Rust export '$sym' is not bound in InkStoneNative*.cs (and not in allowlist)."
        $ffiOk = $false
    }
}

foreach ($sym in ($hFns.Keys | Sort-Object)) {
    if (-not $rsFns.ContainsKey($sym)) {
        Add-Failure "FFI parity: inkstone_core.h declares '$sym' but inkstone-ffi does not export it."
        $ffiOk = $false
    }
}

foreach ($sym in ($csFns.Keys | Sort-Object)) {
    if (-not $rsFns.ContainsKey($sym)) {
        Add-Failure "FFI parity: InkStoneNative*.cs binds '$sym' but inkstone-ffi does not export it."
        $ffiOk = $false
    } elseif ($csFns[$sym] -ne $rsFns[$sym]) {
        Add-Failure "FFI parity: '$sym' param count mismatch (Rust=$($rsFns[$sym]), C#=$($csFns[$sym]))."
        $ffiOk = $false
    }
}

if ($ffiOk) {
    Write-Pass "FFI 3-way parity verified (ABI v$abiH; Rust=$($rsFns.Count), Header=$($hFns.Count), C#=$($csFns.Count), allowlist=$($csUnboundAllowlist.Count))."
}

# ============================================================================
# 4. Pen-Input Boundary Isolation
# ============================================================================
$appDir = Join-Path $RepoRoot 'app\InkStone.App'
$receivers = @{
    WinUiPenInput = @('Controls/Input/WinUiPenInput.cs')
    NativePenSurface = @('Controls/Input/NativePenSurface.cs', 'Controls/Input/NativePenSurface.Touch.cs')
}
$sourceFiles = @(
    Get-ChildItem -LiteralPath $appDir -File -Filter '*.cs'
    Get-ChildItem -LiteralPath $appDir -Directory | Where-Object { $_.Name -notin 'bin', 'obj' } | ForEach-Object {
        Get-ChildItem -LiteralPath $_.FullName -Recurse -File -Filter '*.cs'
    }
)
$penOk = $true
foreach ($file in $sourceFiles) {
    $relative = Get-RelativeUnixPath $appDir $file.FullName
    if ($relative -eq 'Controls/CanvasControl.PenInput.cs') { continue }
    $source = Get-Content -Raw -LiteralPath $file.FullName -Encoding UTF8
    foreach ($receiver in $receivers.Keys) {
        if ($relative -notin $receivers[$receiver] -and $source -match "\b$receiver\b") {
            Add-Failure "$relative depends on $receiver outside its input boundary."
            $penOk = $false
        }
    }
    if ($relative -notlike 'Controls/Input/*' -and $relative -notlike '*.NativePen.cs' -and
        $source -match '\bNativeUiPen(?:Surface|Actions|Bindings)\b') {
        Add-Failure "$relative depends on the native UI pen receiver outside compatibility code."
        $penOk = $false
    }
    if ($relative -like 'Controls/Input/NativeUiPen*.cs' -and
        $source -match '\b(?:CanvasControl|ColorWheelControl|GradientRampControl|LayersPanel|BrushStudioPanel|ColorStudioPanel|GradientPanel|StudioView|FloatingPanelWindow)\b') {
        Add-Failure "$relative depends on an application view or control instead of NativeUiPenBindings."
        $penOk = $false
    }
}
if ($penOk) {
    Write-Pass "Pen-input boundary isolation verified."
}

# ============================================================================
# 5. Installer Assets & Test Hygiene
# ============================================================================
$hygieneOk = $true

$zhIslPath = Join-Path $RepoRoot 'installer\Languages\ChineseSimplified.isl'
if (-not (Test-Path -LiteralPath $zhIslPath -PathType Leaf)) {
    Add-Failure "Missing installer localization file: installer/Languages/ChineseSimplified.isl."
    $hygieneOk = $false
} else {
    $islBytes = [IO.File]::ReadAllBytes($zhIslPath)
    if ($islBytes.Length -lt 3 -or $islBytes[0] -ne 0xEF -or $islBytes[1] -ne 0xBB -or $islBytes[2] -ne 0xBF) {
        Add-Failure "installer/Languages/ChineseSimplified.isl must be UTF-8 with BOM for Inno Setup 6 Unicode."
        $hygieneOk = $false
    }
}

$requiredWizardAssets = @(
    'installer\Assets\WizardImage.bmp',
    'installer\Assets\WizardImage-125.bmp',
    'installer\Assets\WizardImage-150.bmp',
    'installer\Assets\WizardImage-200.bmp',
    'installer\Assets\WizardSmallImage.bmp',
    'installer\Assets\WizardSmallImage-125.bmp',
    'installer\Assets\WizardSmallImage-150.bmp',
    'installer\Assets\WizardSmallImage-200.bmp'
)
foreach ($relAsset in $requiredWizardAssets) {
    $assetFull = Join-Path $RepoRoot $relAsset
    if (-not (Test-Path -LiteralPath $assetFull -PathType Leaf) -or (Get-Item -LiteralPath $assetFull).Length -lt 1024) {
        Add-Failure "Missing or invalid installer wizard asset: $relAsset."
        $hygieneOk = $false
    }
}

$testsDir = Join-Path $RepoRoot 'app\InkStone.Tests'
if (Test-Path -LiteralPath $testsDir) {
    $testCsFiles = Get-ChildItem -LiteralPath $testsDir -Recurse -File -Filter '*.cs' |
        Where-Object { $_.FullName -notmatch '\\(bin|obj|TestResults)\\' }
    foreach ($tf in $testCsFiles) {
        $text = Get-Content -Raw -LiteralPath $tf.FullName -Encoding UTF8
        if ($text -match '(?i)"Feedback"|Feedback[/\\]') {
            $rel = Get-RelativeUnixPath $RepoRoot $tf.FullName
            Add-Failure "Test hygiene violation: $rel contains hardcoded author-local 'Feedback' path."
            $hygieneOk = $false
        }
    }
}

if ($hygieneOk) {
    Write-Pass "Installer assets (ChineseSimplified.isl + 8 HiDPI BMPs) and C# test hygiene verified."
}

if ($failures.Count -gt 0) {
    Write-Host "`nGovernance check failed with $($failures.Count) issue(s)." -ForegroundColor Red
    exit 1
}

Write-Host "`nAll InkStone engineering governance checks passed." -ForegroundColor Green
exit 0
