using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace GameVaultNative;

public static class GvTheme
{
    public static readonly IBrush Bg = Brush.Parse("#0b1020");
    public static readonly IBrush Card = Brush.Parse("#141b33");
    public static readonly IBrush Card2 = Brush.Parse("#1a2240");
    public static readonly IBrush Text = Brush.Parse("#ecf0ff");
    public static readonly IBrush Muted = Brush.Parse("#98a4c9");
    public static readonly IBrush Accent = Brush.Parse("#5c7cfa");
    public static readonly IBrush Green = Brush.Parse("#34d399");
    public static readonly IBrush Red = Brush.Parse("#f87171");
    public static readonly IBrush Border = Brush.Parse("#2a3150");
    public static readonly IBrush White = Brushes.White;
}

public sealed class FormField
{
    public string Key = "";
    public string Label = "";
    public string Value = "";
    public bool Password = false;
    public List<string> Choices;
}

public sealed class DarkTable
{
    public Border Container { get; }
    public ListBox List { get; }
    private readonly int[] _widths;
    private readonly List<string[]> _rows = new();

    public int SelectedIndex => List.SelectedIndex;

    public DarkTable(string[] cols, int[] widths = null)
    {
        _widths = widths ?? cols.Select(_ => 130).ToArray();
        var root = new DockPanel();

        var hdr = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Background = GvTheme.Card2,
            Margin = new Thickness(0, 0, 0, 2)
        };
        for (int i = 0; i < cols.Length; i++)
        {
            hdr.Children.Add(new TextBlock
            {
                Text = cols[i],
                Foreground = GvTheme.Muted,
                FontWeight = FontWeight.Bold,
                FontSize = 11,
                Width = _widths[i],
                Padding = new Thickness(8, 6)
            });
        }
        DockPanel.SetDock(hdr, Dock.Top);
        root.Children.Add(hdr);

        List = new ListBox
        {
            Background = GvTheme.Card,
            Foreground = GvTheme.Text,
            BorderThickness = new Thickness(0),
            SelectionMode = SelectionMode.Single
        };
        root.Children.Add(List);

