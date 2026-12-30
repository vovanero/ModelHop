using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ModelHop.Core;

public sealed record InstalledClaude(string PackageFullName, Version Version, string RootFolder)
{
    public string AppFolder => Path.Combine(RootFolder, "app");
}

/// <summary>Finds the installed (MSIX) Claude Desktop and copies its files into the portable folder.</summary>
public static class ClaudeInstallation
{
    private const string PackagesKey =
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
    private const string PublisherSuffix = "__pzs8sxrjxfjjc";

    public static InstalledClaude? FindInstalled()
    {
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        var found = new List<InstalledClaude>();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PackagesKey);
            if (key is not null)
            {
                foreach (var name in key.GetSubKeyNames())
                {
                    // Claude_6.28899.6.0_x64__pzs8sxrjxfjjc
                    if (!name.StartsWith("Claude_", StringComparison.OrdinalIgnoreCase) ||
                        !name.EndsWith(PublisherSuffix, StringComparison.OrdinalIgnoreCase) ||
                        !name.Contains("_" + arch + "_", StringComparison.OrdinalIgnoreCase)) continue;
                    var parts = name.Split('_');
                    if (parts.Length < 2 || !Version.TryParse(parts[1], out var version)) continue;
                    using var sub = key.OpenSubKey(name);
                    var root = sub?.GetValue("PackageRootFolder") as string;
                    if (root is null || !File.Exists(Path.Combine(root, "app", "Claude.exe"))) continue;
                    found.Add(new InstalledClaude(name, version, root));
                }
            }
        }
        catch (Exception) { /* registry not readable: treat as not installed */ }
        return found.OrderByDescending(f => f.Version).FirstOrDefault();
    }

    /// <summary>Version of the portable copy (app\Claude.exe), e.g. 6.28899.6.</summary>
    public static Version? PortableVersion(PortablePaths paths)
    {
        if (!paths.HasClaudeApp) return null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(paths.ClaudeExe);
            var text = (info.ProductVersion ?? info.FileVersion ?? "").Split('+', ' ', '-')[0];
            return Version.TryParse(text, out var v) ? v : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Reads a profile's Desktop log for the updater's own verdict. Returns the time of the last
    /// "[updater] App is not installed, not enabling auto-updates" line, or null when the log has none
    /// (profile never started). <paramref name="otherUpdaterLine"/> is the last different [updater] line, if any.
    /// </summary>
    public static DateTime? PortableUpdaterOffSince(string desktopDir, out string? otherUpdaterLine)
    {
        otherUpdaterLine = null;
        DateTime? verified = null;
        foreach (var name in new[] { "main1.log", "main.log" })
        {
            var file = Path.Combine(desktopDir, "logs", name);
            if (!File.Exists(file)) continue;
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                while (reader.ReadLine() is { } line)
                {
                    if (!line.Contains("[updater]", StringComparison.Ordinal)) continue;
                    if (line.Contains("App is not installed, not enabling auto-updates", StringComparison.Ordinal))
                        verified = line.Length >= 19 && DateTime.TryParse(line[..19], out var t) ? t : DateTime.MinValue;
                    else
                        otherUpdaterLine = line.Length > 160 ? line[..160] : line;
                }
            }
            catch (IOException) { /* log busy: try the other file */ }
        }
        return verified;
    }

    /// <summary>True when <paramref name="a"/> is newer; missing parts count as 0 (6.28899.6 == 6.28899.6.0).</summary>
    public static bool IsNewer(Version a, Version? b)
    {
        if (b is null) return true;
        static Version Full(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
        return Full(a) > Full(b);
    }

    public static bool IsPortableAppRunning(PortablePaths paths) => PortableProcessIds(paths).Count > 0;

    /// <summary>Processes started from the portable app folder (the installed Claude and Claude Code run from elsewhere).</summary>
    private static List<int> PortableProcessIds(PortablePaths paths)
    {
        var ids = new List<int>();
        foreach (var p in Process.GetProcessesByName("claude"))
        {
            try
            {
                if (p.MainModule?.FileName is { } file && file.StartsWith(paths.AppDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    ids.Add(p.Id);
            }
            catch { /* access denied or already gone: not ours */ }
            finally { p.Dispose(); }
        }
        return ids;
    }

    /// <summary>
    /// Ends every window and helper process of the portable copy, so its files can be replaced. Returns false when
    /// something is still running after <paramref name="waitMs"/>.
    /// </summary>
    public static bool StopPortableApp(PortablePaths paths, int waitMs = 10000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(waitMs);
        while (true)
        {
            var ids = PortableProcessIds(paths);
            if (ids.Count == 0) return true;
            if (DateTime.UtcNow > until) return false;
            foreach (var id in ids)
            {
                try { using var p = Process.GetProcessById(id); p.Kill(); }
                catch { /* ended on its own with its parent */ }
            }
            Thread.Sleep(300);
        }
    }

    /// <summary>
    /// Copy installed\app into root\app.new, then swap: app -> app.prev, app.new -> app.
    /// The previous copy stays in app.prev for rollback.
    /// </summary>
    public static async Task ImportAsync(InstalledClaude source, PortablePaths paths, IProgress<string>? progress,
        CancellationToken ct = default)
    {
        if (IsPortableAppRunning(paths))
            throw new InvalidOperationException("The portable Claude Desktop is running. Close it first.");

        var staging = Path.Combine(paths.Root, "app.new");
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);

        var files = Directory.GetFiles(source.AppFolder, "*", SearchOption.AllDirectories);
        long total = files.Sum(f => new FileInfo(f).Length), done = 0;
        await Task.Run(() =>
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(source.AppFolder, file);
                var dest = Path.Combine(staging, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: true);
                done += new FileInfo(file).Length;
                progress?.Report($"Copying… {done * 100 / Math.Max(1, total)}%  ({rel})");
            }
        }, ct);

        progress?.Report("Replacing the previous copy…");
        var previous = Path.Combine(paths.Root, "app.prev");
        await Task.Run(() =>
        {
            if (Directory.Exists(previous)) Directory.Delete(previous, recursive: true);
            for (var attempt = 1; Directory.Exists(paths.AppDir); attempt++)
            {
                try { Directory.Move(paths.AppDir, previous); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 10)
                {
                    Thread.Sleep(500); // a copy that was just closed lets go of its files a moment later
                }
            }
            Directory.Move(staging, paths.AppDir);
        }, ct);
        progress?.Report($"Done: version {source.Version} copied into app (previous version kept in app.prev).");
    }

    public static bool CanRollback(PortablePaths paths) => Directory.Exists(Path.Combine(paths.Root, "app.prev"));

    public static void Rollback(PortablePaths paths)
    {
        if (IsPortableAppRunning(paths))
            throw new InvalidOperationException("The portable Claude Desktop is running. Close it first.");
        var previous = Path.Combine(paths.Root, "app.prev");
        var swap = Path.Combine(paths.Root, "app.swap");
        if (!Directory.Exists(previous)) throw new InvalidOperationException("No previous version to roll back to.");
        if (Directory.Exists(swap)) Directory.Delete(swap, recursive: true);
        if (Directory.Exists(paths.AppDir)) Directory.Move(paths.AppDir, swap);
        Directory.Move(previous, paths.AppDir);
        if (Directory.Exists(swap)) Directory.Move(swap, previous);
    }

    /// <summary>Newest Claude Code engine a Desktop profile downloaded: &lt;desktopDir&gt;\claude-code\&lt;version&gt;\&lt;hash&gt;\claude.exe</summary>
    public static string? FindNewestEngine(IEnumerable<string> desktopDirs)
    {
        (Version Version, DateTime Time, string Path)? best = null;
        foreach (var dir in desktopDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var root = Path.Combine(dir, "claude-code");
            if (!Directory.Exists(root)) continue;
            foreach (var versionDir in Directory.GetDirectories(root))
            {
                if (!Version.TryParse(Path.GetFileName(versionDir), out var v)) continue;
                foreach (var exe in Directory.GetFiles(versionDir, "claude.exe", SearchOption.AllDirectories))
                {
                    var t = File.GetLastWriteTimeUtc(exe);
                    if (best is null || v > best.Value.Version || (v == best.Value.Version && t > best.Value.Time))
                        best = (v, t, exe);
                }
            }
        }
        return best?.Path;
    }
}
