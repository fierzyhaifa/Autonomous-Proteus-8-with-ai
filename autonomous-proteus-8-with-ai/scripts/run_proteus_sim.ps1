param(
    [Parameter(Mandatory = $true)]
    [string]$ProjectPath,
    [string]$OutDir = "",
    [int]$TimeoutSec = 30,
    [int]$Frames = 4,
    [int]$IntervalMs = 500,
    [switch]$Visible
)

$ErrorActionPreference = "Stop"
$ProjectPath = (Resolve-Path $ProjectPath).Path
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Split-Path -Parent $ProjectPath
}
if (-not (Test-Path $OutDir)) {
    New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
}
$OutDir = (Resolve-Path $OutDir).Path

$RunnerScript = Join-Path $OutDir "_proteus_interactive_worker.ps1"
$LogFile      = Join-Path $OutDir "sim_verify.log"
if (Test-Path $LogFile) { Remove-Item $LogFile -Force }

$workerCode = @'
param(
    [string]$PrjPath,
    [string]$OutDir,
    [string]$LogFile,
    [int]$MaxSec,
    [int]$Frames,
    [int]$IntervalMs,
    [int]$VisibleMode
)
$ErrorActionPreference = "Stop"

function Log($m) {
    $line = "$(Get-Date -Format 'HH:mm:ss') $m"
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
}

Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

