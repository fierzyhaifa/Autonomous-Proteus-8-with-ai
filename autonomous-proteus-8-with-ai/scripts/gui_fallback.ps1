param(
    [Parameter(Mandatory = $true)]
    [string]$LayoutJsonPath,
    [int]$GridScalePx = 12,
    [int]$OriginX = 640,
    [int]$OriginY = 360,
    [switch]$DryRun
)

# Option 3 Fallback: Geometry-Aware GUI + Wire Label Runner
# NOTE: Interactive-only fallback! Unlike Option 1 (run_proteus_sim.ps1, which runs Proteus silently
# inside an isolated background desktop with zero focus steal), live mode here targets an already-open
# visible Schematic Capture tab and sends keyboard input. Use -DryRun unless the user asks for live GUI loading.
$ErrorActionPreference = "Stop"
$layoutPath = (Resolve-Path $LayoutJsonPath).Path
$layout = Get-Content $layoutPath -Raw | ConvertFrom-Json

Write-Output "=== Option 3 GUI Fallback Plan: '$($layout.ProjectName)' ==="
$uniqueParts = $layout.Components | ForEach-Object { $_.Spec.libraryPart } | Select-Object -Unique
Write-Output "Unique library parts to load ($($uniqueParts.Count)): $($uniqueParts -join ', ')"

$minX = ($layout.Components | Measure-Object -Property XThou -Minimum).Minimum
$maxX = ($layout.Components | Measure-Object -Property XThou -Maximum).Maximum
$minY = ($layout.Components | Measure-Object -Property YThou -Minimum).Minimum
$maxY = ($layout.Components | Measure-Object -Property YThou -Maximum).Maximum
$cx = ($minX + $maxX) / 2.0
$cy = ($minY + $maxY) / 2.0

$plan = @()
foreach ($c in $layout.Components) {
    $sx = [int][Math]::Round($OriginX + (($c.XThou - $cx) / 100.0) * $GridScalePx)
    $sy = [int][Math]::Round($OriginY - (($c.YThou - $cy) / 100.0) * $GridScalePx)
    $plan += [pscustomobject]@{
        Ref  = $c.Spec.ref
        Part = $c.Spec.libraryPart
        X    = $sx
        Y    = $sy
        Pins = $c.Pins.Count
    }
}
$plan | Format-Table -AutoSize

# Build stub-label table per pin from routed wires (zero blind long-wire dragging)
$labelPlan = @()
foreach ($w in $layout.Wires) {
    if ($w.EndpointA -like "COMP:*") {
        $labelPlan += [pscustomobject]@{ Endpoint = $w.EndpointA; NetLabel = $w.NetName }
    }
    if ($w.EndpointB -like "COMP:*") {
        $labelPlan += [pscustomobject]@{ Endpoint = $w.EndpointB; NetLabel = $w.NetName }
    }
}
Write-Output "Wire-Label stubs planned: $($labelPlan.Count)"

if ($DryRun) {
    Write-Output "DryRun complete. Re-run without -DryRun with Proteus 8.13 Schematic Capture open."
    exit 0
}

$mySession = (Get-Process -Id $PID).SessionId
$workerScript = Join-Path (Split-Path -Parent $layoutPath) "_gui_fallback_worker.ps1"
$logFile = Join-Path (Split-Path -Parent $layoutPath) "gui_fallback.log"

$worker = @'
param([string]$LayoutJsonPath, [string]$LogFile, [int]$GridScalePx, [int]$OriginX, [int]$OriginY)
$ErrorActionPreference = "Stop"
function Log($m) { Add-Content -Path $LogFile -Value "$(Get-Date -Format 'HH:mm:ss') $m" -Encoding UTF8 }
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices;
public class GuiFb {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr e);
    public static void LeftClick(int x, int y) {
        SetCursorPos(x, y);
        System.Threading.Thread.Sleep(80);
        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(40);
        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
    }
}
"@
$layout = Get-Content $LayoutJsonPath -Raw | ConvertFrom-Json
$pds = Get-Process -Name PDS -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $pds -or $pds.MainWindowHandle -eq [IntPtr]::Zero) {
    Log "ERROR: Proteus (PDS.EXE) belum terbuka di tab Schematic Capture."
    exit 1
}
[GuiFb]::ShowWindow($pds.MainWindowHandle, 9) | Out-Null
[GuiFb]::SetForegroundWindow($pds.MainWindowHandle) | Out-Null
Start-Sleep -Milliseconds 400

$uniqueParts = $layout.Components | ForEach-Object { $_.Spec.libraryPart } | Select-Object -Unique
foreach ($part in $uniqueParts) {
    Log "LOAD PART: $part"
    [System.Windows.Forms.SendKeys]::SendWait("p")
    Start-Sleep -Milliseconds 450
    [System.Windows.Forms.SendKeys]::SendWait($part)
    Start-Sleep -Milliseconds 500
    [System.Windows.Forms.SendKeys]::SendWait("{ENTER}")
    Start-Sleep -Milliseconds 400
    [System.Windows.Forms.SendKeys]::SendWait("{ESC}")
    Start-Sleep -Milliseconds 250
}
Log "DONE: Loaded $($uniqueParts.Count) unique parts into Devices List. Use Option 1 (.pdsprj compiler) for full exact pin-to-pin wiring."
'@
Set-Content -Path $workerScript -Value $worker -Encoding UTF8
if (Test-Path $logFile) { Remove-Item $logFile -Force }

if ($mySession -ne 0) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $workerScript -LayoutJsonPath $layoutPath -LogFile $logFile -GridScalePx $GridScalePx -OriginX $OriginX -OriginY $OriginY
} else {
    $taskName = "ProteusGuiFallback"
    $user = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
    $arg = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$workerScript`" -LayoutJsonPath `"$layoutPath`" -LogFile `"$logFile`" -GridScalePx $GridScalePx -OriginX $OriginX -OriginY $OriginY"
    $act = New-ScheduledTaskAction -Execute "powershell.exe" -Argument $arg
    $pri = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
    $set = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Register-ScheduledTask -TaskName $taskName -Action $act -Principal $pri -Settings $set -Force | Out-Null
    Start-ScheduledTask -TaskName $taskName
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        if ((Test-Path $logFile) -and ((Get-Content $logFile -Raw) -match "DONE|ERROR")) { break }
    }
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
}
if (Test-Path $logFile) { Get-Content $logFile }
