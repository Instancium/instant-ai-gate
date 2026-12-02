#==============================================================================
# Instancium / InstantAIGate — Portable Windows x64 Build Script for llama.cpp
#==============================================================================
# Expected folder layout:
#   runtimes/
#   ├── build/start.ps1   <-- THIS script lives here ($PSScriptRoot)
#   ├── llama.cpp/        <-- Source repo is ONE level up (..\llama.cpp)
#   └── win-x64/          <-- Final DLLs go ONE level up (..\win-x64)
#
# ELI5 (What this script does):
#   Imagine we are building a car engine (llama.cpp) that must run on ANY
#   64-bit Windows computer (Intel/AMD x86-64) — from a gaming PC with a GPU
#   to an old office laptop with no graphics card at all.
#   This script:
#   1. Uses (or clones) the exact stable blueprint of the engine (v0.4.0) in
#      the parent 'runtimes\llama.cpp' folder.
#   2. Builds the engine as modular plug-in .dll files so it never crashes if
#      a computer has no GPU drivers or lacks newer CPU instructions.
#   3. Copies ONLY the required .dll files into 'runtimes\win-x64' and runs a
#      quick safety check before finishing.
#==============================================================================
param(
    # Official home of llama.cpp (it moved from 'ggerganov' to 'ggml-org').
    [string]$RepoUrl = "https://github.com/ggml-org/llama.cpp",
    # Exact stable release tag. Never use 'master' here — a surprise update
    # could change C struct layouts and crash InstantAIGate.Native P/Invoke.
    [string]$Tag = "v0.4.0",
    # Path to the llama.cpp source folder, relative to THIS script (runtimes\build).
    [string]$RepoDir = "..\llama.cpp",
    # Subfolder inside llama.cpp where CMake puts temporary build files.
    [string]$BuildDir = "build",
    # Path to the final .dll output folder, relative to THIS script (runtimes\build).
    [string]$OutputDir = "..\win-x64",
    # How many CPU cores to use while compiling (defaults to all available cores).
    [int]$Jobs = [Environment]::ProcessorCount
)

# Stop immediately if any PowerShell command throws an error.
$ErrorActionPreference = "Stop"

# Helper: PowerShell does NOT stop automatically when external tools ('git',
# 'cmake') fail. This wrapper checks $LASTEXITCODE and aborts immediately.
function Invoke-Checked {
    param(
        [Parameter(Mandatory = $true)]
        [string]$StepName,
        [Parameter(Mandatory = $true)]
        [scriptblock]$Command
    )
    & $Command
    if ($LASTEXITCODE -ne 0) {
        throw "Step '$StepName' failed with exit code $LASTEXITCODE."
    }
}

# Helper: Turn a relative path (like '..\llama.cpp') into a full absolute path
# anchored to THIS script's folder ($PSScriptRoot), never the current terminal dir.
function Resolve-ScriptPath {
    param([Parameter(Mandatory = $true)][string]$Path)
    if ([System.IO.Path]::IsPathRooted($Path)) {
        return [System.IO.Path]::GetFullPath($Path)
    }
    return [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot $Path))
}

# Helper: Return ONLY the DLLs we are allowed to ship (llama.dll, mtmd.dll and
# every ggml*.dll backend plug-in) from a given folder.
# ELI5 / WHY: Get-ChildItem -Include silently returns NOTHING unless the -Path
# ends with a wildcard ('\*') or -Recurse is used. That quirk made the old copy
# step copy zero files without any error. Explicit name filtering works the
# same on every PowerShell version and keeps the deploy rule in ONE place.
function Get-DeployableDll {
    param([Parameter(Mandatory = $true)][string]$Directory)
    if (-Not (Test-Path $Directory)) {
        return @()
    }
    return @(Get-ChildItem -Path $Directory -File | Where-Object {
            $_.Name -eq "llama.dll" -or
            $_.Name -eq "mtmd.dll" -or
            $_.Name -like "ggml*.dll"
        })
}

# Resolve all paths BEFORE changing directories so we never get lost.
$RepoPath          = Resolve-ScriptPath $RepoDir
$CMakeBuildDir     = Join-Path $env:TEMP "inst-llama-build"
$ResolvedOutputDir = Resolve-ScriptPath $OutputDir

