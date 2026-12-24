using Avalonia;
using System;
using System.Threading;
using Avalonia.Threading;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SteamSync.Core.Tests")]

namespace SteamSync.UI;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        using var activation = ClaimSession(@"Local\SteamSync.UI.Open", args);
        if (activation == null) return;

        var listener = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) =>
            Dispatcher.UIThread.Post(() => (Application.Current as App)?.OpenWindow()),
            null, Timeout.Infinite, false);
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        finally { listener.Unregister(null); }
    }

    internal static bool IsTrayLaunch(string[] args) =>
        Array.Exists(args, arg => arg.Equals("--tray", StringComparison.OrdinalIgnoreCase));

    internal static EventWaitHandle? ClaimSession(string name, string[] args)
    {
        var activation = new EventWaitHandle(false, EventResetMode.AutoReset, name, out var first);
        if (first) return activation;
        using (activation)
            if (!IsTrayLaunch(args)) activation.Set();
        return null;
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
