using System.Globalization;
using ModelHop.Core;

namespace ModelHop.Ui;

/// <summary>
/// Privacy and updates: telemetry switches for Claude Code and Claude Desktop (saved as soon as they change),
/// the auto-update state of every portable profile (read from its own Desktop log) and the auto-update policy
/// of the installed (MSIX) app.
/// </summary>
internal sealed class PrivacyPage : UserControl, IPage
{
    /// <summary>Width inside a card until the card knows its real width.</summary>
    private const int DefaultWidth = 600;
    private const string InstalledTitle = "Installed Claude Desktop (MSIX)";
    private const string PolicyValue = @"HKCU\SOFTWARE\Policies\Claude\disableAutoUpdates";

    private readonly AppCore _core;
    private readonly PageHost _page;

    // ---- telemetry ----
    private readonly List<(ToggleSwitch Toggle, Func<PrivacySettings, bool> Read)> _bindings = new();
    private readonly Badge _remoteControl = new("Disables Remote Control", Tone.Warning) { TabStop = false };
    private readonly ToggleRow _nonessential;
    private readonly SaveNote _codeNote = new();
    private readonly SaveNote _desktopNote = new();
    private readonly HashSet<SaveNote> _pending = new();
    private readonly System.Windows.Forms.Timer _applyTimer = new() { Interval = 350 };
    private readonly ToolTip _tips = new() { AutoPopDelay = 15000, InitialDelay = 400 };

    // ---- updates ----
    private readonly Card _updates;
    private readonly FlowLayoutPanel _profileList = new()
    {
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Margin = Padding.Empty,
        Padding = Padding.Empty,
        BackColor = Theme.Surface,
    };
    private readonly List<StatusRow> _profileRows = new();
    private readonly StatusRow _installed;
    private readonly KitButton _policyOff;
    private readonly KitButton _policyOn;
    private readonly Label _policyResult = Note("", Theme.Muted);
    private readonly HRule _footerRule = new();
    private readonly Label _footer = Note(
        "New version? The installed Claude Desktop updates itself; press Update on the Home page to copy it here." + Environment.NewLine +
        "Desktop's Code tab may still download newer Claude Code engines.", Theme.Muted);
    private readonly Dictionary<string, (string Stamp, DateTime? Since, string? Other)> _logs = new(StringComparer.OrdinalIgnoreCase);
    private int _updatesWidth = DefaultWidth;
    private bool _loading;
    private bool _policyBusy;

