<#
.SYNOPSIS
    GameVault Windows Live Telemetry Agent (CS2300 Phase 3 - Special Forces)
    Inspects computer hardware specs, detects installed & running games, samples
    live FPS (via ETW DXGI/DxgKrnl), CPU%, GPU%, and VRAM MB, and automatically
    updates GameVault's PostgreSQL database via the Flask API.
#>
param(
    [string]$ServerUrl = "",
    [string]$AgentKey = "",
    [int]$PollSeconds = 1,
    [int]$MinSessionSeconds = 1,
    [switch]$Once,
    [switch]$TrayOnly,
    [switch]$ShowUI,
    [switch]$NoTray
)

$ErrorActionPreference = "Continue"
$gvShowEventName = "Local\GameVaultShowCompanionEvent"

try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 -bor [Net.SecurityProtocolType]::Tls13
} catch {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
}

$gvLocalDir = Join-Path $env:LOCALAPPDATA "GameVault"
try { New-Item -ItemType Directory -Force -Path $gvLocalDir | Out-Null } catch {}

# Single-instance guard so multiple agents don't contend on the ETW session name
$createdNew = $false
$mutex = New-Object System.Threading.Mutex($true, "Local\GameVaultWindowsMonitor", [ref]$createdNew)
if (-not $createdNew) {
    if ($ShowUI) {
        try {
            $evExisting = [System.Threading.EventWaitHandle]::OpenExisting($gvShowEventName)
            $evExisting.Set() | Out-Null
            $evExisting.Dispose()
        } catch {}
    } else {
        Write-Host "[GameVault] Another monitor instance is already running."
    }
    exit 0
}
$gvShowEvent = New-Object System.Threading.EventWaitHandle($false, [System.Threading.EventResetMode]::AutoReset, $gvShowEventName)

Add-Type -TypeDefinition @"
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public static class GvDisplayProbe {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    public struct DEVMODE {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
    }

    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

    public static List<string> GetStandardResolutions() {
        var widths = new HashSet<string>();
        var dm = new DEVMODE();
        dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        for (int i = 0; EnumDisplaySettings(null, i, ref dm); i++) {
            widths.Add(dm.dmPelsWidth + "x" + dm.dmPelsHeight);
        }
        var outRes = new List<string>();
        if (widths.Contains("1280x720")) outRes.Add("720p");
        if (widths.Contains("1920x1080")) outRes.Add("1080p");
        if (widths.Contains("2560x1440")) outRes.Add("1440p");
        if (widths.Contains("3840x2160")) outRes.Add("4K");
        if (outRes.Count == 0) outRes.Add("1080p");
        return outRes;
    }
}

public static class GvWindowProbe {
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    public static Dictionary<int, List<string>> GetTitlesByPid() {
        var map = new Dictionary<int, List<string>>();
        EnumWindows((h, l) => {
            if (!IsWindowVisible(h)) return true;
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            if (pid <= 4) return true;
            var sb = new StringBuilder(256);
            if (GetWindowText(h, sb, sb.Capacity) > 0) {
                int p = unchecked((int)pid);
                List<string> list;
                if (!map.TryGetValue(p, out list)) { list = new List<string>(); map[p] = list; }
                list.Add(sb.ToString());
            }
            return true;
        }, IntPtr.Zero);
        return map;
    }
}

