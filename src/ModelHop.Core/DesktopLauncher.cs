using System.Diagnostics;
using ModelHop.Core.Gateway;

namespace ModelHop.Core;

/// <summary>Starts the portable Claude Desktop (root\app\Claude.exe) for a profile.</summary>
public sealed class DesktopLauncher
{
    /// <summary>Crash/analytics hosts seen in the Desktop bundle. Used only when the experimental switch is on.</summary>
    public const string TelemetryHostRules =
        "MAP *.ingest.sentry.io ~NOTFOUND, MAP *.ingest.us.sentry.io ~NOTFOUND, MAP *.ingest.de.sentry.io ~NOTFOUND, " +
        "MAP browser-intake-datadoghq.com ~NOTFOUND, MAP *.browser-intake-datadoghq.com ~NOTFOUND, " +
        "MAP browser-intake-us3-datadoghq.com ~NOTFOUND, MAP browser-intake-us5-datadoghq.com ~NOTFOUND, " +
        "MAP browser-intake-ap1-datadoghq.com ~NOTFOUND, MAP browser-intake-ap2-datadoghq.com ~NOTFOUND";

    private readonly PortablePaths _paths;
    private readonly ConfigStore _store;
    private readonly GatewayServer _gateway;

    public DesktopLauncher(PortablePaths paths, ConfigStore store, GatewayServer gateway)
    {
        _paths = paths;
        _store = store;
        _gateway = gateway;
    }

    public string DesktopDir(DesktopProfile p) => _paths.Resolve(p.DesktopDir);

    /// <summary>The real %LOCALAPPDATA%\Claude-3p (older builds linked it to a profile; only cleaned up now).</summary>
    public static string ThirdPartyLinkPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-3p");

    /// <summary>
    /// Private %LOCALAPPDATA% for a 3P profile: &lt;profile&gt;\localappdata. Claude Desktop reads its third-party
    /// configuration from %LOCALAPPDATA%\Claude-3p, so each 3P profile gets its own and several can run at once.
    /// </summary>
    public string PrivateLocalAppData(DesktopProfile p) =>
        Path.Combine(Path.GetDirectoryName(DesktopDir(p).TrimEnd('\\'))!, "localappdata");

    /// <summary>Makes &lt;profile&gt;\localappdata\Claude-3p a junction to the profile's desktop folder; returns the junction path.</summary>
    public string EnsurePrivateThirdPartyRoot(DesktopProfile p)
    {
        var target = DesktopDir(p);
        Directory.CreateDirectory(target);
        var lad = PrivateLocalAppData(p);
        Directory.CreateDirectory(lad);
        var link = Path.Combine(lad, "Claude-3p");
        EnsureJunction(link, target);
        CleanupLegacyGlobalLink();
        return link;
    }