    public PrivacyPage(AppCore core)
    {
        _core = core;
        Dock = DockStyle.Fill;
        _page = Kit.Page(this, "Privacy & updates", "Turn off telemetry and check the auto-update state of every profile.");
        foreach (var label in _page.Controls.OfType<Label>()) label.UseMnemonic = false; // show the "&" in the title

        // Claude Code: environment variables in every profile's settings.json, the .bat launchers and terminals.
        var code = new Card("Claude Code telemetry",
            "Applies to the Code tab in every profile, the .bat launchers and terminals.", _codeNote.Badge);
        AddToggle(code, _codeNote, "Turn off telemetry",
            "Usage statistics are not sent (DISABLE_TELEMETRY).",
            p => p.DisableTelemetry, (p, on) => p.DisableTelemetry = on);
        AddToggle(code, _codeNote, "Turn off error reports",
            "Crash and error details are not sent (DISABLE_ERROR_REPORTING).",
            p => p.DisableErrorReporting, (p, on) => p.DisableErrorReporting = on);
        AddToggle(code, _codeNote, "Turn off the feedback survey",
            "No session rating prompts (CLAUDE_CODE_DISABLE_FEEDBACK_SURVEY).",
            p => p.DisableFeedbackSurvey, (p, on) => p.DisableFeedbackSurvey = on);
        _nonessential = AddToggle(code, _codeNote, "Turn off all nonessential traffic",
            "Also turns off release notes (CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC).",
            p => p.DisableNonessentialTraffic, (p, on) => p.DisableNonessentialTraffic = on,
            _remoteControl, "Remote Control needs this traffic, so it stops working while this is on.");
        _nonessential.Margin = Padding.Empty;
        code.Add(_codeNote.Errors);
        FitOnResize(code, width => FitToggles(code, _codeNote, width));

        // Claude Desktop: the 3P configuration library, plus an experimental host block at launch.
        var desktop = new Card("Claude Desktop telemetry",
            "Analytics and crash reports sent by the Desktop app itself.", _desktopNote.Badge);
        AddToggle(desktop, _desktopNote, "Turn off telemetry in 3P profiles",
            "Sets disableEssentialTelemetry and disableNonessentialTelemetry.",
            p => p.ThirdPartyDesktopTelemetryOff, (p, on) => p.ThirdPartyDesktopTelemetryOff = on);
        var hosts = AddToggle(desktop, _desktopNote, "Block telemetry hosts",
            "Blocks Sentry and Datadog in every profile, official ones too. Browser network stack only.",
            p => p.BlockDesktopTelemetryHosts, (p, on) => p.BlockDesktopTelemetryHosts = on,
            new Badge("Experimental", Tone.Info) { TabStop = false },
            "Starts Desktop with --host-resolver-rules so these hosts do not resolve.");
        hosts.Margin = Padding.Empty;
        desktop.Add(_desktopNote.Errors);
        FitOnResize(desktop, width => FitToggles(desktop, _desktopNote, width));

        // Updates: one row per portable profile, then the installed app's policy.
        _policyOff = Kit.Button("Turn off auto-update", async (_, _) => await SetPolicyAsync(true), ButtonKind.Secondary, Theme.GlyphShield);
        _policyOn = Kit.Button("Turn on auto-update", async (_, _) => await SetPolicyAsync(false), ButtonKind.Secondary, Theme.GlyphShield);
        _tips.SetToolTip(_policyOff, $"Sets {PolicyValue} to 1. Windows asks for administrator rights.");
        _tips.SetToolTip(_policyOn, $"Removes {PolicyValue}. Windows asks for administrator rights.");
        _installed = new StatusRow(_policyOff, _policyOn);
        _policyResult.Visible = false;
        _updates = new Card("Updates", "Portable Claude Desktop never updates itself. Each profile's log confirms it.");
        _updates.Add(_profileList, _installed, _policyResult, _footerRule, _footer);
        FitOnResize(_updates, ArrangeUpdates);

        _page.Controls.Add(code);
        _page.Controls.Add(desktop);
        _page.Controls.Add(_updates);
        _applyTimer.Tick += (_, _) => ApplyPending();
    }

    public void RefreshView()
    {
        try
        {
            // Switches save the moment they change, so the stored value is always what they should show
            // (there is no half-edited state to protect, unlike a text box).
            _loading = true;
            var privacy = _core.Store.Config.Privacy;
            foreach (var (toggle, read) in _bindings)
            {
                var on = read(privacy);
                if (toggle.Checked != on) toggle.Checked = on;
            }
            UpdateRemoteControlBadge();
            _loading = false;

            RefreshProfiles();
            RefreshInstalledApp();
            ArrangeUpdates(_updatesWidth);
        }
        catch (Exception ex)
        {
            try { ShowPolicyResult("Could not refresh this page: " + ex.Message, Theme.Danger); }
            catch { /* RefreshView never throws */ }
        }
        finally
        {
            _loading = false;
        }
    }

    // ---------- telemetry ----------

    private ToggleRow AddToggle(Card card, SaveNote note, string text, string description,
        Func<PrivacySettings, bool> read, Action<PrivacySettings, bool> write, Badge? badge = null, string? tip = null)
    {
        var row = new ToggleRow(text, description, badge);
        row.Switch.CheckedChanged += (_, _) =>
        {
            if (!_loading) Save(row.Switch.Checked, write, note);
        };
        if (tip is not null) _tips.SetToolTip(row.Switch, tip);
        _bindings.Add((row.Switch, read));
        card.Add(row);
        return row;
    }