public static class ProteusBgRunner {
    private const uint DESKTOP_ALL = 0x10000000;
    private const uint WM_COMMAND  = 0x0111;
    private const uint PW_FULL     = 2;
    private const uint CMD_ZOOMALL = 0x14B; // View -> Zoom To View Entire Sheet (F8)
    private const uint CMD_RUNSIM  = 0x230; // Debug -> Run Simulation (F12)
    private const uint CMD_STOPSIM = 0x236; // Debug -> Stop VSM Debugging
    private const string ISIS_SETTINGS_KEY = @"Software\Labcenter Electronics\Proteus 8 Professional\ISIS\Settings";

    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern IntPtr CreateDesktop(string name, IntPtr dev, IntPtr mode, int flags, uint access, IntPtr sa);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr h);
    [DllImport("user32.dll", SetLastError=true)] static extern bool SetThreadDesktop(IntPtr h);
    [DllImport("user32.dll")] static extern bool EnumDesktopWindows(IntPtr hD, EnumProc f, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint fl);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int nCmd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetMenu(IntPtr h);
    [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr hm);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetMenuString(IntPtr hm, uint idx, StringBuilder sb, int max, uint fl);
    [DllImport("user32.dll")] static extern IntPtr GetSubMenu(IntPtr hm, int pos);
    [DllImport("user32.dll")] static extern uint GetMenuItemID(IntPtr hm, int pos);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inh, uint fl, IntPtr env, string cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct STARTUPINFO {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public uint dwProcessId, dwThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    static uint FindMenuId(IntPtr hWnd, string topContains, string itemContains, uint fallback) {
        IntPtr hm = GetMenu(hWnd);
        if (hm == IntPtr.Zero) return fallback;
        for (int i = 0; i < GetMenuItemCount(hm); i++) {
            var s = new StringBuilder(128); GetMenuString(hm, (uint)i, s, 128, 0x0400);
            if (s.ToString().Replace("&", "").IndexOf(topContains, StringComparison.OrdinalIgnoreCase) >= 0) {
                IntPtr sub = GetSubMenu(hm, i);
                if (sub == IntPtr.Zero) continue;
                for (int j = 0; j < GetMenuItemCount(sub); j++) {
                    var ss = new StringBuilder(128); GetMenuString(sub, (uint)j, ss, 128, 0x0400);
                    if (ss.ToString().Replace("&", "").IndexOf(itemContains, StringComparison.OrdinalIgnoreCase) >= 0) {
                        uint id = GetMenuItemID(sub, j);
                        if (id != 0 && id != uint.MaxValue) return id;
                    }
                }
            }
        }
        return fallback;
    }

    static List<string> ListWins(IntPtr hDesk, uint targetPid, bool useDesktop) {
        var list = new List<string>();
        EnumProc cb = (h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pid == targetPid) {
                var t = new StringBuilder(256); GetWindowText(h, t, 256);
                var c = new StringBuilder(128); GetClassName(h, c, 128);
                RECT r; GetWindowRect(h, out r);
                list.Add(string.Format("hwnd={0} vis={1} cls={2} size={3}x{4} title='{5}'",
                    h, IsWindowVisible(h), c, r.Right - r.Left, r.Bottom - r.Top, t));
            }
            return true;
        };
        if (useDesktop) EnumDesktopWindows(hDesk, cb, IntPtr.Zero);
        else EnumWindows(cb, IntPtr.Zero);
        return list;
    }

    static void SaveWin(IntPtr h, string path) {
        RECT r; GetWindowRect(h, out r);
        int w = Math.Max(1, r.Right - r.Left), ht = Math.Max(1, r.Bottom - r.Top);
        using (var bmp = new Bitmap(w, ht)) {
            using (var g = Graphics.FromImage(bmp)) {
                IntPtr hdc = g.GetHdc();
                PrintWindow(h, hdc, PW_FULL);
                g.ReleaseHdc(hdc);
            }
            bmp.Save(path);
        }
    }

    static bool IsModalLine(string line) {
        if (!line.Contains("vis=True")) return false;
        if (line.Contains("Fatal") || line.Contains("Error")) return true;
        return line.Contains("cls=#32770") && !line.Contains("size=400x253");
    }

    static bool IsSimModalLine(string line) {
        return line.Contains("vis=True") && (line.Contains("Fatal") || line.Contains("cls=#32770"));
    }

    static bool IsPartitionErrLine(string line) {
        return line.Contains("vis=True") && (line.Contains("PARTITION ANALYSER") || line.Contains("NETLIST LINKER") || line.Contains("ERRORS"));
    }

    static long ExtractHwnd(string line) {
        int i = line.IndexOf("hwnd=");
        if (i < 0) return 0;
        int s = i + 5, e = s;
        while (e < line.Length && char.IsDigit(line[e])) e++;
        long v;
        return long.TryParse(line.Substring(s, e - s), out v) ? v : 0;
    }

    static void LogLine(string logFile, string msg) {
        File.AppendAllText(logFile, DateTime.Now.ToString("HH:mm:ss") + " " + msg + Environment.NewLine, Encoding.UTF8);
    }

    static int? ReadGraphicsMode() {
        using (var k = Registry.CurrentUser.OpenSubKey(ISIS_SETTINGS_KEY, false)) {
            if (k == null) return null;
            var v = k.GetValue("Graphics Mode");
            return v == null ? (int?)null : Convert.ToInt32(v);
        }
    }

    static void WriteGraphicsMode(int mode) {
        using (var k = Registry.CurrentUser.OpenSubKey(ISIS_SETTINGS_KEY, true)) {
            if (k != null) k.SetValue("Graphics Mode", mode, RegistryValueKind.DWord);
        }
    }

    public static void Run(
        string pdsExe,
        string prjPath,
        string outDir,
        string logFile,
        int maxSec,
        int frames,
        int intervalMs,
        bool background)
    {
        LogLine(logFile, "START Prj=" + prjPath + " Mode=" + (background ? "BACKGROUND_DESKTOP" : "VISIBLE"));

        IntPtr hDesk = IntPtr.Zero;
        string deskName = null;
        int? origMode = null;
        int restored = 0;
        Action restoreReg = () => {
            if (background && origMode.HasValue && Interlocked.Exchange(ref restored, 1) == 0) {
                try { WriteGraphicsMode(origMode.Value); } catch {}
            }
        };

        PROCESS_INFORMATION pi = default(PROCESS_INFORMATION);
        bool spawned = false;
        int defaultFgHits = 0;

        try {
            if (background) {
                origMode = ReadGraphicsMode();
                if (origMode.HasValue && origMode.Value != 0) {
                    // Mode 0 (Windows GDI) allows full canvas capture via PrintWindow on an isolated background desktop.
                    WriteGraphicsMode(0);
                }
                deskName = "ProteusAutoBg_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                hDesk = CreateDesktop(deskName, IntPtr.Zero, IntPtr.Zero, 0, DESKTOP_ALL, IntPtr.Zero);
                if (hDesk == IntPtr.Zero)
                    throw new InvalidOperationException("CreateDesktop failed: " + Marshal.GetLastWin32Error());
            }

            var si = new STARTUPINFO();
            si.cb = Marshal.SizeOf(si);
            if (background) si.lpDesktop = "WinSta0\\" + deskName;
            var cmd = new StringBuilder("\"" + pdsExe + "\" \"" + prjPath + "\"");
            if (!CreateProcess(pdsExe, cmd, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref si, out pi))
                throw new InvalidOperationException("CreateProcess failed: " + Marshal.GetLastWin32Error());
            spawned = true;

            var worker = new Thread(() => {
                try {
                    if (background && !SetThreadDesktop(hDesk)) {
                        LogLine(logFile, "ERR: SetThreadDesktop failed: " + Marshal.GetLastWin32Error());
                        return;
                    }

                    string status = "TIMEOUT";
                    IntPtr mainHwnd = IntPtr.Zero;
                    var wins = new List<string>();

                    for (int i = 0; i < maxSec; i++) {
                        Thread.Sleep(1000);
                        if (WaitForSingleObject(pi.hProcess, 0) == 0) { status = "EXITED@" + i; break; }
                        wins = ListWins(hDesk, pi.dwProcessId, background);
                        var modals = wins.FindAll(IsModalLine);
                        if (modals.Count > 0) { status = "MODAL_OPEN@" + i + " : " + string.Join(" | ", modals); break; }
                        var mainLine = wins.Find(w => w.Contains("vis=True") && w.Contains("Proteus 8 Professional"));
                        if (mainLine != null) {
                            mainHwnd = (IntPtr)ExtractHwnd(mainLine);
                            status = "OPENED_OK@" + i + " : " + mainLine;
                            break;
                        }
                    }

                    // Restore original Graphics Mode immediately once PDS has initialized its startup render mode.
                    restoreReg();

                    Thread.Sleep(2000);
                    wins = ListWins(hDesk, pi.dwProcessId, background);
                    var modalAfter = wins.FindAll(IsModalLine);
                    if (modalAfter.Count > 0) status = "MODAL_AFTER_OPEN : " + string.Join(" | ", modalAfter);
                    LogLine(logFile, "OPEN_STATUS => " + status);

                    if (status.StartsWith("OPENED_OK") && mainHwnd != IntPtr.Zero) {
                        if (!background) {
                            ShowWindow(mainHwnd, 9);
                            SetForegroundWindow(mainHwnd);
                            Thread.Sleep(300);
                        }

                        uint idZoom = FindMenuId(mainHwnd, "View", "Entire Sheet", CMD_ZOOMALL);
                        uint idRun  = FindMenuId(mainHwnd, "Debug", "Run Simulation", CMD_RUNSIM);
                        uint idStop = FindMenuId(mainHwnd, "Debug", "Stop VSM", CMD_STOPSIM);

                        PostMessage(mainHwnd, WM_COMMAND, (IntPtr)idZoom, IntPtr.Zero);
                        Thread.Sleep(600);
                        SaveWin(mainHwnd, Path.Combine(outDir, "sim_zoom.png"));

                        PostMessage(mainHwnd, WM_COMMAND, (IntPtr)idRun, IntPtr.Zero);
                        for (int f = 1; f <= frames; f++) {
                            Thread.Sleep(intervalMs);
                            SaveWin(mainHwnd, Path.Combine(outDir, "sim_t" + f + ".png"));
                        }
                        File.Copy(Path.Combine(outDir, "sim_t" + frames + ".png"), Path.Combine(outDir, "sim_running.png"), true);

                        var wSim = ListWins(hDesk, pi.dwProcessId, background).FindAll(w => w.Contains("vis=True"));
                        var simModals = wSim.FindAll(IsSimModalLine);
                        var paErr = wSim.FindAll(IsPartitionErrLine);
                        if (simModals.Count > 0) {
                            LogLine(logFile, "SIM_STATUS => SIM_MODAL_ERROR : " + string.Join(" | ", simModals));
                            for (int k = 0; k < simModals.Count; k++)
                                SaveWin((IntPtr)ExtractHwnd(simModals[k]), Path.Combine(outDir, "sim_err_" + k + ".png"));
                        } else if (paErr.Count > 0) {
                            LogLine(logFile, "SIM_STATUS => SIM_PARTITION_ERROR : " + string.Join(" | ", paErr));
                            for (int k = 0; k < paErr.Count; k++)
                                SaveWin((IntPtr)ExtractHwnd(paErr[k]), Path.Combine(outDir, "sim_err_" + k + ".png"));
                        } else {
                            LogLine(logFile, "SIM_STATUS => SIM_OK");
                        }
                        foreach (var line in wSim) LogLine(logFile, "  WIN: " + line);

                        PostMessage(mainHwnd, WM_COMMAND, (IntPtr)idStop, IntPtr.Zero);
                        Thread.Sleep(300);
                    } else {
                        int idx = 0;
                        foreach (var line in wins) {
                            LogLine(logFile, "  WIN: " + line);
                            if (!status.StartsWith("TIMEOUT") && line.Contains("vis=True") && !line.Contains("cls=QWidget")) {
                                long hw = ExtractHwnd(line);
                                if (hw != 0) {
                                    SaveWin((IntPtr)hw, Path.Combine(outDir, "open_err_" + idx + ".png"));
                                    idx++;
                                }
                            }
                        }
                    }
                } catch (Exception ex) {
                    LogLine(logFile, "ERR: " + ex.Message);
                }
            });

            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            while (!worker.Join(150)) {
                if (background) {
                    uint fgPid;
                    GetWindowThreadProcessId(GetForegroundWindow(), out fgPid);
                    if (fgPid == pi.dwProcessId) defaultFgHits++;
                }
            }
            if (background) LogLine(logFile, "FOCUS_CHECK => DEFAULT_PDS_FG_HITS=" + defaultFgHits);
        } finally {
            restoreReg();
            if (spawned) {
                TerminateProcess(pi.hProcess, 0);
                WaitForSingleObject(pi.hProcess, 2000);
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
            if (hDesk != IntPtr.Zero) CloseDesktop(hDesk);
            LogLine(logFile, "DONE");
        }
    }
}
"@

