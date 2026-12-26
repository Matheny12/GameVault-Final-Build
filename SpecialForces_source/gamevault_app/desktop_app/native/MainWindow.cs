using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace GameVaultNative;

public sealed class MainWindow : Window
{
    private readonly CompanionAgent _agent;
    private readonly TextBlock _lblCloud, _lblMeta;
    private readonly ComboBox _cboRig;
    private bool _suppressRigEvt;
    private DateTime _pendingRigUntil = DateTime.MinValue;
    private string _pendingRigVal = "";

    private JsonObject _ov = new();
    private List<JsonObject> _lib = new(), _sess = new(), _stats = new(), _cat = new(), _friends = new(), _peers = new(), _rigs = new(), _ids = new(), _rules = new(), _admin = new();
    private string _catTab = "games";

    private readonly Dictionary<string, (Button btn, Control page)> _tabs = new();
    private readonly StackPanel _tabBar = new() { Orientation = Orientation.Horizontal, Spacing = 4, Background = GvTheme.Card2, Margin = new Thickness(0, 0, 0, 8) };
    private readonly Grid _tabHost = new();
    private string _activeTab = "";

    // Dashboard controls
    private readonly TextBlock _dTotal, _dRate, _dRating, _dHours, _dLongest, _dSub;
    private readonly DarkTable _trDashGenres, _trDashTop;

    // Live Monitor controls
    private readonly TextBlock _lBanner, _lTitle, _lSub, _lFps, _lCpu, _lGpu, _lVram, _lTime, _lSpecs;
    private readonly DarkTable _trDevices;

    // Library controls
    private readonly TextBox _libQ;
    private readonly ComboBox _libSt;
    private readonly DarkTable _trLib;

    // Sessions, Stats, Catalog, Friends, Account, Admin controls
    private readonly DarkTable _trSess, _trStats, _trCat, _trFriends, _trPeers, _trRigs, _trIds, _trRules, _trAdmin;
    private readonly TextBox _accFirst, _accLast, _accEmail;
    private readonly TextBlock _accPlan, _admBill;
    private bool _adminAdded = false;
    private int _catSubIdx = 0;

    public MainWindow(CompanionAgent agent)
    {
        _agent = agent;
        Title = $"GameVault Desktop Companion ({GvConst.OsKind})";
        Width = 1040;
        Height = 690;
        MinWidth = 780;
        MinHeight = 520;
        Background = GvTheme.Bg;

        var root = new DockPanel();

        // Top Header
        var top = new Border { Background = GvTheme.Card, BorderBrush = GvTheme.Border, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 10) };
        var topStack = new StackPanel { Spacing = 8 };

