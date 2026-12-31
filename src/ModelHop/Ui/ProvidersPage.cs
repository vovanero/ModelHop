using ModelHop.Core;

namespace ModelHop.Ui;

internal sealed class ProvidersPage : UserControl, IPage
{
    private readonly AppCore _core;
    private readonly ListBox _list = new() { IntegralHeight = false, Dock = DockStyle.Fill, Font = Theme.Body, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 48, BorderStyle = BorderStyle.None };
    private readonly TextBox _name = Ui.Box(width: 420);
    private readonly TextBox _url = Ui.Box(width: 420);
    private readonly ComboBox _auth = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
    private readonly TextBox _key = Ui.Box(width: 340, password: true);
    private readonly CheckBox _showKey = new() { Text = "Show", AutoSize = true };
    private readonly Label _keyState = Ui.Hint("");
    private readonly ComboBox _opus = ModelBox(), _sonnet = ModelBox(), _haiku = ModelBox(), _default = ModelBox();
    private readonly CheckBox _stripBeta = Check("Remove the anthropic-beta header");
    private readonly CheckBox _stripUnknown = Check("Remove non-standard fields (context_management, output_config…)");
    private readonly CheckBox _keepEffort = Check("Pass the effort level on (output_config)");
    private readonly CheckBox _stripTools = Check("Remove server tools (web_search, code_execution…)");
    private readonly CheckBox _stripThinking = Check("Remove thinking fields and blocks");
    private readonly CheckBox _stripCache = Check("Remove cache_control markers");
    private readonly CheckBox _emulateCount = Check("Answer count_tokens locally with an estimate");
    private readonly NumericUpDown _maxTokens = new() { Maximum = 1_000_000, Width = 110, Increment = 1024 };
    private readonly NumericUpDown _contextWindow = new() { Maximum = 100_000_000, Width = 130, Increment = 1000, ThousandsSeparator = true };
    private readonly NumericUpDown _maxOutput = new() { Maximum = 10_000_000, Width = 130, Increment = 1000, ThousandsSeparator = true };
    private readonly NumericUpDown _autoCompact = new() { Maximum = 100_000_000, Width = 130, Increment = 1000, ThousandsSeparator = true };
    private readonly CheckBox _fixIdentity = Check("Tell the model its real name (fixes \"You are powered by…\")");
    private Dictionary<string, ProviderClient.ModelInfo> _modelInfo = new(StringComparer.OrdinalIgnoreCase);
    private readonly NumericUpDown _timeout = new() { Minimum = 10, Maximum = 7200, Width = 110, Value = 900 };
    private readonly TextBox _headers = new() { Multiline = true, Width = 420, Height = 54, Font = Ui.Mono, ScrollBars = ScrollBars.Vertical };
    private readonly TextBox _pluginsOff = new() { Multiline = true, Width = 420, Height = 40, Font = Ui.Mono, ScrollBars = ScrollBars.Vertical };
    private readonly CheckBox _skipFetchCheck = Check("Skip the domain check");
    private readonly Label _preset = Ui.Hint("", 560);
    private readonly Label _status = Ui.Text("");
    private readonly Label _account = Ui.Text("");
    private readonly Label _limitsNote = Kit.Muted("");
    private readonly Panel _editor = new() { Dock = DockStyle.Fill };
    private ProviderConfig? _editing;

    private readonly List<TableLayoutPanel> _forms = new();
    private readonly PageHost _host;

