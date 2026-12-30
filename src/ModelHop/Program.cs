using System.Diagnostics;
using System.Text.Json;
using ModelHop.Core;
using ModelHop.Ui;

namespace ModelHop;

internal static class Program
{
    /// <summary>
    /// ModelHop.exe                     tray app (one per portable folder)
    /// ModelHop.exe --background        tray app without opening the window
    /// ModelHop.exe switch &lt;provider&gt;   switch the active provider
    /// ModelHop.exe launch &lt;profile&gt;    start a Claude Desktop profile
    /// ModelHop.exe show | exit
    /// ModelHop.exe --ensure-running    used by .bat launchers; exit 0 when the gateway is ready
    /// ModelHop-Setup.exe | --install   install or update for this Windows account (see SetupFlow)
    /// ModelHop.exe --uninstall         remove the installation (run by Windows' installed-apps list)
    /// --root &lt;folder&gt;                       use another portable folder
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var render = Array.FindIndex(args, a => a.Equals("--render-screens", StringComparison.OrdinalIgnoreCase));
        if (render >= 0 && render + 1 < args.Length)
        {
            ApplicationConfiguration.Initialize();
            return ScreenRenderer.RunLogged(args[render + 1], args.Any(a => a.Equals("--dark", StringComparison.OrdinalIgnoreCase)));
        }

        var paths = PortablePaths.Detect(args);
        if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            ApplicationConfiguration.Initialize();
            return SetupFlow.Uninstall(paths, args);
        }
        if (SetupFlow.IsSetupExe(Environment.ProcessPath) || args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase)))
        {
            ApplicationConfiguration.Initialize();
            return SetupFlow.Install(args);
        }
        if (args.Any(a => a.Equals("--ensure-running", StringComparison.OrdinalIgnoreCase)))
            return EnsureRunning(paths);

        var command = ParseCommand(args);
        using var instance = new SingleInstance(paths.InstanceKey);
        if (!instance.IsFirst)
        {
            SingleInstance.Send(paths.InstanceKey, command ?? "show");
            return 0;
        }

        ApplicationConfiguration.Initialize();
        var core = new AppCore(paths);
        Ui.Ui.ErrorShown = message => core.Log.Error("app", message);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            core.Log.Error("app", "Unexpected error: " + e.Exception);
            MessageBox.Show(e.Exception.Message, "ModelHop", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };

        try
        {
            core.InitializeAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not start: " + ex.Message, "ModelHop", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        Theme.Apply(Theme.ResolveDark(core.Store.Config.Ui.Theme));
        Theme.ApplyNativeColorMode();
        instance.StartServer();
        var background = args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase)) ||
                         command?.StartsWith("opencode", StringComparison.Ordinal) == true ||
                         command?.StartsWith("launch", StringComparison.Ordinal) == true;
        Application.Run(new TrayContext(core, instance, background, command));
        return 0;
    }

    private static string? ParseCommand(string[] args)
    {
        var plain = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--root", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
            if (args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            plain.Add(args[i]);
        }
        if (plain.Count == 0) return null;
        var verb = plain[0].ToLowerInvariant();
        return verb switch
        {
            "switch" or "launch" when plain.Count > 1 => $"{verb}:{plain[1]}",
            "open-code" => "opencode:" + (plain.Count > 1 ? plain[1] : ""),
            "show" or "exit" => verb,
            _ => null,
        };
    }

    /// <summary>0 = gateway ready, 2 = running but its key vault could not be opened, 1 = not reachable.</summary>
    private static int EnsureRunning(PortablePaths paths)
    {
        var port = ReadPort(paths);
        if (!SingleInstance.IsRunning(paths.InstanceKey))
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            psi.ArgumentList.Add("--background");
            psi.ArgumentList.Add("--root");
            psi.ArgumentList.Add(paths.Root);
            Process.Start(psi);
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1.5) };
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var json = http.GetStringAsync($"http://127.0.0.1:{port}/modelhop/health").GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("locked", out var l) && l.GetBoolean() ? 2 : 0;
            }
            catch { /* not up yet */ }
            Thread.Sleep(400);
        }
        return 1;
    }

    private static int ReadPort(PortablePaths paths)
    {
        try { return JsonUtil.ReadFile<AppConfig>(paths.ConfigFile)?.Gateway.Port ?? 47921; }
        catch { return 47921; }
    }
}