        var r1 = new DockPanel();
        var titleBlock = new TextBlock { Text = "GameVault Desktop Companion", Foreground = GvTheme.White, FontSize = 16, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
        _lblCloud = new TextBlock { Text = "[SYNC] Connecting...", Foreground = GvTheme.Green, FontSize = 12, FontWeight = FontWeight.Bold, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _lblMeta = new TextBlock { Text = "", Foreground = GvTheme.Muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(titleBlock, Dock.Left);
        DockPanel.SetDock(_lblCloud, Dock.Left);
        DockPanel.SetDock(_lblMeta, Dock.Right);
        r1.Children.Add(titleBlock);
        r1.Children.Add(_lblCloud);
        r1.Children.Add(_lblMeta);
        topStack.Children.Add(r1);

        var r2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        r2.Children.Add(new TextBlock { Text = "Tracked PC:", Foreground = GvTheme.Muted, FontSize = 12, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });
        _cboRig = new ComboBox { Width = 240, Background = GvTheme.Card2, Foreground = GvTheme.White, ItemsSource = new[] { "Auto (Active / Latest PC)" }, SelectedIndex = 0 };
        _cboRig.SelectionChanged += (_, _) =>
        {
            if (_suppressRigEvt || _cboRig.SelectedItem == null) return;
            var val = _cboRig.SelectedItem.ToString();
            _pendingRigUntil = DateTime.UtcNow.AddSeconds(4);
            _pendingRigVal = val;
            _agent.CmdQ.Enqueue(("switch_rig", val.StartsWith("Auto") ? "auto" : val));
        };
        r2.Children.Add(_cboRig);
        r2.Children.Add(Ui.Btn("Scan Games", () => _agent.CmdQ.Enqueue(("scan", ""))));
        r2.Children.Add(Ui.Btn("Sync Now", () => _agent.CmdQ.Enqueue(("refresh", ""))));
        r2.Children.Add(Ui.Btn("Open Web App", () => Ui.OpenUrl(_agent.Api.ServerUrl), true));
        r2.Children.Add(Ui.Btn("Check Updates", CheckUpdates));
        r2.Children.Add(Ui.Btn("Switch Account", SwitchAccount));
        topStack.Children.Add(r2);

        top.Child = topStack;
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        var body = new DockPanel { Margin = new Thickness(10) };
        DockPanel.SetDock(_tabBar, Dock.Top);
        body.Children.Add(_tabBar);
        body.Children.Add(_tabHost);
        root.Children.Add(body);
        Content = root;

        // 1. Dashboard
        var dashPage = new DockPanel { Margin = new Thickness(4) };
        var dKpiGrid = new UniformGrid { Columns = 5, Margin = new Thickness(0, 0, 0, 8) };
        (var c1, _dTotal) = Ui.KpiCard("Total Titles", true);
        (var c2, _dRate) = Ui.KpiCard("Completion Rate");
        (var c3, _dRating) = Ui.KpiCard("Avg Rating (1-10)");
        (var c4, _dHours) = Ui.KpiCard("Total Hours");
        (var c5, _dLongest) = Ui.KpiCard("Longest Played");
        foreach (var c in new[] { c1, c2, c3, c4, c5 }) { c.Margin = new Thickness(0, 0, 6, 0); dKpiGrid.Children.Add(c); }
        DockPanel.SetDock(dKpiGrid, Dock.Top);
        dashPage.Children.Add(dKpiGrid);

        _dSub = new TextBlock { Text = "", Foreground = GvTheme.Muted, FontSize = 12, FontWeight = FontWeight.Bold, Margin = new Thickness(4, 0, 4, 8) };
        DockPanel.SetDock(_dSub, Dock.Top);
        dashPage.Children.Add(_dSub);

        var dSplit = new UniformGrid { Columns = 2 };
        _trDashGenres = new DarkTable(new[] { "Genre", "Titles", "Hours" }, new[] { 220, 90, 110 });
        _trDashTop = new DarkTable(new[] { "Title", "Status", "Hours", "Done" }, new[] { 200, 100, 90, 80 });
        _trDashGenres.Container.Margin = new Thickness(0, 0, 6, 0);
        dSplit.Children.Add(_trDashGenres.Container);
        dSplit.Children.Add(_trDashTop.Container);
        dashPage.Children.Add(dSplit);
        AddTab("Dashboard", dashPage);

        // 2. Live Monitor
        var livePage = new DockPanel { Margin = new Thickness(4) };
        var liveBannerCard = new Border { Background = GvTheme.Card, BorderBrush = GvTheme.Border, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10), Margin = new Thickness(0, 0, 0, 8) };
        _lBanner = new TextBlock { Text = "Standby", Foreground = GvTheme.Green, FontSize = 12, FontWeight = FontWeight.Bold };
        _lTitle = new TextBlock { Text = "Waiting for a game launch...", Foreground = GvTheme.White, FontSize = 18, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 2, 0, 2) };
        _lSub = new TextBlock { Text = "", Foreground = GvTheme.Muted, FontSize = 12 };
        liveBannerCard.Child = new StackPanel { Children = { _lBanner, _lTitle, _lSub } };
        DockPanel.SetDock(liveBannerCard, Dock.Top);
        livePage.Children.Add(liveBannerCard);

        var lKpiGrid = new UniformGrid { Columns = 5, Margin = new Thickness(0, 0, 0, 8) };
        (var lk1, _lFps) = Ui.KpiCard("Live / Avg FPS", true);
        (var lk2, _lCpu) = Ui.KpiCard("Live / Avg CPU");
        (var lk3, _lGpu) = Ui.KpiCard("Live / Avg GPU");
        (var lk4, _lVram) = Ui.KpiCard("Peak RAM/VRAM");
        (var lk5, _lTime) = Ui.KpiCard("Status / Elapsed");
        foreach (var c in new[] { lk1, lk2, lk3, lk4, lk5 }) { c.Margin = new Thickness(0, 0, 6, 0); lKpiGrid.Children.Add(c); }
        DockPanel.SetDock(lKpiGrid, Dock.Top);
        livePage.Children.Add(lKpiGrid);

        var lMid = new Grid { ColumnDefinitions = new ColumnDefinitions("340,*") };
        var spCard = new Border { Background = GvTheme.Card, BorderBrush = GvTheme.Border, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Margin = new Thickness(0, 0, 8, 0) };
        _lSpecs = new TextBlock { Text = "", Foreground = GvTheme.Text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        spCard.Child = new StackPanel { Children = { new TextBlock { Text = "Tracked Hardware Specs", Foreground = GvTheme.White, FontSize = 13, FontWeight = FontWeight.Bold }, _lSpecs } };
        Grid.SetColumn(spCard, 0);
        lMid.Children.Add(spCard);

        _trDevices = new DarkTable(new[] { "Device", "Status", "Playing Game", "Live FPS", "CPU / GPU" }, new[] { 150, 90, 180, 80, 110 });
        Grid.SetColumn(_trDevices.Container, 1);
        lMid.Children.Add(_trDevices.Container);
        livePage.Children.Add(lMid);
        AddTab("Live Monitor", livePage);

        // 3. Library & Games
        var libPage = new DockPanel { Margin = new Thickness(4) };
        var libBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 8) };
        _libQ = Ui.DarkInput("", false, 200);
        _libSt = new ComboBox { ItemsSource = new[] { "All Statuses", "Playing", "Backlog", "Completed", "Dropped", "Unfinished" }, SelectedIndex = 0, Width = 140, Background = GvTheme.Card2, Foreground = GvTheme.White };
        libBar.Children.Add(new TextBlock { Text = "Filter:", Foreground = GvTheme.Muted, VerticalAlignment = VerticalAlignment.Center });
        libBar.Children.Add(_libQ);
        libBar.Children.Add(_libSt);
        libBar.Children.Add(Ui.Btn("+ Add Game", AddLibraryGame, true));
        libBar.Children.Add(Ui.Btn("Edit Selected", EditLibraryGame));
        libBar.Children.Add(Ui.Btn("Delete Selected", DeleteLibraryGame));
        DockPanel.SetDock(libBar, Dock.Top);
        libPage.Children.Add(libBar);
        _trLib = new DarkTable(new[] { "Title", "Platform", "Store", "Status", "Hours", "Done %", "Rating" }, new[] { 240, 100, 110, 100, 80, 80, 80 });
        libPage.Children.Add(_trLib.Container);
        AddTab("Library & Games", libPage);

