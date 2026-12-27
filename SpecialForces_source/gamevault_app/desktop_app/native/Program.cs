using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace GameVaultNative;

internal static class Program
{
    public static GvConfig LoadedConfig { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        SystemProbe.EnsureLinuxDesktopIntegration();
        LoadedConfig = GvConfig.Load();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--server") LoadedConfig.ServerUrl = args[i + 1].Trim().TrimEnd('/');
            if (args[i] == "--token") LoadedConfig.AgentKey = args[i + 1].Trim();
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<GvApp>()
            .UsePlatformDetect()
            .LogToTrace();
}

public sealed class GvApp : Application
{
    public override void Initialize()
    {
        Name = "GameVaultCompanion";
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
    }

    public override async void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var cfg = Program.LoadedConfig ?? GvConfig.Load();
            if (string.IsNullOrEmpty(cfg.AgentKey))
            {
                var signed = await Ui.OpenSignIn(null, cfg.ServerUrl);
                if (signed == null || string.IsNullOrEmpty(signed.AgentKey))
                {
                    desktop.Shutdown();
                    return;
                }
                signed.Save();
                cfg = signed;
            }

            var agent = new CompanionAgent(cfg);
            var bgThread = new Thread(agent.RunLoop) { IsBackground = true };
            bgThread.Start();

            var win = new MainWindow(agent);
            desktop.MainWindow = win;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            win.Show();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
