using System.Diagnostics;
using ModelHop.Core;
using ModelHop.Ui;

namespace ModelHop;

/// <summary>
/// Setup and removal, done by the app's own exe: started as "ModelHop-Setup.exe" (or with --install) it installs
/// or updates; started with --uninstall (what Windows' installed-apps list runs) it removes the installation.
/// Unattended: --install --silent [--dir &lt;folder&gt;] [--no-desktop-shortcut] [--start-with-windows] [--move-from &lt;folder&gt;]
/// [--no-launch], and --uninstall --silent [--delete-data]. Silent runs report through the exit code and stderr.
/// </summary>
internal static class SetupFlow
{
    private const string Title = "ModelHop Setup";

    private static string Version => typeof(SetupFlow).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    /// <summary>Trial runs set MODELHOP_SETUP_SANDBOX to a scratch folder, so nothing is registered on the real PC.</summary>
    private static InstallPlaces Places => Environment.GetEnvironmentVariable("MODELHOP_SETUP_SANDBOX") is { Length: > 0 } sandbox
        ? new InstallPlaces(Path.Combine(sandbox, "start menu"), Path.Combine(sandbox, "desktop"), @"Software\ModelHop.SelfTest\sandbox\")
        : InstallPlaces.CurrentUser;

    public static bool IsSetupExe(string? path) =>
        Path.GetFileNameWithoutExtension(path ?? "").Contains("Setup", StringComparison.OrdinalIgnoreCase);

    public static int Install(string[] args)
    {
        var places = Places;
        var source = Environment.ProcessPath!;
        var installed = AppInstaller.InstalledFolder(places);
        var silent = Has(args, "--silent");
        InstallOptions options;
        string? moveFrom;
        if (silent)
        {
            options = new InstallOptions(Value(args, "--dir") ?? installed ?? AppInstaller.DefaultFolder,
                !Has(args, "--no-desktop-shortcut"), Has(args, "--start-with-windows"));
            moveFrom = Value(args, "--move-from");
        }
        else
        {
            using var dialog = new InstallDialog(installed ?? AppInstaller.DefaultFolder, ExistingSetup(source),
                update: installed is not null, startWithWindows: AppInstaller.StartsWithWindows(places));
            if (dialog.ShowDialog() != DialogResult.OK) return 1;
            options = dialog.Options;
            moveFrom = dialog.MoveFrom;
        }

        try
        {
            if (AppInstaller.CheckFolder(options.Folder) is { } problem) throw new InvalidOperationException(problem);
            // Its files are in use while Claude Desktop runs from the existing setup, so the move has to wait for it.
            while (moveFrom is not null && DesktopRuns(new PortablePaths(moveFrom)))
            {
                const string busy = "Claude Desktop is still running from your existing setup. Quit it (also from its tray icon near the clock)";
                if (silent) throw new InvalidOperationException(busy + ", then run Setup again.");
                if (MessageBox.Show(busy + ", then choose Retry.", Title, MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning) != DialogResult.Retry)
                    return 1;
            }
            if (!Close(options.Folder) || (moveFrom is not null && !Close(moveFrom)))
                throw new InvalidOperationException("ModelHop is still running. Exit it from its tray icon, then run Setup again.");
            // The move goes first: when it fails, nothing is installed yet and the existing setup still works as it was.
            if (moveFrom is not null) Move(moveFrom, options.Folder);
            var exe = AppInstaller.Install(source, options, places, Version);
            if (!Has(args, "--no-launch"))
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = options.Folder });
            return 0;
        }
        catch (Exception ex)
        {
            return Fail(ex.Message, silent, MessageBoxIcon.Error);
        }
    }

    public static int Uninstall(PortablePaths paths, string[] args)
    {
        var places = Places;
        var silent = Has(args, "--silent");
        if (!AppInstaller.IsInstalledAt(paths.Root, places))
            return Fail("This copy was not installed with Setup. To remove it, exit it and delete its folder.", silent, MessageBoxIcon.Information);

        var hasData = AppInstaller.HasData(paths.Root);
        bool deleteData;
        if (silent) deleteData = Has(args, "--delete-data");
        else
        {
            if (MessageBox.Show("Remove ModelHop from this PC?", Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return 1;
            deleteData = hasData && MessageBox.Show(
                "Also delete your providers, API keys and Claude Desktop profiles?\n\n" + paths.DataDir + "\n\nNo keeps them for a later install.",
                Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        if (DesktopRuns(paths) || !Close(paths.Root))
            return Fail("Close the Claude Desktop windows that ModelHop started and exit ModelHop from its tray icon, then try again.",
                silent, MessageBoxIcon.Warning);
        try
        {
            if (hasData)
            {
                var core = new AppCore(paths);
                core.Store.Load();
                core.RemovePcIntegration();
                core.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        catch { /* the entries and files below are removed all the same */ }
        AppInstaller.Unregister(places);
        Process.Start(new ProcessStartInfo("cmd.exe", AppInstaller.RemovalCommand(paths.Root, deleteData))
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath(),
        });
        return 0;
    }

    private static bool Has(string[] args, string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

    private static string? Value(string[] args, string flag)
    {
        var i = Array.FindIndex(args, a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static int Fail(string message, bool silent, MessageBoxIcon icon)
    {
        if (silent) Console.Error.WriteLine(message);
        else MessageBox.Show(message, Title, MessageBoxButtons.OK, icon);
        return 1;
    }

    /// <summary>A setup Setup can bring along: the folder it runs from, or a ModelHopPortable folder next to it.</summary>
    private static string? ExistingSetup(string source)
    {
        var here = Path.GetDirectoryName(source)!;
        return new[] { here, Path.Combine(here, "ModelHopPortable") }.FirstOrDefault(AppInstaller.HasData);
    }

    private static void Move(string from, string to)
    {
        AppInstaller.MoveSetup(from, to);
        // The installed copy repairs PATH and Explorer entries on its first start; for that it has to know where it came from.
        var store = new ConfigStore(new PortablePaths(to));
        store.Load();
        store.Update(c => c.LastRoot = Path.GetFullPath(from));
        // Without its data the old exe would start as an empty second copy, so it goes too.
        try { File.Delete(Path.Combine(from, AppInstaller.ExeName)); }
        catch { /* Setup itself may be running from it */ }
    }

    /// <summary>Asks ModelHop that runs from <paramref name="folder"/> to exit; true when none is running afterwards.</summary>
    private static bool Close(string folder)
    {
        var key = new PortablePaths(folder).InstanceKey;
        if (!SingleInstance.IsRunning(key)) return true;
        SingleInstance.Send(key, "exit");
        for (var i = 0; i < 100 && SingleInstance.IsRunning(key); i++) Thread.Sleep(200);
        return !SingleInstance.IsRunning(key);
    }

    private static bool DesktopRuns(PortablePaths paths) => Process.GetProcessesByName("claude").Any(p =>
    {
        try { return p.MainModule?.FileName.StartsWith(paths.AppDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true; }
        catch { return false; } // a process of another account
    });
}