        // 4. Sessions & Perf
        var sessPage = new DockPanel { Margin = new Thickness(4) };
        var sessBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 8) };
        sessBar.Children.Add(Ui.Btn("+ Log Session", LogSession, true));
        sessBar.Children.Add(Ui.Btn("Delete Session", DeleteSession));
        DockPanel.SetDock(sessBar, Dock.Top);
        sessPage.Children.Add(sessBar);
        _trSess = new DarkTable(new[] { "Game", "Rig", "FPS", "Preset", "CPU", "GPU", "VRAM", "When" }, new[] { 200, 130, 70, 80, 70, 70, 80, 140 });
        sessPage.Children.Add(_trSess.Container);
        AddTab("Sessions & Perf", sessPage);

        // 5. Player Stats
        var statsPage = new DockPanel { Margin = new Thickness(4) };
        var statsBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 8) };
        statsBar.Children.Add(Ui.Btn("+ Add Stat", AddStat, true));
        statsBar.Children.Add(Ui.Btn("Delete Stat", DeleteStat));
        statsBar.Children.Add(Ui.Btn("Lookup Online Stats", LookupStats));
        DockPanel.SetDock(statsBar, Dock.Top);
        statsPage.Children.Add(statsBar);
        _trStats = new DarkTable(new[] { "Game", "Player", "Metric", "Value", "Synced" }, new[] { 200, 150, 160, 120, 160 });
        statsPage.Children.Add(_trStats.Container);
        AddTab("Player Stats", statsPage);

        // 6. Catalog
        var catPage = new DockPanel { Margin = new Thickness(4) };
        var catBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 8) };
        var catTabs = new[] { ("Games", "games"), ("Genres", "genres"), ("Platforms", "platforms"), ("Developers", "developers"), ("Publishers", "publishers") };
        for (int i = 0; i < catTabs.Length; i++)
        {
            int idx = i;
            var key = catTabs[i].Item2;
            catBar.Children.Add(Ui.Btn(catTabs[i].Item1, () => { _catTab = key; _catSubIdx = idx; RenderOverview(); }));
        }
        catBar.Children.Add(Ui.Btn("+ Add", AddCatalogItem, true));
        catBar.Children.Add(Ui.Btn("Delete", DeleteCatalogItem));
        DockPanel.SetDock(catBar, Dock.Top);
        catPage.Children.Add(catBar);
        _trCat = new DarkTable(new[] { "ID", "Name", "Type / Info", "Extra" }, new[] { 70, 260, 200, 200 });
        catPage.Children.Add(_trCat.Container);
        AddTab("Catalog", catPage);

        // 7. Friends & Peers
        var frPage = new DockPanel { Margin = new Thickness(4) };
        var frBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 8) };
        frBar.Children.Add(Ui.Btn("+ Add Friend", AddFriend, true));
        frBar.Children.Add(Ui.Btn("Remove Friend", RemoveFriend));
        frBar.Children.Add(Ui.Btn("+ Add Peer", AddPeer));
        frBar.Children.Add(Ui.Btn("Delete Peer", DeletePeer));
        frBar.Children.Add(Ui.Btn("Search Accounts", async () => await Ui.OpenSearchUsersModal(this, _agent.Api)));
        DockPanel.SetDock(frBar, Dock.Top);
        frPage.Children.Add(frBar);
        var frSplit = new UniformGrid { Columns = 2 };
        _trFriends = new DarkTable(new[] { "Friend", "Email", "Status", "Playing", "Games" }, new[] { 140, 160, 90, 130, 60 });
        _trPeers = new DarkTable(new[] { "Peer", "Platform", "Handle", "Notes" }, new[] { 140, 110, 140, 160 });
        _trFriends.Container.Margin = new Thickness(0, 0, 6, 0);
        frSplit.Children.Add(_trFriends.Container);
        frSplit.Children.Add(_trPeers.Container);
        frPage.Children.Add(frSplit);
        AddTab("Friends & Peers", frPage);

        // 8. Account & PCs
        var accPage = new StackPanel { Margin = new Thickness(6), Spacing = 10 };
        _accPlan = new TextBlock { Text = "", Foreground = GvTheme.Accent, FontSize = 13, FontWeight = FontWeight.Bold };
        accPage.Children.Add(_accPlan);
        var profRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _accFirst = Ui.DarkInput("", false, 160);
        _accLast = Ui.DarkInput("", false, 160);
        _accEmail = Ui.DarkInput("", false, 220);
        profRow.Children.Add(_accFirst);
        profRow.Children.Add(_accLast);
        profRow.Children.Add(_accEmail);
        profRow.Children.Add(Ui.Btn("Save Profile", SaveProfile, true));
        profRow.Children.Add(Ui.Btn("Change Password", ChangePassword));
        profRow.Children.Add(Ui.Btn("Buy Founder's Pass ($4.99)", BuyFounderPass, true));
        accPage.Children.Add(profRow);

        var accSplit = new UniformGrid { Columns = 3, Height = 360 };
        _trRigs = new DarkTable(new[] { "Rig", "CPU", "GPU", "RAM" }, new[] { 120, 120, 120, 60 });
        _trIds = new DarkTable(new[] { "Platform", "Handle", "Verified" }, new[] { 100, 160, 80 });
        _trRules = new DarkTable(new[] { "Exe", "Title", "Store" }, new[] { 120, 140, 90 });
        _trRigs.Container.Margin = new Thickness(0, 0, 6, 0);
        _trIds.Container.Margin = new Thickness(0, 0, 6, 0);
        accSplit.Children.Add(_trRigs.Container);
        accSplit.Children.Add(_trIds.Container);
        accSplit.Children.Add(_trRules.Container);
        accPage.Children.Add(accSplit);

        var accBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        accBtns.Children.Add(Ui.Btn("+ Add Rule", AddRule, true));
        accBtns.Children.Add(Ui.Btn("Delete Rule", DeleteRule));
        accBtns.Children.Add(Ui.Btn("Delete Rig", DeleteRig));
        accBtns.Children.Add(Ui.Btn("Search Accounts", async () => await Ui.OpenSearchUsersModal(this, _agent.Api)));
        accPage.Children.Add(accBtns);
        AddTab("Account & PCs", accPage);

        // 9. Admin (lazy-shown)
        var admPage = new DockPanel { Margin = new Thickness(4) };
        var admBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 8) };
        admBar.Children.Add(Ui.Btn("Give / Revoke Founder Pass", () => ToggleEntitlement("has_founder_pass"), true));
        admBar.Children.Add(Ui.Btn("Make / Revoke Admin", () => ToggleEntitlement("is_admin")));
        admBar.Children.Add(Ui.Btn("Ban / Unban", BanOrUnbanUser));
        admBar.Children.Add(Ui.Btn("Remove Account", RemoveUserAccount));
        admBar.Children.Add(Ui.Btn("Connect Bank / Debit", async () => await Ui.OpenBankDebitModal(this, ApiAction)));
        admBar.Children.Add(Ui.Btn("Pull My 50% Share", PullShare, true));
        admBar.Children.Add(Ui.Btn("Search Accounts", async () => await Ui.OpenSearchUsersModal(this, _agent.Api)));
        DockPanel.SetDock(admBar, Dock.Top);
        admPage.Children.Add(admBar);
        _admBill = new TextBlock { Text = "", Foreground = GvTheme.Text, FontSize = 12, FontWeight = FontWeight.Bold, Margin = new Thickness(4, 0, 4, 8) };
        DockPanel.SetDock(_admBill, Dock.Top);
        admPage.Children.Add(_admBill);
        _trAdmin = new DarkTable(new[] { "ID", "User", "Email", "Plan", "Admin", "Founder Pass", "Status", "Rigs", "Games" }, new[] { 50, 145, 195, 80, 65, 95, 75, 50, 60 });
        admPage.Children.Add(_trAdmin.Container);
        _tabs["Admin"] = (null, admPage);

        SelectTab("Live Monitor");

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Closing += (_, _) => _agent.StopCts.Cancel();
    }

    private void AddTab(string name, Control page)
    {
        var btn = new Button
        {
            Content = name,
            Background = GvTheme.Card2,
            Foreground = GvTheme.Muted,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12, 7),
            CornerRadius = new CornerRadius(5),
            FontSize = 12,
            FontWeight = FontWeight.Bold
        };
        btn.Click += (_, _) => SelectTab(name);
        _tabBar.Children.Add(btn);
        page.IsVisible = false;
        _tabHost.Children.Add(page);
        _tabs[name] = (btn, page);
    }

    private void EnsureAdminTab()
    {
        if (_adminAdded) return;
        _adminAdded = true;
        var page = _tabs["Admin"].page;
        var btn = new Button
        {
            Content = "Admin",
            Background = GvTheme.Card2,
            Foreground = GvTheme.Muted,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12, 7),
            CornerRadius = new CornerRadius(5),
            FontSize = 12,
            FontWeight = FontWeight.Bold
        };
        btn.Click += (_, _) => SelectTab("Admin");
        _tabBar.Children.Add(btn);
        page.IsVisible = false;
        _tabHost.Children.Add(page);
        _tabs["Admin"] = (btn, page);
    }

    private void SelectTab(string name)
    {
        _activeTab = name;
        foreach (var kv in _tabs)
        {
            bool on = kv.Key == name;
            kv.Value.page.IsVisible = on;
            if (kv.Value.btn != null)
            {
                kv.Value.btn.Background = on ? GvTheme.Accent : GvTheme.Card2;
                kv.Value.btn.Foreground = on ? GvTheme.White : GvTheme.Muted;
            }
        }
    }

    private bool ApiAction(string method, string path, JsonObject body = null, string okMsg = null)
    {
        var res = _agent.Api.Request(method, path, body ?? new JsonObject());
        if (res == null || res["ok"]?.GetValue<bool>() != true)
        {
            var err = res?["error"]?.ToString() ?? "Request failed (server unreachable).";
            _ = Ui.ShowMsg(this, "GameVault", err);
            return false;
        }
        _agent.CmdQ.Enqueue(("refresh", ""));
        if (!string.IsNullOrEmpty(okMsg)) _ = Ui.ShowMsg(this, "GameVault", okMsg);
        return true;
    }

    private async void CheckUpdates()
    {
        var ver = _agent.Api.Request("GET", "/api/agent/version");
        if (ver == null || ver["ok"]?.GetValue<bool>() != true)
        {
            await Ui.ShowMsg(this, "GameVault Updates", $"Could not reach {_agent.Api.ServerUrl}.");
            return;
        }
        if (await Ui.Confirm(this, "GameVault Updates", $"Latest version on server: v{ver["version"]}. Download and restart if newer?"))
        {
            if (!_agent.TrySelfUpdate(ver, true))
                await Ui.ShowMsg(this, "GameVault Updates", "You are already on the latest native build (or download skipped).");
            else
                Close();
        }
    }

    private async void SwitchAccount()
    {
        var cfg = await Ui.OpenSignIn(this, _agent.Api.ServerUrl);
        if (cfg != null && !string.IsNullOrEmpty(cfg.AgentKey))
        {
            cfg.Save();
            _agent.Api.ServerUrl = cfg.ServerUrl;
            _agent.Api.AgentKey = cfg.AgentKey;
            _agent.Config.UserName = cfg.UserName;
            _agent.CmdQ.Enqueue(("scan", ""));
            _agent.CmdQ.Enqueue(("refresh", ""));
        }
    }

    private void Tick()
    {
        if (_agent.StopCts.IsCancellationRequested) { Close(); return; }
        AgentSnapshot sn;
        lock (_agent.SyncLock) sn = _agent.Snapshot;
        if (sn == null) return;

        _ov = sn.Overview ?? new JsonObject();
        var mon = sn.Monitor ?? new JsonObject();
        var lsess = sn.LocalSession;
        var actDevs = mon["active_devices"] as JsonArray ?? new JsonArray();

        _lblCloud.Text = lsess != null ? "[REC] Recording Live" : (actDevs.Count > 0 ? "[REMOTE LIVE] Active Device" : (sn.CloudOnline ? "[OK] Cloud Synced 24/7" : "[OFFLINE] Queueing"));
        _lblCloud.Foreground = lsess != null ? GvTheme.Accent : (sn.CloudOnline ? GvTheme.Green : GvTheme.Red);
        _lblMeta.Text = $"{sn.UserName} | {GvConst.OsKind} | Synced {sn.LastSync} | Queue: {sn.PendingCount}";

        // Live Monitor
        var sp = (mon["pc_specs"] as JsonObject) ?? sn.Specs ?? new JsonObject();
        _lSpecs.Text = $"Rig: {sp["rig_name"]}\nCPU: {sp["cpu_model"]}\nGPU: {sp["gpu_model"]}\nOS/Driver: {sp["driver_version"]}\nRAM: {sp["ram_gb"]} GB";
        if (lsess != null)
        {
            int n = Math.Max(1, lsess.Samples);
            int el = (int)(DateTime.Now - lsess.StartDt).TotalSeconds;
            _lBanner.Text = $"[REC] Playing on This {GvConst.OsKind} Device";
            _lBanner.Foreground = GvTheme.Green;
            _lTitle.Text = lsess.Title;
            _lSub.Text = $"Process: {lsess.ProcessName} | {lsess.Storefront} | {sp["rig_name"]}";
            _lFps.Text = "-";
            _lCpu.Text = $"{lsess.LiveCpu:F0}% / {lsess.SumCpu / n:F0}%";
            _lGpu.Text = $"{lsess.LiveGpu:F0}% / {lsess.SumGpu / n:F0}%";
            _lVram.Text = $"{lsess.PeakVram} MB";
            _lTime.Text = $"{el / 60}m {el % 60}s";
        }
        else if (actDevs.Count > 0 && actDevs[0] is JsonObject ad)
        {
            _lBanner.Text = $"[REMOTE LIVE] Playing on {ad["rig_name"]}";
            _lBanner.Foreground = GvTheme.Green;
            _lTitle.Text = ad["game_title"]?.ToString() ?? "Game";
            _lSub.Text = $"Active on {ad["rig_name"]} ({ad["storefront"]})";
            _lFps.Text = $"{ad["live_fps"]} / {ad["avg_fps"]}";
            _lCpu.Text = $"{ad["live_cpu"]}%";
            _lGpu.Text = $"{ad["live_gpu"]}%";
            _lVram.Text = $"{ad["peak_vram"]} MB";
            _lTime.Text = "Remote Live";
        }
        else
        {
            _lBanner.Text = $"[READY] {GvConst.OsKind} Monitor Standby (Always Recording)";
            _lBanner.Foreground = GvTheme.Accent;
            _lTitle.Text = $"Ready on {sp["rig_name"]}";
            _lSub.Text = "Launch any game on this computer or watch other connected PCs live below.";
            _lFps.Text = "Idle";
            _lCpu.Text = $"{sn.LocalCpu:F0}%";
            _lGpu.Text = $"{sn.LocalGpu:F0}%";
            _lVram.Text = $"{sn.LocalVram} MB";
            _lTime.Text = sn.CloudOnline ? "Cloud Ready" : "Offline Queue";
        }

        var krigs = mon["known_rigs"] as JsonArray ?? new JsonArray();
        var choices = new List<string> { "Auto (Active / Latest PC)" };
        var devRows = new List<string[]>();
        foreach (var r in krigs.OfType<JsonObject>())
        {
            var rn = r["rig_name"]?.ToString() ?? "";
            if (!string.IsNullOrEmpty(rn)) choices.Add(rn);
            bool pl = r["playing"]?.GetValue<bool>() == true;
            bool on = r["online"]?.GetValue<bool>() == true;
            devRows.Add(new[]
            {
                rn, pl ? "PLAYING" : (on ? "Online" : "Standby"),
                pl ? (r["active_title"]?.ToString() ?? "-") : "-",
                pl ? $"{r["live_fps"]}" : "-",
                pl ? $"{r["live_cpu"]}% / {r["live_gpu"]}%" : "-"
            });
        }
        _trDevices.SetRows(devRows);

        _suppressRigEvt = true;
        _cboRig.ItemsSource = choices;
        var selRig = mon["selected_rig"]?.ToString() ?? "Auto (Active / Latest PC)";
        if (DateTime.UtcNow > _pendingRigUntil)
            _cboRig.SelectedItem = choices.Contains(selRig) ? selRig : choices[0];
        else if (choices.Contains(_pendingRigVal))
            _cboRig.SelectedItem = _pendingRigVal;
        _suppressRigEvt = false;

        RenderOverview();
    }

    private void RenderOverview()
    {
        var dash = _ov["dashboard"] as JsonObject ?? new JsonObject();
        _dTotal.Text = $"{dash["total_entries"] ?? 0}";
        _dRate.Text = $"{dash["completion_rate"] ?? 0}%";
        _dRating.Text = dash["avg_rating"] != null ? $"{dash["avg_rating"]}" : "-";
        _dHours.Text = $"{dash["total_hours"] ?? 0} h";
        _dLongest.Text = $"{dash["longest_played"] ?? 0} h";
        _dSub.Text = $"Playing: {dash["playing"] ?? 0}  |  Backlog: {dash["backlog"] ?? 0}  |  Completed: {dash["completed"] ?? 0}  |  Dropped: {dash["dropped"] ?? 0}";

        _trDashGenres.SetRows((dash["genres"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(g => new[] { $"{g["name"]}", $"{g["games"]}", $"{g["hours"]} h" }).ToList());
        _trDashTop.SetRows((dash["top_games"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(g => new[] { $"{g["title"]}", $"{g["status"]}", $"{g["hours_played"]} h", $"{g["completion_pct"]}%" }).ToList());

        // Library
        var q = _libQ.Text?.Trim().ToLowerInvariant() ?? "";
        var st = _libSt.SelectedItem?.ToString() ?? "All Statuses";
        _lib = (_ov["library"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Where(item =>
        {
            var t = (item["title"]?.ToString() ?? "").ToLowerInvariant();
            var s = item["status"]?.ToString() ?? "";
            if (!string.IsNullOrEmpty(q) && !t.Contains(q)) return false;
            if (st == "Unfinished") return s is "Backlog" or "Playing";
            if (st != "All Statuses") return s == st;
            return true;
        }).ToList();
        _trLib.SetRows(_lib.Select(x => new[] { $"{x["title"]}", $"{x["platform"]}", $"{x["storefront"]}", $"{x["status"]}", $"{x["hours_played"]} h", $"{x["completion_pct"]}%", $"{x["rating"] ?? "-"}" }).ToList());

        // Sessions & Stats
        _sess = (_ov["sessions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trSess.SetRows(_sess.Select(x => new[] { $"{x["title"]}", $"{x["rig_name"]}", $"{x["avg_fps"]}", $"{x["graphics_preset"]}", $"{x["cpu_util_pct"]}%", $"{x["gpu_util_pct"]}%", $"{x["vram_peak_mb"]} MB", $"{x["start_time"]}" }).ToList());

        _stats = (_ov["stats"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trStats.SetRows(_stats.Select(x => new[] { $"{x["title"]}", $"{x["player_name"]}", $"{x["stat_name"]}", $"{x["stat_value"]}", $"{x["synced_at"]}" }).ToList());

        // Catalog
        var catObj = _ov["catalog"] as JsonObject ?? new JsonObject();
        _cat = (catObj[_catTab] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trCat.SetRows(_cat.Select(x =>
        {
            var id = x["game_id"] ?? x["genre_id"] ?? x["platform_id"] ?? x["developer_id"] ?? x["publisher_id"];
            var name = x["title"] ?? x["name"];
            var info = x["game_type"] ?? x["platform_type"] ?? x["country"] ?? x["description"] ?? "";
            var extra = x["release_year"] ?? x["genres"] ?? x["website_url"] ?? "";
            return new[] { $"{id}", $"{name}", $"{info}", $"{extra}" };
        }).ToList());

        // Friends & Peers
        _friends = (_ov["friends"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trFriends.SetRows(_friends.Select(x => new[] { $"{x["name"]}", $"{x["email"]}", x["playing_title"] != null ? "PLAYING" : (x["is_online"]?.GetValue<bool>() == true ? "Online" : "Offline"), $"{x["playing_title"] ?? "-"}", $"{x["games_count"]}" }).ToList());

        _peers = (_ov["peers"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trPeers.SetRows(_peers.Select(x => new[] { $"{x["peer_name"]}", $"{x["platform_name"]}", $"{x["platform_handle"]}", $"{x["notes"]}" }).ToList());

        // Account & PCs
        var u = _ov["user"] as JsonObject ?? new JsonObject();
        if (string.IsNullOrEmpty(_accFirst.Text)) _accFirst.Text = u["first_name"]?.ToString() ?? "";
        if (string.IsNullOrEmpty(_accLast.Text)) _accLast.Text = u["last_name"]?.ToString() ?? "";
        if (string.IsNullOrEmpty(_accEmail.Text)) _accEmail.Text = u["email"]?.ToString() ?? "";
        bool hasFp = u["has_founder_pass"]?.GetValue<bool>() == true;
        bool isAdm = u["is_admin"]?.GetValue<bool>() == true;
        _accPlan.Text = $"User #{u["user_id"]} | Plan: {(hasFp ? "Founder's Pass (Unlocked)" : "Free Tier")}{(isAdm ? " | ADMIN" : "")}";

        _rigs = (_ov["rigs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trRigs.SetRows(_rigs.Select(x => new[] { $"{x["rig_name"]}", $"{x["cpu_model"]}", $"{x["gpu_model"]}", $"{x["ram_gb"]} GB" }).ToList());

        _ids = (_ov["identities"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trIds.SetRows(_ids.Select(x => new[] { $"{x["platform_name"]}", $"{x["player_name"]}", x["is_verified"]?.GetValue<bool>() == true ? "Yes" : "No" }).ToList());

        _rules = (_ov["rules"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trRules.SetRows(_rules.Select(x => new[] { $"{x["exe_name"]}", $"{x["title"]}", $"{x["storefront"]}" }).ToList());

        // Admin
        if (isAdm)
        {
            EnsureAdminTab();
            var ab = _ov["admin_billing"] as JsonObject ?? new JsonObject();
            var bankTxt = ab["bank"] is JsonObject bk ? $"{bk["method_type"]}: {bk["institution_name"]} (••••{bk["last4"]})" : "Not connected";
            _admBill.Text = $"Total: ${ab["total_collected_usd"] ?? 0}  |  Tyler #1 (50%): ${ab["tyler_share_usd"] ?? 0}  |  Tejas #2 (50%): ${ab["tejas_share_usd"] ?? 0}  |  Payout: {bankTxt}";
            _admin = (_ov["admin_users"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            _trAdmin.SetRows(_admin.Select(x => new[]
            {
                $"#{x["user_id"]}", $"{x["name"]}", $"{x["email"]}", $"{x["plan_tier"]}",
                x["is_admin"]?.GetValue<bool>() == true ? "Admin" : "-",
                x["has_founder_pass"]?.GetValue<bool>() == true ? "Unlocked" : "Locked",
                x["is_banned"]?.GetValue<bool>() == true ? "Banned" : "Active",
                $"{x["rigs"]}", $"{x["games"]}"
            }).ToList());
        }
    }

    // --- Interactive Actions ---
    private async void AddLibraryGame()
    {
        var cat = _ov["catalog"] as JsonObject ?? new JsonObject();
        var games = (cat["games"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var plats = (cat["platforms"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        if (games.Count == 0 || plats.Count == 0) { await Ui.ShowMsg(this, "GameVault", "Add a game and platform in Catalog first."); return; }
        var gMap = games.ToDictionary(g => $"{g["title"]} ({g["game_type"]})", g => g["game_id"].GetValue<int>());
        var pMap = plats.ToDictionary(p => $"{p["name"]}", p => p["platform_id"].GetValue<int>());
        var res = await Ui.OpenForm(this, "Add Game to Library", new()
        {
            new() { Key = "game", Label = "Game", Choices = gMap.Keys.ToList() },
            new() { Key = "plat", Label = "Platform", Choices = pMap.Keys.ToList(), Value = pMap.ContainsKey("PC") ? "PC" : pMap.Keys.First() },
            new() { Key = "fmt", Label = "Format", Choices = new() { "Digital", "Physical" }, Value = "Digital" },
            new() { Key = "store", Label = "Storefront", Value = "Steam" },
            new() { Key = "status", Label = "Status", Choices = new() { "Backlog", "Playing", "Completed", "Dropped" }, Value = "Backlog" }
        });
        if (res != null)
            ApiAction("POST", "/api/agent/library/add", new JsonObject { ["game_id"] = gMap[res["game"]], ["platform_id"] = pMap[res["plat"]], ["ownership_fmt"] = res["fmt"], ["storefront"] = res["store"], ["status"] = res["status"] });
    }

    private async void EditLibraryGame()
    {
        int i = _trLib.SelectedIndex;
        if (i < 0 || i >= _lib.Count) return;
        var item = _lib[i];
        var res = await Ui.OpenForm(this, $"Edit {item["title"]}", new()
        {
            new() { Key = "status", Label = "Status", Choices = new() { "Backlog", "Playing", "Completed", "Dropped" }, Value = $"{item["status"]}" },
            new() { Key = "hours", Label = "Hours Played", Value = $"{item["hours_played"]}" },
            new() { Key = "pct", Label = "Completion %", Value = $"{item["completion_pct"]}" },
            new() { Key = "rating", Label = "Rating (1-10)", Value = $"{item["rating"] ?? ""}" }
        });
        if (res != null)
            ApiAction("POST", $"/api/agent/library/{item["entry_id"]}/edit", new JsonObject { ["status"] = res["status"], ["hours_played"] = res["hours"], ["completion_pct"] = res["pct"], ["rating"] = res["rating"] });
    }

    private async void DeleteLibraryGame()
    {
        int i = _trLib.SelectedIndex;
        if (i < 0 || i >= _lib.Count) return;
        var item = _lib[i];
        if (await Ui.Confirm(this, "Remove Game", $"Remove {item["title"]} from library?"))
            ApiAction("POST", $"/api/agent/library/{item["entry_id"]}/delete");
    }

    private async void LogSession()
    {
        if (_lib.Count == 0 || _rigs.Count == 0) { await Ui.ShowMsg(this, "GameVault", "Need at least 1 library game and 1 rig."); return; }
        var lMap = _lib.ToDictionary(x => $"{x["title"]} ({x["platform"]})", x => x["entry_id"].GetValue<int>());
        var rMap = _rigs.ToDictionary(x => $"{x["rig_name"]}", x => x["rig_id"].GetValue<int>());
        var res = await Ui.OpenForm(this, "Log Play Session", new()
        {
            new() { Key = "entry", Label = "Library Game", Choices = lMap.Keys.ToList() },
            new() { Key = "rig", Label = "Rig", Choices = rMap.Keys.ToList() },
            new() { Key = "fps", Label = "Avg FPS", Value = "60" },
            new() { Key = "mins", Label = "Minutes", Value = "45" },
            new() { Key = "preset", Label = "Preset", Choices = new() { "Low", "Medium", "High", "Ultra", "Custom" }, Value = "High" }
        });
        if (res != null)
            ApiAction("POST", "/api/agent/sessions/new", new JsonObject { ["entry_id"] = lMap[res["entry"]], ["rig_id"] = rMap[res["rig"]], ["avg_fps"] = res["fps"], ["minutes"] = res["mins"], ["graphics_preset"] = res["preset"] });
    }

    private async void DeleteSession()
    {
        int i = _trSess.SelectedIndex;
        if (i < 0 || i >= _sess.Count) return;
        var s = _sess[i];
        if (await Ui.Confirm(this, "Delete Session", $"Delete session for {s["title"]}?"))
            ApiAction("POST", $"/api/agent/sessions/{s["entry_id"]}/{s["session_num"]}/delete");
    }

    private async void AddStat()
    {
        var games = ((_ov["catalog"] as JsonObject)?["games"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        if (games.Count == 0) return;
        var gMap = games.ToDictionary(g => $"{g["title"]}", g => g["game_id"].GetValue<int>());
        var res = await Ui.OpenForm(this, "Add Player Stat", new()
        {
            new() { Key = "game", Label = "Game", Choices = gMap.Keys.ToList() },
            new() { Key = "player", Label = "Player Name", Value = _agent.Config.UserName },
            new() { Key = "metric", Label = "Stat Name", Value = "Wins" },
            new() { Key = "val", Label = "Value", Value = "1" }
        });
        if (res != null)
            ApiAction("POST", "/api/agent/stats/add", new JsonObject { ["game_id"] = gMap[res["game"]], ["player_name"] = res["player"], ["stat_name"] = res["metric"], ["stat_value"] = res["val"] });
    }

    private void DeleteStat()
    {
        int i = _trStats.SelectedIndex;
        if (i >= 0 && i < _stats.Count)
            ApiAction("POST", $"/api/agent/stats/{_stats[i]["stat_id"]}/delete");
    }

    private async void LookupStats()
    {
        var res = await Ui.OpenForm(this, "Lookup Online Stats", new()
        {
            new() { Key = "game", Label = "Game Title", Value = "" },
            new() { Key = "player", Label = "Player / Handle", Value = _agent.Config.UserName }
        });
        if (res != null)
            ApiAction("POST", "/api/agent/stats/lookup", new JsonObject { ["game_title"] = res["game"], ["player_name"] = res["player"] }, "Lookup complete!");
    }

    private async void AddCatalogItem()
    {
        if (_catTab == "games")
        {
            var res = await Ui.OpenForm(this, "Add Catalog Game", new()
            {
                new() { Key = "title", Label = "Title" },
                new() { Key = "type", Label = "Type", Choices = new() { "Singleplayer", "Multiplayer", "Co-op" }, Value = "Singleplayer" },
                new() { Key = "year", Label = "Release Year", Value = "2024" }
            });
            if (res != null) ApiAction("POST", "/api/agent/catalog/game/save", new JsonObject { ["title"] = res["title"], ["game_type"] = res["type"], ["release_year"] = res["year"] });
        }
        else
        {
            var res = await Ui.OpenForm(this, $"Add {_catTab}", new() { new() { Key = "name", Label = "Name" }, new() { Key = "extra", Label = "Details / Country / Type" } });
            if (res != null) ApiAction("POST", $"/api/agent/catalog/{_catTab}/save", new JsonObject { ["name"] = res["name"], ["description"] = res["extra"], ["platform_type"] = "PC", ["country"] = res["extra"] });
        }
    }

    private void DeleteCatalogItem()
    {
        int i = _trCat.SelectedIndex;
        if (i < 0 || i >= _cat.Count) return;
        var x = _cat[i];
        var id = x["game_id"] ?? x["genre_id"] ?? x["platform_id"] ?? x["developer_id"] ?? x["publisher_id"];
        if (id == null) return;
        if (_catTab == "games") ApiAction("POST", $"/api/agent/catalog/game/{id}/delete");
        else ApiAction("POST", $"/api/agent/catalog/{_catTab}/{id}/delete");
    }

    private async void AddFriend()
    {
        var res = await Ui.OpenForm(this, "Add Friend", new() { new() { Key = "q", Label = "Friend Email or #ID" } });
        if (res != null) ApiAction("POST", "/api/agent/friends/add", new JsonObject { ["query"] = res["q"] });
    }

    private void RemoveFriend()
    {
        int i = _trFriends.SelectedIndex;
        if (i >= 0 && i < _friends.Count) ApiAction("POST", $"/api/agent/friends/remove/{_friends[i]["user_id"]}");
    }

    private async void AddPeer()
    {
        var res = await Ui.OpenForm(this, "Add Peer", new()
        {
            new() { Key = "name", Label = "Peer Name" },
            new() { Key = "plat", Label = "Platform", Value = "Steam" },
            new() { Key = "handle", Label = "Handle" },
            new() { Key = "notes", Label = "Notes" }
        });
        if (res != null) ApiAction("POST", "/api/agent/friends/peer/add", new JsonObject { ["peer_name"] = res["name"], ["platform_name"] = res["plat"], ["platform_handle"] = res["handle"], ["notes"] = res["notes"] });
    }

    private void DeletePeer()
    {
        int i = _trPeers.SelectedIndex;
        if (i >= 0 && i < _peers.Count) ApiAction("POST", $"/api/agent/friends/peer/{_peers[i]["peer_id"]}/delete");
    }

    private void SaveProfile() => ApiAction("POST", "/api/agent/account/profile", new JsonObject { ["first_name"] = _accFirst.Text ?? "", ["last_name"] = _accLast.Text ?? "", ["email"] = _accEmail.Text ?? "" }, "Profile saved!");

    private async void ChangePassword()
    {
        var res = await Ui.OpenForm(this, "Change Password", new() { new() { Key = "cur", Label = "Current Password", Password = true }, new() { Key = "nw", Label = "New Password", Password = true } });
        if (res != null) ApiAction("POST", "/api/agent/account/password", new JsonObject { ["current_password"] = res["cur"], ["new_password"] = res["nw"] }, "Password updated!");
    }

    private async void BuyFounderPass()
    {
        var res = await Ui.OpenForm(this, "Founder's Pass ($4.99)", new()
        {
            new() { Key = "method", Label = "Payment Method", Choices = new() { "debit_card", "bank_account" }, Value = "debit_card" },
            new() { Key = "holder", Label = "Card / Account Holder" },
            new() { Key = "num", Label = "Card / Account Number", Password = true },
            new() { Key = "hint", Label = "Expiration (MM/YY) or Routing #", Value = "" },
            new() { Key = "cvv", Label = "Security Code (CVV for Debit)", Password = true }
        });
        if (res != null)
            ApiAction("POST", "/api/agent/billing/checkout", new JsonObject { ["method_type"] = res["method"], ["account_holder"] = res["holder"], ["account_or_card_number"] = res["num"], ["detail_hint"] = res["hint"], ["security_code"] = res["cvv"] }, "Founder's Pass Unlocked!");
    }

    private async void AddRule()
    {
        var res = await Ui.OpenForm(this, "Add Auto-Detect Rule", new() { new() { Key = "exe", Label = "Process / Executable Name" }, new() { Key = "title", Label = "Game Title" }, new() { Key = "store", Label = "Storefront", Value = "PC" } });
        if (res != null) ApiAction("POST", "/api/agent/rules/save", new JsonObject { ["exe_name"] = res["exe"], ["title"] = res["title"], ["storefront"] = res["store"] });
    }

    private void DeleteRule()
    {
        int i = _trRules.SelectedIndex;
        if (i >= 0 && i < _rules.Count) ApiAction("POST", $"/api/agent/rules/{_rules[i]["rule_id"]}/delete");
    }

    private void DeleteRig()
    {
        int i = _trRigs.SelectedIndex;
        if (i >= 0 && i < _rigs.Count) ApiAction("POST", $"/api/agent/account/rig/{_rigs[i]["rig_id"]}/delete");
    }

    private void ToggleEntitlement(string field)
    {
        int i = _trAdmin.SelectedIndex;
        if (i < 0 || i >= _admin.Count) return;
        var u = _admin[i];
        int uid = u["user_id"]?.GetValue<int>() ?? 0;
        string nm = u["name"]?.ToString() ?? "";
        if (uid == 1 || uid == 2 || nm.Equals("Tyler Matheny", StringComparison.OrdinalIgnoreCase) || nm.Equals("Tejas Jillella", StringComparison.OrdinalIgnoreCase))
        {
            _ = Ui.ShowMsg(this, "GameVault Admin", $"{nm} is a protected owner account — Admin and Founder's Pass cannot be removed.");
            return;
        }
        ApiAction("POST", $"/api/agent/admin/user/{u["user_id"]}/entitlement", new JsonObject { ["field"] = field });
    }

    private void BanOrUnbanUser()
    {
        int i = _trAdmin.SelectedIndex;
        if (i < 0 || i >= _admin.Count) return;
        var u = _admin[i];
        int uid = u["user_id"]?.GetValue<int>() ?? 0;
        string nm = u["name"]?.ToString() ?? "";
        if (uid == 1 || uid == 2 || nm.Equals("Tyler Matheny", StringComparison.OrdinalIgnoreCase) || nm.Equals("Tejas Jillella", StringComparison.OrdinalIgnoreCase))
        {
            _ = Ui.ShowMsg(this, "GameVault Admin", $"{nm} is a protected owner account and cannot be banned.");
            return;
        }
        ApiAction("POST", $"/api/agent/admin/user/{uid}/ban");
    }

    private async void RemoveUserAccount()
    {
        int i = _trAdmin.SelectedIndex;
        if (i < 0 || i >= _admin.Count) return;
        var u = _admin[i];
        int uid = u["user_id"]?.GetValue<int>() ?? 0;
        string nm = u["name"]?.ToString() ?? "";
        if (uid == 1 || uid == 2 || nm.Equals("Tyler Matheny", StringComparison.OrdinalIgnoreCase) || nm.Equals("Tejas Jillella", StringComparison.OrdinalIgnoreCase))
        {
            _ = Ui.ShowMsg(this, "GameVault Admin", $"{nm} is a protected owner account and cannot be removed.");
            return;
        }
        if (await Ui.Confirm(this, "Confirm Remove Account", $"Permanently remove #{uid} ({nm}) and all its data?"))
            ApiAction("POST", $"/api/agent/admin/user/{uid}/delete", new JsonObject(), "Account removed.");
    }

    private async void PullShare()
    {
        if (await Ui.Confirm(this, "Confirm Payout", "Pull your available 50% share to your connected Bank Account or Debit Card?"))
            ApiAction("POST", "/api/agent/admin/payout", new JsonObject(), "Your 50% share payout was submitted!");
    }
}