    public ProvidersPage(AppCore core)
    {
        _core = core;
        Dock = DockStyle.Fill;
        _auth.Items.AddRange(new object[] { "Bearer (Authorization)", "x-api-key", "Both" });

        // ---- left: provider list ----
        var left = new TableLayoutPanel { Dock = DockStyle.Left, Width = 266, ColumnCount = 1, RowCount = 3, Padding = new Padding(24, 26, 8, 18) };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var add = Kit.Button("Add provider", (_, _) => AddProvider(), ButtonKind.Primary, Theme.GlyphAdd);
        add.Margin = new Padding(0, 0, 0, 6);
        var import = Kit.Button("Import from file", (_, _) => ImportFromFile(), ButtonKind.Secondary, Theme.GlyphDownload);
        import.Margin = new Padding(0, 0, 0, 14);
        left.Controls.Add(Kit.Stack(add, import), 0, 0);
        _list.Margin = Padding.Empty;
        left.Controls.Add(_list, 0, 1);
        left.Controls.Add(Kit.Row(
            Kit.Button("Duplicate", (_, _) => Duplicate(), ButtonKind.Ghost, Theme.GlyphCopy),
            Kit.Button("Delete", (_, _) => Delete(), ButtonKind.Ghost, Theme.GlyphDelete)), 0, 2);

        // ---- right: editor ----
        _host = Kit.Page(_editor, "Providers", "API keys, model mapping and request options for each provider.");
        // The outcome of an action stays in view under the page. Inside the page it made every button scroll to it.
        _status.Visible = false;
        _status.Dock = DockStyle.Bottom;
        _status.MaximumSize = Size.Empty;
        _status.Padding = new Padding(32, 8, 32, 10);
        _status.TextChanged += (_, _) => _status.Visible = _status.Text.Length > 0;
        _editor.Controls.Add(_status);
        _host.Controls.Add(Kit.Row(
            Kit.Button("Save", (_, _) => Save(), ButtonKind.Primary, Theme.GlyphSave),
            Kit.Button("Test connection", async (_, _) => await Test(), ButtonKind.Secondary, Theme.GlyphPlay),
            Kit.Button("Make active", (_, _) => MakeActive(), ButtonKind.Secondary, Theme.GlyphCheck)));

        var conn = NewForm();
        Kit.Field(conn, "Name", _name);
        Kit.Field(conn, "Base URL", _url);
        Kit.Field(conn, "Authentication", _auth);
        Kit.Field(conn, "API key", Kit.Row(_key, _showKey,
            Kit.Button("Delete key", (_, _) => RemoveKey(), ButtonKind.Ghost, Theme.GlyphDelete)));
        Kit.Field(conn, "", _keyState);
        _host.Controls.Add(new Card("Connection", "Where requests go and how they are signed").Add(conn, _preset));

        _host.Controls.Add(new Card("Account", "Key status and remaining balance").Add(
            _account,
            Kit.Row(
                Kit.Button("Check account", async (_, _) => await CheckAccount(true), ButtonKind.Secondary, Theme.GlyphCheck),
                Kit.Button("Refresh balance", async (_, _) => await CheckAccount(false), ButtonKind.Ghost, Theme.GlyphRefresh)),
            Kit.Muted("Check account sends a tiny request (a few tokens). Balances come from the provider's API where one exists " +
                      "(DeepSeek, OpenRouter, Kimi) and refresh every 30 minutes; real traffic also updates the status.", 520)));

        var models = NewForm();
        Kit.Field(models, "Opus", _opus);
        Kit.Field(models, "Sonnet", _sonnet);
        Kit.Field(models, "Haiku", _haiku);
        Kit.Field(models, "Default", _default);
        Kit.Field(models, "Context window", Kit.Row(_contextWindow,
                Kit.Button("Detect", async (_, _) => await DetectLimits(force: true), ButtonKind.Ghost, Theme.GlyphSearch)),
            "0 = Claude Code decides (200K for models it does not know)");
        Kit.Field(models, "Max output tokens", _maxOutput, "0 = Claude Code default (32K for models it does not know)");
        Kit.Field(models, "Auto-compact window", _autoCompact, "0 = a little below the context window; otherwise 100,000 or more");
        _limitsNote.Visible = false;
        Kit.Field(models, "", _limitsNote);
        _host.Controls.Add(new Card("Models", "Claude model names are mapped to these provider models",
                Kit.Button("Auto-configure", async (_, _) => await AutoConfigure(), ButtonKind.Primary, Theme.GlyphSparkle))
            .Add(models,
                Kit.Row(
                    Kit.Button("Fetch models", async (_, _) => await FetchModels(), ButtonKind.Secondary, Theme.GlyphDownload),
                    Kit.Button("Suggest models", async (_, _) => await SuggestModels(), ButtonKind.Ghost, Theme.GlyphSparkle)),
                Kit.Muted("Desktop and Claude Code send Claude model names (claude-opus-…, claude-sonnet-…); the gateway maps them " +
                          "to the models above. Leave all empty to pass names through unchanged.", 520)));

        var limits = NewForm();
        Kit.Field(limits, "max_tokens cap", _maxTokens, "0 = no cap");
        Kit.Field(limits, "Timeout (seconds)", _timeout, "How long to wait for a response");
        Kit.Field(limits, "Extra headers", _headers, "One per line: Name: value");
        Kit.Field(limits, "Plugins off", _pluginsOff,
            "Plugins Claude Code starts without for this provider, one per line as /plugin lists them " +
            "(remember@claude-plugins-official). For plugins that call the model on their own and hold up a local model.");
        Kit.Field(limits, "WebFetch", _skipFetchCheck,
            "Before each WebFetch, Claude Code asks api.anthropic.com whether the site may be fetched (host name only). " +
            "On: it does not ask, and sites on Anthropic's block list are fetched too. A site can still refuse by itself. " +
            "Only for providers with their own models; applies to Claude Code windows opened after Save.");
        _host.Controls.Add(new Card("Advanced", "Request clean-up and limits. The defaults suit most providers.").Add(
            _stripBeta, _stripUnknown, _keepEffort, _stripTools, _stripThinking, _stripCache, _emulateCount, _fixIdentity, limits));

        Controls.Add(_editor);
        Controls.Add(new VLine { Dock = DockStyle.Left, Width = 1 });
        Controls.Add(left);

        foreach (var box in new[] { _opus, _sonnet, _haiku, _default })
            ComboSearch.Attach(box, () => _fetchedModels);
        _list.DrawItem += DrawProvider;
        _list.SelectedIndexChanged += (_, _) =>
        {
            if (_refreshing) return;
            if (_list.SelectedItem is ProviderConfig p && p.Id != _editing?.Id) LoadEditor(p.Id);
        };
        _showKey.CheckedChanged += (_, _) => _key.UseSystemPasswordChar = !_showKey.Checked;
        _host.Resize += (_, _) => FitLayout();
        FitLayout();
    }

