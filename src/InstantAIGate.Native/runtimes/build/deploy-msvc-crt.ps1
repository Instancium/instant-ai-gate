#==============================================================================
# Instancium / InstantAIGate — MSVC CRT Delivery & Verification Script
#==============================================================================
# Expected folder layout (same convention as start.ps1):
#   <repo-root>/
#   ├── .git/
#   ├── docs/msvc-crt-manifest.md      <-- Generated verification manifest
#   └── .../runtimes/
#       ├── build/deploy-msvc-crt.ps1  <-- THIS script lives here ($PSScriptRoot)
#       └── win-x64/                   <-- 4 app-local CRT DLLs go here (..\win-x64)
#
# ELI5 (What this script does):
#   llama.dll & friends are compiled with Microsoft's C++ compiler, so at load
#   time they need Microsoft's "runtime plumbing" (CRT) DLLs. Instead of asking
#   every customer to install the VC++ Redistributable, we ship the 4 required
#   CRT DLLs app-local, next to our own DLLs. This script:
#   1. Finds the NEWEST installed MSVC redist via vswhere.exe. Fully
#      version-agnostic: redist folder 14.4x / 14.5x / 14.6x ... and CRT folder
#      names Microsoft.VC143.CRT / VC144 / VC145 ... are all auto-detected.
#   2. Copies EXACTLY 4 files: vcruntime140.dll, vcruntime140_1.dll,
#      msvcp140.dll, concrt140.dll — nothing else.
#   3. Fail-Fast: source/destination SHA-256 must match, and every copied DLL
#      must carry a VALID Windows signature published by Microsoft. Modern
#      MSVC (14.4x+/14.5x) CRT DLLs are CATALOG-signed (.cat registered in the
#      Windows catalog store by the VS/redist installer), older ones are
#      embedded Authenticode-signed — BOTH are accepted, anything else aborts.
#   4. Prints and saves a File / Version / Signature / SHA-256 markdown table
#      into <repo-root>\docs\msvc-crt-manifest.md (or custom -ManifestPath).
#==============================================================================
param(
    # OPTIONAL explicit path to the CRT folder (...\x64\Microsoft.VC14x.CRT).
    # When set, the vswhere auto-search is skipped entirely.
    [string]$CrtDir = "",
    # OPTIONAL explicit path to a VC\Redist\MSVC root. Skips vswhere, but still
    # auto-picks the newest version folder and CRT subfolder inside it.
    [string]$RedistRoot = "",
    # Destination folder for the 4 DLLs, relative to THIS script (runtimes\build).
    [string]$OutputDir = "..\win-x64",
    # OPTIONAL explicit path for the markdown manifest.
    # When empty, auto-resolves to <git-repo-root>\docs\msvc-crt-manifest.md.
    [string]$ManifestPath = ""
)

# Stop immediately if any PowerShell command throws an error.
$ErrorActionPreference = "Stop"

# The ONLY four files we are allowed to ship. Nothing more, nothing less.
$RequiredCrtDlls = @("vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "concrt140.dll")

# Helper: Turn a relative path into a full absolute path anchored to THIS
# script's folder ($PSScriptRoot), never the current terminal dir.
function Resolve-ScriptPath {
    param([Parameter(Mandatory = $true)][string]$Path)
    if ([System.IO.Path]::IsPathRooted($Path)) {
        return [System.IO.Path]::GetFullPath($Path)
    }
    return [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot $Path))
}

# Helper: Walk upward from StartDir until a '.git' entry (dir or worktree file)
# is found so the manifest always lands in the repository's top-level /docs.
function Find-GitRepoRoot {
    param([Parameter(Mandatory = $true)][string]$StartDir)
    $current = [System.IO.Path]::GetFullPath($StartDir)
    while ($current) {
        if (Test-Path (Join-Path $current ".git")) {
            return $current
        }
        $parent = Split-Path $current -Parent
        if (-not $parent -or $parent -eq $current) {
            break
        }
        $current = $parent
    }
    throw "Could not locate repository root ('.git') above '$StartDir'. Pass -ManifestPath explicitly."
}