    private void Save(bool on, Action<PrivacySettings, bool> write, SaveNote note)
    {
        UpdateRemoteControlBadge();
        try
        {
            _core.Store.Update(c => write(c.Privacy, on));
        }
        catch (Exception ex)
        {
            note.ShowError("Could not save the setting: " + ex.Message);
            return;
        }
        _pending.Add(note);
        // Rewrite profiles and launchers once the switches stop changing, so the UI stays responsive.
        _applyTimer.Stop();
        _applyTimer.Start();
    }

    private void ApplyPending()
    {
        _applyTimer.Stop();
        var problems = RewriteFiles();
        foreach (var note in _pending) note.Show(problems);
        _pending.Clear();
    }

    /// <summary>Writes the privacy settings into every profile and every generated launcher.</summary>
    private List<string> RewriteFiles()
    {
        var problems = new List<string>();
        foreach (var profile in _core.Store.Config.Profiles.ToList())
        {
            try { _core.Desktop.PrepareProfile(profile); }
            catch (Exception ex) { problems.Add($"{profile.Name}: {ex.Message}"); }
        }
        try { problems.AddRange(_core.Cli.RefreshGeneratedFiles()); }
        catch (Exception ex) { problems.Add("Launchers: " + ex.Message); }
        return problems;
    }

    private void UpdateRemoteControlBadge() =>
        _remoteControl.Tone = _nonessential.Switch.Checked ? Tone.Warning : Tone.Neutral;

    private static void FitToggles(Card card, SaveNote note, int width)
    {
        card.Content.SuspendLayout();
        foreach (var row in card.Content.Controls.OfType<ToggleRow>()) row.Arrange(width);
        note.Errors.MaximumSize = new Size(width, 0);
        card.Content.ResumeLayout(true);
    }

    // ---------- updates ----------

    private void RefreshProfiles()
    {
        var profiles = _core.Store.Config.Profiles.ToList();
        SyncProfileRows(Math.Max(1, profiles.Count));
        if (profiles.Count == 0)
        {
            _profileRows[0].Set("No Desktop profiles yet", null, Tone.Neutral, "Add one on the Desktop profiles page.");
            return;
        }
        for (var i = 0; i < profiles.Count; i++) ShowProfile(_profileRows[i], profiles[i]);
    }

    /// <summary>Keeps one row (and the line under it) per profile.</summary>
    private void SyncProfileRows(int count)
    {
        if (_profileRows.Count == count) return;
        _profileList.SuspendLayout();
        while (_profileRows.Count < count)
        {
            var row = new StatusRow();
            _profileRows.Add(row);
            _profileList.Controls.Add(row);
            _profileList.Controls.Add(new HRule());
        }
        while (_profileRows.Count > count)
        {
            _profileRows.RemoveAt(_profileRows.Count - 1);
            for (var i = 0; i < 2; i++)
            {
                var last = _profileList.Controls[_profileList.Controls.Count - 1];
                _profileList.Controls.Remove(last);
                last.Dispose();
            }
        }
        _profileList.ResumeLayout(true);
    }

    private void ShowProfile(StatusRow row, DesktopProfile profile)
    {
        try
        {
            var (since, other) = ReadUpdaterLog(_core.Desktop.DesktopDir(profile));
            var logNote = other is null ? "" : Environment.NewLine + "Log: " + other;
            if (since is DateTime at)
                row.Set(profile.Name, "Auto-update off - verified", Tone.Success,
                    (at == DateTime.MinValue ? "Checked in its Desktop log" : $"Last start {When(at)}") + logNote);
            else if (other is not null)
                row.Set(profile.Name, "Not verified", Tone.Warning, "Its log does not confirm that auto-update is off." + logNote);
            else
                row.Set(profile.Name, "Not started yet", Tone.Neutral, "Checked in its log after the first start.");
        }
        catch (Exception ex)
        {
            row.Set(profile.Name, "Log not readable", Tone.Warning, ex.Message);
        }
    }

    /// <summary>
    /// <see cref="ClaudeInstallation.PortableUpdaterOffSince"/> reads whole log files, so the result is kept until a log
    /// in the profile's logs folder changes (this page refreshes on every config, gateway and account change).
    /// </summary>
    private (DateTime? Since, string? Other) ReadUpdaterLog(string desktopDir)
    {
        var stamp = LogStamp(desktopDir);
        if (stamp is not null && _logs.TryGetValue(desktopDir, out var cached) && cached.Stamp == stamp)
            return (cached.Since, cached.Other);
        var since = ClaudeInstallation.PortableUpdaterOffSince(desktopDir, out var other);
        if (stamp is not null) _logs[desktopDir] = (stamp, since, other);
        return (since, other);
    }

