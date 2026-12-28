using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GameVaultNative;

public static class GvConst
{
    public const string DefaultServerUrl = "https://gamevault-tyler-tejas.vercel.app";
    public const string AppVersion = "2.2.0";

    public static bool IsMac => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
    public static bool IsLinux => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
    public static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    public static string OsKind => IsMac ? "macOS" : (IsLinux ? "Linux" : (IsWindows ? "Windows" : "Desktop"));

    public static readonly HashSet<string> ExcludedProcs = new(StringComparer.OrdinalIgnoreCase)
    {
        "systemd","init","kthreadd","bash","zsh","sh","fish","dash","tmux","screen",
        "Xorg","Xwayland","wayland","gnome-shell","plasmashell","kwin_x11","kwin_wayland",
        "dbus-daemon","pipewire","pulseaudio","wireplumber","python","python3","pythonw",
        "chrome","google-chrome","chromium","msedge","firefox","safari","brave","opera","vivaldi",
        "discord","slack","teams","ms-teams","spotify","obs","obs64","obs32",
        "steam","steamwebhelper","steam_osx","steamservice","steamerrorreporter","gameoverlayui","gameoverlayui64",
        "epicgameslauncher","epicwebhelper","eadesktop","ealauncher","eabackgroundservice","origin",
        "riotclientservices","riotclientux","battle.net","upc","ubisoftconnect","ubisoftgamelauncher",
        "xboxpcapp","gamelaunchhelper","gamingservices","gamebar","gamebarftserver","galaxyclient",
        "heroic","lutris","bottles","playonlinux","rockstarlauncher","socialclubhelper",
        "minecraft-launcher","minecraftlauncher","prismlauncher","modrinth","modrinthapp","curseforge","atlauncher",
        "finder","dock","windowserver","loginwindow","launchd","coreaudiod","syslogd",
        "idle","system","registry","smss","csrss","wininit","services","lsass","svchost","fontdrvhost",
        "dwm","winlogon","explorer","sihost","taskhostw","ctfmon","runtimebroker","searchhost","searchapp",
        "startmenuexperiencehost","shellexperiencehost","textinputhost","applicationframehost",
        "systemsettings","securityhealthsystray","securityhealthservice","msmpeng","nissrv",
        "audiodg","conhost","cmd","powershell","pwsh","windowsterminal","openconsole","wsl","wslhost",
        "crashpad_handler","crashreportclient","unitycrashhandler64","easyanticheat","beservice",
        "msiexec","bootstrapper","eoshost","eosbootstrapper","uplaywebcore","xbox.apps.tcui",
        "gamebarpresencewriter","gamingservicesnet","crashreporter","crashhandler","webviewhost",
        "msedgewebview2","qtwebengineprocess","cefsharp.browsersubprocess","unrealcefsubprocess",
        "unins000","setup","installer","updater","helper","daemon","antigravity","electron",
        "gamevaultcompanion","code","cursor","devenv","node","dotnet","osascript","java","javaw"
    };

    public static readonly Regex NonGameTitleRx = new(
        @"^(ea|itch|bootstrapper|eos\s*host|eosbootstrapper|msiexec|uplaywebcore|xbox\.apps\.tcui)$|(steamworks|redistributable|proton|runtime|directx|launcher|webview|updater|installer|crash\s*handler)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
}

public sealed class GvConfig
{
    public string ServerUrl { get; set; } = GvConst.DefaultServerUrl;
    public string AgentKey { get; set; } = "";
    public string UserName { get; set; } = "Player";

