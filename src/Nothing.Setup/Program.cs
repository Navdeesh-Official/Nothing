using System;
using System.IO;
using System.Windows;

namespace NothingSetup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool silent = HasFlag(args, "--silent");
        bool uninstall = HasFlag(args, "--uninstall");
        bool purge = HasFlag(args, "--purge");
        bool noLaunch = HasFlag(args, "--no-launch");
        bool noDesktop = HasFlag(args, "--no-desktop");
        string edition = (GetArg(args, "--edition") ?? "full").ToLowerInvariant() == "slim" ? "slim" : "full";
        string dir = GetArg(args, "--dir") ?? InstallerEngine.DefaultInstallDir();

        if (HasFlag(args, "--version"))
        {
            Console.WriteLine($"NothingSetup {InstallerEngine.Version}");
            return 0;
        }

        if (uninstall)
        {
            if (!silent)
            {
                var confirm = MessageBox.Show(
                    $"Uninstall Nothing from {dir}?\n\nYour chats, API keys, and downloaded models stay intact unless you choose Yes to delete them too.",
                    "Uninstall Nothing",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);
                if (confirm == MessageBoxResult.Cancel) return 0;
                purge = confirm == MessageBoxResult.Yes;
            }
            InstallerEngine.Uninstall(dir, purge);
            if (!silent)
                MessageBox.Show("Nothing has been uninstalled.", "Uninstall Nothing", MessageBoxButton.OK, MessageBoxImage.Information);
            return 0;
        }

        if (silent)
        {
            try
            {
                var opts = new SetupOptions(edition, dir, CreateStartMenu: true, CreateDesktop: !noDesktop, LaunchOnStartup: false, LaunchAfter: !noLaunch);
                InstallerEngine.InstallAsync(opts, new Progress<SetupProgress>(p => Console.WriteLine($"{p.Fraction * 100:0}% {p.Stage}")), default).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        var app = new Application();
        app.Run(new InstallerWindow(dir));
        return 0;
    }

    private static bool HasFlag(string[] args, string flag) =>
        Array.Exists(args, a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }
}
