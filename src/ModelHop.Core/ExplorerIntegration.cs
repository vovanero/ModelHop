using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace ModelHop.Core;

/// <summary>"Open Claude Code here" in the Explorer right-click menu (per user, no admin), and the folder of the active Explorer window.</summary>
public static class ExplorerIntegration
{
    private const string BackgroundKey = @"Software\Classes\Directory\Background\shell\ModelHop";
    private const string FolderKey = @"Software\Classes\Directory\shell\ModelHop";

    public static bool IsMenuInstalled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(BackgroundKey);
        return k is not null;
    }

    /// <summary>True when the menu was installed for ModelHop folder <paramref name="root"/>.</summary>
    public static bool MenuPointsTo(string root)
    {
        using var k = Registry.CurrentUser.OpenSubKey(BackgroundKey + @"\command");
        return (k?.GetValue("") as string)?.Contains($"--root \"{root.TrimEnd('\\')}\"", StringComparison.OrdinalIgnoreCase) == true;
    }

    public static void InstallMenu(string exePath, string root)
    {
        foreach (var (key, arg) in new[] { (BackgroundKey, "%V"), (FolderKey, "%1") })
        {
            using var k = Registry.CurrentUser.CreateSubKey(key);
            k.SetValue("", "Open Claude Code here");
            k.SetValue("Icon", $"\"{exePath}\"");
            using var c = k.CreateSubKey("command");
            c.SetValue("", $"\"{exePath}\" --root \"{root}\" open-code \"{arg}\"");
        }
    }

    public static void UninstallMenu()
    {
        Registry.CurrentUser.DeleteSubKeyTree(BackgroundKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(FolderKey, throwOnMissingSubKey: false);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);

    /// <summary>Folder shown in the foreground Explorer window (the desktop folder for the desktop), or null.</summary>
    public static string? ForegroundFolder()
    {
        var hwnd = GetForegroundWindow();
        var cls = new StringBuilder(256);
        GetClassName(hwnd, cls, cls.Capacity);
        var className = cls.ToString();
        if (className is "Progman" or "WorkerW")
            return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (className is not ("CabinetWClass" or "ExploreWClass")) return null;

        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null) return null;
            dynamic shell = Activator.CreateInstance(shellType)!;
            foreach (dynamic window in shell.Windows())
            {
                try
                {
                    if ((long)window.HWND != hwnd.ToInt64()) continue;
                    string path = window.Document.Folder.Self.Path;
                    if (Directory.Exists(path)) return path;
                }
                catch { /* window without a file-system folder */ }
            }
        }
        catch { /* shell automation unavailable */ }
        return null;
    }
}