    private TableLayoutPanel NewForm()
    {
        var f = Kit.Form(420);
        _forms.Add(f);
        return f;
    }

    /// <summary>Field widths follow the page width so nothing is clipped on narrow windows.</summary>
    private void FitLayout()
    {
        var inner = Math.Min(_host.ContentWidth, 1100) - 40; // card padding
        var w = Math.Clamp(inner - 176, 200, 460);
        foreach (var f in _forms) f.ColumnStyles[1].Width = w;
        _key.Width = Math.Max(140, w - 220);
        _headers.Width = w;
        _pluginsOff.Width = w;
        _keyState.MaximumSize = new Size(w, 0);
        _limitsNote.MaximumSize = new Size(w, 0);
        _preset.MaximumSize = new Size(Math.Max(240, inner), 0);
        _account.MaximumSize = new Size(Math.Max(240, inner), 0);
    }

    private static ComboBox ModelBox() => new()
    {
        DropDownStyle = ComboBoxStyle.DropDown,
        Width = 420,
        MaxDropDownItems = 20,
    };

    private List<string> _fetchedModels = new();
    private static CheckBox Check(string text) => new ToggleSwitch(text);

    private bool _refreshing;

    /// <summary>Provider row: name, then one status line (problem, missing key, active or template name).</summary>
    private void DrawProvider(object? sender, DrawItemEventArgs e)
    {
        var g = e.Graphics;
        using (var bg = new SolidBrush(_list.BackColor)) g.FillRectangle(bg, e.Bounds);
        if (e.Index < 0 || e.Index >= _list.Items.Count || _list.Items[e.Index] is not ProviderConfig p) return;
        Theme.Smooth(g);
        var r = new Rectangle(e.Bounds.X + 1, e.Bounds.Y + 2, e.Bounds.Width - 3, e.Bounds.Height - 4);
        if ((e.State & DrawItemState.Selected) != 0)
        {
            using var path = Theme.RoundRect(r, 8);
            using var fill = new SolidBrush(Theme.Surface);
            using var pen = new Pen(Theme.Border);
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
            using var bar = new SolidBrush(Theme.Accent);
            g.FillRectangle(bar, r.X + 1, r.Y + 11, 3, r.Height - 22);
        }
        var active = string.Equals(p.Id, _core.Store.Config.ActiveProviderId, StringComparison.OrdinalIgnoreCase);
        var noKey = _core.Vault.IsOpen && !_core.HasApiKey(p.Id);
        var health = _core.Health(p.Id);
        string sub;
        Color color;
        if (health is { IsProblem: true }) { sub = "⚠ " + health.ShortLabel; color = Theme.Danger; }
        else if (noKey) { sub = "No API key"; color = Theme.Warning; }
        else if (active) { sub = "● Active"; color = Theme.Success; }
        else { sub = Presets.Find(p.PresetId)?.Name ?? "Custom"; color = Theme.Muted; }
        if (active && sub != "● Active") sub = "Active · " + sub;
        const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        TextRenderer.DrawText(g, p.Name, active ? Theme.Strong : Theme.Body, new Rectangle(r.X + 14, r.Y + 5, r.Width - 22, 20), Theme.Text, flags);
        TextRenderer.DrawText(g, sub, Theme.Small, new Rectangle(r.X + 14, r.Y + 24, r.Width - 22, 17), color, flags);
    }

