using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Win32;

namespace GameVaultCompanion
{
    internal static class GvConst
    {
        public const string DefaultServerUrl = "https://gamevault-tyler-tejas.vercel.app";
        public const string AppVersion = "2.1.0";
        public const string OverlayMagic = "GVCFG001";
        public const string ShowEventName = "Local\\GameVaultShowCompanionEvent";
        public const string MutexName = "Local\\GameVaultWindowsMonitor";

        public static readonly HashSet<string> ExcludedProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Idle","System","Registry","smss","csrss","wininit","services","lsass","svchost","fontdrvhost",
            "dwm","winlogon","explorer","sihost","taskhostw","ctfmon","RuntimeBroker","SearchHost","SearchApp",
            "StartMenuExperienceHost","ShellExperienceHost","TextInputHost","ApplicationFrameHost",
            "SystemSettings","SecurityHealthSystray","SecurityHealthService","MsMpEng","NisSrv",
            "audiodg","conhost","cmd","powershell","pwsh","WindowsTerminal","OpenConsole","wsl","wslhost",
            "wscript","cscript","chrome","msedge","firefox","brave","opera","vivaldi",
            "Discord","DiscordPTB","Slack","Teams","ms-teams","Spotify","obs64","obs32",
            "steam","steamwebhelper","steamservice","steamerrorreporter","GameOverlayUI","GameOverlayUI64",
            "EpicGamesLauncher","EpicWebHelper","EOSOverlayRenderer-Win64-Shipping","EOSOverlayRenderer-Win32-Shipping",
            "GalaxyClient","EADesktop","EALauncher","EABackgroundService","Origin",
            "RiotClientServices","RiotClientUx","Battle.net","Agent","upc","UbisoftConnect","UbisoftGameLauncher",
            "XboxPcApp","GameLaunchHelper","GamingServices","GameBar","GameBarFTServer",
            "MinecraftLauncher","PrismLauncher","ModrinthApp","CurseForge","ATLauncher","GDLauncher","MultiMC",
            "itch","Playnite.DesktopApp","Playnite.FullscreenApp","Heroic","Lutris",
            "RobloxPlayerLauncher","RobloxStudioBeta","RockstarLauncher","SocialClubHelper","BethesdaNetLauncher","wgc",
            "UnrealCEFSubProcess","QtWebEngineProcess","CefSharp.BrowserSubprocess","msedgewebview2",
            "CrashReportClient","UnityCrashHandler64","UnityCrashHandler32",
            "OneDrive","Dropbox","nvidia-smi","NVDisplay.Container","nvcontainer","RadeonSoftware",
            "Code","devenv","rider64","pycharm64","idea64","node","python","pythonw",
            "crashpad_handler","EasyAntiCheat","EasyAntiCheat_EOS","EasyAntiCheat_Launcher","BEService","BEService_x64",
            "GameVaultCompanion","GameVaultCompanion.vshost"
        };

