using ModelHop.Core;

namespace ModelHop.Ui;

/// <summary>Setup's single page: where to install, which shortcuts to create and whether to bring an existing setup.</summary>
internal sealed class InstallDialog : DialogBase
{
    private const string MoveLabel = "Bring my existing setup";
    private readonly TextBox _folder;
    private readonly ToggleSwitch _desktop = new("Desktop shortcut") { Checked = true };
    private readonly ToggleSwitch _startup = new("Start with Windows");
    private readonly ToggleSwitch _move = new(MoveLabel) { Checked = true };
    private readonly string? _existing;

    public InstallDialog(string folder, string? existingSetup, bool update, bool startWithWindows = false)
        : base("ModelHop Setup", update ? "Update" : "Install", update ? "Update ModelHop" : "Install ModelHop",
            "For your Windows account only. No administrator rights needed.", Theme.GlyphDownload)
    {
        _existing = existingSetup;
        _startup.Checked = startWithWindows;
        _folder = Kit.TextBox(folder, ContentWidth - 104);
        _folder.Margin = new Padding(0, 5, 8, 0);
        var row = Kit.Row(_folder, Kit.Button("Browse", (_, _) => Browse()));
        row.WrapContents = false;
        AddField("Install folder", row, "The app, your providers, keys and Desktop profiles are all kept in this folder.");
        Body.Controls.Add(_desktop);
        Body.Controls.Add(_startup);
        if (existingSetup is not null)
        {
            Body.Controls.Add(_move);
            AddHint($"Moves your providers, keys and Desktop profiles here from {existingSetup}, so the installed app starts with everything in place.");
        }
        ActiveControl = Ok;
    }

    public InstallOptions Options => new(_folder.Text.Trim(), _desktop.Checked, _startup.Checked);

    /// <summary>The existing setup to move into the install folder, when the person wants that.</summary>
    public string? MoveFrom =>
        _existing is not null && _move.Checked && !AppInstaller.SamePath(_existing, Options.Folder) ? _existing : null;

    protected override void OnOk()
    {
        var folder = Options.Folder;
        if (AppInstaller.CheckFolder(folder) is { } problem) { ShowError(problem, _folder); return; }
        if (MoveFrom is not null && AppInstaller.HasData(folder))
        {
            ShowError($"That folder already has its own setup. Turn off \"{MoveLabel}\" or choose another folder.", _folder);
            return;
        }
        Done();
    }

    private void Browse()
    {
        using var dialog = new FolderBrowserDialog { Description = "Choose where to install ModelHop", UseDescriptionForTitle = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        // An existing ModelHop folder is used as it is; anywhere else the app gets a folder of its own.
        var picked = dialog.SelectedPath;
        _folder.Text = File.Exists(Path.Combine(picked, AppInstaller.ExeName)) ? picked : Path.Combine(picked, "ModelHop");
    }
}
