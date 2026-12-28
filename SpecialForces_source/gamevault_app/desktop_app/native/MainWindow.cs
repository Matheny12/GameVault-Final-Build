using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace GameVaultNative;

public sealed class MainWindow : Window
{
    private readonly CompanionAgent _agent;
    private readonly MiniOverlayWindow _overlay = new();
    private readonly TextBlock _lblCloud, _lblMeta;
    private readonly Border _badgeAdmin, _badgeFounder;
    private readonly ComboBox _cboRig;
    private bool _suppressRigEvt;
    private DateTime _pendingRigUntil = DateTime.MinValue;
    private string _pendingRigVal = "";

    private JsonObject _ov = new();
    private List<JsonObject> _lib = new(), _inst = new(), _sess = new(), _perf = new();
    private List<JsonObject> _stats = new(), _watchers = new(), _cat = new();
    private List<JsonObject> _friends = new(), _peers = new(), _rigs = new(), _ids = new(), _rules = new(), _logins = new(), _admin = new();
    private string _catTab = "Games";

    private readonly Dictionary<string, (Button btn, Control page)> _tabs = new();
    private readonly StackPanel _tabBar = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly Grid _tabHost = new();
    private string _activeTab = "";
    private bool _adminAdded;

    // 1. Dashboard
    private readonly TextBlock _dTotal, _dRate, _dRating, _dHours, _dLongest, _dSub;
    private readonly DarkTable _trDashGenres, _trDashTop;

    // 2. Live Monitor
    private readonly TextBlock _lBanner, _lTitle, _lSub, _lFps, _lCpu, _lGpu, _lVram, _lTime, _lSpecs, _lReady;
    private readonly DarkTable _trLiveStats, _trDevices;

    // 3. Library & Games
    private readonly TextBox _libQ;
    private readonly ComboBox _libSt, _libPlat;
    private readonly DarkTable _trLib, _trInst;
    private bool _suppressPlatEvt;

    // 4. Sessions & Perf
    private readonly DarkTable _trSess, _trPerf;

    // 5. Player Stats & Watchers
    private readonly TextBlock _lblIdentities;
    private readonly DarkTable _trStats, _trWatchers;

    // 6. Catalog
    private readonly ComboBox _cboCat;
    private readonly TextBox _txtCatQ;
    private readonly DarkTable _trCat;

    // 7. Friends & Peers
    private readonly TextBox _txtFrQ;
    private readonly DarkTable _trFriends, _trPeers;

    // 8. Account & PCs
    private readonly TextBlock _lblProf, _lblSync;
    private readonly Button _btnBuyFounder;
    private readonly TabControl _subAcctTabs;
    private readonly DarkTable _trRigs, _trIds, _trRules, _trLogins;

    // 9. Admin
    private readonly TextBox _txtAdmQ;
    private readonly TextBlock _admBill;
    private readonly DarkTable _trAdmin;

    public MainWindow(CompanionAgent agent)
    {
        _agent = agent;
        Title = $"GameVault Desktop Companion ({GvConst.OsKind})";
        Width = 1140;
        Height = 740;
        MinWidth = 860;
        MinHeight = 580;
        Background = GvTheme.Bg;
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = GvConst.IsWindows ? "GameVaultNative.gamevault.ico" : "GameVaultNative.gamevault.png";
            using var s = asm.GetManifestResourceStream(resName) ?? asm.GetManifestResourceStream("GameVaultNative.gamevault.png");
            if (s != null) Icon = new WindowIcon(s);
        }
        catch { }

        var root = new DockPanel();

