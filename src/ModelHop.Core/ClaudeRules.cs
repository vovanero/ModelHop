namespace ModelHop.Core;

/// <summary>
/// Keeps ModelHop's rules in a marked block inside CLAUDE.md files. Claude Code loads &lt;config folder&gt;\CLAUDE.md
/// in every session as the user's global instructions for all projects (verified in Claude Code 2.1.330:
/// User memory = &lt;config dir&gt;\CLAUDE.md). Text outside the block is never changed.
/// </summary>
public static class ClaudeRules
{
    public const string FileName = "CLAUDE.md";
    public const string StartMarker = "<!-- modelhop:rules:start -->";
    public const string EndMarker = "<!-- modelhop:rules:end -->";
    private const string Notice = "<!-- Managed by ModelHop (Rules page). Changes inside this block are replaced. -->";

    /// <summary>Claude Desktop accepts at most this many characters of organization instructions.</summary>
    public const int DesktopChatLimit = 3000;

    public const string EnglishCodeTemplate =
        "# Code language\n" +
        "- Everything you write into files is in English, whatever language we talk in.\n" +
        "- English only: identifiers (variables, functions, classes, files, folders), comments, UI text, log and error messages, " +
        "commit messages, branch names, docs, test names and sample data.\n" +
        "- Write like a native English-speaking developer: no Turkish words, no Turkish-specific letters and no names built " +
        "from Turkish words. Translate features I describe in Turkish.\n" +
        "- Sample data uses neutral English names and formats (e.g. \"Alice\", \"Example Corp\").\n" +
        "- Do not put absolute paths from this machine into project files.\n" +
        "- If a project already uses Turkish names, ask me before renaming anything.";

    /// <summary>
    /// New file content with the rules block replaced, appended or removed. Returns <paramref name="existing"/> unchanged
    /// when there is nothing to do, and "" when nothing is left (the file can be deleted).
    /// </summary>
    public static string Merge(string? existing, string? rules)
    {
        var text = existing ?? "";
        var nl = text.Contains("\r\n") || !text.Contains('\n') ? "\r\n" : "\n";
        var body = Normalize(rules, nl);

        var start = text.IndexOf(StartMarker, StringComparison.Ordinal);
        var end = start < 0 ? -1 : text.IndexOf(EndMarker, start, StringComparison.Ordinal);
        if (start >= 0 && end < 0)
        {
            text = text.Remove(start, StartMarker.Length); // broken block: drop the stray marker only
            start = -1;
        }
        if (start < 0 && body.Length == 0) return existing ?? "";

        string before, after;
        if (start >= 0)
        {
            before = text[..start].TrimEnd();
            after = text[(end + EndMarker.Length)..].Trim('\r', '\n');
        }
        else
        {
            before = text.TrimEnd();
            after = "";
        }
        var block = body.Length == 0 ? "" : StartMarker + nl + Notice + nl + body + nl + EndMarker;
        var parts = new[] { before, block, after.TrimEnd() }.Where(s => s.Length > 0).ToArray();
        return parts.Length == 0 ? "" : string.Join(nl + nl, parts) + nl;
    }

    /// <summary>The rules currently stored in the block, or null when the content has no block.</summary>
    public static string? ReadBlock(string? content)
    {
        if (content is null) return null;
        var start = content.IndexOf(StartMarker, StringComparison.Ordinal);
        var end = start < 0 ? -1 : content.IndexOf(EndMarker, start, StringComparison.Ordinal);
        if (start < 0 || end < 0) return null;
        var inner = content[(start + StartMarker.Length)..end].Replace(Notice, "");
        return Normalize(inner, "\n");
    }

    /// <summary>Writes the block into &lt;folder&gt;\CLAUDE.md, or removes it when <paramref name="rules"/> is empty.</summary>
    /// <returns>True when the file changed.</returns>
    public static bool ApplyTo(string folder, string? rules)
    {
        var path = Path.Combine(folder, FileName);
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        var merged = Merge(existing, rules);
        if (merged == (existing ?? "")) return false;
        if (merged.Length == 0)
        {
            File.Delete(path);
            return true;
        }
        JsonUtil.WriteTextAtomic(path, merged);
        return true;
    }

    /// <summary>True when &lt;folder&gt;\CLAUDE.md already holds exactly these rules (or none, for empty rules).</summary>
    public static bool IsUpToDate(string folder, string? rules)
    {
        var path = Path.Combine(folder, FileName);
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        return Merge(existing, rules) == (existing ?? "");
    }

    /// <summary>Rules for Claude Desktop's organization instructions: trimmed to the limit at a line break.</summary>
    public static string? ForDesktopChat(string? rules)
    {
        var body = Normalize(rules, "\n");
        if (body.Length == 0) return null;
        if (body.Length <= DesktopChatLimit) return body;
        var cut = body[..DesktopChatLimit];
        var lastBreak = cut.LastIndexOf('\n');
        return (lastBreak > DesktopChatLimit / 2 ? cut[..lastBreak] : cut).TrimEnd();
    }

    private static string Normalize(string? rules, string nl) =>
        string.Join(nl, (rules ?? "").Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd())).Trim('\n', ' ', '\t');
}