    /// <summary>Changes whenever a file in the profile's logs folder changes; null when the folder cannot be read.</summary>
    private static string? LogStamp(string desktopDir)
    {
        try
        {
            var dir = Path.Combine(desktopDir, "logs");
            if (!Directory.Exists(dir)) return "none";
            long newest = 0, bytes = 0;
            var count = 0;
            foreach (var path in Directory.EnumerateFiles(dir))
            {
                var file = new FileInfo(path); // queried per file: sizes stay current while Desktop writes
                newest = Math.Max(newest, file.LastWriteTimeUtc.Ticks);
                bytes += file.Length;
                count++;
            }
            return $"{count}:{bytes}:{newest}";
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string When(DateTime at)
    {
        var today = DateTime.Today;
        var day = at.Date == today ? "today"
            : at.Date == today.AddDays(-1) ? "yesterday"
            : at.ToString(at.Year == today.Year ? "d MMM" : "d MMM yyyy", CultureInfo.InvariantCulture);
        return day + " " + at.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    private void RefreshInstalledApp()
    {
        try
        {
            var state = AppCore.InstalledAutoUpdatesDisabled();
            var (badge, tone, detail) = state switch
            {
                true => ("Auto-update off", Tone.Success, "Turned off by Windows policy."),
                false => ("Auto-update on", Tone.Neutral, "Policy set to 0, so auto-update is allowed."),
                null => ("Auto-update on", Tone.Neutral, "No policy set."),
            };
            _installed.Set(InstalledTitle, badge, tone, detail + " Changing it asks for administrator rights.");
            if (!_policyBusy)
            {
                _policyOff.Enabled = state != true;
                _policyOn.Enabled = state is not null;
            }
        }
        catch (Exception ex)
        {
            _installed.Set(InstalledTitle, "Unknown", Tone.Warning, "Could not read the policy: " + ex.Message);
            if (!_policyBusy) _policyOff.Enabled = _policyOn.Enabled = true;
        }
    }

    private async Task SetPolicyAsync(bool disable)
    {
        if (_policyBusy) return;
        _policyBusy = true;
        _policyOff.Enabled = _policyOn.Enabled = false;
        ShowPolicyResult("Waiting for administrator approval…", Theme.Muted);
        var ok = false;
        try
        {
            // reg.exe runs elevated; waiting for the UAC prompt off the UI thread keeps the window responsive.
            ok = await Task.Run(() => AppCore.SetInstalledAutoUpdatesDisabled(disable));
        }
        catch (Exception)
        {
            ok = false;
        }
        finally
        {
            _policyBusy = false;
        }
        if (IsDisposed) return;
        ShowPolicyResult(ok ? "Policy updated." : "Could not write the policy (administrator rights declined?).",
            ok ? Theme.Success : Theme.Danger);
        RefreshView();
    }

    private void ShowPolicyResult(string text, Color color)
    {
        _policyResult.Text = text;
        _policyResult.ForeColor = color;
        _policyResult.Visible = true;
    }

    private void ArrangeUpdates(int width)
    {
        _updatesWidth = width;
        var content = _updates.Content;
        content.SuspendLayout();
        _profileList.SuspendLayout();
        foreach (Control c in _profileList.Controls)
        {
            if (c is StatusRow row) row.Arrange(width);
            else c.Width = width;
        }
        _profileList.ResumeLayout(true);
        _installed.Arrange(width);
        _policyResult.MaximumSize = new Size(width, 0);
        _footerRule.Width = width;
        _footer.MaximumSize = new Size(width, 0);
        content.ResumeLayout(true);
    }

    // ---------- page ----------

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) return;
        // Notes are about the change just made; do not show them again when the page comes back.
        _codeNote.HideSaved();
        _desktopNote.HideSaved();
        if (!_policyBusy) _policyResult.Visible = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_applyTimer.Enabled)
            {
                _applyTimer.Stop();
                try { RewriteFiles(); } catch { /* closing */ }
            }
            _applyTimer.Dispose();
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Calls <paramref name="fit"/> with the width inside the card now and whenever that width changes.</summary>
    private static void FitOnResize(Card card, Action<int> fit)
    {
        var last = -1;
        card.SizeChanged += (_, _) =>
        {
            var width = card.Width - card.Padding.Horizontal;
            if (width < 240 || width == last) return;
            last = width;
            fit(width);
        };
        fit(DefaultWidth);
    }

    /// <summary>Small wrapping text inside a card (hints, results, errors).</summary>
    private static Label Note(string text, Color color) => new()
    {
        Text = text,
        AutoSize = true,
        UseMnemonic = false,
        Font = Theme.Small,
        ForeColor = color,
        BackColor = Theme.Surface,
        MaximumSize = new Size(DefaultWidth, 0),
        Margin = new Padding(0, 2, 0, 2),
    };

    /// <summary>Fixed-size label placed by the row that owns it.</summary>
    private static Label RowLabel(Font font, Color color) => new()
    {
        AutoSize = false,
        UseMnemonic = false,
        Font = font,
        ForeColor = color,
        BackColor = Theme.Surface,
        Margin = Padding.Empty,
    };

    /// <summary>A switch (with an optional badge after its text) and a muted description under the text.</summary>
    private sealed class ToggleRow : Panel, IThemed
    {
        /// <summary>Where <see cref="ToggleSwitch"/> starts its text (after its 38 px track and a gap).</summary>
        private const int TextIndent = 50;
        private readonly Label _description;
        private readonly Badge? _badge;

        public ToggleRow(string text, string description, Badge? badge)
        {
            DoubleBuffered = true;
            BackColor = Theme.Surface;
            Margin = new Padding(0, 0, 0, 10);
            Switch = new ToggleSwitch(text) { Margin = Padding.Empty, AccessibleDescription = description };
            _description = RowLabel(Theme.Small, Theme.Muted);
            _description.Text = description;
            Controls.Add(Switch);
            if (badge is not null)
            {
                _badge = badge;
                badge.Margin = Padding.Empty;
                Controls.Add(badge);
            }
            Controls.Add(_description);
            Arrange(DefaultWidth);
        }

        public ToggleSwitch Switch { get; }

        public void Arrange(int width)
        {
            width = Math.Max(200, width);
            SuspendLayout();
            var size = Switch.GetPreferredSize(Size.Empty);
            Switch.Bounds = new Rectangle(0, 0, Math.Min(size.Width, width), size.Height);
            var y = size.Height;
            if (_badge is not null)
            {
                if (Switch.Right + 6 + _badge.Width <= width)
                {
                    _badge.Location = new Point(Switch.Right + 6, (size.Height - _badge.Height) / 2);
                }
                else
                {
                    _badge.Location = new Point(TextIndent, y);
                    y = _badge.Bottom + 2;
                }
            }
            var textWidth = Math.Max(80, width - TextIndent);
            var height = _description.GetPreferredSize(new Size(textWidth, 0)).Height + 1;
            _description.Bounds = new Rectangle(TextIndent, y, textWidth, height);
            Size = new Size(width, _description.Bottom);
            ResumeLayout(false);
        }
    }

    /// <summary>A name with a badge at the right edge, muted details under it and optional buttons below.</summary>
    private sealed class StatusRow : Panel, IThemed
    {
        private const int Gap = 12;
        private readonly Label _title = RowLabel(Theme.Body, Theme.Text);
        private readonly Label _detail = RowLabel(Theme.Small, Theme.Muted);
        private readonly Control[] _actions;
        private bool _hasBadge;
        private bool _hasDetail;

        public StatusRow(params Control[] actions)
        {
            DoubleBuffered = true;
            BackColor = Theme.Surface;
            Margin = Padding.Empty;
            _actions = actions;
            Badge.Margin = Padding.Empty;
            Badge.TabStop = false;
            Badge.Visible = false;
            _detail.Visible = false;
            Controls.Add(_title);
            Controls.Add(Badge);
            Controls.Add(_detail);
            foreach (var action in actions) Controls.Add(action);
            Arrange(DefaultWidth);
        }

        public Badge Badge { get; } = new();

        /// <param name="badge">null or empty hides the badge.</param>
        public void Set(string title, string? badge, Tone tone, string detail)
        {
            _title.Text = title;
            _hasBadge = !string.IsNullOrEmpty(badge);
            if (!string.IsNullOrEmpty(badge))
            {
                Badge.Text = badge;
                Badge.Tone = tone;
            }
            Badge.Visible = _hasBadge;
            _detail.Text = detail;
            _hasDetail = detail.Length > 0;
            _detail.Visible = _hasDetail;
        }

        public void Arrange(int width)
        {
            width = Math.Max(200, width);
            SuspendLayout();
            var titleWidth = Math.Max(80, width - (_hasBadge ? Badge.Width + Gap : 0));
            var titleHeight = _title.GetPreferredSize(new Size(titleWidth, 0)).Height + 1;
            var line = Math.Max(titleHeight, _hasBadge ? Badge.Height : 0);
            _title.Bounds = new Rectangle(0, (line - titleHeight) / 2, titleWidth, titleHeight);
            if (_hasBadge) Badge.Location = new Point(width - Badge.Width, (line - Badge.Height) / 2);
            var y = line;
            if (_hasDetail)
            {
                var height = _detail.GetPreferredSize(new Size(width, 0)).Height + 1;
                _detail.Bounds = new Rectangle(0, y + 2, width, height);
                y = _detail.Bottom;
            }
            if (_actions.Length > 0)
            {
                int x = 0, top = y + 8, rowHeight = 0;
                foreach (var action in _actions)
                {
                    var size = action.GetPreferredSize(Size.Empty);
                    if (x > 0 && x + size.Width > width)
                    {
                        x = 0;
                        top += rowHeight + 8;
                        rowHeight = 0;
                    }
                    action.Bounds = new Rectangle(x, top, size.Width, size.Height);
                    x += size.Width + 8;
                    rowHeight = Math.Max(rowHeight, size.Height);
                }
                y = top + rowHeight;
            }
            Size = new Size(width, y);
            ResumeLayout(false);
        }
    }

    /// <summary>"Saved" badge in a card header, plus a line listing files that could not be updated.</summary>
    private sealed class SaveNote
    {
        public SaveNote()
        {
            Errors.Visible = false;
            Errors.Margin = new Padding(0, 6, 0, 0);
        }

        public Badge Badge { get; } = new() { Visible = false, TabStop = false, Margin = new Padding(8, 1, 0, 0) };

        public Label Errors { get; } = Note("", Theme.Danger);

        public void Show(IReadOnlyList<string> problems)
        {
            if (problems.Count == 0)
            {
                Set("Saved, restart open windows to apply", Tone.Success, null);
                return;
            }
            var lines = problems.Take(5).ToList();
            if (problems.Count > lines.Count) lines.Add($"…and {problems.Count - lines.Count} more");
            Set("Saved, but some files were not updated", Tone.Danger, string.Join(Environment.NewLine, lines));
        }

        public void ShowError(string message) => Set("Not saved", Tone.Danger, message);

        /// <summary>Hides a plain "Saved" note; problems stay until the next save.</summary>
        public void HideSaved()
        {
            if (Badge.Tone == Tone.Success) Badge.Visible = false;
        }

        private void Set(string text, Tone tone, string? details)
        {
            Badge.Text = text;
            Badge.Tone = tone;
            Badge.Visible = true;
            Errors.Text = details ?? "";
            Errors.ForeColor = Theme.Danger;
            Errors.Visible = details is not null;
        }
    }

    /// <summary>1 px separator line (paints itself, so Theme.Style leaves its colour alone).</summary>
    private sealed class HRule : Control, IThemed
    {
        public HRule()
        {
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            BackColor = Theme.Border;
            Size = new Size(DefaultWidth, 1);
            Margin = new Padding(0, 10, 0, 10);
        }
    }
}