# Helper: Locate vswhere.exe (ships with the Visual Studio Installer).
function Find-VsWhereExe {
    $candidates = @()
    $pf86 = [Environment]::GetEnvironmentVariable("ProgramFiles(x86)")
    $pf64 = [Environment]::GetEnvironmentVariable("ProgramFiles")
    if ($pf86) { $candidates += Join-Path $pf86 "Microsoft Visual Studio\Installer\vswhere.exe" }
    if ($pf64) { $candidates += Join-Path $pf64 "Microsoft Visual Studio\Installer\vswhere.exe" }
    foreach ($p in $candidates) {
        if (Test-Path $p) { return $p }
    }
    $onPath = Get-Command vswhere.exe -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    throw "vswhere.exe not found. Install Visual Studio Installer, or pass -RedistRoot / -CrtDir explicitly."
}

# Helper: Ask vswhere for EVERY installed VS instance (Community / Pro /
# Enterprise / BuildTools, including prereleases like VS 18 insiders).
function Get-VsInstallationPaths {
    param([Parameter(Mandatory = $true)][string]$VsWhereExe)
    $lines = & $VsWhereExe -all -products * -prerelease -property installationPath
    if ($LASTEXITCODE -ne 0) {
        throw "vswhere failed with exit code $LASTEXITCODE."
    }
    $paths = @($lines | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() })
    if ($paths.Count -eq 0) {
        throw "vswhere returned no Visual Studio instances. Pass -RedistRoot / -CrtDir explicitly."
    }
    return $paths
}

# Helper: Collect all redist VERSION folders (14.4x.x, 14.5x.x, ...) under the
# given VC\Redist\MSVC roots. Names are validated as parseable versions so
# random folders can never win the 'newest' race.
function Get-RedistVersionDirs {
    param([Parameter(Mandatory = $true)][string[]]$Roots)
    $dirs = @()
    foreach ($root in $Roots) {
        if (Test-Path $root) {
            $dirs += @(Get-ChildItem -Path $root -Directory |
                Where-Object { $_.Name -match '^\d+(\.\d+)+$' })
        }
    }
    if ($dirs.Count -eq 0) {
        throw "No MSVC redist version folders found under: $($Roots -join '; ')"
    }
    return $dirs
}

# Helper: Which of the 4 mandatory DLLs are missing from a CRT folder?
function Get-MissingCrtDlls {
    param([Parameter(Mandatory = $true)][string]$Folder)
    return @($RequiredCrtDlls | Where-Object { -Not (Test-Path (Join-Path $Folder $_)) })
}

# Helper: Pick the newest redist version that contains a COMPLETE x64 CRT set.
# ELI5: We never hardcode 'Microsoft.VC143.CRT' — Microsoft renames it when the
# toolset major changes (143 -> 144 -> 145 ...). Wildcard + numeric sort keeps
# this script working forever without edits.
function Select-CrtSource {
    param([Parameter(Mandatory = $true)][System.IO.DirectoryInfo[]]$VersionDirs)
    $sortedVersions = @($VersionDirs | Sort-Object -Property { [version]$_.Name } -Descending)
    foreach ($vd in $sortedVersions) {
        $x64 = Join-Path $vd.FullName "x64"
        if (-Not (Test-Path $x64)) { continue }
        $crtFolders = @(Get-ChildItem -Path $x64 -Directory -Filter "Microsoft.VC*.CRT" |
            Sort-Object -Property { [int]($_.Name -replace '\D', '') } -Descending)
        foreach ($crt in $crtFolders) {
            if ((Get-MissingCrtDlls $crt.FullName).Count -eq 0) {
                return $crt.FullName
            }
        }
    }
    throw "No complete x64 Microsoft.VC*.CRT folder (all 4 DLLs) found in any installed MSVC redist. Pass -CrtDir explicitly."
}

