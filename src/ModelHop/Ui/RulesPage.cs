using ModelHop.Core;

namespace ModelHop.Ui;

/// <summary>Rules: standing instructions ModelHop keeps in CLAUDE.md for every Claude Code session.</summary>
internal sealed class RulesPage : UserControl, IPage
{
    private readonly AppCore _core;
    private readonly PageHost _host;
    private readonly TextBox _text = new()
    {
        Multiline = true,
        AcceptsReturn = true,
        AcceptsTab = true,
        WordWrap = true,
        ScrollBars = ScrollBars.Vertical,
        Height = 280,
        Width = 600,
        Font = Theme.Mono,
        BorderStyle = BorderStyle.FixedSingle,
        BackColor = Theme.SurfaceAlt,
        ForeColor = Theme.Text,
        Margin = new Padding(0, 4, 0, 8),
    };
    private readonly Badge _state = new();
    private readonly Label _count = Kit.Muted("");
    private readonly Label _status = Kit.Label("");
    private readonly ToggleSwitch _profiles = new("Code tab of every Claude Desktop profile");
    private readonly ToggleSwitch _user = new("Your own Claude Code folder");
    private readonly ToggleSwitch _chats = new("Claude Desktop chats in 3P profiles");
    private readonly FlowLayoutPanel _files = Kit.Stack();
    private readonly ToggleSwitch _sharePlugins = new("Use the plugins of your own Claude Code everywhere");
    private readonly Badge _pluginState = new();
    private readonly Label _pluginList = Kit.Muted("");
    private readonly Label _pluginStatus = Kit.Label("");
    private readonly List<Label> _hints = new();
    private string _saved = "";
    private bool _loading;