        // Top Header (matches Windows 2-row layout)
        var top = new Border
        {
            Background = GvTheme.Card,
            BorderBrush = GvTheme.Border,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 10)
        };
        var topStack = new StackPanel { Spacing = 8 };

        var r1 = new DockPanel();
        var titleBlock = new TextBlock
        {
            Text = "GameVault Desktop Companion",
            Foreground = GvTheme.White,
            FontSize = 16,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _lblCloud = new TextBlock
        {
            Text = "[SYNC] Cloud Syncing",
            Foreground = GvTheme.Green,
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _lblMeta = new TextBlock
        {
            Text = "",
            Foreground = GvTheme.Muted,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        _badgeAdmin = Ui.Badge("ADMIN", Brushes.Orange, Brushes.Black);
        _badgeAdmin.Margin = new Thickness(0, 0, 6, 0);
        _badgeAdmin.IsVisible = false;
        _badgeFounder = Ui.Badge("FOUNDER", GvTheme.Accent, Brushes.White);
        _badgeFounder.Margin = new Thickness(0, 0, 8, 0);
        _badgeFounder.IsVisible = false;
        var rightMeta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { _badgeAdmin, _badgeFounder, _lblMeta } };
        r1.Children.Add(titleBlock.WithDock(Dock.Left));
        r1.Children.Add(_lblCloud.WithDock(Dock.Left));
        r1.Children.Add(rightMeta.WithDock(Dock.Right));
        topStack.Children.Add(r1);

        var r2 = new WrapPanel { Orientation = Orientation.Horizontal };
        r2.Children.Add(new TextBlock
        {
            Text = "Tracked PC:",
            Foreground = GvTheme.Muted,
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        _cboRig = new ComboBox
        {
            Width = 220,
            Background = GvTheme.Bg,
            Foreground = GvTheme.White,
            ItemsSource = new[] { "Auto (Active / Latest PC)" },
            SelectedIndex = 0,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _cboRig.SelectionChanged += (_, _) =>
        {
            if (_suppressRigEvt || _cboRig.SelectedItem == null) return;
            var val = _cboRig.SelectedItem.ToString();
            _pendingRigUntil = DateTime.UtcNow.AddSeconds(4);
            _pendingRigVal = val;
            _agent.CmdQ.Enqueue(("switch_rig", val.StartsWith("Auto") ? "auto" : val));
        };
        r2.Children.Add(_cboRig);
        void AddHeaderBtn(Control c) { c.Margin = new Thickness(0, 0, 6, 0); r2.Children.Add(c); }
        AddHeaderBtn(Ui.Btn("Mini FPS Overlay", ToggleOverlay, true));
        AddHeaderBtn(Ui.Btn("Scan Games", () => _agent.CmdQ.Enqueue(("scan", ""))));
        AddHeaderBtn(Ui.Btn("Sync Now", () => _agent.CmdQ.Enqueue(("refresh", ""))));
        AddHeaderBtn(Ui.Btn("Open Web App", () => Ui.OpenUrl(_agent.Api.ServerUrl)));
        AddHeaderBtn(Ui.Btn("Check Updates", CheckUpdates));
        AddHeaderBtn(Ui.Btn("Switch Account", SwitchAccount));
        topStack.Children.Add(r2);

        top.Child = topStack;
        root.Children.Add(top.WithDock(Dock.Top));

        // Tab Bar Strip
        var tabBarBorder = new Border
        {
            Background = GvTheme.Card2,
            BorderBrush = GvTheme.Border,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 6),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _tabBar
            }
        };
        root.Children.Add(tabBarBorder.WithDock(Dock.Top));
        root.Children.Add(_tabHost);
        Content = root;

        // ------------------------------------------------------------------
        // 1. Dashboard Tab
        // ------------------------------------------------------------------
        var dashPage = new DockPanel { Margin = new Thickness(12) };
        var dKpiGrid = new UniformGrid { Columns = 5, Margin = new Thickness(0, 0, 0, 8) };
        (var c1, _dTotal) = Ui.KpiCard("Total Titles", true);
        (var c2, _dRate) = Ui.KpiCard("Completion Rate");
        (var c3, _dRating) = Ui.KpiCard("Avg Rating (1-10)");
        (var c4, _dHours) = Ui.KpiCard("Total Hours Played");
        (var c5, _dLongest) = Ui.KpiCard("Longest Played");
        var kpis = new[] { c1, c2, c3, c4, c5 };
        for (int i = 0; i < kpis.Length; i++)
        {
            kpis[i].Margin = new Thickness(0, 0, i < 4 ? 8 : 0, 0);
            dKpiGrid.Children.Add(kpis[i]);
        }
        dashPage.Children.Add(dKpiGrid.WithDock(Dock.Top));

        _dSub = new TextBlock { Text = "Loading library breakdown...", Foreground = GvTheme.Muted, FontSize = 12, FontWeight = FontWeight.Bold };

        var dSplit = new Grid { ColumnDefinitions = new ColumnDefinitions("45*,55*") };
        _trDashGenres = new DarkTable(new[] { "Genre", "Titles", "Hours" }, new[] { 50, 22, 28 });
        var genreCard = Ui.CardPanel(new DockPanel
        {
            Children =
            {
                new TextBlock { Text = "Playtime by Primary Genre", Foreground = GvTheme.White, FontSize = 13, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) }.WithDock(Dock.Top),
                _trDashGenres.Container
            }
        });
        genreCard.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(genreCard, 0);

        _trDashTop = new DarkTable(new[] { "Title", "Status", "Hours", "Done" }, new[] { 46, 20, 17, 17 });
        var topCard = Ui.CardPanel(new DockPanel
        {
            Children =
            {
                new TextBlock { Text = "Most Played Games", Foreground = GvTheme.White, FontSize = 13, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) }.WithDock(Dock.Top),
                _trDashTop.Container
            }
        });
        Grid.SetColumn(topCard, 1);

        dSplit.Children.Add(genreCard);
        dSplit.Children.Add(topCard);
        dashPage.Children.Add(dSplit);
        AddTab("Dashboard", dashPage);

        // ------------------------------------------------------------------
        // 2. Live Monitor Tab
        // ------------------------------------------------------------------
        var livePage = new DockPanel { Margin = new Thickness(12) };
        _lBanner = new TextBlock { Text = "Standby", Foreground = GvTheme.Green, FontSize = 12, FontWeight = FontWeight.Bold };
        _lTitle = new TextBlock { Text = "Waiting for a game launch...", Foreground = GvTheme.White, FontSize = 20, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 2, 0, 2) };
        _lSub = new TextBlock { Text = "", Foreground = GvTheme.Muted, FontSize = 12 };
        var liveBannerCard = Ui.CardPanel(new StackPanel { Children = { _lBanner, _lTitle, _lSub } }, new Thickness(14, 12));
        liveBannerCard.Margin = new Thickness(0, 0, 0, 10);
        livePage.Children.Add(liveBannerCard.WithDock(Dock.Top));

        var lKpiGrid = new UniformGrid { Columns = 5, Margin = new Thickness(0, 0, 0, 10) };
        (var lk1, _lFps) = Ui.KpiCard("Live / Avg FPS", true);
        (var lk2, _lCpu) = Ui.KpiCard("Live / Avg CPU");
        (var lk3, _lGpu) = Ui.KpiCard("Live / Avg GPU");
        (var lk4, _lVram) = Ui.KpiCard("Peak VRAM");
        (var lk5, _lTime) = Ui.KpiCard("Elapsed | Status");
        var lkpis = new[] { lk1, lk2, lk3, lk4, lk5 };
        for (int i = 0; i < lkpis.Length; i++)
        {
            lkpis[i].Margin = new Thickness(0, 0, i < 4 ? 8 : 0, 0);
            lKpiGrid.Children.Add(lkpis[i]);
        }
        livePage.Children.Add(lKpiGrid.WithDock(Dock.Top));

        var lVert = new Grid { RowDefinitions = new RowDefinitions("62*,38*") };
        var lMid = new Grid { ColumnDefinitions = new ColumnDefinitions("44*,56*") };
        lMid.Margin = new Thickness(0, 0, 0, 8);

        _lSpecs = new TextBlock { Text = "", Foreground = GvTheme.Text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 8) };
        _lReady = new TextBlock { Text = "", Foreground = GvTheme.Green, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var spCard = Ui.CardPanel(new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Tracked PC Hardware & Readiness", Foreground = GvTheme.White, FontSize = 13, FontWeight = FontWeight.Bold },
                _lSpecs,
                _lReady
            }
        }, new Thickness(12));
        spCard.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(spCard, 0);

        _trLiveStats = new DarkTable(new[] { "Stat", "Value", "Unit", "Category" }, new[] { 35, 30, 15, 20 });
        var lsCard = Ui.CardPanel(new DockPanel
        {
            Children =
            {
                new TextBlock { Text = "Live Telemetry & In-Game Stats", Foreground = GvTheme.White, FontSize = 13, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) }.WithDock(Dock.Top),
                _trLiveStats.Container
            }
        });
        Grid.SetColumn(lsCard, 1);
        lMid.Children.Add(spCard);
        lMid.Children.Add(lsCard);
        Grid.SetRow(lMid, 0);

        _trDevices = new DarkTable(new[] { "Device", "Status", "Playing Game", "Live FPS", "CPU / GPU" }, new[] { 24, 14, 30, 14, 18 });
        var devCard = Ui.CardPanel(new DockPanel
        {
            Children =
            {
                new TextBlock { Text = "Connected Devices & Multi-PC Status", Foreground = GvTheme.White, FontSize = 13, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) }.WithDock(Dock.Top),
                _trDevices.Container
            }
        });
        Grid.SetRow(devCard, 1);
        lVert.Children.Add(lMid);
        lVert.Children.Add(devCard);
        livePage.Children.Add(lVert);
        AddTab("Live Monitor", livePage);

        // ------------------------------------------------------------------
        // 3. Library & Games Tab
        // ------------------------------------------------------------------
        var libPage = new DockPanel { Margin = new Thickness(10) };
        var libBar = new WrapPanel { Orientation = Orientation.Horizontal };
        _libQ = Ui.DarkInput("", false, 175);
        _libQ.TextChanged += (_, _) => RenderLibrary();
        _libSt = new ComboBox { ItemsSource = new[] { "All Statuses", "Playing", "Backlog", "Completed", "Dropped", "Unfinished" }, SelectedIndex = 0, Width = 125, Background = GvTheme.Bg, Foreground = GvTheme.White };
        _libSt.SelectionChanged += (_, _) => RenderLibrary();
        _libPlat = new ComboBox { ItemsSource = new[] { "All Platforms" }, SelectedIndex = 0, Width = 135, Background = GvTheme.Bg, Foreground = GvTheme.White };
        _libPlat.SelectionChanged += (_, _) => { if (!_suppressPlatEvt) RenderLibrary(); };
        libBar.Children.Add(new TextBlock { Text = "Filter:", Foreground = GvTheme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        foreach (var c in new Control[]
        {
            _libQ, _libSt, _libPlat,
            Ui.Btn("+ Add to Library", AddLibraryGame, true),
            Ui.Btn("Edit Status/Rating", EditLibraryGame),
            Ui.Btn("Entry Details", ShowLibraryDetail),
            Ui.Btn("Remove", DeleteLibraryGame)
        }) { c.Margin = new Thickness(0, 0, 6, 0); libBar.Children.Add(c); }
        var libBarCard = Ui.CardPanel(libBar, new Thickness(8, 6));
        libBarCard.Margin = new Thickness(0, 0, 0, 8);
        libPage.Children.Add(libBarCard.WithDock(Dock.Top));

        var libSplit = new Grid { RowDefinitions = new RowDefinitions("58*,42*") };
        _trLib = new DarkTable(new[] { "Title", "Status", "Hours", "Done", "Store", "Platform", "Rating" }, new[] { 30, 13, 10, 10, 14, 13, 10 });
        _trLib.RowDoubleClicked += ShowLibraryDetail;
        var libCard = Ui.CardPanel(new DockPanel
        {
            Children =
            {
                new TextBlock { Text = "Your GameVault Cloud Library (double-click for details)", Foreground = GvTheme.White, FontSize = 12, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) }.WithDock(Dock.Top),
                _trLib.Container
            }
        });
        libCard.Margin = new Thickness(0, 0, 0, 8);
        Grid.SetRow(libCard, 0);

        _trInst = new DarkTable(new[] { "Title", "Store", "Developer", "Executable", "Version" }, new[] { 30, 15, 20, 20, 15 });
        var instCard = Ui.CardPanel(new DockPanel
        {
            Children =
            {
                new TextBlock { Text = $"Installed {GvConst.OsKind} Games Detected", Foreground = GvTheme.White, FontSize = 12, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) }.WithDock(Dock.Top),
                _trInst.Container
            }
        });
        Grid.SetRow(instCard, 1);
        libSplit.Children.Add(libCard);
        libSplit.Children.Add(instCard);
        libPage.Children.Add(libSplit);
        AddTab("Library & Games", libPage);

        // ------------------------------------------------------------------
        // 4. Sessions & Perf Tab
        // ------------------------------------------------------------------
        var sessPage = new DockPanel { Margin = new Thickness(10) };
        var sessBar = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in new Control[] { Ui.Btn("+ Log Manual Session", LogSession, true), Ui.Btn("Delete Selected Session", DeleteSession) })
        { c.Margin = new Thickness(0, 0, 6, 0); sessBar.Children.Add(c); }
        var sessBarCard = Ui.CardPanel(sessBar, new Thickness(8, 6));
        sessBarCard.Margin = new Thickness(0, 0, 0, 8);
        sessPage.Children.Add(sessBarCard.WithDock(Dock.Top));

        var sessSplit = new Grid { RowDefinitions = new RowDefinitions("54*,46*") };
        _trSess = new DarkTable(new[] { "Game", "Started", "Min", "Avg FPS", "CPU %", "GPU %", "VRAM MB", "Preset", "PC / Rig", "Player" }, new[] { 20, 13, 7, 9, 8, 8, 9, 9, 10, 7 });
        var sessCard = Ui.CardPanel(new DockPanel
        {
            Children =
            {
                new TextBlock { Text = "Recent Play Sessions", Foreground = GvTheme.White, FontSize = 12, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) }.WithDock(Dock.Top),
                _trSess.Container
            }
        });
        sessCard.Margin = new Thickness(0, 0, 0, 8);
        Grid.SetRow(sessCard, 0);

        _trPerf = new DarkTable(new[] { "PC / Rig", "Game", "Sessions", "Avg FPS", "CPU %", "GPU %", "Peak VRAM", "Bottleneck Verdict" }, new[] { 15, 23, 8, 10, 9, 9, 11, 15 });
        var perfCard = Ui.CardPanel(new DockPanel
        {
            Children =
            {
                new TextBlock { Text = "Per-Rig Performance & Bottleneck Analysis (F6)", Foreground = GvTheme.White, FontSize = 12, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) }.WithDock(Dock.Top),
                _trPerf.Container
            }
        });
        Grid.SetRow(perfCard, 1);
        sessSplit.Children.Add(sessCard);
        sessSplit.Children.Add(perfCard);
        sessPage.Children.Add(sessSplit);
        AddTab("Sessions & Perf", sessPage);

        // ------------------------------------------------------------------
        // 5. Player Stats Tab
        // ------------------------------------------------------------------
        var statsPage = new DockPanel { Margin = new Thickness(10) };
        var statsBar = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in new Control[]
        {
            Ui.Btn("+ Add Stat", AddStat, true),
            Ui.Btn("Online API Lookup", LookupStats),
            Ui.Btn("Delete Stat", DeleteStat),
            Ui.Btn("+ Add Auto-Watcher", AddWatcher),
            Ui.Btn("Delete Watcher", DeleteWatcher)
        }) { c.Margin = new Thickness(0, 0, 6, 0); statsBar.Children.Add(c); }
        var statsBarCard = Ui.CardPanel(statsBar, new Thickness(8, 6));
        statsBarCard.Margin = new Thickness(0, 0, 0, 6);
        statsPage.Children.Add(statsBarCard.WithDock(Dock.Top));

        _lblIdentities = new TextBlock { Text = "", Foreground = GvTheme.Muted, FontSize = 11, Margin = new Thickness(4, 0, 4, 6), TextTrimming = TextTrimming.CharacterEllipsis };
        statsPage.Children.Add(_lblIdentities.WithDock(Dock.Top));

        var statSplit = new Grid { RowDefinitions = new RowDefinitions("58*,42*") };
        _trStats = new DarkTable(new[] { "Game", "Player", "Category", "Stat", "Value", "Unit", "Source" }, new[] { 20, 14, 12, 22, 14, 8, 10 });
        var stCard = Ui.CardPanel(_trStats.Container);
        stCard.Margin = new Thickness(0, 0, 0, 8);
        Grid.SetRow(stCard, 0);

        _trWatchers = new DarkTable(new[] { "Game", "Stat Label", "Type", "Target", "Extractor", "Category" }, new[] { 16, 18, 12, 24, 18, 12 });
        var wtCard = Ui.CardPanel(new DockPanel
        {
            Children =
            {
                new TextBlock { Text = "Automated Stat Watchers (Save / Registry / HTTP)", Foreground = GvTheme.White, FontSize = 12, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) }.WithDock(Dock.Top),
                _trWatchers.Container
            }
        });
        Grid.SetRow(wtCard, 1);
        statSplit.Children.Add(stCard);
        statSplit.Children.Add(wtCard);
        statsPage.Children.Add(statSplit);
        AddTab("Player Stats", statsPage);

        // ------------------------------------------------------------------
        // 6. Catalog Tab
        // ------------------------------------------------------------------
        var catPage = new DockPanel { Margin = new Thickness(10) };
        var catBar = new WrapPanel { Orientation = Orientation.Horizontal };
        _cboCat = new ComboBox { ItemsSource = new[] { "Games", "Developers", "Genres", "Platforms" }, SelectedIndex = 0, Width = 135, Background = GvTheme.Bg, Foreground = GvTheme.White };
        _cboCat.SelectionChanged += (_, _) => { _catTab = _cboCat.SelectedItem?.ToString() ?? "Games"; RenderCatalog(); };
        _txtCatQ = Ui.DarkInput("", false, 190);
        _txtCatQ.TextChanged += (_, _) => RenderCatalog();
        catBar.Children.Add(new TextBlock { Text = "Section:", Foreground = GvTheme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        catBar.Children.Add(_cboCat);
        catBar.Children.Add(new TextBlock { Text = "Search:", Foreground = GvTheme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 6, 0) });
        catBar.Children.Add(_txtCatQ);
        foreach (var c in new Control[] { Ui.Btn("+ Add Item", AddCatalogItem, true), Ui.Btn("Delete Selected", DeleteCatalogItem) })
        { c.Margin = new Thickness(8, 0, 0, 0); catBar.Children.Add(c); }
        var catBarCard = Ui.CardPanel(catBar, new Thickness(8, 6));
        catBarCard.Margin = new Thickness(0, 0, 0, 8);
        catPage.Children.Add(catBarCard.WithDock(Dock.Top));

        _trCat = new DarkTable(new[] { "Title", "Type", "Developer", "Year", "Est. Hours", "Genres", "Owners" }, new[] { 25, 9, 18, 8, 10, 20, 10 });
        catPage.Children.Add(Ui.CardPanel(_trCat.Container));
        AddTab("Catalog", catPage);

        // ------------------------------------------------------------------
        // 7. Friends & Peers Tab
        // ------------------------------------------------------------------
        var frPage = new DockPanel { Margin = new Thickness(10) };
        var frBar = new WrapPanel { Orientation = Orientation.Horizontal };
        _txtFrQ = Ui.DarkInput("", false, 160);
        _txtFrQ.TextChanged += (_, _) => RenderFriendsAndPeers();
        frBar.Children.Add(new TextBlock { Text = "Filter:", Foreground = GvTheme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        foreach (var c in new Control[]
        {
            _txtFrQ,
            Ui.Btn("Search Accounts", async () => await Ui.OpenSearchUsersModal(this, _agent.Api), true),
            Ui.Btn("+ Add Friend", AddFriend),
            Ui.Btn("View Profile / Accept", ViewOrAcceptFriend),
            Ui.Btn("Remove Friend", RemoveFriend),
            Ui.Btn("+ Tag Teammate", AddPeer),
            Ui.Btn("Remove Peer", DeletePeer)
        }) { c.Margin = new Thickness(0, 0, 6, 0); frBar.Children.Add(c); }
        var frBarCard = Ui.CardPanel(frBar, new Thickness(8, 6));
        frBarCard.Margin = new Thickness(0, 0, 0, 8);
        frPage.Children.Add(frBarCard.WithDock(Dock.Top));

        var frSplit = new Grid { RowDefinitions = new RowDefinitions("52*,48*") };
        _trFriends = new DarkTable(new[] { "Friend", "Status", "Handles", "Games", "Total Hours" }, new[] { 24, 16, 28, 14, 18 });
        _trFriends.RowDoubleClicked += ViewOrAcceptFriend;
        var frCard = Ui.CardPanel(new DockPanel
        {
            Children =
            {
                new TextBlock { Text = "Friends List & Requests", Foreground = GvTheme.White, FontSize = 12, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) }.WithDock(Dock.Top),
                _trFriends.Container
            }
        });
        frCard.Margin = new Thickness(0, 0, 0, 8);
        Grid.SetRow(frCard, 0);

        _trPeers = new DarkTable(new[] { "Teammate", "Game", "Store", "Source", "Matched User" }, new[] { 22, 24, 14, 16, 24 });
        var peerCard = Ui.CardPanel(new DockPanel
        {
            Children =
            {
                new TextBlock { Text = "Detected Multiplayer Teammates (SESSION_PEER)", Foreground = GvTheme.White, FontSize = 12, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) }.WithDock(Dock.Top),
                _trPeers.Container
            }
        });
        Grid.SetRow(peerCard, 1);
        frSplit.Children.Add(frCard);
        frSplit.Children.Add(peerCard);
        frPage.Children.Add(frSplit);
        AddTab("Friends & Peers", frPage);

        // ------------------------------------------------------------------
        // 8. Account & PCs Tab (with 4 sub-tabs matching Windows)
        // ------------------------------------------------------------------
        var accPage = new DockPanel { Margin = new Thickness(10) };
        var acctTop = new Grid { ColumnDefinitions = new ColumnDefinitions("46*,54*"), Margin = new Thickness(0, 0, 0, 10) };

        _lblProf = new TextBlock { Text = "", Foreground = GvTheme.Text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        _btnBuyFounder = Ui.Btn("Buy Founder's Pass ($4.99)", BuyFounderPass, true);
        var profBtns = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in new Control[] { Ui.Btn("Edit Profile", EditProfile, true), Ui.Btn("Change Password", ChangePassword), _btnBuyFounder })
        { c.Margin = new Thickness(0, 0, 6, 0); profBtns.Children.Add(c); }
        var profCard = Ui.CardPanel(new StackPanel { Children = { _lblProf, profBtns } });
        profCard.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(profCard, 0);

        _lblSync = new TextBlock { Text = "", Foreground = GvTheme.Text, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var syncBtns = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        syncBtns.Children.Add(Ui.Btn("Scan Installed Games", () => _agent.CmdQ.Enqueue(("scan", "")), true));
        syncBtns.Children.Add(Ui.Btn("Grab Site Update Now", CheckUpdates));
        syncBtns.Children.Add(Ui.Btn("Download Updates on Site", () => Ui.OpenUrl($"{_agent.Api.ServerUrl.TrimEnd('/')}/monitor")));
        var syncDock = new DockPanel();
        syncDock.Children.Add(syncBtns.WithDock(Dock.Right));
        syncDock.Children.Add(_lblSync);
        var syncCard = Ui.CardPanel(syncDock);
        Grid.SetColumn(syncCard, 1);

        acctTop.Children.Add(profCard);
        acctTop.Children.Add(syncCard);
        accPage.Children.Add(acctTop.WithDock(Dock.Top));

        _subAcctTabs = new TabControl();

        _trRigs = new DarkTable(new[] { "PC / Rig Name", "CPU", "GPU", "RAM", "Resolutions", "Sessions", "Status" }, new[] { 18, 22, 22, 7, 13, 8, 10 });
        var rigBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 6) };
        rigBtns.Children.Add(Ui.Btn("+ Add Rig", () => AddOrEditRig(false), true));
        rigBtns.Children.Add(Ui.Btn("Edit Rig", () => AddOrEditRig(true)));
        rigBtns.Children.Add(Ui.Btn("Delete Rig", DeleteRig));
        _subAcctTabs.Items.Add(new TabItem { Header = "Hardware Rigs", Content = new DockPanel { Margin = new Thickness(6), Children = { rigBtns.WithDock(Dock.Top), _trRigs.Container } } });

        _trIds = new DarkTable(new[] { "Platform", "Player Name", "External ID", "Source" }, new[] { 24, 30, 28, 18 });
        var idBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 6) };
        idBtns.Children.Add(Ui.Btn("+ Link Handle", AddIdentity, true));
        idBtns.Children.Add(Ui.Btn("Remove Handle", DeleteIdentity));
        _subAcctTabs.Items.Add(new TabItem { Header = "Player Identities", Content = new DockPanel { Margin = new Thickness(6), Children = { idBtns.WithDock(Dock.Top), _trIds.Container } } });

        _trRules = new DarkTable(new[] { "Executable", "Window Match", "Game Title", "Developer", "Genre", "Store", "Preset" }, new[] { 16, 15, 22, 15, 11, 11, 10 });
        var ruleBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 6) };
        ruleBtns.Children.Add(Ui.Btn("+ Add Exe Rule", AddRule, true));
        ruleBtns.Children.Add(Ui.Btn("Delete Rule", DeleteRule));
        _subAcctTabs.Items.Add(new TabItem { Header = "Custom Process Rules", Content = new DockPanel { Margin = new Thickness(6), Children = { ruleBtns.WithDock(Dock.Top), _trRules.Container } } });

        _trLogins = new DarkTable(new[] { "Timestamp", "PC / Rig", "Active" }, new[] { 40, 40, 20 });
        _subAcctTabs.Items.Add(new TabItem { Header = "Login History", Content = new DockPanel { Margin = new Thickness(6), Children = { _trLogins.Container } } });

        accPage.Children.Add(_subAcctTabs);
        AddTab("Account & PCs", accPage);

        // ------------------------------------------------------------------
        // 9. Admin Tab (added dynamically when is_admin == true)
        // ------------------------------------------------------------------
        var admPage = new DockPanel { Margin = new Thickness(10) };
        var admBar = new WrapPanel { Orientation = Orientation.Horizontal };
        _txtAdmQ = Ui.DarkInput("", false, 190);
        _txtAdmQ.TextChanged += (_, _) => RenderAdmin();
        admBar.Children.Add(new TextBlock { Text = "Search Account:", Foreground = GvTheme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        foreach (var c in new Control[]
        {
            _txtAdmQ,
            Ui.Btn("Give / Revoke Founder Pass", () => ToggleEntitlement("has_founder_pass"), true),
            Ui.Btn("Make / Revoke Admin", () => ToggleEntitlement("is_admin")),
            Ui.Btn("Ban / Unban", BanOrUnbanUser),
            Ui.Btn("Remove Account", RemoveUserAccount),
            Ui.Btn("Connect Bank / Debit", async () => await Ui.OpenBankDebitModal(this, ApiAction)),
            Ui.Btn("Pull My 50% Share", PullShare, true)
        }) { c.Margin = new Thickness(0, 0, 6, 0); admBar.Children.Add(c); }
        var admBarCard = Ui.CardPanel(admBar, new Thickness(8, 6));
        admBarCard.Margin = new Thickness(0, 0, 0, 8);
        admPage.Children.Add(admBarCard.WithDock(Dock.Top));

        _admBill = new TextBlock { Text = "Revenue & Bank Payouts: Loading...", Foreground = GvTheme.Text, FontSize = 12, FontWeight = FontWeight.Bold };
        var admBillCard = Ui.CardPanel(_admBill, new Thickness(10, 8));
        admBillCard.Margin = new Thickness(0, 0, 0, 8);
        admPage.Children.Add(admBillCard.WithDock(Dock.Top));

        _trAdmin = new DarkTable(new[] { "ID", "User", "Email", "Plan", "Admin", "Founder Pass", "Status", "Rigs", "Games" }, new[] { 6, 17, 22, 9, 8, 12, 10, 8, 8 });
        admPage.Children.Add(Ui.CardPanel(_trAdmin.Container));
        _tabs["Admin"] = (null, admPage);

        SelectTab("Live Monitor");

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Closing += (_, _) =>
        {
            _overlay.Close();
            _agent.StopCts.Cancel();
        };
    }

    private void ToggleOverlay()
    {
        if (_overlay.IsVisible) _overlay.Hide();
        else _overlay.Show();
    }

    private void AddTab(string name, Control page)
    {
        var btn = new Button
        {
            Content = name,
            Background = GvTheme.Card2,
            Foreground = GvTheme.Muted,
            BorderThickness = new Thickness(1),
            BorderBrush = GvTheme.Border,
            Padding = new Thickness(12, 6),
            CornerRadius = new CornerRadius(6),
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
            BorderThickness = new Thickness(1),
            BorderBrush = GvTheme.Border,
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
                kv.Value.btn.BorderBrush = on ? GvTheme.Accent : GvTheme.Border;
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
        var dlPage = $"{_agent.Api.ServerUrl.TrimEnd('/')}/monitor";
        var ver = _agent.Api.Request("GET", "/api/agent/version");
        if (ver == null || ver["ok"]?.GetValue<bool>() != true)
        {
            if (await Ui.Confirm(this, "GameVault Updates", $"Could not reach {_agent.Api.ServerUrl}.\n\nOpen the website download page to update manually?"))
                Ui.OpenUrl(dlPage);
            return;
        }
        if (await Ui.Confirm(this, "GameVault Updates", $"Latest version on server: v{ver["version"]}. Download and install automatically if newer?"))
        {
            if (!_agent.TrySelfUpdate(ver, true))
            {
                if (await Ui.Confirm(this, "GameVault Updates", "Already up to date (or auto-update was skipped/failed).\n\nOpen the website download page anyway?"))
                    Ui.OpenUrl(dlPage);
            }
            else
            {
                Close();
            }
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
        var remoteActive = mon["active_session"] as JsonObject;
        var selRig = mon["selected_rig"]?.ToString() ?? "Auto (Active / Latest PC)";

        var errTxt = _agent.Api.LastError;
        var offLabel = errTxt == "HTTP 403" ? "[AUTH] Key Invalid — Click Switch Account" : (string.IsNullOrEmpty(errTxt) ? "[OFFLINE] Buffering Locally" : $"[OFFLINE] {errTxt}");
        _lblCloud.Text = lsess != null ? "[REC] Recording Live to Cloud" : (actDevs.Count > 0 ? "[REMOTE LIVE] Active Device" : (sn.CloudOnline ? "[OK] Cloud Synced 24/7" : offLabel));
        _lblCloud.Foreground = lsess != null ? GvTheme.Accent : (sn.CloudOnline ? GvTheme.Green : GvTheme.Red);
        _lblMeta.Text = $"{sn.UserName} | Synced {sn.LastSync} | Queue: {sn.PendingCount}";

        var sp = (mon["pc_specs"] as JsonObject) ?? sn.Specs ?? new JsonObject();
        _lSpecs.Text = $"Rig: {sp["rig_name"]}\nCPU: {sp["cpu_model"]}\nGPU: {sp["gpu_model"]}\nOS/Driver: {sp["driver_version"]}\nRAM: {sp["ram_gb"]} GB";
        _lReady.Text = sn.CloudOnline
            ? $"✓ Cloud Connected ({GvConst.OsKind} v{GvConst.AppVersion})\n✓ Auto-scanning Steam, Minecraft & custom rules"
            : (errTxt == "HTTP 403" ? "⚠ Device key expired or invalid — click 'Switch Account' above to re-link." : $"⚠ Offline ({errTxt}) — buffering sessions locally until reconnected");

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
            _overlay.UpdateHud($"[REC] {lsess.Title}", $"CPU {lsess.LiveCpu:F0}% | GPU {lsess.LiveGpu:F0}% | {lsess.PeakVram} MB", $"{el / 60}m {el % 60}s • {sp["rig_name"]}", true);
        }
        else if (actDevs.Count > 0 && actDevs[0] is JsonObject ad)
        {
            var gTitle = ad["game_title"]?.ToString() ?? (ad["game"]?["title"]?.ToString() ?? "Game");
            _lBanner.Text = $"[REMOTE LIVE] Playing on {ad["rig_name"]}";
            _lBanner.Foreground = GvTheme.Green;
            _lTitle.Text = gTitle;
            _lSub.Text = $"Active on {ad["rig_name"]} ({ad["storefront"]})";
            _lFps.Text = $"{ad["live_fps"]} / {ad["avg_fps"]}";
            _lCpu.Text = $"{ad["live_cpu"]}%";
            _lGpu.Text = $"{ad["live_gpu"]}%";
            _lVram.Text = $"{ad["peak_vram"]} MB";
            _lTime.Text = "Remote Live";
            _overlay.UpdateHud($"[LIVE] {gTitle}", $"FPS {ad["live_fps"]} | CPU {ad["live_cpu"]}% | GPU {ad["live_gpu"]}%", $"{ad["rig_name"]}", true);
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
            _overlay.UpdateHud("GameVault Standby", $"CPU {sn.LocalCpu:F0}% | GPU {sn.LocalGpu:F0}% | {sn.LocalVram} MB", "Drag to move • Right-click to hide", false);
        }

        // Live telemetry in-game stats
        var liveStatsRows = new List<string[]>();
        if (remoteActive?["in_game_stats"] is JsonArray igs)
        {
            foreach (var st in igs.OfType<JsonObject>())
                liveStatsRows.Add(new[] { $"{st["stat_label"]}", $"{st["stat_value"]}", $"{st["stat_unit"]}", $"{st["category"]}" });
        }
        _trLiveStats.SetRows(liveStatsRows);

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
        if (DateTime.UtcNow > _pendingRigUntil)
            _cboRig.SelectedItem = choices.Contains(selRig) ? selRig : choices[0];
        else if (choices.Contains(_pendingRigVal))
            _cboRig.SelectedItem = _pendingRigVal;
        _suppressRigEvt = false;

        _lblSync.Text = $"Cloud Server: {_agent.Api.ServerUrl}  |  Companion v{GvConst.AppVersion}\n" +
                        $"Platform: {GvConst.OsKind} ({sp["driver_version"]})\n" +
                        $"Tracked View: {selRig}  |  Offline Queue: {sn.PendingCount}";

        RenderOverview();
    }

    private void RenderOverview()
    {
        var mon = _ov["monitor"] as JsonObject ?? new JsonObject();
        var dash = _ov["dashboard"] as JsonObject ?? new JsonObject();
        _dTotal.Text = $"{dash["total_entries"] ?? 0}";
        _dRate.Text = $"{dash["completion_rate"] ?? 0}%";
        _dRating.Text = dash["avg_rating"] != null ? $"{dash["avg_rating"]}" : "-";
        _dHours.Text = $"{dash["total_hours"] ?? 0} h";
        _dLongest.Text = $"{dash["longest_played"] ?? 0} h";
        _dSub.Text = $"Playing: {dash["playing"] ?? 0}  |  Backlog: {dash["backlog"] ?? 0}  |  Completed: {dash["completed"] ?? 0}  |  Dropped: {dash["dropped"] ?? 0}";

        _trDashGenres.SetRows((dash["genres"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(g => new[] { $"{g["name"]}", $"{g["games"]}", $"{g["hours"]} h" }).ToList());
        _trDashTop.SetRows((dash["top_games"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(g => new[] { $"{g["title"]}", $"{g["status"]}", $"{g["hours_played"]} h", $"{g["completion_pct"]}%" }).ToList());

        // Library Platform Dropdown
        var allLib = (_ov["library"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var platChoices = new List<string> { "All Platforms" };
        platChoices.AddRange(allLib.Select(x => x["platform"]?.ToString() ?? "").Where(s => !string.IsNullOrEmpty(s)).Distinct().OrderBy(s => s));
        var curPlat = _libPlat.SelectedItem?.ToString() ?? "All Platforms";
        _suppressPlatEvt = true;
        _libPlat.ItemsSource = platChoices;
        _libPlat.SelectedItem = platChoices.Contains(curPlat) ? curPlat : "All Platforms";
        _suppressPlatEvt = false;
        RenderLibrary();

        // Installed Games
        _inst = (mon["installed_games"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trInst.SetRows(_inst.Select(g => new[] { $"{g["title"]}", $"{g["storefront"]}", $"{g["developer"]}", $"{g["exe_name"] ?? g["exe"]}", $"{g["game_version"]}" }).ToList());

        // Sessions & Performance (EXACT app.py keys)
        _sess = (_ov["recent_sessions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trSess.SetRows(_sess.Select(x => new[]
        {
            $"{x["title"]}", $"{x["start_time"]}", $"{x["minutes"]}", $"{x["avg_fps"]}",
            $"{x["avg_cpu"]}", $"{x["avg_gpu"]}", $"{x["peak_vram"]}", $"{x["graphics_preset"]}",
            $"{x["rig_name"]}", $"{x["player_name"]}"
        }).ToList());

        _perf = (_ov["performance"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trPerf.SetRows(_perf.Select(p => new[]
        {
            $"{p["rig_name"]}", $"{p["title"]}", $"{p["sessions"]}", $"{p["fps"]}",
            $"{p["cpu"]}", $"{p["gpu"]}", $"{p["max_vram"]} MB", $"{p["verdict"]}"
        }).ToList());

        // Player Stats & Watchers (EXACT app.py keys)
        _ids = (_ov["identities"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _lblIdentities.Text = _ids.Count > 0
            ? "Linked Handles: " + string.Join("  •  ", _ids.Select(i => $"{i["platform_name"]}: {i["player_name"]}"))
            : "Linked Handles: None yet (add one under Account & PCs → Player Identities)";

        _stats = (_ov["game_stats"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trStats.SetRows(_stats.Select(x => new[]
        {
            $"{x["game_title"]}", $"{x["player_name"]}", $"{x["category"]}",
            $"{x["stat_label"]}", $"{x["stat_value"]}", $"{x["stat_unit"]}", $"{x["source"]}"
        }).ToList());

        _watchers = (_ov["watchers"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trWatchers.SetRows(_watchers.Select(w => new[]
        {
            $"{w["game_title"]}", $"{w["stat_label"]}", $"{w["source_type"]}",
            $"{w["source_target"]}", $"{w["extractor"]}", $"{w["category"]}"
        }).ToList());

        RenderCatalog();
        RenderFriendsAndPeers();

        // Account & PCs
        var u = _ov["user"] as JsonObject ?? new JsonObject();
        bool hasFp = u["has_founder_pass"]?.GetValue<bool>() == true;
        bool isAdm = u["is_admin"]?.GetValue<bool>() == true;
        _badgeAdmin.IsVisible = isAdm;
        _badgeFounder.IsVisible = hasFp;
        var fullName = $"{u["first_name"]} {u["last_name"]}".Trim();
        _lblProf.Text = $"{fullName} (#{u["user_id"]})  •  {u["email"]}\nPlan: {(hasFp ? "Founder's Pass (Unlocked)" : "Free Tier")}{(isAdm ? "  •  ADMIN" : "")}";
        _btnBuyFounder.IsVisible = !hasFp;

        _rigs = (_ov["rigs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trRigs.SetRows(_rigs.Select(x => new[]
        {
            $"{x["rig_name"]}", $"{x["cpu_model"]}", $"{x["gpu_model"]}", $"{x["ram_gb"]} GB",
            $"{x["res"] ?? "-"}", $"{x["sessions"] ?? 0}", "Registered"
        }).ToList());

        _trIds.SetRows(_ids.Select(x => new[] { $"{x["platform_name"]}", $"{x["player_name"]}", $"{x["external_id"] ?? "-"}", $"{x["source"]}" }).ToList());

        _rules = (mon["custom_rules"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trRules.SetRows(_rules.Select(x => new[]
        {
            $"{x["exe"] ?? x["exe_name"]}", $"{x["window_match"]}", $"{x["title"]}",
            $"{x["developer"]}", $"{x["genre"]}", $"{x["storefront"]}", $"{x["graphics_preset"]}"
        }).ToList());

        _logins = (_ov["logins"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        _trLogins.SetRows(_logins.Select(x => new[]
        {
            $"{x["logged_in_at"]}", $"{x["rig_name"]}", x["is_active"]?.GetValue<bool>() == true ? "Active" : "Ended"
        }).ToList());

        if (isAdm)
        {
            EnsureAdminTab();
            RenderAdmin();
        }
    }

    private void RenderLibrary()
    {
        var q = _libQ.Text?.Trim().ToLowerInvariant() ?? "";
        var st = _libSt.SelectedItem?.ToString() ?? "All Statuses";
        var pl = _libPlat.SelectedItem?.ToString() ?? "All Platforms";
        _lib = (_ov["library"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Where(item =>
        {
            var t = (item["title"]?.ToString() ?? "").ToLowerInvariant();
            var s = item["status"]?.ToString() ?? "";
            var p = item["platform"]?.ToString() ?? "";
            if (!string.IsNullOrEmpty(q) && !t.Contains(q)) return false;
            if (pl != "All Platforms" && p != pl) return false;
            if (st == "Unfinished") return s is "Backlog" or "Playing";
            if (st != "All Statuses") return s == st;
            return true;
        }).ToList();
        _trLib.SetRows(_lib.Select(x => new[]
        {
            $"{x["title"]}", $"{x["status"]}", $"{x["hours_played"]} h",
            $"{x["completion_pct"]}%", $"{x["storefront"]}", $"{x["platform"]}", $"{x["rating"] ?? "-"}"
        }).ToList());
    }

    private void RenderCatalog()
    {
        var catObj = _ov["catalog"] as JsonObject ?? new JsonObject();
        var q = _txtCatQ.Text?.Trim().ToLowerInvariant() ?? "";
        var key = _catTab.ToLowerInvariant();
        _cat = (catObj[key] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Where(x =>
        {
            if (string.IsNullOrEmpty(q)) return true;
            var nm = ((x["title"] ?? x["name"])?.ToString() ?? "").ToLowerInvariant();
            var dev = (x["developer"]?.ToString() ?? "").ToLowerInvariant();
            return nm.Contains(q) || dev.Contains(q);
        }).ToList();

        if (_catTab == "Games")
        {
            _trCat.SetColumns(new[] { "Title", "Type", "Developer", "Year", "Est. Hours", "Genres", "Owners" }, new[] { 25, 9, 18, 8, 10, 20, 10 });
            _trCat.SetRows(_cat.Select(x => new[] { $"{x["title"]}", $"{x["game_type"]}", $"{x["developer"]}", $"{x["release_year"]}", $"{x["est_hours"]}", $"{x["genres"]}", $"{x["owners"]}" }).ToList());
        }
        else if (_catTab == "Developers")
        {
            _trCat.SetColumns(new[] { "ID", "Developer", "Country", "Games" }, new[] { 10, 40, 30, 20 });
            _trCat.SetRows(_cat.Select(x => new[] { $"{x["dev_id"]}", $"{x["name"]}", $"{x["country"]}", $"{x["games"]}" }).ToList());
        }
        else if (_catTab == "Genres")
        {
            _trCat.SetColumns(new[] { "ID", "Genre", "Games" }, new[] { 12, 60, 28 });
            _trCat.SetRows(_cat.Select(x => new[] { $"{x["genre_id"]}", $"{x["name"]}", $"{x["games"]}" }).ToList());
        }
        else
        {
            _trCat.SetColumns(new[] { "ID", "Platform", "Type", "Entries" }, new[] { 10, 40, 30, 20 });
            _trCat.SetRows(_cat.Select(x => new[] { $"{x["platform_id"]}", $"{x["name"]}", $"{x["platform_type"]}", $"{x["entries"]}" }).ToList());
        }
    }

    private void RenderFriendsAndPeers()
    {
        var q = _txtFrQ.Text?.Trim().ToLowerInvariant() ?? "";
        _friends = (_ov["friends"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Where(x =>
        {
            if (string.IsNullOrEmpty(q)) return true;
            var nm = $"{x["first_name"]} {x["last_name"]} {x["handles"]}".ToLowerInvariant();
            return nm.Contains(q);
        }).ToList();
        _trFriends.SetRows(_friends.Select(x => new[]
        {
            $"{x["first_name"]} {x["last_name"]}".Trim(),
            $"{x["status"]}",
            $"{x["handles"]}",
            $"{x["entries_count"]}",
            $"{x["hours_total"]} h"
        }).ToList());

        _peers = (_ov["peers"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Where(x =>
        {
            if (string.IsNullOrEmpty(q)) return true;
            return $"{x["peer_name"]} {x["game_title"]} {x["matched_name"]}".ToLowerInvariant().Contains(q);
        }).ToList();
        _trPeers.SetRows(_peers.Select(x => new[]
        {
            $"{x["peer_name"]}", $"{x["game_title"]}", $"{x["storefront"]}", $"{x["peer_source"]}", $"{x["matched_name"]}"
        }).ToList());
    }

    private void RenderAdmin()
    {
        var ab = _ov["admin_billing"] as JsonObject ?? new JsonObject();
        var bk = (ab["my_method"] as JsonObject) ?? (ab["bank"] as JsonObject);
        var bankTxt = bk != null
            ? $"{(bk["method_type"]?.ToString() == "debit_card" ? "Debit Card" : "Bank")}: {bk["institution_name"]} (••••{bk["last4"]})"
            : "Not connected";
        var gross = ab["gross_dollars"] ?? ab["total_collected_usd"] ?? 0;
        var tyler50 = ab["tyler_avail_dollars"] ?? ab["tyler_share_usd"] ?? 0;
        var tejas50 = ab["tejas_avail_dollars"] ?? ab["tejas_share_usd"] ?? 0;
        _admBill.Text = $"Sales: {ab["sales_count"] ?? 0}  •  Gross: ${gross}  •  Tyler #1 (50%): ${tyler50}  •  Tejas #2 (50%): ${tejas50}  •  Method: {bankTxt}";

        var q = _txtAdmQ.Text?.Trim().ToLowerInvariant() ?? "";
        _admin = (_ov["admin_users"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Where(x =>
        {
            if (string.IsNullOrEmpty(q)) return true;
            return $"{x["user_id"]} {x["name"]} {x["email"]}".ToLowerInvariant().Contains(q);
        }).ToList();
        _trAdmin.SetRows(_admin.Select(x => new[]
        {
            $"#{x["user_id"]}", $"{x["name"]}", $"{x["email"]}", $"{x["plan_tier"]}",
            x["is_admin"]?.GetValue<bool>() == true ? "Admin" : "-",
            x["has_founder_pass"]?.GetValue<bool>() == true ? "Unlocked" : "Locked",
            x["is_banned"]?.GetValue<bool>() == true ? "Banned" : "Active",
            $"{x["rigs"]}", $"{x["games"]}"
        }).ToList());
    }

    // ----------------------------------------------------------------------
    // Interactive Actions (100% matched to app.py contracts)
    // ----------------------------------------------------------------------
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
            ApiAction("POST", "/api/agent/library/add", new JsonObject
            {
                ["game_id"] = gMap[res["game"]], ["platform_id"] = pMap[res["plat"]],
                ["ownership_fmt"] = res["fmt"], ["storefront"] = res["store"], ["status"] = res["status"]
            });
    }

    private async void EditLibraryGame()
    {
        int i = _trLib.SelectedIndex;
        if (i < 0 || i >= _lib.Count) return;
        var item = _lib[i];
        var res = await Ui.OpenForm(this, $"Edit {item["title"]}", new()
        {
            new() { Key = "status", Label = "Status", Choices = new() { "Backlog", "Playing", "Completed", "Dropped" }, Value = $"{item["status"]}" },
            new() { Key = "rating", Label = "Rating (1-10, blank to clear)", Value = $"{item["rating"] ?? ""}" }
        });
        if (res != null)
            ApiAction("POST", $"/api/agent/library/{item["entry_id"]}/edit", new JsonObject { ["status"] = res["status"], ["rating"] = res["rating"] });
    }

    private async void ShowLibraryDetail()
    {
        int i = _trLib.SelectedIndex;
        if (i < 0 || i >= _lib.Count) return;
        await Ui.OpenEntryDetailModal(this, _agent.Api, _lib[i]["entry_id"].GetValue<int>());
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
        var now = DateTime.Now;
        var res = await Ui.OpenForm(this, "Log Manual Play Session", new()
        {
            new() { Key = "entry", Label = "Library Game", Choices = lMap.Keys.ToList() },
            new() { Key = "rig", Label = "Rig", Choices = rMap.Keys.ToList() },
            new() { Key = "start", Label = "Start Time (YYYY-MM-DDTHH:MM)", Value = now.AddMinutes(-45).ToString("yyyy-MM-ddTHH:mm") },
            new() { Key = "end", Label = "End Time (YYYY-MM-DDTHH:MM)", Value = now.ToString("yyyy-MM-ddTHH:mm") },
            new() { Key = "fps", Label = "Avg FPS", Value = "60" },
            new() { Key = "cpu", Label = "Avg CPU %", Value = "25" },
            new() { Key = "gpu", Label = "Avg GPU %", Value = "50" },
            new() { Key = "vram", Label = "Peak VRAM (MB)", Value = "2048" },
            new() { Key = "preset", Label = "Preset", Choices = new() { "Low", "Medium", "High", "Ultra", "Custom" }, Value = "High" }
        });
        if (res != null)
            ApiAction("POST", "/api/agent/sessions/new", new JsonObject
            {
                ["entry_id"] = lMap[res["entry"]], ["rig_id"] = rMap[res["rig"]],
                ["start_time"] = res["start"], ["end_time"] = res["end"],
                ["avg_fps"] = res["fps"], ["avg_cpu"] = res["cpu"], ["avg_gpu"] = res["gpu"],
                ["peak_vram"] = res["vram"], ["graphics_preset"] = res["preset"],
                ["driver_version"] = _agent.Specs["driver_version"]?.ToString() ?? "Unknown"
            });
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
        if (_lib.Count == 0) { await Ui.ShowMsg(this, "GameVault", "Add a game to your library first."); return; }
        var lMap = _lib.ToDictionary(x => $"{x["title"]} ({x["platform"]})", x => x["entry_id"].GetValue<int>());
        var res = await Ui.OpenForm(this, "Add Player Stat", new()
        {
            new() { Key = "entry", Label = "Library Game", Choices = lMap.Keys.ToList() },
            new() { Key = "player", Label = "Player Name", Value = _agent.Config.UserName },
            new() { Key = "label", Label = "Stat Label", Value = "Wins" },
            new() { Key = "val", Label = "Value", Value = "1" },
            new() { Key = "unit", Label = "Unit (optional)", Value = "" },
            new() { Key = "cat", Label = "Category", Value = "Gameplay" }
        });
        if (res != null)
            ApiAction("POST", "/api/agent/stats/add", new JsonObject
            {
                ["entry_id"] = lMap[res["entry"]], ["player_name"] = res["player"],
                ["stat_label"] = res["label"], ["stat_value"] = res["val"],
                ["stat_unit"] = res["unit"], ["category"] = res["cat"]
            });
    }

    private void DeleteStat()
    {
        int i = _trStats.SelectedIndex;
        if (i >= 0 && i < _stats.Count)
            ApiAction("POST", $"/api/agent/stats/{_stats[i]["stat_id"]}/delete");
    }

    private async void LookupStats()
    {
        var res = await Ui.OpenForm(this, "Online API Stat Lookup", new()
        {
            new() { Key = "service", Label = "Service", Choices = new() { "auto", "roblox", "minecraft", "osrs", "chesscom", "lichess" }, Value = "auto" },
            new() { Key = "player", Label = "Player / Handle", Value = _agent.Config.UserName }
        });
        if (res != null)
            ApiAction("POST", "/api/agent/stats/lookup", new JsonObject { ["player_name"] = res["player"], ["service"] = res["service"], ["save"] = true }, "Online stats lookup complete!");
    }

    private async void AddWatcher()
    {
        var res = await Ui.OpenForm(this, "Add Auto-Watcher", new()
        {
            new() { Key = "game", Label = "Game Title (* for any)", Value = "*" },
            new() { Key = "label", Label = "Stat Label", Value = "Score" },
            new() { Key = "type", Label = "Source Type", Choices = new() { "file_regex", "json_path", "ini_key", "http_json", "registry" }, Value = "json_path" },
            new() { Key = "target", Label = "File Path / URL / Registry Key" },
            new() { Key = "ext", Label = "Extractor (Regex / JSON Path / Key)" },
            new() { Key = "unit", Label = "Unit (optional)" },
            new() { Key = "cat", Label = "Category", Value = "Custom" }
        });
        if (res != null)
            ApiAction("POST", "/api/agent/stats/watcher/save", new JsonObject
            {
                ["game_title"] = res["game"], ["stat_label"] = res["label"], ["source_type"] = res["type"],
                ["source_target"] = res["target"], ["extractor"] = res["ext"], ["stat_unit"] = res["unit"], ["category"] = res["cat"]
            });
    }

    private void DeleteWatcher()
    {
        int i = _trWatchers.SelectedIndex;
        if (i >= 0 && i < _watchers.Count)
            ApiAction("POST", $"/api/agent/stats/watcher/{_watchers[i]["watcher_id"]}/delete");
    }

    private async void AddCatalogItem()
    {
        var cat = _ov["catalog"] as JsonObject ?? new JsonObject();
        if (_catTab == "Games")
        {
            var devs = (cat["developers"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            var gens = (cat["genres"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            if (devs.Count == 0 || gens.Count == 0) { await Ui.ShowMsg(this, "Catalog", "Add at least one Developer and Genre first."); return; }
            var dMap = devs.ToDictionary(d => $"{d["name"]}", d => d["dev_id"].GetValue<int>());
            var gMap = gens.ToDictionary(g => $"{g["name"]}", g => g["genre_id"].GetValue<int>());
            var res = await Ui.OpenForm(this, "Add Catalog Game", new()
            {
                new() { Key = "title", Label = "Title" },
                new() { Key = "dev", Label = "Developer", Choices = dMap.Keys.ToList() },
                new() { Key = "genre", Label = "Primary Genre", Choices = gMap.Keys.ToList() },
                new() { Key = "type", Label = "Type", Choices = new() { "BASE", "DLC" }, Value = "BASE" },
                new() { Key = "year", Label = "Release Year", Value = $"{DateTime.Now.Year}" },
                new() { Key = "hours", Label = "Est. Hours", Value = "20" },
                new() { Key = "mc", Label = "Metacritic (optional)", Value = "" }
            });
            if (res != null)
                ApiAction("POST", "/api/agent/catalog/game/save", new JsonObject
                {
                    ["title"] = res["title"], ["dev_id"] = dMap[res["dev"]], ["primary_genre"] = gMap[res["genre"]],
                    ["game_type"] = res["type"], ["release_year"] = res["year"], ["est_hours"] = res["hours"], ["metacritic"] = res["mc"]
                });
        }
        else if (_catTab == "Developers")
        {
            var res = await Ui.OpenForm(this, "Add Developer", new() { new() { Key = "name", Label = "Name" }, new() { Key = "country", Label = "Country", Value = "USA" } });
            if (res != null) ApiAction("POST", "/api/agent/catalog/developers/save", new JsonObject { ["name"] = res["name"], ["country"] = res["country"] });
        }
        else if (_catTab == "Genres")
        {
            var res = await Ui.OpenForm(this, "Add Genre", new() { new() { Key = "name", Label = "Genre Name" } });
            if (res != null) ApiAction("POST", "/api/agent/catalog/genres/save", new JsonObject { ["name"] = res["name"] });
        }
        else
        {
            var res = await Ui.OpenForm(this, "Add Platform", new() { new() { Key = "name", Label = "Platform Name" }, new() { Key = "type", Label = "Type", Choices = new() { "PC", "Console", "Handheld", "Mobile" }, Value = "PC" } });
            if (res != null) ApiAction("POST", "/api/agent/catalog/platforms/save", new JsonObject { ["name"] = res["name"], ["platform_type"] = res["type"] });
        }
    }

    private void DeleteCatalogItem()
    {
        int i = _trCat.SelectedIndex;
        if (i < 0 || i >= _cat.Count) return;
        var x = _cat[i];
        if (_catTab == "Games") ApiAction("POST", $"/api/agent/catalog/game/{x["game_id"]}/delete");
        else if (_catTab == "Developers") ApiAction("POST", $"/api/agent/catalog/developers/{x["dev_id"]}/delete");
        else if (_catTab == "Genres") ApiAction("POST", $"/api/agent/catalog/genres/{x["genre_id"]}/delete");
        else ApiAction("POST", $"/api/agent/catalog/platforms/{x["platform_id"]}/delete");
    }

    private async void AddFriend()
    {
        var res = await Ui.OpenForm(this, "Add Friend", new() { new() { Key = "q", Label = "Email, Full Name, or Game Handle" }, new() { Key = "nick", Label = "Nickname (optional)" } });
        if (res != null) ApiAction("POST", "/api/agent/friends/add", new JsonObject { ["email_or_handle"] = res["q"], ["nickname"] = res["nick"] });
    }

    private async void ViewOrAcceptFriend()
    {
        int i = _trFriends.SelectedIndex;
        if (i < 0 || i >= _friends.Count) return;
        var f = _friends[i];
        if (f["status"]?.ToString() == "Incoming")
        {
            if (await Ui.Confirm(this, "Accept Friend Request", $"Accept friend request from {f["first_name"]} {f["last_name"]}?"))
                ApiAction("POST", "/api/agent/friends/add", new JsonObject { ["friend_user_id"] = f["user_id"].GetValue<int>() });
            return;
        }
        await Ui.OpenFriendDetailModal(this, _agent.Api, f["user_id"].GetValue<int>());
    }

    private void RemoveFriend()
    {
        int i = _trFriends.SelectedIndex;
        if (i >= 0 && i < _friends.Count) ApiAction("POST", $"/api/agent/friends/remove/{_friends[i]["user_id"]}");
    }

    private async void AddPeer()
    {
        if (_lib.Count == 0) { await Ui.ShowMsg(this, "GameVault", "Add a game to your library first."); return; }
        var lMap = _lib.ToDictionary(x => $"{x["title"]} ({x["platform"]})", x => x["entry_id"].GetValue<int>());
        var res = await Ui.OpenForm(this, "Tag Multiplayer Teammate", new()
        {
            new() { Key = "entry", Label = "Game", Choices = lMap.Keys.ToList() },
            new() { Key = "name", Label = "Teammate Username" },
            new() { Key = "src", Label = "Source", Value = "Manual" }
        });
        if (res != null) ApiAction("POST", "/api/agent/friends/peer/add", new JsonObject { ["entry_id"] = lMap[res["entry"]], ["peer_name"] = res["name"], ["peer_source"] = res["src"] });
    }

    private void DeletePeer()
    {
        int i = _trPeers.SelectedIndex;
        if (i >= 0 && i < _peers.Count) ApiAction("POST", $"/api/agent/friends/peer/{_peers[i]["peer_id"]}/delete");
    }

    private async void EditProfile()
    {
        var u = _ov["user"] as JsonObject ?? new JsonObject();
        var res = await Ui.OpenForm(this, "Edit Profile", new()
        {
            new() { Key = "first", Label = "First Name", Value = $"{u["first_name"]}" },
            new() { Key = "last", Label = "Last Name", Value = $"{u["last_name"]}" },
            new() { Key = "email", Label = "Email", Value = $"{u["email"]}" }
        });
        if (res != null) ApiAction("POST", "/api/agent/account/profile", new JsonObject { ["first_name"] = res["first"], ["last_name"] = res["last"], ["email"] = res["email"] }, "Profile saved!");
    }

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
            new() { Key = "hint", Label = "Expiration (MM/YY) or Routing #" },
            new() { Key = "cvv", Label = "Security Code (CVV for Debit)", Password = true }
        });
        if (res != null)
            ApiAction("POST", "/api/agent/billing/checkout", new JsonObject
            {
                ["method_type"] = res["method"], ["account_holder"] = res["holder"],
                ["account_or_card_number"] = res["num"], ["detail_hint"] = res["hint"], ["security_code"] = res["cvv"]
            }, "Founder's Pass Unlocked!");
    }

    private async void AddOrEditRig(bool edit)
    {
        JsonObject cur = null;
        if (edit)
        {
            int i = _trRigs.SelectedIndex;
            if (i < 0 || i >= _rigs.Count) return;
            cur = _rigs[i];
        }
        var res = await Ui.OpenForm(this, edit ? "Edit Hardware Rig" : "Add Hardware Rig", new()
        {
            new() { Key = "name", Label = "Rig Name", Value = cur?["rig_name"]?.ToString() ?? "" },
            new() { Key = "cpu", Label = "CPU Model", Value = cur?["cpu_model"]?.ToString() ?? "" },
            new() { Key = "gpu", Label = "GPU Model", Value = cur?["gpu_model"]?.ToString() ?? "" },
            new() { Key = "ram", Label = "RAM (GB)", Value = cur?["ram_gb"]?.ToString() ?? "16" }
        });
        if (res != null)
        {
            var body = new JsonObject
            {
                ["rig_name"] = res["name"], ["cpu_model"] = res["cpu"], ["gpu_model"] = res["gpu"],
                ["ram_gb"] = int.TryParse(res["ram"], out var ram) ? ram : 16,
                ["resolutions"] = new JsonArray("1080p", "1440p")
            };
            if (cur?["rig_id"] != null) body["rig_id"] = cur["rig_id"].GetValue<int>();
            ApiAction("POST", "/api/agent/account/rig/save", body);
        }
    }

    private void DeleteRig()
    {
        int i = _trRigs.SelectedIndex;
        if (i >= 0 && i < _rigs.Count) ApiAction("POST", $"/api/agent/account/rig/{_rigs[i]["rig_id"]}/delete");
    }

    private async void AddIdentity()
    {
        var res = await Ui.OpenForm(this, "Link Player Handle", new()
        {
            new() { Key = "plat", Label = "Platform (e.g., Steam, Roblox, Minecraft)", Value = "Steam" },
            new() { Key = "name", Label = "Player Name / Handle" },
            new() { Key = "ext", Label = "External ID (optional)" }
        });
        if (res != null) ApiAction("POST", "/api/agent/account/identity/save", new JsonObject { ["platform_name"] = res["plat"], ["player_name"] = res["name"], ["external_id"] = res["ext"] });
    }

    private void DeleteIdentity()
    {
        int i = _trIds.SelectedIndex;
        if (i >= 0 && i < _ids.Count) ApiAction("POST", $"/api/agent/account/identity/{_ids[i]["identity_id"]}/delete");
    }

    private async void AddRule()
    {
        var res = await Ui.OpenForm(this, "Add Custom Process Rule", new()
        {
            new() { Key = "exe", Label = "Executable / Process Name" },
            new() { Key = "win", Label = "Window Match (optional)" },
            new() { Key = "title", Label = "Game Title" },
            new() { Key = "dev", Label = "Developer (optional)" },
            new() { Key = "genre", Label = "Genre", Value = "Action" },
            new() { Key = "store", Label = "Storefront", Value = "Direct" },
            new() { Key = "preset", Label = "Graphics Preset", Choices = new() { "Low", "Medium", "High", "Ultra", "Custom" }, Value = "Custom" }
        });
        if (res != null)
            ApiAction("POST", "/api/agent/rules/save", new JsonObject
            {
                ["exe"] = res["exe"], ["window_match"] = res["win"], ["title"] = res["title"],
                ["developer"] = res["dev"], ["genre"] = res["genre"], ["storefront"] = res["store"], ["graphics_preset"] = res["preset"]
            });
    }

    private void DeleteRule()
    {
        int i = _trRules.SelectedIndex;
        if (i < 0 || i >= _rules.Count) return;
        var id = _rules[i]["id"] ?? _rules[i]["rule_id"];
        if (id != null) ApiAction("POST", $"/api/agent/rules/{id}/delete");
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
        ApiAction("POST", $"/api/agent/admin/user/{uid}/entitlement", new JsonObject { ["field"] = field });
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
