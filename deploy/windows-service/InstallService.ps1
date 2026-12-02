#==============================================================================
# Instancium / InstantAIGate — Windows Service Installer
#==============================================================================
# Supports two deployment modes automatically:
#   1. Prebuilt Release Mode: When 'InstantAIGate.Server.exe' sits next to this
#      script ($PSScriptRoot), deploys the prebuilt self-contained binaries
#      without requiring the .NET SDK.
#   2. Source Build Mode: When no local .exe is present, locates
#      'src\InstantAIGate.Server\InstantAIGate.Server.csproj' and publishes a
#      self-contained win-x64 build.
#==============================================================================
param(
    [string]$InstallDir = "C:\ProgramData\Instancium\InstantAIGate\Server",
    [int]$Port = 5000,
    [string]$AdminApiKey = "ChangeMeSuperSecureAdminApiKey123",
    [switch]$OverwriteConfig,
    [switch]$NoPause
)

# Auto-elevate to Administrator while preserving all explicitly passed arguments.
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $argList = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`"")
    foreach ($kvp in $PSBoundParameters.GetEnumerator()) {
        if ($kvp.Value -is [switch]) {
            if ($kvp.Value.IsPresent) { $argList += "-$($kvp.Key)" }
        } else {
            $argList += "-$($kvp.Key)"
            $argList += "`"$($kvp.Value)`""
        }
    }
    Start-Process powershell.exe -ArgumentList $argList -Verb RunAs
    exit
}

$ErrorActionPreference = "Stop"

$ServiceName = "InstantAIGate.Server"
$DisplayName = "InstantAIGate AI Inference Server"
$ExeName     = "InstantAIGate.Server.exe"

$NormalizedInstallDir = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
$NormalizedScriptDir  = [System.IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
$ExePath              = Join-Path $NormalizedInstallDir $ExeName
$ConfigPath           = Join-Path $NormalizedInstallDir "appsettings.json"

function Invoke-Checked {
    param(
        [Parameter(Mandatory = $true)][string]$StepName,
        [Parameter(Mandatory = $true)][scriptblock]$Command
    )
    & $Command
    if ($LASTEXITCODE -ne 0) {
        throw "Step '$StepName' failed with exit code $LASTEXITCODE."
    }
}

function Find-ServerProjectFile {
    param([Parameter(Mandatory = $true)][string]$StartDir)
    $current = $StartDir
    while ($current) {
        $candidate = Join-Path $current "src\InstantAIGate.Server\InstantAIGate.Server.csproj"
        if (Test-Path $candidate) {
            return (Get-Item $candidate).FullName
        }
        $parent = Split-Path -Path $current -Parent
        if (-not $parent -or $parent -eq $current) { break }
        $current = $parent
    }
    return $null
}

function Stop-ExistingServiceAndProcess {
    param([Parameter(Mandatory = $true)][string]$Name)

    $svc = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($svc) {
        Write-Host ">>> Stopping existing service '$Name'..." -ForegroundColor Cyan
        if ($svc.Status -ne "Stopped") {
            Stop-Service -Name $Name -Force -ErrorAction SilentlyContinue
            $svc.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15))
        }
        Invoke-Checked "sc.exe delete" { sc.exe delete $Name | Out-Null }
        Start-Sleep -Seconds 2
    }

    $orphans = @(Get-Process -Name "InstantAIGate.Server" -ErrorAction SilentlyContinue)
    if ($orphans.Count -gt 0) {
        Write-Host ">>> Terminating orphaned server process..." -ForegroundColor Yellow
        $orphans | Stop-Process -Force -ErrorAction SilentlyContinue
        $orphans | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue
    }
}

function Deploy-PrebuiltBinaries {
    param(
        [Parameter(Mandatory = $true)][string]$SourceDir,
        [Parameter(Mandatory = $true)][string]$DestDir
    )
    if ($SourceDir -ieq $DestDir) {
        Write-Host ">>> Running in-place from '$DestDir'; skipping file copy." -ForegroundColor DarkCyan
        return
    }
    Write-Host ">>> Deploying prebuilt release binaries to '$DestDir'..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $DestDir -Force | Out-Null
    Copy-Item -Path (Join-Path $SourceDir "*") -Destination $DestDir -Recurse -Force
}

