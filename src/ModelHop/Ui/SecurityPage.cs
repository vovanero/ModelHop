using ModelHop.Core;

namespace ModelHop.Ui;

/// <summary>Settings: key vault, local gateway, appearance, notifications, logs and the installed version.</summary>
internal sealed class SecurityPage : UserControl, IPage
{
    // In a 1000 px window a card is about 620 px wide inside: 170 px labels + 420 px fields fit without clipping.
    private const int FieldWidth = 420;
    private const int HintWidth = 400;
    private const int TextWidth = 560;

    private const string PortHint = "Listens on 127.0.0.1 only and rejects browser requests.";
    private const string TokenHint = "Used by 3P profiles and gateway launchers instead of API keys.";
    private const string ThemeHint = "Applies the next time ModelHop starts.";

    private static readonly (string Text, ThemePreference Value)[] Themes =
    {
        ("System", ThemePreference.System),
        ("Light", ThemePreference.Light),
        ("Dark", ThemePreference.Dark),
    };

    private readonly AppCore _core;
    private readonly PageHost _page;

    // Key vault
    private readonly Badge _vaultBadge = new();
    private readonly Label _vaultHint = Kit.Muted("", TextWidth);

    // Gateway
    private readonly Badge _gatewayBadge = new();
    private readonly NumericUpDown _port = new()
    {
        Minimum = 1024, Maximum = 65535, Width = 110, Font = Theme.Body,
        BackColor = Theme.SurfaceAlt, ForeColor = Theme.Text, AccessibleName = "Gateway port",
    };
    private readonly KitButton _restart;
    private readonly Label _portHint = Kit.Muted(PortHint, HintWidth);
    private readonly ToggleSwitch _autoStart = new("Start the gateway with ModelHop");
    private readonly TokenBox _token = new();
    private readonly Label _tokenHint = Kit.Muted(TokenHint, HintWidth);

    // Appearance, notifications and logs
    private readonly ComboBox _theme = Kit.Combo(200);
    private readonly Label _themeHint = Kit.Muted(ThemeHint, HintWidth);
    private readonly ToggleSwitch _notify = new("Show notifications");
    private readonly ToggleSwitch _openWindow = new("Open this window when ModelHop starts");
    private readonly ToggleSwitch _keepLogs = new("Keep logs until I clear them");

    // Version
    private readonly Label _versionHint = Kit.Muted("", TextWidth);
    private readonly ComboBox _versions = Kit.Combo(140);
    private readonly FlowLayoutPanel _versionRow;

    // Result of the last action, shown next to it until the page is left or the state it describes changes.
    private (string Text, Tone Tone, bool Running)? _portMessage;
    private (string Text, Tone Tone)? _tokenMessage;
    private bool _loading;
    private bool _portEdited; // the port box holds a number that has not been applied yet
    private bool _busy;       // the gateway is restarting
    private string _busyText = "";

