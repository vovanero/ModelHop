using System.Diagnostics;
using Microsoft.Win32;

namespace ModelHop.Core;

/// <summary>Where an installation registers itself. Tests pass their own folders and a registry prefix.</summary>
public sealed record InstallPlaces(string StartMenuFolder, string DesktopFolder, string RegistryPrefix = "")
{
    public static InstallPlaces CurrentUser => new(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
}

public sealed record InstallOptions(string Folder, bool DesktopShortcut, bool StartWithWindows);

/// <summary>
/// Installs ModelHop for the current Windows account: the exe in its own folder, a Start menu shortcut, an entry
/// in Windows' installed-apps list and, if wanted, a desktop shortcut and a start at sign-in. No administrator rights
/// are needed, and the data stays next to the exe exactly as in the portable folder.
/// </summary>
public static class AppInstaller
{
    public const string ExeName = "ModelHop.exe";
    public const string DisplayName = "ModelHop";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ModelHop";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "ModelHop";
    private const string VersionsFolder = "versions";
    private const string KeptPrefix = "ModelHop-Setup-";
    private const int VersionsKept = 5;

    /// <summary>The folders of a setup, in the order they are moved. Data goes first: it is the one in use while anything still runs.</summary>
    private static readonly string[] SetupFolders = { "data", "app", "app.prev", "launchers", VersionsFolder };

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ModelHop");

    public static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the folder holds a ModelHop setup (providers, keys, profiles).</summary>
    public static bool HasData(string folder) => File.Exists(new PortablePaths(folder).ConfigFile);

    /// <summary>The folder Setup installed to, or null when the app is not installed.</summary>
    public static string? InstalledFolder(InstallPlaces places)
    {
        using var key = Registry.CurrentUser.OpenSubKey(places.RegistryPrefix + UninstallKey);
        return key?.GetValue("InstallLocation") as string;
    }

    public static bool IsInstalledAt(string folder, InstallPlaces places) =>
        InstalledFolder(places) is { } installed && SamePath(installed, folder);

    /// <summary>
    /// Null when Setup may install into <paramref name="folder"/>, otherwise the reason it may not. Only a new, empty or
    /// existing ModelHop folder (its exe, or data kept by an earlier uninstall) is accepted, because uninstalling
    /// removes folders inside it.
    /// </summary>
    public static string? CheckFolder(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || folder.Contains('%')) return "Enter a full folder path without % signs.";
        if (Path.GetPathRoot(folder) is { } drive && SamePath(drive, folder)) return "Choose a folder, not a whole drive.";
        if (File.Exists(folder)) return "That is a file. Choose a folder.";
        if (!Directory.Exists(folder) || File.Exists(Path.Combine(folder, ExeName)) || HasData(folder)) return null;
        return Directory.EnumerateFileSystemEntries(folder).Any() ? "That folder has other files in it. Choose a new or empty folder." : null;
    }

    /// <summary>Copies the exe into the folder and registers shortcuts, the installed-apps entry and the start at sign-in.</summary>
    /// <returns>The installed exe.</returns>
    public static string Install(string sourceExe, InstallOptions options, InstallPlaces places, string version)
    {
        if (CheckFolder(options.Folder) is { } problem) throw new InvalidOperationException(problem);
        Directory.CreateDirectory(options.Folder);
        var exe = Path.Combine(options.Folder, ExeName);
        if (File.Exists(exe) && VersionOf(exe) != VersionOf(sourceExe)) KeepVersion(options.Folder, sourceExe);
        for (var attempt = 0; !SamePath(sourceExe, exe); attempt++)
        {
            try { File.Copy(sourceExe, exe, overwrite: true); break; }
            // An instance that was told to exit lets go of its exe only when its process ends. A version before the
            // exit was bounded took half a minute for that with a request still open.
            catch (IOException) when (attempt < 130) { Thread.Sleep(300); }
        }

        Shortcut(Path.Combine(places.StartMenuFolder, DisplayName + ".lnk"), exe, options.Folder);
        var desktop = Path.Combine(places.DesktopFolder, DisplayName + ".lnk");
        if (options.DesktopShortcut) Shortcut(desktop, exe, options.Folder);
        else File.Delete(desktop);

        using (var key = Registry.CurrentUser.CreateSubKey(places.RegistryPrefix + UninstallKey))
        {
            key.SetValue("DisplayName", DisplayName);
            key.SetValue("DisplayVersion", version);
            key.SetValue("DisplayIcon", exe);
            key.SetValue("InstallLocation", options.Folder);
            key.SetValue("UninstallString", $"\"{exe}\" --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", (int)(new FileInfo(exe).Length / 1024), RegistryValueKind.DWord);
        }
        using (var run = Registry.CurrentUser.CreateSubKey(places.RegistryPrefix + RunKey))
        {
            if (options.StartWithWindows) run.SetValue(RunValue, $"\"{exe}\" --background");
            else run.DeleteValue(RunValue, throwOnMissingValue: false);
        }
        return exe;
    }

