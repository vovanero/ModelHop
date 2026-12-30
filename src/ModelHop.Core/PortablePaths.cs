using System.Security.Cryptography;
using System.Text;

namespace ModelHop.Core;

/// <summary>
/// Every path the app touches, derived from one portable root folder:
///   root\ModelHop.exe, root\app\Claude.exe, root\data\..., root\launchers\...
/// </summary>
public sealed class PortablePaths
{
    public PortablePaths(string root)
    {
        Root = Path.GetFullPath(root.TrimEnd('\\', '/'));
    }

    public string Root { get; }

    public string AppDir => Path.Combine(Root, "app");
    public string ClaudeExe => Path.Combine(AppDir, "Claude.exe");
    public string DataDir => Path.Combine(Root, "data");
    public string StateDir => Path.Combine(DataDir, "modelhop");
    public string ConfigFile => Path.Combine(StateDir, "config.json");
    public string VaultFile => Path.Combine(StateDir, "vault.json");
    public string VaultRememberFile => Path.Combine(StateDir, "vault.remember.json");
    public string LocalTokenFile => Path.Combine(StateDir, "local-token.txt");
    public string ClaudeExePointerFile => Path.Combine(StateDir, "claude-exe.txt");
    public string UsageFile => Path.Combine(StateDir, "usage.json");
    public string LogsDir => Path.Combine(StateDir, "logs");
    public string BackupsDir => Path.Combine(StateDir, "backups");
    public string ProfilesDir => Path.Combine(DataDir, "profiles");
    public string CliConfigDir => Path.Combine(DataDir, "cli");
    public string LaunchersDir => Path.Combine(Root, "launchers");

    public bool HasClaudeApp => File.Exists(ClaudeExe);

    /// <summary>Short stable id for this root, used for mutex and pipe names.</summary>
    public string InstanceKey
    {
        get
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Root.ToLowerInvariant()));
            return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
        }
    }

    public string Resolve(string path) =>
        Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(Root, path));

    public string MakeRelative(string path)
    {
        var full = Path.GetFullPath(path);
        var rel = Path.GetRelativePath(Root, full);
        return rel.StartsWith("..", StringComparison.Ordinal) ? full : rel;
    }

    public void EnsureBaseFolders()
    {
        Directory.CreateDirectory(StateDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(BackupsDir);
        Directory.CreateDirectory(ProfilesDir);
        Directory.CreateDirectory(LaunchersDir);
    }

    /// <summary>--root &lt;dir&gt; / --root=&lt;dir&gt;, then MODELHOP_ROOT, then the exe folder.</summary>
    public static PortablePaths Detect(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.StartsWith("--root=", StringComparison.OrdinalIgnoreCase))
                return new PortablePaths(a["--root=".Length..].Trim('"'));
            if (a.Equals("--root", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
                return new PortablePaths(args[i + 1].Trim('"'));
        }

        var env = Environment.GetEnvironmentVariable("MODELHOP_ROOT");
        if (!string.IsNullOrWhiteSpace(env))
            return new PortablePaths(env);

        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        return new PortablePaths(exeDir);
    }
}