    public SecurityPage(AppCore core)
    {
        _core = core;
        Dock = DockStyle.Fill;
        _page = Kit.Page(this, "Settings", "Key vault, local gateway and app preferences");

        // ---- Key vault ----
        _vaultHint.Margin = Padding.Empty;
        _page.Controls.Add(new Card("Key vault", "API keys are encrypted with AES-256 and kept in the portable folder", _vaultBadge)
            .Add(_vaultHint));

        // ---- Gateway ----
        _restart = Kit.Button("Restart", async (_, _) => await ApplyPortAsync(), ButtonKind.Secondary, Theme.GlyphRefresh);
        _port.Margin = new Padding(0, 4 + Math.Max(0, (34 - _port.PreferredHeight) / 2), 8, 4); // centred on the 34 px buttons
        var gateway = OnSurface(Kit.Form(FieldWidth));
        Field(gateway, "Port", ButtonRow(FieldWidth, _port, _restart), _portHint);
        Field(gateway, "Auto-start", _autoStart);
        Field(gateway, "Local token", ButtonRow(FieldWidth, _token,
            Kit.Button("Copy", (_, _) => CopyToken(), ButtonKind.Secondary, Theme.GlyphCopy),
            Kit.Button("Regenerate…", (_, _) => RegenerateToken(), ButtonKind.Secondary, Theme.GlyphKey)), _tokenHint);
        _page.Controls.Add(new Card("Gateway", "Local endpoint for 3P Desktop profiles and Claude Code launchers", _gatewayBadge)
            .Add(gateway));

        // ---- Appearance ----
        foreach (var (text, _) in Themes) _theme.Items.Add(text);
        _theme.AccessibleName = "Theme";
        var appearance = OnSurface(Kit.Form(FieldWidth));
        Field(appearance, "Theme", _theme, _themeHint);
        _page.Controls.Add(new Card("Appearance").Add(appearance));

        // ---- Notifications ----
        _page.Controls.Add(new Card("Notifications").Add(
            _notify, ToggleHint(_notify, "Tray messages when you switch provider or a request fails."),
            _openWindow, ToggleHint(_openWindow, "Turn off to start quietly in the tray.")));

        // ---- Logs ----
        _page.Controls.Add(new Card("Logs").Add(
            _keepLogs, ToggleHint(_keepLogs, "Off: logs are deleted after 1 day. Usage totals stay either way.")));

        // ---- Version ----
        _versions.AccessibleName = "Kept versions";
        _versions.Margin = new Padding(0, 8, 8, 4);
        _versionRow = ButtonRow(TextWidth, _versions, Kit.Button("Switch to this version…", (_, _) => SwitchVersion(), ButtonKind.Secondary, Theme.GlyphRefresh));
        _page.Controls.Add(new Card("Version", $"ModelHop {typeof(AppCore).Assembly.GetName().Version?.ToString(3)}").Add(_versionHint, _versionRow));

        _autoStart.CheckedChanged += (_, _) => { if (!_loading) Save(c => c.Gateway.AutoStart = _autoStart.Checked); };
        _notify.CheckedChanged += (_, _) => { if (!_loading) Save(c => c.Ui.ShowNotifications = _notify.Checked); };
        _openWindow.CheckedChanged += (_, _) => { if (!_loading) Save(c => c.Ui.OpenWindowOnStart = _openWindow.Checked); };
        _keepLogs.CheckedChanged += (_, _) => { if (!_loading) Save(c => c.Ui.KeepLogs = _keepLogs.Checked); };
        _theme.SelectedIndexChanged += (_, _) => OnThemeChanged();
        _port.ValueChanged += (_, _) =>
        {
            if (_loading) return;
            _portEdited = true;
            _portMessage = null;
            RenderPortHint();
            UpdateRestartButton();
        };
        _port.TextChanged += (_, _) => { if (!_loading) UpdateRestartButton(); };
        VisibleChanged += (_, _) => { if (!Visible) ClearTransientState(); };
        foreach (var label in new[] { _vaultHint, _portHint, _tokenHint }) label.UseMnemonic = false; // error texts may contain '&'

        RefreshView();
    }

    public void RefreshView()
    {
        _loading = true;
        try
        {
            Safe(RefreshVault);
            Safe(RefreshGateway);
            Safe(RefreshPreferences);
            Safe(RefreshVersions);
        }
        finally { _loading = false; }
    }

    // ------------------------------------------------------------------ key vault

    private void RefreshVault()
    {
        var open = _core.Vault.IsOpen;
        _vaultBadge.Text = open ? "Ready" : "Unavailable";
        _vaultBadge.Tone = open ? Tone.Success : Tone.Danger;
        if (!open) SetText(_vaultHint, Theme.Danger, _core.VaultError ?? Vault.UnavailableMessage);
        else if (_core.ReplacedVault is { } kept)
            SetText(_vaultHint, Theme.Warning, "The saved keys could not be opened on this PC, so the vault started empty: enter your API keys again. " +
                                               $"The old vault was kept as {Path.GetFileName(kept)}.");
        else SetText(_vaultHint, Theme.Muted, "Opens without a password, for this Windows user only. On another PC, enter the API keys again.");
    }

    // ------------------------------------------------------------------ gateway