# Helper: Copy EXACTLY the 4 allowed DLLs and prove copy integrity by comparing
# SHA-256 of source and destination. Returns manifest rows.
function Copy-AndHashCrtDlls {
    param(
        [Parameter(Mandatory = $true)][string]$SourceDir,
        [Parameter(Mandatory = $true)][string]$DestDir
    )
    $rows = @()
    foreach ($dll in $RequiredCrtDlls) {
        $src = Join-Path $SourceDir $dll
        $dst = Join-Path $DestDir $dll
        Copy-Item -Path $src -Destination $dst -Force
        $srcHash = (Get-FileHash -Path $src -Algorithm SHA256).Hash
        $dstHash = (Get-FileHash -Path $dst -Algorithm SHA256).Hash
        if ($srcHash -ne $dstHash) {
            Remove-Item -Path $dst -Force
            throw "Copy integrity check failed for '$dll': source and destination SHA-256 differ. Bad copy removed."
        }
        $rows += [pscustomobject]@{
            File    = $dll
            Version = (Get-Item $dst).VersionInfo.FileVersion
            Sha256  = $dstHash
        }
    }
    return $rows
}

# Helper: Fail-Fast Windows signature gate. Returns the signature type.
# ELI5 / WHY TWO TYPES:
#   - 'Authenticode' = signature embedded inside the DLL (older MSVC redists).
#   - 'Catalog'      = the DLL hash is covered by a Microsoft-signed .cat
#                      catalog registered in the Windows catalog store by the
#                      VS / VC-redist installer. Modern MSVC (14.4x+, 14.5x)
#                      CRT DLLs ship THIS way, with no embedded signature.
#   Both are legitimate Microsoft signatures; Status must be Valid (trusted
#   chain) in either case. NOTE: catalog trust is verified against the LOCAL
#   machine's catalog store. On a clean customer PC without VS/redist the same
#   file may report NotSigned — expected for app-local CRT, the Windows loader
#   does not require a signature to load it. That is exactly why the manifest
#   records the signature type observed on the BUILD machine.
function Assert-MicrosoftSignature {
    param([Parameter(Mandatory = $true)][string]$FilePath)
    $leaf = Split-Path $FilePath -Leaf
    $sig = Get-AuthenticodeSignature -FilePath $FilePath
    if ($sig.Status -ne "Valid") {
        Remove-Item -Path $FilePath -Force
        throw "Signature check failed for '$leaf': Status=$($sig.Status) ($($sig.StatusMessage)). File removed from deploy dir."
    }
    if ($sig.SignatureType -notin @("Authenticode", "Catalog")) {
        Remove-Item -Path $FilePath -Force
        throw "Signature check failed for '$leaf': SignatureType=$($sig.SignatureType) (expected Authenticode or Catalog). File removed."
    }
    $subject = if ($sig.SignerCertificate) { $sig.SignerCertificate.Subject } else { "" }
    # Embedded Microsoft binaries: CN=Microsoft Corporation.
    # Catalog signer: CN=Microsoft Windows (system catalogs) or
    # CN=Microsoft Corporation (VS catalogs), always O=Microsoft Corporation.
    $isMicrosoft = ($subject -match '^CN=(Microsoft Corporation|Microsoft Windows)(,|$)') -and
                   ($subject -match 'O=Microsoft Corporation')
    if (-not $isMicrosoft) {
        Remove-Item -Path $FilePath -Force
        throw "Publisher check failed for '$leaf': signer is '$subject' (expected Microsoft Corporation / Microsoft Windows, O=Microsoft Corporation). File removed."
    }
    return $sig.SignatureType
}

# Helper: Print a human table + a markdown block for THIRD-PARTY-NOTICES.md,
# and save the markdown manifest to the resolved target path.
function Write-CrtManifest {
    param(
        [Parameter(Mandatory = $true)][object[]]$Rows,
        [Parameter(Mandatory = $true)][string]$SourceDir,
        [Parameter(Mandatory = $true)][string]$ManifestFile
    )
    # SourceDir = ...\MSVC\<version>\x64\Microsoft.VCxxx.CRT -> two levels up.
    $redistVersion = Split-Path (Split-Path $SourceDir -Parent) -Leaf
    $md = @()
    $md += "### Microsoft Visual C++ Runtime (app-local, Windows x64)"
    $md += ""
    $md += "- Redist version: ``$redistVersion``"
    $md += "- Source: ``$SourceDir``"
    $md += "- Verified (UTC): $([DateTime]::UtcNow.ToString('yyyy-MM-dd HH:mm:ss'))"
    $md += "- Signature: Windows Authenticode (embedded) or Catalog (.cat), Status=Valid,"
    $md += "  signer=Microsoft Corporation / Microsoft Windows (O=Microsoft Corporation)."
    $md += "  Catalog trust is verified on the build machine's Windows catalog store."
    $md += ""
    $md += "| File | Version | Signature | SHA-256 |"
    $md += "| --- | --- | --- | --- |"
    foreach ($r in $Rows) {
        $md += "| $($r.File) | $($r.Version) | $($r.Signature) | $($r.Sha256) |"
    }

    $manifestDir = Split-Path $ManifestFile -Parent
    if ($manifestDir) {
        New-Item -ItemType Directory -Force -Path $manifestDir | Out-Null
    }
    Set-Content -Path $ManifestFile -Value $md -Encoding UTF8

    Write-Host ($Rows | Format-Table -AutoSize | Out-String)
    Write-Host "Markdown block for THIRD-PARTY-NOTICES.md:" -ForegroundColor Cyan
    Write-Host ($md -join [Environment]::NewLine)
    Write-Host "Manifest saved: $ManifestFile" -ForegroundColor DarkGreen
}