        public static readonly HashSet<string> LauncherProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "steam","EpicGamesLauncher","EADesktop","EALauncher","XboxPcApp","GameLaunchHelper",
            "GalaxyClient","upc","RiotClientServices","itch","MinecraftLauncher","Battle.net"
        };
    }

    internal sealed class GvConfig
    {
        public string ServerUrl = GvConst.DefaultServerUrl;
        public string AgentKey = "";
        public string UserName = "Player";
        public bool FromOverlay = false;

        public static string LocalDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameVault"); }
        }

        public static string InstalledExePath
        {
            get { return Path.Combine(LocalDir, "GameVaultCompanion.exe"); }
        }

        public static string ConfigPath
        {
            get { return Path.Combine(LocalDir, "config.json"); }
        }

        public static string CachePath
        {
            get { return Path.Combine(LocalDir, "overview_cache.json"); }
        }

        public static string PendingPath
        {
            get { return Path.Combine(LocalDir, "pending_sessions.jsonl"); }
        }

        public static GvConfig ReadOverlay(string exePath)
        {
            try
            {
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return null;
                using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 14) return null;
                    fs.Seek(-8, SeekOrigin.End);
                    byte[] magic = new byte[8];
                    if (fs.Read(magic, 0, 8) != 8) return null;
                    if (Encoding.ASCII.GetString(magic) != GvConst.OverlayMagic) return null;
                    fs.Seek(-12, SeekOrigin.End);
                    byte[] lenB = new byte[4];
                    if (fs.Read(lenB, 0, 4) != 4) return null;
                    int len = BitConverter.ToInt32(lenB, 0);
                    if (len <= 0 || len > 65536 || 12 + len > fs.Length) return null;
                    fs.Seek(-12 - len, SeekOrigin.End);
                    byte[] payload = new byte[len];
                    if (fs.Read(payload, 0, len) != len) return null;
                    var dict = GvJson.ParseDict(Encoding.UTF8.GetString(payload));
                    if (dict == null) return null;
                    var cfg = new GvConfig();
                    string su = GvJson.Str(dict, "server_url");
                    if (!string.IsNullOrEmpty(su)) cfg.ServerUrl = su.TrimEnd('/');
                    cfg.AgentKey = GvJson.Str(dict, "agent_key");
                    string un = GvJson.Str(dict, "user_name");
                    if (!string.IsNullOrEmpty(un)) cfg.UserName = un;
                    cfg.FromOverlay = true;
                    return cfg;
                }
            }
            catch { return null; }
        }

        public static GvConfig LoadSaved()
        {
            try
            {
                if (!File.Exists(ConfigPath)) return null;
                string raw = File.ReadAllText(ConfigPath, Encoding.UTF8);
                var dict = GvJson.ParseDict(raw);
                if (dict == null) return null;
                var cfg = new GvConfig();
                string su = GvJson.Str(dict, "server_url");
                if (!string.IsNullOrEmpty(su)) cfg.ServerUrl = su.TrimEnd('/');
                cfg.AgentKey = GvJson.Str(dict, "agent_key");
                string un = GvJson.Str(dict, "user_name");
                if (!string.IsNullOrEmpty(un)) cfg.UserName = un;
                return cfg;
            }
            catch { return null; }
        }

        public void Save()
        {
            Directory.CreateDirectory(LocalDir);
            var dict = new Dictionary<string, object>();
            dict["server_url"] = string.IsNullOrEmpty(ServerUrl) ? GvConst.DefaultServerUrl : ServerUrl.TrimEnd('/');
            dict["agent_key"] = AgentKey ?? "";
            dict["user_name"] = string.IsNullOrEmpty(UserName) ? "Player" : UserName;
            File.WriteAllText(ConfigPath, GvJson.Serialize(dict), new UTF8Encoding(false));
        }
    }

    internal static class GvText
    {
        private static readonly Encoding Cp1252 = Encoding.GetEncoding(1252);
        private static readonly UTF8Encoding Utf8Strict = new UTF8Encoding(false, true);
        private static readonly Regex ReNonAscii = new Regex(@"[^\x00-\x7F]+", RegexOptions.Compiled);
        private static readonly Regex ReZeroWidth = new Regex(@"[\u200B\u200C\u200D\uFEFF]+", RegexOptions.Compiled);
        private static readonly Regex ReTrademarks = new Regex(@"[ \t]*[\u00AE\u2122\u2120]+|[ \t]*[\(\[]\s*(?:TM|R|SM)\s*[\)\]]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ReSpaces = new Regex(@"\s+", RegexOptions.Compiled);

        public static string FixMojibake(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            string s = input;
            if (!ReNonAscii.IsMatch(s)) return s;
            for (int pass = 0; pass < 3; pass++)
            {
                string next = ReNonAscii.Replace(s, delegate(Match m)
                {
                    return DecodeMojibakeRun(m.Value);
                });
                if (next == s) break;
                s = next;
            }
            return s;
        }

        private static string DecodeMojibakeRun(string run)
        {
            var sb = new StringBuilder();
            var buf = new List<byte>();
            var orig = new List<char>();

            Action flush = delegate
            {
                if (buf.Count == 0) return;
                byte[] bytes = buf.ToArray();
                int n = bytes.Length;
                int idx = 0;
                while (idx < n)
                {
                    byte b0 = bytes[idx];
                    int seqLen = 0;
                    if (b0 >= 0xC2 && b0 <= 0xDF && idx + 1 < n && bytes[idx + 1] >= 0x80 && bytes[idx + 1] <= 0xBF) seqLen = 2;
                    else if (b0 >= 0xE0 && b0 <= 0xEF && idx + 2 < n && bytes[idx + 1] >= 0x80 && bytes[idx + 1] <= 0xBF && bytes[idx + 2] >= 0x80 && bytes[idx + 2] <= 0xBF) seqLen = 3;
                    else if (b0 >= 0xF0 && b0 <= 0xF4 && idx + 3 < n && bytes[idx + 1] >= 0x80 && bytes[idx + 1] <= 0xBF && bytes[idx + 2] >= 0x80 && bytes[idx + 2] <= 0xBF && bytes[idx + 3] >= 0x80 && bytes[idx + 3] <= 0xBF) seqLen = 4;

                    bool ok = false;
                    if (seqLen > 0)
                    {
                        try
                        {
                            string dec = Utf8Strict.GetString(bytes, idx, seqLen);
                            bool bad = false;
                            for (int k = 0; k < dec.Length; k++)
                            {
                                int code = (int)dec[k];
                                if (code < 32 || (code >= 0x7F && code <= 0x9F) || code == 0xFFFD) { bad = true; break; }
                            }
                            if (!bad && dec.Length > 0)
                            {
                                sb.Append(dec);
                                idx += seqLen;
                                ok = true;
                            }
                        }
                        catch { }
                    }
                    if (!ok)
                    {
                        sb.Append(orig[idx]);
                        idx++;
                    }
                }
                buf.Clear();
                orig.Clear();
            };

            for (int i = 0; i < run.Length; i++)
            {
                char ch = run[i];
                int code = (int)ch;
                int bVal = -1;
                if (code >= 0x80 && code <= 0xFF)
                {
                    bVal = code;
                }
                else
                {
                    try
                    {
                        byte[] enc = Cp1252.GetBytes(new string(ch, 1));
                        if (enc.Length == 1 && (enc[0] != 63 || ch == '?')) bVal = enc[0];
                    }
                    catch { }
                }
                if (bVal >= 0)
                {
                    buf.Add((byte)bVal);
                    orig.Add(ch);
                }
                else
                {
                    flush();
                    sb.Append(ch);
                }
            }
            flush();
            return sb.ToString();
        }

        public static string CleanGameTitle(string raw, string def)
        {
            if (string.IsNullOrEmpty(raw)) return def ?? "";
            string s = FixMojibake(raw);
            s = ReZeroWidth.Replace(s, "").Replace('\u00A0', ' ');
            s = ReTrademarks.Replace(s, "");
            s = ReSpaces.Replace(s, " ").Trim();
            if (string.IsNullOrEmpty(s)) return def ?? "";
            return s;
        }

        public static string CleanSimple(string raw, string def)
        {
            if (string.IsNullOrEmpty(raw)) return def ?? "";
            string s = ReSpaces.Replace(ReZeroWidth.Replace(FixMojibake(raw), "").Replace('\u00A0', ' '), " ").Trim();
            return string.IsNullOrEmpty(s) ? (def ?? "") : s;
        }

        public static string Trunc(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= max ? s : s.Substring(0, max);
        }
    }

    internal static class GvJson
    {
        private static JavaScriptSerializer NewSer()
        {
            var s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            s.RecursionLimit = 64;
            return s;
        }

        public static string Serialize(object obj)
        {
            return NewSer().Serialize(obj);
        }

        public static Dictionary<string, object> ParseDict(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                return NewSer().DeserializeObject(json) as Dictionary<string, object>;
            }
            catch { return null; }
        }

        public static object[] ParseArray(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                return NewSer().DeserializeObject(json) as object[];
            }
            catch { return null; }
        }

        public static string Str(Dictionary<string, object> d, string k)
        {
            if (d == null) return "";
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return "";
            return Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
        }

        public static int Int(Dictionary<string, object> d, string k, int defVal)
        {
            if (d == null) return defVal;
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return defVal;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return defVal; }
        }

        public static double Dbl(Dictionary<string, object> d, string k, double defVal)
        {
            if (d == null) return defVal;
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return defVal;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return defVal; }
        }

        public static bool Bool(Dictionary<string, object> d, string k)
        {
            if (d == null) return false;
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return false;
            try { return Convert.ToBoolean(v, CultureInfo.InvariantCulture); } catch { return false; }
        }

        public static Dictionary<string, object> Dict(Dictionary<string, object> d, string k)
        {
            if (d == null) return null;
            object v;
            if (!d.TryGetValue(k, out v)) return null;
            return v as Dictionary<string, object>;
        }

        public static object[] Arr(Dictionary<string, object> d, string k)
        {
            if (d == null) return new object[0];
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return new object[0];
            var arr = v as object[];
            if (arr != null) return arr;
            var list = v as System.Collections.ArrayList;
            if (list != null) return list.ToArray();
            return new object[0];
        }
    }

    internal sealed class GvApiClient
    {
        public string ServerUrl;
        public string AgentKey;
        public volatile bool LastOk = false;
        public volatile string LastError = "";

        public GvApiClient(string serverUrl, string agentKey)
        {
            ServerUrl = (serverUrl ?? GvConst.DefaultServerUrl).TrimEnd('/');
            AgentKey = agentKey ?? "";
        }

        public Dictionary<string, object> Request(string method, string path, object body)
        {
            string url = path.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? path : (ServerUrl + path);
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                req.UserAgent = "GameVaultCompanion/" + GvConst.AppVersion;
                if (!string.IsNullOrEmpty(AgentKey))
                {
                    req.Headers["X-GV-Agent-Key"] = AgentKey;
                }
                if (method != "GET" && body != null)
                {
                    string json = body is string ? (string)body : GvJson.Serialize(body);
                    byte[] payload = Encoding.UTF8.GetBytes(json);
                    req.ContentType = "application/json; charset=utf-8";
                    req.ContentLength = payload.Length;
                    using (var rs = req.GetRequestStream())
                    {
                        rs.Write(payload, 0, payload.Length);
                    }
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string raw = sr.ReadToEnd();
                    LastOk = true;
                    return GvJson.ParseDict(raw) ?? new Dictionary<string, object> { { "ok", true } };
                }
            }
            catch (WebException wex)
            {
                LastOk = false;
                LastError = wex.Message;
                try
                {
                    if (wex.Response != null)
                    {
                        var hr = wex.Response as HttpWebResponse;
                        if (hr != null) LastError = string.Format("HTTP {0}: {1}", (int)hr.StatusCode, hr.StatusDescription);
                        using (var sr = new StreamReader(wex.Response.GetResponseStream(), Encoding.UTF8))
                        {
                            var parsed = GvJson.ParseDict(sr.ReadToEnd());
                            if (parsed != null) return parsed;
                        }
                    }
                }
                catch { }
                return null;
            }
            catch (Exception ex)
            {
                LastOk = false;
                LastError = ex.Message;
                return null;
            }
        }

        public byte[] DownloadBytes(string pathOrUrl)
        {
            string url = pathOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? pathOrUrl : (ServerUrl + pathOrUrl);
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 30000;
                req.ReadWriteTimeout = 30000;
                req.UserAgent = "GameVaultCompanion/" + GvConst.AppVersion;
                if (!string.IsNullOrEmpty(AgentKey))
                {
                    req.Headers["X-GV-Agent-Key"] = AgentKey;
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var rs = resp.GetResponseStream())
                using (var ms = new MemoryStream())
                {
                    byte[] buf = new byte[65536];
                    int n;
                    while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                    {
                        ms.Write(buf, 0, n);
                    }
                    return ms.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }
    }

    public static class GvDisplayProbe
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        }

        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

        public static List<string> GetStandardResolutions()
        {
            var widths = new HashSet<string>();
            var dm = new DEVMODE();
            dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            try
            {
                for (int i = 0; EnumDisplaySettings(null, i, ref dm); i++)
                {
                    widths.Add(dm.dmPelsWidth + "x" + dm.dmPelsHeight);
                }
            }
            catch { }
            var outRes = new List<string>();
            if (widths.Contains("1280x720")) outRes.Add("720p");
            if (widths.Contains("1920x1080")) outRes.Add("1080p");
            if (widths.Contains("2560x1440")) outRes.Add("1440p");
            if (widths.Contains("3840x2160")) outRes.Add("4K");
            if (outRes.Count == 0) outRes.Add("1080p");
            return outRes;
        }
    }

    public static class GvWindowProbe
    {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        public static Dictionary<int, List<string>> GetTitlesByPid()
        {
            var map = new Dictionary<int, List<string>>();
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h)) return true;
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                if (pid <= 4) return true;
                var sb = new StringBuilder(256);
                if (GetWindowText(h, sb, sb.Capacity) > 0)
                {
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

    public sealed class GvEtwFpsTracker : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct WNODE_HEADER
        {
            public uint BufferSize, ProviderId;
            public ulong HistoricalContext;
            public long TimeStamp;
            public Guid Guid;
            public uint ClientContext, Flags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct EVENT_TRACE_PROPERTIES
        {
            public WNODE_HEADER Wnode;
            public uint BufferSize, MinimumBuffers, MaximumBuffers, MaximumFileSize, LogFileMode, FlushTimer, EnableFlags;
            public int AgeLimit;
            public uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost;
            public IntPtr LoggerThreadId;
            public uint LogFileNameOffset, LoggerNameOffset;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_DESCRIPTOR
        {
            public ushort Id;
            public byte Version, Channel, Level, Opcode;
            public ushort Task;
            public ulong Keyword;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_HEADER
        {
            public ushort Size, HeaderType, Flags, EventProperty;
            public uint ThreadId, ProcessId;
            public long TimeStamp;
            public Guid ProviderId;
            public EVENT_DESCRIPTOR EventDescriptor;
            public ulong KernelTime, UserTime;
            public Guid ActivityId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ETW_BUFFER_CONTEXT
        {
            public byte ProcessorNumber, Alignment;
            public ushort LoggerId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_RECORD
        {
            public EVENT_HEADER EventHeader;
            public ETW_BUFFER_CONTEXT BufferContext;
            public ushort ExtendedDataCount, UserDataLength;
            public IntPtr ExtendedData, UserData, UserContext;
        }

        private delegate void EventRecordCallback(ref EVENT_RECORD eventRecord);

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_TRACE_HEADER
        {
            public ushort Size, FieldTypeFlags;
            public uint Type, ThreadId, ProcessId;
            public long TimeStamp;
            public Guid Guid;
            public uint ClientContext, Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_TRACE
        {
            public EVENT_TRACE_HEADER Header;
            public uint InstanceId, ParentInstanceId;
            public Guid ParentGuid;
            public IntPtr MofData;
            public uint MofLength, ClientContext;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEMTIME { public short wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct TIME_ZONE_INFORMATION
        {
            public int Bias;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string StandardName;
            public SYSTEMTIME StandardDate; public int StandardBias;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DaylightName;
            public SYSTEMTIME DaylightDate; public int DaylightBias;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TRACE_LOGFILE_HEADER
        {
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
        private struct EVENT_TRACE_LOGFILE
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string LogFileName;
            [MarshalAs(UnmanagedType.LPWStr)] public string LoggerName;
            public long CurrentTime;
            public uint BuffersRead, LogFileMode;
            public EVENT_TRACE CurrentEvent;
            public TRACE_LOGFILE_HEADER LogfileHeader;
            public IntPtr BufferCallback;
            public uint BufferSize, Filled, EventsLost;
            public EventRecordCallback EventRecordCallback;
            public uint IsKernelTrace;
            public IntPtr Context;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern uint StartTrace(out ulong sessionHandle, string sessionName, IntPtr properties);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern uint ControlTrace(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);
        [DllImport("advapi32.dll")] private static extern uint EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte level, ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern ulong OpenTrace(ref EVENT_TRACE_LOGFILE logfile);
        [DllImport("advapi32.dll")] private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);
        [DllImport("advapi32.dll")] private static extern uint CloseTrace(ulong traceHandle);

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

        public bool Start()
        {
            int propsSize = Marshal.SizeOf(typeof(EVENT_TRACE_PROPERTIES)) + 1024;
            _propsPtr = Marshal.AllocHGlobal(propsSize);
            ResetProps(propsSize);
            ControlTrace(0, SessionName, _propsPtr, 1);
            ResetProps(propsSize);

            uint rc = StartTrace(out _sessionHandle, SessionName, _propsPtr);
            if (rc != 0)
            {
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
            if (_traceHandle == InvalidTrace || _traceHandle == 0)
            {
                LastError = "OpenTrace failed";
                ControlTrace(_sessionHandle, SessionName, _propsPtr, 1);
                return false;
            }

            IsActive = true;
            _thread = new Thread((ThreadStart)delegate
            {
                try { ProcessTrace(new ulong[] { _traceHandle }, 1, IntPtr.Zero, IntPtr.Zero); } catch { }
            });
            _thread.IsBackground = true;
            _thread.Start();
            return true;
        }

        private void ResetProps(int propsSize)
        {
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

        private void OnEvent(ref EVENT_RECORD rec)
        {
            int pid = unchecked((int)rec.EventHeader.ProcessId);
            if (pid <= 4) return;
            ushort eid = rec.EventHeader.EventDescriptor.Id;
            Guid prov = rec.EventHeader.ProviderId;
            long now = Stopwatch.GetTimestamp();
            if (prov == DxgiGuid && eid == 42)
            {
                lock (_lock)
                {
                    List<long> list;
                    if (!_dxgiFrames.TryGetValue(pid, out list)) { list = new List<long>(); _dxgiFrames[pid] = list; }
                    list.Add(now);
                }
            }
            else if (prov == DxgKrnlGuid && eid == 184)
            {
                lock (_lock)
                {
                    List<long> list;
                    if (!_dxgFrames.TryGetValue(pid, out list)) { list = new List<long>(); _dxgFrames[pid] = list; }
                    list.Add(now);
                }
            }
        }

        public Dictionary<int, double> SampleFps(double windowSeconds)
        {
            long now = Stopwatch.GetTimestamp();
            long cutoff = now - (long)(windowSeconds * Stopwatch.Frequency);
            var res = new Dictionary<int, double>();
            lock (_lock)
            {
                _lastDetails.Clear();
                PruneAndCollect(_dxgiFrames, cutoff, windowSeconds, res, false, _lastDetails);
                PruneAndCollect(_dxgFrames, cutoff, windowSeconds, res, true, _lastDetails);
            }
            return res;
        }

        public Dictionary<string, double> GetFrameDetails(int pid)
        {
            lock (_lock)
            {
                Dictionary<string, double> d;
                if (_lastDetails.TryGetValue(pid, out d)) return new Dictionary<string, double>(d);
            }
            return null;
        }

        private static void PruneAndCollect(Dictionary<int, List<long>> map, long cutoff, double windowSeconds, Dictionary<int, double> res, bool fallbackOnly, Dictionary<int, Dictionary<string, double>> details)
        {
            var dead = new List<int>();
            foreach (var kv in map)
            {
                var list = kv.Value;
                int idx = 0;
                while (idx < list.Count && list[idx] < cutoff) idx++;
                if (idx > 0) list.RemoveRange(0, idx);
                if (list.Count == 0) { dead.Add(kv.Key); continue; }
                if (fallbackOnly && res.ContainsKey(kv.Key)) continue;
                res[kv.Key] = Math.Round(list.Count / windowSeconds, 2);
                if (list.Count >= 3)
                {
                    var dts = new List<double>(list.Count - 1);
                    for (int i = 1; i < list.Count; i++)
                    {
                        double dtMs = (list[i] - list[i - 1]) * 1000.0 / Stopwatch.Frequency;
                        if (dtMs > 1.0 && dtMs < 1500.0) dts.Add(dtMs);
                    }
                    if (dts.Count >= 2)
                    {
                        dts.Sort();
                        double sum = 0;
                        foreach (double x in dts) sum += x;
                        double avgFt = sum / dts.Count;
                        double p99Ft = dts[Math.Min(dts.Count - 1, (int)(dts.Count * 0.99))];
                        double minFt = dts[0];
                        double maxFt = dts[dts.Count - 1];
                        details[kv.Key] = new Dictionary<string, double>
                        {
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

        public void Dispose()
        {
            IsActive = false;
            try
            {
                if (_propsPtr != IntPtr.Zero) ControlTrace(_sessionHandle, SessionName, _propsPtr, 1);
                if (_traceHandle != InvalidTrace && _traceHandle != 0) CloseTrace(_traceHandle);
                if (_propsPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_propsPtr); _propsPtr = IntPtr.Zero; }
            }
            catch { }
        }
    }

    internal sealed class GvTelemetrySnap
    {
        public double Cpu = 0;
        public Dictionary<int, double> GpuByPid = new Dictionary<int, double>();
        public Dictionary<int, double> VramDedByPid = new Dictionary<int, double>();
        public Dictionary<int, double> VramShrByPid = new Dictionary<int, double>();
        public bool PerfCounters = false;
        public bool VramCounters = false;

        public int GetVramMb(int pid)
        {
            double ded = 0, shr = 0;
            VramDedByPid.TryGetValue(pid, out ded);
            VramShrByPid.TryGetValue(pid, out shr);
            double b = ded > 0 ? ded : shr;
            return (int)Math.Max(0, Math.Round(b / (1024.0 * 1024.0)));
        }
    }

    internal sealed class GvPerfSampler
    {
        private PerformanceCounter _cpuCtr;
        private readonly Dictionary<string, PerformanceCounter> _gpuCtrs = new Dictionary<string, PerformanceCounter>();
        private readonly Dictionary<string, PerformanceCounter> _vramDedCtrs = new Dictionary<string, PerformanceCounter>();
        private readonly Dictionary<string, PerformanceCounter> _vramShrCtrs = new Dictionary<string, PerformanceCounter>();
        private DateTime _lastRefresh = DateTime.MinValue;
        private static readonly Regex ReGpuInst = new Regex(@"pid_(\d+)_.*_engtype_([^_]*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RePidPrefix = new Regex(@"^pid_(\d+)_", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public GvPerfSampler()
        {
            try
            {
                _cpuCtr = new PerformanceCounter("Processor Information", "% Processor Time", "_Total");
                _cpuCtr.NextValue();
            }
            catch
            {
                try
                {
                    _cpuCtr = new PerformanceCounter("Processor", "% Processor Time", "_Total");
                    _cpuCtr.NextValue();
                }
                catch { _cpuCtr = null; }
            }
        }

        private void RefreshGpuInstancesIfNeeded()
        {
            if ((DateTime.UtcNow - _lastRefresh).TotalSeconds < 4) return;
            _lastRefresh = DateTime.UtcNow;
            try
            {
                if (PerformanceCounterCategory.Exists("GPU Engine"))
                {
                    var cat = new PerformanceCounterCategory("GPU Engine");
                    var names = new HashSet<string>(cat.GetInstanceNames());
                    var removeKeys = new List<string>();
                    foreach (var k in _gpuCtrs.Keys) if (!names.Contains(k)) removeKeys.Add(k);
                    foreach (var rk in removeKeys) { _gpuCtrs[rk].Dispose(); _gpuCtrs.Remove(rk); }
                    foreach (var n in names)
                    {
                        if (!_gpuCtrs.ContainsKey(n) && ReGpuInst.IsMatch(n))
                        {
                            try
                            {
                                var pc = new PerformanceCounter("GPU Engine", "Utilization Percentage", n, true);
                                pc.NextValue();
                                _gpuCtrs[n] = pc;
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
            try
            {
                if (PerformanceCounterCategory.Exists("GPU Process Memory"))
                {
                    var cat = new PerformanceCounterCategory("GPU Process Memory");
                    var names = new HashSet<string>(cat.GetInstanceNames());
                    var r1 = new List<string>();
                    foreach (var k in _vramDedCtrs.Keys) if (!names.Contains(k)) r1.Add(k);
                    foreach (var rk in r1) { _vramDedCtrs[rk].Dispose(); _vramDedCtrs.Remove(rk); }
                    var r2 = new List<string>();
                    foreach (var k in _vramShrCtrs.Keys) if (!names.Contains(k)) r2.Add(k);
                    foreach (var rk in r2) { _vramShrCtrs[rk].Dispose(); _vramShrCtrs.Remove(rk); }

                    foreach (var n in names)
                    {
                        if (!RePidPrefix.IsMatch(n)) continue;
                        if (!_vramDedCtrs.ContainsKey(n))
                        {
                            try { _vramDedCtrs[n] = new PerformanceCounter("GPU Process Memory", "Dedicated Usage", n, true); } catch { }
                        }
                        if (!_vramShrCtrs.ContainsKey(n))
                        {
                            try { _vramShrCtrs[n] = new PerformanceCounter("GPU Process Memory", "Shared Usage", n, true); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        public GvTelemetrySnap Sample()
        {
            var snap = new GvTelemetrySnap();
            if (_cpuCtr != null)
            {
                try
                {
                    snap.Cpu = Math.Round(Math.Min(100.0, Math.Max(0.0, (double)_cpuCtr.NextValue())), 2);
                    snap.PerfCounters = true;
                }
                catch { }
            }
            RefreshGpuInstancesIfNeeded();

            var engineSums = new Dictionary<int, Dictionary<string, double>>();
            foreach (var kv in _gpuCtrs)
            {
                var m = ReGpuInst.Match(kv.Key);
                if (!m.Success) continue;
                int pid;
                if (!int.TryParse(m.Groups[1].Value, out pid)) continue;
                string eng = string.IsNullOrEmpty(m.Groups[2].Value) ? "other" : m.Groups[2].Value;
                try
                {
                    double val = (double)kv.Value.NextValue();
                    snap.PerfCounters = true;
                    Dictionary<string, double> byEng;
                    if (!engineSums.TryGetValue(pid, out byEng)) { byEng = new Dictionary<string, double>(); engineSums[pid] = byEng; }
                    double cur;
                    byEng.TryGetValue(eng, out cur);
                    byEng[eng] = cur + val;
                }
                catch { }
            }
            foreach (var kv in engineSums)
            {
                double maxEng = 0;
                foreach (double ev in kv.Value.Values) if (ev > maxEng) maxEng = ev;
                snap.GpuByPid[kv.Key] = Math.Min(100.0, Math.Max(0.0, Math.Round(maxEng, 2)));
            }

            foreach (var kv in _vramDedCtrs)
            {
                var m = RePidPrefix.Match(kv.Key);
                if (!m.Success) continue;
                int pid;
                if (!int.TryParse(m.Groups[1].Value, out pid)) continue;
                try
                {
                    double val = (double)kv.Value.NextValue();
                    snap.VramCounters = true;
                    double cur;
                    snap.VramDedByPid.TryGetValue(pid, out cur);
                    snap.VramDedByPid[pid] = cur + val;
                }
                catch { }
            }
            foreach (var kv in _vramShrCtrs)
            {
                var m = RePidPrefix.Match(kv.Key);
                if (!m.Success) continue;
                int pid;
                if (!int.TryParse(m.Groups[1].Value, out pid)) continue;
                try
                {
                    double val = (double)kv.Value.NextValue();
                    snap.VramCounters = true;
                    double cur;
                    snap.VramShrByPid.TryGetValue(pid, out cur);
                    snap.VramShrByPid[pid] = cur + val;
                }
                catch { }
            }
            return snap;
        }
    }

    internal sealed class GvInstalledGame
    {
        public string Title = "";
        public string Storefront = "Direct";
        public string Developer = "Unknown";
        public string Genre = "Action";
        public string Exe = "";
        public string InstallDir = "";
        public string GameVersion = "unknown";
        public string SteamAppId = "";
        public int? ReleaseYear = null;

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object>();
            d["title"] = Title;
            d["storefront"] = Storefront;
            d["developer"] = Developer;
            d["genre"] = Genre;
            d["exe"] = Exe;
            d["install_dir"] = InstallDir;
            d["game_version"] = GameVersion;
            if (!string.IsNullOrEmpty(SteamAppId)) d["steam_appid"] = SteamAppId;
            if (ReleaseYear.HasValue) d["release_year"] = ReleaseYear.Value;
            return d;
        }
    }

    internal sealed class GvDetectedGame
    {
        public int Pid;
        public string ProcessName = "";
        public string ExePath = "";
        public List<string> Titles = new List<string>();
        public string CmdLine = "";
        public string GameVersion = "unknown";
        public string GraphicsPreset = "Custom";
        public string Title = "";
        public string Storefront = "Direct";
        public string Developer = "Unknown";
        public string Genre = "Action";
        public int ReleaseYear = DateTime.Now.Year;

        public Dictionary<string, object> GameDict()
        {
            return new Dictionary<string, object>
            {
                { "title", Title },
                { "storefront", Storefront },
                { "developer", Developer },
                { "genre", Genre },
                { "release_year", ReleaseYear }
            };
        }
    }

    internal sealed class GvRunningSession
    {
        public int Pid;
        public string ProcessName = "";
        public GvDetectedGame Meta;
        public string PlayerName = "";
        public List<Dictionary<string, object>> LastStats = new List<Dictionary<string, object>>();
        public List<Dictionary<string, object>> LastPeers = new List<Dictionary<string, object>>();
        public DateTime StartDt;
        public DateTime LastDt;
        public int Samples = 0;
        public double LiveFps = 0, LiveCpu = 0, LiveGpu = 0;
        public double SumFps = 0, SumCpu = 0, SumGpu = 0;
        public int PeakVram = 0;
        public int? SessionNum = null;
        public int? EntryId = null;
    }

    internal static class GvHardwareScanner
    {
        public static Dictionary<string, object> GetComputerSpecs()
        {
            string model = "PC";
            ulong totalPhys = 0;
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Model, TotalPhysicalMemory FROM Win32_ComputerSystem"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        if (o["Model"] != null) model = Convert.ToString(o["Model"]).Trim();
                        if (o["TotalPhysicalMemory"] != null) totalPhys = Convert.ToUInt64(o["TotalPhysicalMemory"]);
                        break;
                    }
                }
            }
            catch { }

            string cpuModel = "Unknown CPU";
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        if (o["Name"] != null) { cpuModel = Convert.ToString(o["Name"]).Trim(); break; }
                    }
                }
            }
            catch { }

            string gpuModel = "Unknown GPU", drvVer = "unknown";
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        string gname = o["Name"] != null ? Convert.ToString(o["Name"]).Trim() : "";
                        string gdrv = o["DriverVersion"] != null ? Convert.ToString(o["DriverVersion"]).Trim() : "";
                        if (!string.IsNullOrEmpty(gname))
                        {
                            if (gpuModel == "Unknown GPU" || (!Regex.IsMatch(gname, "Basic Display|Virtual|Remote", RegexOptions.IgnoreCase)))
                            {
                                gpuModel = gname;
                                if (!string.IsNullOrEmpty(gdrv)) drvVer = gdrv;
                                if (!Regex.IsMatch(gname, "Basic Display|Virtual|Remote", RegexOptions.IgnoreCase)) break;
                            }
                        }
                    }
                }
            }
            catch { }

            ulong dimmSum = 0;
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Capacity FROM Win32_PhysicalMemory"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        if (o["Capacity"] != null) dimmSum += Convert.ToUInt64(o["Capacity"]);
                    }
                }
            }
            catch { }

            double bytes = dimmSum > 0 ? (double)dimmSum : (totalPhys > 0 ? (double)totalPhys : 16.0 * 1073741824.0);
            int ramGb = (int)Math.Max(1, Math.Round(bytes / 1073741824.0));
            string host = Environment.MachineName ?? "This-PC";
            string rigName = host + " (" + (string.IsNullOrEmpty(model) ? "PC" : model) + ")";
            if (rigName.Length > 60) rigName = GvText.Trunc(host, 60);

            return new Dictionary<string, object>
            {
                { "rig_name", GvText.CleanSimple(rigName, "This PC") },
                { "cpu_model", GvText.Trunc(GvText.CleanSimple(cpuModel, "Unknown CPU"), 100) },
                { "gpu_model", GvText.Trunc(GvText.CleanSimple(gpuModel, "Unknown GPU"), 100) },
                { "driver_version", GvText.Trunc(GvText.CleanSimple(drvVer, "unknown"), 30) },
                { "ram_gb", ramGb },
                { "resolutions", GvDisplayProbe.GetStandardResolutions() }
            };
        }

        private static string CleanFileVersion(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "unknown";
                var fvi = FileVersionInfo.GetVersionInfo(path);
                foreach (string raw in new string[] { fvi.ProductVersion, fvi.FileVersion })
                {
                    if (!string.IsNullOrEmpty(raw))
                    {
                        string v = Regex.Replace(raw.Trim(), @"\s*,\s*", ".").Split((char[])null, StringSplitOptions.RemoveEmptyEntries)[0];
                        if (!string.IsNullOrEmpty(v)) return GvText.Trunc(v, 30);
                    }
                }
            }
            catch { }
            return "unknown";
        }

        private static string SafeFviCompany(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    string c = FileVersionInfo.GetVersionInfo(path).CompanyName;
                    if (!string.IsNullOrEmpty(c)) return c.Trim();
                }
            }
            catch { }
            return "";
        }

        private static string SafeFviProduct(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    string p = FileVersionInfo.GetVersionInfo(path).ProductName;
                    if (!string.IsNullOrEmpty(p)) return p.Trim();
                }
            }
            catch { }
            return "";
        }

        private static FileInfo FindLargestExe(string dir, int maxDepth, Regex skipBase)
        {
            var found = new List<FileInfo>();
            WalkExe(dir, 0, maxDepth, skipBase, found);
            FileInfo best = null;
            foreach (var f in found) if (best == null || f.Length > best.Length) best = f;
            return best;
        }

        private static void WalkExe(string dir, int depth, int maxDepth, Regex skipBase, List<FileInfo> acc)
        {
            if (depth > maxDepth || !Directory.Exists(dir)) return;
            try
            {
                foreach (string fp in Directory.GetFiles(dir, "*.exe"))
                {
                    string bn = Path.GetFileNameWithoutExtension(fp);
                    if (skipBase != null && skipBase.IsMatch(bn)) continue;
                    acc.Add(new FileInfo(fp));
                }
                if (depth < maxDepth)
                {
                    foreach (string sub in Directory.GetDirectories(dir)) WalkExe(sub, depth + 1, maxDepth, skipBase, acc);
                }
            }
            catch { }
        }

        private static RegistryKey OpenHklmSub(string subKey)
        {
            try
            {
                var view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32;
                return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view).OpenSubKey(subKey);
            }
            catch { return null; }
        }

        private static string ResolveShortcutTarget(string lnkPath)
        {
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return "";
                object sh = Activator.CreateInstance(t);
                object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnkPath });
                return Convert.ToString(sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) ?? "");
            }
            catch { return ""; }
        }

        public static List<GvInstalledGame> ScanInstalledGames()
        {
            var list = new List<GvInstalledGame>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Action<GvInstalledGame> addGame = delegate(GvInstalledGame item)
            {
                if (item == null || string.IsNullOrEmpty(item.Title)) return;
                item.Title = GvText.Trunc(GvText.CleanGameTitle(item.Title, ""), 150);
                if (string.IsNullOrEmpty(item.Title)) return;
                item.Storefront = GvText.Trunc(GvText.CleanSimple(item.Storefront, "Direct"), 50);
                item.Developer = GvText.Trunc(GvText.CleanSimple(item.Developer, "Unknown"), 100);
                item.Genre = GvText.Trunc(GvText.CleanSimple(item.Genre, "Action"), 40);
                string key = item.Title.ToLowerInvariant() + "|" + item.Storefront.ToLowerInvariant();
                if (!seen.Add(key)) return;
                list.Add(item);
            };

            var drives = new List<string>();
            try { foreach (var d in DriveInfo.GetDrives()) if (d.IsReady && d.DriveType == DriveType.Fixed) drives.Add(d.RootDirectory.FullName); } catch { }
            var skipCommon = new Regex(@"crash|unins|redist|setup|launcher|vc_redist|easyanticheat|battleye|UnityCrashHandler", RegexOptions.IgnoreCase | RegexOptions.Compiled);

            // 1. Xbox / Microsoft Store
            var xboxDirs = new List<string>();
            foreach (string d in drives)
            {
                string xd = Path.Combine(d, "XboxGames");
                if (Directory.Exists(xd)) { try { xboxDirs.AddRange(Directory.GetDirectories(xd)); } catch { } }
                string gr = Path.Combine(d, ".GamingRoot");
                if (File.Exists(gr))
                {
                    try
                    {
                        byte[] raw = File.ReadAllBytes(gr);
                        string txt = Regex.Replace(Encoding.Unicode.GetString(raw), @"[^\x20-\x7E]", " ");
                        foreach (Match m in Regex.Matches(txt, @"[A-Za-z0-9_ ]+\\Games"))
                        {
                            string p = Path.Combine(d, m.Value.Trim());
                            if (Directory.Exists(p)) { foreach (string sd in Directory.GetDirectories(p)) if (!xboxDirs.Contains(sd)) xboxDirs.Add(sd); }
                        }
                    }
                    catch { }
                }
            }
            string gamingSvcs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Packages\Microsoft.GamingServices_8wekyb3d8bbwe\LocalState");
            try
            {
                using (var ak = OpenHklmSub(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications"))
                {
                    if (ak != null)
                    {
                        foreach (string sname in ak.GetSubKeyNames())
                        {
                            if (!Regex.IsMatch(sname, @"Minecraft|Forza|Halo|Gears|Starfield|FlightSim|SeaOfThieves|AgeOfEmpires|Palworld|Oblivion|Doom", RegexOptions.IgnoreCase)) continue;
                            using (var sk = ak.OpenSubKey(sname))
                            {
                                string pathVal = sk != null ? Convert.ToString(sk.GetValue("Path")) : "";
                                if (!string.IsNullOrEmpty(pathVal))
                                {
                                    string dirVal = Path.GetDirectoryName(pathVal);
                                    if (!string.IsNullOrEmpty(dirVal) && Directory.Exists(dirVal) && !xboxDirs.Contains(dirVal)) xboxDirs.Add(dirVal);
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            foreach (string xdir in xboxDirs)
            {
                string cdir = Directory.Exists(Path.Combine(xdir, "Content")) ? Path.Combine(xdir, "Content") : xdir;
                string title = Path.GetFileName(xdir.TrimEnd('\\'));
                string dev = "Xbox Game Studios";
                string ver = "unknown";
                string cfgXml = Path.Combine(cdir, "MicrosoftGame.Config");
                string appxXml = Path.Combine(cdir, "appxmanifest.xml");
                if (File.Exists(cfgXml))
                {
                    try
                    {
                        var doc = new XmlDocument(); doc.LoadXml(File.ReadAllText(cfgXml, Encoding.UTF8));
                        var n1 = doc.SelectSingleNode("//ShellVisuals/@DefaultDisplayName") ?? doc.SelectSingleNode("//ShellVisuals/DefaultDisplayName");
                        if (n1 != null && !string.IsNullOrEmpty(n1.InnerText)) title = n1.InnerText;
                        var n2 = doc.SelectSingleNode("//ShellVisuals/@PublisherDisplayName") ?? doc.SelectSingleNode("//ShellVisuals/PublisherDisplayName");
                        if (n2 != null && !string.IsNullOrEmpty(n2.InnerText)) dev = n2.InnerText;
                        var n3 = doc.SelectSingleNode("//Identity/@Version");
                        if (n3 != null && !string.IsNullOrEmpty(n3.InnerText)) ver = n3.InnerText;
                    }
                    catch { }
                }
                else if (File.Exists(appxXml))
                {
                    try
                    {
                        var doc = new XmlDocument(); doc.LoadXml(File.ReadAllText(appxXml, Encoding.UTF8));
                        foreach (XmlNode n in doc.GetElementsByTagName("DisplayName")) { if (!string.IsNullOrEmpty(n.InnerText)) { title = n.InnerText; break; } }
                        foreach (XmlNode n in doc.GetElementsByTagName("PublisherDisplayName")) { if (!string.IsNullOrEmpty(n.InnerText)) { dev = n.InnerText; break; } }
                        foreach (XmlNode n in doc.GetElementsByTagName("Identity")) { if (n.Attributes != null && n.Attributes["Version"] != null) { ver = n.Attributes["Version"].Value; break; } }
                    }
                    catch { }
                }
                var exeItem = FindLargestExe(cdir, 0, new Regex(@"^(gamelaunchhelper|crash|unins|redist|vc_redist)", RegexOptions.IgnoreCase));
                if (exeItem != null)
                {
                    if (ver == "unknown") ver = CleanFileVersion(exeItem.FullName);
                    addGame(new GvInstalledGame
                    {
                        Title = title, Storefront = "Xbox / Microsoft Store", Developer = dev,
                        Genre = title.IndexOf("Minecraft", StringComparison.OrdinalIgnoreCase) >= 0 ? "Simulation" : "Action",
                        Exe = exeItem.Name, InstallDir = cdir, GameVersion = ver
                    });
                }
            }

            // 2. Minecraft Java Edition
            string mcDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
            string mcVerDir = Path.Combine(mcDir, "versions");
            if (Directory.Exists(mcVerDir))
            {
                string bestVer = "1.21";
                DateTime bestTime = DateTime.MinValue;
                try
                {
                    foreach (string vd in Directory.GetDirectories(mcVerDir))
                    {
                        var dt = Directory.GetLastWriteTimeUtc(vd);
                        if (dt > bestTime) { bestTime = dt; bestVer = Path.GetFileName(vd); }
                    }
                }
                catch { }
                addGame(new GvInstalledGame
                {
                    Title = "Minecraft: Java Edition", Storefront = "Minecraft Launcher", Developer = "Mojang Studios",
                    Genre = "Simulation", Exe = "javaw.exe", InstallDir = mcDir, GameVersion = bestVer
                });
            }

            // 3. Steam
            var libDirs = new List<string>();
            string steamPath = "";
            try
            {
                using (var rk = OpenHklmSub(@"SOFTWARE\WOW6432Node\Valve\Steam"))
                {
                    if (rk != null) steamPath = Convert.ToString(rk.GetValue("InstallPath") ?? "");
                }
                if (string.IsNullOrEmpty(steamPath))
                {
                    using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                    {
                        if (rk != null) steamPath = Convert.ToString(rk.GetValue("SteamPath") ?? rk.GetValue("InstallPath") ?? "").Replace('/', '\\');
                    }
                }
            }
            catch { }
            if (!string.IsNullOrEmpty(steamPath) && Directory.Exists(steamPath))
            {
                libDirs.Add(steamPath);
                foreach (string rel in new string[] { @"steamapps\libraryfolders.vdf", @"config\libraryfolders.vdf" })
                {
                    string vdf = Path.Combine(steamPath, rel);
                    if (File.Exists(vdf))
                    {
                        try
                        {
                            string rawVdf = File.ReadAllText(vdf, Encoding.UTF8);
                            foreach (Match m in Regex.Matches(rawVdf, "\"path\"\\s+\"([^\"]+)\""))
                            {
                                string p = m.Groups[1].Value.Replace(@"\\", @"\");
                                if (Directory.Exists(p) && !libDirs.Contains(p)) libDirs.Add(p);
                            }
                        }
                        catch { }
                    }
                }
            }
            foreach (string d in drives)
            {
                foreach (string sub in new string[] { "SteamLibrary", @"Games\Steam" })
                {
                    string p = Path.Combine(d, sub);
                    if (Directory.Exists(p) && !libDirs.Contains(p)) libDirs.Add(p);
                }
            }
            foreach (string lib in libDirs)
            {
                string sa = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(sa)) continue;
                string[] acfFiles = new string[0];
                try { acfFiles = Directory.GetFiles(sa, "appmanifest_*.acf"); } catch { }
                foreach (string acf in acfFiles)
                {
                    try
                    {
                        string raw = File.ReadAllText(acf, Encoding.UTF8);
                        string appid = Regex.Match(raw, "\"appid\"\\s+\"(\\d+)\"").Groups[1].Value;
                        string name = Regex.Match(raw, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                        string idir = Regex.Match(raw, "\"installdir\"\\s+\"([^\"]+)\"").Groups[1].Value;
                        string build = Regex.Match(raw, "\"buildid\"\\s+\"([^\"]+)\"").Groups[1].Value;
                        if (string.IsNullOrEmpty(name) || Regex.IsMatch(name, "Steamworks|Proton|Redistributable", RegexOptions.IgnoreCase)) continue;
                        string fullDir = Path.Combine(Path.Combine(sa, "common"), idir);
                        var exeItem = FindLargestExe(fullDir, 2, skipCommon);
                        string dev = exeItem != null ? SafeFviCompany(exeItem.FullName) : "";
                        addGame(new GvInstalledGame
                        {
                            Title = name, Storefront = "Steam", Developer = string.IsNullOrEmpty(dev) ? "Steam" : dev,
                            Genre = "Action", Exe = exeItem != null ? exeItem.Name : "", InstallDir = fullDir,
                            SteamAppId = appid, GameVersion = string.IsNullOrEmpty(build) ? "unknown" : build
                        });
                    }
                    catch { }
                }
            }

            // 4. Epic Games Store
            string epicDir = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
            if (Directory.Exists(epicDir))
            {
                try
                {
                    foreach (string mf in Directory.GetFiles(epicDir, "*.item"))
                    {
                        try
                        {
                            var j = GvJson.ParseDict(File.ReadAllText(mf, Encoding.UTF8));
                            if (j == null) continue;
                            var catsList = new List<string>();
                            foreach (object c in GvJson.Arr(j, "AppCategories")) catsList.Add(Convert.ToString(c));
                            if (Regex.IsMatch(string.Join(",", catsList.ToArray()), "engines|plugins|ue", RegexOptions.IgnoreCase)) continue;
                            bool isExec = GvJson.Bool(j, "bIsExecutable");
                            string launchExe = GvJson.Str(j, "LaunchExecutable");
                            string instLoc = GvJson.Str(j, "InstallLocation");
                            if ((!isExec && string.IsNullOrEmpty(launchExe)) || string.IsNullOrEmpty(instLoc) || !Directory.Exists(instLoc)) continue;
                            string title = GvJson.Str(j, "DisplayName");
                            string ver = GvJson.Str(j, "AppVersionString");
                            addGame(new GvInstalledGame
                            {
                                Title = title, Storefront = "Epic Games Store", Developer = "Epic Games", Genre = "Action",
                                Exe = string.IsNullOrEmpty(launchExe) ? "" : Path.GetFileName(launchExe),
                                InstallDir = instLoc, GameVersion = string.IsNullOrEmpty(ver) ? "unknown" : ver
                            });
                        }
                        catch { }
                    }
                }
                catch { }
            }

            // 5. itch.io
            var itchRoots = new List<string> { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"itch\apps") };
            string itchCfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"itch\config.json");
            if (File.Exists(itchCfg))
            {
                try
                {
                    var ic = GvJson.ParseDict(File.ReadAllText(itchCfg, Encoding.UTF8));
                    var locs = GvJson.Dict(ic, "installLocations");
                    if (locs != null)
                    {
                        foreach (var kv in locs)
                        {
                            var ld = kv.Value as Dictionary<string, object>;
                            string p = GvJson.Str(ld, "path");
                            if (!string.IsNullOrEmpty(p) && Directory.Exists(p) && !itchRoots.Contains(p)) itchRoots.Add(p);
                        }
                    }
                }
                catch { }
            }
            foreach (string ir in itchRoots)
            {
                if (!Directory.Exists(ir)) continue;
                try
                {
                    foreach (string appDir in Directory.GetDirectories(ir))
                    {
                        if (Path.GetFileName(appDir).Equals("downloads", StringComparison.OrdinalIgnoreCase)) continue;
                        string title = Path.GetFileName(appDir), dev = "itch.io", ver = "unknown", exeRel = "";
                        int? relYear = null;
                        string recGz = Path.Combine(appDir, @".itch\receipt.json.gz");
                        if (File.Exists(recGz))
                        {
                            try
                            {
                                using (var fs = File.OpenRead(recGz))
                                using (var gz = new GZipStream(fs, CompressionMode.Decompress))
                                using (var sr = new StreamReader(gz, Encoding.UTF8))
                                {
                                    var rec = GvJson.ParseDict(sr.ReadToEnd());
                                    var gm = GvJson.Dict(rec, "game");
                                    if (gm != null)
                                    {
                                        if (!string.IsNullOrEmpty(GvJson.Str(gm, "title"))) title = GvJson.Str(gm, "title");
                                        var usr = GvJson.Dict(gm, "user");
                                        if (usr != null)
                                        {
                                            string dn = GvJson.Str(usr, "displayName");
                                            string un = GvJson.Str(usr, "username");
                                            if (!string.IsNullOrEmpty(dn)) dev = dn; else if (!string.IsNullOrEmpty(un)) dev = un;
                                        }
                                        var ym = Regex.Match(GvJson.Str(gm, "publishedAt"), @"^(\d{4})");
                                        if (ym.Success) { int y; if (int.TryParse(ym.Groups[1].Value, out y)) relYear = y; }
                                    }
                                    var bld = GvJson.Dict(rec, "build");
                                    if (bld != null)
                                    {
                                        string uv = GvJson.Str(bld, "userVersion");
                                        string bv = GvJson.Str(bld, "version");
                                        if (!string.IsNullOrEmpty(uv)) ver = uv; else if (!string.IsNullOrEmpty(bv)) ver = "build-" + bv;
                                    }
                                    foreach (object fo in GvJson.Arr(rec, "files"))
                                    {
                                        string fs2 = Convert.ToString(fo);
                                        if (fs2.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !skipCommon.IsMatch(fs2)) { exeRel = fs2; break; }
                                    }
                                }
                            }
                            catch { }
                        }
                        FileInfo exeItem = null;
                        if (!string.IsNullOrEmpty(exeRel) && File.Exists(Path.Combine(appDir, exeRel))) exeItem = new FileInfo(Path.Combine(appDir, exeRel));
                        if (exeItem == null) exeItem = FindLargestExe(appDir, 2, skipCommon);
                        if (exeItem != null)
                        {
                            string fv = CleanFileVersion(exeItem.FullName);
                            if (fv != "unknown") ver = fv;
                            if (dev == "itch.io") { string c = SafeFviCompany(exeItem.FullName); if (!string.IsNullOrEmpty(c)) dev = c; }
                            addGame(new GvInstalledGame
                            {
                                Title = title, Storefront = "itch.io", Developer = dev, Genre = "Indie",
                                Exe = exeItem.Name, InstallDir = appDir, GameVersion = ver, ReleaseYear = relYear
                            });
                        }
                    }
                }
                catch { }
            }

            // 6. EA App / Origin
            var eaDirs = new List<string>();
            foreach (string d in drives)
            {
                foreach (string sub in new string[] { @"Program Files\EA Games", @"Program Files (x86)\Origin Games", "EA Games" })
                {
                    string r = Path.Combine(d, sub);
                    if (Directory.Exists(r)) { try { eaDirs.AddRange(Directory.GetDirectories(r)); } catch { } }
                }
            }
            foreach (string rkPath in new string[] { @"SOFTWARE\WOW6432Node\EA Games", @"SOFTWARE\EA Games" })
            {
                try
                {
                    using (var rk = OpenHklmSub(rkPath))
                    {
                        if (rk == null) continue;
                        foreach (string skName in rk.GetSubKeyNames())
                        {
                            using (var sk = rk.OpenSubKey(skName))
                            {
                                string idir = sk != null ? Convert.ToString(sk.GetValue("Install Dir") ?? "") : "";
                                if (!string.IsNullOrEmpty(idir) && Directory.Exists(idir) && !eaDirs.Contains(idir)) eaDirs.Add(idir);
                            }
                        }
                    }
                }
                catch { }
            }
            foreach (string ed in eaDirs)
            {
                var exeItem = FindLargestExe(ed, 3, new Regex(@"unins|cleanup|touchup|activation|redist|crash", RegexOptions.IgnoreCase));
                if (exeItem != null)
                {
                    string prod = SafeFviProduct(exeItem.FullName);
                    string comp = SafeFviCompany(exeItem.FullName);
                    addGame(new GvInstalledGame
                    {
                        Title = string.IsNullOrEmpty(prod) ? Path.GetFileName(ed.TrimEnd('\\')) : prod,
                        Storefront = "EA App", Developer = string.IsNullOrEmpty(comp) ? "Electronic Arts" : comp,
                        Genre = "Action", Exe = exeItem.Name, InstallDir = ed, GameVersion = CleanFileVersion(exeItem.FullName)
                    });
                }
            }

            // 7. GOG & 8. Ubisoft Connect
            try
            {
                using (var rk = OpenHklmSub(@"SOFTWARE\WOW6432Node\GOG.com\Games"))
                {
                    if (rk != null)
                    {
                        foreach (string sn in rk.GetSubKeyNames())
                        {
                            using (var sk = rk.OpenSubKey(sn))
                            {
                                if (sk == null) continue;
                                string p = Convert.ToString(sk.GetValue("path") ?? "");
                                string gn = Convert.ToString(sk.GetValue("gameName") ?? "");
                                string ex = Convert.ToString(sk.GetValue("exe") ?? "");
                                string vr = Convert.ToString(sk.GetValue("ver") ?? "");
                                if (!string.IsNullOrEmpty(p) && Directory.Exists(p) && !string.IsNullOrEmpty(gn))
                                {
                                    addGame(new GvInstalledGame
                                    {
                                        Title = gn, Storefront = "GOG", Developer = "GOG", Genre = "Action",
                                        Exe = string.IsNullOrEmpty(ex) ? "" : Path.GetFileName(ex), InstallDir = p, GameVersion = string.IsNullOrEmpty(vr) ? "unknown" : vr
                                    });
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            try
            {
                using (var rk = OpenHklmSub(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs"))
                {
                    if (rk != null)
                    {
                        foreach (string sn in rk.GetSubKeyNames())
                        {
                            using (var sk = rk.OpenSubKey(sn))
                            {
                                string idir = sk != null ? Convert.ToString(sk.GetValue("InstallDir") ?? "") : "";
                                if (string.IsNullOrEmpty(idir) || !Directory.Exists(idir)) continue;
                                var exeItem = FindLargestExe(idir, 2, new Regex(@"unins|crash|redist|upc", RegexOptions.IgnoreCase));
                                if (exeItem != null)
                                {
                                    string prod = SafeFviProduct(exeItem.FullName);
                                    addGame(new GvInstalledGame
                                    {
                                        Title = string.IsNullOrEmpty(prod) ? Path.GetFileName(idir.TrimEnd('\\')) : prod,
                                        Storefront = "Ubisoft Connect", Developer = "Ubisoft", Genre = "Action",
                                        Exe = exeItem.Name, InstallDir = idir, GameVersion = CleanFileVersion(exeItem.FullName)
                                    });
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            // 9. Riot Games
            string riotJson = @"C:\ProgramData\Riot Games\RiotClientInstalls.json";
            if (File.Exists(riotJson))
            {
                try
                {
                    var rj = GvJson.ParseDict(File.ReadAllText(riotJson, Encoding.UTF8));
                    var assoc = GvJson.Dict(rj, "associated_client");
                    if (assoc != null)
                    {
                        foreach (string rawDir in assoc.Keys)
                        {
                            string rdir = rawDir.Replace('/', '\\');
                            if (!Directory.Exists(rdir)) continue;
                            var exeItem = FindLargestExe(rdir, 3, new Regex(@"crash|unins|riotclient|installer", RegexOptions.IgnoreCase));
                            if (exeItem != null)
                            {
                                string prod = SafeFviProduct(exeItem.FullName);
                                addGame(new GvInstalledGame
                                {
                                    Title = string.IsNullOrEmpty(prod) ? Path.GetFileName(rdir.TrimEnd('\\')) : prod,
                                    Storefront = "Riot Client", Developer = "Riot Games", Genre = "Action",
                                    Exe = exeItem.Name, InstallDir = rdir, GameVersion = CleanFileVersion(exeItem.FullName)
                                });
                            }
                        }
                    }
                }
                catch { }
            }

            // 10. Roblox
            string rbxDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Roblox\Versions");
            if (Directory.Exists(rbxDir))
            {
                try
                {
                    foreach (string fp in Directory.GetFiles(rbxDir, "RobloxPlayerBeta.exe", SearchOption.AllDirectories))
                    {
                        addGame(new GvInstalledGame
                        {
                            Title = "Roblox", Storefront = "Roblox", Developer = "Roblox Corporation", Genre = "Simulation",
                            Exe = "RobloxPlayerBeta.exe", InstallDir = Path.GetDirectoryName(fp), GameVersion = CleanFileVersion(fp)
                        });
                        break;
                    }
                }
                catch { }
            }

            // 11. Standalone PC Games (Start Menu "Play *.lnk")
            foreach (string smDir in new string[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Start Menu\Programs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows\Start Menu\Programs")
            })
            {
                if (!Directory.Exists(smDir)) continue;
                try
                {
                    foreach (string lnk in Directory.GetFiles(smDir, "Play *.lnk", SearchOption.AllDirectories))
                    {
                        try
                        {
                            string target = ResolveShortcutTarget(lnk);
                            if (string.IsNullOrEmpty(target) || !File.Exists(target) || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                            string t = Regex.Replace(Path.GetFileNameWithoutExtension(lnk), @"^Play\s+", "", RegexOptions.IgnoreCase).Trim();
                            string comp = SafeFviCompany(target);
                            addGame(new GvInstalledGame
                            {
                                Title = t, Storefront = "Direct",
                                Developer = string.IsNullOrEmpty(comp) ? Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(target) ?? "") ?? "") : comp,
                                Genre = "Action", Exe = Path.GetFileName(target), InstallDir = Path.GetDirectoryName(target),
                                GameVersion = CleanFileVersion(target)
                            });
                        }
                        catch { }
                    }
                }
                catch { }
            }

            return list;
        }

        public static List<Dictionary<string, object>> ScanPlayerIdentities()
        {
            var ids = new List<Dictionary<string, object>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Action<string, string, string> addId = delegate(string plat, string name, string extId)
            {
                if (string.IsNullOrEmpty(name)) return;
                string c = GvText.CleanSimple(name, "");
                if (string.IsNullOrEmpty(c)) return;
                string k = plat.ToLowerInvariant() + "|" + c.ToLowerInvariant();
                if (!seen.Add(k)) return;
                ids.Add(new Dictionary<string, object>
                {
                    { "platform_name", plat },
                    { "player_name", GvText.Trunc(c, 100) },
                    { "external_id", extId ?? "" },
                    { "source", "auto" }
                });
            };

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            // Minecraft MS Store JSON & usercache
            string mcMs = Path.Combine(appData, @".minecraft\launcher_accounts_microsoft_store.json");
            if (File.Exists(mcMs))
            {
                try
                {
                    var mj = GvJson.ParseDict(File.ReadAllText(mcMs, Encoding.UTF8));
                    var accs = GvJson.Dict(mj, "accounts");
                    if (accs != null)
                    {
                        foreach (var kv in accs)
                        {
                            var acc = kv.Value as Dictionary<string, object>;
                            var prof = GvJson.Dict(acc, "minecraftProfile");
                            if (prof != null) addId("Minecraft Launcher", GvJson.Str(prof, "name"), GvJson.Str(prof, "id"));
                            addId("Xbox Live", GvJson.Str(acc, "username"), GvJson.Str(acc, "remoteAuthedXuid"));
                        }
                    }
                }
                catch { }
            }
            string mcCache = Path.Combine(appData, @".minecraft\usercache.json");
            if (File.Exists(mcCache))
            {
                try
                {
                    object[] arr = GvJson.ParseArray(File.ReadAllText(mcCache, Encoding.UTF8));
                    if (arr != null)
                    {
                        for (int i = 0; i < Math.Min(3, arr.Length); i++)
                        {
                            var d = arr[i] as Dictionary<string, object>;
                            if (d != null) addId("Minecraft Launcher", GvJson.Str(d, "name"), GvJson.Str(d, "uuid"));
                        }
                    }
                }
                catch { }
            }

            // Bedrock username
            string bedOpts = Path.Combine(localApp, @"Packages\Microsoft.MinecraftUWP_8wekyb3d8bbwe\LocalState\games\com.mojang\minecraftpe\options.txt");
            if (File.Exists(bedOpts))
            {
                try
                {
                    foreach (string ln in File.ReadAllLines(bedOpts, Encoding.UTF8))
                    {
                        if (ln.StartsWith("mp_username:", StringComparison.OrdinalIgnoreCase))
                        {
                            addId("Xbox / Microsoft Store", ln.Substring(12).Trim(), "");
                            break;
                        }
                    }
                }
                catch { }
            }

            // Roblox
            string rbxApp = Path.Combine(localApp, @"Roblox\LocalStorage\appStorage.json");
            if (File.Exists(rbxApp))
            {
                try
                {
                    var rj = GvJson.ParseDict(File.ReadAllText(rbxApp, Encoding.UTF8));
                    if (rj != null) addId("Roblox", GvJson.Str(rj, "Username"), GvJson.Str(rj, "UserId"));
                }
                catch { }
            }

            // Steam loginusers.vdf
            string steamUsers = @"C:\Program Files (x86)\Steam\config\loginusers.vdf";
            if (File.Exists(steamUsers))
            {
                try
                {
                    string raw = File.ReadAllText(steamUsers, Encoding.UTF8);
                    foreach (Match b in Regex.Matches(raw, "\"(\\d{17})\"\\s*\\{([^\\}]+)\\}"))
                    {
                        Match pm = Regex.Match(b.Groups[2].Value, "\"PersonaName\"\\s+\"([^\"]+)\"");
                        if (pm.Success) addId("Steam", pm.Groups[1].Value, b.Groups[1].Value);
                    }
                }
                catch { }
            }

            return ids;
        }
    }

    internal static class GvDetector
    {
        private static string SafeMainModulePath(Process p)
        {
            try { return p.MainModule != null ? p.MainModule.FileName : ""; } catch { return ""; }
        }

        private static string InferStorefront(string exePath, string parentName)
        {
            if (!string.IsNullOrEmpty(exePath))
            {
                if (exePath.IndexOf(@"\steamapps\", StringComparison.OrdinalIgnoreCase) >= 0) return "Steam";
                if (Regex.IsMatch(exePath, @"\\XboxGames\\|\\WindowsApps\\", RegexOptions.IgnoreCase)) return "Xbox / Microsoft Store";
                if (exePath.IndexOf(@"\Epic Games\", StringComparison.OrdinalIgnoreCase) >= 0) return "Epic Games Store";
                if (exePath.IndexOf(@"\itch\apps\", StringComparison.OrdinalIgnoreCase) >= 0) return "itch.io";
                if (exePath.IndexOf(@"\Roblox\", StringComparison.OrdinalIgnoreCase) >= 0) return "Roblox";
                if (Regex.IsMatch(exePath, @"\\EA Games\\|\\Origin Games\\", RegexOptions.IgnoreCase)) return "EA App";
                if (exePath.IndexOf(@"\.minecraft\", StringComparison.OrdinalIgnoreCase) >= 0) return "Minecraft Launcher";
                if (exePath.IndexOf(@"\Riot Games\", StringComparison.OrdinalIgnoreCase) >= 0) return "Riot Client";
                if (Regex.IsMatch(exePath, @"\\GOG Galaxy\\|\\GOG Games\\", RegexOptions.IgnoreCase)) return "GOG";
                if (exePath.IndexOf(@"\Battle.net\", StringComparison.OrdinalIgnoreCase) >= 0) return "Battle.net";
            }
            if (!string.IsNullOrEmpty(parentName))
            {
                string pn = parentName.ToLowerInvariant();
                if (pn == "steam") return "Steam";
                if (pn == "epicgameslauncher") return "Epic Games Store";
                if (pn == "itch") return "itch.io";
                if (pn == "eadesktop" || pn == "ealauncher") return "EA App";
                if (pn == "xboxpcapp" || pn == "gamelaunchhelper") return "Xbox / Microsoft Store";
                if (pn.StartsWith("minecraft")) return "Minecraft Launcher";
                if (pn.StartsWith("riotclient")) return "Riot Client";
                if (pn == "galaxyclient") return "GOG";
                if (pn == "battle.net") return "Battle.net";
            }
            return "Direct";
        }

        private static string DetectPreset(string exePath, string procName)
        {
            try
            {
                if (Regex.IsMatch(procName ?? "", "^(javaw|java)$", RegexOptions.IgnoreCase))
                {
                    string mcOpts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @".minecraft\options.txt");
                    if (File.Exists(mcOpts))
                    {
                        var m = Regex.Match(File.ReadAllText(mcOpts, Encoding.UTF8), @"graphicsMode:(\d+)");
                        if (m.Success)
                        {
                            if (m.Groups[1].Value == "0") return "Low";
                            if (m.Groups[1].Value == "1") return "High";
                            if (m.Groups[1].Value == "2") return "Ultra";
                        }
                    }
                }
                if (!string.IsNullOrEmpty(exePath))
                {
                    string stem = Regex.Replace(Path.GetFileNameWithoutExtension(exePath), "-Win64-Shipping$", "", RegexOptions.IgnoreCase);
                    string ueBase = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), stem + @"\Saved\Config");
                    if (Directory.Exists(ueBase))
                    {
                        foreach (string fp in Directory.GetFiles(ueBase, "GameUserSettings.ini", SearchOption.AllDirectories))
                        {
                            string ini = File.ReadAllText(fp, Encoding.UTF8);
                            var vals = new HashSet<int>();
                            foreach (Match m in Regex.Matches(ini, @"sg\.\w+Quality=(\d+)"))
                            {
                                int qv; if (int.TryParse(m.Groups[1].Value, out qv)) vals.Add(qv);
                            }
                            if (vals.Count == 1)
                            {
                                foreach (int v in vals)
                                {
                                    if (v == 0) return "Low";
                                    if (v == 1) return "Medium";
                                    if (v == 2) return "High";
                                    return "Ultra";
                                }
                            }
                            break;
                        }
                    }
                }
            }
            catch { }
            return "Custom";
        }

        private static GvDetectedGame CollectMeta(Process p, List<string> titles, string exePath, string parentName, string cmdLine, GvInstalledGame instMatch)
        {
            string title = "";
            string dev = "";
            string ver = "unknown";
            string store = InferStorefront(exePath, parentName);
            string genre = "Action";

            try
            {
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    var fvi = FileVersionInfo.GetVersionInfo(exePath);
                    if (!string.IsNullOrEmpty(fvi.ProductVersion))
                        ver = Regex.Replace(fvi.ProductVersion.Trim(), @"\s*,\s*", ".").Split((char[])null, StringSplitOptions.RemoveEmptyEntries)[0];
                    if (!string.IsNullOrEmpty(fvi.ProductName)) title = fvi.ProductName.Trim();
                    else if (!string.IsNullOrEmpty(fvi.FileDescription)) title = fvi.FileDescription.Trim();
                    if (!string.IsNullOrEmpty(fvi.CompanyName)) dev = fvi.CompanyName.Trim();
                }
            }
            catch { }

            if (instMatch != null)
            {
                title = instMatch.Title;
                dev = instMatch.Developer;
                if (!string.IsNullOrEmpty(instMatch.Storefront)) store = instMatch.Storefront;
                if (!string.IsNullOrEmpty(instMatch.Genre)) genre = instMatch.Genre;
                if (!string.IsNullOrEmpty(instMatch.GameVersion) && instMatch.GameVersion != "unknown") ver = instMatch.GameVersion;
            }
            if (string.IsNullOrEmpty(title) && titles.Count > 0 && !string.IsNullOrEmpty(titles[0]))
            {
                title = Regex.Split(titles[0], @"\s+[-|]\s+")[0].Trim();
            }
            if (string.IsNullOrEmpty(title)) title = p.ProcessName;

            return new GvDetectedGame
            {
                Pid = p.Id,
                ProcessName = p.ProcessName,
                ExePath = exePath ?? "",
                Titles = titles,
                CmdLine = cmdLine ?? "",
                GameVersion = GvText.Trunc(string.IsNullOrEmpty(ver) ? "unknown" : ver, 30),
                GraphicsPreset = DetectPreset(exePath, p.ProcessName),
                Title = GvText.Trunc(GvText.CleanGameTitle(title, p.ProcessName), 150),
                Storefront = GvText.Trunc(GvText.CleanSimple(store, "Direct"), 50),
                Developer = GvText.Trunc(GvText.CleanSimple(dev, "Unknown"), 100),
                Genre = GvText.Trunc(GvText.CleanSimple(genre, "Action"), 40)
            };
        }

        public static GvDetectedGame DetectActiveGame(
            GvTelemetrySnap snap, Dictionary<int, double> fpsMap, List<GvInstalledGame> installedGames,
            object[] customRules, object[] knownCatalogGames, Dictionary<int, int> candidateStreak)
        {
            Process[] procs;
            try { procs = Process.GetProcesses(); } catch { return null; }

            var procByPid = new Dictionary<int, Process>();
            var exeByPid = new Dictionary<int, string>();
            var cmdByPid = new Dictionary<int, string>();
            var parentByPid = new Dictionary<int, string>();

            foreach (var p in procs)
            {
                if (p.Id <= 4) continue;
                procByPid[p.Id] = p;
            }
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, ExecutablePath, CommandLine FROM Win32_Process"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        int pid = o["ProcessId"] != null ? Convert.ToInt32(o["ProcessId"]) : 0;
                        if (pid <= 4) continue;
                        if (o["ExecutablePath"] != null) exeByPid[pid] = Convert.ToString(o["ExecutablePath"]);
                        if (o["CommandLine"] != null) cmdByPid[pid] = Convert.ToString(o["CommandLine"]);
                        int ppid = o["ParentProcessId"] != null ? Convert.ToInt32(o["ParentProcessId"]) : 0;
                        Process parentProc;
                        if (ppid > 0 && procByPid.TryGetValue(ppid, out parentProc)) parentByPid[pid] = parentProc.ProcessName;
                    }
                }
            }
            catch { }

            var winTitles = GvWindowProbe.GetTitlesByPid();

            Func<Process, List<string>> getTitles = delegate(Process p)
            {
                var list = new List<string>();
                try { if (!string.IsNullOrEmpty(p.MainWindowTitle)) list.Add(p.MainWindowTitle); } catch { }
                List<string> wt;
                if (winTitles.TryGetValue(p.Id, out wt))
                {
                    foreach (string t in wt) if (!string.IsNullOrEmpty(t) && !list.Contains(t)) list.Add(t);
                }
                return list;
            };
            Func<Process, string> getExe = delegate(Process p)
            {
                string ep;
                if (exeByPid.TryGetValue(p.Id, out ep) && !string.IsNullOrEmpty(ep)) return ep;
                return SafeMainModulePath(p);
            };
            Func<Process, string> getCmd = delegate(Process p) { string c; return cmdByPid.TryGetValue(p.Id, out c) ? c : ""; };
            Func<Process, string> getParent = delegate(Process p) { string pr; return parentByPid.TryGetValue(p.Id, out pr) ? pr : ""; };

            // 1. Custom Rules
            if (customRules != null)
            {
                foreach (object rObj in customRules)
                {
                    var rule = rObj as Dictionary<string, object>;
                    if (rule == null) continue;
                    string exeStem = Path.GetFileNameWithoutExtension(GvJson.Str(rule, "exe")).ToLowerInvariant();
                    if (string.IsNullOrEmpty(exeStem)) continue;
                    foreach (var p in procByPid.Values)
                    {
                        if (!p.ProcessName.Equals(exeStem, StringComparison.OrdinalIgnoreCase)) continue;
                        var titles = getTitles(p);
                        string cmd = getCmd(p);
                        string wm = GvJson.Str(rule, "window_match");
                        if (!string.IsNullOrEmpty(wm))
                        {
                            string joined = string.Join(" | ", titles.ToArray());
                            if (joined.IndexOf(wm, StringComparison.OrdinalIgnoreCase) < 0 && cmd.IndexOf(wm, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        }
                        var meta = CollectMeta(p, titles, getExe(p), getParent(p), cmd, null);
                        if (!string.IsNullOrEmpty(GvJson.Str(rule, "title"))) meta.Title = GvText.CleanGameTitle(GvJson.Str(rule, "title"), meta.Title);
                        if (!string.IsNullOrEmpty(GvJson.Str(rule, "storefront"))) meta.Storefront = GvJson.Str(rule, "storefront");
                        if (!string.IsNullOrEmpty(GvJson.Str(rule, "developer"))) meta.Developer = GvJson.Str(rule, "developer");
                        if (!string.IsNullOrEmpty(GvJson.Str(rule, "genre"))) meta.Genre = GvJson.Str(rule, "genre");
                        if (!string.IsNullOrEmpty(GvJson.Str(rule, "graphics_preset")) && GvJson.Str(rule, "graphics_preset") != "Custom") meta.GraphicsPreset = GvJson.Str(rule, "graphics_preset");
                        return meta;
                    }
                }
            }

            // 2. Steam RunningAppID
            try
            {
                using (var sk = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    int runningId = sk != null ? Convert.ToInt32(sk.GetValue("RunningAppID") ?? 0) : 0;
                    if (runningId > 0)
                    {
                        string appStr = runningId.ToString(CultureInfo.InvariantCulture);
                        GvInstalledGame instMatch = null;
                        foreach (var ig in installedGames) if (ig.SteamAppId == appStr) { instMatch = ig; break; }
                        if (instMatch != null && !string.IsNullOrEmpty(instMatch.InstallDir))
                        {
                            string dirNorm = instMatch.InstallDir.TrimEnd('\\').ToLowerInvariant() + "\\";
                            Process best = null; double bestScore = -1;
                            foreach (var p in procByPid.Values)
                            {
                                if (GvConst.ExcludedProcs.Contains(p.ProcessName) || p.ProcessName.IndexOf("launcher", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                                string ep = getExe(p);
                                if (!string.IsNullOrEmpty(ep) && ep.ToLowerInvariant().StartsWith(dirNorm))
                                {
                                    double g = 0, f = 0;
                                    snap.GpuByPid.TryGetValue(p.Id, out g);
                                    fpsMap.TryGetValue(p.Id, out f);
                                    if (g + f >= bestScore) { bestScore = g + f; best = p; }
                                }
                            }
                            if (best != null)
                            {
                                var meta = CollectMeta(best, getTitles(best), getExe(best), getParent(best), getCmd(best), instMatch);
                                meta.Storefront = "Steam";
                                return meta;
                            }
                        }
                    }
                }
            }
            catch { }

            // 3. Scanned Installed Games (Java Minecraft, exe stem match, dir match)
            var byStem = new Dictionary<string, GvInstalledGame>(StringComparer.OrdinalIgnoreCase);
            var dirList = new List<GvInstalledGame>();
            foreach (var ig in installedGames)
            {
                if (!string.IsNullOrEmpty(ig.Exe))
                {
                    string st = Path.GetFileNameWithoutExtension(ig.Exe);
                    if (!string.IsNullOrEmpty(st) && !st.Equals("javaw", StringComparison.OrdinalIgnoreCase) && !st.Equals("java", StringComparison.OrdinalIgnoreCase) && !GvConst.ExcludedProcs.Contains(st))
                        byStem[st] = ig;
                }
                if (!string.IsNullOrEmpty(ig.InstallDir) && ig.InstallDir.Length >= 8 && ig.Storefront != "Minecraft Launcher")
                    dirList.Add(ig);
            }

            foreach (var p in procByPid.Values)
            {
                if (Regex.IsMatch(p.ProcessName, "^(javaw|java)$", RegexOptions.IgnoreCase))
                {
                    var titles = getTitles(p);
                    string joined = string.Join(" | ", titles.ToArray());
                    string cmd = getCmd(p);
                    if (joined.IndexOf("Minecraft", StringComparison.OrdinalIgnoreCase) >= 0 || Regex.IsMatch(cmd, @"\.minecraft|net\.minecraft|PrismLauncher|Modrinth", RegexOptions.IgnoreCase))
                    {
                        GvInstalledGame mcInst = null;
                        foreach (var ig in installedGames) if (ig.Title == "Minecraft: Java Edition") { mcInst = ig; break; }
                        var meta = CollectMeta(p, titles, getExe(p), getParent(p), cmd, mcInst);
                        meta.Title = "Minecraft: Java Edition";
                        meta.Storefront = "Minecraft Launcher";
                        Match vm = Regex.Match(joined, @"(\d+\.\d+(?:\.\d+)?)");
                        if (vm.Success) meta.GameVersion = vm.Groups[1].Value;
                        return meta;
                    }
                }
                GvInstalledGame matchIg;
                if (byStem.TryGetValue(p.ProcessName, out matchIg))
                {
                    return CollectMeta(p, getTitles(p), getExe(p), getParent(p), getCmd(p), matchIg);
                }
            }

            Process bestDirProc = null; GvInstalledGame bestDirGame = null; double bestDirScore = -1;
            var helperRx = new Regex(@"crash|unins|redist|setup|updater|bugreporter|helper|webhelper|overlay|eoshost|epiconline|_be$|battleye|easyanticheat|anticheat", RegexOptions.IgnoreCase);
            foreach (var p in procByPid.Values)
            {
                if (GvConst.ExcludedProcs.Contains(p.ProcessName) || p.ProcessName.IndexOf("launcher", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                string ep = getExe(p);
                if (string.IsNullOrEmpty(ep)) continue;
                if (helperRx.IsMatch(Path.GetFileNameWithoutExtension(ep))) continue;
                string epLow = ep.ToLowerInvariant();
                foreach (var ig in dirList)
                {
                    string dLow = ig.InstallDir.TrimEnd('\\').ToLowerInvariant() + "\\";
                    if (epLow.StartsWith(dLow))
                    {
                        double g = 0, f = 0;
                        snap.GpuByPid.TryGetValue(p.Id, out g);
                        fpsMap.TryGetValue(p.Id, out f);
                        if (g + f >= bestDirScore) { bestDirScore = g + f; bestDirProc = p; bestDirGame = ig; }
                        break;
                    }
                }
            }
            if (bestDirProc != null)
            {
                return CollectMeta(bestDirProc, getTitles(bestDirProc), getExe(bestDirProc), getParent(bestDirProc), getCmd(bestDirProc), bestDirGame);
            }

            // 4. Store game install path match (never match launchers themselves)
            foreach (var p in procByPid.Values)
            {
                if (GvConst.ExcludedProcs.Contains(p.ProcessName) || p.ProcessName.IndexOf("launcher", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                string ep = getExe(p);
                string pn = getParent(p);
                bool fromDir = (!string.IsNullOrEmpty(ep) && Regex.IsMatch(ep, @"\\(XboxGames|steamapps\\common|EA Games|Origin Games|Riot Games)\\", RegexOptions.IgnoreCase));
                if (fromDir)
                {
                    if (!string.IsNullOrEmpty(ep) && helperRx.IsMatch(Path.GetFileNameWithoutExtension(ep))) continue;
                    return CollectMeta(p, getTitles(p), ep, pn, getCmd(p), null);
                }
            }

            // 5. Catalog match
            if (knownCatalogGames != null)
            {
                foreach (var p in procByPid.Values)
                {
                    if (GvConst.ExcludedProcs.Contains(p.ProcessName) || p.ProcessName.IndexOf("launcher", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    var titles = getTitles(p);
                    foreach (string rt in titles)
                    {
                        string wt = GvText.CleanGameTitle(rt, "").ToLowerInvariant();
                        if (string.IsNullOrEmpty(wt)) continue;
                        foreach (object kObj in knownCatalogGames)
                        {
                            var kd = kObj as Dictionary<string, object>;
                            string kt = GvText.CleanGameTitle(GvJson.Str(kd, "title"), "").ToLowerInvariant();
                            if (kt.Length >= 4 && (wt == kt || wt.StartsWith(kt + " ") || wt.StartsWith(kt + ":")))
                            {
                                var meta = CollectMeta(p, titles, getExe(p), getParent(p), getCmd(p), null);
                                meta.Title = GvText.CleanGameTitle(GvJson.Str(kd, "title"), meta.Title);
                                return meta;
                            }
                        }
                    }
                }
            }

            // 6. Active 3D / GPU fallback (2-tick streak)
            foreach (var p in procByPid.Values)
            {
                if (GvConst.ExcludedProcs.Contains(p.ProcessName) || p.ProcessName.IndexOf("launcher", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                double gl = 0, fps = 0;
                snap.GpuByPid.TryGetValue(p.Id, out gl);
                fpsMap.TryGetValue(p.Id, out fps);
                if ((gl >= 5.0 && fps >= 10.0) || gl >= 15.0)
                {
                    string ep = getExe(p);
                    if (!string.IsNullOrEmpty(ep) && Regex.IsMatch(ep, @"\\Windows\\(System32|SysWOW64|SystemApps|ImmersiveControlPanel)", RegexOptions.IgnoreCase)) continue;
                    int st; candidateStreak.TryGetValue(p.Id, out st);
                    st++;
                    candidateStreak[p.Id] = st;
                    if (st >= 2) return CollectMeta(p, getTitles(p), ep, getParent(p), getCmd(p), null);
                }
            }
            return null;
        }
    }

    internal sealed class GvUiBridge
    {
        private readonly object _lock = new object();
        public GvApiClient Api;
        public string SelfPath;
        public string RestartArgsAfterUpdate;
        public Dictionary<string, object> RawOverview;
        public long LiveVersion = 0;
        public long OverviewVersion = 0;
        public string PublicUrl = GvConst.DefaultServerUrl;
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
        private bool _switchAccountRequested = false;
        private string _switchRigRequested = null;

        public void UpdateLive(
            string publicUrl, string userName, string thisRigName, string selectedRig,
            bool cloudOnline, bool isPlaying, bool startupEnabled, int pendingQueue, string lastSyncText,
            string liveBanner, string gameTitle, string gameSub,
            string fpsText, string cpuText, string gpuText, string vramText, string elapsedText,
            string specsText, string readinessText, List<string[]> liveStatsRows)
        {
            lock (_lock)
            {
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
            Dictionary<string, object> rawOverview,
            string userName, string selectedRig, string identitiesText,
            List<string> rigChoices, List<string[]> libraryRows, List<string[]> installedRows,
            List<string[]> sessionRows, List<string[]> statRows, List<string[]> rigRows, List<string[]> friendRows)
        {
            lock (_lock)
            {
                RawOverview = rawOverview;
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
            out string elapsed, out string specs, out string readiness, out List<string[]> liveStats)
        {
            lock (_lock)
            {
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
            out List<string[]> sessionRows, out List<string[]> statRows, out List<string[]> rigRows, out List<string[]> friendRows)
        {
            lock (_lock)
            {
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

        public Dictionary<string, object> ReadRawOverview()
        {
            lock (_lock) { return RawOverview; }
        }

        public void RequestScan() { lock (_lock) { _scanRequested = true; } }
        public bool ConsumeScan() { lock (_lock) { bool v = _scanRequested; _scanRequested = false; return v; } }
        public void RequestRefresh() { lock (_lock) { _refreshRequested = true; } }
        public bool ConsumeRefresh() { lock (_lock) { bool v = _refreshRequested; _refreshRequested = false; return v; } }
        public void RequestExit() { lock (_lock) { _exitRequested = true; } }
        public bool IsExitRequested() { lock (_lock) { return _exitRequested; } }
        public void RequestRepairStartup() { lock (_lock) { _repairStartupRequested = true; } }
        public bool ConsumeRepairStartup() { lock (_lock) { bool v = _repairStartupRequested; _repairStartupRequested = false; return v; } }
        public void RequestSwitchAccount() { lock (_lock) { _switchAccountRequested = true; } }
        public bool ConsumeSwitchAccount() { lock (_lock) { bool v = _switchAccountRequested; _switchAccountRequested = false; return v; } }
        public void RequestSwitchRig(string name) { lock (_lock) { _switchRigRequested = name; } }
        public string ConsumeSwitchRig() { lock (_lock) { string v = _switchRigRequested; _switchRigRequested = null; return v; } }
    }

    internal static class GvDarkTheme
    {
        public static readonly Color Bg = Color.FromArgb(11, 16, 32);
        public static readonly Color Card = Color.FromArgb(20, 27, 51);
        public static readonly Color Card2 = Color.FromArgb(26, 34, 64);
        public static readonly Color Line = Color.FromArgb(42, 49, 80);
        public static readonly Color Text = Color.FromArgb(236, 240, 255);
        public static readonly Color Muted = Color.FromArgb(152, 164, 201);
        public static readonly Color Accent = Color.FromArgb(92, 124, 250);
        public static readonly Color Green = Color.FromArgb(52, 211, 153);
        public static readonly Color Red = Color.FromArgb(248, 113, 113);

        public static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            if (bounds.Width <= d || bounds.Height <= d || radius <= 0)
            {
                path.AddRectangle(bounds);
                return path;
            }
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static Label MakeBadge(string text, Color back, Color fore)
        {
            var l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.BackColor = back;
            l.ForeColor = fore;
            l.Font = new Font("Segoe UI", 7.5f, FontStyle.Bold);
            l.Padding = new Padding(6, 2, 6, 2);
            l.Margin = new Padding(0, 4, 6, 0);
            l.Visible = false;
            return l;
        }

        public static Button MakeBtn(string text, bool primary)
        {
            var b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.MinimumSize = new Size(0, 30);
            b.Padding = new Padding(12, 4, 12, 4);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = primary ? Accent : Line;
            b.BackColor = primary ? Accent : Card2;
            b.ForeColor = Color.White;
            b.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            b.Cursor = Cursors.Hand;
            b.Tag = primary;
            b.Resize += delegate
            {
                if (b.Width > 12 && b.Height > 12)
                {
                    using (var gp = RoundedRect(new Rectangle(0, 0, b.Width, b.Height), 6))
                        b.Region = new Region(gp);
                }
            };
            b.Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var col = (b.Tag is bool && (bool)b.Tag) ? Accent : Line;
                using (var gp = RoundedRect(new Rectangle(0, 0, b.Width - 1, b.Height - 1), 6))
                using (var pen = new Pen(col, 1f))
                    e.Graphics.DrawPath(pen, gp);
            };
            return b;
        }

        public static DataGridView MakeGrid(string[] cols, int[] widths)
        {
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
            g.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            g.BackgroundColor = Card;
            g.GridColor = Line;
            g.EnableHeadersVisualStyles = false;
            g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
            g.ColumnHeadersDefaultCellStyle.BackColor = Card2;
            g.ColumnHeadersDefaultCellStyle.ForeColor = Muted;
            g.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            g.ColumnHeadersHeight = 34;
            g.DefaultCellStyle.BackColor = Card;
            g.DefaultCellStyle.ForeColor = Text;
            g.DefaultCellStyle.SelectionBackColor = Color.FromArgb(46, 62, 114);
            g.DefaultCellStyle.SelectionForeColor = Color.White;
            g.DefaultCellStyle.Font = new Font("Segoe UI", 9f);
            g.DefaultCellStyle.Padding = new Padding(4, 2, 4, 2);
            g.RowTemplate.Height = 32;
            g.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            for (int i = 0; i < cols.Length; i++)
            {
                var c = new DataGridViewTextBoxColumn();
                c.HeaderText = cols[i];
                c.SortMode = DataGridViewColumnSortMode.NotSortable;
                if (widths != null && i < widths.Length && widths[i] > 0) c.FillWeight = widths[i];
                if (i == 0)
                    c.DefaultCellStyle.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
                g.Columns.Add(c);
            }
            return g;
        }

        public static void PopulateGrid(DataGridView g, List<string[]> rows)
        {
            int scrollIdx = 0;
            try { if (g.FirstDisplayedScrollingRowIndex >= 0) scrollIdx = g.FirstDisplayedScrollingRowIndex; } catch { }
            int prevIdx = g.SelectedRows.Count > 0 ? g.SelectedRows[0].Index : -1;
            string prevKey = null;
            if (prevIdx >= 0 && prevIdx < g.Rows.Count && g.Columns.Count > 0)
            {
                string c0 = Convert.ToString(g.Rows[prevIdx].Cells[0].Value ?? "");
                string c1 = g.Columns.Count > 1 ? Convert.ToString(g.Rows[prevIdx].Cells[1].Value ?? "") : "";
                prevKey = c0 + "\u0001" + c1;
            }
            g.SuspendLayout();
            g.Rows.Clear();
            foreach (var r in rows) g.Rows.Add(r);
            int targetIdx = -1;
            if (prevKey != null && g.Rows.Count > 0 && g.Columns.Count > 0)
            {
                for (int i = 0; i < g.Rows.Count; i++)
                {
                    string c0 = Convert.ToString(g.Rows[i].Cells[0].Value ?? "");
                    string c1 = g.Columns.Count > 1 ? Convert.ToString(g.Rows[i].Cells[1].Value ?? "") : "";
                    if ((c0 + "\u0001" + c1) == prevKey) { targetIdx = i; break; }
                }
            }
            if (targetIdx < 0 && prevIdx >= 0 && prevIdx < g.Rows.Count) targetIdx = prevIdx;
            if (targetIdx >= 0 && targetIdx < g.Rows.Count)
            {
                g.ClearSelection();
                g.Rows[targetIdx].Selected = true;
                try { if (g.Columns.Count > 0) g.CurrentCell = g.Rows[targetIdx].Cells[0]; } catch { }
            }
            if (scrollIdx > 0 && scrollIdx < g.Rows.Count)
            {
                try { g.FirstDisplayedScrollingRowIndex = scrollIdx; } catch { }
            }
            g.ResumeLayout();
        }

        public static Icon CreateGamepadIcon(Color badgeColor)
        {
            using (var bmp = new Bitmap(32, 32))
            using (var gr = Graphics.FromImage(bmp))
            {
                gr.SmoothingMode = SmoothingMode.AntiAlias;
                gr.Clear(Color.Transparent);
                using (var bg = new SolidBrush(Accent)) { gr.FillEllipse(bg, 1, 1, 29, 29); }
                using (var pen = new Pen(Color.White, 2.0f)) { gr.DrawRectangle(pen, 6, 10, 19, 11); gr.DrawLine(pen, 9, 15, 13, 15); gr.DrawLine(pen, 11, 13, 11, 17); }
                using (var wb = new SolidBrush(Color.White)) { gr.FillEllipse(wb, 17, 13, 3, 3); gr.FillEllipse(wb, 20, 15, 3, 3); }
                using (var dot = new SolidBrush(badgeColor)) { gr.FillEllipse(dot, 22, 22, 9, 9); }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    internal sealed class GvSignInForm : Form
    {
        public GvConfig ResultConfig = null;
        private readonly TextBox _txtServer, _txtEmail, _txtPass;
        private readonly Label _lblStatus;
        private readonly Button _btnLogin, _btnBrowser;
        private TcpListener _cbListener;

        public GvSignInForm(string defaultServer)
        {
            Text = "Sign In to GameVault Desktop Companion";
            Size = new Size(460, 390);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = GvDarkTheme.Bg;
            ForeColor = GvDarkTheme.Text;
            try
            {
                Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            }
            catch { Icon = GvDarkTheme.CreateGamepadIcon(GvDarkTheme.Green); }

            var title = new Label
            {
                Text = "Connect Your GameVault Account",
                Location = new Point(24, 20),
                Size = new Size(400, 28),
                Font = new Font("Segoe UI", 14f, FontStyle.Bold),
                ForeColor = Color.White
            };
            var sub = new Label
            {
                Text = "Sign in once so this Windows app automatically syncs your games, live FPS, CPU, GPU, and hardware across all your devices.",
                Location = new Point(24, 52),
                Size = new Size(400, 36),
                Font = new Font("Segoe UI", 9f),
                ForeColor = GvDarkTheme.Muted
            };

            _btnBrowser = GvDarkTheme.MakeBtn("Sign in with Browser (1-Click)", true);
            _btnBrowser.Location = new Point(24, 98);
            _btnBrowser.Size = new Size(396, 36);
            _btnBrowser.AutoSize = false;
            _btnBrowser.Click += OnBrowserSignIn;

            var sep = new Label
            {
                Text = "Or sign in with your GameVault email and password:",
                Location = new Point(24, 146),
                Size = new Size(400, 20),
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = GvDarkTheme.Muted
            };

            var lblSrv = new Label { Text = "Server URL", Location = new Point(24, 170), Size = new Size(100, 18), ForeColor = GvDarkTheme.Muted, Font = new Font("Segoe UI", 8f) };
            _txtServer = new TextBox
            {
                Text = string.IsNullOrEmpty(defaultServer) ? GvConst.DefaultServerUrl : defaultServer,
                Location = new Point(24, 189), Size = new Size(396, 24), BackColor = GvDarkTheme.Card, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle
            };

            var lblEmail = new Label { Text = "Email", Location = new Point(24, 220), Size = new Size(100, 18), ForeColor = GvDarkTheme.Muted, Font = new Font("Segoe UI", 8f) };
            _txtEmail = new TextBox
            {
                Location = new Point(24, 239), Size = new Size(192, 24), BackColor = GvDarkTheme.Card, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle
            };

            var lblPass = new Label { Text = "Password", Location = new Point(228, 220), Size = new Size(100, 18), ForeColor = GvDarkTheme.Muted, Font = new Font("Segoe UI", 8f) };
            _txtPass = new TextBox
            {
                Location = new Point(228, 239), Size = new Size(192, 24), UseSystemPasswordChar = true, BackColor = GvDarkTheme.Card, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle
            };

            _lblStatus = new Label { Text = "", Location = new Point(24, 274), Size = new Size(396, 24), ForeColor = GvDarkTheme.Red, Font = new Font("Segoe UI", 8.5f) };

            _btnLogin = GvDarkTheme.MakeBtn("Sign In", true);
            _btnLogin.Location = new Point(24, 304);
            _btnLogin.Size = new Size(190, 34);
            _btnLogin.AutoSize = false;
            _btnLogin.Click += OnEmailSignIn;

            var btnCancel = GvDarkTheme.MakeBtn("Cancel", false);
            btnCancel.Location = new Point(230, 304);
            btnCancel.Size = new Size(190, 34);
            btnCancel.AutoSize = false;
            btnCancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };

            AcceptButton = _btnLogin;
            Controls.AddRange(new Control[] { title, sub, _btnBrowser, sep, lblSrv, _txtServer, lblEmail, _txtEmail, lblPass, _txtPass, _lblStatus, _btnLogin, btnCancel });
            FormClosing += delegate { StopListener(); };
        }

        private void StopListener()
        {
            try { if (_cbListener != null) { _cbListener.Stop(); _cbListener = null; } } catch { }
        }

        private void OnEmailSignIn(object sender, EventArgs e)
        {
            string srv = (_txtServer.Text ?? "").Trim().TrimEnd('/');
            string em = (_txtEmail.Text ?? "").Trim();
            string pw = _txtPass.Text ?? "";
            if (string.IsNullOrEmpty(srv) || string.IsNullOrEmpty(em) || string.IsNullOrEmpty(pw))
            {
                _lblStatus.ForeColor = GvDarkTheme.Red;
                _lblStatus.Text = "Enter your server URL, email, and password.";
                return;
            }
            _btnLogin.Enabled = false;
            _lblStatus.ForeColor = GvDarkTheme.Muted;
            _lblStatus.Text = "Signing in...";
            var cli = new GvApiClient(srv, "");
            var resp = cli.Request("POST", "/api/agent/login", new Dictionary<string, object> { { "email", em }, { "password", pw } });
            _btnLogin.Enabled = true;
            if (resp != null && GvJson.Bool(resp, "ok") && !string.IsNullOrEmpty(GvJson.Str(resp, "agent_key")))
            {
                ResultConfig = new GvConfig
                {
                    ServerUrl = string.IsNullOrEmpty(GvJson.Str(resp, "server_url")) ? srv : GvJson.Str(resp, "server_url"),
                    AgentKey = GvJson.Str(resp, "agent_key"),
                    UserName = GvJson.Str(resp, "user_name")
                };
                DialogResult = DialogResult.OK;
                Close();
            }
            else
            {
                _lblStatus.ForeColor = GvDarkTheme.Red;
                string err = resp != null ? GvJson.Str(resp, "error") : "";
                _lblStatus.Text = string.IsNullOrEmpty(err) ? "Unable to reach server or invalid credentials." : err;
            }
        }

        private void OnBrowserSignIn(object sender, EventArgs e)
        {
            StopListener();
            string srv = (_txtServer.Text ?? "").Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(srv)) srv = GvConst.DefaultServerUrl;
            try
            {
                _cbListener = new TcpListener(IPAddress.Loopback, 0);
                _cbListener.Start();
                int port = ((IPEndPoint)_cbListener.LocalEndpoint).Port;
                string expectedState = Guid.NewGuid().ToString("N");
                _lblStatus.ForeColor = GvDarkTheme.Green;
                _lblStatus.Text = "Waiting for browser authorization...";

                var th = new Thread((ThreadStart)delegate
                {
                    try
                    {
                        while (_cbListener != null)
                        {
                            using (var client = _cbListener.AcceptTcpClient())
                            using (var ns = client.GetStream())
                            using (var sr = new StreamReader(ns, Encoding.ASCII))
                            {
                                string reqLine = sr.ReadLine() ?? "";
                                while (!string.IsNullOrEmpty(sr.ReadLine())) { }
                                if (reqLine.StartsWith("GET /callback?", StringComparison.Ordinal))
                                {
                                    string qs = reqLine.Split(' ')[1];
                                    int qIdx = qs.IndexOf('?');
                                    var kv = ParseQuery(qIdx >= 0 ? qs.Substring(qIdx + 1) : "");
                                    string tok = "", st = "", usr = "Player", rsrv = srv;
                                    kv.TryGetValue("token", out tok);
                                    kv.TryGetValue("state", out st);
                                    kv.TryGetValue("user", out usr);
                                    if (kv.ContainsKey("server") && !string.IsNullOrEmpty(kv["server"])) rsrv = kv["server"];
                                    string html = "<html><body style='background:#0b1020;color:#ecf0ff;font-family:Segoe UI,sans-serif;text-align:center;padding:48px'><h2>GameVault Desktop Companion Connected!</h2><p>You can close this tab and return to the app.</p></body></html>";
                                    byte[] hb = Encoding.UTF8.GetBytes(html);
                                    string hdr = "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " + hb.Length + "\r\nConnection: close\r\n\r\n";
                                    byte[] hd = Encoding.ASCII.GetBytes(hdr);
                                    ns.Write(hd, 0, hd.Length);
                                    ns.Write(hb, 0, hb.Length);
                                    ns.Flush();

                                    if (!string.IsNullOrEmpty(tok) && st == expectedState)
                                    {
                                        BeginInvoke((MethodInvoker)delegate
                                        {
                                            ResultConfig = new GvConfig
                                            {
                                                ServerUrl = rsrv.TrimEnd('/'),
                                                AgentKey = tok,
                                                UserName = string.IsNullOrEmpty(usr) ? "Player" : usr
                                            };
                                            DialogResult = DialogResult.OK;
                                            Close();
                                        });
                                        break;
                                    }
                                }
                                else
                                {
                                    byte[] nf = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                    ns.Write(nf, 0, nf.Length);
                                }
                            }
                        }
                    }
                    catch { }
                });
                th.IsBackground = true;
                th.Start();

                string authUrl = string.Format("{0}/authorize-companion?port={1}&state={2}", srv, port, Uri.EscapeDataString(expectedState));
                Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
            }
            catch
            {
                _lblStatus.ForeColor = GvDarkTheme.Red;
                _lblStatus.Text = "Could not start browser authorization. Sign in with email/password below.";
            }
        }

        private static Dictionary<string, string> ParseQuery(string qs)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in qs.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0)
                {
                    dict[Uri.UnescapeDataString(part.Substring(0, eq))] = Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
                }
            }
            return dict;
        }
    }

    public sealed class GvOverlayForm : Form
    {
        private readonly Label _lbl;
        private Point _dragStart;
        private bool _dragging = false;

        public GvOverlayForm(Action openMainAction)
        {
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

            Paint += delegate(object s, PaintEventArgs e)
            {
                using (var p = new Pen(GvDarkTheme.Accent, 1.5f)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
            };
            _lbl.MouseDown += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _dragging = true; _dragStart = e.Location; } };
            _lbl.MouseMove += delegate(object s, MouseEventArgs e) { if (_dragging) { Left += e.X - _dragStart.X; Top += e.Y - _dragStart.Y; } };
            _lbl.MouseUp += delegate { _dragging = false; };
            _lbl.DoubleClick += delegate { if (openMainAction != null) openMainAction(); };

            var ctx = new ContextMenuStrip();
            ctx.Items.Add("Open Desktop Companion", null, delegate { if (openMainAction != null) openMainAction(); });
            ctx.Items.Add("Hide Mini Overlay", null, delegate { Hide(); });
            ContextMenuStrip = ctx;
        }

        public void UpdateText(string txt, bool playing)
        {
            if (_lbl.Text != txt) _lbl.Text = txt;
            Color c = playing ? GvDarkTheme.Green : GvDarkTheme.Text;
            if (_lbl.ForeColor != c) _lbl.ForeColor = c;
        }
    }

    internal static class GvModal
    {
        public static Form CreateDialog(string title, int width, int height)
        {
            return new Form
            {
                Text = title,
                Size = new Size(width, height),
                MinimumSize = new Size(width, height),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = GvDarkTheme.Bg,
                ForeColor = GvDarkTheme.Text,
                Font = new Font("Segoe UI", 9f)
            };
        }

        public static TextBox AddTextRow(Control host, ref int y, string label, string value, bool password = false)
        {
            host.Controls.Add(new Label { Left = 16, Top = y, Width = host.Width - 36, Height = 18, Text = label, ForeColor = GvDarkTheme.Muted, Font = new Font("Segoe UI", 8.5f, FontStyle.Bold) });
            y += 20;
            var tb = new TextBox
            {
                Left = 16, Top = y, Width = host.Width - 36, Height = 26,
                BackColor = GvDarkTheme.Card2, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle,
                Text = value ?? "", UseSystemPasswordChar = password
            };
            host.Controls.Add(tb);
            y += 34;
            return tb;
        }

        public static ComboBox AddComboRow(Control host, ref int y, string label, IEnumerable<string> items, string selected)
        {
            host.Controls.Add(new Label { Left = 16, Top = y, Width = host.Width - 36, Height = 18, Text = label, ForeColor = GvDarkTheme.Muted, Font = new Font("Segoe UI", 8.5f, FontStyle.Bold) });
            y += 20;
            var cb = new ComboBox
            {
                Left = 16, Top = y, Width = host.Width - 36,
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = GvDarkTheme.Card2, ForeColor = Color.White, FlatStyle = FlatStyle.Flat
            };
            foreach (var it in items) cb.Items.Add(it);
            if (!string.IsNullOrEmpty(selected))
            {
                int idx = cb.Items.IndexOf(selected);
                if (idx >= 0) cb.SelectedIndex = idx;
            }
            if (cb.SelectedIndex < 0 && cb.Items.Count > 0) cb.SelectedIndex = 0;
            host.Controls.Add(cb);
            y += 34;
            return cb;
        }
    }

    internal sealed class GvCompanionForm : Form
    {
        private readonly GvUiBridge _bridge;
        private readonly Action _toggleOverlay;
        private readonly Action _openWeb;

        private Label _lblHeaderMeta, _lblCloudBadge;
        private ComboBox _cboRig;
        private bool _suppressRigEvent = false;

        // Dashboard controls
        private Label _dashTotal, _dashCompRate, _dashAvgRat, _dashHours, _dashLongest, _dashBreakdown;
        private DataGridView _dgDashGenres, _dgDashTop;

        // Live Monitor controls
        private Label _lblBanner, _lblGameTitle, _lblGameSub;
        private Label _kpiFps, _kpiCpu, _kpiGpu, _kpiVram, _kpiTime;
        private Label _lblSpecs, _lblReadiness;
        private DataGridView _dgLiveStats;

        // Library controls
        private TextBox _txtLibSearch;
        private ComboBox _cboLibStatus, _cboLibPlat;
        private DataGridView _dgLibrary, _dgInstalled;
        private readonly List<Dictionary<string, object>> _libItems = new List<Dictionary<string, object>>();

        // Sessions & Perf controls
        private DataGridView _dgSessions, _dgPerf;
        private readonly List<Dictionary<string, object>> _sessItems = new List<Dictionary<string, object>>();

        // Stats & Watchers controls
        private Label _lblIdentities;
        private DataGridView _dgStats, _dgWatchers;
        private readonly List<Dictionary<string, object>> _statItems = new List<Dictionary<string, object>>();
        private readonly List<Dictionary<string, object>> _watcherItems = new List<Dictionary<string, object>>();

        // Catalog controls
        private ComboBox _cboCatTab;
        private TextBox _txtCatSearch;
        private DataGridView _dgCatalog;
        private readonly List<Dictionary<string, object>> _catItems = new List<Dictionary<string, object>>();

        // Friends & Peers controls
        private TextBox _txtFriendSearch;
        private DataGridView _dgFriends, _dgPeers;
        private readonly List<Dictionary<string, object>> _friendItems = new List<Dictionary<string, object>>();
        private readonly List<Dictionary<string, object>> _peerItems = new List<Dictionary<string, object>>();

        // Account & PCs controls
        private Label _lblProfileSummary, _lblSyncDetails;
        private Button _btnBuyFounder;
        private DataGridView _dgRigs, _dgIdentities, _dgRules, _dgLogins;
        private readonly List<Dictionary<string, object>> _rigItems = new List<Dictionary<string, object>>();
        private readonly List<Dictionary<string, object>> _identityItems = new List<Dictionary<string, object>>();
        private readonly List<Dictionary<string, object>> _ruleItems = new List<Dictionary<string, object>>();

        // Admin controls
        private TabControl _tabs;
        private TabPage _tAdmin;
        private FlowLayoutPanel _tabStrip;
        private readonly Dictionary<TabPage, Button> _tabButtons = new Dictionary<TabPage, Button>();
        private Label _badgeAdmin, _badgeFounder;
        private TextBox _txtAdminSearch;
        private Label _lblAdminBilling;
        private DataGridView _dgAdminUsers;
        private readonly List<Dictionary<string, object>> _adminUserItems = new List<Dictionary<string, object>>();
        private bool _isAdmin = false;
        private bool _hasFounderPass = false;

        private DateTime _pendingRigUntil = DateTime.MinValue;
        private string _pendingRigTarget = null;

        public GvCompanionForm(GvUiBridge bridge, Icon appIcon, Action toggleOverlay, Action openWeb)
        {
            _bridge = bridge;
            _toggleOverlay = toggleOverlay;
            _openWeb = openWeb;

            Text = "GameVault Desktop Companion";
            Icon = appIcon;
            Size = new Size(1120, 740);
            MinimumSize = new Size(880, 580);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = GvDarkTheme.Bg;
            ForeColor = GvDarkTheme.Text;
            BuildLayout();
        }

        private Panel MakeCardPanel(int pad)
        {
            var p = new Panel();
            p.BackColor = GvDarkTheme.Card;
            p.Padding = new Padding(pad < 10 ? 10 : pad);
            p.Resize += delegate
            {
                if (p.Width > 16 && p.Height > 16)
                {
                    using (var gp = GvDarkTheme.RoundedRect(new Rectangle(0, 0, p.Width, p.Height), 8))
                        p.Region = new Region(gp);
                }
            };
            p.Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var gp = GvDarkTheme.RoundedRect(new Rectangle(0, 0, p.Width - 1, p.Height - 1), 8))
                using (var pen = new Pen(GvDarkTheme.Line, 1f))
                    e.Graphics.DrawPath(pen, gp);
            };
            return p;
        }

        private void AddTabPill(TabPage page)
        {
            if (_tabStrip == null || _tabButtons.ContainsKey(page)) return;
            var btn = GvDarkTheme.MakeBtn(page.Text, _tabs.SelectedTab == page);
            btn.Margin = new Padding(0, 0, 6, 0);
            btn.Click += delegate
            {
                _tabs.SelectedTab = page;
                RefreshTabPills();
            };
            _tabButtons[page] = btn;
            _tabStrip.Controls.Add(btn);
        }

        private void RefreshTabPills()
        {
            foreach (var kv in _tabButtons)
            {
                bool on = (_tabs.SelectedTab == kv.Key);
                kv.Value.Visible = _tabs.TabPages.Contains(kv.Key);
                kv.Value.Tag = on;
                kv.Value.BackColor = on ? GvDarkTheme.Accent : GvDarkTheme.Card2;
                kv.Value.FlatAppearance.BorderColor = on ? GvDarkTheme.Accent : GvDarkTheme.Line;
                kv.Value.Invalidate();
            }
        }

        private void MakeKpi(TableLayoutPanel host, int col, string caption, out Label valLbl, int totalCols = 5)
        {
            var p = MakeCardPanel(14);
            p.Dock = DockStyle.Fill;
            p.Margin = new Padding(0, 0, col < (totalCols - 1) ? 10 : 0, 0);
            valLbl = new Label { Dock = DockStyle.Top, Height = 34, Font = new Font("Segoe UI", 16f, FontStyle.Bold), ForeColor = col == 0 ? GvDarkTheme.Accent : Color.White, Text = "-" };
            var lbl = new Label { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 8.5f), ForeColor = GvDarkTheme.Muted, Text = caption, TextAlign = ContentAlignment.BottomLeft };
            p.Controls.Add(lbl);
            p.Controls.Add(valLbl);
            host.Controls.Add(p, col, 0);
        }

        private bool ApiAction(string method, string path, object body, string okMsg)
        {
            if (_bridge.Api == null)
            {
                MessageBox.Show(this, "API client is not initialized yet.", "GameVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            Cursor = Cursors.WaitCursor;
            try
            {
                var res = _bridge.Api.Request(method, path, body);
                if (res == null || !GvJson.Bool(res, "ok"))
                {
                    string err = res != null ? GvJson.Str(res, "error") : (string.IsNullOrEmpty(_bridge.Api.LastError) ? "Request failed (server unreachable)." : _bridge.Api.LastError);
                    if (string.IsNullOrEmpty(err)) err = "Operation failed.";
                    MessageBox.Show(this, err, "GameVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return false;
                }
                _bridge.RequestRefresh();
                if (!string.IsNullOrEmpty(okMsg))
                {
                    MessageBox.Show(this, okMsg, "GameVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return true;
            }
            finally { Cursor = Cursors.Default; }
        }

        private int SelectedIndex(DataGridView g, int count)
        {
            if (g.SelectedRows.Count == 0) return -1;
            int idx = g.SelectedRows[0].Index;
            return (idx >= 0 && idx < count) ? idx : -1;
        }

        private void BuildLayout()
        {
            var topBar = new Panel { Dock = DockStyle.Top, Height = 86, BackColor = GvDarkTheme.Card, Padding = new Padding(14, 10, 14, 10) };

            var row1 = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 32, WrapContents = false };
            var row1 = new Panel { Dock = DockStyle.Top, Height = 32 };
            var row1Left = new FlowLayoutPanel { Dock = DockStyle.Left, AutoSize = true, WrapContents = false };
            var titleLbl = new Label { Text = "GameVault Desktop Companion", AutoSize = true, Font = new Font("Segoe UI", 12.5f, FontStyle.Bold), ForeColor = Color.White, Margin = new Padding(0, 2, 12, 0) };
            _lblCloudBadge = new Label { Text = "[SYNC] Cloud Syncing", AutoSize = true, Font = new Font("Segoe UI", 9f, FontStyle.Bold), ForeColor = GvDarkTheme.Green, Margin = new Padding(0, 5, 14, 0) };
            row1Left.Controls.AddRange(new Control[] { titleLbl, _lblCloudBadge });

            var row1Right = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false };
            _badgeAdmin = GvDarkTheme.MakeBadge("ADMIN", Color.Orange, Color.Black);
            _badgeFounder = GvDarkTheme.MakeBadge("FOUNDER", GvDarkTheme.Accent, Color.White);
            _lblHeaderMeta = new Label { AutoSize = true, Font = new Font("Segoe UI", 8.5f), ForeColor = GvDarkTheme.Muted, Margin = new Padding(0, 6, 0, 0) };
            row1.Controls.AddRange(new Control[] { titleLbl, _lblCloudBadge, _badgeAdmin, _badgeFounder, _lblHeaderMeta });
            row1Right.Controls.AddRange(new Control[] { _badgeAdmin, _badgeFounder, _lblHeaderMeta });
            row1.Controls.AddRange(new Control[] { row1Right, row1Left });

            var row2 = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 34, WrapContents = false };
            var swLbl = new Label { Text = "Tracked PC:", AutoSize = true, ForeColor = GvDarkTheme.Muted, Font = new Font("Segoe UI", 9f, FontStyle.Bold), Margin = new Padding(0, 6, 6, 0) };
            _cboRig = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, Width = 220, BackColor = GvDarkTheme.Bg, ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 3, 10, 0)
            };
            _cboRig.Items.Add("Auto (Active / Latest PC)");
            _cboRig.SelectedIndex = 0;
            _cboRig.SelectedIndexChanged += delegate
            {
                if (_suppressRigEvent || _cboRig.SelectedItem == null) return;
                string sel = _cboRig.SelectedItem.ToString();
                _pendingRigTarget = sel;
                _pendingRigUntil = DateTime.UtcNow.AddSeconds(4);
                _bridge.RequestSwitchRig(sel.StartsWith("Auto") ? "auto" : sel);
            };

            var btnOverlay = GvDarkTheme.MakeBtn("Mini FPS Overlay", true);
            btnOverlay.Click += delegate { if (_toggleOverlay != null) _toggleOverlay(); };
            var btnScan = GvDarkTheme.MakeBtn("Scan Games", false);
            btnScan.Click += delegate { _bridge.RequestScan(); };
            var btnRefresh = GvDarkTheme.MakeBtn("Sync Now", false);
            btnRefresh.Click += delegate { _bridge.RequestRefresh(); };
            var btnWeb = GvDarkTheme.MakeBtn("Open Web App", false);
            btnWeb.Click += delegate { if (_openWeb != null) _openWeb(); };
            var btnUpdate = GvDarkTheme.MakeBtn("Check Updates", false);
            btnUpdate.Click += delegate { CheckForUpdatesFromSite(); };
            var btnAccount = GvDarkTheme.MakeBtn("Switch Account", false);
            btnAccount.Click += delegate { _bridge.RequestSwitchAccount(); };

            row2.Controls.AddRange(new Control[] { swLbl, _cboRig, btnOverlay, btnScan, btnRefresh, btnWeb, btnUpdate, btnAccount });
            topBar.Controls.Add(row1);
            topBar.Controls.Add(row2);

            _tabs = new TabControl
            {
                Dock = DockStyle.Fill,
                Appearance = TabAppearance.FlatButtons,
                ItemSize = new Size(0, 1),
                SizeMode = TabSizeMode.Fixed,
                BackColor = GvDarkTheme.Bg
            };
            _tabStrip = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 46,
                BackColor = GvDarkTheme.Card2,
                Padding = new Padding(12, 8, 12, 6),
                WrapContents = false,
                AutoScroll = true
            };
            _tabStrip.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var pen = new Pen(GvDarkTheme.Line))
                    e.Graphics.DrawLine(pen, 0, _tabStrip.Height - 1, _tabStrip.Width, _tabStrip.Height - 1);
            };

            // 1. Dashboard Tab
            var tDash = new TabPage("Dashboard") { BackColor = GvDarkTheme.Bg, Padding = new Padding(12) };
            var dashKpis = new TableLayoutPanel { Dock = DockStyle.Top, Height = 92, ColumnCount = 5, RowCount = 1, Padding = new Padding(0, 0, 0, 8) };
            for (int i = 0; i < 5; i++) dashKpis.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20f));
            MakeKpi(dashKpis, 0, "Total Titles", out _dashTotal);
            MakeKpi(dashKpis, 1, "Completion Rate", out _dashCompRate);
            MakeKpi(dashKpis, 2, "Avg Rating (1-10)", out _dashAvgRat);
            MakeKpi(dashKpis, 3, "Total Hours Played", out _dashHours);
            MakeKpi(dashKpis, 4, "Longest Played", out _dashLongest);

            var dashStatusCard = MakeCardPanel(10); dashStatusCard.Dock = DockStyle.Top; dashStatusCard.Height = 46;
            _dashBreakdown = new Label { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), ForeColor = GvDarkTheme.Muted, Text = "Loading library breakdown..." };
            dashStatusCard.Controls.Add(_dashBreakdown);

            var dashSplit = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(0, 10, 0, 0) };
            dashSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45f));
            dashSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55f));
            var genreCard = MakeCardPanel(10); genreCard.Dock = DockStyle.Fill; genreCard.Margin = new Padding(0, 0, 8, 0);
            genreCard.Controls.Add(new Label { Dock = DockStyle.Top, Height = 24, Font = new Font("Segoe UI", 10f, FontStyle.Bold), ForeColor = Color.White, Text = "Playtime by Primary Genre" });
            _dgDashGenres = GvDarkTheme.MakeGrid(new string[] { "Genre", "Titles", "Hours" }, new int[] { 50, 22, 28 });
            genreCard.Controls.Add(_dgDashGenres);
            _dgDashGenres.BringToFront();

            var topCard = MakeCardPanel(10); topCard.Dock = DockStyle.Fill;
            topCard.Controls.Add(new Label { Dock = DockStyle.Top, Height = 24, Font = new Font("Segoe UI", 10f, FontStyle.Bold), ForeColor = Color.White, Text = "Most Played Games" });
            _dgDashTop = GvDarkTheme.MakeGrid(new string[] { "Title", "Status", "Hours", "Done" }, new int[] { 46, 20, 17, 17 });
            topCard.Controls.Add(_dgDashTop);
            _dgDashTop.BringToFront();
            dashSplit.Controls.Add(genreCard, 0, 0);
            dashSplit.Controls.Add(topCard, 1, 0);
            tDash.Controls.AddRange(new Control[] { dashSplit, dashStatusCard, dashKpis });
            tDash.Controls.AddRange(new Control[] { dashSplit, dashKpis });

            // 2. Live Monitor Tab
            var tLive = new TabPage("Live Monitor") { BackColor = GvDarkTheme.Bg, Padding = new Padding(12) };
            var liveBannerCard = MakeCardPanel(14); liveBannerCard.Dock = DockStyle.Top; liveBannerCard.Height = 104;
            _lblBanner = new Label { Dock = DockStyle.Top, Height = 20, Font = new Font("Segoe UI", 9f, FontStyle.Bold), ForeColor = GvDarkTheme.Green };
            _lblGameTitle = new Label { Dock = DockStyle.Top, Height = 32, Font = new Font("Segoe UI", 16f, FontStyle.Bold), ForeColor = Color.White };
            _lblGameSub = new Label { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9f), ForeColor = GvDarkTheme.Muted };
            liveBannerCard.Controls.AddRange(new Control[] { _lblGameSub, _lblGameTitle, _lblBanner });

            var kpiRow = new TableLayoutPanel { Dock = DockStyle.Top, Height = 96, ColumnCount = 5, RowCount = 1, Padding = new Padding(0, 10, 0, 0) };
            for (int i = 0; i < 5; i++) kpiRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20f));
            MakeKpi(kpiRow, 0, "Live / Avg FPS", out _kpiFps);
            MakeKpi(kpiRow, 1, "Live / Avg CPU", out _kpiCpu);
            MakeKpi(kpiRow, 2, "Live / Avg GPU", out _kpiGpu);
            MakeKpi(kpiRow, 3, "Peak VRAM", out _kpiVram);
            MakeKpi(kpiRow, 4, "Elapsed | Status", out _kpiTime);

            var midSplit = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(0, 10, 0, 0) };
            midSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46f));
            midSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54f));
            var specsCard = MakeCardPanel(12); specsCard.Dock = DockStyle.Fill; specsCard.Margin = new Padding(0, 0, 8, 0);
            var specsTitle = new Label { Dock = DockStyle.Top, Height = 24, Font = new Font("Segoe UI", 10f, FontStyle.Bold), ForeColor = Color.White, Text = "Tracked PC Hardware & Readiness" };
            _lblSpecs = new Label { Dock = DockStyle.Top, Height = 140, Font = new Font("Segoe UI", 9f), ForeColor = GvDarkTheme.Text };
            _lblReadiness = new Label { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9f), ForeColor = GvDarkTheme.Green };
            specsCard.Controls.AddRange(new Control[] { _lblReadiness, _lblSpecs, specsTitle });
            var liveStatCard = MakeCardPanel(10); liveStatCard.Dock = DockStyle.Fill;
            var lsTitle = new Label { Dock = DockStyle.Top, Height = 24, Font = new Font("Segoe UI", 10f, FontStyle.Bold), ForeColor = Color.White, Text = "Live Telemetry & In-Game Stats" };
            _dgLiveStats = GvDarkTheme.MakeGrid(new string[] { "Stat", "Value", "Unit", "Category" }, new int[] { 35, 30, 15, 20 });
            liveStatCard.Controls.AddRange(new Control[] { _dgLiveStats, lsTitle });
            midSplit.Controls.Add(specsCard, 0, 0);
            midSplit.Controls.Add(liveStatCard, 1, 0);
            tLive.Controls.AddRange(new Control[] { midSplit, kpiRow, liveBannerCard });

            // 3. Library & Games Tab
            var tLib = new TabPage("Library & Games") { BackColor = GvDarkTheme.Bg, Padding = new Padding(10) };
            var libBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, BackColor = GvDarkTheme.Card, Padding = new Padding(6, 4, 6, 4) };
            _txtLibSearch = new TextBox { Width = 170, BackColor = GvDarkTheme.Bg, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 4, 8, 0) };
            _txtLibSearch.TextChanged += delegate { RefreshFilteredLibrary(); };
            _cboLibStatus = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 115, BackColor = GvDarkTheme.Bg, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 3, 8, 0) };
            _cboLibStatus.Items.AddRange(new object[] { "All Statuses", "Playing", "Backlog", "Completed", "Dropped", "Unfinished" });
            _cboLibStatus.SelectedIndex = 0;
            _cboLibStatus.SelectedIndexChanged += delegate { RefreshFilteredLibrary(); };
            _cboLibPlat = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 125, BackColor = GvDarkTheme.Bg, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 3, 12, 0) };
            _cboLibPlat.Items.Add("All Platforms");
            _cboLibPlat.SelectedIndex = 0;
            _cboLibPlat.SelectedIndexChanged += delegate { RefreshFilteredLibrary(); };
            var btnLibAdd = GvDarkTheme.MakeBtn("+ Add to Library", true);
            btnLibAdd.Click += delegate { ShowAddLibraryDialog(); };
            var btnLibEdit = GvDarkTheme.MakeBtn("Edit Status/Rating", false);
            btnLibEdit.Click += delegate { ShowEditLibraryDialog(); };
            var btnLibDetail = GvDarkTheme.MakeBtn("Entry Details", false);
            btnLibDetail.Click += delegate { ShowLibraryDetailDialog(); };
            var btnLibDel = GvDarkTheme.MakeBtn("Remove", false);
            btnLibDel.Click += delegate { DeleteSelectedLibrary(); };
            libBar.Controls.AddRange(new Control[] {
                new Label { Text = "Filter:", AutoSize = true, ForeColor = GvDarkTheme.Muted, Margin = new Padding(0, 7, 4, 0) },
                _txtLibSearch, _cboLibStatus, _cboLibPlat, btnLibAdd, btnLibEdit, btnLibDetail, btnLibDel
            });

            var libSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 270 };
            var libCard = MakeCardPanel(8); libCard.Dock = DockStyle.Fill;
            var libHead = new Label { Dock = DockStyle.Top, Height = 22, ForeColor = Color.White, Text = "Your GameVault Cloud Library (double-click for details)" };
            _dgLibrary = GvDarkTheme.MakeGrid(new string[] { "Title", "Status", "Hours", "Done", "Store", "Platform", "Rating" }, new int[] { 30, 13, 10, 10, 14, 13, 10 });
            _dgLibrary.DoubleClick += delegate { ShowLibraryDetailDialog(); };
            libCard.Controls.AddRange(new Control[] { _dgLibrary, libHead });
            var instCard = MakeCardPanel(8); instCard.Dock = DockStyle.Fill;
            var instHead = new Label { Dock = DockStyle.Top, Height = 22, ForeColor = Color.White, Text = "Installed PC Games Detected" };
            _dgInstalled = GvDarkTheme.MakeGrid(new string[] { "Title", "Store", "Developer", "Executable", "Version" }, new int[] { 30, 15, 20, 20, 15 });
            instCard.Controls.AddRange(new Control[] { _dgInstalled, instHead });
            libSplit.Panel1.Controls.Add(libCard);
            libSplit.Panel2.Controls.Add(instCard);
            tLib.Controls.AddRange(new Control[] { libSplit, libBar });

            // 4. Sessions & Performance Tab
            var tSess = new TabPage("Sessions & Perf") { BackColor = GvDarkTheme.Bg, Padding = new Padding(10) };
            var sessBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, BackColor = GvDarkTheme.Card, Padding = new Padding(6, 4, 6, 4) };
            var btnSessAdd = GvDarkTheme.MakeBtn("+ Log Manual Session", true);
            btnSessAdd.Click += delegate { ShowLogSessionDialog(); };
            var btnSessDel = GvDarkTheme.MakeBtn("Delete Selected Session", false);
            btnSessDel.Click += delegate { DeleteSelectedSession(); };
            sessBar.Controls.AddRange(new Control[] { btnSessAdd, btnSessDel });

            var sessSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 260 };
            var sessCard = MakeCardPanel(8); sessCard.Dock = DockStyle.Fill;
            var sessHead = new Label { Dock = DockStyle.Top, Height = 22, ForeColor = Color.White, Text = "Recent Play Sessions" };
            _dgSessions = GvDarkTheme.MakeGrid(new string[] { "Game", "Started", "Min", "Avg FPS", "CPU %", "GPU %", "VRAM MB", "Preset", "PC / Rig", "Player" }, new int[] { 20, 13, 7, 9, 8, 8, 9, 9, 10, 7 });
            sessCard.Controls.AddRange(new Control[] { _dgSessions, sessHead });
            var perfCard = MakeCardPanel(8); perfCard.Dock = DockStyle.Fill;
            var perfHead = new Label { Dock = DockStyle.Top, Height = 22, ForeColor = Color.White, Text = "Per-Rig Performance & Bottleneck Analysis (F6)" };
            _dgPerf = GvDarkTheme.MakeGrid(new string[] { "PC / Rig", "Game", "Sessions", "Avg FPS", "CPU %", "GPU %", "Peak VRAM", "Bottleneck Verdict" }, new int[] { 15, 23, 8, 10, 9, 9, 11, 15 });
            perfCard.Controls.AddRange(new Control[] { _dgPerf, perfHead });
            sessSplit.Panel1.Controls.Add(sessCard);
            sessSplit.Panel2.Controls.Add(perfCard);
            tSess.Controls.AddRange(new Control[] { sessSplit, sessBar });

            // 5. Player Stats & Watchers Tab
            var tStats = new TabPage("Player Stats") { BackColor = GvDarkTheme.Bg, Padding = new Padding(10) };
            var statBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, BackColor = GvDarkTheme.Card, Padding = new Padding(6, 4, 6, 4) };
            var btnStatAdd = GvDarkTheme.MakeBtn("+ Add Stat", true);
            btnStatAdd.Click += delegate { ShowAddStatDialog(); };
            var btnStatLookup = GvDarkTheme.MakeBtn("Online API Lookup", false);
            btnStatLookup.Click += delegate { ShowOnlineLookupDialog(); };
            var btnStatDel = GvDarkTheme.MakeBtn("Delete Stat", false);
            btnStatDel.Click += delegate { DeleteSelectedStat(); };
            var btnWatchAdd = GvDarkTheme.MakeBtn("+ Add Auto-Watcher", false);
            btnWatchAdd.Click += delegate { ShowAddWatcherDialog(); };
            var btnWatchDel = GvDarkTheme.MakeBtn("Delete Watcher", false);
            btnWatchDel.Click += delegate { DeleteSelectedWatcher(); };
            statBar.Controls.AddRange(new Control[] { btnStatAdd, btnStatLookup, btnStatDel, btnWatchAdd, btnWatchDel });

            _lblIdentities = new Label { Dock = DockStyle.Top, Height = 26, ForeColor = GvDarkTheme.Muted, Font = new Font("Segoe UI", 8.5f), Padding = new Padding(2, 4, 0, 0) };
            var statSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 280 };
            var stCard = MakeCardPanel(8); stCard.Dock = DockStyle.Fill;
            _dgStats = GvDarkTheme.MakeGrid(new string[] { "Game", "Player", "Category", "Stat", "Value", "Unit", "Source" }, new int[] { 20, 14, 12, 22, 14, 8, 10 });
            stCard.Controls.Add(_dgStats);
            var wtCard = MakeCardPanel(8); wtCard.Dock = DockStyle.Fill;
            var wtHead = new Label { Dock = DockStyle.Top, Height = 22, ForeColor = Color.White, Text = "Automated Stat Watchers (Save / Registry / HTTP)" };
            _dgWatchers = GvDarkTheme.MakeGrid(new string[] { "Game", "Stat Label", "Type", "Target", "Extractor", "Category" }, new int[] { 16, 18, 12, 24, 18, 12 });
            wtCard.Controls.AddRange(new Control[] { _dgWatchers, wtHead });
            statSplit.Panel1.Controls.Add(stCard);
            statSplit.Panel2.Controls.Add(wtCard);
            tStats.Controls.AddRange(new Control[] { statSplit, _lblIdentities, statBar });

            // 6. Catalog Tab
            var tCat = new TabPage("Catalog") { BackColor = GvDarkTheme.Bg, Padding = new Padding(10) };
            var catBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, BackColor = GvDarkTheme.Card, Padding = new Padding(6, 4, 6, 4) };
            _cboCatTab = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 135, BackColor = GvDarkTheme.Bg, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 3, 8, 0) };
            _cboCatTab.Items.AddRange(new object[] { "Games", "Developers", "Genres", "Platforms" });
            _cboCatTab.SelectedIndex = 0;
            _cboCatTab.SelectedIndexChanged += delegate { RefreshCatalogGrid(); };
            _txtCatSearch = new TextBox { Width = 180, BackColor = GvDarkTheme.Bg, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 4, 8, 0) };
            _txtCatSearch.TextChanged += delegate { RefreshCatalogGrid(); };
            var btnCatAdd = GvDarkTheme.MakeBtn("+ Add Item", true);
            btnCatAdd.Click += delegate { ShowAddCatalogDialog(); };
            var btnCatDel = GvDarkTheme.MakeBtn("Delete Selected", false);
            btnCatDel.Click += delegate { DeleteSelectedCatalog(); };
            catBar.Controls.AddRange(new Control[] {
                new Label { Text = "Section:", AutoSize = true, ForeColor = GvDarkTheme.Muted, Margin = new Padding(0, 7, 4, 0) },
                _cboCatTab,
                new Label { Text = "Search:", AutoSize = true, ForeColor = GvDarkTheme.Muted, Margin = new Padding(4, 7, 4, 0) },
                _txtCatSearch, btnCatAdd, btnCatDel
            });
            var catCard = MakeCardPanel(8); catCard.Dock = DockStyle.Fill;
            _dgCatalog = GvDarkTheme.MakeGrid(new string[] { "Title", "Type", "Developer", "Year", "Est. Hours", "Genres", "Owners" }, new int[] { 25, 9, 18, 8, 10, 20, 10 });
            catCard.Controls.Add(_dgCatalog);
            tCat.Controls.AddRange(new Control[] { catCard, catBar });

            // 7. Friends & Peers Tab
            var tFriends = new TabPage("Friends & Peers") { BackColor = GvDarkTheme.Bg, Padding = new Padding(10) };
            var frBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, BackColor = GvDarkTheme.Card, Padding = new Padding(6, 4, 6, 4) };
            _txtFriendSearch = new TextBox { Width = 160, BackColor = GvDarkTheme.Bg, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 4, 8, 0) };
            _txtFriendSearch.TextChanged += delegate { RefreshFriendsAndPeersGrids(); };
            var btnFrSearch = GvDarkTheme.MakeBtn("Search Accounts", true);
            btnFrSearch.Click += delegate { ShowSearchAccountsDialog(); };
            var btnFrAdd = GvDarkTheme.MakeBtn("+ Add Friend", false);
            btnFrAdd.Click += delegate { ShowAddFriendDialog(); };
            var btnFrView = GvDarkTheme.MakeBtn("View Profile / Accept", false);
            btnFrView.Click += delegate { ViewOrAcceptFriend(); };
            var btnFrDel = GvDarkTheme.MakeBtn("Remove Friend", false);
            btnFrDel.Click += delegate { RemoveSelectedFriend(); };
            var btnPeerAdd = GvDarkTheme.MakeBtn("+ Tag Teammate", false);
            btnPeerAdd.Click += delegate { ShowAddPeerDialog(); };
            var btnPeerDel = GvDarkTheme.MakeBtn("Remove Peer", false);
            btnPeerDel.Click += delegate { DeleteSelectedPeer(); };
            frBar.Controls.AddRange(new Control[] {
                new Label { Text = "Filter:", AutoSize = true, ForeColor = GvDarkTheme.Muted, Margin = new Padding(0, 7, 4, 0) },
                _txtFriendSearch, btnFrSearch, btnFrAdd, btnFrView, btnFrDel, btnPeerAdd, btnPeerDel
            });

            var frSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 240 };
            var frCard = MakeCardPanel(8); frCard.Dock = DockStyle.Fill;
            var frHead = new Label { Dock = DockStyle.Top, Height = 22, ForeColor = Color.White, Text = "Friends List & Requests" };
            _dgFriends = GvDarkTheme.MakeGrid(new string[] { "Friend", "Status", "Handles", "Games", "Total Hours" }, new int[] { 24, 16, 28, 14, 18 });
            frCard.Controls.AddRange(new Control[] { _dgFriends, frHead });
            var peerCard = MakeCardPanel(8); peerCard.Dock = DockStyle.Fill;
            var peerHead = new Label { Dock = DockStyle.Top, Height = 22, ForeColor = Color.White, Text = "Detected Multiplayer Teammates (SESSION_PEER)" };
            _dgPeers = GvDarkTheme.MakeGrid(new string[] { "Teammate", "Game", "Store", "Source", "Matched User" }, new int[] { 22, 24, 14, 16, 24 });
            peerCard.Controls.AddRange(new Control[] { _dgPeers, peerHead });
            frSplit.Panel1.Controls.Add(frCard);
            frSplit.Panel2.Controls.Add(peerCard);
            tFriends.Controls.AddRange(new Control[] { frSplit, frBar });

            // 8. Account & PCs Tab
            var tRigs = new TabPage("Account & PCs") { BackColor = GvDarkTheme.Bg, Padding = new Padding(10) };
            var acctTop = new TableLayoutPanel { Dock = DockStyle.Top, Height = 92, ColumnCount = 2, RowCount = 1 };
            acctTop.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44f));
            acctTop.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56f));

            var profCard = MakeCardPanel(10); profCard.Dock = DockStyle.Fill; profCard.Margin = new Padding(0, 0, 8, 0);
            _lblProfileSummary = new Label { Dock = DockStyle.Top, Height = 34, ForeColor = GvDarkTheme.Text, Font = new Font("Segoe UI", 9f) };
            var profBtns = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 34, WrapContents = false };
            var btnEditProf = GvDarkTheme.MakeBtn("Edit Profile", true);
            btnEditProf.Click += delegate { ShowEditProfileDialog(); };
            var btnPass = GvDarkTheme.MakeBtn("Change Password", false);
            btnPass.Click += delegate { ShowChangePasswordDialog(); };
            _btnBuyFounder = GvDarkTheme.MakeBtn("Buy Founder's Pass", true);
            _btnBuyFounder.Click += delegate { BuyFounderPassInBrowser(); };
            profBtns.Controls.AddRange(new Control[] { btnEditProf, btnPass, _btnBuyFounder });
            profCard.Controls.AddRange(new Control[] { profBtns, _lblProfileSummary });

            var syncTop = MakeCardPanel(10); syncTop.Dock = DockStyle.Fill;
            _lblSyncDetails = new Label { Dock = DockStyle.Fill, ForeColor = GvDarkTheme.Text, Font = new Font("Segoe UI", 8.5f) };
            var syncBtns = new FlowLayoutPanel { Dock = DockStyle.Right, Width = 205, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            var btnRepair = GvDarkTheme.MakeBtn("Enable Windows Auto-Start", true);
            btnRepair.Click += delegate { _bridge.RequestRepairStartup(); };
            var btnSyncUpdate = GvDarkTheme.MakeBtn("Grab Site Update Now", false);
            btnSyncUpdate.Click += delegate { CheckForUpdatesFromSite(); };
            var btnSiteDl = GvDarkTheme.MakeBtn("Download Updates on Site", false);
            btnSiteDl.Click += delegate { OpenUpdatesPage(); };
            syncBtns.Controls.AddRange(new Control[] { btnRepair, btnSyncUpdate, btnSiteDl });
            syncTop.Controls.AddRange(new Control[] { _lblSyncDetails, syncBtns });

            acctTop.Controls.Add(profCard, 0, 0);
            acctTop.Controls.Add(syncTop, 1, 0);

            var subAcctTabs = new TabControl { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9f, FontStyle.Bold), Padding = new Point(8, 4) };
            var stRigs = new TabPage("Hardware Rigs") { BackColor = GvDarkTheme.Bg, Padding = new Padding(8) };
            var rigBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, BackColor = GvDarkTheme.Card, Padding = new Padding(4) };
            var btnRigAdd = GvDarkTheme.MakeBtn("+ Add Rig", true);
            btnRigAdd.Click += delegate { ShowRigDialog(false); };
            var btnRigEdit = GvDarkTheme.MakeBtn("Edit Rig", false);
            btnRigEdit.Click += delegate { ShowRigDialog(true); };
            var btnRigDel = GvDarkTheme.MakeBtn("Delete Rig", false);
            btnRigDel.Click += delegate { DeleteSelectedRig(); };
            rigBar.Controls.AddRange(new Control[] { btnRigAdd, btnRigEdit, btnRigDel });
            _dgRigs = GvDarkTheme.MakeGrid(new string[] { "PC / Rig Name", "CPU", "GPU", "RAM", "Resolutions", "Sessions", "Status" }, new int[] { 18, 22, 22, 7, 13, 8, 10 });
            stRigs.Controls.AddRange(new Control[] { _dgRigs, rigBar });

            var stIds = new TabPage("Player Identities") { BackColor = GvDarkTheme.Bg, Padding = new Padding(8) };
            var idBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, BackColor = GvDarkTheme.Card, Padding = new Padding(4) };
            var btnIdAdd = GvDarkTheme.MakeBtn("+ Link Handle", true);
            btnIdAdd.Click += delegate { ShowAddIdentityDialog(); };
            var btnIdDel = GvDarkTheme.MakeBtn("Remove Handle", false);
            btnIdDel.Click += delegate { DeleteSelectedIdentity(); };
            idBar.Controls.AddRange(new Control[] { btnIdAdd, btnIdDel });
            _dgIdentities = GvDarkTheme.MakeGrid(new string[] { "Platform", "Player Name", "External ID", "Source" }, new int[] { 24, 30, 28, 18 });
            stIds.Controls.AddRange(new Control[] { _dgIdentities, idBar });

            var stRules = new TabPage("Custom Process Rules") { BackColor = GvDarkTheme.Bg, Padding = new Padding(8) };
            var ruleBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, BackColor = GvDarkTheme.Card, Padding = new Padding(4) };
            var btnRuleAdd = GvDarkTheme.MakeBtn("+ Add Exe Rule", true);
            btnRuleAdd.Click += delegate { ShowAddRuleDialog(); };
            var btnRuleDel = GvDarkTheme.MakeBtn("Delete Rule", false);
            btnRuleDel.Click += delegate { DeleteSelectedRule(); };
            ruleBar.Controls.AddRange(new Control[] { btnRuleAdd, btnRuleDel });
            _dgRules = GvDarkTheme.MakeGrid(new string[] { "Executable", "Window Match", "Game Title", "Developer", "Genre", "Store", "Preset" }, new int[] { 16, 15, 22, 15, 11, 11, 10 });
            stRules.Controls.AddRange(new Control[] { _dgRules, ruleBar });

            var stLogins = new TabPage("Login History") { BackColor = GvDarkTheme.Bg, Padding = new Padding(8) };
            _dgLogins = GvDarkTheme.MakeGrid(new string[] { "Timestamp", "PC / Rig", "Active" }, new int[] { 40, 40, 20 });
            stLogins.Controls.Add(_dgLogins);

            subAcctTabs.TabPages.AddRange(new TabPage[] { stRigs, stIds, stRules, stLogins });
            tRigs.Controls.AddRange(new Control[] { subAcctTabs, acctTop });

            // 9. Admin Tab (added dynamically when is_admin == true)
            _tAdmin = new TabPage("Admin") { BackColor = GvDarkTheme.Bg, Padding = new Padding(10) };
            var admBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, BackColor = GvDarkTheme.Card, Padding = new Padding(6, 4, 6, 4) };
            _txtAdminSearch = new TextBox { Width = 210, BackColor = GvDarkTheme.Bg, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 4, 10, 0) };
            _txtAdminSearch.TextChanged += delegate { RefreshAdminUsersGrid(); };
            var btnAdmFounder = GvDarkTheme.MakeBtn("Give / Revoke Founder Pass", true);
            btnAdmFounder.Click += delegate { ToggleAdminEntitlement("has_founder_pass"); };
            var btnAdmRole = GvDarkTheme.MakeBtn("Make / Revoke Admin", false);
            btnAdmRole.Click += delegate { ToggleAdminEntitlement("is_admin"); };
            var btnAdmBank = GvDarkTheme.MakeBtn("Connect Bank / Debit", false);
            btnAdmBank.Click += delegate { ShowConnectBankDialog(); };
            var btnAdmPayout = GvDarkTheme.MakeBtn("Pull My 50% Share", true);
            btnAdmPayout.Click += delegate { PullAdminPayout(); };
            var btnAdmBan = GvDarkTheme.MakeBtn("Ban / Unban", false);
            btnAdmBan.Click += delegate { BanOrUnbanSelectedUser(); };
            var btnAdmRemove = GvDarkTheme.MakeBtn("Remove Account", false);
            btnAdmRemove.Click += delegate { RemoveSelectedUser(); };
            admBar.Controls.AddRange(new Control[] {
                new Label { Text = "Search Account:", AutoSize = true, ForeColor = GvDarkTheme.Muted, Margin = new Padding(0, 7, 4, 0) },
                _txtAdminSearch, btnAdmFounder, btnAdmRole, btnAdmBan, btnAdmRemove, btnAdmBank, btnAdmPayout
            });
            var admBillCard = MakeCardPanel(8); admBillCard.Dock = DockStyle.Top; admBillCard.Height = 46;
            _lblAdminBilling = new Label { Dock = DockStyle.Fill, ForeColor = GvDarkTheme.Text, Font = new Font("Segoe UI", 8.5f, FontStyle.Bold), Text = "Revenue & Bank Payouts: Loading..." };
            admBillCard.Controls.Add(_lblAdminBilling);
            var admCard = MakeCardPanel(8); admCard.Dock = DockStyle.Fill;
            _dgAdminUsers = GvDarkTheme.MakeGrid(new string[] { "ID", "User", "Email", "Plan", "Admin", "Founder Pass", "Status", "Rigs", "Games" }, new int[] { 6, 17, 22, 9, 8, 12, 10, 8, 8 });
            admCard.Controls.Add(_dgAdminUsers);
            _tAdmin.Controls.AddRange(new Control[] { admCard, admBillCard, admBar });

            _tabs.TabPages.AddRange(new TabPage[] { tDash, tLive, tLib, tSess, tStats, tCat, tFriends, tRigs });
            _tabs.SelectedTab = tLive;
            foreach (TabPage tp in _tabs.TabPages) AddTabPill(tp);
            AddTabPill(_tAdmin);
            RefreshTabPills();
            Controls.AddRange(new Control[] { _tabs, _tabStrip, topBar });
        }

        public void ApplyLive(
            string publicUrl, string userName, string selectedRig, bool cloudOnline, bool isPlaying,
            bool startupEnabled, int pendingQueue, string lastSyncText, string banner, string title, string sub,
            string fps, string cpu, string gpu, string vram, string elapsed, string specs, string readiness,
            List<string[]> liveStats)
        {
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
                "Cloud Server: {0}  |  Companion v{4}\nAuto-Start: {1}\nTracked View: {2}  |  Offline Queue: {3}",
                publicUrl, startupEnabled ? "Enabled at Windows logon" : "Not registered yet",
                selectedRig, pendingQueue, GvConst.AppVersion);
            GvDarkTheme.PopulateGrid(_dgLiveStats, liveStats);
        }

        public void ApplyOverview(
            string selectedRig, string identitiesText, List<string> rigChoices,
            List<string[]> libraryRows, List<string[]> installedRows, List<string[]> sessionRows,
            List<string[]> statRows, List<string[]> rigRows, List<string[]> friendRows)
        {
            _lblIdentities.Text = identitiesText;
            _suppressRigEvent = true;
            try
            {
                var desired = new List<string> { "Auto (Active / Latest PC)" };
                foreach (var r in rigChoices) if (!string.IsNullOrEmpty(r) && !desired.Contains(r)) desired.Add(r);
                bool same = _cboRig.Items.Count == desired.Count;
                if (same) for (int i = 0; i < desired.Count; i++) if (_cboRig.Items[i].ToString() != desired[i]) { same = false; break; }
                if (!same)
                {
                    _cboRig.Items.Clear();
                    foreach (var item in desired) _cboRig.Items.Add(item);
                }
                if (DateTime.UtcNow > _pendingRigUntil)
                {
                    int idx = _cboRig.Items.IndexOf(selectedRig);
                    _cboRig.SelectedIndex = idx >= 0 ? idx : 0;
                }
                else if (!string.IsNullOrEmpty(_pendingRigTarget))
                {
                    int pidx = _cboRig.Items.IndexOf(_pendingRigTarget);
                    if (pidx >= 0) _cboRig.SelectedIndex = pidx;
                    if (selectedRig == _pendingRigTarget) _pendingRigUntil = DateTime.MinValue;
                }
            }
            finally { _suppressRigEvent = false; }

            GvDarkTheme.PopulateGrid(_dgInstalled, installedRows);
            GvDarkTheme.PopulateGrid(_dgRigs, rigRows);

            var ov = _bridge.ReadRawOverview();
            if (ov == null)
            {
                GvDarkTheme.PopulateGrid(_dgLibrary, libraryRows);
                GvDarkTheme.PopulateGrid(_dgSessions, sessionRows);
                GvDarkTheme.PopulateGrid(_dgStats, statRows);
                GvDarkTheme.PopulateGrid(_dgFriends, friendRows);
                return;
            }

            // Dashboard
            var dash = GvJson.Dict(ov, "dashboard");
            if (dash != null)
            {
                _dashTotal.Text = GvJson.Int(dash, "total_entries", 0).ToString();
                _dashCompRate.Text = string.Format("{0:0.0}%", GvJson.Dbl(dash, "completion_rate", 0));
                double avgRat = GvJson.Dbl(dash, "avg_rating", -1);
                _dashAvgRat.Text = avgRat > 0 ? string.Format("{0:0.0}", avgRat) : "-";
                _dashHours.Text = string.Format("{0:0.0} h", GvJson.Dbl(dash, "total_hours", 0));
                _dashLongest.Text = string.Format("{0:0.0} h", GvJson.Dbl(dash, "longest_played", 0));
                _dashBreakdown.Text = string.Format(
                    "Status Breakdown:   Playing: {0}   |   Backlog: {1}   |   Completed: {2}   |   Dropped: {3}",
                    GvJson.Int(dash, "playing", 0), GvJson.Int(dash, "backlog", 0),
                    GvJson.Int(dash, "completed", 0), GvJson.Int(dash, "dropped", 0));

                var gRows = new List<string[]>();
                foreach (object go in GvJson.Arr(dash, "genres"))
                {
                    var g = go as Dictionary<string, object>; if (g == null) continue;
                    gRows.Add(new string[] { GvJson.Str(g, "name"), GvJson.Int(g, "games", 0).ToString(), string.Format("{0:0.0} h", GvJson.Dbl(g, "hours", 0)) });
                }
                GvDarkTheme.PopulateGrid(_dgDashGenres, gRows);

                var tRows = new List<string[]>();
                foreach (object to in GvJson.Arr(dash, "top_games"))
                {
                    var t = to as Dictionary<string, object>; if (t == null) continue;
                    tRows.Add(new string[] { GvText.CleanGameTitle(GvJson.Str(t, "title"), ""), GvJson.Str(t, "status"), string.Format("{0:0.0} h", GvJson.Dbl(t, "hours_played", 0)), string.Format("{0:0}%", GvJson.Dbl(t, "completion_pct", 0)) });
                }
                GvDarkTheme.PopulateGrid(_dgDashTop, tRows);
            }

            // Library platforms dropdown + filtered grid
            var plats = new List<string> { "All Platforms" };
            var cat = GvJson.Dict(ov, "catalog");
            if (cat != null)
            {
                foreach (object po in GvJson.Arr(cat, "platforms"))
                {
                    var p = po as Dictionary<string, object>; if (p == null) continue;
                    string pn = GvJson.Str(p, "name");
                    if (!string.IsNullOrEmpty(pn) && !plats.Contains(pn)) plats.Add(pn);
                }
            }
            string prevPlat = _cboLibPlat.SelectedItem != null ? _cboLibPlat.SelectedItem.ToString() : "All Platforms";
            if (_cboLibPlat.Items.Count != plats.Count)
            {
                _cboLibPlat.Items.Clear();
                foreach (var pn in plats) _cboLibPlat.Items.Add(pn);
                int pidx = _cboLibPlat.Items.IndexOf(prevPlat);
                _cboLibPlat.SelectedIndex = pidx >= 0 ? pidx : 0;
            }
            RefreshFilteredLibrary();

            // Sessions & Performance
            _sessItems.Clear();
            foreach (object so in GvJson.Arr(ov, "recent_sessions"))
            {
                var s = so as Dictionary<string, object>;
                if (s != null) _sessItems.Add(s);
            }
            GvDarkTheme.PopulateGrid(_dgSessions, sessionRows);

            var perfRows = new List<string[]>();
            foreach (object po in GvJson.Arr(ov, "performance"))
            {
                var p = po as Dictionary<string, object>; if (p == null) continue;
                perfRows.Add(new string[] {
                    GvJson.Str(p, "rig_name"), GvText.CleanGameTitle(GvJson.Str(p, "title"), ""),
                    GvJson.Int(p, "sessions", 0).ToString(), string.Format("{0:0.0}", GvJson.Dbl(p, "fps", 0)),
                    string.Format("{0:0.0}%", GvJson.Dbl(p, "cpu", 0)), string.Format("{0:0.0}%", GvJson.Dbl(p, "gpu", 0)),
                    GvJson.Int(p, "max_vram", 0) + " MB", GvJson.Str(p, "verdict")
                });
            }
            GvDarkTheme.PopulateGrid(_dgPerf, perfRows);

            // Stats & Watchers
            _statItems.Clear();
            foreach (object go in GvJson.Arr(ov, "game_stats"))
            {
                var gs = go as Dictionary<string, object>;
                if (gs != null) _statItems.Add(gs);
            }
            GvDarkTheme.PopulateGrid(_dgStats, statRows);

            _watcherItems.Clear();
            var wRows = new List<string[]>();
            foreach (object wo in GvJson.Arr(ov, "watchers"))
            {
                var w = wo as Dictionary<string, object>; if (w == null) continue;
                _watcherItems.Add(w);
                wRows.Add(new string[] {
                    GvText.CleanGameTitle(GvJson.Str(w, "game_title"), "*"), GvJson.Str(w, "stat_label"),
                    GvJson.Str(w, "source_type"), GvJson.Str(w, "source_target"),
                    GvJson.Str(w, "extractor"), GvJson.Str(w, "category")
                });
            }
            GvDarkTheme.PopulateGrid(_dgWatchers, wRows);

            // Catalog
            RefreshCatalogGrid();

            // Friends & Peers
            RefreshFriendsAndPeersGrids();

            // Account & PCs
            var usr = GvJson.Dict(ov, "user");
            if (usr != null)
            {
                _isAdmin = GvJson.Bool(usr, "is_admin");
                _hasFounderPass = GvJson.Bool(usr, "has_founder_pass");
                string badges = (_isAdmin ? " [ADMIN]" : "") + (_hasFounderPass ? " [FOUNDER PASS]" : " [FREE TIER]");
                _lblProfileSummary.Text = string.Format("Signed in as: {0} {1}{2}\nEmail: {3}",
                    GvJson.Str(usr, "first_name"), GvJson.Str(usr, "last_name"), badges, GvJson.Str(usr, "email"));
                if (_btnBuyFounder != null) _btnBuyFounder.Visible = !_hasFounderPass;
                if (_badgeAdmin != null) _badgeAdmin.Visible = _isAdmin;
                if (_badgeFounder != null) _badgeFounder.Visible = _hasFounderPass;
                if (_isAdmin && !_tabs.TabPages.Contains(_tAdmin)) _tabs.TabPages.Add(_tAdmin);
                else if (!_isAdmin && _tabs.TabPages.Contains(_tAdmin)) _tabs.TabPages.Remove(_tAdmin);
                RefreshTabPills();
            }

            if (_isAdmin)
            {
                var ab = GvJson.Dict(ov, "admin_billing");
                if (ab != null && _lblAdminBilling != null)
                {
                    var bk = GvJson.Dict(ab, "my_method");
                    string bankTxt = bk != null ? string.Format("{0} (•••• {1})", GvJson.Str(bk, "institution_name"), GvJson.Str(bk, "last4")) : "No payout method";
                    _lblAdminBilling.Text = string.Format("Sales: {0}  |  Gross: ${1:0.00}  |  Tyler 50%: ${2:0.00}  |  Tejas 50%: ${3:0.00}  |  Your Method: {4}",
                        GvJson.Int(ab, "sales_count", 0), GvJson.Dbl(ab, "gross_dollars", 0),
                        GvJson.Dbl(ab, "tyler_avail_dollars", 0), GvJson.Dbl(ab, "tejas_avail_dollars", 0), bankTxt);
                }
                RefreshAdminUsersGrid();
            }

            _rigItems.Clear();
            foreach (object ro in GvJson.Arr(ov, "rigs"))
            {
                var r = ro as Dictionary<string, object>;
                if (r != null) _rigItems.Add(r);
            }

            _identityItems.Clear();
            var idRows = new List<string[]>();
            foreach (object io in GvJson.Arr(ov, "identities"))
            {
                var idd = io as Dictionary<string, object>; if (idd == null) continue;
                _identityItems.Add(idd);
                idRows.Add(new string[] { GvJson.Str(idd, "platform_name"), GvJson.Str(idd, "player_name"), GvJson.Str(idd, "external_id"), GvJson.Str(idd, "source") });
            }
            GvDarkTheme.PopulateGrid(_dgIdentities, idRows);

            _ruleItems.Clear();
            var ruleRows = new List<string[]>();
            var mon = GvJson.Dict(ov, "monitor");
            if (mon != null)
            {
                foreach (object rro in GvJson.Arr(mon, "custom_rules"))
                {
                    var rr = rro as Dictionary<string, object>; if (rr == null) continue;
                    _ruleItems.Add(rr);
                    ruleRows.Add(new string[] {
                        GvJson.Str(rr, "exe"), GvJson.Str(rr, "window_match"), GvJson.Str(rr, "title"),
                        GvJson.Str(rr, "developer"), GvJson.Str(rr, "genre"), GvJson.Str(rr, "storefront"), GvJson.Str(rr, "graphics_preset")
                    });
                }
            }
            GvDarkTheme.PopulateGrid(_dgRules, ruleRows);

            var loginRows = new List<string[]>();
            foreach (object lgo in GvJson.Arr(ov, "logins"))
            {
                var lg = lgo as Dictionary<string, object>; if (lg == null) continue;
                loginRows.Add(new string[] { GvJson.Str(lg, "logged_in_at"), GvJson.Str(lg, "rig_name"), GvJson.Bool(lg, "is_active") ? "Active" : "Ended" });
            }
            GvDarkTheme.PopulateGrid(_dgLogins, loginRows);
        }

        private void RefreshFilteredLibrary()
        {
            var ov = _bridge.ReadRawOverview();
            if (ov == null) return;
            string qTxt = (_txtLibSearch.Text ?? "").Trim().ToLowerInvariant();
            string stFilter = _cboLibStatus.SelectedItem != null ? _cboLibStatus.SelectedItem.ToString() : "All Statuses";
            string plFilter = _cboLibPlat.SelectedItem != null ? _cboLibPlat.SelectedItem.ToString() : "All Platforms";

            _libItems.Clear();
            var rows = new List<string[]>();
            foreach (object lo in GvJson.Arr(ov, "library"))
            {
                var l = lo as Dictionary<string, object>; if (l == null) continue;
                string title = GvText.CleanGameTitle(GvJson.Str(l, "title"), "");
                string status = GvJson.Str(l, "status");
                string plat = GvJson.Str(l, "platform");
                if (!string.IsNullOrEmpty(qTxt) && title.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0) continue;
                if (stFilter == "Unfinished" && status != "Backlog" && status != "Playing") continue;
                else if (stFilter != "All Statuses" && stFilter != "Unfinished" && status != stFilter) continue;
                if (plFilter != "All Platforms" && plat != plFilter) continue;

                _libItems.Add(l);
                int rat = GvJson.Int(l, "rating", 0);
                rows.Add(new string[] {
                    title, status, string.Format("{0:0.0} h", GvJson.Dbl(l, "hours_played", 0)),
                    string.Format("{0:0}%", GvJson.Dbl(l, "completion_pct", 0)),
                    GvJson.Str(l, "storefront"), plat, rat > 0 ? (rat + "/10") : "-"
                });
            }
            GvDarkTheme.PopulateGrid(_dgLibrary, rows);
        }

        private void RefreshCatalogGrid()
        {
            var ov = _bridge.ReadRawOverview();
            if (ov == null) return;
            var cat = GvJson.Dict(ov, "catalog");
            if (cat == null) return;
            string tab = _cboCatTab.SelectedItem != null ? _cboCatTab.SelectedItem.ToString() : "Games";
            string qTxt = (_txtCatSearch.Text ?? "").Trim().ToLowerInvariant();
            _catItems.Clear();

            string[] headers; int[] weights;
            var rows = new List<string[]>();
            if (tab == "Developers")
            {
                headers = new string[] { "Developer", "Country", "Games in Catalog" };
                weights = new int[] { 45, 35, 20 };
                foreach (object o in GvJson.Arr(cat, "developers"))
                {
                    var d = o as Dictionary<string, object>; if (d == null) continue;
                    string nm = GvJson.Str(d, "name");
                    if (!string.IsNullOrEmpty(qTxt) && nm.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0) continue;
                    _catItems.Add(d);
                    rows.Add(new string[] { nm, GvJson.Str(d, "country"), GvJson.Int(d, "games", 0).ToString() });
                }
            }
            else if (tab == "Genres")
            {
                headers = new string[] { "Genre", "Games Tagged" };
                weights = new int[] { 65, 35 };
                foreach (object o in GvJson.Arr(cat, "genres"))
                {
                    var d = o as Dictionary<string, object>; if (d == null) continue;
                    string nm = GvJson.Str(d, "name");
                    if (!string.IsNullOrEmpty(qTxt) && nm.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0) continue;
                    _catItems.Add(d);
                    rows.Add(new string[] { nm, GvJson.Int(d, "games", 0).ToString() });
                }
            }
            else if (tab == "Platforms")
            {
                headers = new string[] { "Platform", "Type", "Library Entries" };
                weights = new int[] { 45, 30, 25 };
                foreach (object o in GvJson.Arr(cat, "platforms"))
                {
                    var d = o as Dictionary<string, object>; if (d == null) continue;
                    string nm = GvJson.Str(d, "name");
                    if (!string.IsNullOrEmpty(qTxt) && nm.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0) continue;
                    _catItems.Add(d);
                    rows.Add(new string[] { nm, GvJson.Str(d, "platform_type"), GvJson.Int(d, "entries", 0).ToString() });
                }
            }
            else
            {
                headers = new string[] { "Title", "Type", "Developer", "Year", "Est. Hours", "Genres", "Owners" };
                weights = new int[] { 25, 9, 18, 8, 10, 20, 10 };
                foreach (object o in GvJson.Arr(cat, "games"))
                {
                    var d = o as Dictionary<string, object>; if (d == null) continue;
                    string t = GvText.CleanGameTitle(GvJson.Str(d, "title"), "");
                    string dev = GvJson.Str(d, "developer");
                    if (!string.IsNullOrEmpty(qTxt) && t.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0 && dev.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0) continue;
                    _catItems.Add(d);
                    rows.Add(new string[] { t, GvJson.Str(d, "game_type"), dev, GvJson.Int(d, "release_year", 0).ToString(), string.Format("{0:0.0} h", GvJson.Dbl(d, "est_hours", 0)), GvJson.Str(d, "genres"), GvJson.Int(d, "owners", 0).ToString() });
                }
            }

            if (_dgCatalog.Columns.Count != headers.Length || _dgCatalog.Columns[0].HeaderText != headers[0])
            {
                _dgCatalog.Columns.Clear();
                for (int i = 0; i < headers.Length; i++)
                {
                    var c = new DataGridViewTextBoxColumn { HeaderText = headers[i], SortMode = DataGridViewColumnSortMode.NotSortable, FillWeight = weights[i] };
                    _dgCatalog.Columns.Add(c);
                }
            }
            GvDarkTheme.PopulateGrid(_dgCatalog, rows);
        }

        // ---- Modal Dialog Actions ----
        private void ShowAddLibraryDialog()
        {
            var ov = _bridge.ReadRawOverview();
            var cat = ov != null ? GvJson.Dict(ov, "catalog") : null;
            if (cat == null) return;
            var games = new List<Dictionary<string, object>>();
            var gameNames = new List<string>();
            foreach (object o in GvJson.Arr(cat, "games"))
            {
                var d = o as Dictionary<string, object>; if (d == null) continue;
                games.Add(d);
                gameNames.Add(string.Format("{0} ({1})", GvText.CleanGameTitle(GvJson.Str(d, "title"), ""), GvJson.Str(d, "game_type")));
            }
            var plats = new List<Dictionary<string, object>>();
            var platNames = new List<string>();
            foreach (object o in GvJson.Arr(cat, "platforms"))
            {
                var d = o as Dictionary<string, object>; if (d == null) continue;
                plats.Add(d);
                platNames.Add(GvJson.Str(d, "name"));
            }
            if (games.Count == 0 || plats.Count == 0) { MessageBox.Show(this, "Add a game and platform in Catalog first.", "GameVault"); return; }

            using (var dlg = GvModal.CreateDialog("Add Game to Library", 420, 360))
            {
                int y = 14;
                var cbGame = GvModal.AddComboRow(dlg, ref y, "Game", gameNames, null);
                var cbPlat = GvModal.AddComboRow(dlg, ref y, "Platform", platNames, "PC");
                var cbFmt = GvModal.AddComboRow(dlg, ref y, "Ownership Format", new string[] { "Digital", "Physical" }, "Digital");
                var tbStore = GvModal.AddTextRow(dlg, ref y, "Storefront (e.g. Steam, Epic, PS Store)", "Steam");
                var cbStatus = GvModal.AddComboRow(dlg, ref y, "Initial Status", new string[] { "Backlog", "Playing", "Completed", "Dropped" }, "Backlog");
                var okBtn = GvDarkTheme.MakeBtn("Add to Library", true); okBtn.Left = 260; okBtn.Top = y + 4;
                okBtn.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/library/add", new Dictionary<string, object> {
                        { "game_id", GvJson.Int(games[cbGame.SelectedIndex], "game_id", 0) },
                        { "platform_id", GvJson.Int(plats[cbPlat.SelectedIndex], "platform_id", 0) },
                        { "ownership_fmt", cbFmt.SelectedItem.ToString() },
                        { "storefront", tbStore.Text.Trim() },
                        { "status", cbStatus.SelectedItem.ToString() }
                    }, null)) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void ShowEditLibraryDialog()
        {
            int idx = SelectedIndex(_dgLibrary, _libItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a library entry first.", "GameVault"); return; }
            var item = _libItems[idx];
            int entryId = GvJson.Int(item, "entry_id", 0);
            using (var dlg = GvModal.CreateDialog("Edit: " + GvJson.Str(item, "title"), 380, 230))
            {
                int y = 14;
                var cbStatus = GvModal.AddComboRow(dlg, ref y, "Status", new string[] { "Backlog", "Playing", "Completed", "Dropped" }, GvJson.Str(item, "status"));
                int r = GvJson.Int(item, "rating", 0);
                var tbRating = GvModal.AddTextRow(dlg, ref y, "Rating (1-10, blank to clear)", r > 0 ? r.ToString() : "");
                var okBtn = GvDarkTheme.MakeBtn("Save Changes", true); okBtn.Left = 230; okBtn.Top = y + 6;
                okBtn.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/library/" + entryId + "/edit", new Dictionary<string, object> {
                        { "status", cbStatus.SelectedItem.ToString() }, { "rating", tbRating.Text.Trim() }
                    }, null)) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void DeleteSelectedLibrary()
        {
            int idx = SelectedIndex(_dgLibrary, _libItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a library entry first.", "GameVault"); return; }
            var item = _libItems[idx];
            if (MessageBox.Show(this, "Remove '" + GvJson.Str(item, "title") + "' and all its play sessions from your library?", "Confirm Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ApiAction("POST", "/api/agent/library/" + GvJson.Int(item, "entry_id", 0) + "/delete", new Dictionary<string, object>(), null);
        }

        private void ShowLibraryDetailDialog()
        {
            int idx = SelectedIndex(_dgLibrary, _libItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a library entry first.", "GameVault"); return; }
            int entryId = GvJson.Int(_libItems[idx], "entry_id", 0);
            var res = _bridge.Api != null ? _bridge.Api.Request("GET", "/api/agent/library/" + entryId, null) : null;
            if (res == null || !GvJson.Bool(res, "ok")) { MessageBox.Show(this, "Could not load entry details.", "GameVault"); return; }
            var ent = GvJson.Dict(res, "entry");
            using (var dlg = GvModal.CreateDialog(GvJson.Str(ent, "title") + " — Details", 760, 520))
            {
                var head = MakeCardPanel(10); head.Dock = DockStyle.Top; head.Height = 76;
                head.Controls.Add(new Label
                {
                    Dock = DockStyle.Fill, ForeColor = GvDarkTheme.Text, Font = new Font("Segoe UI", 9.5f),
                    Text = string.Format("{0}  ({1}, {2})  |  {3} • {4} • {5}\nStatus: {6}  |  Played: {7:0.0}h / {8:0.0}h ({9:0}%)  |  Rating: {10}",
                        GvJson.Str(ent, "title"), GvJson.Str(ent, "developer"), GvJson.Int(ent, "release_year", 0),
                        GvJson.Str(ent, "platform"), GvJson.Str(ent, "storefront"), GvJson.Str(ent, "ownership_fmt"),
                        GvJson.Str(ent, "status"), GvJson.Dbl(ent, "hours_played", 0), GvJson.Dbl(ent, "est_hours", 0),
                        GvJson.Dbl(ent, "completion_pct", 0), GvJson.Int(ent, "rating", 0) > 0 ? GvJson.Int(ent, "rating", 0) + "/10" : "-")
                });
                var dgS = GvDarkTheme.MakeGrid(new string[] { "#", "Started", "Min", "FPS", "CPU%", "GPU%", "VRAM", "Preset", "Rig" }, new int[] { 6, 16, 8, 10, 10, 10, 10, 12, 18 });
                var sRows = new List<string[]>();
                foreach (object so in GvJson.Arr(res, "sessions"))
                {
                    var s = so as Dictionary<string, object>; if (s == null) continue;
                    sRows.Add(new string[] { GvJson.Int(s, "session_num", 0).ToString(), GvJson.Str(s, "start_time"), GvJson.Int(s, "minutes", 0).ToString(), string.Format("{0:0.0}", GvJson.Dbl(s, "avg_fps", 0)), string.Format("{0:0}%", GvJson.Dbl(s, "avg_cpu", 0)), string.Format("{0:0}%", GvJson.Dbl(s, "avg_gpu", 0)), GvJson.Int(s, "peak_vram", 0).ToString(), GvJson.Str(s, "graphics_preset"), GvJson.Str(s, "rig_name") });
                }
                GvDarkTheme.PopulateGrid(dgS, sRows);
                dlg.Controls.AddRange(new Control[] { dgS, head });
                dlg.ShowDialog(this);
            }
        }

        private void ShowLogSessionDialog()
        {
            var ov = _bridge.ReadRawOverview();
            if (ov == null) return;
            var pcEntries = new List<Dictionary<string, object>>();
            var pcNames = new List<string>();
            foreach (object lo in GvJson.Arr(ov, "library"))
            {
                var l = lo as Dictionary<string, object>; if (l == null) continue;
                if (GvJson.Str(l, "platform_type") == "PC")
                {
                    pcEntries.Add(l);
                    pcNames.Add(string.Format("{0} ({1})", GvJson.Str(l, "title"), GvJson.Str(l, "storefront")));
                }
            }
            if (pcEntries.Count == 0 || _rigItems.Count == 0) { MessageBox.Show(this, "You need at least one PC library entry and one Hardware Rig.", "GameVault"); return; }
            var rigNames = new List<string>();
            foreach (var r in _rigItems) rigNames.Add(GvJson.Str(r, "rig_name"));

            using (var dlg = GvModal.CreateDialog("Log Manual Play Session (F4)", 430, 560))
            {
                int y = 12;
                var cbEntry = GvModal.AddComboRow(dlg, ref y, "PC Library Entry", pcNames, null);
                var cbRig = GvModal.AddComboRow(dlg, ref y, "Hardware Rig", rigNames, null);
                var tbStart = GvModal.AddTextRow(dlg, ref y, "Start Time (YYYY-MM-DDTHH:MM)", DateTime.Now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm"));
                var tbEnd = GvModal.AddTextRow(dlg, ref y, "End Time (YYYY-MM-DDTHH:MM)", DateTime.Now.ToString("yyyy-MM-ddTHH:mm"));
                var tbFps = GvModal.AddTextRow(dlg, ref y, "Avg FPS", "90");
                var tbCpu = GvModal.AddTextRow(dlg, ref y, "Avg CPU %", "35");
                var tbGpu = GvModal.AddTextRow(dlg, ref y, "Avg GPU %", "75");
                var tbVram = GvModal.AddTextRow(dlg, ref y, "Peak VRAM (MB)", "4096");
                var cbPreset = GvModal.AddComboRow(dlg, ref y, "Graphics Preset", new string[] { "Low", "Medium", "High", "Ultra", "Custom" }, "High");
                var okBtn = GvDarkTheme.MakeBtn("Save Session", true); okBtn.Left = 280; okBtn.Top = y + 4;
                okBtn.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/sessions/new", new Dictionary<string, object> {
                        { "entry_id", GvJson.Int(pcEntries[cbEntry.SelectedIndex], "entry_id", 0) },
                        { "rig_id", GvJson.Int(_rigItems[cbRig.SelectedIndex], "rig_id", 0) },
                        { "start_time", tbStart.Text.Trim() }, { "end_time", tbEnd.Text.Trim() },
                        { "avg_fps", tbFps.Text.Trim() }, { "avg_cpu", tbCpu.Text.Trim() },
                        { "avg_gpu", tbGpu.Text.Trim() }, { "peak_vram", tbVram.Text.Trim() },
                        { "graphics_preset", cbPreset.SelectedItem.ToString() },
                        { "driver_version", "Manual" }, { "game_version", "1.0" }
                    }, null)) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void DeleteSelectedSession()
        {
            int idx = SelectedIndex(_dgSessions, _sessItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a session first.", "GameVault"); return; }
            var s = _sessItems[idx];
            if (MessageBox.Show(this, "Delete session #" + GvJson.Int(s, "session_num", 0) + " for " + GvJson.Str(s, "title") + "?", "Confirm Delete", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            ApiAction("POST", string.Format("/api/agent/sessions/{0}/{1}/delete", GvJson.Int(s, "entry_id", 0), GvJson.Int(s, "session_num", 0)), new Dictionary<string, object>(), null);
        }

        private void ShowAddStatDialog()
        {
            var ov = _bridge.ReadRawOverview();
            if (ov == null) return;
            var entries = new List<Dictionary<string, object>>();
            var names = new List<string>();
            foreach (object lo in GvJson.Arr(ov, "library"))
            {
                var l = lo as Dictionary<string, object>; if (l == null) continue;
                entries.Add(l);
                names.Add(string.Format("{0} ({1})", GvJson.Str(l, "title"), GvJson.Str(l, "storefront")));
            }
            if (entries.Count == 0) { MessageBox.Show(this, "Add a game to your library first.", "GameVault"); return; }
            using (var dlg = GvModal.CreateDialog("Add Custom Player Stat", 400, 420))
            {
                int y = 12;
                var cbEnt = GvModal.AddComboRow(dlg, ref y, "Game", names, null);
                var tbPlayer = GvModal.AddTextRow(dlg, ref y, "Player Handle (optional)", "");
                var tbLabel = GvModal.AddTextRow(dlg, ref y, "Stat Label (e.g. Rank, K/D, Bosses)", "");
                var tbVal = GvModal.AddTextRow(dlg, ref y, "Stat Value", "");
                var tbUnit = GvModal.AddTextRow(dlg, ref y, "Unit (optional, e.g. %, pts)", "");
                var tbCat = GvModal.AddTextRow(dlg, ref y, "Category", "Gameplay");
                var okBtn = GvDarkTheme.MakeBtn("Save Stat", true); okBtn.Left = 260; okBtn.Top = y + 4;
                okBtn.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/stats/add", new Dictionary<string, object> {
                        { "entry_id", GvJson.Int(entries[cbEnt.SelectedIndex], "entry_id", 0) },
                        { "player_name", tbPlayer.Text.Trim() }, { "stat_label", tbLabel.Text.Trim() },
                        { "stat_value", tbVal.Text.Trim() }, { "stat_unit", tbUnit.Text.Trim() }, { "category", tbCat.Text.Trim() }
                    }, null)) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void DeleteSelectedStat()
        {
            int idx = SelectedIndex(_dgStats, _statItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a stat row first.", "GameVault"); return; }
            ApiAction("POST", "/api/agent/stats/" + GvJson.Int(_statItems[idx], "stat_id", 0) + "/delete", new Dictionary<string, object>(), null);
        }

        private void ShowOnlineLookupDialog()
        {
            using (var dlg = GvModal.CreateDialog("Lookup Public Game Stats (Roblox / Minecraft / OSRS / Chess)", 440, 260))
            {
                int y = 14;
                var tbName = GvModal.AddTextRow(dlg, ref y, "Player Username / Handle", "");
                var cbSvc = GvModal.AddComboRow(dlg, ref y, "Service", new string[] { "auto", "roblox", "minecraft", "osrs", "chesscom", "lichess" }, "auto");
                var btnSave = GvDarkTheme.MakeBtn("Lookup & Save to Profile", true); btnSave.Left = 210; btnSave.Top = y + 6;
                btnSave.Click += delegate
                {
                    if (_bridge.Api == null) return;
                    var res = _bridge.Api.Request("POST", "/api/agent/stats/lookup", new Dictionary<string, object> {
                        { "player_name", tbName.Text.Trim() }, { "service", cbSvc.SelectedItem.ToString() }, { "save", true }
                    });
                    if (res != null && GvJson.Bool(res, "ok"))
                    {
                        int saved = GvJson.Int(res, "saved", 0);
                        _bridge.RequestRefresh();
                        MessageBox.Show(dlg, saved > 0 ? ("Saved " + saved + " public stats!") : "No public stats returned for that handle.", "GameVault");
                        if (saved > 0) dlg.Close();
                    }
                    else MessageBox.Show(dlg, res != null ? GvJson.Str(res, "error") : "Lookup failed.", "GameVault");
                };
                dlg.Controls.Add(btnSave);
                dlg.ShowDialog(this);
            }
        }

        private void ShowAddWatcherDialog()
        {
            using (var dlg = GvModal.CreateDialog("Add Automated Stat Watcher", 430, 440))
            {
                int y = 12;
                var tbGame = GvModal.AddTextRow(dlg, ref y, "Game Title (or * for any)", "*");
                var tbLabel = GvModal.AddTextRow(dlg, ref y, "Stat Label", "");
                var cbType = GvModal.AddComboRow(dlg, ref y, "Source Type", new string[] { "file_regex", "json_path", "ini_key", "registry", "http_json" }, "json_path");
                var tbTarget = GvModal.AddTextRow(dlg, ref y, "File Path / Registry Key / URL", "");
                var tbExt = GvModal.AddTextRow(dlg, ref y, "Extractor (Regex / JSON path / Key)", "");
                var tbCat = GvModal.AddTextRow(dlg, ref y, "Category", "Custom");
                var okBtn = GvDarkTheme.MakeBtn("Save Watcher", true); okBtn.Left = 270; okBtn.Top = y + 4;
                okBtn.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/stats/watcher/save", new Dictionary<string, object> {
                        { "game_title", tbGame.Text.Trim() }, { "stat_label", tbLabel.Text.Trim() },
                        { "source_type", cbType.SelectedItem.ToString() }, { "source_target", tbTarget.Text.Trim() },
                        { "extractor", tbExt.Text.Trim() }, { "category", tbCat.Text.Trim() }
                    }, null)) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void DeleteSelectedWatcher()
        {
            int idx = SelectedIndex(_dgWatchers, _watcherItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a watcher first.", "GameVault"); return; }
            ApiAction("POST", "/api/agent/stats/watcher/" + GvJson.Int(_watcherItems[idx], "watcher_id", 0) + "/delete", new Dictionary<string, object>(), null);
        }

        private void ShowAddCatalogDialog()
        {
            string tab = _cboCatTab.SelectedItem != null ? _cboCatTab.SelectedItem.ToString() : "Games";
            var ov = _bridge.ReadRawOverview();
            var cat = ov != null ? GvJson.Dict(ov, "catalog") : null;
            if (tab == "Games" && cat != null)
            {
                var devs = new List<Dictionary<string, object>>(); var devNames = new List<string>();
                foreach (object o in GvJson.Arr(cat, "developers")) { var d = o as Dictionary<string, object>; if (d != null) { devs.Add(d); devNames.Add(GvJson.Str(d, "name")); } }
                var genres = new List<Dictionary<string, object>>(); var genNames = new List<string>();
                foreach (object o in GvJson.Arr(cat, "genres")) { var d = o as Dictionary<string, object>; if (d != null) { genres.Add(d); genNames.Add(GvJson.Str(d, "name")); } }
                if (devs.Count == 0 || genres.Count == 0) { MessageBox.Show(this, "Add at least one Developer and Genre first.", "GameVault"); return; }
                using (var dlg = GvModal.CreateDialog("Add Catalog Game (F1)", 420, 420))
                {
                    int y = 12;
                    var tbTitle = GvModal.AddTextRow(dlg, ref y, "Title", "");
                    var tbYear = GvModal.AddTextRow(dlg, ref y, "Release Year", DateTime.Now.Year.ToString());
                    var tbHours = GvModal.AddTextRow(dlg, ref y, "Estimated Hours", "20");
                    var cbDev = GvModal.AddComboRow(dlg, ref y, "Developer", devNames, null);
                    var cbGen = GvModal.AddComboRow(dlg, ref y, "Primary Genre", genNames, null);
                    var tbMeta = GvModal.AddTextRow(dlg, ref y, "Metacritic (0-100, optional)", "");
                    var okBtn = GvDarkTheme.MakeBtn("Create Game", true); okBtn.Left = 260; okBtn.Top = y + 4;
                    okBtn.Click += delegate
                    {
                        if (ApiAction("POST", "/api/agent/catalog/game/save", new Dictionary<string, object> {
                            { "title", tbTitle.Text.Trim() }, { "release_year", tbYear.Text.Trim() },
                            { "est_hours", tbHours.Text.Trim() }, { "game_type", "BASE" },
                            { "dev_id", GvJson.Int(devs[cbDev.SelectedIndex], "dev_id", 0) },
                            { "primary_genre", GvJson.Int(genres[cbGen.SelectedIndex], "genre_id", 0) },
                            { "metacritic", tbMeta.Text.Trim() }
                        }, null)) dlg.Close();
                    };
                    dlg.Controls.Add(okBtn);
                    dlg.ShowDialog(this);
                }
                return;
            }

            using (var dlg = GvModal.CreateDialog("Add " + tab.TrimEnd('s'), 380, 220))
            {
                int y = 14;
                var tbName = GvModal.AddTextRow(dlg, ref y, "Name", "");
                TextBox tbExtra = tab == "Developers" ? GvModal.AddTextRow(dlg, ref y, "Country (optional)", "") : null;
                ComboBox cbType = tab == "Platforms" ? GvModal.AddComboRow(dlg, ref y, "Platform Type", new string[] { "PC", "Console", "Handheld", "Mobile" }, "PC") : null;
                var okBtn = GvDarkTheme.MakeBtn("Save", true); okBtn.Left = 250; okBtn.Top = y + 4;
                okBtn.Click += delegate
                {
                    var body = new Dictionary<string, object> { { "name", tbName.Text.Trim() } };
                    if (tbExtra != null) body["country"] = tbExtra.Text.Trim();
                    if (cbType != null) body["platform_type"] = cbType.SelectedItem.ToString();
                    if (ApiAction("POST", "/api/agent/catalog/" + tab.ToLowerInvariant() + "/save", body, null)) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void DeleteSelectedCatalog()
        {
            int idx = SelectedIndex(_dgCatalog, _catItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a catalog row first.", "GameVault"); return; }
            string tab = _cboCatTab.SelectedItem != null ? _cboCatTab.SelectedItem.ToString() : "Games";
            var item = _catItems[idx];
            if (tab == "Games")
                ApiAction("POST", "/api/agent/catalog/game/" + GvJson.Int(item, "game_id", 0) + "/delete", new Dictionary<string, object>(), null);
            else if (tab == "Developers")
                ApiAction("POST", "/api/agent/catalog/developers/" + GvJson.Int(item, "dev_id", 0) + "/delete", new Dictionary<string, object>(), null);
            else if (tab == "Genres")
                ApiAction("POST", "/api/agent/catalog/genres/" + GvJson.Int(item, "genre_id", 0) + "/delete", new Dictionary<string, object>(), null);
            else
                ApiAction("POST", "/api/agent/catalog/platforms/" + GvJson.Int(item, "platform_id", 0) + "/delete", new Dictionary<string, object>(), null);
        }

        private void ShowAddFriendDialog()
        {
            using (var dlg = GvModal.CreateDialog("Add Friend", 400, 230))
            {
                int y = 14;
                var tbQuery = GvModal.AddTextRow(dlg, ref y, "Friend Email, Full Name, or Player Handle", "");
                var tbNick = GvModal.AddTextRow(dlg, ref y, "Nickname (optional)", "");
                var okBtn = GvDarkTheme.MakeBtn("Add Friend", true); okBtn.Left = 260; okBtn.Top = y + 4;
                okBtn.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/friends/add", new Dictionary<string, object> {
                        { "email_or_handle", tbQuery.Text.Trim() }, { "nickname", tbNick.Text.Trim() }
                    }, null)) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void ViewOrAcceptFriend()
        {
            int idx = SelectedIndex(_dgFriends, _friendItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a friend first.", "GameVault"); return; }
            var fr = _friendItems[idx];
            int fid = GvJson.Int(fr, "user_id", 0);
            if (GvJson.Str(fr, "direction") == "incoming")
            {
                ApiAction("POST", "/api/agent/friends/add", new Dictionary<string, object> { { "friend_user_id", fid } }, "Friend request accepted!");
                return;
            }
            var res = _bridge.Api != null ? _bridge.Api.Request("GET", "/api/agent/friends/" + fid, null) : null;
            if (res == null || !GvJson.Bool(res, "ok")) { MessageBox.Show(this, "Could not load friend profile.", "GameVault"); return; }
            var fObj = GvJson.Dict(res, "friend");
            using (var dlg = GvModal.CreateDialog(GvJson.Str(fObj, "first_name") + " " + GvJson.Str(fObj, "last_name") + " — Library", 680, 460))
            {
                var dg = GvDarkTheme.MakeGrid(new string[] { "Title", "Status", "Hours", "Done", "Platform", "Store" }, new int[] { 32, 14, 12, 12, 15, 15 });
                var rows = new List<string[]>();
                foreach (object lo in GvJson.Arr(res, "library"))
                {
                    var l = lo as Dictionary<string, object>; if (l == null) continue;
                    rows.Add(new string[] { GvJson.Str(l, "title"), GvJson.Str(l, "status"), string.Format("{0:0.0} h", GvJson.Dbl(l, "hours_played", 0)), string.Format("{0:0}%", GvJson.Dbl(l, "completion_pct", 0)), GvJson.Str(l, "platform"), GvJson.Str(l, "storefront") });
                }
                GvDarkTheme.PopulateGrid(dg, rows);
                dlg.Controls.Add(dg);
                dlg.ShowDialog(this);
            }
        }

        private void RemoveSelectedFriend()
        {
            int idx = SelectedIndex(_dgFriends, _friendItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a friend first.", "GameVault"); return; }
            ApiAction("POST", "/api/agent/friends/remove/" + GvJson.Int(_friendItems[idx], "user_id", 0), new Dictionary<string, object>(), null);
        }

        private void ShowAddPeerDialog()
        {
            var ov = _bridge.ReadRawOverview();
            if (ov == null) return;
            var entries = new List<Dictionary<string, object>>(); var names = new List<string>();
            foreach (object lo in GvJson.Arr(ov, "library")) { var l = lo as Dictionary<string, object>; if (l != null) { entries.Add(l); names.Add(GvJson.Str(l, "title")); } }
            if (entries.Count == 0) { MessageBox.Show(this, "Add a game to your library first.", "GameVault"); return; }
            using (var dlg = GvModal.CreateDialog("Tag Multiplayer Teammate", 380, 260))
            {
                int y = 14;
                var cbEnt = GvModal.AddComboRow(dlg, ref y, "Game", names, null);
                var tbPeer = GvModal.AddTextRow(dlg, ref y, "Teammate Username", "");
                var tbSrc = GvModal.AddTextRow(dlg, ref y, "Source (e.g. Manual, Lobby)", "Manual");
                var okBtn = GvDarkTheme.MakeBtn("Tag Teammate", true); okBtn.Left = 230; okBtn.Top = y + 4;
                okBtn.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/friends/peer/add", new Dictionary<string, object> {
                        { "entry_id", GvJson.Int(entries[cbEnt.SelectedIndex], "entry_id", 0) },
                        { "peer_name", tbPeer.Text.Trim() }, { "peer_source", tbSrc.Text.Trim() }
                    }, null)) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void DeleteSelectedPeer()
        {
            int idx = SelectedIndex(_dgPeers, _peerItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a peer first.", "GameVault"); return; }
            ApiAction("POST", "/api/agent/friends/peer/" + GvJson.Int(_peerItems[idx], "peer_id", 0) + "/delete", new Dictionary<string, object>(), null);
        }

        private void BuyFounderPassInBrowser()
        {
            if (_bridge.Api == null) return;
            Cursor = Cursors.WaitCursor;
            try
            {
                var res = _bridge.Api.Request("POST", "/api/agent/billing/checkout", new Dictionary<string, object>());
                if (res != null && GvJson.Bool(res, "ok"))
                {
                    string url = GvJson.Str(res, "checkout_url");
                    if (!string.IsNullOrEmpty(url))
                    {
                        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                        return;
                    }
                }
                string err = res != null ? GvJson.Str(res, "error") : _bridge.Api.LastError;
                MessageBox.Show(this, string.IsNullOrEmpty(err) ? "Could not start checkout." : err, "Founder's Pass", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally { Cursor = Cursors.Default; }
        }

        private void ShowEditProfileDialog()
        {
            var ov = _bridge.ReadRawOverview();
            var usr = ov != null ? GvJson.Dict(ov, "user") : null;
            if (usr == null) return;
            using (var dlg = GvModal.CreateDialog("Edit Profile", 380, 260))
            {
                int y = 14;
                var tbFirst = GvModal.AddTextRow(dlg, ref y, "First Name", GvJson.Str(usr, "first_name"));
                var tbLast = GvModal.AddTextRow(dlg, ref y, "Last Name", GvJson.Str(usr, "last_name"));
                var tbEmail = GvModal.AddTextRow(dlg, ref y, "Email", GvJson.Str(usr, "email"));
                var okBtn = GvDarkTheme.MakeBtn("Save Profile", true); okBtn.Left = 240; okBtn.Top = y + 4;
                okBtn.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/account/profile", new Dictionary<string, object> {
                        { "first_name", tbFirst.Text.Trim() }, { "last_name", tbLast.Text.Trim() }, { "email", tbEmail.Text.Trim() }
                    }, "Profile updated.")) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void ShowChangePasswordDialog()
        {
            using (var dlg = GvModal.CreateDialog("Change Password", 380, 230))
            {
                int y = 14;
                var tbCur = GvModal.AddTextRow(dlg, ref y, "Current Password", "", true);
                var tbNew = GvModal.AddTextRow(dlg, ref y, "New Password (min 6 chars)", "", true);
                var okBtn = GvDarkTheme.MakeBtn("Update Password", true); okBtn.Left = 210; okBtn.Top = y + 6;
                okBtn.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/account/password", new Dictionary<string, object> {
                        { "current_password", tbCur.Text }, { "new_password", tbNew.Text }
                    }, "Password updated.")) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void ShowRigDialog(bool isEdit)
        {
            Dictionary<string, object> existing = null;
            if (isEdit)
            {
                int idx = SelectedIndex(_dgRigs, _rigItems.Count);
                if (idx < 0) { MessageBox.Show(this, "Select a rig first.", "GameVault"); return; }
                existing = _rigItems[idx];
            }
            using (var dlg = GvModal.CreateDialog(isEdit ? "Edit Hardware Rig" : "Add Hardware Rig", 420, 340))
            {
                int y = 14;
                var tbName = GvModal.AddTextRow(dlg, ref y, "Rig Name", existing != null ? GvJson.Str(existing, "rig_name") : "");
                var tbCpu = GvModal.AddTextRow(dlg, ref y, "CPU Model", existing != null ? GvJson.Str(existing, "cpu_model") : "");
                var tbGpu = GvModal.AddTextRow(dlg, ref y, "GPU Model", existing != null ? GvJson.Str(existing, "gpu_model") : "");
                var tbRam = GvModal.AddTextRow(dlg, ref y, "RAM (GB)", existing != null ? GvJson.Int(existing, "ram_gb", 16).ToString() : "16");
                var tbRes = GvModal.AddTextRow(dlg, ref y, "Resolutions (comma-separated: 720p,1080p,1440p,4K)", existing != null ? GvJson.Str(existing, "res") : "1080p,1440p");
                var okBtn = GvDarkTheme.MakeBtn("Save Rig", true); okBtn.Left = 280; okBtn.Top = y + 4;
                okBtn.Click += delegate
                {
                    var resList = new List<string>();
                    foreach (var part in tbRes.Text.Split(',')) { string s = part.Trim(); if (!string.IsNullOrEmpty(s)) resList.Add(s); }
                    var body = new Dictionary<string, object> {
                        { "rig_name", tbName.Text.Trim() }, { "cpu_model", tbCpu.Text.Trim() },
                        { "gpu_model", tbGpu.Text.Trim() }, { "ram_gb", tbRam.Text.Trim() }, { "resolutions", resList }
                    };
                    if (existing != null) body["rig_id"] = GvJson.Int(existing, "rig_id", 0);
                    if (ApiAction("POST", "/api/agent/account/rig/save", body, null)) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void DeleteSelectedRig()
        {
            int idx = SelectedIndex(_dgRigs, _rigItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a rig first.", "GameVault"); return; }
            ApiAction("POST", "/api/agent/account/rig/" + GvJson.Int(_rigItems[idx], "rig_id", 0) + "/delete", new Dictionary<string, object>(), null);
        }

        private void ShowAddIdentityDialog()
        {
            using (var dlg = GvModal.CreateDialog("Link Player Handle", 380, 260))
            {
                int y = 14;
                var tbPlat = GvModal.AddTextRow(dlg, ref y, "Platform / Store (e.g. Steam, Roblox, Riot)", "Steam");
                var tbName = GvModal.AddTextRow(dlg, ref y, "Player Handle / Username", "");
                var tbExt = GvModal.AddTextRow(dlg, ref y, "External ID (optional)", "");
                var okBtn = GvDarkTheme.MakeBtn("Link Handle", true); okBtn.Left = 240; okBtn.Top = y + 4;
                okBtn.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/account/identity/save", new Dictionary<string, object> {
                        { "platform_name", tbPlat.Text.Trim() }, { "player_name", tbName.Text.Trim() }, { "external_id", tbExt.Text.Trim() }
                    }, null)) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void DeleteSelectedIdentity()
        {
            int idx = SelectedIndex(_dgIdentities, _identityItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a player identity first.", "GameVault"); return; }
            ApiAction("POST", "/api/agent/account/identity/" + GvJson.Int(_identityItems[idx], "identity_id", 0) + "/delete", new Dictionary<string, object>(), null);
        }

        private void ShowAddRuleDialog()
        {
            using (var dlg = GvModal.CreateDialog("Add Custom Process Rule", 420, 420))
            {
                int y = 12;
                var tbExe = GvModal.AddTextRow(dlg, ref y, "Executable Name (e.g. game.exe)", "");
                var tbWin = GvModal.AddTextRow(dlg, ref y, "Window Title Match (optional)", "");
                var tbTitle = GvModal.AddTextRow(dlg, ref y, "Game Title", "");
                var tbDev = GvModal.AddTextRow(dlg, ref y, "Developer (optional)", "");
                var tbGen = GvModal.AddTextRow(dlg, ref y, "Genre", "Action");
                var cbPre = GvModal.AddComboRow(dlg, ref y, "Graphics Preset", new string[] { "Low", "Medium", "High", "Ultra", "Custom" }, "High");
                var okBtn = GvDarkTheme.MakeBtn("Save Rule", true); okBtn.Left = 280; okBtn.Top = y + 4;
                okBtn.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/rules/save", new Dictionary<string, object> {
                        { "exe", tbExe.Text.Trim() }, { "window_match", tbWin.Text.Trim() },
                        { "title", tbTitle.Text.Trim() }, { "developer", tbDev.Text.Trim() },
                        { "genre", tbGen.Text.Trim() }, { "graphics_preset", cbPre.SelectedItem.ToString() }
                    }, null)) dlg.Close();
                };
                dlg.Controls.Add(okBtn);
                dlg.ShowDialog(this);
            }
        }

        private void DeleteSelectedRule()
        {
            int idx = SelectedIndex(_dgRules, _ruleItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a rule first.", "GameVault"); return; }
            ApiAction("POST", "/api/agent/rules/" + GvJson.Str(_ruleItems[idx], "id") + "/delete", new Dictionary<string, object>(), null);
        }

        private void ToggleAdminEntitlement(string field)
        {
            int idx = SelectedIndex(_dgAdminUsers, _adminUserItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a user row first.", "GameVault Admin"); return; }
            var target = _adminUserItems[idx];
            int targetId = GvJson.Int(target, "user_id", 0);
            string fullName = (GvJson.Str(target, "first_name") + " " + GvJson.Str(target, "last_name")).Trim();
            if (targetId == 1 || targetId == 2 || fullName.Equals("Tyler Matheny", StringComparison.OrdinalIgnoreCase) || fullName.Equals("Tejas Jillella", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, fullName + " is a protected owner account — Admin and Founder's Pass cannot be removed.", "GameVault Admin", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ApiAction("POST", "/api/agent/admin/user/" + targetId + "/entitlement", new Dictionary<string, object> { { "field", field } }, null);
        }

        private void BanOrUnbanSelectedUser()
        {
            int idx = SelectedIndex(_dgAdminUsers, _adminUserItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a user row first.", "GameVault Admin"); return; }
            var target = _adminUserItems[idx];
            int targetId = GvJson.Int(target, "user_id", 0);
            string fullName = (GvJson.Str(target, "first_name") + " " + GvJson.Str(target, "last_name")).Trim();
            if (targetId == 1 || targetId == 2 || fullName.Equals("Tyler Matheny", StringComparison.OrdinalIgnoreCase) || fullName.Equals("Tejas Jillella", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, fullName + " is a protected owner account and cannot be banned.", "GameVault Admin", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ApiAction("POST", "/api/agent/admin/user/" + targetId + "/ban", new Dictionary<string, object>(), null);
        }

        private void RemoveSelectedUser()
        {
            int idx = SelectedIndex(_dgAdminUsers, _adminUserItems.Count);
            if (idx < 0) { MessageBox.Show(this, "Select a user row first.", "GameVault Admin"); return; }
            var target = _adminUserItems[idx];
            int targetId = GvJson.Int(target, "user_id", 0);
            string fullName = (GvJson.Str(target, "first_name") + " " + GvJson.Str(target, "last_name")).Trim();
            if (targetId == 1 || targetId == 2 || fullName.Equals("Tyler Matheny", StringComparison.OrdinalIgnoreCase) || fullName.Equals("Tejas Jillella", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, fullName + " is a protected owner account and cannot be removed.", "GameVault Admin", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (MessageBox.Show(this, "Permanently remove #" + targetId + " (" + fullName + ") and all its data?", "Confirm Remove Account", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;
            ApiAction("POST", "/api/agent/admin/user/" + targetId + "/delete", new Dictionary<string, object>(), "Account removed.");
        }

        private void ShowConnectBankDialog()
        {
            using (var dlg = GvModal.CreateDialog("Connect Bank Account or Debit Card", 450, 390))
            {
                var tabs = new TabControl { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9f, FontStyle.Bold) };

                var tBank = new TabPage("Bank Account") { BackColor = GvDarkTheme.Bg };
                int yb = 14;
                var tbBHolder = GvModal.AddTextRow(tBank, ref yb, "Account Holder Name", _bridge.UserName);
                var tbBName = GvModal.AddTextRow(tBank, ref yb, "Bank Name (e.g. Chase, Bank of America)", "");
                var tbBRouting = GvModal.AddTextRow(tBank, ref yb, "9-Digit Routing Number", "");
                var tbBAcct = GvModal.AddTextRow(tBank, ref yb, "Checking Account Number", "", true);
                var okBank = GvDarkTheme.MakeBtn("Connect Bank Account", true); okBank.Left = 240; okBank.Top = yb + 6;
                okBank.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/admin/bank/connect", new Dictionary<string, object> {
                        { "method_type", "bank_account" },
                        { "account_holder", tbBHolder.Text.Trim() },
                        { "institution_name", tbBName.Text.Trim() },
                        { "account_or_card_number", tbBAcct.Text.Trim() },
                        { "detail_hint", tbBRouting.Text.Trim() }
                    }, "Bank account connected!")) dlg.Close();
                };
                tBank.Controls.Add(okBank);

                var tDebit = new TabPage("Debit Card") { BackColor = GvDarkTheme.Bg };
                int yd = 14;
                var tbDHolder = GvModal.AddTextRow(tDebit, ref yd, "Card Holder Name", _bridge.UserName);
                var tbDName = GvModal.AddTextRow(tDebit, ref yd, "Card / Bank Name (e.g. Visa Debit)", "");
                var tbDNum = GvModal.AddTextRow(tDebit, ref yd, "Debit Card Number", "", true);
                var tbDExp = GvModal.AddTextRow(tDebit, ref yd, "Expiration (MM/YY)", "");
                var tbDCvv = GvModal.AddTextRow(tDebit, ref yd, "Security Code (CVV)", "", true);
                var okDebit = GvDarkTheme.MakeBtn("Connect Debit Card", true); okDebit.Left = 250; okDebit.Top = yd + 6;
                okDebit.Click += delegate
                {
                    if (ApiAction("POST", "/api/agent/admin/bank/connect", new Dictionary<string, object> {
                        { "method_type", "debit_card" },
                        { "account_holder", tbDHolder.Text.Trim() },
                        { "institution_name", tbDName.Text.Trim() },
                        { "account_or_card_number", tbDNum.Text.Trim() },
                        { "detail_hint", tbDExp.Text.Trim() },
                        { "security_code", tbDCvv.Text.Trim() }
                    }, "Debit card connected!")) dlg.Close();
                };
                tDebit.Controls.Add(okDebit);

                tabs.TabPages.AddRange(new TabPage[] { tBank, tDebit });
                dlg.Controls.Add(tabs);
                dlg.ShowDialog(this);
            }
        }

        private void PullAdminPayout()
        {
            if (MessageBox.Show(this, "Pull your available Stripe USD balance to your connected bank account?", "Confirm Payout", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ApiAction("POST", "/api/agent/admin/payout", new Dictionary<string, object>(), "Payout submitted to your bank account!");
            if (MessageBox.Show(this, "Pull your available 50% share to your connected Bank Account or Debit Card?", "Confirm Payout", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ApiAction("POST", "/api/agent/admin/payout", new Dictionary<string, object>(), "Your 50% share payout was submitted!");
        }

        private void RefreshAdminUsersGrid()
        {
            var ov = _bridge.ReadRawOverview();
            if (ov == null || !_isAdmin) return;
            string qTxt = (_txtAdminSearch != null ? _txtAdminSearch.Text : "").Trim().ToLowerInvariant();
            _adminUserItems.Clear();
            var admRows = new List<string[]>();
            foreach (object ao in GvJson.Arr(ov, "admin_users"))
            {
                var au = ao as Dictionary<string, object>; if (au == null) continue;
                string fullName = (GvJson.Str(au, "first_name") + " " + GvJson.Str(au, "last_name")).Trim();
                string email = GvJson.Str(au, "email");
                string idStr = "#" + GvJson.Int(au, "user_id", 0);
                if (!string.IsNullOrEmpty(qTxt) &&
                    fullName.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0 &&
                    email.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0 &&
                    idStr.IndexOf(qTxt, StringComparison.Ordinal) < 0)
                    continue;
                _adminUserItems.Add(au);
                admRows.Add(new string[] {
                    idStr, fullName, email,
                    GvJson.Bool(au, "has_founder_pass") ? "Founder" : "Free",
                    GvJson.Bool(au, "is_admin") ? "Yes" : "No",
                    GvJson.Bool(au, "has_founder_pass") ? "Unlocked" : "Locked",
                    GvJson.Bool(au, "is_banned") ? "Banned" : "Active",
                    GvJson.Int(au, "rigs", 0).ToString(),
                    GvJson.Int(au, "entries", 0).ToString()
                });
            }
            GvDarkTheme.PopulateGrid(_dgAdminUsers, admRows);
        }

        private void RefreshFriendsAndPeersGrids()
        {
            var ov = _bridge.ReadRawOverview();
            if (ov == null) return;
            string qTxt = (_txtFriendSearch != null ? _txtFriendSearch.Text : "").Trim().ToLowerInvariant();

            _friendItems.Clear();
            var fRows = new List<string[]>();
            foreach (object fo in GvJson.Arr(ov, "friends"))
            {
                var fr = fo as Dictionary<string, object>; if (fr == null) continue;
                string nm = (GvJson.Str(fr, "first_name") + " " + GvJson.Str(fr, "last_name")).Trim();
                string handles = GvJson.Str(fr, "handles");
                string email = GvJson.Str(fr, "email");
                if (!string.IsNullOrEmpty(qTxt) &&
                    nm.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0 &&
                    handles.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0 &&
                    email.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0)
                    continue;
                _friendItems.Add(fr);
                fRows.Add(new string[] {
                    nm, GvJson.Str(fr, "status"), handles,
                    GvJson.Int(fr, "entries_count", 0).ToString(), string.Format("{0:0.0} h", GvJson.Dbl(fr, "hours_total", 0))
                });
            }
            GvDarkTheme.PopulateGrid(_dgFriends, fRows);

            _peerItems.Clear();
            var pRows = new List<string[]>();
            foreach (object po in GvJson.Arr(ov, "peers"))
            {
                var pr = po as Dictionary<string, object>; if (pr == null) continue;
                string pn = GvJson.Str(pr, "peer_name");
                string gt = GvText.CleanGameTitle(GvJson.Str(pr, "game_title"), "");
                string mn = GvJson.Str(pr, "matched_name");
                if (!string.IsNullOrEmpty(qTxt) &&
                    pn.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0 &&
                    gt.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0 &&
                    mn.ToLowerInvariant().IndexOf(qTxt, StringComparison.Ordinal) < 0)
                    continue;
                _peerItems.Add(pr);
                pRows.Add(new string[] {
                    pn, gt, GvJson.Str(pr, "storefront"), GvJson.Str(pr, "peer_source"),
                    string.IsNullOrEmpty(mn) ? "-" : mn
                });
            }
            GvDarkTheme.PopulateGrid(_dgPeers, pRows);
        }

        private void ShowSearchAccountsDialog()
        {
            if (_bridge.Api == null) return;
            using (var dlg = GvModal.CreateDialog("Search GameVault Accounts", 640, 440))
            {
                var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 42, BackColor = GvDarkTheme.Card, Padding = new Padding(8, 6, 8, 6) };
                var tbQ = new TextBox { Width = 280, BackColor = GvDarkTheme.Bg, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 4, 8, 0) };
                var btnGo = GvDarkTheme.MakeBtn("Search", true);
                var btnAdd = GvDarkTheme.MakeBtn("+ Add Selected as Friend", false);
                top.Controls.AddRange(new Control[] { tbQ, btnGo, btnAdd });

                var dg = GvDarkTheme.MakeGrid(new string[] { "ID", "Name", "Email", "Handles", "Games", "Tier" }, new int[] { 8, 22, 26, 22, 10, 12 });
                var foundUsers = new List<Dictionary<string, object>>();

                Action doSearch = delegate
                {
                    var res = _bridge.Api.Request("GET", "/api/agent/users/search?q=" + Uri.EscapeDataString(tbQ.Text.Trim()), null);
                    foundUsers.Clear();
                    var rows = new List<string[]>();
                    if (res != null && GvJson.Bool(res, "ok"))
                    {
                        foreach (object uo in GvJson.Arr(res, "users"))
                        {
                            var u = uo as Dictionary<string, object>; if (u == null) continue;
                            foundUsers.Add(u);
                            rows.Add(new string[] {
                                "#" + GvJson.Int(u, "user_id", 0),
                                (GvJson.Str(u, "first_name") + " " + GvJson.Str(u, "last_name")).Trim(),
                                GvJson.Str(u, "email"),
                                GvJson.Str(u, "handles"),
                                GvJson.Int(u, "game_count", 0).ToString(),
                                GvJson.Bool(u, "has_founder_pass") ? "Founder" : "Free"
                            });
                        }
                    }
                    GvDarkTheme.PopulateGrid(dg, rows);
                };

                btnGo.Click += delegate { doSearch(); };
                tbQ.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; doSearch(); } };
                btnAdd.Click += delegate
                {
                    int idx = SelectedIndex(dg, foundUsers.Count);
                    if (idx < 0) { MessageBox.Show(dlg, "Select an account first.", "GameVault"); return; }
                    if (ApiAction("POST", "/api/agent/friends/add", new Dictionary<string, object> {
                        { "friend_user_id", GvJson.Int(foundUsers[idx], "user_id", 0) }
                    }, "Added friend!")) dlg.Close();
                };

                dlg.Controls.AddRange(new Control[] { dg, top });
                doSearch();
                dlg.ShowDialog(this);
            }
        }

        private void OpenUpdatesPage()
        {
            string baseUrl = (_bridge.PublicUrl ?? GvConst.DefaultServerUrl).Trim().TrimEnd('/');
            try { Process.Start(new ProcessStartInfo(baseUrl + "/monitor") { UseShellExecute = true }); } catch { }
        }

        private void CheckForUpdatesFromSite()
        {
            if (_bridge.Api == null)
            {
                if (MessageBox.Show(this, "API client is not ready yet.\n\nOpen the website download page to grab the latest update?", "GameVault Updates", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    OpenUpdatesPage();
                return;
            }
            Cursor = Cursors.WaitCursor;
            try
            {
                var ver = _bridge.Api.Request("GET", "/api/agent/version", null);
                if (ver == null || !GvJson.Bool(ver, "ok"))
                {
                    if (MessageBox.Show(this, "Could not reach " + _bridge.PublicUrl + " to check for updates.\n\nOpen the download page on the website instead?", "GameVault Updates", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                        OpenUpdatesPage();
                    return;
                }
                string rSha = GvJson.Str(ver, "windows_sha256");
                string rUrl = GvJson.Str(ver, "windows_url");
                string rVer = GvJson.Str(ver, "version");
                if (string.IsNullOrEmpty(rVer)) rVer = GvConst.AppVersion;
                string localSha = GvUpdater.ComputeBasePeSha256File(_bridge.SelfPath);

                if (string.IsNullOrEmpty(rSha))
                {
                    if (MessageBox.Show(this, "The server did not publish an auto-update package.\n\nOpen the download page on the website?", "GameVault Updates", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                        OpenUpdatesPage();
                    return;
                }
                if (!string.IsNullOrEmpty(localSha) && string.Equals(rSha, localSha, StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this, string.Format("You are up to date (v{0}).\nServer: {1}\nSHA-256: {2}...", rVer, _bridge.PublicUrl, rSha.Substring(0, Math.Min(12, rSha.Length))), "GameVault Updates", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                if (MessageBox.Show(this, string.Format("A newer companion build is available on {0} (v{1}).\n\nDownload and install now? The app will restart automatically.", _bridge.PublicUrl, rVer), "Update Available", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                {
                    return;
                }
                if (GvUpdater.TryDownloadAndStage(_bridge.Api, _bridge.SelfPath, rSha, rUrl))
                {
                    GvWindowsIntegration.RegisterAutoStartupAndShortcuts(_bridge.SelfPath, _bridge.UserName);
                    _bridge.RestartArgsAfterUpdate = "--show-ui --post-update --wait-pid " + Process.GetCurrentProcess().Id;
                    _bridge.RequestExit();
                }
                else
                {
                    if (MessageBox.Show(this, "Auto-update failed to download or verify the update.\n\nOpen the website download page to install manually?", "GameVault Updates", MessageBoxButtons.YesNo, MessageBoxIcon.Error) == DialogResult.Yes)
                        OpenUpdatesPage();
                }
            }
            finally { Cursor = Cursors.Default; }
        }
    }

    internal static class GvWindowsIntegration
    {
        public static bool IsStartupRegistered()
        {
            try
            {
                using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    string v = rk != null ? Convert.ToString(rk.GetValue("GameVaultLiveMonitor") ?? "") : "";
                    if (!string.IsNullOrEmpty(v) && v.IndexOf("GameVaultCompanion.exe", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            catch { }
            return false;
        }

        public static void CreateShortcut(string lnkPath, string targetExe, string args, string desc)
        {
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return;
                object sh = Activator.CreateInstance(t);
                object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnkPath });
                Type st = sc.GetType();
                st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { targetExe });
                st.InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { args });
                st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { Path.GetDirectoryName(targetExe) });
                st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { desc });
                st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { targetExe + ",0" });
                st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
            }
            catch { }
        }

        public static void UpdateScheduledTaskToExe(string exePath)
        {
            try
            {
                Type tsType = Type.GetTypeFromProgID("Schedule.Service");
                if (tsType == null) return;
                object svc = Activator.CreateInstance(tsType);
                tsType.InvokeMember("Connect", BindingFlags.InvokeMethod, null, svc, null);
                object folder = tsType.InvokeMember("GetFolder", BindingFlags.InvokeMethod, null, svc, new object[] { "\\" });
                object td = tsType.InvokeMember("NewTask", BindingFlags.InvokeMethod, null, svc, new object[] { 0 });
                Type tdType = td.GetType();

                object settings = tdType.InvokeMember("Settings", BindingFlags.GetProperty, null, td, null);
                Type stType = settings.GetType();
                stType.InvokeMember("DisallowStartIfOnBatteries", BindingFlags.SetProperty, null, settings, new object[] { false });
                stType.InvokeMember("StopIfGoingOnBatteries", BindingFlags.SetProperty, null, settings, new object[] { false });
                stType.InvokeMember("ExecutionTimeLimit", BindingFlags.SetProperty, null, settings, new object[] { "PT0S" });

                string curUser = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
                object principal = tdType.InvokeMember("Principal", BindingFlags.GetProperty, null, td, null);
                Type prType = principal.GetType();
                prType.InvokeMember("LogonType", BindingFlags.SetProperty, null, principal, new object[] { 3 });
                prType.InvokeMember("UserId", BindingFlags.SetProperty, null, principal, new object[] { curUser });

                object triggers = tdType.InvokeMember("Triggers", BindingFlags.GetProperty, null, td, null);
                object trig = triggers.GetType().InvokeMember("Create", BindingFlags.InvokeMethod, null, triggers, new object[] { 9 }); // TASK_TRIGGER_LOGON
                trig.GetType().InvokeMember("UserId", BindingFlags.SetProperty, null, trig, new object[] { curUser });

                object actions = tdType.InvokeMember("Actions", BindingFlags.GetProperty, null, td, null);
                object act = actions.GetType().InvokeMember("Create", BindingFlags.InvokeMethod, null, actions, new object[] { 0 }); // TASK_ACTION_EXEC
                act.GetType().InvokeMember("Path", BindingFlags.SetProperty, null, act, new object[] { exePath });
                act.GetType().InvokeMember("Arguments", BindingFlags.SetProperty, null, act, new object[] { "--tray" });

                folder.GetType().InvokeMember("RegisterTaskDefinition", BindingFlags.InvokeMethod, null, folder,
                    new object[] { "GameVaultLiveMonitor", td, 6, null, null, 3 });
            }
            catch { }
        }

        public static void RegisterAutoStartupAndShortcuts(string exePath, string userName)
        {
            try
            {
                using (var rk = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (rk != null) rk.SetValue("GameVaultLiveMonitor", "\"" + exePath + "\" --tray");
                }
                UpdateScheduledTaskToExe(exePath);
                string desc = "GameVault Live Monitor & Desktop Companion (" + (string.IsNullOrEmpty(userName) ? "Player" : userName) + ")";
                CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "GameVault Companion.lnk"), exePath, "--show-ui", desc);
                CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "GameVault Companion.lnk"), exePath, "--show-ui", desc);
            }
            catch { }
        }

        public static void StopLegacyAgents(int exceptPid)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("GameVaultCompanion"))
                {
                    if (p.Id != exceptPid) { try { p.Kill(); p.WaitForExit(1500); } catch { } }
                }
                using (var s = new ManagementObjectSearcher("SELECT ProcessId, Name, CommandLine FROM Win32_Process WHERE Name='powershell.exe' OR Name='pwsh.exe'"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        string cl = Convert.ToString(o["CommandLine"] ?? "");
                        int pid = Convert.ToInt32(o["ProcessId"]);
                        if (pid != exceptPid && Regex.IsMatch(cl, @"-File\s+[""']?[^""']*windows_monitor\.ps1", RegexOptions.IgnoreCase))
                        {
                            try { Process.GetProcessById(pid).Kill(); } catch { }
                        }
                    }
                }
            }
            catch { }
        }
    }

    internal static class GvUpdater
    {
        public static int GetBasePeLength(byte[] raw)
        {
            if (raw == null || raw.Length < 14) return raw == null ? 0 : raw.Length;
            if (Encoding.ASCII.GetString(raw, raw.Length - 8, 8) != GvConst.OverlayMagic) return raw.Length;
            int len = BitConverter.ToInt32(raw, raw.Length - 12);
            if (len <= 0 || len > 65536 || 12 + len > raw.Length) return raw.Length;
            return raw.Length - (12 + len);
        }

        public static string ComputeBasePeSha256Bytes(byte[] raw)
        {
            if (raw == null || raw.Length < 256) return "";
            int baseLen = GetBasePeLength(raw);
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(raw, 0, baseLen);
                var sb = new StringBuilder(64);
                foreach (byte b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        public static string ComputeBasePeSha256File(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
                return ComputeBasePeSha256Bytes(File.ReadAllBytes(path));
            }
            catch { return ""; }
        }

        public static void CleanupOldFiles(string selfPath)
        {
            try
            {
                string dir = string.IsNullOrEmpty(selfPath) ? GvConfig.LocalDir : Path.GetDirectoryName(selfPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    foreach (string pat in new string[] { "*.old.exe", "*.update.exe" })
                    {
                        foreach (string f in Directory.GetFiles(dir, pat))
                        {
                            try { File.Delete(f); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        public static bool TryDownloadAndStage(GvApiClient api, string selfPath, string expectedSha256, string downloadUrl)
        {
            if (string.IsNullOrEmpty(selfPath) || string.IsNullOrEmpty(expectedSha256)) return false;
            byte[] data = api.DownloadBytes(string.IsNullOrEmpty(downloadUrl) ? "/api/agent/update/windows.exe" : downloadUrl);
            if (data == null || data.Length < 4096 || data[0] != (byte)'M' || data[1] != (byte)'Z') return false;
            string actualSha = ComputeBasePeSha256Bytes(data);
            if (!string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase)) return false;

            string tmpPath = selfPath + ".update.exe";
            string oldPath = selfPath + ".old.exe";
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
                File.WriteAllBytes(tmpPath, data);
                if (File.Exists(oldPath)) File.Delete(oldPath);
                File.Move(selfPath, oldPath);
                try
                {
                    File.Move(tmpPath, selfPath);
                    return true;
                }
                catch
                {
                    try { if (!File.Exists(selfPath) && File.Exists(oldPath)) File.Move(oldPath, selfPath); } catch { }
                    return false;
                }
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                return false;
            }
        }
    }

    internal static class Program
    {
        private static int GetPendingQueueCount()
        {
            try
            {
                if (!File.Exists(GvConfig.PendingPath)) return 0;
                int c = 0;
                foreach (string ln in File.ReadAllLines(GvConfig.PendingPath, Encoding.UTF8))
                    if (!string.IsNullOrEmpty(ln.Trim())) c++;
                return c;
            }
            catch { return 0; }
        }

        private static void QueueOfflineSession(Dictionary<string, object> payload)
        {
            try
            {
                Directory.CreateDirectory(GvConfig.LocalDir);
                File.AppendAllText(GvConfig.PendingPath, GvJson.Serialize(payload) + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        private static void FlushPendingSessions(GvApiClient api)
        {
            if (!File.Exists(GvConfig.PendingPath)) return;
            try
            {
                var lines = File.ReadAllLines(GvConfig.PendingPath, Encoding.UTF8);
                var keep = new List<string>();
                foreach (string raw in lines)
                {
                    string ln = (raw ?? "").Trim();
                    if (string.IsNullOrEmpty(ln)) continue;
                    var obj = GvJson.ParseDict(ln);
                    var res = obj != null ? api.Request("POST", "/api/agent/session", obj) : null;
                    if (res == null || !GvJson.Bool(res, "ok")) keep.Add(ln);
                }
                if (keep.Count == 0) File.Delete(GvConfig.PendingPath);
                else File.WriteAllLines(GvConfig.PendingPath, keep.ToArray(), Encoding.UTF8);
            }
            catch { }
        }

        private static List<Dictionary<string, object>> CollectStats(GvDetectedGame det, GvEtwFpsTracker etw, GvTelemetrySnap snap, string defPlayer, out string playerOut, out List<Dictionary<string, object>> peersOut)
        {
            var stats = new List<Dictionary<string, object>>();
            peersOut = new List<Dictionary<string, object>>();
            string pNameLocal = defPlayer ?? "";

            Action<string, string, object, string, string, string> push = delegate(string k, string lbl, object val, string unit, string cat, string src)
            {
                stats.Add(new Dictionary<string, object>
                {
                    { "stat_key", k }, { "stat_label", lbl }, { "stat_value", Convert.ToString(val, CultureInfo.InvariantCulture) },
                    { "stat_unit", unit }, { "category", cat }, { "source", src }, { "player_name", pNameLocal }
                });
            };

            var fpsDetails = etw.GetFrameDetails(det.Pid);
            if (fpsDetails != null)
            {
                double v;
                if (fpsDetails.TryGetValue("one_percent_low_fps", out v)) push("one_percent_low_fps", "1% Low FPS", v, "fps", "Performance", "ETW DXGI/DxgKrnl");
                if (fpsDetails.TryGetValue("min_fps", out v)) push("min_fps", "Min FPS", v, "fps", "Performance", "ETW DXGI/DxgKrnl");
                if (fpsDetails.TryGetValue("max_fps", out v)) push("max_fps", "Max FPS", v, "fps", "Performance", "ETW DXGI/DxgKrnl");
                if (fpsDetails.TryGetValue("avg_frametime_ms", out v)) push("avg_frametime_ms", "Avg Frame Time", v, "ms", "Performance", "ETW DXGI/DxgKrnl");
                if (fpsDetails.TryGetValue("p99_frametime_ms", out v)) push("p99_frametime_ms", "P99 Frame Time", v, "ms", "Performance", "ETW DXGI/DxgKrnl");
            }
            try
            {
                using (var pr = Process.GetProcessById(det.Pid))
                {
                    push("process_ram_mb", "Process RAM", Math.Round(pr.WorkingSet64 / 1048576.0, 1), "MB", "Performance", "Win32 Process");
                    push("peak_ram_mb", "Peak Process RAM", Math.Round(pr.PeakWorkingSet64 / 1048576.0, 1), "MB", "Performance", "Win32 Process");
                    push("process_threads", "Active Threads", pr.Threads.Count, "", "Engine", "Win32 Process");
                }
            }
            catch { }
            if (det.Titles.Count > 0 && !string.IsNullOrEmpty(det.Titles[0]))
            {
                push("window_title", "Window Title", det.Titles[0], "", "World", "Window Probe");
            }
            if (!string.IsNullOrEmpty(pNameLocal))
            {
                push("active_player", "Active Player", pNameLocal, "", "Identity", "Player Identity");
            }
            playerOut = pNameLocal;
            return stats;
        }

        [STAThread]
        static int Main(string[] args)
        {
            try
            {
                try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288; }
                catch { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; }
            }
            catch { }

            bool flagOnce = false, flagTray = false, flagShowUi = false, flagNoInstall = false;
            int waitPid = 0;
            for (int ai = 0; ai < args.Length; ai++)
            {
                string a = (args[ai] ?? "").Trim().ToLowerInvariant();
                if (a == "--once") flagOnce = true;
                else if (a == "--tray" || a == "-trayonly") flagTray = true;
                else if (a == "--show-ui" || a == "-showui") flagShowUi = true;
                else if (a == "--no-install") flagNoInstall = true;
                else if (a == "--wait-pid" && ai + 1 < args.Length) { int.TryParse(args[++ai], out waitPid); }
            }

            if (waitPid > 0)
            {
                try
                {
                    using (var oldProc = Process.GetProcessById(waitPid))
                    {
                        if (!oldProc.HasExited) oldProc.WaitForExit(10000);
                    }
                }
                catch { Thread.Sleep(400); }
            }

            string selfPath = Assembly.GetExecutingAssembly().Location;
            GvUpdater.CleanupOldFiles(selfPath);
            GvConfig overlayCfg = GvConfig.ReadOverlay(selfPath);
            GvConfig savedCfg = GvConfig.LoadSaved();
            bool runningFromInstallDir = string.Equals(
                Path.GetFullPath(selfPath),
                Path.GetFullPath(GvConfig.InstalledExePath),
                StringComparison.OrdinalIgnoreCase);

            // If launched directly from Downloads (outside %LOCALAPPDATA%\GameVault), self-install & run installed copy cleanly
            if (!flagOnce && !flagNoInstall && !runningFromInstallDir)
            {
                try
                {
                    Directory.CreateDirectory(GvConfig.LocalDir);
                    if (overlayCfg != null && !string.IsNullOrEmpty(overlayCfg.AgentKey))
                    {
                        overlayCfg.Save();
                        savedCfg = overlayCfg;
                    }
                    else if (savedCfg == null)
                    {
                        // Need account link first before installing into tray
                        Application.EnableVisualStyles();
                        Application.SetCompatibleTextRenderingDefault(false);
                        using (var dlg = new GvSignInForm(GvConst.DefaultServerUrl))
                        {
                            if (dlg.ShowDialog() != DialogResult.OK || dlg.ResultConfig == null) return 0;
                            dlg.ResultConfig.Save();
                            savedCfg = dlg.ResultConfig;
                        }
                    }

                    GvWindowsIntegration.StopLegacyAgents(Process.GetCurrentProcess().Id);
                    Thread.Sleep(250);
                    try { if (File.Exists(GvConfig.CachePath)) File.Delete(GvConfig.CachePath); } catch { }
                    File.Copy(selfPath, GvConfig.InstalledExePath, true);
                    GvWindowsIntegration.RegisterAutoStartupAndShortcuts(GvConfig.InstalledExePath, savedCfg != null ? savedCfg.UserName : "Player");
                    Process.Start(new ProcessStartInfo(GvConfig.InstalledExePath, flagTray ? "--tray" : "--show-ui") { UseShellExecute = false });
                    return 0;
                }
                catch
                {
                    // Fall back to running directly if copy/self-install was restricted
                }
            }

            string restartArgsAfterExit = null;
            bool createdNew;
            using (var mutex = new Mutex(true, GvConst.MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    if (!flagOnce && (flagShowUi || !flagTray))
                    {
                        try
                        {
                            using (var ev = EventWaitHandle.OpenExisting(GvConst.ShowEventName)) { ev.Set(); }
                        }
                        catch { }
                    }
                    return 0;
                }

                var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, GvConst.ShowEventName);
                GvConfig activeCfg = savedCfg ?? overlayCfg;
                if ((activeCfg == null || string.IsNullOrEmpty(activeCfg.AgentKey)) && !flagOnce)
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    using (var dlg = new GvSignInForm(activeCfg != null ? activeCfg.ServerUrl : GvConst.DefaultServerUrl))
                    {
                        if (dlg.ShowDialog() != DialogResult.OK || dlg.ResultConfig == null) return 0;
                        dlg.ResultConfig.Save();
                        activeCfg = dlg.ResultConfig;
                    }
                }
                if (activeCfg == null) activeCfg = new GvConfig();

                var api = new GvApiClient(activeCfg.ServerUrl, activeCfg.AgentKey);
                var specs = GvHardwareScanner.GetComputerSpecs();
                var etw = new GvEtwFpsTracker();
                bool etwOk = etw.Start();
                var sampler = new GvPerfSampler();
                var snap0 = sampler.Sample();
                var readiness = new Dictionary<string, object>
                {
                    { "perf_counters", snap0.PerfCounters },
                    { "vram_counters", snap0.VramCounters },
                    { "etw_fps", etwOk },
                    { "etw_error", etwOk ? null : (object)etw.LastError }
                };

                var installedGames = GvHardwareScanner.ScanInstalledGames();
                var playerIdentities = GvHardwareScanner.ScanPlayerIdentities();
                var gamesPayload = new List<Dictionary<string, object>>();
                foreach (var ig in installedGames) gamesPayload.Add(ig.ToDict());

                string rigName = Convert.ToString(specs["rig_name"]);
                api.Request("POST", "/api/agent/register-rig", new Dictionary<string, object>
                {
                    { "specs", specs }, { "readiness", readiness }, { "player_identities", playerIdentities }, { "rig_name", rigName }
                });
                api.Request("POST", "/api/agent/installed-games", new Dictionary<string, object>
                {
                    { "games", gamesPayload }, { "player_identities", playerIdentities }, { "discovered_stats", new object[0] }, { "rig_name", rigName }
                });

                if (flagOnce)
                {
                    etw.Dispose();
                    showEvent.Dispose();
                    return 0;
                }

                // Initialize WinForms tray & Companion UI on STA thread
                var bridge = new GvUiBridge();
                bridge.PublicUrl = api.ServerUrl;
                bridge.UserName = activeCfg.UserName;
                bridge.ThisRigName = rigName;
                bridge.StartupEnabled = GvWindowsIntegration.IsStartupRegistered();

                bool startVisible = flagShowUi || !flagTray;
                GvCompanionForm mainForm = null;
                GvOverlayForm overlayForm = null;
                var uiThread = new Thread((ThreadStart)delegate
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);

                    Icon appIco = null;
                    try { appIco = Icon.ExtractAssociatedIcon(selfPath); } catch { }
                    if (appIco == null) appIco = GvDarkTheme.CreateGamepadIcon(GvDarkTheme.Green);
                    Icon iconIdle = GvDarkTheme.CreateGamepadIcon(GvDarkTheme.Green);
                    Icon iconPlay = GvDarkTheme.CreateGamepadIcon(GvDarkTheme.Accent);
                    Icon iconOff = GvDarkTheme.CreateGamepadIcon(GvDarkTheme.Red);

                    Action openWeb = delegate
                    {
                        try { Process.Start(new ProcessStartInfo(bridge.PublicUrl) { UseShellExecute = true }); } catch { }
                    };
                    Action showMain = delegate
                    {
                        if (mainForm == null || mainForm.IsDisposed) return;
                        if (!mainForm.Visible) mainForm.Show();
                        if (mainForm.WindowState == FormWindowState.Minimized) mainForm.WindowState = FormWindowState.Normal;
                        mainForm.Activate();
                    };
                    Action toggleOverlay = delegate
                    {
                        if (overlayForm == null || overlayForm.IsDisposed) return;
                        if (overlayForm.Visible) overlayForm.Hide();
                        else { overlayForm.Show(); overlayForm.BringToFront(); }
                    };

                    bridge.Api = api;
                    bridge.SelfPath = selfPath;
                    mainForm = new GvCompanionForm(bridge, appIco, toggleOverlay, openWeb);
                    overlayForm = new GvOverlayForm(showMain);

                    bool shownTip = false;
                    var tray = new NotifyIcon { Icon = iconIdle, Text = "GameVault Companion", Visible = true };
                    tray.DoubleClick += delegate { showMain(); };

                    mainForm.FormClosing += delegate(object s, FormClosingEventArgs e)
                    {
                        if (e.CloseReason == CloseReason.UserClosing && !bridge.IsExitRequested())
                        {
                            e.Cancel = true;
                            mainForm.Hide();
                            if (!shownTip)
                            {
                                shownTip = true;
                                try { tray.ShowBalloonTip(2500, "GameVault Keeps Recording", "Running in your System Tray. Click anytime to view live stats across all PCs.", ToolTipIcon.Info); } catch { }
                            }
                        }
                    };

                    var ctx = new ContextMenuStrip();
                    ctx.Items.Add("Open Desktop Companion", null, delegate { showMain(); });
                    ctx.Items.Add("Toggle Mini FPS Overlay", null, delegate { toggleOverlay(); });
                    ctx.Items.Add("Scan Installed Games", null, delegate { bridge.RequestScan(); });
                    ctx.Items.Add("Open Public Website", null, delegate { openWeb(); });
                    ctx.Items.Add("Switch Account", null, delegate { bridge.RequestSwitchAccount(); });
                    ctx.Items.Add(new ToolStripSeparator());
                    ctx.Items.Add("Exit GameVault Companion", null, delegate { bridge.RequestExit(); Application.ExitThread(); });
                    tray.ContextMenuStrip = ctx;

                    long lastLv = -1, lastOv = -1;
                    var uiTimer = new System.Windows.Forms.Timer { Interval = 400 };
                    uiTimer.Tick += delegate
                    {
                        if (bridge.IsExitRequested()) { uiTimer.Stop(); tray.Visible = false; Application.ExitThread(); return; }
                        if (showEvent.WaitOne(0)) showMain();
                        if (bridge.ConsumeSwitchAccount())
                        {
                            using (var dlg = new GvSignInForm(api.ServerUrl))
                            {
                                if (dlg.ShowDialog() == DialogResult.OK && dlg.ResultConfig != null)
                                {
                                    dlg.ResultConfig.Save();
                                    api.ServerUrl = dlg.ResultConfig.ServerUrl;
                                    api.AgentKey = dlg.ResultConfig.AgentKey;
                                    bridge.PublicUrl = api.ServerUrl;
                                    bridge.UserName = dlg.ResultConfig.UserName;
                                    bridge.RequestScan();
                                    bridge.RequestRefresh();
                                }
                            }
                        }

                        long lv; string url, un, sr, ls, bn, gt, gs, fp, cp, gp, vr, el, sp, rd;
                        bool co, pl, se; int pq; List<string[]> lsRows;
                        bridge.ReadLiveSnapshot(out lv, out url, out un, out sr, out co, out pl, out se, out pq, out ls,
                            out bn, out gt, out gs, out fp, out cp, out gp, out vr, out el, out sp, out rd, out lsRows);
                        if (lv != lastLv)
                        {
                            lastLv = lv;
                            mainForm.ApplyLive(url, un, sr, co, pl, se, pq, ls, bn, gt, gs, fp, cp, gp, vr, el, sp, rd, lsRows);
                            tray.Icon = !co ? iconOff : (pl ? iconPlay : iconIdle);
                            string tip = pl ? string.Format("GameVault: {0} ({1})", gt, fp) : (co ? "GameVault | Cloud Recording" : "GameVault | Offline Queue");
                            tray.Text = tip.Length > 63 ? tip.Substring(0, 60) + "..." : tip;
                            overlayForm.UpdateText(pl ? string.Format("[REC] {0} | FPS {1} | CPU {2} | GPU {3}", gt, fp, cp, gp) : string.Format("GameVault | {0}", co ? "Cloud Ready" : "Offline"), pl);
                        }
                        long ov; string ovSr, idt; List<string> rc; List<string[]> libR, instR, sessR, statR, rigR, frR;
                        bridge.ReadOverviewSnapshot(out ov, out ovSr, out idt, out rc, out libR, out instR, out sessR, out statR, out rigR, out frR);
                        if (ov != lastOv)
                        {
                            lastOv = ov;
                            mainForm.ApplyOverview(ovSr, idt, rc, libR, instR, sessR, statR, rigR, frR);
                        }
                    };
                    uiTimer.Start();

                    if (startVisible)
                    {
                        mainForm.Shown += delegate { mainForm.Activate(); };
                        Application.Run(mainForm);
                    }
                    else
                    {
                        var handleForce = mainForm.Handle;
                        Application.Run();
                    }
                    tray.Visible = false;
                    tray.Dispose();
                    try { overlayForm.Dispose(); } catch { }
                });
                uiThread.SetApartmentState(ApartmentState.STA);
                uiThread.IsBackground = true;
                uiThread.Start();

                Dictionary<string, object> cachedOv = null;
                try { if (File.Exists(GvConfig.CachePath)) cachedOv = GvJson.ParseDict(File.ReadAllText(GvConfig.CachePath, Encoding.UTF8)); } catch { }

                object[] customRules = new object[0];
                object[] knownCatalog = new object[0];
                int lastHandledScanId = 0;
                DateTime lastConfigAt = DateTime.MinValue, lastScanAt = DateTime.UtcNow, lastOvAt = DateTime.MinValue, lastIdleAt = DateTime.MinValue, lastUpdateAttemptAt = DateTime.MinValue;
                string localBaseSha = GvUpdater.ComputeBasePeSha256File(selfPath);
                var streak = new Dictionary<int, int>();
                GvRunningSession current = null;

                Action<bool> syncOverview = delegate(bool force)
                {
                    if (force || (DateTime.UtcNow - lastOvAt).TotalSeconds >= 4)
                    {
                        var ov = api.Request("GET", "/api/agent/overview", null);
                        lastOvAt = DateTime.UtcNow;
                        if (ov != null && GvJson.Bool(ov, "ok"))
                        {
                            cachedOv = ov;
                            try { Directory.CreateDirectory(GvConfig.LocalDir); File.WriteAllText(GvConfig.CachePath, GvJson.Serialize(ov), Encoding.UTF8); } catch { }
                        }
                    }
                    if (cachedOv == null) return;

                    var usr = GvJson.Dict(cachedOv, "user");
                    string uLabel = usr != null ? (GvJson.Str(usr, "first_name") + " " + GvJson.Str(usr, "last_name")).Trim() : activeCfg.UserName;
                    var mon = GvJson.Dict(cachedOv, "monitor");
                    string selRig = mon != null ? GvJson.Str(mon, "selected_rig") : "";

                    var idNames = new List<string>();
                    foreach (object io in GvJson.Arr(cachedOv, "identities"))
                    {
                        var idd = io as Dictionary<string, object>;
                        if (idd != null) idNames.Add(GvJson.Str(idd, "platform_name") + ": " + GvJson.Str(idd, "player_name"));
                    }
                    string idTxt = idNames.Count > 0 ? ("Linked Handles: " + string.Join("  |  ", idNames.ToArray())) : "No player identities linked yet.";

                    var rigChoices = new List<string>();
                    var rigRows = new List<string[]>();
                    object[] srcRigs = mon != null && GvJson.Arr(mon, "known_rigs").Length > 0 ? GvJson.Arr(mon, "known_rigs") : GvJson.Arr(cachedOv, "rigs");
                    foreach (object ro in srcRigs)
                    {
                        var r = ro as Dictionary<string, object>;
                        if (r == null) continue;
                        string rn = GvJson.Str(r, "rig_name");
                        if (!string.IsNullOrEmpty(rn) && !rigChoices.Contains(rn)) rigChoices.Add(rn);
                        bool rPlay = GvJson.Bool(r, "playing");
                        bool rOn = GvJson.Bool(r, "online");
                        string stTxt = rPlay
                            ? string.Format("PLAYING: {0} ({1:0} FPS)", GvText.CleanGameTitle(GvJson.Str(r, "active_title"), "Game"), GvJson.Dbl(r, "live_fps", 0))
                            : (rOn ? "Online (Idle)" : "Offline / Saved");
                        rigRows.Add(new string[] { rn, GvJson.Str(r, "cpu_model"), GvJson.Str(r, "gpu_model"), GvJson.Int(r, "ram_gb", 16) + " GB", GvJson.Str(r, "res"), GvJson.Int(r, "sessions", 0).ToString(), stTxt });
                    }

                    var libRows = new List<string[]>();
                    foreach (object lo in GvJson.Arr(cachedOv, "library"))
                    {
                        var l = lo as Dictionary<string, object>; if (l == null) continue;
                        int rat = GvJson.Int(l, "rating", 0);
                        libRows.Add(new string[] { GvText.CleanGameTitle(GvJson.Str(l, "title"), ""), GvJson.Str(l, "status"), string.Format("{0:0.0} h", GvJson.Dbl(l, "hours_played", 0)), string.Format("{0:0}%", GvJson.Dbl(l, "completion_pct", 0)), GvJson.Str(l, "storefront"), GvJson.Str(l, "platform"), rat > 0 ? (rat + "/10") : "-" });
                    }

                    var instRows = new List<string[]>();
                    if (!string.IsNullOrEmpty(selRig) && selRig != rigName && mon != null && GvJson.Arr(mon, "installed_games").Length > 0)
                    {
                        foreach (object io in GvJson.Arr(mon, "installed_games"))
                        {
                            var ig = io as Dictionary<string, object>; if (ig == null) continue;
                            instRows.Add(new string[] { GvText.CleanGameTitle(GvJson.Str(ig, "title"), ""), GvJson.Str(ig, "storefront"), GvJson.Str(ig, "developer"), GvJson.Str(ig, "exe"), GvJson.Str(ig, "game_version") });
                        }
                    }
                    else
                    {
                        foreach (var ig in installedGames) instRows.Add(new string[] { ig.Title, ig.Storefront, ig.Developer, ig.Exe, ig.GameVersion });
                    }

                    var sessRows = new List<string[]>();
                    foreach (object so in GvJson.Arr(cachedOv, "recent_sessions"))
                    {
                        var s = so as Dictionary<string, object>; if (s == null) continue;
                        sessRows.Add(new string[] { GvText.CleanGameTitle(GvJson.Str(s, "title"), ""), GvJson.Str(s, "start_time"), GvJson.Int(s, "minutes", 0) + "m", string.Format("{0:0.0}", GvJson.Dbl(s, "avg_fps", 0)), string.Format("{0:0}%", GvJson.Dbl(s, "avg_cpu", 0)), string.Format("{0:0}%", GvJson.Dbl(s, "avg_gpu", 0)), GvJson.Int(s, "peak_vram", 0).ToString(), GvJson.Str(s, "graphics_preset"), GvJson.Str(s, "rig_name"), GvJson.Str(s, "player_name") });
                    }

                    var statRows = new List<string[]>();
                    foreach (object go in GvJson.Arr(cachedOv, "game_stats"))
                    {
                        var gs = go as Dictionary<string, object>; if (gs == null) continue;
                        statRows.Add(new string[] { GvText.CleanGameTitle(GvJson.Str(gs, "game_title"), ""), GvJson.Str(gs, "player_name"), GvJson.Str(gs, "category"), GvJson.Str(gs, "stat_label"), GvJson.Str(gs, "stat_value"), GvJson.Str(gs, "stat_unit"), GvJson.Str(gs, "source") });
                    }

                    var frRows = new List<string[]>();
                    foreach (object fo in GvJson.Arr(cachedOv, "friends"))
                    {
                        var fr = fo as Dictionary<string, object>; if (fr == null) continue;
                        frRows.Add(new string[] { (GvJson.Str(fr, "first_name") + " " + GvJson.Str(fr, "last_name")).Trim(), GvJson.Str(fr, "status"), GvJson.Int(fr, "entries_count", 0).ToString(), string.Format("{0:0.0} h", GvJson.Dbl(fr, "hours_total", 0)) });
                    }

                    bridge.UpdateOverview(cachedOv, uLabel, selRig, idTxt, rigChoices, libRows, instRows, sessRows, statRows, rigRows, frRows);
                };

                Action<GvRunningSession> flushSession = delegate(GvRunningSession sess)
                {
                    if (sess == null) return;
                    DateTime endOut = DateTime.Now;
                    if ((endOut - sess.StartDt).TotalSeconds < 1 && !sess.SessionNum.HasValue) return;
                    if (endOut <= sess.StartDt) endOut = sess.StartDt.AddSeconds(1);
                    int n = Math.Max(1, sess.Samples);
                    var payload = new Dictionary<string, object>
                    {
                        { "rig", specs }, { "rig_name", rigName }, { "game", sess.Meta.GameDict() },
                        { "start_time", sess.StartDt.ToString("yyyy-MM-ddTHH:mm:ss") },
                        { "end_time", endOut.ToString("yyyy-MM-ddTHH:mm:ss") },
                        { "avg_fps", Math.Round(sess.SumFps / n, 2) },
                        { "avg_cpu", Math.Round(sess.SumCpu / n, 2) },
                        { "avg_gpu", Math.Round(sess.SumGpu / n, 2) },
                        { "peak_vram", sess.PeakVram },
                        { "driver_version", Convert.ToString(specs["driver_version"]) },
                        { "game_version", sess.Meta.GameVersion },
                        { "graphics_preset", sess.Meta.GraphicsPreset },
                        { "player_name", sess.PlayerName },
                        { "in_game_stats", sess.LastStats },
                        { "session_peers", sess.LastPeers },
                        { "session_num", sess.SessionNum }
                    };
                    var res = api.Request("POST", "/api/agent/session", payload);
                    if (res != null && GvJson.Bool(res, "ok")) syncOverview(true);
                    else QueueOfflineSession(payload);
                };

                syncOverview(true);

                try
                {
                    while (!bridge.IsExitRequested())
                    {
                        string reqRig = bridge.ConsumeSwitchRig();
                        if (!string.IsNullOrEmpty(reqRig))
                        {
                            api.Request("POST", "/api/agent/select-rig", new Dictionary<string, object> { { "rig_name", reqRig } });
                            syncOverview(true);
                        }
                        if (bridge.ConsumeRepairStartup())
                        {
                            GvWindowsIntegration.RegisterAutoStartupAndShortcuts(selfPath, activeCfg.UserName);
                            bridge.StartupEnabled = GvWindowsIntegration.IsStartupRegistered();
                        }
                        if (bridge.ConsumeRefresh()) syncOverview(true);
                        if (bridge.ConsumeScan())
                        {
                            specs = GvHardwareScanner.GetComputerSpecs();
                            rigName = Convert.ToString(specs["rig_name"]);
                            installedGames = GvHardwareScanner.ScanInstalledGames();
                            playerIdentities = GvHardwareScanner.ScanPlayerIdentities();
                            gamesPayload.Clear();
                            foreach (var ig in installedGames) gamesPayload.Add(ig.ToDict());
                            api.Request("POST", "/api/agent/installed-games", new Dictionary<string, object>
                            {
                                { "games", gamesPayload }, { "player_identities", playerIdentities },
                                { "discovered_stats", new object[0] }, { "scan_id", lastHandledScanId }, { "rig_name", rigName }
                            });
                            lastScanAt = DateTime.UtcNow;
                            syncOverview(true);
                        }

                        DateTime utcNow = DateTime.UtcNow;
                        if ((utcNow - lastConfigAt).TotalSeconds >= 10)
                        {
                            var ncfg = api.Request("GET", "/api/agent/config", null);
                            if (ncfg != null && GvJson.Bool(ncfg, "ok"))
                            {
                                customRules = GvJson.Arr(ncfg, "custom_rules");
                                knownCatalog = GvJson.Arr(ncfg, "known_games");
                                FlushPendingSessions(api);
                                var cu = GvJson.Dict(ncfg, "companion_update");
                                if (cu != null && !flagOnce && current == null && (utcNow - lastUpdateAttemptAt).TotalSeconds >= 300)
                                {
                                    string rSha = GvJson.Str(cu, "windows_sha256");
                                    string rUrl = GvJson.Str(cu, "windows_url");
                                    if (!string.IsNullOrEmpty(rSha) && !string.IsNullOrEmpty(localBaseSha) &&
                                        !string.Equals(rSha, localBaseSha, StringComparison.OrdinalIgnoreCase))
                                    {
                                        lastUpdateAttemptAt = utcNow;
                                        if (GvUpdater.TryDownloadAndStage(api, selfPath, rSha, rUrl))
                                        {
                                            bool reopenUi = (mainForm != null && !mainForm.IsDisposed && mainForm.Visible);
                                            restartArgsAfterExit = (reopenUi ? "--show-ui" : "--tray") + " --post-update --wait-pid " + Process.GetCurrentProcess().Id;
                                            GvWindowsIntegration.RegisterAutoStartupAndShortcuts(selfPath, activeCfg.UserName);
                                            bridge.RequestExit();
                                            break;
                                        }
                                    }
                                }
                            }
                            lastConfigAt = utcNow;
                        }
                        if ((utcNow - lastScanAt).TotalSeconds >= 60) bridge.RequestScan();

                        var snap = sampler.Sample();
                        var fpsMap = etw.SampleFps(2.5);
                        var detected = GvDetector.DetectActiveGame(snap, fpsMap, installedGames, customRules, knownCatalog, streak);

                        if (detected == null) streak.Clear();

                        if (detected != null && current != null && (detected.Pid != current.Pid || detected.Title != current.Meta.Title))
                        {
                            flushSession(current); current = null;
                        }
                        if (detected == null && current != null)
                        {
                            flushSession(current); current = null;
                        }

                        if (detected != null)
                        {
                            double lFps = 0, lGpu = 0;
                            fpsMap.TryGetValue(detected.Pid, out lFps);
                            snap.GpuByPid.TryGetValue(detected.Pid, out lGpu);
                            int lVram = snap.GetVramMb(detected.Pid);
                            string pName; List<Dictionary<string, object>> peers;
                            var stList = CollectStats(detected, etw, snap, activeCfg.UserName, out pName, out peers);
                            if (current == null)
                            {
                                current = new GvRunningSession { Pid = detected.Pid, ProcessName = detected.ProcessName, Meta = detected, PlayerName = pName, StartDt = DateTime.Now };
                            }
                            current.LastDt = DateTime.Now;
                            current.Samples++;
                            current.LiveFps = lFps; current.LiveCpu = snap.Cpu; current.LiveGpu = lGpu;
                            current.SumFps += lFps; current.SumCpu += snap.Cpu; current.SumGpu += lGpu;
                            if (lVram > current.PeakVram) current.PeakVram = lVram;
                            current.LastStats = stList;
                            current.LastPeers = peers;

                            DateTime endOut = current.LastDt <= current.StartDt ? current.StartDt.AddSeconds(1) : current.LastDt;
                            var hb = api.Request("POST", "/api/agent/heartbeat", new Dictionary<string, object>
                            {
                                { "specs", specs }, { "rig_name", rigName }, { "readiness", readiness },
                                { "active_session", new Dictionary<string, object>
                                {
                                    { "open_now", current.Samples == 1 }, { "pid", current.Pid }, { "process_name", current.ProcessName },
                                    { "game", current.Meta.GameDict() }, { "game_version", current.Meta.GameVersion },
                                    { "driver_version", Convert.ToString(specs["driver_version"]) },
                                    { "graphics_preset", current.Meta.GraphicsPreset }, { "player_name", current.PlayerName },
                                    { "in_game_stats", current.LastStats }, { "session_peers", current.LastPeers },
                                    { "start_time", current.StartDt.ToString("yyyy-MM-ddTHH:mm:ss") },
                                    { "end_time", endOut.ToString("yyyy-MM-ddTHH:mm:ss") },
                                    { "live_fps", Math.Round(lFps, 2) }, { "live_cpu", Math.Round(snap.Cpu, 2) },
                                    { "live_gpu", Math.Round(lGpu, 2) }, { "live_vram", lVram },
                                    { "avg_fps", Math.Round(current.SumFps / current.Samples, 2) },
                                    { "avg_cpu", Math.Round(current.SumCpu / current.Samples, 2) },
                                    { "avg_gpu", Math.Round(current.SumGpu / current.Samples, 2) },
                                    { "peak_vram", current.PeakVram }, { "session_num", current.SessionNum }, { "entry_id", current.EntryId }
                                } }
                            });
                            if (hb != null && GvJson.Bool(hb, "ok"))
                            {
                                int sn = GvJson.Int(hb, "session_num", 0); if (sn > 0) current.SessionNum = sn;
                                int eid = GvJson.Int(hb, "entry_id", 0); if (eid > 0) current.EntryId = eid;
                                int sreq = GvJson.Int(hb, "scan_requested_id", 0);
                                if (sreq > lastHandledScanId) { lastHandledScanId = sreq; bridge.RequestScan(); }
                            }
                        }
                        else if ((utcNow - lastIdleAt).TotalSeconds >= 2)
                        {
                            var hb = api.Request("POST", "/api/agent/heartbeat", new Dictionary<string, object>
                            {
                                { "specs", specs }, { "rig_name", rigName }, { "readiness", readiness }, { "active_session", null }
                            });
                            if (hb != null && GvJson.Bool(hb, "ok"))
                            {
                                int sreq = GvJson.Int(hb, "scan_requested_id", 0);
                                if (sreq > lastHandledScanId) { lastHandledScanId = sreq; bridge.RequestScan(); }
                            }
                            lastIdleAt = utcNow;
                        }

                        syncOverview(false);

                        // Push live state snapshot to WinForms bridge
                        var rMon = cachedOv != null ? GvJson.Dict(cachedOv, "monitor") : null;
                        var remoteSess = rMon != null && GvJson.Bool(rMon, "agent_online") ? GvJson.Dict(rMon, "active_session") : null;
                        var activeDevs = rMon != null ? GvJson.Arr(rMon, "active_devices") : new object[0];
                        var specsShow = (rMon != null && GvJson.Dict(rMon, "pc_specs") != null && !string.IsNullOrEmpty(GvJson.Str(GvJson.Dict(rMon, "pc_specs"), "rig_name"))) ? GvJson.Dict(rMon, "pc_specs") : specs;

                        string specsTxt = string.Format("Rig: {0}\nCPU: {1}\nGPU: {2} (Driver {3})\nRAM: {4} GB",
                            GvJson.Str(specsShow, "rig_name"), GvJson.Str(specsShow, "cpu_model"), GvJson.Str(specsShow, "gpu_model"),
                            GvJson.Str(specsShow, "driver_version"), GvJson.Int(specsShow, "ram_gb", 16));
                        string rdTxt = string.Format("Telemetry Readiness: PerfCounters={0} | VRAM={1} | ETW FPS={2}",
                            snap.PerfCounters ? "OK" : "Off", snap.VramCounters ? "OK" : "Off", etwOk ? "Active" : "Inactive");

                        string banner = "[READY] Standby | Monitoring this PC & syncing to cloud";
                        string gTitle = "Waiting for a game launch...";
                        string gSub = "Launch any PC game - GameVault records everything in the background.";
                        string fpsT = "-", cpuT = string.Format("{0:0}%", snap.Cpu), gpuT = "0%", vramT = "0 MB", elT = api.LastOk ? "Synced" : "Queued";
                        bool isPl = false;
                        var liveRows = new List<string[]>();

                        foreach (object ao in activeDevs)
                        {
                            var ad = ao as Dictionary<string, object>;
                            if (ad != null && GvJson.Str(ad, "rig_name") != rigName)
                                liveRows.Add(new string[] { "OTHER PC: " + GvJson.Str(ad, "rig_name"), GvText.CleanGameTitle(GvJson.Str(ad, "game_title"), "Game"), string.Format("{0:0} FPS", GvJson.Dbl(ad, "live_fps", 0)), "Active Device" });
                        }

                        if (current != null)
                        {
                            isPl = true;
                            int n = Math.Max(1, current.Samples);
                            double elS = Math.Max(0, (DateTime.Now - current.StartDt).TotalSeconds);
                            banner = "[REC] Recording Live Gameplay" + (string.IsNullOrEmpty(current.PlayerName) ? "" : (" | " + current.PlayerName));
                            gTitle = current.Meta.Title;
                            gSub = string.Format("Process: {0} (PID {1}) | {2} | v{3}", current.ProcessName, current.Pid, current.Meta.Storefront, current.Meta.GameVersion);
                            fpsT = string.Format("{0:0} / {1:0.0}", current.LiveFps, current.SumFps / n);
                            cpuT = string.Format("{0:0}% / {1:0}%", current.LiveCpu, current.SumCpu / n);
                            gpuT = string.Format("{0:0}% / {1:0}%", current.LiveGpu, current.SumGpu / n);
                            vramT = current.PeakVram + " MB";
                            elT = string.Format("{0}m {1}s", (int)(elS / 60), ((int)elS) % 60);
                            foreach (var st in current.LastStats)
                                liveRows.Add(new string[] { GvJson.Str(st, "stat_label"), GvJson.Str(st, "stat_value"), GvJson.Str(st, "stat_unit"), GvJson.Str(st, "category") });
                        }
                        else if (remoteSess != null)
                        {
                            isPl = true;
                            var rg = GvJson.Dict(remoteSess, "game");
                            banner = "[REMOTE LIVE] Playing on " + GvJson.Str(specsShow, "rig_name");
                            gTitle = GvText.CleanGameTitle(GvJson.Str(rg, "title"), GvJson.Str(remoteSess, "process_name"));
                            gSub = "Playing on " + GvJson.Str(specsShow, "rig_name") + " | " + GvJson.Str(rg, "storefront");
                            fpsT = string.Format("{0:0} / {1:0.0}", GvJson.Dbl(remoteSess, "live_fps", 0), GvJson.Dbl(remoteSess, "avg_fps", 0));
                            cpuT = string.Format("{0:0}%", GvJson.Dbl(remoteSess, "live_cpu", 0));
                            gpuT = string.Format("{0:0}%", GvJson.Dbl(remoteSess, "live_gpu", 0));
                            vramT = GvJson.Int(remoteSess, "peak_vram", 0) + " MB";
                            elT = "Remote Live";
                        }
                        else if (activeDevs.Length > 0)
                        {
                            var ad = activeDevs[0] as Dictionary<string, object>;
                            if (ad != null)
                            {
                                isPl = true;
                                banner = "[REMOTE LIVE] Playing on " + GvJson.Str(ad, "rig_name");
                                gTitle = GvText.CleanGameTitle(GvJson.Str(ad, "game_title"), "Game");
                                gSub = "Playing on " + GvJson.Str(ad, "rig_name") + " | Switch Tracked PC above for full view";
                                fpsT = string.Format("{0:0} / {1:0.0}", GvJson.Dbl(ad, "live_fps", 0), GvJson.Dbl(ad, "avg_fps", 0));
                                cpuT = string.Format("{0:0}%", GvJson.Dbl(ad, "live_cpu", 0));
                                gpuT = string.Format("{0:0}%", GvJson.Dbl(ad, "live_gpu", 0));
                                vramT = GvJson.Int(ad, "peak_vram", 0) + " MB";
                                elT = "Remote Live";
                            }
                        }

                        string selR = rMon != null ? GvJson.Str(rMon, "selected_rig") : "";
                        bridge.UpdateLive(api.ServerUrl, activeCfg.UserName, rigName, selR, api.LastOk, isPl,
                            GvWindowsIntegration.IsStartupRegistered(), GetPendingQueueCount(),
                            "Last sync: " + DateTime.Now.ToString("HH:mm:ss"),
                            banner, gTitle, gSub, fpsT, cpuT, gpuT, vramT, elT, specsTxt, rdTxt, liveRows);

                        Thread.Sleep(1000);
                    }
                }
                finally
                {
                    if (!string.IsNullOrEmpty(bridge.RestartArgsAfterUpdate)) restartArgsAfterExit = bridge.RestartArgsAfterUpdate;
                    if (current != null) flushSession(current);
                    bridge.RequestExit();
                    try { uiThread.Join(1500); } catch { }
                    etw.Dispose();
                    showEvent.Dispose();
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
            if (!string.IsNullOrEmpty(restartArgsAfterExit))
            {
                try { Process.Start(new ProcessStartInfo(selfPath, restartArgsAfterExit) { UseShellExecute = false }); } catch { }
            }
            return 0;
        }
    }
}