function Deploy-FromSource {
    param(
        [Parameter(Mandatory = $true)][string]$ProjectFile,
        [Parameter(Mandatory = $true)][string]$DestDir
    )
    Write-Host ">>> Publishing self-contained win-x64 build from '$ProjectFile'..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $DestDir -Force | Out-Null
    Invoke-Checked "dotnet publish" {
        dotnet publish $ProjectFile `
            -c Release `
            -r win-x64 `
            --self-contained true `
            -o $DestDir `
            --nologo
    }
}

function Update-AppSettings {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][int]$TargetPort,
        [Parameter(Mandatory = $true)][string]$TargetAdminKey
    )
    if (-not (Test-Path $Path)) { return }

    Write-Host ">>> Updating port and AdminApiKey in '$Path'..." -ForegroundColor Cyan
    $settings = Get-Content -Path $Path -Raw | ConvertFrom-Json

    if (-not $settings.InstantAIGate) {
        $settings | Add-Member -MemberType NoteProperty -Name "InstantAIGate" -Value ([PSCustomObject]@{})
    }
    $settings.InstantAIGate.AdminApiKey = $TargetAdminKey

    if (-not $settings.Kestrel) {
        $settings | Add-Member -MemberType NoteProperty -Name "Kestrel" -Value ([PSCustomObject]@{})
    }
    if (-not $settings.Kestrel.Endpoints) {
        $settings.Kestrel | Add-Member -MemberType NoteProperty -Name "Endpoints" -Value ([PSCustomObject]@{})
    }
    if (-not $settings.Kestrel.Endpoints.Http) {
        $settings.Kestrel.Endpoints | Add-Member -MemberType NoteProperty -Name "Http" -Value ([PSCustomObject]@{})
    }
    $settings.Kestrel.Endpoints.Http.Url = "http://0.0.0.0:$TargetPort"

    $settings | ConvertTo-Json -Depth 20 | Set-Content -Path $Path -Encoding UTF8
}

try {
    # 1. Detect deployment mode before stopping any running service.
    $localPrebuiltExe = Join-Path $NormalizedScriptDir $ExeName
    $isPrebuiltMode   = Test-Path $localPrebuiltExe
    $projectFile      = $null

    if (-not $isPrebuiltMode) {
        $projectFile = Find-ServerProjectFile -StartDir $NormalizedScriptDir
        if (-not $projectFile) {
            throw "Neither '$ExeName' (prebuilt release) nor 'InstantAIGate.Server.csproj' (source tree) was found."
        }
    }

    # 2. Preserve existing user appsettings.json on upgrade unless -OverwriteConfig is set.
    $hadExistingConfig = Test-Path $ConfigPath
    $preservedConfig   = if ($hadExistingConfig -and -not $OverwriteConfig) {
        Get-Content -Path $ConfigPath -Raw
    } else {
        $null
    }

    # 3. Stop existing service and release file locks.
    Stop-ExistingServiceAndProcess -Name $ServiceName

    # 4. Deploy binaries.
    if ($isPrebuiltMode) {
        Deploy-PrebuiltBinaries -SourceDir $NormalizedScriptDir -DestDir $NormalizedInstallDir
    } else {
        Deploy-FromSource -ProjectFile $projectFile -DestDir $NormalizedInstallDir
    }

    if (-not (Test-Path $ExePath)) {
        throw "Deployment completed, but '$ExePath' was not found."
    }

    # 5. Restore or update configuration.
    if ($null -ne $preservedConfig) {
        Set-Content -Path $ConfigPath -Value $preservedConfig -Encoding UTF8
        Write-Host ">>> Preserved existing appsettings.json (pass -OverwriteConfig to reset)." -ForegroundColor DarkGreen
    }

    $explicitConfigOverride = $PSBoundParameters.ContainsKey("Port") -or $PSBoundParameters.ContainsKey("AdminApiKey")
    if (-not $hadExistingConfig -or $OverwriteConfig -or $explicitConfigOverride) {
        Update-AppSettings -Path $ConfigPath -TargetPort $Port -TargetAdminKey $AdminApiKey
    }

    # 6. Register and start Windows Service.
    Write-Host ">>> Registering Windows Service '$ServiceName'..." -ForegroundColor Cyan
    New-Service -Name $ServiceName `
        -BinaryPathName "`"$ExePath`"" `
        -DisplayName $DisplayName `
        -StartupType Automatic | Out-Null

    Write-Host ">>> Starting service '$ServiceName'..." -ForegroundColor Cyan
    Start-Service -Name $ServiceName
    (Get-Service -Name $ServiceName).WaitForStatus("Running", [TimeSpan]::FromSeconds(15))

    Write-Host ""
    Write-Host "=== SERVICE INSTALLED AND STARTED SUCCESSFULLY ===" -ForegroundColor Green
    Write-Host "Mode         : $(if ($isPrebuiltMode) { 'Prebuilt Release' } else { 'Source Build (self-contained win-x64)' })"
    Write-Host "Install Path : $NormalizedInstallDir"
    Write-Host "Config Path  : $ConfigPath"
    Write-Host "==================================================" -ForegroundColor Green
    Write-Host ""
}
catch {
    Write-Host ""
    Write-Host "INSTALLATION FAILED: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host ""
    if (-not $NoPause) { Read-Host "Press Enter to exit" }
    exit 1
}

if (-not $NoPause) { Read-Host "Press Enter to exit" }