    private void RefreshGateway()
    {
        var cfg = _core.Store.Config;
        var gw = _core.Gateway;
        _gatewayBadge.Text = gw.IsRunning ? $"Running on :{gw.Port}" : "Stopped";
        _gatewayBadge.Tone = gw.IsRunning ? Tone.Success : Tone.Danger;

        if (!_port.ContainsFocus && !_portEdited)
            _port.Value = Math.Clamp(cfg.Gateway.Port, (int)_port.Minimum, (int)_port.Maximum);
        _autoStart.Checked = cfg.Gateway.AutoStart;

        string token;
        try { token = _core.Store.LocalToken; }
        catch { token = ""; }
        _token.Text = token.Length > 12 ? token[..8] + "…" + token[^4..] : new string('•', token.Length);

        RenderPortHint();
        RenderTokenHint();
        UpdateRestartButton();
    }

    /// <summary>Under the port: the last result, else why the gateway is stopped, else the usual hint.</summary>
    private void RenderPortHint()
    {
        var gw = _core.Gateway;
        if (_portMessage is { } stale && stale.Running != gw.IsRunning) _portMessage = null;
        if (_portMessage is { } message) SetText(_portHint, Theme.ToneColor(message.Tone), message.Text);
        else if (!gw.IsRunning && gw.LastError is { Length: > 0 } error) SetText(_portHint, Theme.Danger, error);
        else SetText(_portHint, Theme.Muted, PortHint);
    }

    private void RenderTokenHint()
    {
        if (_tokenMessage is { } message) SetText(_tokenHint, Theme.ToneColor(message.Tone), message.Text);
        else SetText(_tokenHint, Theme.Muted, TokenHint);
    }

    /// <summary>The coral button appears only when there is something to apply or the gateway is stopped.</summary>
    private void UpdateRestartButton()
    {
        if (_busy)
        {
            SetButton(_restart, _busyText, _restart.Kind, _restart.Glyph ?? Theme.GlyphRefresh, enabled: false);
            return;
        }
        var running = _core.Gateway.IsRunning;
        var changed = int.TryParse(_port.Text.Trim(), out var typed) && typed != _core.Store.Config.Gateway.Port;
        if (running && !changed) SetButton(_restart, "Restart", ButtonKind.Secondary, Theme.GlyphRefresh, enabled: true);
        else if (running) SetButton(_restart, "Apply and restart", ButtonKind.Primary, Theme.GlyphRefresh, enabled: true);
        else if (!changed) SetButton(_restart, "Start gateway", ButtonKind.Primary, Theme.GlyphPlay, enabled: true);
        else SetButton(_restart, "Apply and start", ButtonKind.Primary, Theme.GlyphPlay, enabled: true);
    }

    private async Task ApplyPortAsync()
    {
        if (_busy) return;
        var port = (int)_port.Value; // reading Value also accepts a number that is still being typed
        var changed = port != _core.Store.Config.Gateway.Port;
        var wasRunning = _core.Gateway.IsRunning;
        _busy = true;
        _busyText = wasRunning ? "Restarting…" : "Starting…";
        UpdateRestartButton();
        try
        {
            var ok = await _core.RestartGatewayAsync(port);
            PrepareThirdPartyProfiles();
            var failed = changed ? RefreshLaunchers() : 0;
            var url = _core.Gateway.BaseUrl;
            if (!ok) SetPortMessage(_core.Gateway.LastError ?? "Could not start the gateway.", Tone.Danger);
            else if (!changed) SetPortMessage(wasRunning ? $"Gateway restarted on {url}." : $"Gateway started on {url}.", Tone.Success);
            else if (failed == 0) SetPortMessage($"Gateway on {url}. 3P profiles and launchers updated; restart open 3P Desktop windows.", Tone.Success);
            else SetPortMessage($"Gateway on {url}. {failed} launcher file{(failed == 1 ? "" : "s")} could not be updated; " +
                                "create the .bat files again.", Tone.Warning);
        }
        catch (Exception ex)
        {
            SetPortMessage(ex.Message, Tone.Danger);
        }
        finally
        {
            _busy = false;
            _portEdited = false;
        }
        RefreshView();
        ScrollIntoView(_portHint);
    }