    public static string DataDir
    {
        get
        {
            if (GvConst.IsWindows)
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameVault");
            if (GvConst.IsMac)
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(home, "Library", "Application Support", "GameVault");
            }
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrWhiteSpace(xdg))
                xdg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            return Path.Combine(xdg, "GameVault");
        }
    }

    public static string ConfigPath => Path.Combine(DataDir, "config.json");
    public static string CachePath => Path.Combine(DataDir, "overview_cache.json");
    public static string PendingPath => Path.Combine(DataDir, "pending_sessions.jsonl");

    public static GvConfig Load()
    {
        Directory.CreateDirectory(DataDir);
        var cfg = new GvConfig();
        var candidates = new List<string> { ConfigPath };
        var exeDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(exeDir, "preconfig.json"));
        candidates.Add(Path.Combine(exeDir, "..", "Resources", "preconfig.json"));
        candidates.Add(Path.Combine(DataDir, "preconfig.json"));

        foreach (var path in candidates)
        {
            try
            {
                if (!File.Exists(path)) continue;
                var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                if (node == null) continue;
                var srv = node["server_url"]?.ToString()?.Trim().TrimEnd('/');
                var key = node["agent_key"]?.ToString()?.Trim();
                var usr = node["user_name"]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(srv)) cfg.ServerUrl = srv;
                if (!string.IsNullOrEmpty(key)) cfg.AgentKey = key;
                if (!string.IsNullOrEmpty(usr)) cfg.UserName = usr;
                if (!string.IsNullOrEmpty(cfg.AgentKey))
                {
                    if (!File.Exists(ConfigPath)) cfg.Save();
                    break;
                }
            }
            catch { }
        }
        if (string.IsNullOrEmpty(cfg.AgentKey) && GvConst.IsWindows)
        {
            try
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                {
                    using var fs = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (fs.Length > 16)
                    {
                        var tail = new byte[12];
                        fs.Seek(-12, SeekOrigin.End);
                        if (fs.Read(tail, 0, 12) == 12 && Encoding.ASCII.GetString(tail, 4, 8) == "GVCFG001")
                        {
                            int len = BitConverter.ToInt32(tail, 0);
                            if (len > 2 && len < 65536 && fs.Length >= 12 + len)
                            {
                                var buf = new byte[len];
                                fs.Seek(-(12 + len), SeekOrigin.End);
                                if (fs.Read(buf, 0, len) == len)
                                {
                                    var node = JsonNode.Parse(Encoding.UTF8.GetString(buf)) as JsonObject;
                                    var srv = node?["server_url"]?.ToString()?.Trim().TrimEnd('/');
                                    var key = node?["agent_key"]?.ToString()?.Trim();
                                    var usr = node?["user_name"]?.ToString()?.Trim();
                                    if (!string.IsNullOrEmpty(srv)) cfg.ServerUrl = srv;
                                    if (!string.IsNullOrEmpty(key)) cfg.AgentKey = key;
                                    if (!string.IsNullOrEmpty(usr)) cfg.UserName = usr;
                                    if (!string.IsNullOrEmpty(cfg.AgentKey)) cfg.Save();
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }
        return cfg;
    }

    public void Save()
    {
        Directory.CreateDirectory(DataDir);
        var obj = new JsonObject
        {
            ["server_url"] = ServerUrl.Trim().TrimEnd('/'),
            ["agent_key"] = AgentKey.Trim(),
            ["user_name"] = string.IsNullOrWhiteSpace(UserName) ? "Player" : UserName.Trim()
        };
        File.WriteAllText(ConfigPath, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}

public sealed class ApiClient
{
    private readonly HttpClient _http;
    public string ServerUrl { get; set; }
    public string AgentKey { get; set; }
    public bool LastOk { get; private set; }
    public string LastError { get; private set; } = "";

    public ApiClient(string serverUrl, string agentKey)
    {
        ServerUrl = (serverUrl ?? GvConst.DefaultServerUrl).Trim().TrimEnd('/');
        AgentKey = (agentKey ?? "").Trim();
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"GameVaultNative/{GvConst.AppVersion}");
    }

    public JsonObject Request(string method, string path, JsonNode body = null)
    {
        try
        {
            var url = ServerUrl + (path.StartsWith("/") ? path : "/" + path);
            using var req = new HttpRequestMessage(new HttpMethod(method), url);
            if (!string.IsNullOrEmpty(AgentKey))
                req.Headers.TryAddWithoutValidation("X-GV-Agent-Key", AgentKey);
            if (body != null)
                req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = _http.Send(req);
            var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            LastOk = resp.IsSuccessStatusCode;
            if (!resp.IsSuccessStatusCode) LastError = $"HTTP {(int)resp.StatusCode}";
            else LastError = "";
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject { ["ok"] = LastOk };
            return JsonNode.Parse(text) as JsonObject ?? new JsonObject { ["ok"] = LastOk };
        }
        catch (Exception ex)
        {
            LastOk = false;
            LastError = ex.Message;
            return null;
        }
    }

    public byte[] DownloadBytes(string url)
    {
        using var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        hc.DefaultRequestHeaders.UserAgent.ParseAdd($"GameVaultNative/{GvConst.AppVersion}");
        return hc.GetByteArrayAsync(url).GetAwaiter().GetResult();
    }
}

public static class SystemProbe
{
    private static (long idle, long total) _prevCpu = (0, 0);

    public static string RunCmd(string file, string args, int timeoutMs = 2500)
    {
        try
        {
            using var p = new Process();
            p.StartInfo = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            p.Start();
            var outp = p.StandardOutput.ReadToEnd();
            p.WaitForExit(timeoutMs);
            return outp?.Trim() ?? "";
        }
        catch { return ""; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint Low; public uint High; public ulong Val => ((ulong)High << 32) | Low; }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);
    private static (ulong idle, ulong total) _prevWinCpu = (0, 0);

    public static JsonObject DetectSpecs()
    {
        var host = Environment.MachineName;
        if (string.IsNullOrWhiteSpace(host)) host = GvConst.IsMac ? "Mac" : (GvConst.IsWindows ? "Windows-PC" : "Linux-PC");
        string cpu = GvConst.IsMac ? "Apple Silicon / Intel CPU" : (GvConst.IsWindows ? "Windows x64 CPU" : "Linux x86_64 CPU");
        string gpu = GvConst.IsMac ? "Apple / Integrated GPU" : (GvConst.IsWindows ? "Windows GPU" : "Linux GPU");
        string driver = Environment.OSVersion.VersionString;
        int ramGb = 16;

        if (GvConst.IsWindows)
        {
            try
            {
                var wCpu = RunCmd("wmic", "cpu get Name /value", 2500);
                foreach (var ln in wCpu.Split('\n'))
                    if (ln.StartsWith("Name=", StringComparison.OrdinalIgnoreCase)) { var v = ln[5..].Trim(); if (!string.IsNullOrEmpty(v)) { cpu = v; break; } }
                var wGpu = RunCmd("wmic", "path win32_VideoController get Name,DriverVersion /value", 2500);
                foreach (var ln in wGpu.Split('\n'))
                {
                    if (ln.StartsWith("Name=", StringComparison.OrdinalIgnoreCase)) { var v = ln[5..].Trim(); if (!string.IsNullOrEmpty(v) && gpu == "Windows GPU") gpu = v; }
                    if (ln.StartsWith("DriverVersion=", StringComparison.OrdinalIgnoreCase)) { var v = ln[14..].Trim(); if (!string.IsNullOrEmpty(v)) driver = v; }
                }
                var memBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
                if (memBytes > 0) ramGb = Math.Max(4, (int)Math.Round(memBytes / (1024.0 * 1024.0 * 1024.0)));
            }
            catch { }
        }
        else if (GvConst.IsMac)
        {
            var c = RunCmd("/usr/sbin/sysctl", "-n machdep.cpu.brand_string");
            if (!string.IsNullOrEmpty(c)) cpu = c;
            var m = RunCmd("/usr/sbin/sysctl", "-n hw.memsize");
            if (long.TryParse(m, out var bytes) && bytes > 0)
                ramGb = Math.Max(4, (int)Math.Round(bytes / (1024.0 * 1024.0 * 1024.0)));
            var pv = RunCmd("/usr/bin/sw_vers", "-productVersion");
            if (!string.IsNullOrEmpty(pv)) driver = "macOS " + pv;
            var sp = RunCmd("/usr/sbin/system_profiler", "SPDisplaysDataType", 4000);
            foreach (var line in sp.Split('\n'))
            {
                var tr = line.Trim();
                if (tr.StartsWith("Chipset Model:", StringComparison.OrdinalIgnoreCase))
                {
                    gpu = tr.Substring("Chipset Model:".Length).Trim();
                    break;
                }
            }
        }
        else if (GvConst.IsLinux)
        {
            try
            {
                if (File.Exists("/proc/cpuinfo"))
                {
                    foreach (var line in File.ReadLines("/proc/cpuinfo"))
                    {
                        if (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase))
                        {
                            var idx = line.IndexOf(':');
                            if (idx > 0) { cpu = line[(idx + 1)..].Trim(); break; }
                        }
                    }
                }
                if (File.Exists("/proc/meminfo"))
                {
                    foreach (var line in File.ReadLines("/proc/meminfo"))
                    {
                        if (line.StartsWith("MemTotal:", StringComparison.OrdinalIgnoreCase))
                        {
                            var m = Regex.Match(line, @"(\d+)");
                            if (m.Success && long.TryParse(m.Groups[1].Value, out var kb))
                                ramGb = Math.Max(2, (int)Math.Round(kb / (1024.0 * 1024.0)));
                            break;
                        }
                    }
                }
                var kern = RunCmd("uname", "-r");
                if (!string.IsNullOrEmpty(kern)) driver = "Linux " + kern;
                var lspci = RunCmd("lspci", "");
                foreach (var line in lspci.Split('\n'))
                {
                    if (line.Contains("VGA compatible controller", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("3D controller", StringComparison.OrdinalIgnoreCase))
                    {
                        var idx = line.IndexOf(':');
                        if (idx > 0 && idx + 1 < line.Length)
                        {
                            var idx2 = line.IndexOf(':', idx + 1);
                            gpu = (idx2 > 0 ? line[(idx2 + 1)..] : line[(idx + 1)..]).Trim();
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        return new JsonObject
        {
            ["rig_name"] = host.Length > 60 ? host[..60] : host,
            ["cpu_model"] = cpu.Length > 80 ? cpu[..80] : cpu,
            ["gpu_model"] = gpu.Length > 80 ? gpu[..80] : gpu,
            ["driver_version"] = driver.Length > 60 ? driver[..60] : driver,
            ["ram_gb"] = ramGb,
            ["resolutions"] = new JsonArray("1080p", "1440p", "4K")
        };
    }

    public static (double cpu, double gpu, int vramMb) SampleMetrics()
    {
        double cpu = 0.0;
        double gpu = 0.0;
        int vramMb = 0;
        if (GvConst.IsWindows)
        {
            try
            {
                if (GetSystemTimes(out var id, out var kr, out var us))
                {
                    ulong idle = id.Val;
                    ulong total = kr.Val + us.Val;
                    if (_prevWinCpu.total > 0 && total > _prevWinCpu.total)
                    {
                        var dt = total - _prevWinCpu.total;
                        var di = idle - _prevWinCpu.idle;
                        cpu = Math.Clamp(100.0 * (dt - di) / dt, 0.0, 100.0);
                    }
                    _prevWinCpu = (idle, total);
                }
            }
            catch { }
            try
            {
                var nv = RunCmd("nvidia-smi", "--query-gpu=utilization.gpu,memory.used --format=csv,noheader,nounits", 1200);
                if (!string.IsNullOrWhiteSpace(nv))
                {
                    var first = nv.Split('\n')[0].Split(',');
                    if (first.Length >= 2)
                    {
                        double.TryParse(first[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out gpu);
                        int.TryParse(first[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out vramMb);
                    }
                }
            }
            catch { }
        }
        else if (GvConst.IsLinux && File.Exists("/proc/stat"))
        {
            try
            {
                var line = File.ReadLines("/proc/stat").FirstOrDefault() ?? "";
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5 && parts[0] == "cpu")
                {
                    long idle = long.Parse(parts[4]);
                    long total = 0;
                    for (int i = 1; i < parts.Length; i++)
                        if (long.TryParse(parts[i], out var v)) total += v;
                    if (_prevCpu.total > 0 && total > _prevCpu.total)
                    {
                        var dt = total - _prevCpu.total;
                        var di = idle - _prevCpu.idle;
                        cpu = Math.Clamp(100.0 * (dt - di) / dt, 0.0, 100.0);
                    }
                    _prevCpu = (idle, total);
                }
            }
            catch { }
            try
            {
                var nv = RunCmd("nvidia-smi", "--query-gpu=utilization.gpu,memory.used --format=csv,noheader,nounits", 1200);
                if (!string.IsNullOrWhiteSpace(nv))
                {
                    var first = nv.Split('\n')[0].Split(',');
                    if (first.Length >= 2)
                    {
                        double.TryParse(first[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out gpu);
                        int.TryParse(first[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out vramMb);
                    }
                }
            }
            catch { }
        }
        else if (GvConst.IsMac)
        {
            try
            {
                var outp = RunCmd("/bin/ps", "-A -o %cpu");
                double sum = 0;
                foreach (var ln in outp.Split('\n').Skip(1))
                {
                    if (double.TryParse(ln.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                        sum += v;
                }
                int cores = Math.Max(1, Environment.ProcessorCount);
                cpu = Math.Clamp(sum / cores, 0.0, 100.0);
            }
            catch { }
        }
        return (Math.Round(cpu, 1), Math.Round(gpu, 1), Math.Max(0, vramMb));
    }

    public static string CleanTitle(string raw, string fallback = "Game")
    {
        var s = string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
        s = Regex.Replace(s, @"\.(exe|app)$", "", RegexOptions.IgnoreCase);
        s = s.Replace('_', ' ').Replace('-', ' ');
        return string.IsNullOrWhiteSpace(s) ? "Game" : s.Trim();
    }

    public static JsonArray ScanInstalledGames()
    {
        var found = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        void AddGame(string title, string storefront, string exeName, string installDir)
        {
            var clean = CleanTitle(title);
            if (string.IsNullOrEmpty(clean) || found.ContainsKey(clean)) return;
            if (GvConst.ExcludedProcs.Contains(clean) || GvConst.NonGameTitleRx.IsMatch(clean)) return;
            found[clean] = new JsonObject
            {
                ["title"] = clean,
                ["storefront"] = storefront,
                ["exe_name"] = exeName,
                ["install_dir"] = installDir
            };
        }

        // Steam appmanifests
        var steamDirs = GvConst.IsWindows
            ? new List<string> { @"C:\Program Files (x86)\Steam\steamapps", @"D:\SteamLibrary\steamapps", @"E:\SteamLibrary\steamapps" }
            : (GvConst.IsMac
                ? new List<string> { Path.Combine(home, "Library", "Application Support", "Steam", "steamapps") }
                : new List<string> {
                    Path.Combine(home, ".local", "share", "Steam", "steamapps"),
                    Path.Combine(home, ".steam", "steam", "steamapps"),
                    Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam", "steamapps")
                });
        if (GvConst.IsWindows)
        {
            try
            {
                var vdf = @"C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf";
                if (File.Exists(vdf))
                {
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), @"""path""\s+""([^""]+)"""))
                    {
                        var p = Path.Combine(m.Groups[1].Value.Replace(@"\\", @"\"), "steamapps");
                        if (!steamDirs.Contains(p, StringComparer.OrdinalIgnoreCase)) steamDirs.Add(p);
                    }
                }
            }
            catch { }
            try
            {
                var epicDir = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
                if (Directory.Exists(epicDir))
                {
                    foreach (var it in Directory.GetFiles(epicDir, "*.item"))
                    {
                        var node = JsonNode.Parse(File.ReadAllText(it)) as JsonObject;
                        var nm = node?["DisplayName"]?.ToString();
                        var loc = node?["InstallLocation"]?.ToString() ?? "";
                        var exe = Path.GetFileNameWithoutExtension(node?["LaunchExecutable"]?.ToString() ?? "");
                        if (!string.IsNullOrEmpty(nm)) AddGame(nm, "Epic Games Store", exe, loc);
                    }
                }
            }
            catch { }
            try
            {
                if (Directory.Exists(@"C:\XboxGames"))
                {
                    foreach (var d in Directory.GetDirectories(@"C:\XboxGames"))
                        AddGame(Path.GetFileName(d), "Xbox / Microsoft Store", "", d);
                }
            }
            catch { }
        }
        foreach (var sdir in steamDirs)
        {
            try
            {
                if (!Directory.Exists(sdir)) continue;
                foreach (var acf in Directory.GetFiles(sdir, "appmanifest_*.acf"))
                {
                    var txt = File.ReadAllText(acf);
                    var nm = Regex.Match(txt, @"""name""\s+""([^""]+)""");
                    var idir = Regex.Match(txt, @"""installdir""\s+""([^""]+)""");
                    if (nm.Success)
                        AddGame(nm.Groups[1].Value, "Steam", "", idir.Success ? Path.Combine(sdir, "common", idir.Groups[1].Value) : sdir);
                }
            }
            catch { }
        }

        // Minecraft
        var mcDir = GvConst.IsWindows
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft")
            : (GvConst.IsMac
                ? Path.Combine(home, "Library", "Application Support", "minecraft")
                : Path.Combine(home, ".minecraft"));
        if (Directory.Exists(mcDir))
            AddGame("Minecraft", "Minecraft", "", mcDir);

        // macOS /Applications & ~/Applications
        if (GvConst.IsMac)
        {
            foreach (var appRoot in new[] { "/Applications", Path.Combine(home, "Applications") })
            {
                try
                {
                    if (!Directory.Exists(appRoot)) continue;
                    foreach (var dir in Directory.GetDirectories(appRoot, "*.app"))
                    {
                        var name = Path.GetFileNameWithoutExtension(dir);
                        if (Regex.IsMatch(name, @"(GameVault|Steam|Epic|Battle\.net|Minecraft|Safari|Chrome|Firefox|Discord|Utilities|Xcode)", RegexOptions.IgnoreCase))
                            continue;
                        // Only include if Info.plist marks it as a game or if user launches it
                        var plist = Path.Combine(dir, "Contents", "Info.plist");
                        if (File.Exists(plist) && File.ReadAllText(plist).Contains("public.app-category.games", StringComparison.OrdinalIgnoreCase))
                            AddGame(name, "macOS App", name, dir);
                    }
                }
                catch { }
            }
        }

        var arr = new JsonArray();
        foreach (var item in found.Values.OrderBy(x => x["title"]?.ToString()))
            arr.Add((JsonNode)item);
        return arr;
    }

    public static (int pid, string procName, string title, string storefront, int rssMb)? DetectActiveGame(
        JsonArray installedGames, JsonArray customRules, JsonArray knownGames)
    {
        try
        {
            var procs = new List<(int pid, int rssMb, string comm)>();
            if (GvConst.IsWindows)
            {
                foreach (var pr in Process.GetProcesses())
                {
                    try
                    {
                        var comm = pr.ProcessName;
                        if (string.IsNullOrWhiteSpace(comm)) continue;
                        int rssMb = 0;
                        try { rssMb = (int)(pr.WorkingSet64 / (1024 * 1024)); } catch { }
                        if (comm.Equals("java", StringComparison.OrdinalIgnoreCase) || comm.Equals("javaw", StringComparison.OrdinalIgnoreCase))
                        {
                            var wt = "";
                            try { wt = pr.MainWindowTitle ?? ""; } catch { }
                            if (wt.Contains("Minecraft", StringComparison.OrdinalIgnoreCase))
                                return (pr.Id, "Minecraft", "Minecraft", "Minecraft", rssMb);
                            continue;
                        }
                        if (GvConst.ExcludedProcs.Contains(comm)) continue;
                        procs.Add((pr.Id, rssMb, comm));
                    }
                    catch { }
                }
            }
            else
            {
                var outp = RunCmd("/bin/ps", "-eo pid=,rss=,comm=");
                if (string.IsNullOrWhiteSpace(outp)) return null;
                foreach (var line in outp.Split('\n'))
                {
                    var m = Regex.Match(line.Trim(), @"^(\d+)\s+(\d+)\s+(.+)$");
                    if (!m.Success) continue;
                    int pid = int.Parse(m.Groups[1].Value);
                    int rssMb = int.Parse(m.Groups[2].Value) / 1024;
                    string comm = Path.GetFileName(m.Groups[3].Value.Trim());
                    if (string.IsNullOrWhiteSpace(comm) || GvConst.ExcludedProcs.Contains(comm)) continue;
                    procs.Add((pid, rssMb, comm));
                }
            }

            // 1. Custom rules
            if (customRules != null)
            {
                foreach (var r in customRules.OfType<JsonObject>())
                {
                    var exe = (r["exe"]?.ToString() ?? r["exe_name"]?.ToString() ?? "").Trim();
                    if (string.IsNullOrEmpty(exe)) continue;
                    foreach (var p in procs)
                    {
                        if (p.comm.Contains(exe, StringComparison.OrdinalIgnoreCase))
                            return (p.pid, p.comm, r["title"]?.ToString() ?? p.comm, r["storefront"]?.ToString() ?? "Direct", p.rssMb);
                    }
                }
            }

            // 2. Installed games (strict match: exact exe_name, exact normalized title, or proc contains >=6-char title)
            if (installedGames != null)
            {
                foreach (var g in installedGames.OfType<JsonObject>())
                {
                    var title = g["title"]?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(title) || GvConst.NonGameTitleRx.IsMatch(title)) continue;
                    var exe = g["exe_name"]?.ToString() ?? "";
                    var normTitle = Regex.Replace(title.ToLowerInvariant(), @"[^a-z0-9]", "");
                    foreach (var p in procs)
                    {
                        if (!string.IsNullOrEmpty(exe) && p.comm.Equals(exe, StringComparison.OrdinalIgnoreCase))
                            return (p.pid, p.comm, title, g["storefront"]?.ToString() ?? "PC", p.rssMb);
                        var normProc = Regex.Replace(p.comm.ToLowerInvariant(), @"[^a-z0-9]", "");
                        if (normProc == normTitle || (normTitle.Length >= 6 && normProc.Contains(normTitle)))
                            return (p.pid, p.comm, title, g["storefront"]?.ToString() ?? "PC", p.rssMb);
                    }
                }
            }

            // 3. Known catalog games (strict >=6-char match, skip non-game utilities)
            if (knownGames != null)
            {
                foreach (var g in knownGames.OfType<JsonObject>())
                {
                    var title = g["title"]?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(title) || GvConst.NonGameTitleRx.IsMatch(title) || GvConst.ExcludedProcs.Contains(title)) continue;
                    var normTitle = Regex.Replace(title.ToLowerInvariant(), @"[^a-z0-9]", "");
                    if (normTitle.Length < 6) continue;
                    foreach (var p in procs)
                    {
                        var normProc = Regex.Replace(p.comm.ToLowerInvariant(), @"[^a-z0-9]", "");
                        if (normProc == normTitle || normProc.Contains(normTitle))
                            return (p.pid, p.comm, title, "PC", p.rssMb);
                    }
                }
            }
        }
        catch { }
        return null;
    }

    public static void EnsureLinuxDesktopIntegration()
    {
        if (!GvConst.IsLinux) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            var xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrWhiteSpace(xdgData))
                xdgData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            var appsDir = Path.Combine(xdgData, "applications");
            var iconDir = Path.Combine(xdgData, "icons", "hicolor", "256x256", "apps");
            Directory.CreateDirectory(appsDir);
            Directory.CreateDirectory(iconDir);

            var iconPath = Path.Combine(iconDir, "gamevault-companion.png");
            using (var s = typeof(SystemProbe).Assembly.GetManifestResourceStream("GameVaultNative.gamevault.png"))
            {
                if (s != null)
                {
                    using var fs = File.Create(iconPath);
                    s.CopyTo(fs);
                }
            }

            var desktopPath = Path.Combine(appsDir, "gamevault-companion.desktop");
            var desktopTxt =
                "[Desktop Entry]\n" +
                "Type=Application\n" +
                "Name=GameVault Companion\n" +
                "Comment=Live Game Monitor & Cross-Device Telemetry\n" +
                $"Exec=\"{exe}\"\n" +
                "Icon=gamevault-companion\n" +
                "Terminal=false\n" +
                "Categories=Game;Utility;\n" +
                "StartupWMClass=GameVaultCompanion\n" +
                "StartupNotify=true\n";
            File.WriteAllText(desktopPath, desktopTxt);
            RunCmd("chmod", $"+x \"{desktopPath}\"", 1000);
            RunCmd("update-desktop-database", $"\"{appsDir}\"", 1500);
        }
        catch { }
    }
}

public sealed class ActiveSession
{
    public int Pid;
    public string ProcessName = "";
    public string Title = "";
    public string Storefront = "PC";
    public DateTime StartDt;
    public int Samples;
    public double LiveCpu;
    public double LiveGpu;
    public double SumCpu;
    public double SumGpu;
    public int PeakVram;
    public int? SessionNum;
    public int? EntryId;
}

public sealed class AgentSnapshot
{
    public JsonObject Overview = new();
    public JsonObject Monitor = new();
    public JsonObject Specs = new();
    public bool CloudOnline;
    public string UserName = "Player";
    public string LastSync = "-";
    public int PendingCount;
    public ActiveSession LocalSession;
    public double LocalCpu;
    public double LocalGpu;
    public int LocalVram;
}

public sealed class CompanionAgent
{
    public GvConfig Config { get; }
    public ApiClient Api { get; }
    public JsonObject Specs { get; }
    public ConcurrentQueue<(string cmd, string arg)> CmdQ { get; } = new();
    public CancellationTokenSource StopCts { get; } = new();
    public object SyncLock { get; } = new();
    public AgentSnapshot Snapshot { get; private set; } = new();
    public string LocalSha256 { get; }

    private JsonArray _installed = new();
    private JsonArray _customRules = new();
    private JsonArray _knownGames = new();
    private JsonArray _identities = new();
    private ActiveSession _current;
    private DateTime _lastConfig = DateTime.MinValue;
    private DateTime _lastScan = DateTime.MinValue;
    private DateTime _lastOverview = DateTime.MinValue;
    private DateTime _lastIdleHb = DateTime.MinValue;
    private int _lastScanId = 0;

    public CompanionAgent(GvConfig cfg)
    {
        Config = cfg;
        Api = new ApiClient(cfg.ServerUrl, cfg.AgentKey);
        Specs = SystemProbe.DetectSpecs();
        LocalSha256 = ComputeSelfSha256();
        LoadCache();
    }

    private static string ComputeSelfSha256()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return "";
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(exe);
            return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
        }
        catch { return ""; }
    }

    private void LoadCache()
    {
        try
        {
            if (File.Exists(GvConfig.CachePath))
            {
                var ov = JsonNode.Parse(File.ReadAllText(GvConfig.CachePath)) as JsonObject;
                if (ov != null) Snapshot.Overview = ov;
            }
        }
        catch { }
    }

    public bool TrySelfUpdate(JsonObject verInfo, bool force = false)
    {
        try
        {
            if (verInfo == null) return false;
            if (_current != null && !force) return false;
            string remoteSha = "";
            string dlUrl = "";
            if (GvConst.IsWindows)
            {
                remoteSha = (verInfo["windows_sha256"]?.ToString() ?? "").Trim().ToLowerInvariant();
                dlUrl = verInfo["windows_url"]?.ToString() ?? "";
            }
            else if (GvConst.IsMac)
            {
                bool isArm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
                remoteSha = (verInfo[isArm ? "macos_arm64_sha256" : "macos_x64_sha256"]?.ToString() ?? "").Trim().ToLowerInvariant();
                dlUrl = verInfo[isArm ? "macos_arm64_url" : "macos_x64_url"]?.ToString() ?? "";
            }
            else if (GvConst.IsLinux)
            {
                remoteSha = (verInfo["linux_sha256"]?.ToString() ?? "").Trim().ToLowerInvariant();
                dlUrl = verInfo["linux_url"]?.ToString() ?? "";
            }
            if (string.IsNullOrEmpty(remoteSha) || string.IsNullOrEmpty(dlUrl)) return false;
            var shaMarker = Path.Combine(GvConfig.DataDir, ".update_sha256");
            var curSha = File.Exists(shaMarker) ? File.ReadAllText(shaMarker).Trim().ToLowerInvariant() : LocalSha256;
            if (!string.IsNullOrEmpty(curSha) && remoteSha == curSha) return false;

            var bytes = Api.DownloadBytes(dlUrl);
            var dlSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (dlSha != remoteSha) return false;

            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;

            if (GvConst.IsWindows)
            {
                var tmpWin = exe + ".new";
                File.WriteAllBytes(tmpWin, bytes);
                try { File.WriteAllText(shaMarker, remoteSha); } catch { }
                Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 1 /nobreak >nul & move /y \"{tmpWin}\" \"{exe}\" & start \"\" \"{exe}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                StopCts.Cancel();
                return true;
            }

            var targetExe = exe;
            var tmp = exe + ".new";
            try
            {
                File.WriteAllBytes(tmp, bytes);
            }
            catch
            {
                // Fallback to user-writable DataDir (e.g. if installed via .deb into /usr/bin)
                Directory.CreateDirectory(GvConfig.DataDir);
                targetExe = Path.Combine(GvConfig.DataDir, "GameVaultCompanion");
                tmp = targetExe + ".new";
                File.WriteAllBytes(tmp, bytes);
            }
            SystemProbe.RunCmd("/bin/chmod", $"+x \"{tmp}\"");
            if (GvConst.IsMac)
            {
                SystemProbe.RunCmd("/usr/bin/xattr", $"-dr com.apple.quarantine \"{tmp}\"");
                SystemProbe.RunCmd("/usr/bin/codesign", $"--force --sign - \"{tmp}\"");
            }
            File.Move(tmp, targetExe, overwrite: true);
            try { File.WriteAllText(shaMarker, remoteSha); } catch { }
            Process.Start(new ProcessStartInfo(targetExe) { UseShellExecute = false });
            StopCts.Cancel();
            return true;
        }
        catch { return false; }
    }

    private void SyncRigAndGames(int scanId = 0)
    {
        _installed = SystemProbe.ScanInstalledGames();
        Api.Request("POST", "/api/agent/register-rig", Specs);
        var body = new JsonObject
        {
            ["rig_name"] = Specs["rig_name"]?.ToString() ?? "PC",
            ["games"] = _installed.DeepClone(),
            ["scan_id"] = scanId
        };
        Api.Request("POST", "/api/agent/installed-games", body);
        _lastScan = DateTime.UtcNow;
    }

    private void RefreshOverview(bool force)
    {
        if (!force && (DateTime.UtcNow - _lastOverview).TotalSeconds < 2.0) return;
        var ov = Api.Request("GET", "/api/agent/overview");
        if (ov != null && ov["ok"]?.GetValue<bool>() == true)
        {
            _identities = ov["identities"] as JsonArray ?? _identities;
            try { File.WriteAllText(GvConfig.CachePath, ov.ToJsonString()); } catch { }
            var u = ov["user"] as JsonObject;
            var fullName = u != null ? $"{u["first_name"]} {u["last_name"]}".Trim() : "";
            if (string.IsNullOrEmpty(fullName)) fullName = u?["name"]?.ToString() ?? Config.UserName;
            lock (SyncLock)
            {
                Snapshot.Overview = ov;
                Snapshot.Monitor = ov["monitor"] as JsonObject ?? Snapshot.Monitor;
                Snapshot.CloudOnline = true;
                Snapshot.LastSync = DateTime.Now.ToString("HH:mm:ss");
                Snapshot.UserName = fullName;
            }
        }
        else
        {
            lock (SyncLock) { Snapshot.CloudOnline = false; }
        }
        _lastOverview = DateTime.UtcNow;
    }

    private void FlushSession(ActiveSession cs)
    {
        if (cs == null || cs.Samples <= 0) return;
        var endDt = DateTime.Now;
        if ((endDt - cs.StartDt).TotalSeconds < 1) endDt = cs.StartDt.AddSeconds(1);
        var playerName = _identities.OfType<JsonObject>().FirstOrDefault()?["player_name"]?.ToString() ?? Config.UserName;
        var payload = new JsonObject
        {
            ["rig_name"] = Specs["rig_name"]?.ToString() ?? "PC",
            ["rig"] = Specs.DeepClone(),
            ["process_name"] = cs.ProcessName,
            ["game"] = new JsonObject { ["title"] = cs.Title, ["storefront"] = cs.Storefront },
            ["game_version"] = "1.0",
            ["driver_version"] = Specs["driver_version"]?.ToString() ?? "",
            ["graphics_preset"] = "High",
            ["player_name"] = playerName,
            ["start_time"] = cs.StartDt.ToString("yyyy-MM-ddTHH:mm:ss"),
            ["end_time"] = endDt.ToString("yyyy-MM-ddTHH:mm:ss"),
            ["avg_fps"] = 0.0,
            ["avg_cpu"] = Math.Round(cs.SumCpu / cs.Samples, 2),
            ["avg_gpu"] = Math.Round(cs.SumGpu / cs.Samples, 2),
            ["peak_vram"] = cs.PeakVram,
            ["session_num"] = cs.SessionNum,
            ["entry_id"] = cs.EntryId
        };
        var res = Api.Request("POST", "/api/agent/session", payload);
        if (res == null || res["ok"]?.GetValue<bool>() != true)
        {
            try { File.AppendAllText(GvConfig.PendingPath, payload.ToJsonString() + "\n"); } catch { }
        }
    }

    private void FlushOffline()
    {
        if (!File.Exists(GvConfig.PendingPath)) return;
        try
        {
            var lines = File.ReadAllLines(GvConfig.PendingPath).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            if (lines.Count == 0) return;
            var rem = new List<string>();
            foreach (var ln in lines)
            {
                var node = JsonNode.Parse(ln);
                var res = Api.Request("POST", "/api/agent/session", node);
                if (res == null || res["ok"]?.GetValue<bool>() != true) rem.Add(ln);
            }
            if (rem.Count == 0) File.Delete(GvConfig.PendingPath);
            else File.WriteAllLines(GvConfig.PendingPath, rem);
        }
        catch { }
    }

    public void RunLoop()
    {
        var cfg = Api.Request("GET", "/api/agent/config");
        if (cfg != null && cfg["ok"]?.GetValue<bool>() == true)
        {
            _customRules = cfg["custom_rules"] as JsonArray ?? new JsonArray();
            _knownGames = cfg["known_games"] as JsonArray ?? new JsonArray();
            if (TrySelfUpdate(cfg["companion_update"] as JsonObject)) return;
            _lastConfig = DateTime.UtcNow;
        }
        SyncRigAndGames();
        RefreshOverview(true);

        while (!StopCts.IsCancellationRequested)
        {
            while (CmdQ.TryDequeue(out var item))
            {
                if (item.cmd == "refresh") RefreshOverview(true);
                else if (item.cmd == "scan") { SyncRigAndGames(_lastScanId); RefreshOverview(true); }
                else if (item.cmd == "switch_rig")
                {
                    Api.Request("POST", "/api/agent/select-rig", new JsonObject { ["rig_name"] = item.arg });
                    RefreshOverview(true);
                }
            }

            if ((DateTime.UtcNow - _lastConfig).TotalSeconds >= 10)
            {
                var c = Api.Request("GET", "/api/agent/config");
                if (c != null && c["ok"]?.GetValue<bool>() == true)
                {
                    _customRules = c["custom_rules"] as JsonArray ?? _customRules;
                    _knownGames = c["known_games"] as JsonArray ?? _knownGames;
                    FlushOffline();
                    if (TrySelfUpdate(c["companion_update"] as JsonObject)) return;
                }
                _lastConfig = DateTime.UtcNow;
            }

            if ((DateTime.UtcNow - _lastScan).TotalSeconds >= 60) SyncRigAndGames();

            var (cpu, gpu, vram) = SystemProbe.SampleMetrics();
            var det = SystemProbe.DetectActiveGame(_installed, _customRules, _knownGames);

            if (det == null && _current != null)
            {
                FlushSession(_current);
                _current = null;
            }
            else if (det != null && _current != null && (det.Value.pid != _current.Pid || det.Value.title != _current.Title))
            {
                FlushSession(_current);
                _current = null;
            }

            if (det != null)
            {
                if (_current == null)
                {
                    _current = new ActiveSession
                    {
                        Pid = det.Value.pid,
                        ProcessName = det.Value.procName,
                        Title = det.Value.title,
                        Storefront = det.Value.storefront,
                        StartDt = DateTime.Now
                    };
                }
                _current.Samples++;
                _current.LiveCpu = cpu;
                _current.LiveGpu = gpu;
                _current.SumCpu += cpu;
                _current.SumGpu += gpu;
                _current.PeakVram = Math.Max(_current.PeakVram, Math.Max(vram, det.Value.rssMb));
                var endDt = DateTime.Now;
                if (endDt <= _current.StartDt) endDt = _current.StartDt.AddSeconds(1);
                var hb = Api.Request("POST", "/api/agent/heartbeat", new JsonObject
                {
                    ["rig_name"] = Specs["rig_name"]?.ToString() ?? "PC",
                    ["specs"] = Specs.DeepClone(),
                    ["active_session"] = new JsonObject
                    {
                        ["open_now"] = _current.Samples == 1,
                        ["pid"] = _current.Pid,
                        ["process_name"] = _current.ProcessName,
                        ["game"] = new JsonObject { ["title"] = _current.Title, ["storefront"] = _current.Storefront },
                        ["game_version"] = "1.0",
                        ["driver_version"] = Specs["driver_version"]?.ToString() ?? "",
                        ["graphics_preset"] = "High",
                        ["player_name"] = _identities.OfType<JsonObject>().FirstOrDefault()?["player_name"]?.ToString() ?? Config.UserName,
                        ["start_time"] = _current.StartDt.ToString("yyyy-MM-ddTHH:mm:ss"),
                        ["end_time"] = endDt.ToString("yyyy-MM-ddTHH:mm:ss"),
                        ["elapsed_sec"] = Math.Round((DateTime.Now - _current.StartDt).TotalSeconds, 1),
                        ["live_fps"] = 0.0,
                        ["live_cpu"] = _current.LiveCpu,
                        ["live_gpu"] = _current.LiveGpu,
                        ["live_vram"] = _current.PeakVram,
                        ["avg_fps"] = 0.0,
                        ["avg_cpu"] = Math.Round(_current.SumCpu / _current.Samples, 2),
                        ["avg_gpu"] = Math.Round(_current.SumGpu / _current.Samples, 2),
                        ["peak_vram"] = _current.PeakVram,
                        ["session_num"] = _current.SessionNum,
                        ["entry_id"] = _current.EntryId
                    }
                });
                if (hb != null && hb["ok"]?.GetValue<bool>() == true)
                {
                    if (hb["session_num"] != null) _current.SessionNum = hb["session_num"]?.GetValue<int>();
                    if (hb["entry_id"] != null) _current.EntryId = hb["entry_id"]?.GetValue<int>();
                    var rs = hb["scan_requested_id"]?.GetValue<int>() ?? 0;
                    if (rs > _lastScanId) { _lastScanId = rs; SyncRigAndGames(rs); }
                }
            }
            else if ((DateTime.UtcNow - _lastIdleHb).TotalSeconds >= 2)
            {
                var hb = Api.Request("POST", "/api/agent/heartbeat", new JsonObject
                {
                    ["rig_name"] = Specs["rig_name"]?.ToString() ?? "PC",
                    ["specs"] = Specs.DeepClone(),
                    ["active_session"] = null
                });
                if (hb != null && hb["ok"]?.GetValue<bool>() == true)
                {
                    var rs = hb["scan_requested_id"]?.GetValue<int>() ?? 0;
                    if (rs > _lastScanId) { _lastScanId = rs; SyncRigAndGames(rs); }
                }
                _lastIdleHb = DateTime.UtcNow;
            }

            RefreshOverview(false);
            int pend = 0;
            try { if (File.Exists(GvConfig.PendingPath)) pend = File.ReadAllLines(GvConfig.PendingPath).Length; } catch { }
            lock (SyncLock)
            {
                Snapshot.Specs = Specs;
                Snapshot.LocalSession = _current;
                Snapshot.LocalCpu = cpu;
                Snapshot.LocalGpu = gpu;
                Snapshot.LocalVram = vram;
                Snapshot.PendingCount = pend;
            }
            Thread.Sleep(1000);
        }

        if (_current != null) FlushSession(_current);
    }
}