    /// <summary>Removes a %LOCALAPPDATA%\Claude-3p junction an older ModelHop build created, when nothing uses it.</summary>
    private void CleanupLegacyGlobalLink()
    {
        try
        {
            var info = new DirectoryInfo(ThirdPartyLinkPath);
            if (!info.Exists || !info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            var target = info.LinkTarget is { } t ? Path.GetFullPath(t.StartsWith(@"\??\") ? t[4..] : t) : null;
            if (target is null || !target.StartsWith(_paths.Root, StringComparison.OrdinalIgnoreCase)) return;
            var lockFile = Path.Combine(target, "lockfile");
            if (File.Exists(lockFile))
            {
                try { using var _ = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { return; } // a Desktop still runs on it
            }
            Directory.Delete(ThirdPartyLinkPath); // the junction only
        }
        catch { /* best effort */ }
    }

    private static void EnsureJunction(string link, string target)
    {
        var info = new DirectoryInfo(link);
        if (info.Exists)
        {
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                var current = info.LinkTarget is { } t ? Path.GetFullPath(t.StartsWith(@"\??\") ? t[4..] : t) : null;
                if (current is not null && string.Equals(current.TrimEnd('\\'), target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    return;
                Directory.Delete(link); // stale link (folder moved): the junction only
            }
            else if (Directory.EnumerateFileSystemEntries(link).Any())
            {
                throw new InvalidOperationException($"{link} is a real folder with data; expected a link to {target}. Move it away and launch again.");
            }
            else
            {
                Directory.Delete(link);
            }
        }
        var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not run mklink.");
        var err = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10000);
        if (proc.ExitCode != 0 || !Directory.Exists(link))
            throw new InvalidOperationException($"Could not link {link} to {target}: {err.Trim()}");
    }

    /// <summary>True when an older build's %LOCALAPPDATA%\Claude-3p junction points at <paramref name="target"/>.</summary>
    private static bool GlobalLinkPointsTo(string target)
    {
        try
        {
            var info = new DirectoryInfo(ThirdPartyLinkPath);
            if (!info.Exists || !info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not { } t) return false;
            var current = Path.GetFullPath(t.StartsWith(@"\??\") ? t[4..] : t);
            return string.Equals(current.TrimEnd('\\'), target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public string ClaudeConfigDir(DesktopProfile p) => _paths.Resolve(p.ClaudeConfigDir);

    /// <summary>Electron keeps "lockfile" in the data folder open while the profile runs.</summary>
    public bool IsRunning(DesktopProfile p)
    {
        var lockFile = Path.Combine(DesktopDir(p), "lockfile");
        if (!File.Exists(lockFile)) return false;
        try
        {
            using var _ = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// Closes every Claude Desktop process of this profile (matched by its --user-data-dir), so the next launch
    /// re-reads the settings. Returns how many processes were stopped.
    /// </summary>
    public int Stop(DesktopProfile p, int waitMs = 8000)
    {
        var dir = DesktopDir(p).TrimEnd('\\').Replace("'", "''");
        var alt = p.Mode == DesktopMode.ThirdParty ? PrivateLocalAppData(p).TrimEnd('\\').Replace("'", "''") : dir;
        // A 3P window started by an older build runs on %LOCALAPPDATA%\Claude-3p (a junction to this profile).
        var legacy = p.Mode == DesktopMode.ThirdParty && GlobalLinkPointsTo(DesktopDir(p))
            ? "--user-data-dir=" + ThirdPartyLinkPath.TrimEnd('\\').Replace("'", "''")
            : dir;
        var script =
            "$n=0; Get-CimInstance Win32_Process -Filter \"Name='claude.exe'\" | " +
            $"Where-Object {{ $_.CommandLine -and $_.CommandLine.IndexOf('--user-data-dir', [StringComparison]::OrdinalIgnoreCase) -ge 0 -and ($_.CommandLine.IndexOf('{dir}', [StringComparison]::OrdinalIgnoreCase) -ge 0 -or $_.CommandLine.IndexOf('{alt}', [StringComparison]::OrdinalIgnoreCase) -ge 0 -or $_.CommandLine.IndexOf('{legacy}', [StringComparison]::OrdinalIgnoreCase) -ge 0) }} | " +
            "ForEach-Object { try { Stop-Process -Id $_.ProcessId -Force -ErrorAction Stop; $n++ } catch {} }; $n";
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not run PowerShell.");
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(15000);

        var until = DateTime.UtcNow.AddMilliseconds(waitMs);
        while (IsRunning(p) && DateTime.UtcNow < until) Thread.Sleep(200);
        return int.TryParse(output.Trim(), out var n) ? n : 0;
    }

    /// <summary>Writes the profile's settings (privacy env, 3P config) without starting Desktop.</summary>
    public void PrepareProfile(DesktopProfile profile)
    {
        var cfg = _store.Config;
        var desktopDir = DesktopDir(profile);
        var claudeDir = ClaudeConfigDir(profile);
        Directory.CreateDirectory(desktopDir);
        Directory.CreateDirectory(claudeDir);

        ClaudeSettingsFile.MergeEnv(Path.Combine(claudeDir, "settings.json"),
            ChildEnvironment.PrivacyVars(cfg.Privacy), ChildEnvironment.PrivacyVarNames, _paths.BackupsDir);
        if (cfg.Rules.DesktopProfiles)
        {
            try { ClaudeRules.ApplyTo(claudeDir, cfg.Rules.Text); }
            catch { /* a locked CLAUDE.md must not block the launch; the Rules page shows it */ }
        }

        if (profile.Mode == DesktopMode.ThirdParty)
        {
            var url = _gateway.RouteUrl(profile.RouteProviderId);
            var id = ThirdPartyConfigWriter.Write(desktopDir, profile.ThirdPartyConfigId, url, _store.LocalToken,
                cfg.Privacy, "ModelHop", _paths.BackupsDir,
                cfg.Rules.DesktopChats ? ClaudeRules.ForDesktopChat(cfg.Rules.Text) : null);
            if (id != profile.ThirdPartyConfigId)
                _store.Update(c => { var p = c.FindProfile(profile.Id); if (p is not null) p.ThirdPartyConfigId = id; });
        }
        else
        {
            ThirdPartyConfigWriter.EnsureOfficial(desktopDir, _paths.BackupsDir);
        }
    }

    public Process Launch(DesktopProfile profile)
    {
        if (!_paths.HasClaudeApp)
            throw new InvalidOperationException(
                $"Claude Desktop is not in this folder yet:\n{_paths.ClaudeExe}\n\n" +
                "Install Claude Desktop on this PC (claude.ai/download), then press the copy button under 'Claude Desktop app files' on the Home page. " +
                "Or copy the app folder from another ModelHop folder to this place.");
        if (profile.Mode == DesktopMode.ThirdParty && !_gateway.IsRunning)
            throw new InvalidOperationException("The gateway is not running and a 3P profile needs it. Start the gateway first.");

        PrepareProfile(profile);

        var cfg = _store.Config;
        var desktopDir = DesktopDir(profile);
        var userData = profile.Mode == DesktopMode.ThirdParty ? EnsurePrivateThirdPartyRoot(profile) : desktopDir;
        var psi = new ProcessStartInfo(_paths.ClaudeExe)
        {
            UseShellExecute = false,
            WorkingDirectory = _paths.AppDir,
        };
        psi.ArgumentList.Add("--user-data-dir=" + userData);
        if (cfg.Privacy.BlockDesktopTelemetryHosts)
            psi.ArgumentList.Add("--host-resolver-rules=" + TelemetryHostRules);

        ChildEnvironment.Clean(psi.Environment);
        psi.Environment["CLAUDE_CONFIG_DIR"] = ClaudeConfigDir(profile);
        if (profile.Mode == DesktopMode.ThirdParty)
            psi.Environment["LOCALAPPDATA"] = PrivateLocalAppData(profile); // Desktop finds Claude-3p here

        return Process.Start(psi) ?? throw new InvalidOperationException("Could not start Claude Desktop.");
    }
}