    private void SetPortMessage(string text, Tone tone) => _portMessage = (text, tone, _core.Gateway.IsRunning);

    /// <summary>3P Desktop profiles keep the gateway URL and token in their config: rewrite it.</summary>
    private void PrepareThirdPartyProfiles()
    {
        foreach (var profile in _core.Store.Config.Profiles.Where(p => p.Mode == DesktopMode.ThirdParty).ToList())
            try { _core.Desktop.PrepareProfile(profile); } catch { /* reported on launch */ }
    }

    /// <summary>Rewrites the existing .bat launchers for the new port. Returns how many files failed.</summary>
    private int RefreshLaunchers()
    {
        try { return _core.Cli.RefreshGeneratedFiles().Count; }
        catch { return 1; }
    }

    private void CopyToken()
    {
        try
        {
            Clipboard.SetText(_core.Store.LocalToken);
            _tokenMessage = ("Token copied to the clipboard.", Tone.Success);
        }
        catch (Exception ex)
        {
            _tokenMessage = ("Could not copy the token: " + ex.Message, Tone.Danger);
        }
        RenderTokenHint();
    }

    private void RegenerateToken()
    {
        if (!Ui.Confirm(FindForm(), "Create a new local token?\n\n" +
                                    "The current token stops working, so open 3P Desktop windows must be restarted.")) return;
        try
        {
            _core.Store.RegenerateLocalToken();
            PrepareThirdPartyProfiles();
            _tokenMessage = ("New token created. Restart open 3P Desktop windows; launchers pick it up automatically.", Tone.Success);
        }
        catch (Exception ex)
        {
            _tokenMessage = (ex.Message, Tone.Danger);
        }
        RefreshView();
        ScrollIntoView(_tokenHint);
    }

    // ------------------------------------------------------------------ appearance, notifications and logs

    private void RefreshPreferences()
    {
        var ui = _core.Store.Config.Ui;
        _notify.Checked = ui.ShowNotifications;
        _openWindow.Checked = ui.OpenWindowOnStart;
        _keepLogs.Checked = ui.KeepLogs;
        if (!_theme.ContainsFocus)
            _theme.SelectedIndex = Math.Max(0, Array.FindIndex(Themes, t => t.Value == ui.Theme));
        RenderThemeHint();
    }

    private void RefreshVersions()
    {
        var kept = AppInstaller.KeptVersions(_core.Paths.Root).Select(v => v.Version).ToList();
        _versionRow.Visible = kept.Count > 0;
        SetText(_versionHint, Theme.Muted, kept.Count > 0 ? "An update keeps the version it replaces, so you can go back to it."
            : AppInstaller.IsInstalledAt(_core.Paths.Root, InstallPlaces.CurrentUser) ? "No other version is kept yet. The next update keeps this one."
            : "Earlier versions are kept when the app is installed with Setup.");
        if (_versions.Items.Cast<string>().SequenceEqual(kept)) return;
        _versions.Items.Clear();
        _versions.Items.AddRange(kept.Cast<object>().ToArray());
        if (kept.Count > 0) _versions.SelectedIndex = 0;
    }