$mutex = New-Object System.Threading.Mutex($false, "Local\ProteusAutoBgMutex")
$hasLock = $false
$isBg = ($VisibleMode -eq 0)
$pdsExe = "C:\Program Files (x86)\Labcenter Electronics\Proteus 8 Professional\BIN\PDS.EXE"

try {
    $hasLock = $mutex.WaitOne(60000)
    [ProteusBgRunner]::Run($pdsExe, $PrjPath, $OutDir, $LogFile, $MaxSec, $Frames, $IntervalMs, $isBg)
} catch {
    Log "ERR: $($_.Exception.Message)"
} finally {
    if ($hasLock) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
'@

Set-Content -Path $RunnerScript -Value $workerCode -Encoding UTF8

$visFlag = if ($Visible) { 1 } else { 0 }
$mySession = (Get-Process -Id $PID).SessionId
if ($mySession -ne 0) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $RunnerScript -PrjPath $ProjectPath -OutDir $OutDir -LogFile $LogFile -MaxSec $TimeoutSec -Frames $Frames -IntervalMs $IntervalMs -VisibleMode $visFlag
} else {
    $TaskName    = "ProteusSimVerify"
    $currentUser = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
    $conhost = "$env:SystemRoot\System32\conhost.exe"
    $psArgs = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$RunnerScript`" -PrjPath `"$ProjectPath`" -OutDir `"$OutDir`" -LogFile `"$LogFile`" -MaxSec $TimeoutSec -Frames $Frames -IntervalMs $IntervalMs -VisibleMode $visFlag"
    if (Test-Path $conhost) {
        $action = New-ScheduledTaskAction -Execute $conhost -Argument "--headless $psArgs"
    } else {
        $action = New-ScheduledTaskAction -Execute "powershell.exe" -Argument "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$RunnerScript`" -PrjPath `"$ProjectPath`" -OutDir `"$OutDir`" -LogFile `"$LogFile`" -MaxSec $TimeoutSec -Frames $Frames -IntervalMs $IntervalMs -VisibleMode $visFlag"
    }
    $principal = New-ScheduledTaskPrincipal -UserId $currentUser -LogonType Interactive -RunLevel Limited
    $settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries

    Register-ScheduledTask -TaskName $TaskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
    Start-ScheduledTask -TaskName $TaskName

    for ($i = 0; $i -lt ($TimeoutSec + 25); $i++) {
        Start-Sleep -Seconds 1
        if ((Test-Path $LogFile) -and ((Get-Content $LogFile -Raw) -match "DONE|ERR:")) {
            break
        }
        if ($i -ge 4) {
            $t = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
            if ($t -and $t.State -ne 'Running') {
                if ((Test-Path $LogFile) -and ((Get-Content $LogFile -Raw) -match "DONE|ERR:")) { break }
            }
        }
    }
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
}

if (Test-Path $LogFile) {
    Get-Content $LogFile
} else {
    Write-Error "Timeout waiting for sim_verify.log from interactive session."
    exit 1
}
