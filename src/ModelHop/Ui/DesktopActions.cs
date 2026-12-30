using ModelHop.Core;

namespace ModelHop.Ui;

/// <summary>One launch and one update behaviour for the home page, the profiles page and the tray.</summary>
internal static class DesktopActions
{
    private static Version? _declined; // the update the person chose to start without, asked once per run

    /// <returns>A short status text, or null when the person cancelled.</returns>
    public static string? Launch(AppCore core, DesktopProfile profile, IWin32Window? owner)
    {
        if (core.Desktop.IsRunning(profile))
        {
            var answer = MessageBox.Show(owner,
                $"\"{profile.Name}\" is already open.\n\n" +
                "Yes = close it and start again (loads the latest settings)\n" +
                "No = just bring the open window to the front",
                "ModelHop", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel) return null;
            if (answer == DialogResult.Yes)
            {
                core.Desktop.Stop(profile);
                if (core.Desktop.IsRunning(profile))
                    throw new InvalidOperationException($"\"{profile.Name}\" did not close. Close its window and try again.");
            }
        }
        else if (!OfferUpdate(core, owner)) return null;
        try { core.ApplyPlugins(); } catch { /* an unreadable settings file must not block the launch */ }
        core.Desktop.Launch(profile);
        core.Log.Info("desktop", $"Started the \"{profile.Name}\" profile.");
        return $"{profile.Name} started.";
    }

    /// <summary>Before a start: claude.ai turns old versions away, so offer the newer installed one. False = cancelled.</summary>
    private static bool OfferUpdate(AppCore core, IWin32Window? owner)
    {
        if (core.DesktopUpdate() is not { } newer || newer.Version.Equals(_declined)) return true;
        var current = ClaudeInstallation.PortableVersion(core.Paths);
        if (current is null) return Update(core, owner); // nothing to start yet: copying is the only way forward
        var others = ClaudeInstallation.IsPortableAppRunning(core.Paths);
        var answer = MessageBox.Show(owner,
            $"Claude Desktop {newer.Version} is installed on this PC; this portable copy is still {current}.\n" +
            "claude.ai can refuse a version that is out of date.\n\n" +
            "Yes = update first, then start" + (others ? " (closes the other open profiles)" : "") + "\n" +
            "No = start the current version",
            "ModelHop", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (answer == DialogResult.Cancel) return false;
        if (answer == DialogResult.No) _declined = newer.Version;
        else Copy(core, owner, others);
        return true;
    }

    /// <summary>
    /// Brings the portable copy up to the Claude Desktop installed on this PC, after asking. Open windows of the
    /// portable copy are closed first. False when the person said no or nothing is installed.
    /// </summary>
    public static bool Update(AppCore core, IWin32Window? owner)
    {
        var installed = ClaudeInstallation.FindInstalled();
        if (installed is null)
        {
            Ui.Error(owner, "Claude Desktop is not installed on this PC, so there is nothing to copy.\n\n" +
                            "Install it from claude.ai/download and try again. It keeps itself up to date; this copy follows it.");
            return false;
        }
        var current = ClaudeInstallation.PortableVersion(core.Paths);
        var running = ClaudeInstallation.IsPortableAppRunning(core.Paths);
        var question = current is null ? $"Copy Claude Desktop {installed.Version} into the ModelHop folder?"
            : ClaudeInstallation.IsNewer(installed.Version, current)
                ? $"Update the portable Claude Desktop from {current} to {installed.Version}?\n\nThe current copy is kept in app.prev, so you can roll back."
                : $"Copy Claude Desktop {installed.Version} again?\n\nThe current copy is kept in app.prev.";
        if (running) question += "\n\nIts open windows are closed first. Sign-ins and chats are kept.";
        if (!Ui.Confirm(owner, question)) return false;
        Copy(core, owner, running);
        return true;
    }

    private static void Copy(AppCore core, IWin32Window? owner, bool closeRunning) =>
        ProgressDialog.Run(owner, "Updating Claude Desktop", progress => core.UpdateDesktopAsync(progress, closeRunning));
}