    /// <summary>1 px divider between the list and the editor.</summary>
    private sealed class VLine : Control, IThemed
    {
        protected override void OnPaint(PaintEventArgs e) => e.Graphics.Clear(Theme.Border);
    }

    public void RefreshView()
    {
        var selected = _editing?.Id ?? (_list.SelectedItem as ProviderConfig)?.Id;
        var match = _core.Store.Config.FindProvider(selected) ?? _core.Store.Config.Providers.FirstOrDefault();
        _refreshing = true;
        try
        {
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var p in _core.Store.Config.Providers) _list.Items.Add(p);
            if (match is not null) _list.SelectedIndex = _core.Store.Config.Providers.IndexOf(match);
            _list.EndUpdate();
        }
        finally { _refreshing = false; }

        if (match is null)
        {
            _editing = null;
            _editor.Enabled = false;
            _status.Text = "Press 'Add provider' to add one.";
            return;
        }
        _editor.Enabled = true;
        if (_editing is null || _editing.Id != match.Id) LoadEditor(match.Id);
        UpdateKeyState();
        UpdateAccount();
    }

    private void LoadEditor(string id)
    {
        var p = _core.Store.SnapshotProvider(id);
        if (p is null) return;
        if (_editing?.Id != p.Id)
        {
            _fetchedModels = p.KnownModels.ToList();
            _modelInfo = new Dictionary<string, ProviderClient.ModelInfo>(StringComparer.OrdinalIgnoreCase);
        }
        _editing = p;
        _name.Text = p.Name;
        _url.Text = p.BaseUrl;
        _auth.SelectedIndex = p.Auth switch { AuthScheme.Bearer => 0, AuthScheme.XApiKey => 1, _ => 2 };
        _key.Text = "";
        _opus.Text = p.Models.Opus;
        _sonnet.Text = p.Models.Sonnet;
        _haiku.Text = p.Models.Haiku;
        _default.Text = p.Models.Default;
        _stripBeta.Checked = p.Sanitize.StripBetaHeaders;
        _stripUnknown.Checked = p.Sanitize.StripUnknownFields;
        _keepEffort.Checked = p.Sanitize.KeepEffort;
        _stripTools.Checked = p.Sanitize.StripServerTools;
        _stripThinking.Checked = p.Sanitize.Thinking == ThinkingMode.Strip;
        _stripCache.Checked = p.Sanitize.StripCacheControl;
        _emulateCount.Checked = p.Sanitize.EmulateCountTokens;
        _fixIdentity.Checked = p.Sanitize.FixIdentity;
        _contextWindow.Value = Math.Clamp(p.ContextWindow, 0, (int)_contextWindow.Maximum);
        _maxOutput.Value = Math.Clamp(p.MaxOutputTokens, 0, (int)_maxOutput.Maximum);
        _autoCompact.Value = Math.Clamp(p.AutoCompactWindow, 0, (int)_autoCompact.Maximum);
        _maxTokens.Value = Math.Clamp(p.Sanitize.MaxTokensCap, 0, (int)_maxTokens.Maximum);
        _timeout.Value = Math.Clamp(p.TimeoutSeconds, (int)_timeout.Minimum, (int)_timeout.Maximum);
        _headers.Text = string.Join(Environment.NewLine, p.ExtraHeaders.Select(kv => $"{kv.Key}: {kv.Value}"));
        _pluginsOff.Text = string.Join(Environment.NewLine, p.DisabledPlugins);
        _skipFetchCheck.Checked = p.SkipWebFetchPreflight;
        var preset = Presets.Find(p.PresetId);
        _preset.Text = preset is null ? "" : $"Template: {preset.Name}. {preset.Notes}" + (preset.KeyPage.Length > 0 ? $"  Get a key: {preset.KeyPage}" : "");
        _status.Text = "";
        _limitsNote.Visible = false;
        UpdateKeyState();
        UpdateAccount();
    }

    private void UpdateKeyState()
    {
        if (_editing is null) return;
        if (!_core.Vault.IsOpen)
        {
            _key.Enabled = false;
            _keyState.Text = Vault.UnavailableMessage;
            _keyState.ForeColor = Ui.Warn;
            return;
        }
        _key.Enabled = true;
        var has = _core.HasApiKey(_editing.Id);
        _keyState.Text = has ? "A key is stored. Type a new one to replace it; leave empty to keep it." : "No key stored.";
        _keyState.ForeColor = has ? Ui.Good : Ui.Warn;
    }

    private void UpdateAccount()
    {
        if (_editing is null) return;
        var h = _core.Health(_editing.Id);
        if (h is null)
        {
            _account.Text = "Not checked yet." + (AccountChecker.HasBalanceApi(_editing) ? ""
                : " This provider has no balance API; its status comes from account checks and real traffic.");
            _account.ForeColor = Ui.Muted;
            return;
        }
        _account.Text = (h.IsProblem ? "⚠ " : h.State == AccountState.Ok ? "✓ " : "") + h.Summary +
                        (h.Balance is null ? "" : Environment.NewLine + h.Balance) +
                        Environment.NewLine +
                        $"Checked {h.CheckedAt:HH:mm:ss} ({(h.Source == "traffic" ? "from real gateway traffic" : "account check")})";
        _account.ForeColor = h.IsProblem ? Ui.Bad : h.State == AccountState.Ok ? Ui.Good : Theme.Text;
    }

    private async Task CheckAccount(bool sendTestRequest)
    {
        if (_editing is null) return;
        if (!_core.HasApiKey(_editing.Id)) { Ui.Error(FindForm(), "Save an API key first."); return; }
        _account.Text = sendTestRequest ? "Checking…" : "Reading balance…";
        _account.ForeColor = Theme.Text;
        try { await _core.CheckAccountAsync(_editing.Id, sendTestRequest); }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
        UpdateAccount();
        RefreshView();
    }

    private ProviderConfig Collect()
    {
        var p = _editing!.Clone();
        p.Name = _name.Text.Trim().Length == 0 ? p.Id : _name.Text.Trim();
        p.BaseUrl = ProviderClient.NormalizeBaseUrl(_url.Text);
        p.Auth = _auth.SelectedIndex switch { 1 => AuthScheme.XApiKey, 2 => AuthScheme.Both, _ => AuthScheme.Bearer };
        p.Models.Opus = _opus.Text.Trim();
        p.Models.Sonnet = _sonnet.Text.Trim();
        p.Models.Haiku = _haiku.Text.Trim();
        p.Models.Default = _default.Text.Trim();
        p.Sanitize.StripBetaHeaders = _stripBeta.Checked;
        p.Sanitize.StripUnknownFields = _stripUnknown.Checked;
        p.Sanitize.KeepEffort = _keepEffort.Checked;
        p.Sanitize.StripServerTools = _stripTools.Checked;
        p.Sanitize.Thinking = _stripThinking.Checked ? ThinkingMode.Strip : ThinkingMode.Keep;
        p.Sanitize.StripCacheControl = _stripCache.Checked;
        p.Sanitize.EmulateCountTokens = _emulateCount.Checked;
        p.Sanitize.FixIdentity = _fixIdentity.Checked;
        p.ContextWindow = (int)_contextWindow.Value;
        p.MaxOutputTokens = (int)_maxOutput.Value;
        p.AutoCompactWindow = (int)_autoCompact.Value;
        if (_fetchedModels.Count > 0) p.KnownModels = _fetchedModels.ToList();
        p.Sanitize.MaxTokensCap = (int)_maxTokens.Value;
        p.TimeoutSeconds = (int)_timeout.Value;
        p.ExtraHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in _headers.Lines)
        {
            var i = line.IndexOf(':');
            if (i > 0) p.ExtraHeaders[line[..i].Trim()] = line[(i + 1)..].Trim();
        }
        p.DisabledPlugins = _pluginsOff.Lines.Select(l => l.Trim()).Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        p.SkipWebFetchPreflight = _skipFetchCheck.Checked;
        return p;
    }

    private bool Save()
    {
        if (_editing is null) return false;
        try
        {
            var p = Collect();
            if (!Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http"))
            {
                Ui.Error(FindForm(), "Base URL must be a valid http(s) address.");
                return false;
            }
            string? newKey = _key.Text.Trim().Length > 0 ? _key.Text.Trim() : null;
            if (newKey is not null && !_core.Vault.IsOpen) { Ui.Error(FindForm(), Vault.UnavailableMessage); return false; }
            _core.SaveProvider(p, newKey);
            _editing = p;
            _url.Text = p.BaseUrl; // a pasted endpoint address is shown the way it was saved
            _key.Text = "";
            _status.Text = "Saved.";
            _status.ForeColor = Ui.Good;
            RefreshView();
            return true;
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); return false; }
    }

    private string? CurrentKey()
    {
        if (_key.Text.Trim().Length > 0) return _key.Text.Trim();
        return _editing is null ? null : _core.GetApiKey(_editing.Id);
    }

    private async Task Test()
    {
        if (_editing is null) return;
        var key = CurrentKey();
        if (string.IsNullOrEmpty(key)) { Ui.Error(FindForm(), "Enter the API key first."); return; }
        _status.Text = "Testing…";
        _status.ForeColor = Theme.Text;
        var r = await ProviderClient.TestAsync(Collect(), key);
        _status.Text = $"{r.Message}  ({r.Milliseconds} ms)";
        _status.ForeColor = r.Ok ? Ui.Good : Ui.Bad;
    }

    private async Task FetchModels()
    {
        if (_editing is null) return;
        var key = CurrentKey();
        if (string.IsNullOrEmpty(key)) { Ui.Error(FindForm(), "Enter the API key first."); return; }
        _status.Text = "Fetching model list…";
        try
        {
            var infos = await ProviderClient.FetchModelInfosAsync(Collect(), key);
            _modelInfo = infos.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
            var ids = infos.Select(i => i.Id).ToList();
            foreach (var box in new[] { _opus, _sonnet, _haiku, _default })
            {
                var text = box.Text;
                box.Items.Clear();
                box.Items.AddRange(ids.Cast<object>().ToArray());
                box.Text = text;
            }
            _fetchedModels = ids;
            await DetectLimits(force: false);
            _status.Text = $"Found {ids.Count} models. Type in a box to search, or press 'Suggest models' to fill the slots.";
            _status.ForeColor = Ui.Good;
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
            _status.ForeColor = Ui.Bad;
        }
    }

    /// <summary>Fetch + fix outdated slots + fill limits + save, in one step.</summary>
    private async Task AutoConfigure()
    {
        if (_editing is null) return;
        if (!Save()) return;
        _status.Text = "Reading the provider's model list…";
        _status.ForeColor = Theme.Text;
        try
        {
            var result = await _core.AutoConfigureModelsAsync(_editing.Id);
            var id = _editing.Id;
            _editing = null;
            LoadEditor(id);
            _status.Text = result;
            _status.ForeColor = Ui.Good;
        }
        catch (Exception ex) { _status.Text = ex.Message; _status.ForeColor = Ui.Bad; }
        RefreshView();
    }

    private async Task SuggestModels()
    {
        if (_editing is null) return;
        if (_fetchedModels.Count == 0)
        {
            await FetchModels();
            if (_fetchedModels.Count == 0) return;
        }
        var pick = Core.Gateway.ModelSuggester.Suggest(_fetchedModels, Collect());
        if (pick is null) { _status.Text = "No chat models found to suggest."; _status.ForeColor = Ui.Bad; return; }
        _opus.Text = pick.Opus;
        _sonnet.Text = pick.Sonnet;
        _haiku.Text = pick.Haiku;
        await DetectLimits(force: true);
        _status.Text = $"Suggested: opus → {pick.Opus}, sonnet → {pick.Sonnet}, haiku → {pick.Haiku}. " +
                       "Check them, change any slot if you like, then Save.";
        _status.ForeColor = Ui.Good;
    }

    /// <summary>
    /// Context window and max output of the main model (Default, else the Opus slot): from the provider's own model
    /// list when it has them, otherwise from the public models.dev catalog. With force the fields are overwritten and
    /// the outcome is shown under them; without it only fields that are still 0 are filled, quietly.
    /// </summary>
    private async Task DetectLimits(bool force)
    {
        if (_editing is null) return;
        var id = _editing.Id;
        var main = _default.Text.Trim().Length > 0 ? _default.Text.Trim() : _opus.Text.Trim();
        if (main.Length == 0)
        {
            if (force) LimitsNote("Choose a model first: Default, or the Opus slot.", Theme.Warning);
            return;
        }
        if (force) LimitsNote($"Looking up {main}…", Theme.Muted);
        ModelLimits? limits;
        try { limits = await ProviderClient.DetectLimitsAsync(Collect(), main, CurrentKey(), _modelInfo.Values); }
        catch (Exception ex)
        {
            if (force) LimitsNote(ex.Message, Theme.Danger);
            return;
        }
        if (_editing?.Id != id) return; // another provider was opened while the lookup ran
        if (limits?.ContextWindow is not int context)
        {
            if (force) LimitsNote($"No context size found for {main}: not in the provider's model list, the server's own settings or the public catalog. Enter it from the provider's docs.", Theme.Warning);
            return;
        }
        if (force || _contextWindow.Value == 0) _contextWindow.Value = Math.Min(context, (int)_contextWindow.Maximum);
        if (limits.MaxOutput is int output && (force || _maxOutput.Value == 0)) _maxOutput.Value = Math.Min(output, (int)_maxOutput.Maximum);
        if (force)
            LimitsNote($"{main}: context {context:N0}, max output {limits.MaxOutput?.ToString("N0") ?? "unknown"}. " +
                       $"Source: {limits.Source}{(limits.Approximate ? " (approximate)" : "")}. Save to apply.",
                limits.Approximate ? Theme.Warning : Theme.Success);
    }

    private void LimitsNote(string text, Color color)
    {
        _limitsNote.Text = text;
        _limitsNote.ForeColor = color;
        _limitsNote.Visible = true;
    }

    private void MakeActive()
    {
        if (_editing is null || !Save()) return;
        _core.SetActiveProvider(_editing.Id);
        _status.Text = $"{_editing.Name} is now the active provider.";
        RefreshView();
    }

    private async void AddProvider()
    {
        using var dlg = new AddProviderDialog();
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
        try
        {
            var p = _core.AddProvider(dlg.Preset, dlg.ProviderName);
            if (dlg.ApiKey.Length > 0)
            {
                if (_core.Vault.IsOpen)
                {
                    _core.Vault.Set(Core.Gateway.SecretNames.Provider(p.Id), dlg.ApiKey);
                    _status.Text = "Reading the provider's model list…";
                    try { _status.Text = $"{p.Name}: " + await _core.AutoConfigureModelsAsync(p.Id); _status.ForeColor = Ui.Good; }
                    catch (Exception ex) { _status.Text = $"{p.Name} added. Model list not read: {ex.Message}"; _status.ForeColor = Ui.Warn; }
                }
                else Ui.Error(FindForm(), "The key was not saved. " + Vault.UnavailableMessage);
            }
            _editing = null;
            RefreshView();
            _list.SelectedItem = _core.Store.Config.FindProvider(p.Id);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    /// <summary>Reads providers (addresses, keys, model names) from text files in whatever layout they were noted down.</summary>
    private async void ImportFromFile()
    {
        using var open = new OpenFileDialog
        {
            Title = "Import providers from a text file",
            Filter = "Text files|*.txt;*.env;*.json;*.md;*.ini;*.cfg;*.conf;*.yaml;*.yml;*.sh;*.bat;*.ps1|All files|*.*",
            Multiselect = true,
        };
        if (open.ShowDialog(FindForm()) != DialogResult.OK) return;
        try
        {
            var found = ProviderImport.Parse(string.Join("\n\n", open.FileNames.Select(ReadImportFile)));
            if (found.Count == 0)
            {
                Ui.Info(FindForm(), "No providers were found in that file.\n\nA provider needs an address (https://...) or a known name " +
                                    "such as DeepSeek or OpenRouter, usually with its API key next to it.");
                return;
            }
            var source = open.FileNames.Length == 1 ? Path.GetFileName(open.FileNames[0]) : $"{open.FileNames.Length} files";
            using var preview = new ImportProvidersDialog(found, item => _core.FindImportTarget(item) is not null, source);
            if (preview.ShowDialog(FindForm()) != DialogResult.OK) return;
            var chosen = preview.Chosen;
            if (chosen.Any(c => c.ApiKey is not null) && !_core.Vault.IsOpen) { Ui.Error(FindForm(), Vault.UnavailableMessage); return; }
            await ImportProviders(chosen);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private static string ReadImportFile(string path)
    {
        if (new FileInfo(path).Length > 1_000_000)
            throw new InvalidOperationException($"{Path.GetFileName(path)} is larger than 1 MB, so it is not a list of providers.");
        return File.ReadAllText(path);
    }

    private async Task ImportProviders(List<ImportedProvider> chosen)
    {
        var imported = chosen.Select(item => (Id: _core.ImportProvider(item), Item: item)).ToList();
        var count = $"{imported.Count} {(imported.Count == 1 ? "provider" : "providers")}";
        Report($"Imported {count}. Checking their models...", Theme.Text);

        // Like "Add provider": read each provider's live model list. Models named in the file are kept as they are.
        var notes = new List<string>();
        foreach (var (id, item) in imported)
        {
            if (!_core.HasApiKey(id)) { notes.Add($"{item.Name}: no key in the file."); continue; }
            try { notes.Add($"{item.Name}: {await _core.AutoConfigureModelsAsync(id, keepModels: item.HasModels)}"); }
            catch (Exception ex) { notes.Add($"{item.Name}: models not checked ({ex.Message})"); }
        }
        Report($"Imported {count}. " + string.Join(" ", notes), Ui.Good);

        void Report(string text, Color color)
        {
            _editing = null; // reload the editor: the import changed what is stored
            RefreshView();
            _list.SelectedItem = _core.Store.Config.FindProvider(imported[0].Id);
            _status.Text = text;
            _status.ForeColor = color;
        }
    }

    private void Duplicate()
    {
        if (_editing is null) return;
        var copy = Collect();
        copy.Id = _core.Store.NewProviderId(copy.Id);
        copy.Name += " (copy)";
        var key = _core.GetApiKey(_editing.Id);
        _core.SaveProvider(copy, key);
        RefreshView();
        _list.SelectedItem = _core.Store.Config.FindProvider(copy.Id);
    }

    private void Delete()
    {
        if (_editing is null) return;
        if (!Ui.Confirm(FindForm(), $"Delete '{_editing.Name}' and its stored key?")) return;
        _core.DeleteProvider(_editing.Id);
        _editing = null;
        RefreshView();
    }

    private void RemoveKey()
    {
        if (_editing is null || !_core.Vault.IsOpen) return;
        if (!Ui.Confirm(FindForm(), "Delete the stored API key?")) return;
        _core.Vault.Set(Core.Gateway.SecretNames.Provider(_editing.Id), null);
        UpdateKeyState();
        RefreshView();
    }
}