        Container = new Border
        {
            Background = GvTheme.Card,
            BorderBrush = GvTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2),
            Child = root
        };
    }

    public void SetRows(List<string[]> rows)
    {
        int prev = List.SelectedIndex;
        string prevKey = (prev >= 0 && prev < _rows.Count && _rows[prev].Length > 0) ? _rows[prev][0] : null;
        _rows.Clear();
        _rows.AddRange(rows);

        var items = new List<Control>(rows.Count);
        int restoreIdx = -1;
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            if (prevKey != null && row.Length > 0 && row[0] == prevKey) restoreIdx = r;
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            for (int c = 0; c < _widths.Length; c++)
            {
                sp.Children.Add(new TextBlock
                {
                    Text = c < row.Length ? (row[c] ?? "") : "",
                    Foreground = GvTheme.Text,
                    FontSize = 12,
                    Width = _widths[c],
                    Padding = new Thickness(8, 4),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            items.Add(sp);
        }
        List.ItemsSource = items;
        if (restoreIdx >= 0) List.SelectedIndex = restoreIdx;
    }
}

public static class Ui
{
    public static Button Btn(string text, Action onClick, bool primary = false)
    {
        var b = new Button
        {
            Content = text,
            Background = primary ? GvTheme.Accent : GvTheme.Card2,
            Foreground = GvTheme.White,
            BorderBrush = primary ? GvTheme.Accent : GvTheme.Border,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 6),
            CornerRadius = new CornerRadius(5),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        b.Click += (_, _) => onClick?.Invoke();
        return b;
    }

    public static (Border card, TextBlock val) KpiCard(string caption, bool accent = false)
    {
        var v = new TextBlock
        {
            Text = "-",
            Foreground = accent ? GvTheme.Accent : GvTheme.White,
            FontSize = 17,
            FontWeight = FontWeight.Bold
        };
        var c = new TextBlock
        {
            Text = caption,
            Foreground = GvTheme.Muted,
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0)
        };
        var card = new Border
        {
            Background = GvTheme.Card,
            BorderBrush = GvTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10),
            Child = new StackPanel { Children = { v, c } }
        };
        return (card, v);
    }

    public static TextBox DarkInput(string text = "", bool password = false, int width = 340)
    {
        return new TextBox
        {
            Text = text ?? "",
            PasswordChar = password ? '*' : '\0',
            Background = GvTheme.Card2,
            Foreground = GvTheme.White,
            BorderBrush = GvTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 6),
            Width = width
        };
    }

    public static async Task ShowMsg(Window owner, string title, string message)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            Background = GvTheme.Bg,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };
        var sp = new StackPanel { Margin = new Thickness(18), Spacing = 14 };
        sp.Children.Add(new TextBlock { Text = message, Foreground = GvTheme.Text, TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        sp.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { Btn("OK", () => dlg.Close(), true) }
        });
        dlg.Content = sp;
        if (owner != null) await dlg.ShowDialog(owner);
        else dlg.Show();
    }

    public static async Task<bool> Confirm(Window owner, string title, string message)
    {
        bool ok = false;
        var dlg = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            Background = GvTheme.Bg,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };
        var sp = new StackPanel { Margin = new Thickness(18), Spacing = 14 };
        sp.Children.Add(new TextBlock { Text = message, Foreground = GvTheme.Text, TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        row.Children.Add(Btn("Cancel", () => { ok = false; dlg.Close(); }));
        row.Children.Add(Btn("Confirm", () => { ok = true; dlg.Close(); }, true));
        sp.Children.Add(row);
        dlg.Content = sp;
        await dlg.ShowDialog(owner);
        return ok;
    }

    public static async Task<Dictionary<string, string>> OpenForm(Window owner, string title, List<FormField> fields)
    {
        Dictionary<string, string> res = null;
        var dlg = new Window
        {
            Title = title,
            Width = 430,
            SizeToContent = SizeToContent.Height,
            Background = GvTheme.Bg,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };
        var sp = new StackPanel { Margin = new Thickness(18), Spacing = 8 };
        var getters = new Dictionary<string, Func<string>>();
        foreach (var f in fields)
        {
            sp.Children.Add(new TextBlock { Text = f.Label, Foreground = GvTheme.Muted, FontSize = 11, FontWeight = FontWeight.Bold });
            if (f.Choices != null && f.Choices.Count > 0)
            {
                var cb = new ComboBox
                {
                    ItemsSource = f.Choices,
                    SelectedItem = !string.IsNullOrEmpty(f.Value) && f.Choices.Contains(f.Value) ? f.Value : f.Choices[0],
                    Background = GvTheme.Card2,
                    Foreground = GvTheme.White,
                    Width = 380
                };
                sp.Children.Add(cb);
                getters[f.Key] = () => cb.SelectedItem?.ToString() ?? "";
            }
            else
            {
                var tb = DarkInput(f.Value, f.Password, 380);
                sp.Children.Add(tb);
                getters[f.Key] = () => tb.Text?.Trim() ?? "";
            }
        }
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        btns.Children.Add(Btn("Cancel", () => dlg.Close()));
        btns.Children.Add(Btn("Save", () =>
        {
            res = getters.ToDictionary(k => k.Key, k => k.Value());
            dlg.Close();
        }, true));
        sp.Children.Add(btns);
        dlg.Content = sp;
        await dlg.ShowDialog(owner);
        return res;
    }

    public static async Task<GvConfig> OpenSignIn(Window owner, string defaultServer)
    {
        GvConfig result = null;
        HttpListener listener = null;

        var dlg = new Window
        {
            Title = "Sign in to GameVault",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            Background = GvTheme.Bg,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            CanResize = false
        };

        var sp = new StackPanel { Margin = new Thickness(20), Spacing = 10 };
        sp.Children.Add(new TextBlock { Text = "Connect GameVault Desktop Companion", Foreground = GvTheme.White, FontSize = 16, FontWeight = FontWeight.Bold });
        sp.Children.Add(new TextBlock { Text = "Link your account once for automatic 24/7 cloud sync.", Foreground = GvTheme.Muted, FontSize = 12 });

        var srvBox = DarkInput(string.IsNullOrWhiteSpace(defaultServer) ? GvConst.DefaultServerUrl : defaultServer, false, 410);
        var emBox = DarkInput("", false, 410);
        var pwBox = DarkInput("", true, 410);
        var statusLbl = new TextBlock { Text = "", Foreground = GvTheme.Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap };

        var btnBrowser = Btn("Sign in with Browser (1-Click)", () =>
        {
            try
            {
                listener?.Stop();
                listener = new HttpListener();
                int port = 48921;
                for (int p = 48921; p < 48950; p++)
                {
                    try
                    {
                        var l = new HttpListener();
                        l.Prefixes.Add($"http://127.0.0.1:{p}/");
                        l.Start();
                        listener = l;
                        port = p;
                        break;
                    }
                    catch { }
                }
                var state = Guid.NewGuid().ToString("N");
                var srv = (srvBox.Text ?? GvConst.DefaultServerUrl).Trim().TrimEnd('/');
                statusLbl.Text = "Waiting for browser confirmation...";
                statusLbl.Foreground = GvTheme.Green;

                Task.Run(async () =>
                {
                    while (listener != null && listener.IsListening)
                    {
                        var ctx = await listener.GetContextAsync();
                        var q = ctx.Request.QueryString;
                        var buf = Encoding.UTF8.GetBytes("<html><body style='background:#0b1020;color:#ecf0ff;font-family:sans-serif;text-align:center;padding:48px'><h2>GameVault Companion Connected!</h2><p>You can close this tab and return to the app.</p></body></html>");
                        ctx.Response.ContentType = "text/html";
                        ctx.Response.OutputStream.Write(buf, 0, buf.Length);
                        ctx.Response.Close();

                        if (q["state"] == state && !string.IsNullOrEmpty(q["token"]))
                        {
                            result = new GvConfig
                            {
                                ServerUrl = string.IsNullOrWhiteSpace(q["server"]) ? srv : q["server"].Trim().TrimEnd('/'),
                                AgentKey = q["token"].Trim(),
                                UserName = string.IsNullOrWhiteSpace(q["user"]) ? "Player" : q["user"].Trim()
                            };
                            listener.Stop();
                            Dispatcher.UIThread.Post(() => dlg.Close());
                            break;
                        }
                    }
                });

                var authUrl = $"{srv}/authorize-companion?port={port}&state={Uri.EscapeDataString(state)}";
                OpenUrl(authUrl);
            }
            catch (Exception ex)
            {
                statusLbl.Text = "Browser callback failed: " + ex.Message;
                statusLbl.Foreground = GvTheme.Red;
            }
        }, true);
        btnBrowser.HorizontalAlignment = HorizontalAlignment.Stretch;
        sp.Children.Add(btnBrowser);

        sp.Children.Add(new TextBlock { Text = "Or sign in with email & password:", Foreground = GvTheme.Muted, FontSize = 11, Margin = new Thickness(0, 6, 0, 0) });
        sp.Children.Add(new TextBlock { Text = "Server URL", Foreground = GvTheme.Muted, FontSize = 11 });
        sp.Children.Add(srvBox);
        sp.Children.Add(new TextBlock { Text = "Email", Foreground = GvTheme.Muted, FontSize = 11 });
        sp.Children.Add(emBox);
        sp.Children.Add(new TextBlock { Text = "Password", Foreground = GvTheme.Muted, FontSize = 11 });
        sp.Children.Add(pwBox);
        sp.Children.Add(statusLbl);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        row.Children.Add(Btn("Cancel", () => { listener?.Stop(); dlg.Close(); }));
        row.Children.Add(Btn("Sign In", () =>
        {
            var srv = (srvBox.Text ?? GvConst.DefaultServerUrl).Trim().TrimEnd('/');
            var em = emBox.Text?.Trim() ?? "";
            var pw = pwBox.Text ?? "";
            if (string.IsNullOrEmpty(em) || string.IsNullOrEmpty(pw))
            {
                statusLbl.Text = "Enter email and password.";
                statusLbl.Foreground = GvTheme.Red;
                return;
            }
            var api = new ApiClient(srv, "");
            var r = api.Request("POST", "/api/agent/login", new JsonObject { ["email"] = em, ["password"] = pw });
            if (r != null && r["ok"]?.GetValue<bool>() == true && !string.IsNullOrEmpty(r["agent_key"]?.ToString()))
            {
                result = new GvConfig
                {
                    ServerUrl = r["server_url"]?.ToString() ?? srv,
                    AgentKey = r["agent_key"].ToString(),
                    UserName = r["user_name"]?.ToString() ?? "Player"
                };
                listener?.Stop();
                dlg.Close();
            }
            else
            {
                statusLbl.Text = r?["error"]?.ToString() ?? "Invalid email, password, or server URL.";
                statusLbl.Foreground = GvTheme.Red;
            }
        }, true));
        sp.Children.Add(row);
        dlg.Content = sp;
        dlg.Closed += (_, _) => { try { listener?.Stop(); } catch { } };
        if (owner != null) await dlg.ShowDialog(owner);
        else
        {
            var tcs = new TaskCompletionSource();
            dlg.Closed += (_, _) => tcs.TrySetResult();
            dlg.Show();
            await tcs.Task;
        }
        return result;
    }

    public static void OpenUrl(string url)
    {
        try
        {
            if (GvConst.IsMac) Process.Start("open", url);
            else if (GvConst.IsLinux) Process.Start("xdg-open", url);
            else Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    public static async Task OpenBankDebitModal(Window owner, Func<string, string, JsonObject, string, bool> apiAction)
    {
        var dlg = new Window
        {
            Title = "Connect Bank Account or Debit Card",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            Background = GvTheme.Bg,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };
        var root = new StackPanel { Margin = new Thickness(18), Spacing = 10 };

        var modeBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var bankPane = new StackPanel { Spacing = 6 };
        var debitPane = new StackPanel { Spacing = 6, IsVisible = false };

        var btnB = Btn("Bank Account", () => { bankPane.IsVisible = true; debitPane.IsVisible = false; }, true);
        var btnD = Btn("Debit Card", () => { bankPane.IsVisible = false; debitPane.IsVisible = true; }, false);
        modeBar.Children.Add(btnB);
        modeBar.Children.Add(btnD);
        root.Children.Add(modeBar);

        var bHolder = DarkInput("Tyler Matheny", false, 390);
        var bBank = DarkInput("", false, 390);
        var bRoute = DarkInput("", false, 390);
        var bAcct = DarkInput("", true, 390);
        bankPane.Children.Add(new TextBlock { Text = "Account Holder Name", Foreground = GvTheme.Muted, FontSize = 11 });
        bankPane.Children.Add(bHolder);
        bankPane.Children.Add(new TextBlock { Text = "Bank Name", Foreground = GvTheme.Muted, FontSize = 11 });
        bankPane.Children.Add(bBank);
        bankPane.Children.Add(new TextBlock { Text = "9-Digit Routing Number", Foreground = GvTheme.Muted, FontSize = 11 });
        bankPane.Children.Add(bRoute);
        bankPane.Children.Add(new TextBlock { Text = "Checking Account Number", Foreground = GvTheme.Muted, FontSize = 11 });
        bankPane.Children.Add(bAcct);
        bankPane.Children.Add(Btn("Connect Bank Account", () =>
        {
            var body = new JsonObject
            {
                ["method_type"] = "bank_account",
                ["account_holder"] = bHolder.Text?.Trim() ?? "",
                ["institution_name"] = bBank.Text?.Trim() ?? "",
                ["detail_hint"] = bRoute.Text?.Trim() ?? "",
                ["account_or_card_number"] = bAcct.Text?.Trim() ?? ""
            };
            if (apiAction("POST", "/api/agent/admin/bank/connect", body, "Bank account connected!")) dlg.Close();
        }, true));

        var dHolder = DarkInput("Tyler Matheny", false, 390);
        var dBank = DarkInput("", false, 390);
        var dNum = DarkInput("", true, 390);
        var dExp = DarkInput("", false, 390);
        var dCvv = DarkInput("", true, 390);
        debitPane.Children.Add(new TextBlock { Text = "Card Holder Name", Foreground = GvTheme.Muted, FontSize = 11 });
        debitPane.Children.Add(dHolder);
        debitPane.Children.Add(new TextBlock { Text = "Card / Bank Name", Foreground = GvTheme.Muted, FontSize = 11 });
        debitPane.Children.Add(dBank);
        debitPane.Children.Add(new TextBlock { Text = "Debit Card Number", Foreground = GvTheme.Muted, FontSize = 11 });
        debitPane.Children.Add(dNum);
        debitPane.Children.Add(new TextBlock { Text = "Expiration (MM/YY)", Foreground = GvTheme.Muted, FontSize = 11 });
        debitPane.Children.Add(dExp);
        debitPane.Children.Add(new TextBlock { Text = "Security Code (CVV)", Foreground = GvTheme.Muted, FontSize = 11 });
        debitPane.Children.Add(dCvv);
        debitPane.Children.Add(Btn("Connect Debit Card", () =>
        {
            var body = new JsonObject
            {
                ["method_type"] = "debit_card",
                ["account_holder"] = dHolder.Text?.Trim() ?? "",
                ["institution_name"] = dBank.Text?.Trim() ?? "",
                ["account_or_card_number"] = dNum.Text?.Trim() ?? "",
                ["detail_hint"] = dExp.Text?.Trim() ?? "",
                ["security_code"] = dCvv.Text?.Trim() ?? ""
            };
            if (apiAction("POST", "/api/agent/admin/bank/connect", body, "Debit card connected!")) dlg.Close();
        }, true));

        root.Children.Add(bankPane);
        root.Children.Add(debitPane);
        dlg.Content = root;
        await dlg.ShowDialog(owner);
    }

    public static async Task OpenSearchUsersModal(Window owner, ApiClient api)
    {
        var dlg = new Window
        {
            Title = "Search GameVault Accounts",
            Width = 640,
            Height = 420,
            Background = GvTheme.Bg,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var root = new DockPanel { Margin = new Thickness(14) };
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 10) };
        var qBox = DarkInput("", false, 440);
        var tbl = new DarkTable(new[] { "ID", "Name", "Plan", "Admin", "Founder" }, new[] { 60, 200, 110, 90, 90 });

        void DoSearch()
        {
            var res = api.Request("GET", "/api/agent/users/search?q=" + Uri.EscapeDataString(qBox.Text?.Trim() ?? ""));
            var rows = new List<string[]>();
            if (res?["users"] is JsonArray arr)
            {
                foreach (var u in arr.OfType<JsonObject>())
                {
                    rows.Add(new[]
                    {
                        $"#{u["user_id"]}",
                        u["name"]?.ToString() ?? "",
                        u["plan_tier"]?.ToString() ?? "free",
                        u["is_admin"]?.GetValue<bool>() == true ? "Yes" : "No",
                        u["has_founder_pass"]?.GetValue<bool>() == true ? "Yes" : "No"
                    });
                }
            }
            tbl.SetRows(rows);
        }

        bar.Children.Add(qBox);
        bar.Children.Add(Btn("Search", DoSearch, true));
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(tbl.Container);
        dlg.Content = root;
        DoSearch();
        await dlg.ShowDialog(owner);
    }
}