    private void SwitchVersion()
    {
        if (_versions.SelectedItem is not string version) return;
        if (!Ui.Confirm(FindForm(), $"Switch to version {version}?\n\nModelHop closes and opens again as {version}. Your providers, keys, accounts and " +
                                    "conversations stay. Open Claude Code sessions lose their connection for about 15 seconds.")) return;
        try
        {
            var file = AppInstaller.KeptVersions(_core.Paths.Root).First(v => v.Version == version).File;
            AppInstaller.SwitchTo(file, _core.Paths.Root, InstallPlaces.CurrentUser);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private void OnThemeChanged()
    {
        if (_loading || _theme.SelectedIndex < 0) return;
        var choice = Themes[_theme.SelectedIndex].Value;
        if (_core.Store.Config.Ui.Theme != choice) Save(c => c.Ui.Theme = choice);
        RenderThemeHint();
    }

    /// <summary>The note turns blue while the saved theme differs from the one on screen.</summary>
    private void RenderThemeHint()
    {
        var pending = Theme.ResolveDark(_core.Store.Config.Ui.Theme) != Theme.Dark;
        _themeHint.ForeColor = pending ? Theme.Info : Theme.Muted;
    }

    // ------------------------------------------------------------------ helpers

    private void Save(Action<AppConfig> change)
    {
        try { _core.Store.Update(change); }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private void ClearTransientState()
    {
        _portMessage = null;
        _tokenMessage = null;
        _portEdited = false;
    }

    private void ScrollIntoView(Control control)
    {
        if (control.Visible && IsHandleCreated) _page.ScrollControlIntoView(control);
    }

    private static void Safe(Action refresh)
    {
        try { refresh(); }
        catch { /* RefreshView must not throw; the next refresh tries again */ }
    }

    private static void SetText(Label label, Color color, string text)
    {
        if (label.Text != text) label.Text = text;
        label.ForeColor = color;
        label.Visible = text.Length > 0;
    }

    private static void SetButton(KitButton button, string text, ButtonKind kind, string glyph, bool enabled)
    {
        if (button.Kind != kind || button.Glyph != glyph)
        {
            button.Kind = kind;
            button.Glyph = glyph;
            button.Invalidate();
        }
        if (button.Text != text) button.Text = text;
        if (button.Enabled != enabled) button.Enabled = enabled;
    }

    /// <summary>Opaque card background, so kit buttons and switches draw clean rounded corners.</summary>
    private static T OnSurface<T>(T control) where T : Control
    {
        control.BackColor = Theme.Surface;
        return control;
    }

    /// <summary>A row of controls that wraps instead of running past the card edge.</summary>
    private static FlowLayoutPanel ButtonRow(int maxWidth, params Control[] controls)
    {
        var row = OnSurface(Kit.Row(controls));
        row.MaximumSize = new Size(maxWidth, 0);
        return row;
    }

    /// <summary>
    /// Kit.Field with the field at its natural width and the optional hint on a row of its own,
    /// so the label stays level with the field.
    /// </summary>
    private static void Field(TableLayoutPanel form, string label, Control field, Label? hint = null)
    {
        Kit.Field(form, label, field);
        field.Anchor = AnchorStyles.Left;
        if (field is Label) field.Margin = new Padding(0, 8, 0, 4); // same line as the field label
        if (hint is null) return;
        hint.Margin = new Padding(0, 0, 0, 6);
        var row = form.RowCount++;
        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(hint, 1, row);
    }

    /// <summary>One-line hint under a switch, aligned with the switch text.</summary>
    private static Label ToggleHint(ToggleSwitch toggle, string text)
    {
        toggle.AccessibleDescription = text;
        var hint = Kit.Muted(text, TextWidth - 50);
        hint.Margin = new Padding(50, 0, 0, 8);
        return hint;
    }

    /// <summary>The masked local token in a rounded monospace box.</summary>
    private sealed class TokenBox : Control, IThemed
    {
        public TokenBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            BackColor = Color.Transparent;
            Font = Theme.Mono;
            Margin = new Padding(0, 4, 8, 4);
            AccessibleName = "Local token (masked)";
            AccessibleRole = AccessibleRole.StaticText;
            Size = GetPreferredSize(Size.Empty);
        }

        public override Size GetPreferredSize(Size proposedSize) =>
            new(Math.Max(120, TextRenderer.MeasureText(Text, Font).Width + 26), 34);

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Size = GetPreferredSize(Size.Empty);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent?.BackColor is { A: 255 } back ? back : Theme.Surface);
            Theme.Smooth(g);
            using (var path = Theme.RoundRect(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 7))
            using (var fill = new SolidBrush(Theme.SurfaceAlt))
            using (var pen = new Pen(Theme.Border))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }
            TextRenderer.DrawText(g, Text, Font, new Rectangle(12, 0, Math.Max(0, Width - 20), Height), Theme.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }
}