Write-Host "Resolved paths:" -ForegroundColor DarkCyan
Write-Host "  Script dir : $PSScriptRoot"
Write-Host "  Repo dir   : $RepoPath"
Write-Host "  CMake dir  : $CMakeBuildDir"
Write-Host "  Output dir : $ResolvedOutputDir"

# 1. Clone repository if missing
if (-Not (Test-Path $RepoPath)) {
    Write-Host "[1/5] Cloning llama.cpp repository into $RepoPath..." -ForegroundColor Cyan
    Invoke-Checked "git clone" { git clone $RepoUrl $RepoPath }
} else {
    Write-Host "[1/5] Using existing llama.cpp repository at $RepoPath..." -ForegroundColor Cyan
}

Push-Location $RepoPath
try {
    # 2. Checkout exact stable version
    # ELI5: Make sure we are building from the exact snapshot ($Tag), not
    # whatever random commit happened to be left over from last time.
    Write-Host "[2/5] Checking out stable tag $Tag..." -ForegroundColor Cyan
    Invoke-Checked "git fetch" { git fetch --tags --force }
    Invoke-Checked "git checkout" { git checkout $Tag }

    # 3. Clean previous build
    # ELI5: Sweep the workbench completely clean so old build flags can't
    # secretly mix with our new portable settings.
    if (Test-Path $CMakeBuildDir) {
        Write-Host "[3/5] Cleaning previous build directory..." -ForegroundColor Yellow
        Remove-Item -Recurse -Force $CMakeBuildDir
    }

    # 4. Configure and Build with CMake
    # ELI5 breakdown of every single flag below:
    #
    # -DBUILD_SHARED_LIBS=ON
    #   Build separate .dll files instead of static .lib files. InstantAIGate
    #   is a .NET app and loads C++ code through .dlls (P/Invoke).
    #
    # -DGGML_VULKAN=1
    #   Turn on GPU acceleration via Vulkan. Works on NVIDIA, AMD, and Intel
    #   graphics cards without locking users to one vendor.
    #
    # -DGGML_BACKEND_DL=ON  <-- CRITICAL FOR CLEAN WINDOWS!
    #   "DL" = Dynamic Loading. Instead of gluing Vulkan directly into
    #   llama.dll, this builds Vulkan and CPU as separate plug-in DLLs. If a
    #   user runs on a clean Windows PC with NO GPU drivers (no system
    #   vulkan-1.dll), the app does NOT crash — it simply skips the Vulkan
    #   plug-in and runs on CPU.
    #
    # -DGGML_NATIVE=OFF     <-- CRITICAL FOR OTHER PEOPLE'S PCs!
    #   By default, the compiler cheats and uses super-fast instructions that
    #   only exist on YOUR build PC (like AVX-512). If left ON, the app crashes
    #   ("Illegal Instruction") on normal laptops. Turning it OFF keeps it safe.
    #
    # -DGGML_CPU_ALL_VARIANTS=ON
    #   Since we turned off GGML_NATIVE, we still want fast CPU speed! This
    #   builds several CPU plug-ins (from basic x64 up to AVX2 / AVX-512). At
    #   startup, ggml checks the user's CPU and picks the fastest safe plug-in.
    #
    # -DGGML_OPENMP=OFF
    #   Turns off Microsoft's extra OpenMP helper library (vcomp140.dll).
    #   llama.cpp already has its own built-in thread pool, so turning OpenMP
    #   off means one less third-party DLL to ship and audit.
    #
    # -DLLAMA_BUILD_TOOLS=ON
    #   Required to build 'mtmd.dll' (Multimodal / Vision & Audio support for
    #   VL models in InstantAIGate).
    #
    # -DLLAMA_BUILD_SERVER=OFF / -DLLAMA_BUILD_CLI=OFF / EXAMPLES=OFF / TESTS=OFF
    #   We do NOT need standalone .exe tools or tests — InstantAIGate calls the
    #   .dll libraries directly. Skipping them cuts build time and attack surface.
    Write-Host "[4/5] Configuring CMake (Portable x64 CPU + Dynamic Vulkan + Multimodal)..." -ForegroundColor Cyan
    Invoke-Checked "cmake configure" {
        cmake -S $RepoPath -B $CMakeBuildDir `
            -DBUILD_SHARED_LIBS=ON `
            -DGGML_VULKAN=1 `
            -DGGML_NATIVE=OFF `
            -DGGML_OPENMP=OFF `
            -DGGML_CPU_ALL_VARIANTS=ON `
            -DGGML_BACKEND_DL=ON `
            -DLLAMA_BUILD_TOOLS=ON `
            -DLLAMA_BUILD_EXAMPLES=OFF `
            -DLLAMA_BUILD_TESTS=OFF `
            -DLLAMA_BUILD_SERVER=OFF `
            -DLLAMA_BUILD_CLI=OFF `
            -DLLAMA_BUILD_APP=OFF `
            -DCMAKE_BUILD_TYPE=Release
    }
    Write-Host "Building native libraries using $Jobs parallel jobs..." -ForegroundColor Cyan
    Invoke-Checked "cmake build" {
        cmake --build $CMakeBuildDir --config Release --parallel $Jobs
    }

    # 5. Deploy ONLY .dll artifacts to runtimes\win-x64
    # ELI5: First remove only old llama/ggml/mtmd DLLs (so we don't accidentally
    # delete the separate Microsoft VC++ runtime DLLs if they are already there).
    # Then copy ONLY .dll files — never .exe files.
    Write-Host "[5/5] Deploying .dll artifacts to $ResolvedOutputDir..." -ForegroundColor Green
    New-Item -ItemType Directory -Force -Path $ResolvedOutputDir | Out-Null

    Get-DeployableDll $ResolvedOutputDir | Remove-Item -Force

    $ReleaseBinDir = Join-Path $CMakeBuildDir "bin\Release"
    $DllsToDeploy  = Get-DeployableDll $ReleaseBinDir
    if ($DllsToDeploy.Count -eq 0) {
        throw "Deploy failed: no llama/mtmd/ggml DLLs found in '$ReleaseBinDir'. CMake output layout may have changed."
    }
    $DllsToDeploy | Copy-Item -Destination $ResolvedOutputDir -Force
    Write-Host "  Copied $($DllsToDeploy.Count) DLL(s) to $ResolvedOutputDir" -ForegroundColor DarkGreen

    # Safety Guard (Fail-Fast):
    # 1) Never ship 'vulkan-1.dll' — it MUST come from the user's Windows GPU driver.
    $ForbiddenVulkanLoader = Join-Path $ResolvedOutputDir "vulkan-1.dll"
    if (Test-Path $ForbiddenVulkanLoader) {
        Remove-Item -Force $ForbiddenVulkanLoader
        throw "Forbidden file 'vulkan-1.dll' was found in build output and removed. Check your CMake configuration."
    }

    # 2) Verify all mandatory core and backend DLLs were actually produced.
    $RequiredDlls = @("llama.dll", "ggml.dll", "ggml-base.dll", "mtmd.dll", "ggml-vulkan.dll")
    foreach ($dll in $RequiredDlls) {
        if (-Not (Test-Path (Join-Path $ResolvedOutputDir $dll))) {
            throw "Build verification failed: required library '$dll' is missing from '$ResolvedOutputDir'."
        }
    }

    $CpuVariants = Get-ChildItem -Path $ResolvedOutputDir -Filter "ggml-cpu-*.dll" -File
    if ($CpuVariants.Count -eq 0) {
        throw "Build verification failed: no 'ggml-cpu-*.dll' backend plugins were found in '$ResolvedOutputDir'."
    }

    Write-Host "Build completed and verified successfully! ($($CpuVariants.Count) CPU backend variants + Vulkan + mtmd)" -ForegroundColor Green
    Write-Host "Reminder: Run the MSVC Redistributable script to populate and verify the 4 app-local Microsoft CRT DLLs." -ForegroundColor Yellow
}
finally {
    # Always return the terminal to the original folder, even if the build failed.
    Pop-Location
}