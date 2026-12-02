#==============================================================================
# Instancium / InstantAIGate — Windows Service Uninstaller
#==============================================================================
# Stops and removes the InstantAIGate.Server Windows Service and deletes the
# server binary directory. Model weights stored in the sibling 'models' folder
# are never modified.
#==============================================================================
param(
    [string]$InstallDir = "C:\ProgramData\Instancium\InstantAIGate\Server",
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

$ServiceName          = "InstantAIGate.Server"
$NormalizedInstallDir = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\')

try {
    Write-Host ">>> Uninstalling Windows Service '$ServiceName'..." -ForegroundColor Cyan

    # 1. Stop and delete the Windows Service.
    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($svc) {
        if ($svc.Status -ne "Stopped") {
            Write-Host ">>> Stopping service..." -ForegroundColor Cyan
            Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
            $svc.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15))
        }
        Write-Host ">>> Deleting service registration..." -ForegroundColor Cyan
        sc.exe delete $ServiceName | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "sc.exe delete failed with exit code $LASTEXITCODE."
        }
        Start-Sleep -Seconds 2
    } else {
        Write-Host ">>> Service '$ServiceName' is not installed." -ForegroundColor Yellow
    }

    # 2. Terminate any orphaned server process and wait for file handles to release.
    $orphans = @(Get-Process -Name "InstantAIGate.Server" -ErrorAction SilentlyContinue)
    if ($orphans.Count -gt 0) {
        Write-Host ">>> Terminating orphaned process..." -ForegroundColor Yellow
        $orphans | Stop-Process -Force -ErrorAction SilentlyContinue
        $orphans | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue
    }

    # 3. Remove installation directory with brief retry for delayed handle release.
    if (Test-Path $NormalizedInstallDir) {
        Write-Host ">>> Removing installation directory '$NormalizedInstallDir'..." -ForegroundColor Cyan
        $removed = $false
        for ($attempt = 1; $attempt -le 5; $attempt++) {
            try {
                Remove-Item -Path $NormalizedInstallDir -Recurse -Force
                $removed = $true
                break
            }
            catch {
                if ($attempt -eq 5) { throw }
                Start-Sleep -Seconds 1
            }
        }
        if (-not $removed -or (Test-Path $NormalizedInstallDir)) {
            throw "Directory '$NormalizedInstallDir' could not be completely removed. Close any open handles and retry."
        }
    }

    Write-Host ""
    Write-Host "=== SERVICE UNINSTALLED AND CLEANED SUCCESSFULLY ===" -ForegroundColor Green
    Write-Host "====================================================" -ForegroundColor Green
    Write-Host ""
}
catch {
    Write-Host ""
    Write-Host "UNINSTALL FAILED: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host ""
    if (-not $NoPause) { Read-Host "Press Enter to exit" }
    exit 1
}

if (-not $NoPause) { Read-Host "Press Enter to exit" }