    public RulesPage(AppCore core)
    {
        _core = core;
        Dock = DockStyle.Fill;
        _host = Kit.Page(this, "Rules & plugins", "Standing instructions and plugins for every Claude Code session on this PC.");

        _status.Visible = false;
        _host.Controls.Add(new Card("Rules", "Markdown. Claude reads them at the start of every session; keep each rule short and concrete.", _state)
            .Add(_text,
                Kit.Row(
                    Kit.Button("Save", (_, _) => Save(), ButtonKind.Primary, Theme.GlyphSave),
                    Kit.Button("Use English-code template", (_, _) => UseTemplate(), ButtonKind.Secondary, Theme.GlyphSparkle),
                    Kit.Button("Clear", (_, _) => { _text.Clear(); _text.Focus(); }, ButtonKind.Ghost, Theme.GlyphDelete)),
                _count,
                _status));

        _host.Controls.Add(new Card("Applies to", "Claude Code sessions started by ModelHop always get the rules.").Add(
            _profiles, Hint("Official and 3P profiles. Each one has its own CLAUDE.md."),
            _user, Hint($"{AppCore.UserClaudeFolder}: plain claude with your own login and the installed Claude app. " +
                        "This folder is outside the portable folder."),
            _chats, Hint($"Sent as Desktop's organization instructions (first {ClaudeRules.DesktopChatLimit:N0} characters). " +
                         "Restart open Desktop windows to apply.")));

        _host.Controls.Add(new Card("Files", "Where the rules are written",
                Kit.Button("Write again", (_, _) => Apply(removeFromOthers: true), ButtonKind.Ghost, Theme.GlyphRefresh))
            .Add(_files,
                Hint("Only the block between the ModelHop markers changes; anything else in these files stays. " +
                     "New sessions use the rules right away, open sessions after a restart.", indent: false)));

        _pluginStatus.Visible = false;
        _hints.Add(_pluginList);
        _hints.Add(_pluginStatus);
        _host.Controls.Add(new Card("Plugins", "Skills, commands, agents and MCP servers that Claude Code loads", _pluginState).Add(
            _sharePlugins,
            Hint("Install or remove a plugin once in your own Claude Code (/plugin). ModelHop sessions and the Code tab of every " +
                 $"Desktop profile load the same set from {AppCore.UserPluginsFolder}; nothing is copied."),
            _pluginList,
            Kit.Row(Kit.Button("Sync now", (_, _) => SyncPlugins(), ButtonKind.Ghost, Theme.GlyphRefresh)),
            _pluginStatus));

        _sharePlugins.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _core.Store.Update(c => c.Plugins.ShareUserPlugins = _sharePlugins.Checked);
            SyncPlugins();
        };
        _text.TextChanged += (_, _) => UpdateState();
        _profiles.CheckedChanged += (_, _) => Toggle(c => c.Rules.DesktopProfiles = _profiles.Checked);
        _user.CheckedChanged += (_, _) => Toggle(c => c.Rules.UserFolder = _user.Checked);
        _chats.CheckedChanged += (_, _) => Toggle(c => c.Rules.DesktopChats = _chats.Checked);
        _host.Resize += (_, _) => Fit();
        Fit();
    }

    public void RefreshView()
    {
        var rules = _core.Store.Config.Rules;
        _loading = true;
        try
        {
            if (!Dirty && !_text.ContainsFocus) _text.Text = ToEditor(rules.Text);
            _saved = rules.Text;
            _profiles.Checked = rules.DesktopProfiles;
            _user.Checked = rules.UserFolder;
            _chats.Checked = rules.DesktopChats;
            _sharePlugins.Checked = _core.Store.Config.Plugins.ShareUserPlugins;
        }
        finally { _loading = false; }
        UpdateState();
        RefreshFiles();
        RefreshPlugins();
    }

    private void SyncPlugins()
    {
        List<string> problems;
        try { problems = _core.ApplyPlugins(); }
        catch (Exception ex) { problems = new List<string> { ex.Message }; }
        _pluginStatus.Text = problems.Count > 0 ? string.Join(Environment.NewLine, problems)
            : _core.Store.Config.Plugins.ShareUserPlugins ? "Synced. New Claude Code sessions load these plugins."
            : "Off. Each profile uses only its own plugins again.";
        _pluginStatus.ForeColor = problems.Count > 0 ? Theme.Danger : Theme.Success;
        _pluginStatus.Visible = true;
        RefreshPlugins();
    }

    private void RefreshPlugins()
    {
        var on = _core.Store.Config.Plugins.ShareUserPlugins;
        List<string> names;
        try { names = AppCore.UserPlugins(); }
        catch { names = new List<string>(); }
        _pluginState.Text = on ? "Shared" : "Off";
        _pluginState.Tone = on ? Tone.Success : Tone.Neutral;
        _pluginList.Text = names.Count == 0
            ? "No plugins are turned on in your own Claude Code yet."
            : $"{names.Count} in your own Claude Code: {string.Join(", ", names.Select(n => n.Split('@')[0]))}";
    }

    private bool Dirty => Clean(_text.Text) != Clean(_saved);

    private static string Clean(string? text) => (text ?? "").Replace("\r\n", "\n").Trim();

    private static string ToEditor(string text) => Clean(text).Replace("\n", "\r\n");

    private Label Hint(string text, bool indent = true)
    {
        var label = Kit.Muted(text, 560);
        label.Margin = new Padding(indent ? 50 : 0, 0, 0, 10);
        _hints.Add(label);
        return label;
    }

    /// <summary>Editor and hints follow the page width.</summary>
    private void Fit()
    {
        var inner = Math.Min(_host.ContentWidth, 1100) - 40; // card padding
        _text.Width = Math.Max(300, inner);
        foreach (var hint in _hints) hint.MaximumSize = new Size(Math.Max(240, inner - hint.Margin.Left), 0);
        _status.MaximumSize = new Size(Math.Max(240, inner), 0);
        _count.MaximumSize = new Size(Math.Max(240, inner), 0);
        foreach (Control row in _files.Controls)
            foreach (Control c in row.Controls)
                if (c is Label { Font.Size: < 9.5f } path) path.MaximumSize = new Size(Math.Max(240, inner), 0);
    }

    private void UpdateState()
    {
        var chars = Clean(_text.Text).Length;
        if (Dirty) { _state.Text = "Unsaved"; _state.Tone = Tone.Warning; }
        else if (Clean(_saved).Length == 0) { _state.Text = "Off"; _state.Tone = Tone.Neutral; }
        else { _state.Text = "Active"; _state.Tone = Tone.Success; }
        _count.Text = chars == 0
            ? "No rules yet. Write your own or start from the template."
            : $"{chars:N0} characters" + (chars > ClaudeRules.DesktopChatLimit && _core.Store.Config.Rules.DesktopChats
                ? $" · Desktop chats get the first {ClaudeRules.DesktopChatLimit:N0}"
                : "");
    }

    private void UseTemplate()
    {
        var current = Clean(_text.Text);
        if (current.Contains(Clean(ClaudeRules.EnglishCodeTemplate))) return;
        _text.Text = ToEditor(current.Length == 0 ? ClaudeRules.EnglishCodeTemplate : current + "\n\n" + ClaudeRules.EnglishCodeTemplate);
        _text.Focus();
        _text.SelectionStart = _text.TextLength;
    }

    private void Save()
    {
        var text = Clean(_text.Text);
        _core.Store.Update(c => c.Rules.Text = text);
        _saved = text;
        Apply(removeFromOthers: false, saved: true);
    }

    private void Toggle(Action<AppConfig> change)
    {
        if (_loading) return;
        _core.Store.Update(change);
        Apply(removeFromOthers: true);
    }

    private void Apply(bool removeFromOthers, bool saved = false)
    {
        List<string> problems;
        Cursor = Cursors.WaitCursor;
        try { problems = _core.ApplyRules(updateDesktopProfiles: true, removeFromOthers: removeFromOthers); }
        catch (Exception ex) { problems = new List<string> { ex.Message }; }
        finally { Cursor = Cursors.Default; }

        var count = _core.RulesTargets().Count;
        var empty = Clean(_core.Store.Config.Rules.Text).Length == 0;
        _status.Text = problems.Count > 0 ? string.Join(Environment.NewLine, problems)
            : empty ? "No rules. ModelHop's block was removed from every file."
            : $"{(saved ? "Saved and written" : "Written")} to {count} {(count == 1 ? "file" : "files")}.";
        _status.ForeColor = problems.Count > 0 ? Theme.Danger : Theme.Success;
        _status.Visible = true;
        UpdateState();
        RefreshFiles();
    }

    private void RefreshFiles()
    {
        var text = _core.Store.Config.Rules.Text;
        var empty = Clean(text).Length == 0;
        var old = _files.Controls.Cast<Control>().ToList();
        _files.SuspendLayout();
        _files.Controls.Clear();
        foreach (var c in old) c.Dispose();
        foreach (var target in _core.RulesTargets())
        {
            bool current;
            string? error = null;
            try { current = ClaudeRules.IsUpToDate(target.Folder, text); }
            catch (Exception ex) { current = false; error = ex.Message; }
            var badge = empty
                ? new Badge(current ? "No rules" : "Old rules left", current ? Tone.Neutral : Tone.Warning)
                : new Badge(current ? "Up to date" : "Not written", current ? Tone.Success : Tone.Warning);
            badge.Margin = new Padding(10, 1, 0, 0);
            var title = Kit.Strong(target.Label);
            title.Margin = new Padding(0, 2, 0, 0);
            var path = Kit.Muted(error ?? target.FilePath, 560);
            path.Margin = new Padding(0, 0, 0, 12);
            _files.Controls.Add(Kit.Stack(Kit.Row(title, badge), path));
        }
        _files.ResumeLayout(true);
        Fit();
    }
}