# Resolve all paths BEFORE doing any work so we never get lost.
$ResolvedOutputDir = Resolve-ScriptPath $OutputDir
if ($ManifestPath) {
    $ResolvedManifestPath = Resolve-ScriptPath $ManifestPath
} else {
    $RepoRoot = Find-GitRepoRoot -StartDir $PSScriptRoot
    $ResolvedManifestPath = Join-Path $RepoRoot "docs\msvc-crt-manifest.md"
}

Write-Host "Resolved paths:" -ForegroundColor DarkCyan
Write-Host "  Script dir   : $PSScriptRoot"
Write-Host "  Output dir   : $ResolvedOutputDir"
Write-Host "  Manifest file: $ResolvedManifestPath"

# 1. Locate the CRT source folder (explicit path wins over auto-search).
Write-Host "[1/4] Locating Microsoft.VC*.CRT x64 source..." -ForegroundColor Cyan
if ($CrtDir) {
    $CrtSource = Resolve-ScriptPath $CrtDir
    $missing = Get-MissingCrtDlls $CrtSource
    if ($missing.Count -gt 0) {
        throw "Explicit -CrtDir '$CrtSource' is missing required DLLs: $($missing -join ', ')"
    }
} else {
    if ($RedistRoot) {
        $roots = @(Resolve-ScriptPath $RedistRoot)
    } else {
        $vswhere = Find-VsWhereExe
        Write-Host "  vswhere    : $vswhere"
        $roots = @(Get-VsInstallationPaths $vswhere | ForEach-Object { Join-Path $_ "VC\Redist\MSVC" })
    }
    $CrtSource = Select-CrtSource (Get-RedistVersionDirs $roots)
}
Write-Host "  CRT source : $CrtSource" -ForegroundColor DarkGreen

# 2. Copy EXACTLY 4 DLLs + integrity hash comparison.
Write-Host "[2/4] Copying 4 app-local CRT DLLs to $ResolvedOutputDir..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $ResolvedOutputDir | Out-Null
$ManifestRows = Copy-AndHashCrtDlls -SourceDir $CrtSource -DestDir $ResolvedOutputDir

# 3. Fail-Fast signature + publisher verification on the COPIED files
#    (we verify exactly what we are about to ship, not the source).
Write-Host "[3/4] Verifying Windows signatures (Microsoft Corporation / Microsoft Windows)..." -ForegroundColor Cyan
foreach ($row in $ManifestRows) {
    $sigType = Assert-MicrosoftSignature -FilePath (Join-Path $ResolvedOutputDir $row.File)
    $row | Add-Member -NotePropertyName Signature -NotePropertyValue $sigType -Force
    Write-Host "  OK: $($row.File) (Valid, $sigType, Microsoft)" -ForegroundColor DarkGreen
}

# 4. Manifest table for THIRD-PARTY-NOTICES.md.
Write-Host "[4/4] Generating verification manifest..." -ForegroundColor Cyan
Write-CrtManifest -Rows $ManifestRows -SourceDir $CrtSource -ManifestFile $ResolvedManifestPath

Write-Host "MSVC CRT delivery completed: 4/4 DLLs copied, hash-verified and Microsoft-signed." -ForegroundColor Green