    /// <summary>"0.3.0" from the version resource of an exe; null when it has none.</summary>
    public static string? VersionOf(string exe) =>
        FileVersionInfo.GetVersionInfo(exe) is { FileVersion: not null } v ? $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}" : null;

    /// <summary>The versions kept in an installation, newest first.</summary>
    public static List<(string Version, string File)> KeptVersions(string folder)
    {
        var kept = Path.Combine(folder, VersionsFolder);
        if (!Directory.Exists(kept)) return [];
        return Directory.EnumerateFiles(kept, KeptPrefix + "*.exe")
            .Select(f => (Version: Path.GetFileNameWithoutExtension(f)[KeptPrefix.Length..], File: f))
            .Where(v => System.Version.TryParse(v.Version, out _))
            .OrderByDescending(v => System.Version.Parse(v.Version)).ToList();
    }

    /// <summary>
    /// Copies the installed exe to the versions folder before another version takes its place. The exe is its own Setup:
    /// under a name with "Setup" in it the copy installs that version again, also when it is double-clicked.
    /// </summary>
    /// <param name="inUse">The kept version being installed; never one of those deleted to make room.</param>
    private static void KeepVersion(string folder, string inUse)
    {
        var exe = Path.Combine(folder, ExeName);
        if (VersionOf(exe) is not { } version) return;
        Directory.CreateDirectory(Path.Combine(folder, VersionsFolder));
        File.Copy(exe, Path.Combine(folder, VersionsFolder, $"{KeptPrefix}{version}.exe"), overwrite: true);
        foreach (var (_, file) in KeptVersions(folder).Skip(VersionsKept))
            if (!SamePath(file, inUse)) File.Delete(file);
    }

    /// <summary>
    /// Installs a kept version over the installed one: its own Setup closes the running app, takes its place and starts.
    /// The version left behind is kept first, because Setups before 0.3.0 do not keep what they replace.
    /// </summary>
    public static void SwitchTo(string file, string folder, InstallPlaces places)
    {
        KeepVersion(folder, inUse: file);
        var start = new ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() };
        foreach (var argument in SwitchArguments(folder, places)) start.ArgumentList.Add(argument);
        Process.Start(start)?.Dispose();
    }

    /// <summary>The shortcut and the start with Windows stay as they are. Version 0.1.0 makes a shortcut only when told to.</summary>
    public static List<string> SwitchArguments(string folder, InstallPlaces places)
    {
        var shortcut = File.Exists(Path.Combine(places.DesktopFolder, DisplayName + ".lnk"));
        var arguments = new List<string> { "--install", "--silent", "--dir", folder, shortcut ? "--desktop-shortcut" : "--no-desktop-shortcut" };
        if (StartsWithWindows(places)) arguments.Add("--start-with-windows");
        return arguments;
    }

    public static bool StartsWithWindows(InstallPlaces places)
    {
        using var run = Registry.CurrentUser.OpenSubKey(places.RegistryPrefix + RunKey);
        return run?.GetValue(RunValue) is not null;
    }

    /// <summary>Removes the shortcuts, the start at sign-in and the installed-apps entry. Files are not touched.</summary>
    public static void Unregister(InstallPlaces places)
    {
        File.Delete(Path.Combine(places.StartMenuFolder, DisplayName + ".lnk"));
        File.Delete(Path.Combine(places.DesktopFolder, DisplayName + ".lnk"));
        using (var run = Registry.CurrentUser.OpenSubKey(places.RegistryPrefix + RunKey, writable: true))
            run?.DeleteValue(RunValue, throwOnMissingValue: false);
        Registry.CurrentUser.DeleteSubKeyTree(places.RegistryPrefix + UninstallKey, throwOnMissingSubKey: false);
    }

    /// <summary>
    /// Moves an existing setup (data, the Claude Desktop copy, launchers) into the installed folder, so the installed
    /// app starts with every provider, key and profile in place. Same drive only: the move is instant and keeps one copy.
    /// </summary>
    /// <returns>The folders that were moved.</returns>
    public static List<string> MoveSetup(string fromFolder, string toFolder)
    {
        if (HasData(fromFolder) && HasData(toFolder))
            throw new InvalidOperationException("The install folder already has its own setup, so nothing was moved.");
        if (!string.Equals(Path.GetPathRoot(Path.GetFullPath(fromFolder)), Path.GetPathRoot(Path.GetFullPath(toFolder)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The existing setup is on another drive. Install to the same drive, or copy its data, app and launchers folders by hand.");

        Directory.CreateDirectory(toFolder);
        var moved = new List<string>();
        foreach (var name in SetupFolders)
        {
            var source = Path.Combine(fromFolder, name);
            if (!Directory.Exists(source)) continue;
            var target = Path.Combine(toFolder, name);
            try
            {
                if (Directory.Exists(target)) Directory.Delete(target); // an empty leftover; a folder with content throws and nothing is lost
                Directory.Move(source, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    $"Could not move the {name} folder: {ex.Message} Close Claude Desktop and ModelHop, then run Setup again." +
                    (moved.Count > 0 ? $" Already moved: {string.Join(", ", moved)}." : ""), ex);
            }
            moved.Add(name);
        }
        return moved;
    }

    /// <summary>
    /// After a setup moved, shortcuts in <paramref name="folders"/> whose target was inside the old folder and is gone
    /// from there are pointed at the same file in the new folder.
    /// </summary>
    /// <returns>How many shortcuts were changed.</returns>
    public static int RetargetShortcuts(string oldRoot, string newRoot, IEnumerable<string> folders)
    {
        if (Type.GetTypeFromProgID("WScript.Shell") is not { } type) return 0;
        dynamic shell = Activator.CreateInstance(type)!;
        var (from, to) = (oldRoot.TrimEnd('\\'), newRoot.TrimEnd('\\'));
        string Follow(string value) => value.Replace(from, to, StringComparison.OrdinalIgnoreCase);
        var changed = 0;
        foreach (var file in folders.Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f, "*.lnk")))
        {
            try
            {
                dynamic link = shell.CreateShortcut(file);
                string target = link.TargetPath;
                if (!target.StartsWith(from + "\\", StringComparison.OrdinalIgnoreCase) || File.Exists(target) || !File.Exists(Follow(target))) continue;
                link.TargetPath = Follow(target);
                link.Arguments = Follow((string)link.Arguments);
                link.WorkingDirectory = Follow((string)link.WorkingDirectory);
                link.IconLocation = Follow((string)link.IconLocation);
                link.Save();
                changed++;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or IOException)
            {
                // a shortcut that cannot be read or written stays as it is
            }
        }
        return changed;
    }

    /// <summary>
    /// Arguments for cmd.exe that remove the installed files once this process has exited. Only names Setup and the app
    /// create are removed; the folder itself goes only when nothing else is left in it.
    /// </summary>
    public static string RemovalCommand(string folder, bool deleteData)
    {
        // shortcut: a fixed wait of about 3 s for this exe to exit; wait on the process id if leftovers are ever reported.
        var steps = new List<string> { "ping -n 4 127.0.0.1 >nul", $"del /f /q \"{Path.Combine(folder, ExeName)}\"" };
        foreach (var name in SetupFolders.Where(n => deleteData || n != "data"))
            steps.Add($"rmdir /s /q \"{Path.Combine(folder, name)}\"");
        steps.Add($"rmdir \"{folder}\"");
        return "/d /s /c \"" + string.Join(" & ", steps) + "\"";
    }

    private static void Shortcut(string file, string exe, string workingFolder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var type = Type.GetTypeFromProgID("WScript.Shell")
                   ?? throw new InvalidOperationException("Windows Script Host is not available, so shortcuts cannot be created.");
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic link = shell.CreateShortcut(file);
        link.TargetPath = exe;
        link.WorkingDirectory = workingFolder;
        link.IconLocation = exe + ",0";
        link.Description = "Claude Desktop and Claude Code with switchable providers";
        link.Save();
    }
}