public class GvEtwFpsTracker : IDisposable {
    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_PROPERTIES {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong KernelTime;
        public ulong UserTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT {
        public byte ProcessorNumber;
        public byte Alignment;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    private delegate void EventRecordCallback(ref EVENT_RECORD eventRecord);

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_HEADER {
        public ushort Size;
        public ushort FieldTypeFlags;
        public uint Type;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE {
        public EVENT_TRACE_HEADER Header;
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public IntPtr MofData;
        public uint MofLength;
        public uint ClientContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME {
        public short wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TIME_ZONE_INFORMATION {
        public int Bias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string StandardName;
        public SYSTEMTIME StandardDate;
        public int StandardBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DaylightName;
        public SYSTEMTIME DaylightDate;
        public int DaylightBias;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACE_LOGFILE_HEADER {
        public uint BufferSize, Version, ProviderVersion, NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution, MaximumFileSize, LogFileMode, BuffersWritten;
        public Guid LogInstanceGuid;
        public IntPtr LoggerName, LogFileName;
        public TIME_ZONE_INFORMATION TimeZone;
        public long BootTime, PerfFreq, StartTime;
        public uint ReservedFlags, BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_LOGFILE {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string LogFileName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint LogFileMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public uint BufferSize, Filled, EventsLost;
        public EventRecordCallback EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTrace(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTrace(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte level, ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern ulong OpenTrace(ref EVENT_TRACE_LOGFILE logfile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);

    private static readonly Guid DxgiGuid = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid DxgKrnlGuid = new Guid("802EC45A-1E99-4B83-9920-87C98277BA9D");
    private const string SessionName = "GameVaultLiveFPS";
    private const ulong InvalidTrace = ulong.MaxValue;

    private IntPtr _propsPtr = IntPtr.Zero;
    private ulong _sessionHandle = 0;
    private ulong _traceHandle = InvalidTrace;
    private Thread _thread;
    private EventRecordCallback _callbackDelegate;
    private readonly object _lock = new object();
    private readonly Dictionary<int, List<long>> _dxgiFrames = new Dictionary<int, List<long>>();
    private readonly Dictionary<int, List<long>> _dxgFrames = new Dictionary<int, List<long>>();
    private readonly Dictionary<int, Dictionary<string, double>> _lastDetails = new Dictionary<int, Dictionary<string, double>>();
    public bool IsActive { get; private set; }
    public string LastError { get; private set; }

    public bool Start() {
        int propsSize = Marshal.SizeOf(typeof(EVENT_TRACE_PROPERTIES)) + 1024;
        _propsPtr = Marshal.AllocHGlobal(propsSize);
        ResetProps(propsSize);
        ControlTrace(0, SessionName, _propsPtr, 1); // stop stale if present
        ResetProps(propsSize);

        uint rc = StartTrace(out _sessionHandle, SessionName, _propsPtr);
        if (rc != 0) {
            LastError = "StartTrace rc=" + rc;
            return false;
        }
        Guid dxgi = DxgiGuid;
        Guid dxg = DxgKrnlGuid;
        EnableTraceEx2(_sessionHandle, ref dxgi, 1, 5, 0, 0, 0, IntPtr.Zero);
        EnableTraceEx2(_sessionHandle, ref dxg, 1, 5, 0x1, 0, 0, IntPtr.Zero);

        _callbackDelegate = OnEvent;
        var log = new EVENT_TRACE_LOGFILE();
        log.LoggerName = SessionName;
        log.LogFileMode = 0x00000100 | 0x10000000;
        log.EventRecordCallback = _callbackDelegate;

        _traceHandle = OpenTrace(ref log);
        if (_traceHandle == InvalidTrace || _traceHandle == 0) {
            LastError = "OpenTrace failed";
            ControlTrace(_sessionHandle, SessionName, _propsPtr, 1);
            return false;
        }

        IsActive = true;
        _thread = new Thread(() => {
            try {
                ProcessTrace(new ulong[] { _traceHandle }, 1, IntPtr.Zero, IntPtr.Zero);
            } catch {}
        });
        _thread.IsBackground = true;
        _thread.Start();
        return true;
    }

    private void ResetProps(int propsSize) {
        for (int i = 0; i < propsSize; i++) Marshal.WriteByte(_propsPtr, i, 0);
        var props = new EVENT_TRACE_PROPERTIES();
        props.Wnode.BufferSize = (uint)propsSize;
        props.Wnode.Flags = 0x00020000;
        props.Wnode.ClientContext = 1;
        props.LogFileMode = 0x00000100;
        props.BufferSize = 64;
        props.LoggerNameOffset = (uint)Marshal.SizeOf(typeof(EVENT_TRACE_PROPERTIES));
        Marshal.StructureToPtr(props, _propsPtr, false);
    }

    private void OnEvent(ref EVENT_RECORD rec) {
        int pid = unchecked((int)rec.EventHeader.ProcessId);
        if (pid <= 4) return;
        ushort eid = rec.EventHeader.EventDescriptor.Id;
        Guid prov = rec.EventHeader.ProviderId;
        long now = Stopwatch.GetTimestamp();

        if (prov == DxgiGuid && eid == 42) {
            lock (_lock) {
                List<long> list;
                if (!_dxgiFrames.TryGetValue(pid, out list)) { list = new List<long>(); _dxgiFrames[pid] = list; }
                list.Add(now);
            }
        } else if (prov == DxgKrnlGuid && eid == 184) {
            lock (_lock) {
                List<long> list;
                if (!_dxgFrames.TryGetValue(pid, out list)) { list = new List<long>(); _dxgFrames[pid] = list; }
                list.Add(now);
            }
        }
    }

    public Dictionary<int, double> SampleFps(double windowSeconds) {
        long now = Stopwatch.GetTimestamp();
        long cutoff = now - (long)(windowSeconds * Stopwatch.Frequency);
        var res = new Dictionary<int, double>();
        lock (_lock) {
            _lastDetails.Clear();
            PruneAndCollect(_dxgiFrames, cutoff, windowSeconds, res, false, _lastDetails);
            PruneAndCollect(_dxgFrames, cutoff, windowSeconds, res, true, _lastDetails);
        }
        return res;
    }

    public Dictionary<string, double> GetFrameDetails(int pid) {
        lock (_lock) {
            Dictionary<string, double> d;
            if (_lastDetails.TryGetValue(pid, out d)) return new Dictionary<string, double>(d);
        }
        return null;
    }

    private static void PruneAndCollect(Dictionary<int, List<long>> map, long cutoff, double windowSeconds, Dictionary<int, double> res, bool fallbackOnly, Dictionary<int, Dictionary<string, double>> details) {
        var dead = new List<int>();
        foreach (var kv in map) {
            var list = kv.Value;
            int idx = 0;
            while (idx < list.Count && list[idx] < cutoff) idx++;
            if (idx > 0) list.RemoveRange(0, idx);
            if (list.Count == 0) { dead.Add(kv.Key); continue; }
            if (fallbackOnly && res.ContainsKey(kv.Key)) continue;
            res[kv.Key] = Math.Round(list.Count / windowSeconds, 2);
            if (list.Count >= 3) {
                var dts = new List<double>(list.Count - 1);
                for (int i = 1; i < list.Count; i++) {
                    double dtMs = (list[i] - list[i - 1]) * 1000.0 / Stopwatch.Frequency;
                    if (dtMs > 1.0 && dtMs < 1500.0) dts.Add(dtMs);
                }
                if (dts.Count >= 2) {
                    dts.Sort();
                    double sum = 0;
                    foreach (double x in dts) sum += x;
                    double avgFt = sum / dts.Count;
                    double p99Ft = dts[Math.Min(dts.Count - 1, (int)(dts.Count * 0.99))];
                    double minFt = dts[0];
                    double maxFt = dts[dts.Count - 1];
                    details[kv.Key] = new Dictionary<string, double> {
                        { "avg_frametime_ms", Math.Round(avgFt, 2) },
                        { "p99_frametime_ms", Math.Round(p99Ft, 2) },
                        { "one_percent_low_fps", Math.Round(1000.0 / p99Ft, 1) },
                        { "min_fps", Math.Round(1000.0 / maxFt, 1) },
                        { "max_fps", Math.Round(Math.Min(9999.0, 1000.0 / minFt), 1) }
                    };
                }
            }
        }
        foreach (int k in dead) map.Remove(k);
    }

    public void Dispose() {
        IsActive = false;
        try {
            if (_propsPtr != IntPtr.Zero) ControlTrace(_sessionHandle, SessionName, _propsPtr, 1);
        } catch {}
        try {
            if (_traceHandle != 0 && _traceHandle != InvalidTrace) CloseTrace(_traceHandle);
        } catch {}
        try {
            if (_thread != null && _thread.IsAlive) _thread.Join(1000);
        } catch {}
        if (_propsPtr != IntPtr.Zero) {
            Marshal.FreeHGlobal(_propsPtr);
            _propsPtr = IntPtr.Zero;
        }
    }
}
"@

$LAUNCHER_PROCS = [System.Collections.Generic.HashSet[string]]::new([string[]]@(
    "steam", "epicgameslauncher", "eadestop", "eadesktop", "ealauncher",
    "xboxpcapp", "gamelaunchhelper", "minecraft", "minecraftlauncher",
    "riotclientservices", "riotclientux", "galaxyclient", "battle.net"
), [System.StringComparer]::OrdinalIgnoreCase)

$EXCLUDED_PROCS = [System.Collections.Generic.HashSet[string]]::new([string[]]@(
    "idle", "system", "registry", "smss", "csrss", "wininit", "services", "lsass", "svchost",
    "dwm", "explorer", "taskmgr", "searchhost", "shellexperiencehost", "startmenuexperiencehost",
    "textinputhost", "applicationframehost", "runtimebroker", "systemsettings", "lockapp",
    "chrome", "msedge", "msedgewebview2", "firefox", "brave", "opera", "vivaldi",
    "antigravity ide", "code", "devenv", "cursor", "wsl", "wslservice", "vmmemwsl",
    "powershell", "pwsh", "cmd", "windowsterminal", "conhost", "openconsole",
    "steam", "steamwebhelper", "steamservice", "gameoverlayui", "gameoverlayui64", "steamerrorreporter", "epicgameslauncher", "epicwebhelper",
    "eosoverlayrenderer-win64-shipping", "eoshost", "epiconlineservices", "epiconlineservicesuserhelper", "epiconlineservicesuihelper",
    "ealaucher", "ealauncher", "eadesktop", "eabackgroundservice",
    "beservice", "beservice_x64", "battleye", "easyanticheat", "easyanticheat_eos", "easyanticheat_launcher",
    "ubisoftconnect", "ubisoftgamelauncher", "upc", "vgc", "vgtray",
    "xboxapp", "xboxpcapp", "gamingservices", "gamingservicesnet", "gamelaunchhelper",
    "gamebar", "gamebarftserver", "crashpad_handler", "cefsharp.browsersubprocess",
    "itch", "itch-setup", "riotclientservices", "riotclientux", "galaxyclient", "battle.net",
    "discord", "spotify", "zulip", "msteams", "ms-teams", "slack",
    "obs64", "fl64", "musehub", "razercortex", "razeraxon", "rzappengine",
    "virtualbox", "virtualboxvm", "unity hub", "phaser launcher", "lockdownbrowser",
    "nvidia overlay", "nvcontainer", "igfxem", "igfxext", "igfxtray", "igcctray", "python", "python3"
), [System.StringComparer]::OrdinalIgnoreCase)

function Get-GvConfig {
    $cfgFile = Join-Path $gvLocalDir "config.json"
    $cfgJson = $null
    try {
        if (Test-Path -LiteralPath $cfgFile) {
            $cfgJson = Get-Content -LiteralPath $cfgFile -Raw -Encoding UTF8 | ConvertFrom-Json
        }
    } catch {}

    $resolvedUrl = ""
    if ($ServerUrl -and $ServerUrl.Trim()) { $resolvedUrl = $ServerUrl.Trim() }
    elseif ($env:GAMEVAULT_URL -and $env:GAMEVAULT_URL.Trim()) { $resolvedUrl = $env:GAMEVAULT_URL.Trim() }
    elseif ($cfgJson -and $cfgJson.server_url) { $resolvedUrl = [string]$cfgJson.server_url }
    else { $resolvedUrl = "https://gamevault-tyler-tejas.vercel.app" }
    $resolvedUrl = $resolvedUrl.TrimEnd("/")

    $resolvedKey = $null
    if ($AgentKey -and $AgentKey.Trim()) { $resolvedKey = $AgentKey.Trim() }
    elseif ($env:GV_AGENT_KEY -and $env:GV_AGENT_KEY.Trim()) { $resolvedKey = $env:GV_AGENT_KEY.Trim() }
    elseif ($cfgJson -and $cfgJson.agent_key) { $resolvedKey = ([string]$cfgJson.agent_key).Trim() }
    else {
        try {
            $stateFile = Join-Path $PSScriptRoot "monitor_state.json"
            if (Test-Path -LiteralPath $stateFile) {
                $st = Get-Content -LiteralPath $stateFile -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($st -and $st.agent_secret) { $resolvedKey = [string]$st.agent_secret }
            }
        } catch {}
    }

    $userLabel = if ($cfgJson -and $cfgJson.user_name) { [string]$cfgJson.user_name } else { "" }
    return @{
        server_url = $resolvedUrl
        agent_key  = $resolvedKey
        user_name  = $userLabel
    }
}

$gvResolvedCfg = Get-GvConfig
$ServerUrl = $gvResolvedCfg.server_url
$gvAgentKey = $gvResolvedCfg.agent_key
$gvUserLabel = $gvResolvedCfg.user_name
$gvLastApiOk = $false

function Normalize-GameText {
    param([string]$Text)
    if (-not $Text) { return "" }
    $s = [string]$Text
    if ($s -notmatch '[^\x00-\x7F]') { return $s }
    $cp1252 = [System.Text.Encoding]::GetEncoding(1252)
    $utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
    $reNonAscii = [regex]'[^\x00-\x7F]+'
    for ($pass = 0; $pass -lt 3; $pass++) {
        $next = $reNonAscii.Replace($s, {
            param($m)
            $run = $m.Value
            $sb = New-Object System.Text.StringBuilder
            $buf = New-Object 'System.Collections.Generic.List[byte]'
            $origChars = New-Object 'System.Collections.Generic.List[char]'
            $flush = {
                if ($buf.Count -eq 0) { return }
                $bytes = $buf.ToArray()
                $n = $bytes.Length
                $idx = 0
                while ($idx -lt $n) {
                    $b0 = $bytes[$idx]
                    $seqLen = 0
                    if ($b0 -ge 0xC2 -and $b0 -le 0xDF -and ($idx + 1) -lt $n -and $bytes[$idx + 1] -ge 0x80 -and $bytes[$idx + 1] -le 0xBF) {
                        $seqLen = 2
                    } elseif ($b0 -ge 0xE0 -and $b0 -le 0xEF -and ($idx + 2) -lt $n -and $bytes[$idx + 1] -ge 0x80 -and $bytes[$idx + 1] -le 0xBF -and $bytes[$idx + 2] -ge 0x80 -and $bytes[$idx + 2] -le 0xBF) {
                        $seqLen = 3
                    } elseif ($b0 -ge 0xF0 -and $b0 -le 0xF4 -and ($idx + 3) -lt $n -and $bytes[$idx + 1] -ge 0x80 -and $bytes[$idx + 1] -le 0xBF -and $bytes[$idx + 2] -ge 0x80 -and $bytes[$idx + 2] -le 0xBF -and $bytes[$idx + 3] -ge 0x80 -and $bytes[$idx + 3] -le 0xBF) {
                        $seqLen = 4
                    }
                    $ok = $false
                    if ($seqLen -gt 0) {
                        try {
                            $dec = $utf8Strict.GetString($bytes, $idx, $seqLen)
                            $bad = $false
                            foreach ($dc in $dec.ToCharArray()) {
                                $code = [int]$dc
                                if ($code -lt 32 -or ($code -ge 0x7F -and $code -le 0x9F) -or $code -eq 0xFFFD) {
                                    $bad = $true; break
                                }
                            }
                            if (-not $bad -and $dec.Length -gt 0) {
                                [void]$sb.Append($dec)
                                $idx += $seqLen
                                $ok = $true
                            }
                        } catch {}
                    }
                    if (-not $ok) {
                        [void]$sb.Append($origChars[$idx])
                        $idx++
                    }
                }
                $buf.Clear()
                $origChars.Clear()
            }
            foreach ($ch in $run.ToCharArray()) {
                $code = [int]$ch
                $bVal = -1
                if ($code -ge 0x80 -and $code -le 0xFF) {
                    $bVal = $code
                } else {
                    try {
                        $enc = $cp1252.GetBytes([string]$ch)
                        if ($enc.Length -eq 1 -and ($enc[0] -ne 63 -or $ch -eq '?')) {
                            $bVal = [int]$enc[0]
                        }
                    } catch {}
                }
                if ($bVal -ge 0) {
                    $buf.Add([byte]$bVal)
                    $origChars.Add($ch)
                } else {
                    & $flush
                    [void]$sb.Append($ch)
                }
            }
            & $flush
            return $sb.ToString()
        })
        if ($next -eq $s) { break }
        $s = $next
    }
    return $s
}

function Clean-GameTitle {
    param([string]$Title, [string]$Default = "")
    if (-not $Title) { return $Default }
    $s = Normalize-GameText $Title
    $s = [regex]::Replace($s, '[\u200B\u200C\u200D\uFEFF]+', '')
    $s = $s.Replace([char]0x00A0, ' ')
    $s = [regex]::Replace($s, '[ \t]*[\u00AE\u2122\u2120]+|[ \t]*[\(\[]\s*(?:TM|R|SM)\s*[\)\]]', '', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    $s = [regex]::Replace($s, '\s+', ' ').Trim()
    if (-not $s) { return $Default }
    return $s
}

function Get-GvAgentKey {
    if ($script:gvAgentKey) { return $script:gvAgentKey }
    return $null
}

function Invoke-GvApi {
    param([string]$Method, [string]$Path, $Body = $null)
    $uri = "$ServerUrl$Path"
    $headers = @{}
    $agentKey = Get-GvAgentKey
    if ($agentKey) { $headers["X-GV-Agent-Key"] = $agentKey }
    try {
        if ($Method -eq "GET") {
            $res = Invoke-RestMethod -Uri $uri -Method Get -Headers $headers -TimeoutSec 15
        } else {
            $json = $Body | ConvertTo-Json -Depth 7 -Compress
            $utf8Bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
            $res = Invoke-RestMethod -Uri $uri -Method Post -Headers $headers -ContentType "application/json; charset=utf-8" -Body $utf8Bytes -TimeoutSec 15
        }
        $script:gvLastApiOk = $true
        return $res
    } catch {
        $script:gvLastApiOk = $false
        return $null
    }
}

function Get-ComputerSpecs {
    $cs = Get-CimInstance Win32_ComputerSystem -ErrorAction SilentlyContinue
    $cpu = Get-CimInstance Win32_Processor -ErrorAction SilentlyContinue | Select-Object -First 1
    $gpus = @(Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue)
    $gpu = $gpus | Where-Object { $_.Name -notmatch 'Basic Display|Virtual|Remote' } | Select-Object -First 1
    if (-not $gpu) { $gpu = $gpus | Select-Object -First 1 }

    $dimmBytes = (Get-CimInstance Win32_PhysicalMemory -ErrorAction SilentlyContinue | Measure-Object -Property Capacity -Sum).Sum
    $ramGb = if ($dimmBytes -and $dimmBytes -gt 0) {
        [int][math]::Max(1, [math]::Round($dimmBytes / 1GB))
    } elseif ($cs -and $cs.TotalPhysicalMemory) {
        [int][math]::Max(1, [math]::Round($cs.TotalPhysicalMemory / 1GB))
    } else { 16 }
    $model = if ($cs -and $cs.Model) { $cs.Model.Trim() } else { "PC" }
    $rigName = "$($env:COMPUTERNAME) ($model)"
    if ($rigName.Length -gt 60) { $rigName = $env:COMPUTERNAME.Substring(0, [math]::Min(60, $env:COMPUTERNAME.Length)) }

    $res = @([GvDisplayProbe]::GetStandardResolutions())
    return @{
        rig_name       = $rigName
        cpu_model      = $(if ($cpu -and $cpu.Name) { $cpu.Name.Trim() } else { "Unknown CPU" })
        gpu_model      = $(if ($gpu -and $gpu.Name) { $gpu.Name.Trim() } else { "Unknown GPU" })
        driver_version = $(if ($gpu -and $gpu.DriverVersion) { $gpu.DriverVersion.Trim() } else { "unknown" })
        ram_gb         = $ramGb
        resolutions    = $res
    }
}

function Get-InstalledGames {
    $games = New-Object System.Collections.Generic.List[object]
    $seenKeys = @{}
    function Add-DetectedGame {
        param($Item)
        if (-not $Item -or -not $Item.title) { return }
        $Item.title = Clean-GameTitle ([string]$Item.title)
        if (-not $Item.title) { return }
        if ($Item.developer) { $Item.developer = (Normalize-GameText ([string]$Item.developer)).Trim() }
        if ($Item.genre) { $Item.genre = (Normalize-GameText ([string]$Item.genre)).Trim() }
        if ($Item.storefront) { $Item.storefront = (Normalize-GameText ([string]$Item.storefront)).Trim() }
        $key = "$($Item.title.ToLower())|$($Item.storefront.ToLower())"
        if ($seenKeys.ContainsKey($key)) { return }
        $seenKeys[$key] = $true
        [void]$games.Add($Item)
    }

    $drives = @(Get-PSDrive -PSProvider FileSystem -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Root)

    # 1. Xbox / Microsoft Store (<Drive>:\XboxGames\*\Content + GamingServices + Store Appx)
    $xboxRoots = @()
    foreach ($d in $drives) {
        $xr = Join-Path $d "XboxGames"
        if (Test-Path $xr) {
            Get-ChildItem $xr -Directory -ErrorAction SilentlyContinue | ForEach-Object {
                $c = Join-Path $_.FullName "Content"
                if (Test-Path $c) { $xboxRoots += @{ dir = $c; fallback = $_.Name } }
            }
        }
    }
    foreach ($xr in $xboxRoots) {
        $contentDir = $xr.dir
        $cfgPath = Join-Path $contentDir "MicrosoftGame.Config"
        $manifestPath = Join-Path $contentDir "appxmanifest.xml"
        $title = $xr.fallback; $dev = "Microsoft Studios"; $ver = "unknown"
        if (Test-Path $cfgPath) {
            try {
                [xml]$xml = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8
                if ($xml.Game.ShellVisuals.DefaultDisplayName) { $title = $xml.Game.ShellVisuals.DefaultDisplayName }
                if ($xml.Game.ShellVisuals.PublisherDisplayName) { $dev = $xml.Game.ShellVisuals.PublisherDisplayName }
                if ($xml.Game.Identity.Version) { $ver = $xml.Game.Identity.Version }
            } catch {}
        } elseif (Test-Path $manifestPath) {
            try {
                [xml]$xml = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8
                if ($xml.Package.Properties.DisplayName) { $title = $xml.Package.Properties.DisplayName }
                if ($xml.Package.Properties.PublisherDisplayName) { $dev = $xml.Package.Properties.PublisherDisplayName }
                if ($xml.Package.Identity.Version) { $ver = $xml.Package.Identity.Version }
            } catch {}
        }
        $exeItem = Get-ChildItem $contentDir -Filter '*.exe' -ErrorAction SilentlyContinue |
            Where-Object { $_.BaseName -notmatch '^(gamelaunchhelper|crash|unins|redist|vc_redist)' } | Select-Object -First 1
        if ($exeItem) {
            if ($exeItem.VersionInfo.ProductVersion -and $ver -eq "unknown") { $ver = $exeItem.VersionInfo.ProductVersion }
            Add-DetectedGame @{
                title = $title; storefront = "Xbox / Microsoft Store"; developer = $dev
                genre = $(if ($title -match 'Minecraft') { "Simulation" } else { "Action" })
                exe = $exeItem.Name; install_dir = $contentDir; game_version = $ver
            }
        }
    }

    # 2. Minecraft Java Edition (%APPDATA%\.minecraft, Modrinth, PrismLauncher, CurseForge)
    $mcDir = Join-Path $env:APPDATA ".minecraft"
    $mcVerDir = Join-Path $mcDir "versions"
    if (Test-Path $mcVerDir) {
        $latestVer = Get-ChildItem $mcVerDir -Directory -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        Add-DetectedGame @{
            title = "Minecraft: Java Edition"; storefront = "Minecraft Launcher"; developer = "Mojang Studios"
            genre = "Simulation"; exe = "javaw.exe"; install_dir = $mcDir
            game_version = $(if ($latestVer) { $latestVer.Name } else { "1.21" })
        }
    }

    # 3. Steam (registry + config/libraryfolders.vdf + steamapps/libraryfolders.vdf + all <Drive>:\SteamLibrary)
    $libDirs = New-Object System.Collections.Generic.List[string]
    $steamReg = Get-ItemProperty 'HKLM:\Software\WOW6432Node\Valve\Steam','HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue | Select-Object -First 1
    $steamPath = if ($steamReg -and $steamReg.InstallPath) { $steamReg.InstallPath } elseif ($steamReg -and $steamReg.SteamPath) { $steamReg.SteamPath } else { $null }
    if ($steamPath -and (Test-Path $steamPath)) {
        $libDirs.Add($steamPath)
        foreach ($vdfRel in @("steamapps\libraryfolders.vdf", "config\libraryfolders.vdf")) {
            $vdf = Join-Path $steamPath $vdfRel
            if (Test-Path $vdf) {
                foreach ($m in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw -Encoding UTF8), '"path"\s+"([^"]+)"')) {
                    $p = $m.Groups[1].Value -replace '\\\\', '\'
                    if ((Test-Path $p) -and -not $libDirs.Contains($p)) { $libDirs.Add($p) }
                }
            }
        }
    }
    foreach ($d in $drives) {
        foreach ($sub in @("SteamLibrary", "Games\Steam")) {
            $p = Join-Path $d $sub
            if ((Test-Path $p) -and -not $libDirs.Contains($p)) { $libDirs.Add($p) }
        }
    }
    foreach ($lib in $libDirs) {
        $sa = Join-Path $lib "steamapps"
        if (-not (Test-Path $sa)) { continue }
        Get-ChildItem $sa -Filter "appmanifest_*.acf" -ErrorAction SilentlyContinue | ForEach-Object {
            $raw = Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8
            $appid = ([regex]::Match($raw, '"appid"\s+"(\d+)"')).Groups[1].Value
            $name = ([regex]::Match($raw, '"name"\s+"([^"]+)"')).Groups[1].Value
            $idir = ([regex]::Match($raw, '"installdir"\s+"([^"]+)"')).Groups[1].Value
            $build = ([regex]::Match($raw, '"buildid"\s+"([^"]+)"')).Groups[1].Value
            if (-not $name -or $name -match 'Steamworks|Proton|Redistributable') { return }
            $fullDir = Join-Path (Join-Path $sa "common") $idir
            $exeItem = if (Test-Path $fullDir) {
                Get-ChildItem $fullDir -Filter "*.exe" -Depth 2 -ErrorAction SilentlyContinue |
                    Where-Object { $_.BaseName -notmatch 'crash|unins|redist|setup|launcher' } |
                    Sort-Object Length -Descending | Select-Object -First 1
            }
            $dev = if ($exeItem -and $exeItem.VersionInfo.CompanyName) { $exeItem.VersionInfo.CompanyName.Trim() } else { "Steam" }
            Add-DetectedGame @{
                title = $name; storefront = "Steam"; developer = $dev; genre = "Action"
                exe = $(if ($exeItem) { $exeItem.Name } else { "" }); install_dir = $fullDir
                steam_appid = $appid; game_version = $(if ($build) { $build } else { "unknown" })
            }
        }
    }

    # 4. Epic Games Launcher manifests (excluding engine/plugin items)
    $epicDir = 'C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests'
    if (Test-Path $epicDir) {
        Get-ChildItem $epicDir -Filter '*.item' -ErrorAction SilentlyContinue | ForEach-Object {
            try {
                $j = Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
                $cats = @($j.AppCategories) -join ','
                if ($cats -match 'engines|plugins|ue') { return }
                if (-not $j.bIsExecutable -and -not $j.LaunchExecutable) { return }
                if (-not (Test-Path $j.InstallLocation)) { return }
                $exeName = if ($j.LaunchExecutable) { [System.IO.Path]::GetFileName($j.LaunchExecutable) } else { "" }
                Add-DetectedGame @{
                    title = $j.DisplayName; storefront = "Epic Games Store"; developer = "Epic Games"
                    genre = "Action"; exe = $exeName; install_dir = $j.InstallLocation
                    game_version = $(if ($j.AppVersionString) { $j.AppVersionString } else { "unknown" })
                }
            } catch {}
        }
    }

    # 5. itch.io (%APPDATA%\itch\apps\* + custom installLocations in config.json + receipt.json.gz)
    $itchAppRoots = @((Join-Path $env:APPDATA "itch\apps"))
    $itchCfg = Join-Path $env:APPDATA "itch\config.json"
    if (Test-Path $itchCfg) {
        try {
            $ic = Get-Content -LiteralPath $itchCfg -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($ic.installLocations) {
                foreach ($prop in $ic.installLocations.PSObject.Properties) {
                    $p = $prop.Value.path
                    if ($p -and (Test-Path $p) -and ($itchAppRoots -notcontains $p)) { $itchAppRoots += $p }
                }
            }
        } catch {}
    }
    foreach ($iRoot in $itchAppRoots) {
        if (-not (Test-Path $iRoot)) { continue }
        Get-ChildItem $iRoot -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -ne "downloads" } | ForEach-Object {
            $appDir = $_.FullName
            $title = $_.Name; $dev = "itch.io"; $ver = "unknown"; $relYear = $null; $exeRel = $null
            $recGz = Join-Path $appDir ".itch\receipt.json.gz"
            if (Test-Path $recGz) {
                try {
                    $fs = [IO.File]::OpenRead($recGz)
                    $gz = New-Object IO.Compression.GZipStream($fs, [IO.Compression.CompressionMode]::Decompress)
                    $sr = New-Object IO.StreamReader($gz)
                    $rec = $sr.ReadToEnd() | ConvertFrom-Json
                    $sr.Close()
                    if ($rec.game.title) { $title = $rec.game.title }
                    if ($rec.game.user.displayName) { $dev = $rec.game.user.displayName }
                    elseif ($rec.game.user.username) { $dev = $rec.game.user.username }
                    if ($rec.build.userVersion) { $ver = $rec.build.userVersion }
                    elseif ($rec.build.version) { $ver = "build-$($rec.build.version)" }
                    if ($rec.game.publishedAt -match '^(\d{4})') { $relYear = [int]$matches[1] }
                    $exeFromFiles = @($rec.files) | Where-Object { $_ -like '*.exe' -and $_ -notmatch 'unins|crash|UnityCrashHandler' } | Select-Object -First 1
                    if ($exeFromFiles) { $exeRel = $exeFromFiles }
                } catch {}
            }
            $exeItem = if ($exeRel -and (Test-Path (Join-Path $appDir $exeRel))) { Get-Item (Join-Path $appDir $exeRel) }
                       else { Get-ChildItem $appDir -Filter '*.exe' -Recurse -Depth 2 -ErrorAction SilentlyContinue | Where-Object { $_.BaseName -notmatch 'crash|unins|redist|UnityCrashHandler' } | Sort-Object Length -Descending | Select-Object -First 1 }
            if ($exeItem) {
                if ($exeItem.VersionInfo.ProductVersion) { $ver = ($exeItem.VersionInfo.ProductVersion.Trim() -split '\s+')[0] }
                if ($dev -eq "itch.io" -and $exeItem.VersionInfo.CompanyName) { $dev = $exeItem.VersionInfo.CompanyName.Trim() }
                Add-DetectedGame @{
                    title = $title; storefront = "itch.io"; developer = $dev; genre = "Indie"
                    exe = $exeItem.Name; install_dir = $appDir; game_version = $ver; release_year = $relYear
                }
            }
        }
    }

    # 6. EA App / Origin (<Drive>:\Program Files\EA Games, Origin Games, registry)
    $eaDirs = New-Object System.Collections.Generic.List[string]
    foreach ($d in $drives) {
        foreach ($sub in @("Program Files\EA Games", "Program Files (x86)\Origin Games", "EA Games")) {
            $r = Join-Path $d $sub
            if (Test-Path $r) {
                Get-ChildItem $r -Directory -ErrorAction SilentlyContinue | ForEach-Object { $eaDirs.Add($_.FullName) }
            }
        }
    }
    foreach ($rk in @('HKLM:\SOFTWARE\WOW6432Node\EA Games\*','HKLM:\SOFTWARE\EA Games\*')) {
        Get-ItemProperty $rk -ErrorAction SilentlyContinue | ForEach-Object {
            if ($_.'Install Dir' -and (Test-Path $_.'Install Dir') -and -not $eaDirs.Contains($_.'Install Dir')) { $eaDirs.Add($_.'Install Dir') }
        }
    }
    foreach ($ed in $eaDirs) {
        $exeItem = Get-ChildItem $ed -Filter '*.exe' -Recurse -Depth 3 -ErrorAction SilentlyContinue |
            Where-Object { $_.BaseName -notmatch 'unins|cleanup|touchup|activation|redist|crash' } |
            Sort-Object Length -Descending | Select-Object -First 1
        if ($exeItem) {
            $ver = if ($exeItem.VersionInfo.ProductVersion) { $exeItem.VersionInfo.ProductVersion } else { "unknown" }
            $dev = if ($exeItem.VersionInfo.CompanyName) { $exeItem.VersionInfo.CompanyName } else { "Electronic Arts" }
            $t = if ($exeItem.VersionInfo.ProductName) { $exeItem.VersionInfo.ProductName.Trim() } else { [System.IO.Path]::GetFileName($ed.TrimEnd('\')) }
            Add-DetectedGame @{
                title = $t; storefront = "EA App"; developer = $dev; genre = "Action"
                exe = $exeItem.Name; install_dir = $ed; game_version = $ver
            }
        }
    }

    # 7. GOG Galaxy (registry + <Drive>:\GOG Games)
    Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\GOG.com\Games\*' -ErrorAction SilentlyContinue | ForEach-Object {
        if ($_.path -and (Test-Path $_.path)) {
            $exeName = if ($_.exe) { [System.IO.Path]::GetFileName($_.exe) } else { "" }
            Add-DetectedGame @{
                title = $_.gameName; storefront = "GOG"; developer = "GOG"; genre = "Action"
                exe = $exeName; install_dir = $_.path; game_version = $(if ($_.ver) { $_.ver } else { "unknown" })
            }
        }
    }

    # 8. Ubisoft Connect
    Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\*' -ErrorAction SilentlyContinue | ForEach-Object {
        if ($_.InstallDir -and (Test-Path $_.InstallDir)) {
            $exeItem = Get-ChildItem $_.InstallDir -Filter '*.exe' -Depth 2 -ErrorAction SilentlyContinue |
                Where-Object { $_.BaseName -notmatch 'unins|crash|redist|upc' } | Sort-Object Length -Descending | Select-Object -First 1
            if ($exeItem) {
                Add-DetectedGame @{
                    title = $(if ($exeItem.VersionInfo.ProductName) { $exeItem.VersionInfo.ProductName.Trim() } else { [System.IO.Path]::GetFileName($_.InstallDir.TrimEnd('\')) })
                    storefront = "Ubisoft Connect"; developer = "Ubisoft"; genre = "Action"
                    exe = $exeItem.Name; install_dir = $_.InstallDir; game_version = $(Clean-ExeVersion $exeItem)
                }
            }
        }
    }

    # 9. Riot Games (C:\ProgramData\Riot Games\RiotClientInstalls.json + <Drive>:\Riot Games)
    $riotJson = 'C:\ProgramData\Riot Games\RiotClientInstalls.json'
    if (Test-Path $riotJson) {
        try {
            $rj = Get-Content -LiteralPath $riotJson -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($prop in $rj.associated_client.PSObject.Properties) {
                $rDir = $prop.Name -replace '/','\'
                if ($rDir -and (Test-Path $rDir)) {
                    $exeItem = Get-ChildItem $rDir -Filter '*.exe' -Recurse -Depth 3 -ErrorAction SilentlyContinue |
                        Where-Object { $_.BaseName -notmatch 'crash|unins|riotclient|installer' } | Sort-Object Length -Descending | Select-Object -First 1
                    if ($exeItem) {
                        Add-DetectedGame @{
                            title = $(if ($exeItem.VersionInfo.ProductName) { $exeItem.VersionInfo.ProductName } else { [System.IO.Path]::GetFileName($rDir.TrimEnd('\')) })
                            storefront = "Riot Client"; developer = "Riot Games"; genre = "Action"
                            exe = $exeItem.Name; install_dir = $rDir; game_version = "unknown"
                        }
                    }
                }
            }
        } catch {}
    }

    # 10. Roblox Player
    $rbxExe = Get-ChildItem "$env:LOCALAPPDATA\Roblox\Versions" -Filter 'RobloxPlayerBeta.exe' -Recurse -Depth 2 -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($rbxExe) {
        Add-DetectedGame @{
            title = "Roblox"; storefront = "Roblox"; developer = "Roblox Corporation"
            genre = "Simulation"; exe = $rbxExe.Name; install_dir = $rbxExe.DirectoryName
            game_version = $(Clean-ExeVersion $rbxExe)
        }
    }

    # 11. Standalone PC Games (Start Menu "Play *.lnk" and <Drive>:\Games\*)
    foreach ($smDir in @("$env:APPDATA\Microsoft\Windows\Start Menu\Programs", "$env:PROGRAMDATA\Microsoft\Windows\Start Menu\Programs")) {
        Get-ChildItem $smDir -Recurse -Filter 'Play *.lnk' -ErrorAction SilentlyContinue | ForEach-Object {
            try {
                $sc = (New-Object -ComObject WScript.Shell).CreateShortcut($_.FullName)
                if ($sc.TargetPath -and (Test-Path $sc.TargetPath) -and $sc.TargetPath -like '*.exe') {
                    $fi = Get-Item $sc.TargetPath
                    $t = ($_.BaseName -replace '^Play\s+','').Trim()
                    $dev = if ($fi.VersionInfo.CompanyName) { $fi.VersionInfo.CompanyName.Trim() } else { [System.IO.Path]::GetFileName([System.IO.Path]::GetDirectoryName($fi.DirectoryName)) }
                    $ver = if ($fi.VersionInfo.ProductVersion) { ($fi.VersionInfo.ProductVersion.Trim() -split '\s+')[0] } else { "unknown" }
                    Add-DetectedGame @{
                        title = $t; storefront = "Direct"; developer = $(if ($dev) { $dev } else { "Unknown" })
                        genre = "Action"; exe = $fi.Name; install_dir = $fi.DirectoryName; game_version = $ver
                    }
                }
            } catch {}
        }
    }

    return $games.ToArray()
}

function Get-TelemetrySnapshot {
    $cpu = 0.0
    $gpuByPid = @{}
    $vramDedByPid = @{}
    $vramShrByPid = @{}
    $perfOk = $false
    $vramOk = $false

    try {
        $samples = (Get-Counter '\Processor Information(_Total)\% Processor Time','\GPU Engine(*)\Utilization Percentage','\GPU Process Memory(*)\Dedicated Usage','\GPU Process Memory(*)\Shared Usage' -ErrorAction SilentlyContinue).CounterSamples
        $engineSums = @{} # pid -> { engtype -> sum }
        foreach ($s in $samples) {
            if ($s.Path -like '*% processor time*') {
                $cpu = [math]::Min(100.0, [math]::Max(0.0, [double]$s.CookedValue))
                $perfOk = $true
            } elseif ($s.Path -like '*\utilization percentage' -and $s.InstanceName -match 'pid_(\d+)_.*_engtype_([^_]*)$') {
                $perfOk = $true
                $pidInt = [int]$matches[1]
                $eng = if ($matches[2]) { $matches[2] } else { "other" }
                if (-not $engineSums.ContainsKey($pidInt)) { $engineSums[$pidInt] = @{} }
                if (-not $engineSums[$pidInt].ContainsKey($eng)) { $engineSums[$pidInt][$eng] = 0.0 }
                $engineSums[$pidInt][$eng] += [double]$s.CookedValue
            } elseif ($s.InstanceName -match '^pid_(\d+)_') {
                $vramOk = $true
                $pidInt = [int]$matches[1]
                if ($s.Path -like '*\dedicated usage') {
                    if (-not $vramDedByPid.ContainsKey($pidInt)) { $vramDedByPid[$pidInt] = 0.0 }
                    $vramDedByPid[$pidInt] += [double]$s.CookedValue
                } elseif ($s.Path -like '*\shared usage') {
                    if (-not $vramShrByPid.ContainsKey($pidInt)) { $vramShrByPid[$pidInt] = 0.0 }
                    $vramShrByPid[$pidInt] += [double]$s.CookedValue
                }
            }
        }
        foreach ($pidKey in $engineSums.Keys) {
            $maxEng = 0.0
            foreach ($val in $engineSums[$pidKey].Values) {
                if ($val -gt $maxEng) { $maxEng = $val }
            }
            $gpuByPid[$pidKey] = [math]::Min(100.0, [math]::Max(0.0, [math]::Round($maxEng, 2)))
        }
    } catch {
        try {
            $c = (Get-Counter '\Processor Information(_Total)\% Processor Time' -ErrorAction SilentlyContinue).CounterSamples | Select-Object -First 1
            if ($c) { $cpu = [math]::Min(100.0, [math]::Max(0.0, [double]$c.CookedValue)); $perfOk = $true }
        } catch {}
    }

    return @{
        cpu           = [math]::Round($cpu, 2)
        gpu_by_pid    = $gpuByPid
        vram_ded_pid  = $vramDedByPid
        vram_shr_pid  = $vramShrByPid
        perf_counters = $perfOk
        vram_counters = $vramOk
    }
}

function Get-VramMb {
    param($Snap, [int]$GamePid)
    $ded = if ($Snap.vram_ded_pid.ContainsKey($GamePid)) { [double]$Snap.vram_ded_pid[$GamePid] } else { 0.0 }
    $shr = if ($Snap.vram_shr_pid.ContainsKey($GamePid)) { [double]$Snap.vram_shr_pid[$GamePid] } else { 0.0 }
    # Discrete GPUs populate Dedicated Usage; integrated GPUs (e.g. Intel Graphics) use Shared Usage.
    $bytes = if ($ded -gt 0) { $ded } else { $shr }
    return [int][math]::Max(0, [math]::Round($bytes / 1MB))
}

function Clean-ExeVersion {
    param($Target)
    try {
        $vi = if ($Target.VersionInfo) { $Target.VersionInfo } elseif ($Target.MainModule) { $Target.MainModule.FileVersionInfo } else { $null }
        foreach ($raw in @($vi.ProductVersion, $vi.FileVersion)) {
            if ($raw) {
                $v = (($raw.Trim() -replace '\s*,\s*', '.') -split '\s+')[0]
                if ($v) { return $v }
            }
        }
    } catch {}
    return "unknown"
}

function Infer-StorefrontFromContext {
    param([string]$ExePath, [string]$ParentName)
    if ($ExePath -match '\\steamapps\\') { return "Steam" }
    if ($ExePath -match '\\XboxGames\\|\\WindowsApps\\') { return "Xbox / Microsoft Store" }
    if ($ExePath -match '\\Epic Games\\') { return "Epic Games Store" }
    if ($ExePath -match '\\itch\\apps\\') { return "itch.io" }
    if ($ExePath -match '\\Roblox\\') { return "Roblox" }
    if ($ExePath -match '\\EA Games\\|\\Origin Games\\') { return "EA App" }
    if ($ExePath -match '\\.minecraft\\') { return "Minecraft Launcher" }
    if ($ExePath -match '\\Riot Games\\') { return "Riot Client" }
    if ($ExePath -match '\\GOG Galaxy\\|\\GOG Games\\') { return "GOG" }
    if ($ExePath -match '\\Battle\.net\\') { return "Battle.net" }
    switch -Regex ($ParentName) {
        '^steam$' { return "Steam" }
        '^epicgameslauncher$' { return "Epic Games Store" }
        '^itch$' { return "itch.io" }
        '^(eadesktop|ealauncher)$' { return "EA App" }
        '^(xboxpcapp|gamelaunchhelper)$' { return "Xbox / Microsoft Store" }
        '^minecraft' { return "Minecraft Launcher" }
        '^riotclient' { return "Riot Client" }
        '^galaxyclient$' { return "GOG" }
        '^battle\.net$' { return "Battle.net" }
    }
    return "Direct"
}

function Detect-GraphicsPreset {
    param([string]$ExePath, [string]$ProcName)
    # 1. Minecraft Java options.txt
    if ($ProcName -match '^(javaw|java)$') {
        $mcOpts = Join-Path $env:APPDATA ".minecraft\options.txt"
        if (Test-Path $mcOpts) {
            try {
                $txt = Get-Content -LiteralPath $mcOpts -Raw -Encoding UTF8
                if ($txt -match 'graphicsMode:(\d+)') {
                    switch ($matches[1]) {
                        "0" { return "Low" }
                        "1" { return "High" }
                        "2" { return "Ultra" }
                    }
                }
            } catch {}
        }
    }
    # 2. Minecraft for Windows (Bedrock) options.txt
    if ($ProcName -eq "Minecraft.Windows") {
        $bedOpts = Join-Path $env:LOCALAPPDATA "Packages\Microsoft.MinecraftUWP_8wekyb3d8bbwe\LocalState\games\com.mojang\minecraftpe\options.txt"
        if (Test-Path $bedOpts) {
            try {
                $txt = Get-Content -LiteralPath $bedOpts -Raw -Encoding UTF8
                if ($txt -match 'gfx_fancygraphics:0') { return "Low" }
                if ($txt -match 'gfx_fancygraphics:1') {
                    if ($txt -match 'gfx_raytracing:1') { return "Ultra" }
                    return "High"
                }
            } catch {}
        }
    }
    # 3. Unreal Engine GameUserSettings.ini under %LOCALAPPDATA%
    if ($ExePath) {
        $stem = [System.IO.Path]::GetFileNameWithoutExtension($ExePath) -replace '-Win64-Shipping$',''
        $ueIni = Get-ChildItem (Join-Path $env:LOCALAPPDATA "$stem\Saved\Config\Windows*\GameUserSettings.ini") -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($ueIni) {
            try {
                $ini = Get-Content -LiteralPath $ueIni.FullName -Raw -Encoding UTF8
                $vals = @([regex]::Matches($ini, 'sg\.\w+Quality=(\d+)') | ForEach-Object { [int]$_.Groups[1].Value } | Select-Object -Unique)
                if ($vals.Count -eq 1) {
                    switch ($vals[0]) {
                        0 { return "Low" }
                        1 { return "Medium" }
                        2 { return "High" }
                        { $_ -ge 3 } { return "Ultra" }
                    }
                }
            } catch {}
        }
    }
    return "Custom"
}

function Collect-ProcessGameMetadata {
    param($Proc, [string[]]$Titles, [string]$ExePath, [string]$ParentName, [string]$CmdLine, $InstalledMatch = $null)
    $title = $null
    $dev = $null
    $ver = Clean-ExeVersion $Proc
    $relYear = [datetime]::Now.Year
    $store = Infer-StorefrontFromContext -ExePath $ExePath -ParentName $ParentName
    $genre = "Action"

    if ($InstalledMatch) {
        $title = $InstalledMatch.title
        $dev = $InstalledMatch.developer
        if ($InstalledMatch.storefront) { $store = $InstalledMatch.storefront }
        if ($InstalledMatch.genre) { $genre = $InstalledMatch.genre }
        if ($InstalledMatch.game_version -and $InstalledMatch.game_version -ne "unknown") { $ver = $InstalledMatch.game_version }
    }

    # Check MicrosoftGame.Config or appxmanifest.xml next to running exe (Xbox/Store games)
    if ($ExePath) {
        $dir = [System.IO.Path]::GetDirectoryName($ExePath)
        $cfgPath = Join-Path $dir "MicrosoftGame.Config"
        $appxPath = Join-Path $dir "appxmanifest.xml"
        if (Test-Path $cfgPath) {
            try {
                [xml]$xml = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8
                if ($xml.Game.ShellVisuals.DefaultDisplayName) { $title = $xml.Game.ShellVisuals.DefaultDisplayName }
                if ($xml.Game.ShellVisuals.PublisherDisplayName) { $dev = $xml.Game.ShellVisuals.PublisherDisplayName }
                if ($xml.Game.Identity.Version) { $ver = $xml.Game.Identity.Version }
                $store = "Xbox / Microsoft Store"
            } catch {}
        } elseif (Test-Path $appxPath) {
            try {
                [xml]$xml = Get-Content -LiteralPath $appxPath -Raw -Encoding UTF8
                if ($xml.Package.Properties.DisplayName) { $title = $xml.Package.Properties.DisplayName }
                if ($xml.Package.Properties.PublisherDisplayName) { $dev = $xml.Package.Properties.PublisherDisplayName }
                if ($xml.Package.Identity.Version) { $ver = $xml.Package.Identity.Version }
                $store = "Xbox / Microsoft Store"
            } catch {}
        }
        try {
            $fi = Get-Item $ExePath -ErrorAction SilentlyContinue
            if ($fi -and $fi.LastWriteTime.Year -ge 1970) { $relYear = $fi.LastWriteTime.Year }
        } catch {}
    }

    # Extract PE version metadata directly from running executable
    try {
        $vi = $Proc.MainModule.FileVersionInfo
        if (-not $title) {
            if ($vi.ProductName -and $vi.ProductName.Trim() -and $vi.ProductName.Trim() -notmatch '^(Microsoft|Java)') {
                $title = $vi.ProductName.Trim()
            } elseif ($vi.FileDescription -and $vi.FileDescription.Trim() -and $vi.FileDescription.Trim() -notmatch '^(Java|OpenJDK)') {
                $title = $vi.FileDescription.Trim()
            }
        }
        if (-not $dev -and $vi.CompanyName -and $vi.CompanyName.Trim()) {
            $dev = $vi.CompanyName.Trim()
        }
    } catch {}

    # Fallback to visible window title or process name
    if (-not $title -and $Titles.Count -gt 0 -and $Titles[0]) {
        $title = ($Titles[0] -split '\s+[-|]\s+')[0].Trim()
    }
    if (-not $title) { $title = $Proc.ProcessName }
    $title = Clean-GameTitle $title -Default $Proc.ProcessName
    if (-not $dev) { $dev = "Unknown" }
    $dev = (Normalize-GameText $dev).Trim()
    if (-not $dev) { $dev = "Unknown" }
    $store = (Normalize-GameText $store).Trim()
    $genre = (Normalize-GameText $genre).Trim()

    return @{
        pid             = $Proc.Id
        process_name    = $Proc.ProcessName
        exe_path        = $ExePath
        titles          = $Titles
        cmd_line        = $CmdLine
        game_version    = $ver
        graphics_preset = (Detect-GraphicsPreset -ExePath $ExePath -ProcName $Proc.ProcessName)
        game            = @{
            title        = $title
            storefront   = $store
            developer    = $dev
            genre        = $genre
            release_year = $relYear
        }
    }
}

$script:httpStatCache = @{}
$script:robloxPlaceCache = @{}

function New-StatItem {
    param(
        [string]$Key,
        [string]$Label,
        $Value,
        [string]$Unit = "",
        [string]$Category = "Gameplay",
        [string]$Source = "Monitor",
        [string]$PlayerName = ""
    )
    if ($null -eq $Value) { return $null }
    $sVal = "$Value".Trim()
    if (-not $sVal) { return $null }
    if ($sVal.Length -gt 255) { $sVal = $sVal.Substring(0, 255) }
    return @{
        stat_key    = $Key
        stat_label  = $Label
        stat_value  = $sVal
        stat_unit   = $Unit
        category    = $Category
        source      = $Source
        player_name = $PlayerName
    }
}

function Get-PlayerIdentities {
    $list = New-Object System.Collections.Generic.List[object]
    $seen = @{}
    function Add-Identity {
        param([string]$Plat, [string]$Name, [string]$ExtId = "")
        if (-not $Plat -or -not $Name) { return }
        $clean = $Name.Trim()
        if (-not $clean) { return }
        $k = "$($Plat.ToLower())|$($clean.ToLower())"
        if ($seen.ContainsKey($k)) { return }
        $seen[$k] = $true
        [void]$list.Add(@{
            platform_name = $Plat
            player_name   = $clean
            external_id   = $ExtId
            source        = "auto"
        })
    }

    # 1. Xbox Live (Windows Registry)
    try {
        $xb = Get-ItemProperty 'HKCU:\Software\Microsoft\XboxLive' -ErrorAction SilentlyContinue
        if ($xb -and $xb.Gamertag) { Add-Identity "Xbox Live" $xb.Gamertag ([string]$xb.Xuid) }
    } catch {}

    # 2. Minecraft Java Edition
    $mcMs = Join-Path $env:APPDATA ".minecraft\launcher_accounts_microsoft_store.json"
    if (Test-Path $mcMs) {
        try {
            $mj = Get-Content -LiteralPath $mcMs -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($prop in $mj.accounts.PSObject.Properties) {
                $acc = $prop.Value
                if ($acc.minecraftProfile -and $acc.minecraftProfile.name) {
                    Add-Identity "Minecraft Launcher" $acc.minecraftProfile.name ([string]$acc.minecraftProfile.id)
                }
                if ($acc.username) { Add-Identity "Xbox Live" $acc.username ([string]$acc.remoteAuthedXuid) }
            }
        } catch {}
    }
    $mcCache = Join-Path $env:APPDATA ".minecraft\usercache.json"
    if (Test-Path $mcCache) {
        try {
            $uc = Get-Content -LiteralPath $mcCache -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($entry in @($uc) | Select-Object -First 3) {
                if ($entry.name) { Add-Identity "Minecraft Launcher" $entry.name ([string]$entry.uuid) }
            }
        } catch {}
    }

    # 3. Minecraft Bedrock (options.txt)
    $bedOpts = Join-Path $env:LOCALAPPDATA "Packages\Microsoft.MinecraftUWP_8wekyb3d8bbwe\LocalState\games\com.mojang\minecraftpe\options.txt"
    if (Test-Path $bedOpts) {
        try {
            $line = Select-String -Path $bedOpts -Pattern '^mp_username:(.+)$' -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($line) { Add-Identity "Xbox / Microsoft Store" $line.Matches[0].Groups[1].Value.Trim() "" }
        } catch {}
    }

    # 4. Roblox (appStorage.json)
    $rbxApp = Join-Path $env:LOCALAPPDATA "Roblox\LocalStorage\appStorage.json"
    if (Test-Path $rbxApp) {
        try {
            $rj = Get-Content -LiteralPath $rbxApp -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($rj.Username) { Add-Identity "Roblox" $rj.Username ([string]$rj.UserId) }
        } catch {}
    }

    # 5. Steam (loginusers.vdf)
    $steamUsers = "C:\Program Files (x86)\Steam\config\loginusers.vdf"
    if (Test-Path $steamUsers) {
        try {
            $raw = Get-Content -LiteralPath $steamUsers -Raw -Encoding UTF8
            $blocks = [regex]::Matches($raw, '"(\d{17})"\s*\{([^\}]+)\}')
            foreach ($b in $blocks) {
                $sid = $b.Groups[1].Value
                $pm = [regex]::Match($b.Groups[2].Value, '"PersonaName"\s+"([^"]+)"')
                if ($pm.Success) { Add-Identity "Steam" $pm.Groups[1].Value $sid }
            }
        } catch {}
    }

    # 6. itch.io (receipts)
    $itchApps = Join-Path $env:APPDATA "itch\apps"
    if (Test-Path $itchApps) {
        Get-ChildItem $itchApps -Directory -ErrorAction SilentlyContinue | ForEach-Object {
            $recGz = Join-Path $_.FullName ".itch\receipt.json.gz"
            if (Test-Path $recGz) {
                try {
                    $fs = [IO.File]::OpenRead($recGz)
                    $gz = New-Object IO.Compression.GZipStream($fs, [IO.Compression.CompressionMode]::Decompress)
                    $sr = New-Object IO.StreamReader($gz)
                    $rec = $sr.ReadToEnd() | ConvertFrom-Json
                    $sr.Close()
                    if ($rec.game.user.username) { Add-Identity "itch.io" $rec.game.user.username ([string]$rec.game.user.id) }
                } catch {}
            }
        }
    }

    return $list.ToArray()
}

function Get-RobloxExperienceInfo {
    param([string]$PlaceId)
    if (-not $PlaceId) { return $null }
    if ($script:robloxPlaceCache.ContainsKey($PlaceId)) { return $script:robloxPlaceCache[$PlaceId] }
    try {
        $u = Invoke-RestMethod "https://apis.roblox.com/universes/v1/places/$PlaceId/universe" -TimeoutSec 3
        if ($u -and $u.universeId) {
            $g = Invoke-RestMethod "https://games.roblox.com/v1/games?universeIds=$($u.universeId)" -TimeoutSec 3
            if ($g -and $g.data -and $g.data.Count -gt 0) {
                $info = @{
                    universe_id = [string]$u.universeId
                    name        = [string]$g.data[0].name
                    playing     = $g.data[0].playing
                    visits      = $g.data[0].visits
                    max_players = $g.data[0].maxPlayers
                }
                $script:robloxPlaceCache[$PlaceId] = $info
                return $info
            }
        }
    } catch {}
    return $null
}

function Get-MinecraftSaveStats {
    param([string]$PreferredPlayer = "")
    $out = New-Object System.Collections.Generic.List[object]
    $mcDir = Join-Path $env:APPDATA ".minecraft"
    $savesDir = Join-Path $mcDir "saves"
    $player = $PreferredPlayer

    $logPath = Join-Path $mcDir "logs\latest.log"
    if (Test-Path $logPath) {
        try {
            $lines = @(Get-Content -LiteralPath $logPath -Tail 120 -Encoding UTF8 -ErrorAction SilentlyContinue)
            foreach ($l in $lines) {
                if (-not $player -and $l -match 'Setting user:\s+([^\s\r\n]+)') { $player = $matches[1].Trim() }
                if ($l -match 'Connecting to\s+([^\s,]+)') {
                    [void]$out.Add((New-StatItem "mc_server" "Minecraft Server" $matches[1] "" "World" "MC latest.log" $player))
                }
                if ($l -match 'Saving chunks for level .ServerLevel\[([^\]]+)\]') {
                    [void]$out.Add((New-StatItem "mc_active_world" "Active World" $matches[1] "" "World" "MC latest.log" $player))
                }
            }
        } catch {}
    }

    if (Test-Path $savesDir) {
        $latestSave = Get-ChildItem $savesDir -Directory -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($latestSave) {
            [void]$out.Add((New-StatItem "mc_latest_world" "Latest Save World" $latestSave.Name "" "World" "MC Save Data" $player))
            $statFile = Get-ChildItem (Join-Path $latestSave.FullName "stats") -Filter "*.json" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if ($statFile) {
                try {
                    $sj = Get-Content -LiteralPath $statFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
                    $c = $sj.stats.'minecraft:custom'
                    if ($c) {
                        if ($null -ne $c.'minecraft:play_time') {
                            $mins = [math]::Round([double]$c.'minecraft:play_time' / 1200.0, 1)
                            [void]$out.Add((New-StatItem "mc_world_playtime" "World Play Time" $mins "min" "Gameplay" "MC Stats JSON" $player))
                        }
                        if ($null -ne $c.'minecraft:walk_one_cm') {
                            [void]$out.Add((New-StatItem "mc_walk_distance" "Walk Distance" ([math]::Round([double]$c.'minecraft:walk_one_cm' / 100.0, 1)) "m" "Gameplay" "MC Stats JSON" $player))
                        }
                        if ($null -ne $c.'minecraft:sprint_one_cm') {
                            [void]$out.Add((New-StatItem "mc_sprint_distance" "Sprint Distance" ([math]::Round([double]$c.'minecraft:sprint_one_cm' / 100.0, 1)) "m" "Gameplay" "MC Stats JSON" $player))
                        }
                        foreach ($pair in @(
                            @("minecraft:mob_kills", "mc_mob_kills", "Mob Kills"),
                            @("minecraft:player_kills", "mc_player_kills", "Player Kills"),
                            @("minecraft:deaths", "mc_deaths", "Deaths"),
                            @("minecraft:jump", "mc_jumps", "Jumps"),
                            @("minecraft:damage_dealt", "mc_damage_dealt", "Damage Dealt"),
                            @("minecraft:damage_taken", "mc_damage_taken", "Damage Taken")
                        )) {
                            $pv = $c.($pair[0])
                            if ($null -ne $pv) {
                                [void]$out.Add((New-StatItem $pair[1] $pair[2] $pv "" "Gameplay" "MC Stats JSON" $player))
                            }
                        }
                    }
                    if ($sj.stats.'minecraft:mined') {
                        $mSum = 0
                        foreach ($mp in $sj.stats.'minecraft:mined'.PSObject.Properties) { $mSum += [int]$mp.Value }
                        [void]$out.Add((New-StatItem "mc_blocks_mined" "Blocks Mined" $mSum "" "Gameplay" "MC Stats JSON" $player))
                    }
                    if ($sj.stats.'minecraft:crafted') {
                        $cSum = 0
                        foreach ($cp in $sj.stats.'minecraft:crafted'.PSObject.Properties) { $cSum += [int]$cp.Value }
                        [void]$out.Add((New-StatItem "mc_items_crafted" "Items Crafted" $cSum "" "Gameplay" "MC Stats JSON" $player))
                    }
                } catch {}
            }
            $advFile = Get-ChildItem (Join-Path $latestSave.FullName "advancements") -Filter "*.json" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if ($advFile) {
                try {
                    $aj = Get-Content -LiteralPath $advFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
                    $doneCount = 0
                    foreach ($ap in $aj.PSObject.Properties) {
                        if ($ap.Name -notlike '*recipes*' -and $ap.Value.done -eq $true) { $doneCount++ }
                    }
                    [void]$out.Add((New-StatItem "mc_advancements" "Advancements Unlocked" $doneCount "" "Gameplay" "MC Advancements" $player))
                } catch {}
            }
        }
    }

    $optsPath = Join-Path $mcDir "options.txt"
    if (Test-Path $optsPath) {
        try {
            $optTxt = Get-Content -LiteralPath $optsPath -Raw -Encoding UTF8
            if ($optTxt -match 'renderDistance:(\d+)') { [void]$out.Add((New-StatItem "mc_render_distance" "Render Distance" $matches[1] "chunks" "Engine" "MC options.txt" $player)) }
            if ($optTxt -match 'maxFps:(\d+)') { [void]$out.Add((New-StatItem "mc_max_fps" "FPS Cap" $matches[1] "fps" "Engine" "MC options.txt" $player)) }
        } catch {}
    }
    return @{ player = $player; stats = @($out | Where-Object { $_ -ne $null }) }
}

function Get-JsonPathValue {
    param($Obj, [string]$PathExpr)
    $cur = $Obj
    foreach ($part in ($PathExpr -split '\.')) {
        if ($null -eq $cur) { return $null }
        if ($part -match '^\d+$' -and ($cur -is [System.Collections.IList])) {
            $idx = [int]$part
            if ($idx -lt $cur.Count) { $cur = $cur[$idx] } else { return $null }
        } else {
            $prop = $cur.PSObject.Properties[$part]
            if ($prop) { $cur = $prop.Value } else { return $null }
        }
    }
    return $cur
}

function Eval-StatWatchers {
    param($Watchers, [string]$GameTitle, [string]$PlayerName)
    $out = New-Object System.Collections.Generic.List[object]
    foreach ($w in @($Watchers)) {
        $wt = if ($w.game_title) { $w.game_title.Trim() } else { "*" }
        if ($wt -ne "*" -and $wt.ToLower() -ne $GameTitle.ToLower()) { continue }
        $effPlayer = if ($w.player_name) { $w.player_name } elseif ($PlayerName) { $PlayerName } else { "" }
        $target = [Environment]::ExpandEnvironmentVariables([string]$w.source_target)
        if ($effPlayer) { $target = $target -replace '\{player\}', $effPlayer }
        $target = $target -replace '\{game\}', $GameTitle
        $val = $null
        try {
            switch ($w.source_type) {
                "file_regex" {
                    $f = Get-ChildItem $target -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
                    if ($f) {
                        $txt = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
                        $ms = [regex]::Matches($txt, [string]$w.extractor)
                        if ($ms.Count -gt 0) {
                            $lastM = $ms[$ms.Count - 1]
                            $val = if ($lastM.Groups.Count -gt 1) { $lastM.Groups[1].Value } else { $lastM.Value }
                        }
                    }
                }
                "json_path" {
                    $f = Get-ChildItem $target -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
                    if ($f) {
                        $j = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8 -ErrorAction SilentlyContinue | ConvertFrom-Json
                        $val = Get-JsonPathValue -Obj $j -PathExpr ([string]$w.extractor)
                    }
                }
                "ini_key" {
                    $f = Get-ChildItem $target -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
                    if ($f) {
                        $pat = '^\s*' + [regex]::Escape([string]$w.extractor) + '\s*[:=]\s*(.+)$'
                        $m = Select-String -Path $f.FullName -Pattern $pat -ErrorAction SilentlyContinue | Select-Object -Last 1
                        if ($m) { $val = $m.Matches[0].Groups[1].Value.Trim() }
                    }
                }
                "registry" {
                    $rp = Get-ItemProperty $target -ErrorAction SilentlyContinue
                    if ($rp) {
                        $p = $rp.PSObject.Properties[[string]$w.extractor]
                        if ($p) { $val = $p.Value }
                    }
                }
                "http_json" {
                    $cacheKey = "$target|$($w.extractor)"
                    $nowTs = [datetime]::Now
                    if ($script:httpStatCache.ContainsKey($cacheKey) -and ($nowTs - $script:httpStatCache[$cacheKey].ts).TotalSeconds -lt 15) {
                        $val = $script:httpStatCache[$cacheKey].val
                    } else {
                        $resp = Invoke-RestMethod $target -TimeoutSec 3 -ErrorAction SilentlyContinue
                        if ($resp) {
                            $val = Get-JsonPathValue -Obj $resp -PathExpr ([string]$w.extractor)
                            $script:httpStatCache[$cacheKey] = @{ ts = $nowTs; val = $val }
                        }
                    }
                }
            }
        } catch {}
        if ($null -ne $val -and "$val".Trim()) {
            $item = New-StatItem -Key $w.stat_key -Label $w.stat_label -Value $val -Unit ([string]$w.stat_unit) -Category ([string]$w.category) -Source "Custom Watcher" -PlayerName $effPlayer
            if ($item) { [void]$out.Add($item) }
        }
    }
    return $out.ToArray()
}

function Get-DiscoveredGameStats {
    param($InstalledGames, $Identities)
    $groups = New-Object System.Collections.Generic.List[object]

    if ($InstalledGames | Where-Object { $_.title -eq 'Minecraft: Java Edition' }) {
        $mcId = $Identities | Where-Object { $_.platform_name -eq 'Minecraft Launcher' } | Select-Object -First 1
        $mcRes = Get-MinecraftSaveStats -PreferredPlayer $(if ($mcId) { $mcId.player_name } else { "" })
        if ($mcRes.stats.Count -gt 0) {
            [void]$groups.Add(@{
                game_title  = "Minecraft: Java Edition"
                storefront  = "Minecraft Launcher"
                player_name = $mcRes.player
                stats       = $mcRes.stats
            })
        }
    }

    if ($InstalledGames | Where-Object { $_.title -eq 'Roblox' }) {
        $rbxId = $Identities | Where-Object { $_.platform_name -eq 'Roblox' } | Select-Object -First 1
        $pName = if ($rbxId) { $rbxId.player_name } else { "" }
        $rStats = New-Object System.Collections.Generic.List[object]
        if ($rbxId -and $rbxId.external_id) {
            [void]$rStats.Add((New-StatItem "roblox_user_id" "Roblox User ID" $rbxId.external_id "" "Identity" "Roblox Storage" $pName))
        }
        $rlog = Get-ChildItem (Join-Path $env:LOCALAPPDATA "Roblox\logs") -Filter "*.log" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($rlog) {
            $pm = Select-String -Path $rlog.FullName -Pattern 'placeid:(\d+)' -ErrorAction SilentlyContinue | Select-Object -Last 1
            if ($pm) {
                $pidStr = $pm.Matches[0].Groups[1].Value
                [void]$rStats.Add((New-StatItem "roblox_last_place_id" "Last Place ID" $pidStr "" "World" "Roblox Log" $pName))
                $exp = Get-RobloxExperienceInfo -PlaceId $pidStr
                if ($exp) {
                    [void]$rStats.Add((New-StatItem "roblox_experience" "Experience" $exp.name "" "World" "Roblox Public API" $pName))
                    if ($null -ne $exp.playing) { [void]$rStats.Add((New-StatItem "roblox_active_players" "Experience Players Online" $exp.playing "" "Gameplay" "Roblox Public API" $pName)) }
                    if ($null -ne $exp.visits) { [void]$rStats.Add((New-StatItem "roblox_total_visits" "Experience Total Visits" $exp.visits "" "Gameplay" "Roblox Public API" $pName)) }
                }
            }
        }
        if ($rStats.Count -gt 0) {
            [void]$groups.Add(@{
                game_title  = "Roblox"
                storefront  = "Roblox"
                player_name = $pName
                stats       = @($rStats | Where-Object { $_ -ne $null })
            })
        }
    }

    $godotRoot = Join-Path $env:APPDATA "Godot\app_userdata"
    if (Test-Path $godotRoot) {
        foreach ($ig in @($InstalledGames)) {
            $idMatch = $Identities | Where-Object { $_.platform_name -eq $ig.storefront } | Select-Object -First 1
            $pName = if ($idMatch) { $idMatch.player_name } else { "" }
            $gdStats = @(Get-GodotGameStats -GameTitle $ig.title -PlayerName $pName)
            if ($gdStats.Count -gt 0) {
                [void]$groups.Add(@{
                    game_title  = $ig.title
                    storefront  = $ig.storefront
                    player_name = $pName
                    stats       = $gdStats
                })
            }
        }
    }

    return $groups.ToArray()
}

function Get-GodotGameStats {
    param([string]$GameTitle, [string]$PlayerName = "")
    $out = New-Object System.Collections.Generic.List[object]
    $logsDir = Join-Path (Join-Path (Join-Path $env:APPDATA "Godot\app_userdata") $GameTitle) "logs"
    if (-not (Test-Path $logsDir)) { return @() }
    $curLog = Join-Path $logsDir "godot.log"
    if (Test-Path $curLog) {
        try {
            $txt = Get-Content -LiteralPath $curLog -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
            if ($txt -match 'Godot Engine (v[^\s]+)') { [void]$out.Add((New-StatItem "engine_version" "Engine" ("Godot " + $matches[1]) "" "Engine" "Godot Log" $PlayerName)) }
            if ($txt -match '(OpenGL API [^\r\n]+|Vulkan[^\r\n]+)') { [void]$out.Add((New-StatItem "graphics_backend" "Renderer" $matches[1].Trim() "" "Engine" "Godot Log" $PlayerName)) }
            if ($txt -match '(?:Local Host Server started on:|Host game server listening on port:)\s*(\d+)') {
                [void]$out.Add((New-StatItem "mp_host_port" "Host Port" $matches[1] "" "Network" "Godot Log" $PlayerName))
            }
            if ($txt -match 'Relay Server acknowledged') { [void]$out.Add((New-StatItem "mp_relay" "Multiplayer Relay" "Connected" "" "Network" "Godot Log" $PlayerName)) }
            $sesHits = ([regex]::Matches($txt, '(?m)^Hit:\s*\S+')).Count
            [void]$out.Add((New-StatItem "godot_session_hits" "Session Hits" $sesHits "" "Combat" "Godot Log" $PlayerName))
            [void]$out.Add((New-StatItem "log_errors" "Engine Log Errors" ([regex]::Matches($txt, '(?m)^ERROR:')).Count "" "Engine" "Godot Log" $PlayerName))
        } catch {}
    }
    $allLogs = @(Get-ChildItem $logsDir -Filter '*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 20)
    if ($allLogs.Count -gt 0) {
        $totalHits = 0
        $targets = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($lf in $allLogs) {
            try {
                $ltxt = Get-Content -LiteralPath $lf.FullName -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
                $ms = [regex]::Matches($ltxt, '(?m)^Hit:\s*(\S+)')
                $totalHits += $ms.Count
                foreach ($m in $ms) { [void]$targets.Add($m.Groups[1].Value.Trim()) }
            } catch {}
        }
        [void]$out.Add((New-StatItem "godot_total_hits" "Logged Combat Hits (All Runs)" $totalHits "" "Combat" "Godot Logs" $PlayerName))
        [void]$out.Add((New-StatItem "godot_sessions_logged" "Runs Logged on PC" $allLogs.Count "" "Progression" "Godot Logs" $PlayerName))
        if ($targets.Count -gt 0) {
            [void]$out.Add((New-StatItem "godot_unique_targets" "Enemy Types Hit" (($targets | Select-Object -First 6) -join ', ') "" "Combat" "Godot Logs" $PlayerName))
        }
    }
    return $out.ToArray()
}

function Detect-SessionPeers {
    param([int]$GamePid, [string]$GameTitle, [string]$ProcName, [string]$SelfPlayer)
    $peers = New-Object System.Collections.Generic.List[object]
    $seen = @{}
    function Add-Peer {
        param([string]$Name, [string]$Source)
        if (-not $Name) { return }
        $clean = $Name.Trim()
        if ($clean.Length -lt 2 -or $clean.Length -gt 60) { return }
        if ($SelfPlayer -and $clean.ToLower() -eq $SelfPlayer.ToLower()) { return }
        if ($clean -match '^(Unknown|Server|Host|Player|Survivor|System|Thread|Client)$') { return }
        $k = $clean.ToLower()
        if ($seen.ContainsKey($k)) { return }
        $seen[$k] = $true
        [void]$peers.Add(@{ peer_name = $clean; peer_source = $Source })
    }

    $netStats = New-Object System.Collections.Generic.List[object]
    try {
        $tcps = @(Get-NetTCPConnection -OwningProcess $GamePid -ErrorAction SilentlyContinue)
        $udps = @(Get-NetUDPEndpoint -OwningProcess $GamePid -ErrorAction SilentlyContinue)
        $remote = @($tcps | Where-Object { $_.State -eq 'Established' -and $_.RemoteAddress -notin @('127.0.0.1','::1','0.0.0.0','::') })
        $listen = @($tcps | Where-Object { $_.State -eq 'Listen' })
        $isMp = ($remote.Count -gt 0) -or ($udps.Count -gt 0) -or ($listen.Count -gt 0)
        [void]$netStats.Add((New-StatItem "multiplayer_mode" "Session Mode" $(if ($remote.Count -gt 0) { "Online / Connected ($($remote.Count) endpoints)" } elseif ($udps.Count -gt 0 -or $listen.Count -gt 0) { "Multiplayer Socket Open" } else { "Singleplayer / Local" }) "" "Network" "Win32 NetTCPIP" $SelfPlayer))
        if ($remote.Count -gt 0) {
            [void]$netStats.Add((New-StatItem "remote_endpoints" "Remote Network Peers" $remote.Count "" "Network" "Win32 NetTCPIP" $SelfPlayer))
        }
    } catch {}

    # Minecraft Java live player joins / chat usernames
    if ($ProcName -match '^(javaw|java)$' -or $GameTitle -match 'Minecraft') {
        $mcLog = Join-Path $env:APPDATA ".minecraft\logs\latest.log"
        if (Test-Path $mcLog) {
            try {
                foreach ($line in (Get-Content -LiteralPath $mcLog -Tail 250 -Encoding UTF8 -ErrorAction SilentlyContinue)) {
                    if ($line -match '\[CHAT\]\s+<([A-Za-z0-9_]{2,20})>') { Add-Peer $matches[1] "MC Chat" }
                    elseif ($line -match '([A-Za-z0-9_]{2,20})\s+joined the game') { Add-Peer $matches[1] "MC World Log" }
                    elseif ($line -match 'UUID of player\s+([A-Za-z0-9_]{2,20})') { Add-Peer $matches[1] "MC Auth Log" }
                }
            } catch {}
        }
    }

    # Godot log peer join lines
    $gLog = Join-Path (Join-Path (Join-Path $env:APPDATA "Godot\app_userdata") $GameTitle) "logs\godot.log"
    if (Test-Path $gLog) {
        try {
            foreach ($line in (Get-Content -LiteralPath $gLog -Tail 200 -Encoding UTF8 -ErrorAction SilentlyContinue)) {
                if ($line -match '(?:Player\s+joined|Peer\s+joined|Teammate|Connected\s+player|peer_joined)[:\s]+([A-Za-z0-9_.-]{2,32})') {
                    Add-Peer $matches[1] "Godot Log"
                }
            }
        } catch {}
    }

    return @{
        net_stats = @($netStats | Where-Object { $_ -ne $null })
        peers     = $peers.ToArray()
    }
}

function Resolve-ActivePlayerName {
    param($Detected, $ConfiguredIdentities, $LocalIdentities, $ActiveUser)
    $storeLow = ([string]$Detected.game.storefront).ToLower()
    $titleLow = ([string]$Detected.game.title).ToLower()

    foreach ($pool in @($ConfiguredIdentities, $LocalIdentities)) {
        foreach ($id in @($pool)) {
            $pl = ([string]$id.platform_name).ToLower()
            if ($pl -eq $titleLow -or $pl -eq $storeLow -or
                ($storeLow -match 'xbox|microsoft' -and $pl -match 'xbox') -or
                ($storeLow -match 'minecraft' -and $pl -match 'minecraft') -or
                ($titleLow -match 'minecraft' -and $pl -match 'minecraft')) {
                return $id.player_name
            }
        }
    }
    foreach ($id in @($ConfiguredIdentities)) {
        if ($id.player_name) { return $id.player_name }
    }
    foreach ($id in @($LocalIdentities)) {
        if ($id.player_name) { return $id.player_name }
    }
    if ($ActiveUser -and $ActiveUser.first_name) { return $ActiveUser.first_name }
    return ""
}

function Collect-InGameStats {
    param($Detected, $FpsDetails, $Snap, $ConfiguredIdentities, $LocalIdentities, $StatWatchers, $ActiveUser)
    $stats = New-Object System.Collections.Generic.List[object]
    $seenKeys = @{}
    function Push-Stat {
        param($Item)
        if (-not $Item -or -not $Item.stat_key) { return }
        $k = $Item.stat_key.ToLower()
        if ($seenKeys.ContainsKey($k)) { return }
        $seenKeys[$k] = $true
        [void]$stats.Add($Item)
    }

    $title = [string]$Detected.game.title
    $procName = [string]$Detected.process_name
    $gPid = [int]$Detected.pid
    $player = Resolve-ActivePlayerName -Detected $Detected -ConfiguredIdentities $ConfiguredIdentities -LocalIdentities $LocalIdentities -ActiveUser $ActiveUser

    if ($procName -match '^(javaw|java)$' -or $title -match 'Minecraft: Java') {
        $mc = Get-MinecraftSaveStats -PreferredPlayer $player
        if ($mc.player) { $player = $mc.player }
        foreach ($s in $mc.stats) { Push-Stat $s }
    } elseif ($procName -eq 'Minecraft.Windows' -or $title -match 'Minecraft for Windows') {
        $mojang = Join-Path $env:LOCALAPPDATA "Packages\Microsoft.MinecraftUWP_8wekyb3d8bbwe\LocalState\games\com.mojang"
        $bedOpts = Join-Path $mojang "minecraftpe\options.txt"
        if (Test-Path $bedOpts) {
            try {
                $txt = Get-Content -LiteralPath $bedOpts -Raw -Encoding UTF8
                if ($txt -match 'mp_username:([^\r\n]+)') { $player = $matches[1].Trim() }
                if ($txt -match 'game_difficulty:(\d+)') { Push-Stat (New-StatItem "mc_difficulty" "Difficulty" $matches[1] "" "Gameplay" "Bedrock options.txt" $player) }
                if ($txt -match 'gfx_renderdistance:(\d+)') { Push-Stat (New-StatItem "mc_render_distance" "Render Distance" $matches[1] "chunks" "Engine" "Bedrock options.txt" $player) }
            } catch {}
        }
        $latestW = Get-ChildItem (Join-Path $mojang "minecraftWorlds") -Directory -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($latestW -and (Test-Path (Join-Path $latestW.FullName "levelname.txt"))) {
            $wn = (Get-Content -LiteralPath (Join-Path $latestW.FullName "levelname.txt") -Raw -Encoding UTF8).Trim()
            Push-Stat (New-StatItem "mc_active_world" "Active World" $wn "" "World" "Bedrock Save" $player)
        }
    } elseif ($procName -match '^RobloxPlayer') {
        $rlog = Get-ChildItem (Join-Path $env:LOCALAPPDATA "Roblox\logs") -Filter "*.log" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($rlog) {
            $pm = Select-String -Path $rlog.FullName -Pattern 'placeid:(\d+)' -ErrorAction SilentlyContinue | Select-Object -Last 1
            if ($pm) {
                $pidStr = $pm.Matches[0].Groups[1].Value
                Push-Stat (New-StatItem "roblox_place_id" "Place ID" $pidStr "" "World" "Roblox Live Log" $player)
                $exp = Get-RobloxExperienceInfo -PlaceId $pidStr
                if ($exp) {
                    Push-Stat (New-StatItem "roblox_experience" "Experience" $exp.name "" "World" "Roblox Public API" $player)
                    if ($null -ne $exp.playing) { Push-Stat (New-StatItem "roblox_active_players" "Players Online" $exp.playing "" "Gameplay" "Roblox Public API" $player) }
                    if ($null -ne $exp.visits) { Push-Stat (New-StatItem "roblox_total_visits" "Total Visits" $exp.visits "" "Gameplay" "Roblox Public API" $player) }
                }
            }
        }
    }

    foreach ($gs in (Get-GodotGameStats -GameTitle $title -PlayerName $player)) { Push-Stat $gs }

    $mpRes = Detect-SessionPeers -GamePid $gPid -GameTitle $title -ProcName $procName -SelfPlayer $player
    foreach ($ns in $mpRes.net_stats) { Push-Stat $ns }

    if ($player) {
        Push-Stat (New-StatItem "active_player" "Active Player" $player "" "Identity" "Player Identity" $player)
    }
    if ($Detected.titles -and $Detected.titles.Count -gt 0 -and $Detected.titles[0]) {
        Push-Stat (New-StatItem "window_title" "Window Title" $Detected.titles[0] "" "World" "Window Probe" $player)
    }
    if ($FpsDetails) {
        Push-Stat (New-StatItem "one_percent_low_fps" "1% Low FPS" $FpsDetails["one_percent_low_fps"] "fps" "Performance" "ETW DXGI/DxgKrnl" $player)
        Push-Stat (New-StatItem "min_fps" "Min FPS" $FpsDetails["min_fps"] "fps" "Performance" "ETW DXGI/DxgKrnl" $player)
        Push-Stat (New-StatItem "max_fps" "Max FPS" $FpsDetails["max_fps"] "fps" "Performance" "ETW DXGI/DxgKrnl" $player)
        Push-Stat (New-StatItem "avg_frametime_ms" "Avg Frame Time" $FpsDetails["avg_frametime_ms"] "ms" "Performance" "ETW DXGI/DxgKrnl" $player)
        Push-Stat (New-StatItem "p99_frametime_ms" "P99 Frame Time" $FpsDetails["p99_frametime_ms"] "ms" "Performance" "ETW DXGI/DxgKrnl" $player)
    }
    try {
        $pr = Get-Process -Id $gPid -ErrorAction SilentlyContinue
        if ($pr) {
            Push-Stat (New-StatItem "process_ram_mb" "Process RAM" ([math]::Round($pr.WorkingSet64 / 1MB, 1)) "MB" "Performance" "Win32 Process" $player)
            Push-Stat (New-StatItem "peak_ram_mb" "Peak Process RAM" ([math]::Round($pr.PeakWorkingSet64 / 1MB, 1)) "MB" "Performance" "Win32 Process" $player)
            Push-Stat (New-StatItem "process_threads" "Active Threads" $pr.Threads.Count "" "Engine" "Win32 Process" $player)
            try {
                $mods = @($pr.Modules | ForEach-Object { $_.ModuleName.ToLower() })
                $gfx = if ($mods -contains 'vulkan-1.dll') { "Vulkan" }
                       elseif ($mods -contains 'd3d12.dll') { "DirectX 12" }
                       elseif ($mods -contains 'd3d11.dll') { "DirectX 11" }
                       elseif ($mods -contains 'opengl32.dll') { "OpenGL" }
                       else { $null }
                if ($gfx) { Push-Stat (New-StatItem "graphics_api" "Graphics API" $gfx "" "Engine" "Loaded Modules" $player) }
            } catch {}
        }
        $wp = Get-CimInstance Win32_Process -Filter "ProcessId=$gPid" -ErrorAction SilentlyContinue
        if ($wp) {
            Push-Stat (New-StatItem "disk_read_mb" "Disk Read" ([math]::Round([double]$wp.ReadTransferCount / 1MB, 2)) "MB" "Performance" "Win32 I/O" $player)
            Push-Stat (New-StatItem "disk_write_mb" "Disk Write" ([math]::Round([double]$wp.WriteTransferCount / 1MB, 2)) "MB" "Performance" "Win32 I/O" $player)
        }
    } catch {}

    $devClean = ([string]$Detected.game.developer) -replace '[\\/:*?"<>|]',''
    $titleClean = $title -replace '[\\/:*?"<>|]',''
    $saveDirs = @(
        (Join-Path $env:USERPROFILE "Documents\My Games\$titleClean"),
        (Join-Path $env:USERPROFILE "Saved Games\$titleClean"),
        (Join-Path $env:APPDATA "Godot\app_userdata\$titleClean"),
        (Join-Path $env:LOCALAPPDATA "$titleClean"),
        (Join-Path "$env:LOCALAPPDATA\..\LocalLow" "$devClean\$titleClean")
    ) | Where-Object { $_ -and (Test-Path $_) }
    foreach ($sdir in $saveDirs) {
        $statFiles = Get-ChildItem $sdir -Include '*.json','*.ini','*.cfg' -Recurse -Depth 2 -ErrorAction SilentlyContinue |
            Where-Object { $_.Length -gt 0 -and $_.Length -le 65536 -and $_.DirectoryName -notmatch 'shader_cache|logs' } |
            Select-Object -First 4
        foreach ($sf in $statFiles) {
            try {
                if ($sf.Extension -eq '.json') {
                    $jo = Get-Content -LiteralPath $sf.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
                    foreach ($prop in $jo.PSObject.Properties) {
                        if ($prop.Name -match '^(score|high_?score|level|xp|kills|deaths|wins|losses|gold|coins|rank|rating|wave|stage|health|player_?name|username|difficulty)$' -and
                            ($prop.Value -is [string] -or $prop.Value -is [int] -or $prop.Value -is [long] -or $prop.Value -is [double] -or $prop.Value -is [decimal])) {
                            Push-Stat (New-StatItem ("save_" + $prop.Name.ToLower()) ($prop.Name -replace '_',' ').Trim() $prop.Value "" "Gameplay" $sf.Name $player)
                        }
                    }
                } else {
                    foreach ($line in (Get-Content -LiteralPath $sf.FullName -TotalCount 80 -Encoding UTF8 -ErrorAction SilentlyContinue)) {
                        if ($line -match '^\s*(score|high_?score|level|xp|kills|deaths|wins|gold|coins|rank|wave|difficulty|player_?name|username)\s*[:=]\s*"?([^"\r\n]+)"?\s*$') {
                            $k = $matches[1].ToLower()
                            Push-Stat (New-StatItem ("cfg_" + $k) ($k -replace '_',' ') $matches[2].Trim() "" "Gameplay" $sf.Name $player)
                        }
                    }
                }
            } catch {}
        }
    }

    foreach ($ws in (Eval-StatWatchers -Watchers $StatWatchers -GameTitle $title -PlayerName $player)) {
        Push-Stat $ws
    }

    return @{
        player_name   = $player
        stats         = $stats.ToArray()
        session_peers = $mpRes.peers
    }
}

function Detect-ActiveGame {
    param($Snap, $FpsMap, $InstalledGames, $CustomRules, $KnownCatalogGames, $ActiveCandidateStreak)

    $procs = Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Id -gt 4 }
    $procByPid = @{}
    foreach ($p in $procs) { $procByPid[$p.Id] = $p }
    $wmiByPid = @{}
    try {
        foreach ($wp in (Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)) {
            $wmiByPid[[int]$wp.ProcessId] = $wp
        }
    } catch {}
    $winTitlesByPid = [GvWindowProbe]::GetTitlesByPid()
    function Get-ProcTitles {
        param($Proc)
        $list = @()
        if ($Proc.MainWindowTitle) { $list += $Proc.MainWindowTitle }
        if ($winTitlesByPid.ContainsKey($Proc.Id)) {
            foreach ($t in $winTitlesByPid[$Proc.Id]) {
                if ($t -and ($list -notcontains $t)) { $list += $t }
            }
        }
        return $list
    }
    function Get-ProcContext {
        param($Proc)
        $wp = if ($wmiByPid.ContainsKey($Proc.Id)) { $wmiByPid[$Proc.Id] } else { $null }
        $exePath = ""
        try { if ($wp -and $wp.ExecutablePath) { $exePath = $wp.ExecutablePath } elseif ($Proc.Path) { $exePath = $Proc.Path } } catch {}
        $cmdLine = if ($wp -and $wp.CommandLine) { $wp.CommandLine } else { "" }
        $parentName = ""
        if ($wp -and $wp.ParentProcessId -and $procByPid.ContainsKey([int]$wp.ParentProcessId)) {
            $parentName = $procByPid[[int]$wp.ParentProcessId].ProcessName
        }
        return @{ exe = $exePath; cmd = $cmdLine; parent = $parentName }
    }

    # 1. Optional custom rules configured in Live Monitor UI
    foreach ($rule in @($CustomRules)) {
        $exeStem = ([System.IO.Path]::GetFileNameWithoutExtension($rule.exe)).ToLower()
        foreach ($p in $procs) {
            if ($p.ProcessName.ToLower() -ne $exeStem) { continue }
            $titles = @(Get-ProcTitles $p)
            $joinedTitles = $titles -join " | "
            $ctx = Get-ProcContext $p
            if ($rule.window_match) {
                $matched = ($joinedTitles -match [regex]::Escape($rule.window_match)) -or ($ctx.cmd -match [regex]::Escape($rule.window_match))
                if (-not $matched) { continue }
            }
            $meta = Collect-ProcessGameMetadata -Proc $p -Titles $titles -ExePath $ctx.exe -ParentName $ctx.parent -CmdLine $ctx.cmd
            if ($rule.title) { $meta.game.title = $rule.title }
            if ($rule.storefront) { $meta.game.storefront = $rule.storefront }
            if ($rule.developer) { $meta.game.developer = $rule.developer }
            if ($rule.genre) { $meta.game.genre = $rule.genre }
            if ($rule.graphics_preset -and $rule.graphics_preset -ne "Custom") { $meta.graphics_preset = $rule.graphics_preset }
            return $meta
        }
    }

    # 2. Steam active game (HKCU:\Software\Valve\Steam RunningAppID)
    $steamReg = Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue
    if ($steamReg -and $steamReg.RunningAppID -and [int]$steamReg.RunningAppID -gt 0) {
        $appId = [string]$steamReg.RunningAppID
        $inst = $InstalledGames | Where-Object { $_.steam_appid -eq $appId } | Select-Object -First 1
        $appReg = Get-ItemProperty "HKCU:\Software\Valve\Steam\Apps\$appId" -ErrorAction SilentlyContinue
        $bestProc = $null
        if ($inst -and $inst.install_dir) {
            $dirNorm = $inst.install_dir.ToLower()
            $candidates = $procs | Where-Object {
                if ($EXCLUDED_PROCS.Contains($_.ProcessName)) { return $false }
                $ctx = Get-ProcContext $_
                return $ctx.exe -and $ctx.exe.ToLower().StartsWith($dirNorm)
            }
            $bestProc = $candidates | Sort-Object {
                $g = if ($Snap.gpu_by_pid.ContainsKey($_.Id)) { $Snap.gpu_by_pid[$_.Id] } else { 0 }
                $f = if ($FpsMap.ContainsKey($_.Id)) { $FpsMap[$_.Id] } else { 0 }
                $g + $f
            } -Descending | Select-Object -First 1
        }
        if ($bestProc) {
            $ctx = Get-ProcContext $bestProc
            $titles = @(Get-ProcTitles $bestProc)
            $meta = Collect-ProcessGameMetadata -Proc $bestProc -Titles $titles -ExePath $ctx.exe -ParentName $ctx.parent -CmdLine $ctx.cmd -InstalledMatch $inst
            if (-not $inst -and $appReg -and $appReg.Name) { $meta.game.title = $appReg.Name }
            $meta.game.storefront = "Steam"
            return $meta
        }
    }

    # 3. Scanned installed PC games (Xbox/Store, Steam, Epic, itch.io, EA, GOG, Ubisoft, Riot, Roblox, Minecraft Java, Direct)
    $installedByExe = @{}
    $installedDirs = @()
    foreach ($ig in $InstalledGames) {
        if ($ig.exe) {
            $stem = [System.IO.Path]::GetFileNameWithoutExtension($ig.exe).ToLower()
            if ($stem -and $stem -notin @("javaw", "java") -and -not $EXCLUDED_PROCS.Contains($stem)) { $installedByExe[$stem] = $ig }
        }
        if ($ig.install_dir -and $ig.install_dir.Length -ge 8 -and ($ig.storefront -ne "Minecraft Launcher")) {
            $installedDirs += @{ dir = $ig.install_dir.TrimEnd('\').ToLower() + '\'; game = $ig }
        }
    }
    foreach ($p in $procs) {
        if ($p.ProcessName -match '^(javaw|java)$') {
            $titles = @(Get-ProcTitles $p)
            $joinedTitles = $titles -join " | "
            $ctx = Get-ProcContext $p
            if ($joinedTitles -match 'Minecraft' -or $ctx.cmd -match '\.minecraft|net\.minecraft|PrismLauncher|MultiMC|Modrinth') {
                $mcInst = $InstalledGames | Where-Object { $_.title -eq "Minecraft: Java Edition" } | Select-Object -First 1
                $meta = Collect-ProcessGameMetadata -Proc $p -Titles $titles -ExePath $ctx.exe -ParentName $ctx.parent -CmdLine $ctx.cmd -InstalledMatch $mcInst
                $meta.game.title = "Minecraft: Java Edition"
                $meta.game.storefront = "Minecraft Launcher"
                if ($joinedTitles -match '(\d+\.\d+(?:\.\d+)?)') { $meta.game_version = $matches[1] }
                elseif ($ctx.cmd -match '--version\s+([^\s]+)') { $meta.game_version = $matches[1] }
                return $meta
            }
        }
        $stem = $p.ProcessName.ToLower()
        if ($installedByExe.ContainsKey($stem)) {
            $ig = $installedByExe[$stem]
            $ctx = Get-ProcContext $p
            $titles = @(Get-ProcTitles $p)
            return Collect-ProcessGameMetadata -Proc $p -Titles $titles -ExePath $ctx.exe -ParentName $ctx.parent -CmdLine $ctx.cmd -InstalledMatch $ig
        }
    }
    # Match child game clients running inside an installed game directory (e.g. Wizard101 -> WizardGraphicalClient.exe)
    $dirMatches = @()
    foreach ($p in $procs) {
        if ($EXCLUDED_PROCS.Contains($p.ProcessName)) { continue }
        $ctx = Get-ProcContext $p
        if (-not $ctx.exe) { continue }
        $exeLow = $ctx.exe.ToLower()
        $baseExe = [System.IO.Path]::GetFileNameWithoutExtension($ctx.exe)
        if ($baseExe -match '(crash|unins|redist|setup|updater|bugreporter|helper|webhelper|overlay|eoshost|epiconline|_be$|battleye|easyanticheat|anticheat)') { continue }
        foreach ($entry in $installedDirs) {
            if ($exeLow.StartsWith($entry.dir)) {
                $score = $(if ($Snap.gpu_by_pid.ContainsKey($p.Id)) { $Snap.gpu_by_pid[$p.Id] } else { 0 }) + $(if ($FpsMap.ContainsKey($p.Id)) { $FpsMap[$p.Id] } else { 0 })
                $dirMatches += @{ proc = $p; ctx = $ctx; game = $entry.game; score = $score }
                break
            }
        }
    }
    if ($dirMatches.Count -gt 0) {
        $best = $dirMatches | Sort-Object { $_.score } -Descending | Select-Object -First 1
        $titles = @(Get-ProcTitles $best.proc)
        return Collect-ProcessGameMetadata -Proc $best.proc -Titles $titles -ExePath $best.ctx.exe -ParentName $best.ctx.parent -CmdLine $best.ctx.cmd -InstalledMatch $best.game
    }

    # 4. Any non-excluded process launched by a game launcher OR inside XboxGames/steamapps/Epic/EA/Riot folders
    foreach ($p in $procs) {
        if ($EXCLUDED_PROCS.Contains($p.ProcessName)) { continue }
        $ctx = Get-ProcContext $p
        $fromGameDir = ($ctx.exe -match '\\(XboxGames|steamapps\\common|EA Games|Origin Games|Riot Games)\\') -or
                       ($ctx.exe -match '\\Epic Games\\' -and $ctx.exe -notmatch '\\UE_\d')
        $fromLauncher = $ctx.parent -and $LAUNCHER_PROCS.Contains($ctx.parent)
        if ($fromGameDir -or $fromLauncher) {
            $baseExe = [System.IO.Path]::GetFileNameWithoutExtension($ctx.exe)
            if ($baseExe -match '(crash|unins|redist|setup|launcher|updater|helper|webhelper|overlay)') { continue }
            $titles = @(Get-ProcTitles $p)
            return Collect-ProcessGameMetadata -Proc $p -Titles $titles -ExePath $ctx.exe -ParentName $ctx.parent -CmdLine $ctx.cmd
        }
    }

    # 5. Match any running windowed process whose title matches a Game already in the Catalog
    foreach ($p in $procs) {
        if ($EXCLUDED_PROCS.Contains($p.ProcessName)) { continue }
        $titles = @(Get-ProcTitles $p)
        if ($titles.Count -eq 0) { continue }
        foreach ($rawTitle in $titles) {
            $wt = $rawTitle.Trim().ToLower()
            foreach ($kg in @($KnownCatalogGames)) {
                $kt = $kg.title.Trim().ToLower()
                if ($kt.Length -ge 4 -and ($wt -eq $kt -or $wt.StartsWith($kt + " ") -or $wt.StartsWith($kt + ":"))) {
                    $ctx = Get-ProcContext $p
                    $meta = Collect-ProcessGameMetadata -Proc $p -Titles $titles -ExePath $ctx.exe -ParentName $ctx.parent -CmdLine $ctx.cmd
                    $meta.game.title = $kg.title
                    return $meta
                }
            }
        }
    }

    # 6. Dynamic fallback: any non-excluded active 3D/GPU rendering process (even without presets)
    foreach ($p in $procs) {
        if ($EXCLUDED_PROCS.Contains($p.ProcessName)) { continue }
        $gLoad = if ($Snap.gpu_by_pid.ContainsKey($p.Id)) { $Snap.gpu_by_pid[$p.Id] } else { 0.0 }
        $fps = if ($FpsMap.ContainsKey($p.Id)) { $FpsMap[$p.Id] } else { 0.0 }
        if (($gLoad -ge 5.0 -and $fps -ge 10.0) -or $gLoad -ge 15.0) {
            $ctx = Get-ProcContext $p
            if ($ctx.exe -match '\\Windows\\(System32|SysWOW64|SystemApps|ImmersiveControlPanel)') { continue }
            if (-not $ActiveCandidateStreak.ContainsKey($p.Id)) { $ActiveCandidateStreak[$p.Id] = 0 }
            $ActiveCandidateStreak[$p.Id]++
            if ($ActiveCandidateStreak[$p.Id] -ge 2) {
                $titles = @(Get-ProcTitles $p)
                return Collect-ProcessGameMetadata -Proc $p -Titles $titles -ExePath $ctx.exe -ParentName $ctx.parent -CmdLine $ctx.cmd
            }
        }
    }
    return $null
}

# ---------------- Windows System Tray + Native Desktop Companion HUD ----------------
function Initialize-GvCompanionUI {
    param([bool]$StartVisible, [System.Threading.EventWaitHandle]$ShowEvent, [string]$ServerUrlDefault)
    if ($Once -or $NoTray) { return $null }
    if (-not ("GvCompanionController" -as [type])) {
        $uiCode = @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;

public sealed class GvUiBridge {
    private readonly object _lock = new object();
    public long LiveVersion = 0;
    public long OverviewVersion = 0;

    public string PublicUrl = "";
    public string UserName = "Player";
    public string ThisRigName = "";
    public string SelectedRig = "Auto (Active / Latest PC)";
    public bool CloudOnline = false;
    public bool IsPlaying = false;
    public bool StartupEnabled = false;
    public int PendingQueueCount = 0;
    public string LastSyncText = "Starting...";

    public string LiveBanner = "Standby | Waiting for game launch";
    public string LiveGameTitle = "Ready on this PC";
    public string LiveGameSub = "Launch any PC game - GameVault automatically detects it and records FPS, CPU, GPU, VRAM, and stats.";
    public string LiveFpsText = "-";
    public string LiveCpuText = "-";
    public string LiveGpuText = "-";
    public string LiveVramText = "-";
    public string LiveElapsedText = "-";
    public string SpecsText = "Detecting hardware...";
    public string ReadinessText = "";
    public string IdentitiesText = "No player identities synced yet.";

    public List<string> RigChoices = new List<string>();
    public List<string[]> LiveStatsRows = new List<string[]>();
    public List<string[]> LibraryRows = new List<string[]>();
    public List<string[]> InstalledRows = new List<string[]>();
    public List<string[]> SessionRows = new List<string[]>();
    public List<string[]> StatRows = new List<string[]>();
    public List<string[]> RigRows = new List<string[]>();
    public List<string[]> FriendRows = new List<string[]>();

    private bool _scanRequested = false;
    private bool _refreshRequested = false;
    private bool _exitRequested = false;
    private bool _repairStartupRequested = false;
    private string _switchRigRequested = null;

    public void UpdateLive(
        string publicUrl, string userName, string thisRigName, string selectedRig,
        bool cloudOnline, bool isPlaying, bool startupEnabled, int pendingQueue, string lastSyncText,
        string liveBanner, string gameTitle, string gameSub,
        string fpsText, string cpuText, string gpuText, string vramText, string elapsedText,
        string specsText, string readinessText, List<string[]> liveStatsRows) {
        lock (_lock) {
            if (!string.IsNullOrEmpty(publicUrl)) PublicUrl = publicUrl;
            if (!string.IsNullOrEmpty(userName)) UserName = userName;
            if (!string.IsNullOrEmpty(thisRigName)) ThisRigName = thisRigName;
            SelectedRig = string.IsNullOrEmpty(selectedRig) ? "Auto (Active / Latest PC)" : selectedRig;
            CloudOnline = cloudOnline;
            IsPlaying = isPlaying;
            StartupEnabled = startupEnabled;
            PendingQueueCount = pendingQueue;
            LastSyncText = lastSyncText ?? "";
            LiveBanner = liveBanner ?? "";
            LiveGameTitle = gameTitle ?? "";
            LiveGameSub = gameSub ?? "";
            LiveFpsText = fpsText ?? "-";
            LiveCpuText = cpuText ?? "-";
            LiveGpuText = gpuText ?? "-";
            LiveVramText = vramText ?? "-";
            LiveElapsedText = elapsedText ?? "-";
            SpecsText = specsText ?? "";
            ReadinessText = readinessText ?? "";
            LiveStatsRows = liveStatsRows ?? new List<string[]>();
            LiveVersion++;
        }
    }

    public void UpdateOverview(
        string userName, string selectedRig, string identitiesText,
        List<string> rigChoices, List<string[]> libraryRows, List<string[]> installedRows,
        List<string[]> sessionRows, List<string[]> statRows, List<string[]> rigRows, List<string[]> friendRows) {
        lock (_lock) {
            if (!string.IsNullOrEmpty(userName)) UserName = userName;
            SelectedRig = string.IsNullOrEmpty(selectedRig) ? "Auto (Active / Latest PC)" : selectedRig;
            IdentitiesText = identitiesText ?? "No player identities synced yet.";
            RigChoices = rigChoices ?? new List<string>();
            LibraryRows = libraryRows ?? new List<string[]>();
            InstalledRows = installedRows ?? new List<string[]>();
            SessionRows = sessionRows ?? new List<string[]>();
            StatRows = statRows ?? new List<string[]>();
            RigRows = rigRows ?? new List<string[]>();
            FriendRows = friendRows ?? new List<string[]>();
            OverviewVersion++;
        }
    }

    public void ReadLiveSnapshot(out long ver, out string publicUrl, out string userName, out string selectedRig,
        out bool cloudOnline, out bool isPlaying, out bool startupEnabled, out int pendingQueue, out string lastSyncText,
        out string banner, out string title, out string sub, out string fps, out string cpu, out string gpu, out string vram,
        out string elapsed, out string specs, out string readiness, out List<string[]> liveStats) {
        lock (_lock) {
            ver = LiveVersion;
            publicUrl = PublicUrl; userName = UserName; selectedRig = SelectedRig;
            cloudOnline = CloudOnline; isPlaying = IsPlaying; startupEnabled = StartupEnabled;
            pendingQueue = PendingQueueCount; lastSyncText = LastSyncText;
            banner = LiveBanner; title = LiveGameTitle; sub = LiveGameSub;
            fps = LiveFpsText; cpu = LiveCpuText; gpu = LiveGpuText; vram = LiveVramText; elapsed = LiveElapsedText;
            specs = SpecsText; readiness = ReadinessText;
            liveStats = new List<string[]>(LiveStatsRows);
        }
    }

    public void ReadOverviewSnapshot(out long ver, out string selectedRig, out string identitiesText,
        out List<string> rigChoices, out List<string[]> libraryRows, out List<string[]> installedRows,
        out List<string[]> sessionRows, out List<string[]> statRows, out List<string[]> rigRows, out List<string[]> friendRows) {
        lock (_lock) {
            ver = OverviewVersion;
            selectedRig = SelectedRig;
            identitiesText = IdentitiesText;
            rigChoices = new List<string>(RigChoices);
            libraryRows = new List<string[]>(LibraryRows);
            installedRows = new List<string[]>(InstalledRows);
            sessionRows = new List<string[]>(SessionRows);
            statRows = new List<string[]>(StatRows);
            rigRows = new List<string[]>(RigRows);
            friendRows = new List<string[]>(FriendRows);
        }
    }

    public void RequestScan() { lock (_lock) { _scanRequested = true; } }
    public bool ConsumeScan() { lock (_lock) { bool v = _scanRequested; _scanRequested = false; return v; } }
    public void RequestRefresh() { lock (_lock) { _refreshRequested = true; } }
    public bool ConsumeRefresh() { lock (_lock) { bool v = _refreshRequested; _refreshRequested = false; return v; } }
    public void RequestExit() { lock (_lock) { _exitRequested = true; } }
    public bool IsExitRequested() { lock (_lock) { return _exitRequested; } }
    public void RequestRepairStartup() { lock (_lock) { _repairStartupRequested = true; } }
    public bool ConsumeRepairStartup() { lock (_lock) { bool v = _repairStartupRequested; _repairStartupRequested = false; return v; } }
    public void RequestSwitchRig(string name) { lock (_lock) { _switchRigRequested = name; } }
    public string ConsumeSwitchRig() { lock (_lock) { string v = _switchRigRequested; _switchRigRequested = null; return v; } }
}

public static class GvDarkTheme {
    public static readonly Color Bg = Color.FromArgb(11, 16, 32);
    public static readonly Color Card = Color.FromArgb(20, 27, 51);
    public static readonly Color Card2 = Color.FromArgb(26, 34, 64);
    public static readonly Color Line = Color.FromArgb(42, 49, 80);
    public static readonly Color Text = Color.FromArgb(236, 240, 255);
    public static readonly Color Muted = Color.FromArgb(152, 164, 201);
    public static readonly Color Accent = Color.FromArgb(92, 124, 250);
    public static readonly Color Green = Color.FromArgb(52, 211, 153);
    public static readonly Color Red = Color.FromArgb(248, 113, 113);

    public static Button MakeBtn(string text, bool primary) {
        var b = new Button();
        b.Text = text;
        b.AutoSize = true;
        b.MinimumSize = new Size(0, 30);
        b.Padding = new Padding(10, 4, 10, 4);
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = primary ? Accent : Line;
        b.BackColor = primary ? Accent : Card2;
        b.ForeColor = Color.White;
        b.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        b.Cursor = Cursors.Hand;
        return b;
    }

    public static DataGridView MakeGrid(string[] cols, int[] widths) {
        var g = new DataGridView();
        g.Dock = DockStyle.Fill;
        g.ReadOnly = true;
        g.AllowUserToAddRows = false;
        g.AllowUserToDeleteRows = false;
        g.AllowUserToResizeRows = false;
        g.MultiSelect = false;
        g.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        g.RowHeadersVisible = false;
        g.BorderStyle = BorderStyle.None;
        g.BackgroundColor = Card;
        g.GridColor = Line;
        g.EnableHeadersVisualStyles = false;
        g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        g.ColumnHeadersDefaultCellStyle.BackColor = Card2;
        g.ColumnHeadersDefaultCellStyle.ForeColor = Muted;
        g.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        g.ColumnHeadersHeight = 32;
        g.DefaultCellStyle.BackColor = Card;
        g.DefaultCellStyle.ForeColor = Text;
        g.DefaultCellStyle.SelectionBackColor = Color.FromArgb(46, 62, 114);
        g.DefaultCellStyle.SelectionForeColor = Color.White;
        g.DefaultCellStyle.Font = new Font("Segoe UI", 9f);
        g.RowTemplate.Height = 27;
        g.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        for (int i = 0; i < cols.Length; i++) {
            var c = new DataGridViewTextBoxColumn();
            c.HeaderText = cols[i];
            c.SortMode = DataGridViewColumnSortMode.NotSortable;
            if (widths != null && i < widths.Length && widths[i] > 0) c.FillWeight = widths[i];
            g.Columns.Add(c);
        }
        return g;
    }

    public static void PopulateGrid(DataGridView g, List<string[]> rows) {
        int scrollIdx = 0;
        try { if (g.FirstDisplayedScrollingRowIndex >= 0) scrollIdx = g.FirstDisplayedScrollingRowIndex; } catch {}
        g.SuspendLayout();
        g.Rows.Clear();
        foreach (var r in rows) g.Rows.Add(r);
        if (scrollIdx > 0 && scrollIdx < g.Rows.Count) {
            try { g.FirstDisplayedScrollingRowIndex = scrollIdx; } catch {}
        }
        g.ResumeLayout();
    }

    public static Icon CreateGamepadIcon(Color badgeColor) {
        using (var bmp = new Bitmap(32, 32))
        using (var gr = Graphics.FromImage(bmp)) {
            gr.SmoothingMode = SmoothingMode.AntiAlias;
            gr.Clear(Color.Transparent);
            using (var bg = new SolidBrush(Accent)) { gr.FillEllipse(bg, 1, 1, 29, 29); }
            using (var pen = new Pen(Color.White, 2.0f)) { gr.DrawRectangle(pen, 6, 10, 19, 11); gr.DrawLine(pen, 9, 15, 13, 15); gr.DrawLine(pen, 11, 13, 11, 17); }
            using (var wb = new SolidBrush(Color.White)) { gr.FillEllipse(wb, 17, 13, 3, 3); gr.FillEllipse(wb, 20, 15, 3, 3); }
            using (var dot = new SolidBrush(badgeColor)) { gr.FillEllipse(dot, 22, 22, 9, 9); }
            IntPtr h = bmp.GetHicon();
            return Icon.FromHandle(h);
        }
    }
}

public sealed class GvOverlayForm : Form {
    private readonly Label _lbl;
    private Point _dragStart;
    private bool _dragging = false;

    public GvOverlayForm(Action openMainAction) {
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = GvDarkTheme.Card;
        ForeColor = Color.White;
        Opacity = 0.92;
        Size = new Size(440, 38);
        var wa = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(wa.Right - Width - 16, wa.Top + 16);

        _lbl = new Label();
        _lbl.Dock = DockStyle.Fill;
        _lbl.TextAlign = ContentAlignment.MiddleLeft;
        _lbl.Padding = new Padding(12, 0, 12, 0);
        _lbl.Font = new Font("Consolas", 9.5f, FontStyle.Bold);
        _lbl.ForeColor = GvDarkTheme.Text;
        _lbl.Text = "GameVault | Standby";
        Controls.Add(_lbl);

        Paint += delegate(object s, PaintEventArgs e) {
            using (var p = new Pen(GvDarkTheme.Accent, 1.5f)) {
                e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
            }
        };
        _lbl.MouseDown += delegate(object s, MouseEventArgs e) {
            if (e.Button == MouseButtons.Left) { _dragging = true; _dragStart = e.Location; }
        };
        _lbl.MouseMove += delegate(object s, MouseEventArgs e) {
            if (_dragging) {
                Left += e.X - _dragStart.X;
                Top += e.Y - _dragStart.Y;
            }
        };
        _lbl.MouseUp += delegate(object s, MouseEventArgs e) { _dragging = false; };
        _lbl.DoubleClick += delegate { if (openMainAction != null) openMainAction(); };

        var ctx = new ContextMenuStrip();
        ctx.Items.Add("Open Desktop Companion", null, delegate { if (openMainAction != null) openMainAction(); });
        ctx.Items.Add("Hide Mini Overlay", null, delegate { Hide(); });
        ContextMenuStrip = ctx;
    }

    public void UpdateText(string txt, bool playing) {
        if (_lbl.Text != txt) _lbl.Text = txt;
        Color c = playing ? GvDarkTheme.Green : GvDarkTheme.Text;
        if (_lbl.ForeColor != c) _lbl.ForeColor = c;
    }
}

public sealed class GvCompanionForm : Form {
    private readonly GvUiBridge _bridge;
    private readonly Action _toggleOverlay;
    private readonly Action _openWeb;

    private Label _lblHeaderMeta;
    private Label _lblCloudBadge;
    private ComboBox _cboRig;
    private bool _suppressRigEvent = false;

    private Label _lblBanner;
    private Label _lblGameTitle;
    private Label _lblGameSub;
    private Label _kpiFps, _kpiCpu, _kpiGpu, _kpiVram, _kpiTime;
    private Label _lblSpecs, _lblReadiness, _lblIdentities, _lblSyncDetails;
    private DataGridView _dgLiveStats, _dgLibrary, _dgInstalled, _dgSessions, _dgStats, _dgRigs, _dgFriends;
    private DateTime _pendingRigUntil = DateTime.MinValue;
    private string _pendingRigTarget = null;

    public GvCompanionForm(GvUiBridge bridge, Icon appIcon, Action toggleOverlay, Action openWeb) {
        _bridge = bridge;
        _toggleOverlay = toggleOverlay;
        _openWeb = openWeb;

        Text = "GameVault Desktop Companion - Live Monitor";
        Icon = appIcon;
        Size = new Size(1020, 680);
        MinimumSize = new Size(780, 520);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = GvDarkTheme.Bg;
        ForeColor = GvDarkTheme.Text;

        BuildLayout();
    }

    private Panel MakeCardPanel(int pad) {
        var p = new Panel();
        p.BackColor = GvDarkTheme.Card;
        p.Padding = new Padding(pad);
        p.Paint += delegate(object s, PaintEventArgs e) {
            using (var pen = new Pen(GvDarkTheme.Line)) {
                e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
            }
        };
        return p;
    }

    private Label MakeKpi(TableLayoutPanel host, int col, string caption, out Label valLbl) {
        var p = MakeCardPanel(10);
        p.Dock = DockStyle.Fill;
        p.Margin = new Padding(0, 0, col < 4 ? 8 : 0, 0);
        valLbl = new Label();
        valLbl.Dock = DockStyle.Top;
        valLbl.Height = 28;
        valLbl.Font = new Font("Segoe UI", 14f, FontStyle.Bold);
        valLbl.ForeColor = col == 0 ? GvDarkTheme.Accent : Color.White;
        valLbl.Text = "-";
        var lbl = new Label();
        lbl.Dock = DockStyle.Bottom;
        lbl.Height = 18;
        lbl.Font = new Font("Segoe UI", 8f);
        lbl.ForeColor = GvDarkTheme.Muted;
        lbl.Text = caption;
        p.Controls.Add(valLbl);
        p.Controls.Add(lbl);
        host.Controls.Add(p, col, 0);
        return valLbl;
    }

    private void BuildLayout() {
        var topBar = new Panel();
        topBar.Dock = DockStyle.Top;
        topBar.Height = 86;
        topBar.BackColor = GvDarkTheme.Card;
        topBar.Padding = new Padding(14, 10, 14, 10);

        var row1 = new FlowLayoutPanel();
        row1.Dock = DockStyle.Top;
        row1.Height = 32;
        row1.WrapContents = false;

        var titleLbl = new Label();
        titleLbl.Text = "GameVault Desktop Companion";
        titleLbl.AutoSize = true;
        titleLbl.Font = new Font("Segoe UI", 12.5f, FontStyle.Bold);
        titleLbl.ForeColor = Color.White;
        titleLbl.Margin = new Padding(0, 2, 12, 0);

        _lblCloudBadge = new Label();
        _lblCloudBadge.Text = "[SYNC] Cloud Syncing";
        _lblCloudBadge.AutoSize = true;
        _lblCloudBadge.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        _lblCloudBadge.ForeColor = GvDarkTheme.Green;
        _lblCloudBadge.Margin = new Padding(0, 5, 16, 0);

        _lblHeaderMeta = new Label();
        _lblHeaderMeta.AutoSize = true;
        _lblHeaderMeta.Font = new Font("Segoe UI", 8.5f);
        _lblHeaderMeta.ForeColor = GvDarkTheme.Muted;
        _lblHeaderMeta.Margin = new Padding(0, 6, 0, 0);

        row1.Controls.Add(titleLbl);
        row1.Controls.Add(_lblCloudBadge);
        row1.Controls.Add(_lblHeaderMeta);

        var row2 = new FlowLayoutPanel();
        row2.Dock = DockStyle.Bottom;
        row2.Height = 34;
        row2.WrapContents = false;

        var swLbl = new Label();
        swLbl.Text = "Tracked PC:";
        swLbl.AutoSize = true;
        swLbl.ForeColor = GvDarkTheme.Muted;
        swLbl.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        swLbl.Margin = new Padding(0, 6, 6, 0);

        _cboRig = new ComboBox();
        _cboRig.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboRig.Width = 230;
        _cboRig.BackColor = GvDarkTheme.Bg;
        _cboRig.ForeColor = Color.White;
        _cboRig.FlatStyle = FlatStyle.Flat;
        _cboRig.Margin = new Padding(0, 3, 10, 0);
        _cboRig.Items.Add("Auto (Active / Latest PC)");
        _cboRig.SelectedIndex = 0;
        _cboRig.SelectedIndexChanged += delegate {
            if (_suppressRigEvent || _cboRig.SelectedItem == null) return;
            string sel = _cboRig.SelectedItem.ToString();
            _pendingRigTarget = sel;
            _pendingRigUntil = DateTime.UtcNow.AddSeconds(4);
            _bridge.RequestSwitchRig(sel.StartsWith("Auto") ? "auto" : sel);
        };

        var btnOverlay = GvDarkTheme.MakeBtn("Mini FPS Overlay", true);
        btnOverlay.Click += delegate { if (_toggleOverlay != null) _toggleOverlay(); };

        var btnScan = GvDarkTheme.MakeBtn("Scan Installed Games", false);
        btnScan.Click += delegate { _bridge.RequestScan(); };

        var btnRefresh = GvDarkTheme.MakeBtn("Sync Now", false);
        btnRefresh.Click += delegate { _bridge.RequestRefresh(); };

        var btnWeb = GvDarkTheme.MakeBtn("Open Web App", false);
        btnWeb.Click += delegate { if (_openWeb != null) _openWeb(); };

        row2.Controls.Add(swLbl);
        row2.Controls.Add(_cboRig);
        row2.Controls.Add(btnOverlay);
        row2.Controls.Add(btnScan);
        row2.Controls.Add(btnRefresh);
        row2.Controls.Add(btnWeb);

        topBar.Controls.Add(row1);
        topBar.Controls.Add(row2);

        var tabs = new TabControl();
        tabs.Dock = DockStyle.Fill;
        tabs.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        tabs.Padding = new Point(12, 6);

        // Tab 1: Live Monitor
        var tLive = new TabPage("Live Monitor");
        tLive.BackColor = GvDarkTheme.Bg;
        tLive.Padding = new Padding(12);

        var liveBannerCard = MakeCardPanel(14);
        liveBannerCard.Dock = DockStyle.Top;
        liveBannerCard.Height = 104;

        _lblBanner = new Label();
        _lblBanner.Dock = DockStyle.Top;
        _lblBanner.Height = 20;
        _lblBanner.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        _lblBanner.ForeColor = GvDarkTheme.Green;

        _lblGameTitle = new Label();
        _lblGameTitle.Dock = DockStyle.Top;
        _lblGameTitle.Height = 32;
        _lblGameTitle.Font = new Font("Segoe UI", 16f, FontStyle.Bold);
        _lblGameTitle.ForeColor = Color.White;

        _lblGameSub = new Label();
        _lblGameSub.Dock = DockStyle.Fill;
        _lblGameSub.Font = new Font("Segoe UI", 9f);
        _lblGameSub.ForeColor = GvDarkTheme.Muted;

        liveBannerCard.Controls.Add(_lblGameSub);
        liveBannerCard.Controls.Add(_lblGameTitle);
        liveBannerCard.Controls.Add(_lblBanner);

        var kpiRow = new TableLayoutPanel();
        kpiRow.Dock = DockStyle.Top;
        kpiRow.Height = 76;
        kpiRow.ColumnCount = 5;
        kpiRow.RowCount = 1;
        kpiRow.Padding = new Padding(0, 10, 0, 0);
        for (int i = 0; i < 5; i++) kpiRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20f));
        MakeKpi(kpiRow, 0, "Live / Avg FPS", out _kpiFps);
        MakeKpi(kpiRow, 1, "Live / Avg CPU", out _kpiCpu);
        MakeKpi(kpiRow, 2, "Live / Avg GPU", out _kpiGpu);
        MakeKpi(kpiRow, 3, "Peak VRAM", out _kpiVram);
        MakeKpi(kpiRow, 4, "Elapsed | Status", out _kpiTime);

        var midSplit = new TableLayoutPanel();
        midSplit.Dock = DockStyle.Fill;
        midSplit.ColumnCount = 2;
        midSplit.RowCount = 1;
        midSplit.Padding = new Padding(0, 10, 0, 0);
        midSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46f));
        midSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54f));

        var specsCard = MakeCardPanel(12);
        specsCard.Dock = DockStyle.Fill;
        specsCard.Margin = new Padding(0, 0, 8, 0);
        var specsTitle = new Label();
        specsTitle.Dock = DockStyle.Top;
        specsTitle.Height = 24;
        specsTitle.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
        specsTitle.ForeColor = Color.White;
        specsTitle.Text = "Tracked PC Hardware & Readiness";
        _lblSpecs = new Label();
        _lblSpecs.Dock = DockStyle.Top;
        _lblSpecs.Height = 140;
        _lblSpecs.Font = new Font("Segoe UI", 9f);
        _lblSpecs.ForeColor = GvDarkTheme.Text;
        _lblReadiness = new Label();
        _lblReadiness.Dock = DockStyle.Fill;
        _lblReadiness.Font = new Font("Segoe UI", 9f);
        _lblReadiness.ForeColor = GvDarkTheme.Green;
        specsCard.Controls.Add(_lblReadiness);
        specsCard.Controls.Add(_lblSpecs);
        specsCard.Controls.Add(specsTitle);

        var liveStatCard = MakeCardPanel(10);
        liveStatCard.Dock = DockStyle.Fill;
        var lsTitle = new Label();
        lsTitle.Dock = DockStyle.Top;
        lsTitle.Height = 24;
        lsTitle.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
        lsTitle.ForeColor = Color.White;
        lsTitle.Text = "Live Telemetry & In-Game Stats";
        _dgLiveStats = GvDarkTheme.MakeGrid(new string[] { "Stat", "Value", "Unit", "Category" }, new int[] { 35, 30, 15, 20 });
        liveStatCard.Controls.Add(_dgLiveStats);
        liveStatCard.Controls.Add(lsTitle);

        midSplit.Controls.Add(specsCard, 0, 0);
        midSplit.Controls.Add(liveStatCard, 1, 0);

        tLive.Controls.Add(midSplit);
        tLive.Controls.Add(kpiRow);
        tLive.Controls.Add(liveBannerCard);

        // Tab 2: Library & Installed
        var tLib = new TabPage("Library & Games");
        tLib.BackColor = GvDarkTheme.Bg;
        tLib.Padding = new Padding(10);
        var libSplit = new SplitContainer();
        libSplit.Dock = DockStyle.Fill;
        libSplit.Orientation = Orientation.Horizontal;
        libSplit.SplitterDistance = 260;
        var libCard = MakeCardPanel(8); libCard.Dock = DockStyle.Fill;
        var libHead = new Label(); libHead.Dock = DockStyle.Top; libHead.Height = 22; libHead.ForeColor = Color.White; libHead.Text = "Your GameVault Cloud Library";
        _dgLibrary = GvDarkTheme.MakeGrid(new string[] { "Title", "Status", "Hours", "Done", "Store", "Platform", "Rating" }, new int[] { 30, 13, 10, 10, 14, 13, 10 });
        libCard.Controls.Add(_dgLibrary); libCard.Controls.Add(libHead);
        var instCard = MakeCardPanel(8); instCard.Dock = DockStyle.Fill;
        var instHead = new Label(); instHead.Dock = DockStyle.Top; instHead.Height = 22; instHead.ForeColor = Color.White; instHead.Text = "Installed PC Games Detected";
        _dgInstalled = GvDarkTheme.MakeGrid(new string[] { "Title", "Store", "Developer", "Executable", "Version" }, new int[] { 30, 15, 20, 20, 15 });
        instCard.Controls.Add(_dgInstalled); instCard.Controls.Add(instHead);
        libSplit.Panel1.Controls.Add(libCard);
        libSplit.Panel2.Controls.Add(instCard);
        tLib.Controls.Add(libSplit);

        // Tab 3: Sessions & FPS
        var tSess = new TabPage("Sessions & FPS");
        tSess.BackColor = GvDarkTheme.Bg;
        tSess.Padding = new Padding(10);
        _dgSessions = GvDarkTheme.MakeGrid(new string[] { "Game", "Started", "Min", "Avg FPS", "CPU %", "GPU %", "VRAM MB", "Preset", "PC / Rig", "Player" }, new int[] { 20, 13, 7, 9, 8, 8, 9, 9, 10, 7 });
        tSess.Controls.Add(_dgSessions);

        // Tab 4: Player Stats
        var tStats = new TabPage("Player Stats");
        tStats.BackColor = GvDarkTheme.Bg;
        tStats.Padding = new Padding(10);
        _lblIdentities = new Label();
        _lblIdentities.Dock = DockStyle.Top;
        _lblIdentities.Height = 32;
        _lblIdentities.ForeColor = GvDarkTheme.Muted;
        _lblIdentities.Font = new Font("Segoe UI", 9f);
        _dgStats = GvDarkTheme.MakeGrid(new string[] { "Game", "Player", "Category", "Stat", "Value", "Unit", "Source" }, new int[] { 20, 14, 12, 22, 14, 8, 10 });
        tStats.Controls.Add(_dgStats);
        tStats.Controls.Add(_lblIdentities);

        // Tab 5: PCs & Cloud Sync
        var tRigs = new TabPage("PCs & Auto-Sync");
        tRigs.BackColor = GvDarkTheme.Bg;
        tRigs.Padding = new Padding(10);
        var syncTop = MakeCardPanel(10);
        syncTop.Dock = DockStyle.Top;
        syncTop.Height = 80;
        _lblSyncDetails = new Label();
        _lblSyncDetails.Dock = DockStyle.Left;
        _lblSyncDetails.Width = 700;
        _lblSyncDetails.ForeColor = GvDarkTheme.Text;
        _lblSyncDetails.Font = new Font("Segoe UI", 9f);
        var btnRepair = GvDarkTheme.MakeBtn("Enable Windows Auto-Start", true);
        btnRepair.Dock = DockStyle.Right;
        btnRepair.Click += delegate { _bridge.RequestRepairStartup(); };
        syncTop.Controls.Add(_lblSyncDetails);
        syncTop.Controls.Add(btnRepair);
        _dgRigs = GvDarkTheme.MakeGrid(new string[] { "PC / Rig Name", "CPU", "GPU", "RAM", "Resolutions", "Sessions", "Status" }, new int[] { 18, 22, 22, 7, 13, 8, 10 });
        tRigs.Controls.Add(_dgRigs);
        tRigs.Controls.Add(syncTop);

        // Tab 6: Friends
        var tFriends = new TabPage("Friends");
        tFriends.BackColor = GvDarkTheme.Bg;
        tFriends.Padding = new Padding(10);
        _dgFriends = GvDarkTheme.MakeGrid(new string[] { "Friend", "Status", "Games in Library", "Total Hours" }, new int[] { 35, 25, 20, 20 });
        tFriends.Controls.Add(_dgFriends);

        tabs.TabPages.Add(tLive);
        tabs.TabPages.Add(tLib);
        tabs.TabPages.Add(tSess);
        tabs.TabPages.Add(tStats);
        tabs.TabPages.Add(tRigs);
        tabs.TabPages.Add(tFriends);

        Controls.Add(tabs);
        Controls.Add(topBar);
    }

    public void ApplyLive(
        string publicUrl, string userName, string selectedRig, bool cloudOnline, bool isPlaying,
        bool startupEnabled, int pendingQueue, string lastSyncText, string banner, string title, string sub,
        string fps, string cpu, string gpu, string vram, string elapsed, string specs, string readiness,
        List<string[]> liveStats) {
        _lblCloudBadge.Text = cloudOnline ? (isPlaying ? "[REC] Recording Live to Cloud" : "[OK] Cloud Synced 24/7") : "[OFFLINE] Buffering Locally";
        _lblCloudBadge.ForeColor = cloudOnline ? (isPlaying ? GvDarkTheme.Accent : GvDarkTheme.Green) : GvDarkTheme.Red;
        _lblHeaderMeta.Text = string.Format("{0} | {1} | Queue: {2}", userName, lastSyncText, pendingQueue);

        _lblBanner.Text = banner;
        _lblBanner.ForeColor = isPlaying ? GvDarkTheme.Green : GvDarkTheme.Accent;
        _lblGameTitle.Text = title;
        _lblGameSub.Text = sub;
        _kpiFps.Text = fps;
        _kpiCpu.Text = cpu;
        _kpiGpu.Text = gpu;
        _kpiVram.Text = vram;
        _kpiTime.Text = elapsed;
        _lblSpecs.Text = specs;
        _lblReadiness.Text = readiness;
        _lblSyncDetails.Text = string.Format(
            "Cloud Server: {0}\nWindows Auto-Start on Sign-In: {1}    |    Tracked View: {2}\nPending Offline Sessions Queued: {3}",
            publicUrl, startupEnabled ? "Enabled (Runs automatically even when website is closed)" : "Not Registered Yet (click button at right)",
            selectedRig, pendingQueue);

        GvDarkTheme.PopulateGrid(_dgLiveStats, liveStats);
    }

    public void ApplyOverview(
        string selectedRig, string identitiesText, List<string> rigChoices,
        List<string[]> libraryRows, List<string[]> installedRows, List<string[]> sessionRows,
        List<string[]> statRows, List<string[]> rigRows, List<string[]> friendRows) {
        _lblIdentities.Text = identitiesText;
        _suppressRigEvent = true;
        try {
            var desired = new List<string>();
            desired.Add("Auto (Active / Latest PC)");
            foreach (var r in rigChoices) {
                if (!string.IsNullOrEmpty(r) && !desired.Contains(r)) desired.Add(r);
            }
            bool same = _cboRig.Items.Count == desired.Count;
            if (same) {
                for (int i = 0; i < desired.Count; i++) {
                    if (_cboRig.Items[i].ToString() != desired[i]) { same = false; break; }
                }
            }
            if (!same) {
                _cboRig.Items.Clear();
                foreach (var item in desired) _cboRig.Items.Add(item);
            }
            if (DateTime.UtcNow > _pendingRigUntil) {
                int idx = _cboRig.Items.IndexOf(selectedRig);
                _cboRig.SelectedIndex = idx >= 0 ? idx : 0;
            } else if (!string.IsNullOrEmpty(_pendingRigTarget)) {
                int pidx = _cboRig.Items.IndexOf(_pendingRigTarget);
                if (pidx >= 0) _cboRig.SelectedIndex = pidx;
                if (selectedRig == _pendingRigTarget) _pendingRigUntil = DateTime.MinValue;
            }
        } finally {
            _suppressRigEvent = false;
        }
        GvDarkTheme.PopulateGrid(_dgLibrary, libraryRows);
        GvDarkTheme.PopulateGrid(_dgInstalled, installedRows);
        GvDarkTheme.PopulateGrid(_dgSessions, sessionRows);
        GvDarkTheme.PopulateGrid(_dgStats, statRows);
        GvDarkTheme.PopulateGrid(_dgRigs, rigRows);
        GvDarkTheme.PopulateGrid(_dgFriends, friendRows);
    }
}

public sealed class GvCompanionController {
    private readonly GvUiBridge _bridge;
    private readonly bool _startVisible;
    private readonly EventWaitHandle _showEvent;
    private readonly string _defaultUrl;
    private Thread _uiThread;

    public GvCompanionController(GvUiBridge bridge, bool startVisible, EventWaitHandle showEvent, string defaultUrl) {
        _bridge = bridge;
        _startVisible = startVisible;
        _showEvent = showEvent;
        _defaultUrl = defaultUrl ?? "https://gamevault-tyler-tejas.vercel.app";
    }

    public void Start() {
        _uiThread = new Thread(RunUi);
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.IsBackground = true;
        _uiThread.Start();
    }

    public void Stop() {
        _bridge.RequestExit();
        try { if (_uiThread != null && _uiThread.IsAlive) _uiThread.Join(1500); } catch {}
    }

    private void RunUi() {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        Icon iconIdle = GvDarkTheme.CreateGamepadIcon(GvDarkTheme.Green);
        Icon iconPlay = GvDarkTheme.CreateGamepadIcon(GvDarkTheme.Accent);
        Icon iconOff  = GvDarkTheme.CreateGamepadIcon(GvDarkTheme.Red);

        GvOverlayForm overlay = null;
        GvCompanionForm form = null;

        Action openWeb = delegate {
            long lv; string url, un, sr, ls, bn, gt, gs, fp, cp, gp, vr, el, sp, rd;
            bool co, pl, se; int pq; List<string[]> lsRows;
            _bridge.ReadLiveSnapshot(out lv, out url, out un, out sr, out co, out pl, out se, out pq, out ls,
                out bn, out gt, out gs, out fp, out cp, out gp, out vr, out el, out sp, out rd, out lsRows);
            string target = string.IsNullOrEmpty(url) ? _defaultUrl : url;
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch {}
        };

        Action showMain = delegate {
            if (form == null || form.IsDisposed) return;
            if (!form.Visible) form.Show();
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Activate();
        };

        Action toggleOverlay = delegate {
            if (overlay == null || overlay.IsDisposed) return;
            if (overlay.Visible) overlay.Hide();
            else { overlay.Show(); overlay.BringToFront(); }
        };

        form = new GvCompanionForm(_bridge, iconIdle, toggleOverlay, openWeb);
        overlay = new GvOverlayForm(showMain);

        bool shownMinimizeTip = false;
        var tray = new NotifyIcon();
        tray.Icon = iconIdle;
        tray.Text = "GameVault Live Monitor";
        tray.Visible = true;
        tray.DoubleClick += delegate { showMain(); };

        form.FormClosing += delegate(object s, FormClosingEventArgs e) {
            if (e.CloseReason == CloseReason.UserClosing && !_bridge.IsExitRequested()) {
                e.Cancel = true;
                form.Hide();
                if (!shownMinimizeTip) {
                    shownMinimizeTip = true;
                    try { tray.ShowBalloonTip(2500, "GameVault Keeps Recording", "Running in your System Tray. Click the GameVault icon anytime to see your live stats without opening a browser.", ToolTipIcon.Info); } catch {}
                }
            }
        };

        var ctx = new ContextMenuStrip();
        var itemOpen = new ToolStripMenuItem("Open Desktop Companion", null, delegate { showMain(); });
        itemOpen.Font = new Font(ctx.Font, FontStyle.Bold);
        var itemOverlay = new ToolStripMenuItem("Toggle Mini FPS Overlay (Always on Top)", null, delegate { toggleOverlay(); });
        var itemSwitchMenu = new ToolStripMenuItem("Switch Tracked PC");
        var itemScan = new ToolStripMenuItem("Scan Installed Games Now", null, delegate { _bridge.RequestScan(); });
        var itemWeb = new ToolStripMenuItem("Open Public Website", null, delegate { openWeb(); });
        var itemExit = new ToolStripMenuItem("Exit GameVault Monitor", null, delegate { _bridge.RequestExit(); Application.ExitThread(); });

        ctx.Opening += delegate {
            long ov; string sr, idt; List<string> rc; List<string[]> a, b, c, d, e, f;
            _bridge.ReadOverviewSnapshot(out ov, out sr, out idt, out rc, out a, out b, out c, out d, out e, out f);
            itemSwitchMenu.DropDownItems.Clear();
            var autoItem = new ToolStripMenuItem("Auto (Active / Latest PC)");
            autoItem.Checked = sr.StartsWith("Auto");
            autoItem.Click += delegate { _bridge.RequestSwitchRig("auto"); };
            itemSwitchMenu.DropDownItems.Add(autoItem);
            foreach (var rname in rc) {
                string cap = rname;
                var subItem = new ToolStripMenuItem(cap);
                subItem.Checked = (cap == sr);
                subItem.Click += delegate { _bridge.RequestSwitchRig(cap); };
                itemSwitchMenu.DropDownItems.Add(subItem);
            }
        };

        ctx.Items.Add(itemOpen);
        ctx.Items.Add(itemOverlay);
        ctx.Items.Add(itemSwitchMenu);
        ctx.Items.Add(new ToolStripSeparator());
        ctx.Items.Add(itemScan);
        ctx.Items.Add(itemWeb);
        ctx.Items.Add(new ToolStripSeparator());
        ctx.Items.Add(itemExit);
        tray.ContextMenuStrip = ctx;

        long lastLiveVer = -1;
        long lastOvVer = -1;
        var timer = new System.Windows.Forms.Timer();
        timer.Interval = 400;
        timer.Tick += delegate {
            if (_bridge.IsExitRequested()) {
                timer.Stop();
                tray.Visible = false;
                Application.ExitThread();
                return;
            }
            if (_showEvent != null && _showEvent.WaitOne(0)) {
                showMain();
            }

            long lv; string url, un, sr, ls, bn, gt, gs, fp, cp, gp, vr, el, sp, rd;
            bool co, pl, se; int pq; List<string[]> lsRows;
            _bridge.ReadLiveSnapshot(out lv, out url, out un, out sr, out co, out pl, out se, out pq, out ls,
                out bn, out gt, out gs, out fp, out cp, out gp, out vr, out el, out sp, out rd, out lsRows);

            if (lv != lastLiveVer) {
                lastLiveVer = lv;
                form.ApplyLive(url, un, sr, co, pl, se, pq, ls, bn, gt, gs, fp, cp, gp, vr, el, sp, rd, lsRows);
                Icon targetIco = !co ? iconOff : (pl ? iconPlay : iconIdle);
                if (tray.Icon != targetIco) tray.Icon = targetIco;
                string tip = pl
                    ? string.Format("GameVault: {0} ({1})", gt, fp)
                    : (co ? "GameVault | Cloud Recording Ready" : "GameVault | Offline Queue (" + pq + ")");
                if (tip.Length > 63) tip = tip.Substring(0, 60) + "...";
                if (tray.Text != tip) tray.Text = tip;

                string ovTxt = pl
                    ? string.Format("[REC] {0} | FPS {1} | CPU {2} | GPU {3}", gt, fp, cp, gp)
                    : string.Format("GameVault | Standby: {0} | {1}", sr, co ? "Cloud Ready" : "Offline");
                overlay.UpdateText(ovTxt, pl);
            }

            long ov; string ovSr, idt; List<string> rc; List<string[]> libR, instR, sessR, statR, rigR, frR;
            _bridge.ReadOverviewSnapshot(out ov, out ovSr, out idt, out rc, out libR, out instR, out sessR, out statR, out rigR, out frR);
            if (ov != lastOvVer) {
                lastOvVer = ov;
                form.ApplyOverview(ovSr, idt, rc, libR, instR, sessR, statR, rigR, frR);
            }
        };
        timer.Start();

        if (_startVisible) {
            form.Shown += delegate { form.Activate(); };
            Application.Run(form);
        } else {
            // Keep message loop alive headless in tray without showing main form initially
            var dummy = form.Handle;
            Application.Run();
        }
        tray.Visible = false;
        tray.Dispose();
        try { overlay.Dispose(); } catch {}
    }
}
"@
        Add-Type -TypeDefinition $uiCode -ReferencedAssemblies System.Windows.Forms, System.Drawing -ErrorAction Stop
    }

    $bridge = New-Object GvUiBridge
    $ctrl = New-Object GvCompanionController($bridge, $StartVisible, $ShowEvent, $ServerUrlDefault)
    $ctrl.Start()
    return @{ bridge = $bridge; controller = $ctrl }
}

function Test-GvStartupRegistered {
    try {
        $t = Get-ScheduledTask -TaskName "GameVaultLiveMonitor" -ErrorAction SilentlyContinue
        if ($t) { return $true }
    } catch {}
    try {
        $runVal = Get-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "GameVaultLiveMonitor" -ErrorAction SilentlyContinue
        if ($runVal) { return $true }
    } catch {}
    return $false
}

function Register-GvAutoStartup {
    try {
        New-Item -ItemType Directory -Force -Path $gvLocalDir | Out-Null
        $targetScript = Join-Path $gvLocalDir "windows_monitor.ps1"
        if (-not (Test-Path -LiteralPath $targetScript) -or ($PSCommandPath -and $PSCommandPath -ne $targetScript)) {
            if ($PSCommandPath -and (Test-Path -LiteralPath $PSCommandPath)) {
                Copy-Item -LiteralPath $PSCommandPath -Destination $targetScript -Force
            }
        }
        $cfgPath = Join-Path $gvLocalDir "config.json"
        if (-not (Test-Path -LiteralPath $cfgPath)) {
            @{ server_url = $ServerUrl; agent_key = (Get-GvAgentKey); user_name = $gvUserLabel } | ConvertTo-Json | Set-Content -LiteralPath $cfgPath -Encoding UTF8
        }
        $launchVbs = Join-Path $gvLocalDir "Launch-GameVault.vbs"
        @"
Set ws = CreateObject("WScript.Shell")
ws.Run "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""$targetScript"" -TrayOnly", 0, False
"@ | Set-Content -LiteralPath $launchVbs -Encoding ASCII
        $openVbs = Join-Path $gvLocalDir "Open-GameVaultCompanion.vbs"
        @"
Set ws = CreateObject("WScript.Shell")
ws.Run "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""$targetScript"" -ShowUI", 0, False
"@ | Set-Content -LiteralPath $openVbs -Encoding ASCII

        $registered = $false
        try {
            $action = New-ScheduledTaskAction -Execute "wscript.exe" -Argument ('//B "' + $launchVbs + '"')
            $trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
            $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
            Register-ScheduledTask -TaskName "GameVaultLiveMonitor" -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null
            $registered = $true
        } catch {}
        if (-not $registered) {
            $runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
            New-Item -Path $runKey -Force | Out-Null
            Set-ItemProperty -Path $runKey -Name "GameVaultLiveMonitor" -Value ('wscript.exe //B "' + $launchVbs + '"')
        }
    } catch {}
}

# ---------------- Startup ----------------
Write-Host "[GameVault] Target cloud URL: $ServerUrl"
Write-Host "[GameVault] Checking computer specs and telemetry capabilities..."
$specs = Get-ComputerSpecs
$etw = New-Object GvEtwFpsTracker
$etwOk = $etw.Start()
$snap0 = Get-TelemetrySnapshot
$readiness = @{
    perf_counters = $snap0.perf_counters
    vram_counters = $snap0.vram_counters
    etw_fps       = $etwOk
    etw_error     = $(if ($etwOk) { $null } else { $etw.LastError })
}

Write-Host ("[GameVault] Specs: {0} | CPU: {1} | GPU: {2} (Driver {3}) | RAM: {4} GB | Res: {5}" -f `
    $specs.rig_name, $specs.cpu_model, $specs.gpu_model, $specs.driver_version, $specs.ram_gb, ($specs.resolutions -join ','))
Write-Host ("[GameVault] Readiness: PerfCounters={0}, VRAM={1}, ETW_FPS={2}" -f `
    $readiness.perf_counters, $readiness.vram_counters, $readiness.etw_fps)

$uiHost = $null
if (-not ($Once -or $NoTray)) {
    try {
        $startVis = [bool]($ShowUI -or (-not $TrayOnly))
        $uiHost = Initialize-GvCompanionUI -StartVisible $startVis -ShowEvent $gvShowEvent -ServerUrlDefault $ServerUrl
    } catch {
        Write-Host "[GameVault] Tray UI unavailable, continuing headless: $_"
        $uiHost = $null
    }
}

$installedGames = @(Get-InstalledGames)
$playerIdentities = @(Get-PlayerIdentities)
$discoveredStats = @(Get-DiscoveredGameStats -InstalledGames $installedGames -Identities $playerIdentities)
Write-Host "[GameVault] Detected $($installedGames.Count) installed game(s) and $($playerIdentities.Count) player identity(ies)."

$null = Invoke-GvApi -Method "POST" -Path "/api/agent/register-rig" -Body @{ specs = $specs; readiness = $readiness; player_identities = $playerIdentities; rig_name = $specs.rig_name }
$null = Invoke-GvApi -Method "POST" -Path "/api/agent/installed-games" -Body @{ games = $installedGames; player_identities = $playerIdentities; discovered_stats = $discoveredStats; rig_name = $specs.rig_name }

if ($Once) {
    $etw.Dispose()
    $mutex.ReleaseMutex() | Out-Null
    exit 0
}

$cfg = Invoke-GvApi -Method "GET" -Path "/api/agent/config"
$customRules = if ($cfg -and $cfg.custom_rules) { $cfg.custom_rules } else { @() }
$knownCatalogGames = if ($cfg -and $cfg.known_games) { $cfg.known_games } else { @() }
$configuredIdentities = if ($cfg -and $cfg.player_identities) { $cfg.player_identities } else { @() }
$statWatchers = if ($cfg -and $cfg.stat_watchers) { $cfg.stat_watchers } else { @() }
$activeUser = if ($cfg -and $cfg.active_user) { $cfg.active_user } else { $null }
if ($activeUser) { $gvUserLabel = "$($activeUser.first_name) $($activeUser.last_name)".Trim() }

$pendingFile = Join-Path $gvLocalDir "pending_sessions.jsonl"
$cacheFile = Join-Path $gvLocalDir "overview_cache.json"
$cachedOverview = $null
if (Test-Path -LiteralPath $cacheFile) {
    try { $cachedOverview = Get-Content -LiteralPath $cacheFile -Raw -Encoding UTF8 | ConvertFrom-Json } catch {}
}

$current = $null
$candidateStreak = @{}
$lastConfigAt = [datetime]::Now
$lastScanAt = [datetime]::Now
$lastOverviewAt = [datetime]::MinValue
$lastIdlePingAt = [datetime]::MinValue
$lastHandledScanId = 0
$gvStartupFlag = Test-GvStartupRegistered

function Get-PendingQueueCount {
    if (-not (Test-Path -LiteralPath $pendingFile)) { return 0 }
    try { return @((Get-Content -LiteralPath $pendingFile -Encoding UTF8) | Where-Object { $_.Trim() -ne "" }).Count } catch { return 0 }
}

function Queue-OfflineSession {
    param($Payload)
    try {
        $line = $Payload | ConvertTo-Json -Depth 7 -Compress
        Add-Content -LiteralPath $pendingFile -Value $line -Encoding UTF8
    } catch {}
}

function Flush-PendingSessions {
    if (-not (Test-Path -LiteralPath $pendingFile)) { return }
    $lines = @((Get-Content -LiteralPath $pendingFile -Encoding UTF8) | Where-Object { $_.Trim() -ne "" })
    if ($lines.Count -eq 0) { return }
    $stillPending = New-Object System.Collections.Generic.List[string]
    foreach ($ln in $lines) {
        try {
            $obj = $ln | ConvertFrom-Json
            $res = Invoke-GvApi -Method "POST" -Path "/api/agent/session" -Body $obj
            if (-not ($res -and $res.ok)) { $stillPending.Add($ln) }
        } catch {
            $stillPending.Add($ln)
        }
    }
    if ($stillPending.Count -eq 0) {
        Remove-Item -LiteralPath $pendingFile -Force -ErrorAction SilentlyContinue
    } else {
        Set-Content -LiteralPath $pendingFile -Value $stillPending -Encoding UTF8
    }
}

function Sync-OverviewToUi {
    param([switch]$Force)
    if (-not $script:uiHost) { return }
    $ov = $null
    if ($Force -or (([datetime]::Now - $script:lastOverviewAt).TotalSeconds -ge 4)) {
        $ov = Invoke-GvApi -Method "GET" -Path "/api/agent/overview"
        $script:lastOverviewAt = [datetime]::Now
        if ($ov -and $ov.ok) {
            $script:cachedOverview = $ov
            try { $ov | ConvertTo-Json -Depth 8 -Compress | Set-Content -LiteralPath $cacheFile -Encoding UTF8 } catch {}
        }
    }
    $useOv = if ($ov -and $ov.ok) { $ov } else { $script:cachedOverview }
    if (-not $useOv) { return }

    $b = $script:uiHost.bridge
    $uLabel = if ($useOv.user) { "$($useOv.user.first_name) $($useOv.user.last_name)".Trim() } else { $script:gvUserLabel }
    if ($uLabel) { $script:gvUserLabel = $uLabel }
    $selRig = if ($useOv.monitor -and $useOv.monitor.selected_rig) { [string]$useOv.monitor.selected_rig } else { "" }

    $idList = @($useOv.identities)
    $idTxt = if ($idList.Count -gt 0) {
        "Linked Handles: " + (($idList | ForEach-Object { "$($_.platform_name): $($_.player_name)" }) -join "  |  ")
    } else { "No player identities linked yet." }

    $rigChoices = New-Object "System.Collections.Generic.List[string]"
    $rigRows = New-Object "System.Collections.Generic.List[string[]]"
    $srcRigs = if ($useOv.monitor -and $useOv.monitor.known_rigs) { @($useOv.monitor.known_rigs) } else { @($useOv.rigs) }
    foreach ($r in $srcRigs) {
        $rn = [string]$r.rig_name
        if ($rn -and -not $rigChoices.Contains($rn)) { $rigChoices.Add($rn) }
        $stTxt = if ($r.playing) {
            "PLAYING: $(Clean-GameTitle ([string]$r.active_title)) ($([math]::Round([double]($r.live_fps), 0)) FPS)"
        } elseif ($r.online) { "Online (Idle)" } else { "Offline / Saved" }
        $rigRows.Add([string[]]@(
            $rn, [string]($r.cpu_model), [string]($r.gpu_model),
            "$($r.ram_gb) GB", [string]($r.res), [string]($r.sessions), $stTxt
        ))
    }

    $libRows = New-Object "System.Collections.Generic.List[string[]]"
    foreach ($l in @($useOv.library)) {
        $libRows.Add([string[]]@(
            (Clean-GameTitle ([string]$l.title)), [string]$l.status, ("{0:N1} h" -f [double]($l.hours_played)),
            ("{0:N0}%" -f [double]($l.completion_pct)), [string]$l.storefront, [string]$l.platform,
            $(if ($l.rating) { "$($l.rating)/10" } else { "-" })
        ))
    }

    $instSource = if ($selRig -and $selRig -ne $script:specs.rig_name -and $useOv.monitor -and $useOv.monitor.installed_games) {
        @($useOv.monitor.installed_games)
    } else {
        @($script:installedGames)
    }
    $instRows = New-Object "System.Collections.Generic.List[string[]]"
    foreach ($ig in $instSource) {
        $instRows.Add([string[]]@(
            (Clean-GameTitle ([string]$ig.title)), (Normalize-GameText ([string]$ig.storefront)), (Normalize-GameText ([string]$ig.developer)), [string]$ig.exe, [string]$ig.game_version
        ))
    }

    $sessRows = New-Object "System.Collections.Generic.List[string[]]"
    foreach ($s in @($useOv.recent_sessions)) {
        $sessRows.Add([string[]]@(
            (Clean-GameTitle ([string]$s.title)), [string]$s.start_time, "$($s.minutes)m", ("{0:N1}" -f [double]$s.avg_fps),
            ("{0:N0}%" -f [double]$s.avg_cpu), ("{0:N0}%" -f [double]$s.avg_gpu), [string]$s.peak_vram,
            [string]$s.graphics_preset, [string]$s.rig_name, [string]$s.player_name
        ))
    }

    $statRows = New-Object "System.Collections.Generic.List[string[]]"
    foreach ($gs in @($useOv.game_stats)) {
        $statRows.Add([string[]]@(
            (Clean-GameTitle ([string]$gs.game_title)), (Normalize-GameText ([string]$gs.player_name)), [string]$gs.category,
            [string]$gs.stat_label, [string]$gs.stat_value, [string]$gs.stat_unit, [string]$gs.source
        ))
    }

    $frRows = New-Object "System.Collections.Generic.List[string[]]"
    foreach ($fr in @($useOv.friends)) {
        $frRows.Add([string[]]@(
            "$($fr.first_name) $($fr.last_name)".Trim(), [string]$fr.status, [string]$fr.entries_count, ("{0:N1} h" -f [double]$fr.hours_total)
        ))
    }

    $b.UpdateOverview($uLabel, $selRig, $idTxt, $rigChoices, $libRows, $instRows, $sessRows, $statRows, $rigRows, $frRows)
}

function Push-LiveStateToUi {
    param($CurrSess, $SnapNow, $RemoteMonitor)
    if (-not $script:uiHost) { return }
    $b = $script:uiHost.bridge
    $pq = Get-PendingQueueCount
    $selRig = if ($script:cachedOverview -and $script:cachedOverview.monitor -and $script:cachedOverview.monitor.selected_rig) {
        [string]$script:cachedOverview.monitor.selected_rig
    } else { "" }

    $remoteSess = if ($RemoteMonitor -and $RemoteMonitor.active_session -and $RemoteMonitor.agent_online) { $RemoteMonitor.active_session } else { $null }
    $activeDevs = if ($RemoteMonitor -and $RemoteMonitor.active_devices) { @($RemoteMonitor.active_devices) } else { @() }
    $otherDevs = @($activeDevs | Where-Object { $_.rig_name -ne $script:specs.rig_name })
    $showLocal = ($null -ne $CurrSess)
    $specsToShow = if ($RemoteMonitor -and $RemoteMonitor.pc_specs -and $RemoteMonitor.pc_specs.rig_name) { $RemoteMonitor.pc_specs } else { $script:specs }

    $specsTxt = ("Rig: {0}`nCPU: {1}`nGPU: {2} (Driver {3})`nRAM: {4} GB  |  Display: {5}" -f `
        $specsToShow.rig_name, $specsToShow.cpu_model, $specsToShow.gpu_model, $specsToShow.driver_version, $specsToShow.ram_gb, (@($specsToShow.resolutions) -join ", "))
    $rdTxt = ("Telemetry Readiness: PerfCounters={0}  |  VRAM={1}  |  ETW FPS={2}" -f `
        $(if ($script:readiness.perf_counters) { "OK" } else { "Off" }),
        $(if ($script:readiness.vram_counters) { "OK" } else { "Off" }),
        $(if ($script:readiness.etw_fps) { "Active" } else { "Inactive" }))

    $liveRows = New-Object "System.Collections.Generic.List[string[]]"
    foreach ($od in $otherDevs) {
        $liveRows.Add([string[]]@(
            "OTHER PC: $($od.rig_name)", (Clean-GameTitle ([string]$od.game_title)), ("{0:N0} FPS" -f [double]($od.live_fps)), "Active Device"
        ))
    }
    $banner = "[READY] Standby | Monitoring this PC & syncing to cloud"
    $title = "Waiting for a game launch..."
    $sub = "Launch any PC game - GameVault records everything in the background even when the website is closed."
    $fpsT = "-"; $cpuT = "-"; $gpuT = "-"; $vramT = "-"; $elT = "Standby"
    $playing = $false

    if ($showLocal) {
        $playing = $true
        $n = [math]::Max(1, $CurrSess.samples)
        $avgFps = [math]::Round($CurrSess.sum_fps / $n, 1)
        $avgCpu = [math]::Round($CurrSess.sum_cpu / $n, 0)
        $avgGpu = [math]::Round($CurrSess.sum_gpu / $n, 0)
        $elSec = [math]::Round(([datetime]::Now - $CurrSess.start_dt).TotalSeconds, 0)
        $banner = "[REC] Recording Live Gameplay" + $(if ($CurrSess.player_name) { " | $($CurrSess.player_name)" } else { "" })
        if ($otherDevs.Count -gt 0) { $banner += " | Also playing on $($otherDevs[0].rig_name): $(Clean-GameTitle ([string]$otherDevs[0].game_title))" }
        $title = Clean-GameTitle ([string]$CurrSess.game.title) -Default ([string]$CurrSess.process_name)
        $sub = "Process: $($CurrSess.process_name) (PID $($CurrSess.pid)) | $($CurrSess.game.storefront) | v$($CurrSess.game_version)"
        $fpsT = ("{0:N0} / {1:N1}" -f $CurrSess.live_fps, $avgFps)
        $cpuT = ("{0:N0}% / {1:N0}%" -f $CurrSess.live_cpu, $avgCpu)
        $gpuT = ("{0:N0}% / {1:N0}%" -f $CurrSess.live_gpu, $avgGpu)
        $vramT = ("{0:N0} MB" -f $CurrSess.peak_vram)
        $elT = ("{0}m {1}s | {2}" -f [math]::Floor($elSec / 60), ($elSec % 60), $(if ($CurrSess.session_num) { "Saved #$($CurrSess.session_num)" } else { "Sampling" }))
        foreach ($st in @($CurrSess.last_stats)) {
            $liveRows.Add([string[]]@([string]$st.stat_label, [string]$st.stat_value, [string]$st.stat_unit, [string]$st.category))
        }
    } elseif ($remoteSess) {
        $playing = $true
        $banner = "[REMOTE LIVE] Playing on $($specsToShow.rig_name)" + $(if ($remoteSess.player_name) { " | $($remoteSess.player_name)" } else { "" })
        $title = Clean-GameTitle ([string]$remoteSess.game.title) -Default ([string]$remoteSess.process_name)
        $sub = "Playing on $($specsToShow.rig_name) | Process: $($remoteSess.process_name) | $($remoteSess.game.storefront)"
        $fpsT = ("{0:N0} / {1:N1}" -f [double]($remoteSess.live_fps), [double]($remoteSess.avg_fps))
        $cpuT = ("{0:N0}% / {1:N0}%" -f [double]($remoteSess.live_cpu), [double]($remoteSess.avg_cpu))
        $gpuT = ("{0:N0}% / {1:N0}%" -f [double]($remoteSess.live_gpu), [double]($remoteSess.avg_gpu))
        $vramT = ("{0:N0} MB" -f [double]($remoteSess.peak_vram))
        $elT = "Remote Live"
        foreach ($st in @($remoteSess.in_game_stats)) {
            $liveRows.Add([string[]]@([string]$st.stat_label, [string]$st.stat_value, [string]$st.stat_unit, [string]$st.category))
        }
    } elseif ($activeDevs.Count -gt 0) {
        $ad = $activeDevs[0]
        $playing = $true
        $banner = "[REMOTE LIVE] Playing on $($ad.rig_name)" + $(if ($ad.player_name) { " | $($ad.player_name)" } else { "" })
        $title = Clean-GameTitle ([string]$ad.game_title) -Default "Game"
        $sub = "Playing on $($ad.rig_name) | $($ad.storefront) (Switch Tracked PC above to see full hardware & stats)"
        $fpsT = ("{0:N0} / {1:N1}" -f [double]($ad.live_fps), [double]($ad.avg_fps))
        $cpuT = ("{0:N0}%" -f [double]($ad.live_cpu))
        $gpuT = ("{0:N0}%" -f [double]($ad.live_gpu))
        $vramT = ("{0:N0} MB" -f [double]($ad.peak_vram))
        $elT = "Remote Live"
    } elseif ($SnapNow) {
        $fpsT = "Idle"
        $cpuT = ("{0:N0}%" -f [double]$SnapNow.cpu)
        $gpuT = "0%"
        $vramT = "0 MB"
        $elT = if ($script:gvLastApiOk) { "Synced" } else { "Queued" }
    }

    $lastSyncTxt = "Last sync: " + [datetime]::Now.ToString("HH:mm:ss")
    $b.UpdateLive(
        $ServerUrl, $script:gvUserLabel, $script:specs.rig_name, $selRig,
        $script:gvLastApiOk, $playing, $script:gvStartupFlag, $pq, $lastSyncTxt,
        $banner, $title, $sub, $fpsT, $cpuT, $gpuT, $vramT, $elT, $specsTxt, $rdTxt, $liveRows
    )
}

function Run-LauncherScanAndPush {
    $script:specs = Get-ComputerSpecs
    $script:installedGames = @(Get-InstalledGames)
    $script:playerIdentities = @(Get-PlayerIdentities)
    $disc = @(Get-DiscoveredGameStats -InstalledGames $script:installedGames -Identities $script:playerIdentities)
    $null = Invoke-GvApi -Method "POST" -Path "/api/agent/installed-games" -Body @{
        games             = $script:installedGames
        player_identities = $script:playerIdentities
        discovered_stats  = $disc
        scan_id           = $script:lastHandledScanId
        rig_name          = $script:specs.rig_name
    }
    $script:lastScanAt = [datetime]::Now
    Sync-OverviewToUi -Force
}

function Flush-ActiveSession {
    param($Sess)
    if (-not $Sess) { return }
    $exitNow = [datetime]::Now
    $elapsed = ($exitNow - $Sess.start_dt).TotalSeconds
    if ($elapsed -lt $MinSessionSeconds -and -not $Sess.session_num) { return }
    $startStr = $Sess.start_dt.ToString("yyyy-MM-ddTHH:mm:ss")
    $endOut = $exitNow
    if ($endOut.ToString("yyyy-MM-ddTHH:mm:ss") -eq $startStr -or $endOut -le $Sess.start_dt) {
        $endOut = $Sess.start_dt.AddSeconds(1)
    }
    $n = [math]::Max(1, $Sess.samples)
    $payload = @{
        rig             = $specs
        rig_name        = $specs.rig_name
        game            = $Sess.game
        start_time      = $startStr
        end_time        = $endOut.ToString("yyyy-MM-ddTHH:mm:ss")
        avg_fps         = [math]::Round($Sess.sum_fps / $n, 2)
        avg_cpu         = [math]::Round($Sess.sum_cpu / $n, 2)
        avg_gpu         = [math]::Round($Sess.sum_gpu / $n, 2)
        peak_vram       = $Sess.peak_vram
        driver_version  = $specs.driver_version
        game_version    = $Sess.game_version
        graphics_preset = $Sess.graphics_preset
        player_name     = $Sess.player_name
        in_game_stats   = $(if ($Sess.last_stats) { $Sess.last_stats } else { @() })
        session_peers   = $(if ($Sess.last_peers) { $Sess.last_peers } else { @() })
        session_num     = $Sess.session_num
    }
    $res = Invoke-GvApi -Method "POST" -Path "/api/agent/session" -Body $payload
    if ($res -and $res.ok) {
        Write-Host "[GameVault] Saved session #$($res.saved.session_num) for '$($Sess.game.title)' (player '$($Sess.player_name)', $([math]::Round($elapsed, 1))s, avg $($payload.avg_fps) fps)."
        [Console]::Out.Flush()
        Sync-OverviewToUi -Force
    } else {
        Queue-OfflineSession -Payload $payload
    }
}

Sync-OverviewToUi -Force

try {
    while ($true) {
        if ($script:uiHost) {
            $br = $script:uiHost.bridge
            if ($br.IsExitRequested()) { break }
            $reqRig = $br.ConsumeSwitchRig()
            if ($reqRig) {
                $null = Invoke-GvApi -Method "POST" -Path "/api/agent/select-rig" -Body @{ rig_name = $reqRig }
                Sync-OverviewToUi -Force
            }
            if ($br.ConsumeScan()) { Run-LauncherScanAndPush }
            if ($br.ConsumeRefresh()) { Sync-OverviewToUi -Force }
            if ($br.ConsumeRepairStartup()) {
                Register-GvAutoStartup
                $script:gvStartupFlag = Test-GvStartupRegistered
            }
        }

        $now = [datetime]::Now
        if (($now - $lastConfigAt).TotalSeconds -ge 10) {
            $newCfg = Invoke-GvApi -Method "GET" -Path "/api/agent/config"
            if ($newCfg -and $newCfg.ok) {
                $customRules = if ($newCfg.custom_rules) { $newCfg.custom_rules } else { @() }
                $knownCatalogGames = if ($newCfg.known_games) { $newCfg.known_games } else { @() }
                $configuredIdentities = if ($newCfg.player_identities) { $newCfg.player_identities } else { @() }
                $statWatchers = if ($newCfg.stat_watchers) { $newCfg.stat_watchers } else { @() }
                $activeUser = if ($newCfg.active_user) { $newCfg.active_user } else { $null }
                if ($activeUser) { $script:gvUserLabel = "$($activeUser.first_name) $($activeUser.last_name)".Trim() }
                Flush-PendingSessions
            }
            $lastConfigAt = $now
        }
        if (($now - $lastScanAt).TotalSeconds -ge 60) {
            Run-LauncherScanAndPush
        }

        $snap = Get-TelemetrySnapshot
        $fpsMap = $etw.SampleFps(2.5)
        $detected = Detect-ActiveGame -Snap $snap -FpsMap $fpsMap -InstalledGames $installedGames -CustomRules $customRules -KnownCatalogGames $knownCatalogGames -ActiveCandidateStreak $candidateStreak

        # Prune stale candidate streaks
        $activeIds = @()
        if ($detected) { $activeIds += $detected.pid }
        foreach ($k in @($candidateStreak.Keys)) {
            if ($activeIds -notcontains $k) { $candidateStreak.Remove($k) }
        }

        if ($detected -and $current -and ($detected.pid -ne $current.pid -or $detected.game.title -ne $current.game.title)) {
            Flush-ActiveSession -Sess $current
            $current = $null
        }
        if (-not $detected -and $current) {
            Flush-ActiveSession -Sess $current
            $current = $null
        }

        if ($detected) {
            $gPid = [int]$detected.pid
            $liveFps = if ($fpsMap.ContainsKey($gPid)) { [double]$fpsMap[$gPid] } else { 0.0 }
            $fpsDetails = $etw.GetFrameDetails($gPid)
            $liveCpu = [double]$snap.cpu
            $liveGpu = if ($snap.gpu_by_pid.ContainsKey($gPid)) { [double]$snap.gpu_by_pid[$gPid] } else { 0.0 }
            $liveVram = Get-VramMb -Snap $snap -GamePid $gPid
            $statSnap = Collect-InGameStats -Detected $detected -FpsDetails $fpsDetails -Snap $snap -ConfiguredIdentities $configuredIdentities -LocalIdentities $playerIdentities -StatWatchers $statWatchers -ActiveUser $activeUser

            if (-not $current) {
                $current = @{
                    pid             = $gPid
                    process_name    = $detected.process_name
                    game            = $detected.game
                    game_version    = $detected.game_version
                    graphics_preset = $detected.graphics_preset
                    player_name     = $statSnap.player_name
                    last_stats      = $statSnap.stats
                    last_peers      = $statSnap.session_peers
                    start_dt        = $now
                    last_dt         = $now
                    samples         = 0
                    live_fps        = 0.0
                    live_cpu        = 0.0
                    live_gpu        = 0.0
                    sum_fps         = 0.0
                    sum_cpu         = 0.0
                    sum_gpu         = 0.0
                    peak_vram       = 0
                    session_num     = $null
                    entry_id        = $null
                }
                Write-Host "[GameVault] Game started: $($detected.game.title) (PID $gPid, player '$($statSnap.player_name)', v$($detected.game_version), $($statSnap.stats.Count) live stat(s))."
                [Console]::Out.Flush()
            }

            if ($statSnap.player_name) { $current.player_name = $statSnap.player_name }
            $current.last_stats = $statSnap.stats
            $current.last_peers = $statSnap.session_peers
            $current.last_dt = $now
            $current.samples++
            $current.live_fps = $liveFps
            $current.live_cpu = $liveCpu
            $current.live_gpu = $liveGpu
            $current.sum_fps += $liveFps
            $current.sum_cpu += $liveCpu
            $current.sum_gpu += $liveGpu
            if ($liveVram -gt $current.peak_vram) { $current.peak_vram = $liveVram }

            $elapsedSec = [math]::Round(($now - $current.start_dt).TotalSeconds, 1)
            $startStr = $current.start_dt.ToString("yyyy-MM-ddTHH:mm:ss")
            $endOut = if ($current.last_dt.ToString("yyyy-MM-ddTHH:mm:ss") -eq $startStr -or $current.last_dt -le $current.start_dt) { $current.start_dt.AddSeconds(1) } else { $current.last_dt }
            $hb = Invoke-GvApi -Method "POST" -Path "/api/agent/heartbeat" -Body @{
                specs     = $specs
                rig_name  = $specs.rig_name
                readiness = @{
                    perf_counters = $snap.perf_counters
                    vram_counters = $snap.vram_counters
                    etw_fps       = $etwOk
                }
                active_session = @{
                    open_now        = ($current.samples -eq 1)
                    pid             = $current.pid
                    process_name    = $current.process_name
                    game            = $current.game
                    game_version    = $current.game_version
                    driver_version  = $specs.driver_version
                    graphics_preset = $current.graphics_preset
                    player_name     = $current.player_name
                    in_game_stats   = $current.last_stats
                    session_peers   = $current.last_peers
                    start_time      = $startStr
                    end_time        = $endOut.ToString("yyyy-MM-ddTHH:mm:ss")
                    elapsed_sec     = $elapsedSec
                    live_fps        = [math]::Round($liveFps, 2)
                    live_cpu        = [math]::Round($liveCpu, 2)
                    live_gpu        = [math]::Round($liveGpu, 2)
                    live_vram       = $liveVram
                    avg_fps         = [math]::Round($current.sum_fps / $current.samples, 2)
                    avg_cpu         = [math]::Round($current.sum_cpu / $current.samples, 2)
                    avg_gpu         = [math]::Round($current.sum_gpu / $current.samples, 2)
                    peak_vram       = $current.peak_vram
                    session_num     = $current.session_num
                    entry_id        = $current.entry_id
                }
            }
            if ($hb -and $hb.ok) {
                if ($hb.session_num) { $current.session_num = $hb.session_num }
                if ($hb.entry_id) { $current.entry_id = $hb.entry_id }
                if ($hb.scan_requested_id -and [int]$hb.scan_requested_id -gt $lastHandledScanId) {
                    $lastHandledScanId = [int]$hb.scan_requested_id
                    Run-LauncherScanAndPush
                }
            }
        } else {
            if (($now - $lastIdlePingAt).TotalSeconds -ge 2) {
                $hb = Invoke-GvApi -Method "POST" -Path "/api/agent/heartbeat" -Body @{
                    specs     = $specs
                    rig_name  = $specs.rig_name
                    readiness = @{
                        perf_counters = $snap.perf_counters
                        vram_counters = $snap.vram_counters
                        etw_fps       = $etwOk
                    }
                    active_session = $null
                }
                if ($hb -and $hb.ok -and $hb.scan_requested_id -and [int]$hb.scan_requested_id -gt $lastHandledScanId) {
                    $lastHandledScanId = [int]$hb.scan_requested_id
                    Run-LauncherScanAndPush
                }
                $lastIdlePingAt = $now
            }
        }

        Sync-OverviewToUi
        $remoteMon = if ($script:cachedOverview -and $script:cachedOverview.monitor) { $script:cachedOverview.monitor } else { $null }
        Push-LiveStateToUi -CurrSess $current -SnapNow $snap -RemoteMonitor $remoteMon

        Start-Sleep -Seconds $PollSeconds
    }
} finally {
    if ($current) { Flush-ActiveSession -Sess $current }
    if ($script:uiHost) { try { $script:uiHost.controller.Stop() } catch {} }
    $etw.Dispose()
    try { $gvShowEvent.Dispose() } catch {}
    try { $mutex.ReleaseMutex() | Out-Null } catch {}
}
