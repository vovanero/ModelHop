using ModelHop.Core;

namespace ModelHop.Ui;

/// <summary>
/// Claude Desktop profiles. One card per profile (running state, type, provider, data folder and actions), an editor
/// card that opens under the profile being edited, and a short Official vs 3P explanation at the bottom.
/// </summary>
internal sealed class ProfilesPage : UserControl, IPage
{
    private const string FollowActive = "Follow the active provider (switch it from the tray)";
    private const string TypeOfficial = "Official - sign in with claude.ai";
    private const string TypeThirdParty = "3P - other providers through the gateway";
    private const string GlyphEdit = "\uE70F"; // "Edit" in Segoe Fluent Icons and Segoe MDL2 Assets
    private const int FieldWidth = 380; // label 170 + field 380 leaves room in the editor card at the 1000 px minimum window
    private static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan NoteLifetime = TimeSpan.FromSeconds(90);

    private readonly AppCore _core;
    private readonly PageHost _page = new();
    private readonly ToolTip _tips = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
    private readonly TableLayoutPanel _header;
    private readonly Card _notice;
    private readonly Label _pageStatus;
    private readonly Card _empty;
    private readonly Card _about;

    /// <summary>Profile cards by profile id, shown in <see cref="_order"/>.</summary>
    private readonly Dictionary<string, ProfileView> _cards = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = new();
    /// <summary>Last action result per profile, shown under its buttons until it expires.</summary>
    private readonly Dictionary<string, Note> _notes = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Profiles launched a moment ago whose window is not up yet ("Starting…").</summary>
    private readonly Dictionary<string, DateTime> _starting = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Rows and labels that wrap at their card's inner width (minus a reserve), so nothing is clipped.</summary>
    private readonly Dictionary<Card, List<(Control Control, int Reserve)>> _fits = new();
    private EditorView? _editor;
    private Note? _pageNote;
    private string? _signature;
    private bool _showNotice;

    public ProfilesPage(AppCore core)
    {
        _core = core;
        Dock = DockStyle.Fill;
        BackColor = Theme.Window;

        _header = BuildHeader();
        _notice = new Card("Claude Desktop not found", "The portable copy in the app folder is missing. Copy it on the Home page.",
            HeaderBadge("Setup needed", Tone.Warning));
        _pageStatus = new Label
        {
            AutoSize = true, Font = Theme.Body, ForeColor = Theme.Muted, BackColor = Color.Transparent, UseMnemonic = false,
            Margin = new Padding(0, 0, 0, 14), Tag = "stretch",
        };
        _empty = new Card("No profiles yet", "Press New profile to create one.");
        _about = BuildAbout();
        // Theme.Style does not reach inside a PageHost, so every card is styled where it is built.
        foreach (var card in new[] { _notice, _empty, _about }) Theme.Style(card, Theme.Surface);

        // The notice, status line and empty card join the page only while they apply (see Arrange).
        _page.Controls.AddRange(new Control[] { _header, _about });
        Controls.Add(_page);

        _timer.Tick += (_, _) => OnTick();
        VisibleChanged += (_, _) => { if (!IsDisposed && !Disposing) _timer.Enabled = Visible; };
    }

    // ------------------------------------------------------------------ refresh

    public void RefreshView()
    {
        try { RefreshCore(); }
        catch (Exception ex) { ShowPageNote("Could not refresh the profiles: " + ex.Message, Tone.Danger, scroll: false); }
    }

    private void RefreshCore()
    {
        var cfg = _core.Store.Config;
        var profiles = new List<DesktopProfile>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in cfg.Profiles.ToList())
            if (p?.Id is not null && ids.Add(p.Id)) profiles.Add(p);

        _showNotice = !_core.Paths.HasClaudeApp;
        UpdatePageStatus();
        var discarded = new List<ProfileView>();
        _page.SuspendLayout();
        try
        {
            // Cards are rebuilt only when profiles are added, removed, renamed or reordered; everything else updates in place.
            var signature = string.Join("\n", profiles.Select(p => p.Id + "\t" + p.Name));
            if (signature != _signature)
            {
                discarded = RebuildCards(profiles);
                _signature = signature;
            }
            if (_editor is { } gone && cfg.FindProfile(gone.Id) is null) CloseEditor();
            Arrange();

            foreach (var p in profiles)
                if (_cards.TryGetValue(p.Id, out var view)) UpdateCard(view, p, cfg);
            if (_editor is { } editor && cfg.FindProfile(editor.Id) is { } edited) UpdateEditor(editor, edited, cfg);

            foreach (var id in _notes.Keys.Where(k => !ids.Contains(k)).ToList()) _notes.Remove(id);
            foreach (var id in _starting.Keys.Where(k => !ids.Contains(k)).ToList()) _starting.Remove(id);
        }
        finally { _page.ResumeLayout(true); }
        foreach (var view in discarded) Discard(view);
        FitAll();
    }

    /// <summary>Swaps in a new card set; returns the cards that are no longer used (already off the page after Arrange).</summary>
    private List<ProfileView> RebuildCards(List<DesktopProfile> profiles)
    {
        var old = new Dictionary<string, ProfileView>(_cards, StringComparer.OrdinalIgnoreCase);
        _cards.Clear();
        _order.Clear();
        foreach (var p in profiles)
        {
            if (old.TryGetValue(p.Id, out var keep) && keep.Name == p.Name)
            {
                old.Remove(p.Id);
                _cards[p.Id] = keep;
            }
            else _cards[p.Id] = BuildCard(p);
            _order.Add(p.Id);
        }
        return old.Values.ToList();
    }

    private void UpdateCard(ProfileView view, DesktopProfile p, AppConfig cfg)
    {
        var thirdParty = p.Mode == DesktopMode.ThirdParty;
        SetBadge(view.Kind, thirdParty ? "3P" : "Official", thirdParty ? Tone.Accent : Tone.Info);
        SetText(view.Provider, ProviderText(p, cfg));
        var health = thirdParty ? ProviderHealth(p, cfg) : null;
        if (health is { IsProblem: true }) SetBadge(view.Health, Capitalize(health.ShortLabel), Tone.Danger);
        SetTail(view.Info, 2, (view.Gateway, thirdParty && !_core.Gateway.IsRunning), (view.Health, health is { IsProblem: true }));
        SetText(view.Folder, "Data folder: " + p.DesktopDir);
        UpdateRunning(view, p);
        ApplyNote(view.Message, _notes.GetValueOrDefault(p.Id));
    }

    /// <summary>Running / Starting… / Stopped badge and the Stop button. Cheap: also runs on the timer.</summary>
    private void UpdateRunning(ProfileView view, DesktopProfile p)
    {
        var running = IsRunning(p);
        if (running || (_starting.TryGetValue(p.Id, out var since) && DateTime.UtcNow - since > StartGrace))
            _starting.Remove(p.Id);
        var starting = !running && _starting.ContainsKey(p.Id);
        if (running) SetBadge(view.State, "Running", Tone.Success);
        else if (starting) SetBadge(view.State, "Starting…", Tone.Info);
        else SetBadge(view.State, "Stopped", Tone.Neutral);
        if (view.Stop.Enabled != running) view.Stop.Enabled = running;
    }

    /// <summary>Never touches the name or type the person is editing; only refreshes the provider list and folders.</summary>
    private void UpdateEditor(EditorView editor, DesktopProfile p, AppConfig cfg)
    {
        var providers = ProvidersSignature(cfg.Providers);
        if (providers != editor.Providers && !editor.RouteBox.Focused && !editor.RouteBox.DroppedDown)
            editor.Providers = FillRoutes(editor.RouteBox, (editor.RouteBox.SelectedItem as ProviderConfig)?.Id);
        SetText(editor.Folders, FoldersText(p));
        ApplyNote(editor.Message, editor.LastNote);
    }

    /// <summary>Keeps the Running / Stopped badges current while the page is on screen, and clears old messages.</summary>
    private void OnTick()
    {
        try
        {
            if (!Visible || FindForm() is not { WindowState: not FormWindowState.Minimized }) return;
            var cfg = _core.Store.Config;
            foreach (var view in _cards.Values)
                if (cfg.FindProfile(view.Id) is { } p) UpdateRunning(view, p);
            ExpireNotes();
        }
        catch { /* a timer tick must never throw */ }
    }

    // ------------------------------------------------------------------ actions

    private void AddProfile()
    {
        using var dlg = new NewProfileDialog(_core.Store.Config.Providers);
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
        DesktopProfile p;
        try { p = _core.AddProfile(dlg.ProfileName, dlg.Mode, dlg.ProviderId); }
        catch (Exception ex) { Ui.Error(FindForm(), ex); return; }
        try { _core.Desktop.PrepareProfile(p); } catch { /* written again on launch */ }
        SetNote(p.Id, "Profile created. Press Launch to open it, or make a Desktop shortcut.", Tone.Success);
        RefreshView();
        if (_cards.TryGetValue(p.Id, out var view)) _page.ScrollControlIntoView(view.Card);
    }

    private void Launch(string id)
    {
        if (Find(id) is not { } p) { RefreshView(); return; }
        try
        {
            var result = DesktopActions.Launch(_core, p, FindForm());
            if (result is null) return;
            _starting[p.Id] = DateTime.UtcNow;
            SetNote(p.Id, result, Tone.Success);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
        RefreshView();
    }

    private void StopProfile(string id)
    {
        if (Find(id) is not { } p) { RefreshView(); return; }
        if (!IsRunning(p))
        {
            _starting.Remove(p.Id);
            SetNote(p.Id, $"{p.Name} is not running.", Tone.Neutral);
            RefreshView();
            return;
        }
        if (!Ui.Confirm(FindForm(), $"Close \"{p.Name}\"? Unsaved work in its window is lost.")) return;
        var cursor = Cursor.Current;
        try
        {
            Cursor.Current = Cursors.WaitCursor;
            var n = _core.Desktop.Stop(p);
            _starting.Remove(p.Id);
            SetNote(p.Id, $"{p.Name} closed ({n} {(n == 1 ? "process" : "processes")}).", Tone.Success);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
        finally { Cursor.Current = cursor; }
        RefreshView();
    }

    /// <summary>"Claude - name.lnk" on the desktop: opens this profile through ModelHop (which starts it if needed).</summary>
    private void CreateShortcut(string id)
    {
        if (Find(id) is not { } p) { RefreshView(); return; }
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var safe = new string(p.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '-' : ch).ToArray());
            var file = Path.Combine(desktop, $"Claude - {safe}.lnk");
            var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Windows Script Host is not available.");
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic link = shell.CreateShortcut(file);
            link.TargetPath = Environment.ProcessPath!;
            link.Arguments = $"--root \"{_core.Paths.Root}\" launch {p.Id}";
            link.WorkingDirectory = _core.Paths.Root;
            link.IconLocation = _core.Paths.HasClaudeApp ? _core.Paths.ClaudeExe + ",0" : Environment.ProcessPath! + ",0";
            link.Description = $"Claude Desktop - {p.Name} (via ModelHop)";
            link.Save();
            SetNote(p.Id, $"Shortcut created on your Desktop: {Path.GetFileName(file)}", Tone.Success);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private void OpenDataFolder(string id)
    {
        if (Find(id) is not { } p) { RefreshView(); return; }
        try { Ui.OpenFolder(_core.Desktop.DesktopDir(p)); }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private void Delete(string id)
    {
        if (Find(id) is not { } p) { RefreshView(); return; }
        var underProfiles = p.DesktopDir.StartsWith(Path.Combine("data", "profiles"), StringComparison.OrdinalIgnoreCase);
        var answer = MessageBox.Show(FindForm(),
            $"Remove profile '{p.Name}' from the list?" +
            (underProfiles ? "\n\nYes: also delete its data folder (sessions and sign-in are lost)\nNo: keep the folder" : ""),
            "ModelHop", underProfiles ? MessageBoxButtons.YesNoCancel : MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (answer is DialogResult.Cancel) return;
        var deleteData = answer == DialogResult.Yes;
        Exception? error = null;
        var cursor = Cursor.Current;
        try
        {
            Cursor.Current = Cursors.WaitCursor;
            _core.DeleteProfile(p.Id, deleteData: deleteData);
        }
        catch (Exception ex) { error = ex; }
        finally { Cursor.Current = cursor; }
        if (error is not null) Ui.Error(FindForm(), error);
        RefreshView();
        if (Find(p.Id) is not null) return; // still there (e.g. it is running)
        var text = !deleteData ? $"Removed \"{p.Name}\". Its data folder was kept."
            : error is null ? $"Removed \"{p.Name}\" and its data folder."
            : $"Removed \"{p.Name}\", but its data folder could not be deleted.";
        ShowPageNote(text, error is null ? Tone.Success : Tone.Warning, scroll: true);
    }

    private void OpenEditor(string id)
    {
        if (_editor is { } open && string.Equals(open.Id, id, StringComparison.OrdinalIgnoreCase))
        {
            FocusEditor();
            return;
        }
        if (Find(id) is not { } p) { RefreshView(); return; }
        CloseEditor();
        _editor = BuildEditor(p);
        Arrange();
        FocusEditor();
    }

    private void FocusEditor()
    {
        if (_editor is not { } editor) return;
        _page.ScrollControlIntoView(editor.Card);
        editor.NameBox.Focus();
        editor.NameBox.SelectAll();
    }

    private void CloseEditor()
    {
        if (_editor is not { } editor) return;
        _editor = null;
        foreach (var button in editor.Buttons) _tips.SetToolTip(button, null);
        _fits.Remove(editor.Card);
        _page.Controls.Remove(editor.Card);
        DisposeLater(editor.Card);
    }

    private void Save()
    {
        if (_editor is not { } editor) return;
        if (Find(editor.Id) is not { } p) { CloseEditor(); RefreshView(); return; }
        var cfg = _core.Store.Config;
        var thirdParty = editor.TypeBox.SelectedIndex == 1;
        var name = editor.NameBox.Text.Trim();
        var edited = new DesktopProfile
        {
            Id = p.Id,
            Name = name.Length == 0 ? p.Name : name,
            Mode = thirdParty ? DesktopMode.ThirdParty : DesktopMode.Official,
            RouteProviderId = thirdParty && editor.RouteBox.SelectedItem is ProviderConfig rp && cfg.FindProvider(rp.Id) is not null ? rp.Id : null,
            DesktopDir = p.DesktopDir,
            ClaudeConfigDir = p.ClaudeConfigDir,
            ThirdPartyConfigId = p.ThirdPartyConfigId,
        };
        if (edited.Mode != p.Mode && IsRunning(p))
        {
            Ui.Error(FindForm(), "Close this profile's Claude Desktop window before changing its type.");
            return;
        }
        try { _core.UpdateProfile(edited); }
        catch (Exception ex) { Ui.Error(FindForm(), ex); return; }
        try
        {
            _core.Desktop.PrepareProfile(edited);
            SetNote(p.Id, "Saved and profile settings written.", Tone.Success);
            CloseEditor();
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); } // saved; the editor stays open so "Write settings now" can be retried
        RefreshView();
    }

    /// <summary>Writes the saved profile's settings files (privacy env, 3P config) without starting Desktop.</summary>
    private void WriteSettings()
    {
        if (_editor is not { } editor) return;
        if (Find(editor.Id) is not { } p) { CloseEditor(); RefreshView(); return; }
        try
        {
            _core.Desktop.PrepareProfile(p);
            editor.LastNote = new Note("Profile settings written.", Tone.Success, DateTime.UtcNow);
            ApplyNote(editor.Message, editor.LastNote);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    // ------------------------------------------------------------------ building

    private TableLayoutPanel BuildHeader()
    {
        var title = new Label
        {
            Text = "Desktop profiles", AutoSize = true, Font = Theme.Title, ForeColor = Theme.Text,
            BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, 2),
        };
        var subtitle = new Label
        {
            Text = "Separate Claude Desktop setups, each with its own data folder.", AutoSize = true,
            MaximumSize = new Size(520, 0), Font = Theme.Body, ForeColor = Theme.Muted, BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 18),
        };
        var add = Kit.Button("New profile", (_, _) => AddProfile(), ButtonKind.Primary, Theme.GlyphAdd);
        add.Margin = new Padding(16, 0, 0, 0);
        add.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        Tip(add, "Create a profile with its own data folder");

        var header = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 2,
            BackColor = Theme.Window, Margin = Padding.Empty,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.Controls.Add(title, 0, 0);
        header.Controls.Add(add, 1, 0);
        header.Controls.Add(subtitle, 0, 1);
        return header;
    }

    private Card BuildAbout()
    {
        var card = new Card("Official vs 3P", "Every profile keeps its own data folder: sessions, settings and sign-in.");
        var official = new Badge("Official", Tone.Info);
        var thirdParty = new Badge("3P", Tone.Accent);
        var reserve = Math.Max(official.Width, thirdParty.Width) + 20;
        var table = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2,
            BackColor = Color.Transparent, Margin = Padding.Empty,
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        AddTypeRow(card, table, official, "Signs in with your claude.ai account and keeps every account feature.", reserve);
        AddTypeRow(card, table, thirdParty,
            "Runs on ModelHop gateway with your own providers. No sign-in, and several 3P profiles can run at once. " +
            "claude.ai account features (chat history, Remote Control, cloud sessions, connectors) are not available.", reserve);
        var code = Kit.Muted("In a 3P profile the Code tab runs on the provider's models, shown under Claude model names.");
        code.Margin = new Padding(0, 8, 0, 0);
        card.Add(table, code);
        Fit(card, code);
        return card;
    }

    private void AddTypeRow(Card card, TableLayoutPanel table, Badge badge, string text, int reserve)
    {
        var row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        badge.Margin = new Padding(0, 3, 12, 5);
        badge.Anchor = AnchorStyles.Left | AnchorStyles.Top;
        var label = Kit.Label(text);
        label.Margin = new Padding(0, 5, 0, 6);
        table.Controls.Add(badge, 0, row);
        table.Controls.Add(label, 1, row);
        Fit(card, label, reserve);
    }

    private ProfileView BuildCard(DesktopProfile p)
    {
        var id = p.Id;
        var state = HeaderBadge("Stopped", Tone.Neutral);
        var card = new Card(CardTitle(p.Name), null, state);

        var kind = new Badge("Official", Tone.Info) { Margin = new Padding(0, 2, 8, 2) };
        var provider = new Label
        {
            AutoSize = true, Font = Theme.Body, ForeColor = Theme.Text, BackColor = Color.Transparent, UseMnemonic = false,
            Margin = new Padding(0, 4, 10, 2),
        };
        // Gateway / account warnings join the row only while they apply (SetTail).
        var gateway = new Badge("Gateway stopped", Tone.Warning) { Margin = new Padding(0, 2, 6, 2) };
        var health = new Badge("", Tone.Danger) { Margin = new Padding(0, 2, 6, 2) };
        var info = Kit.Row(kind, provider);
        info.Margin = Padding.Empty;

        var folder = Kit.Muted("");
        folder.UseMnemonic = false;
        folder.Margin = new Padding(0, 4, 0, 0);

        var launch = Kit.Button("Launch", (_, _) => Launch(id), ButtonKind.Primary, Theme.GlyphPlay);
        var stop = Kit.Button("Stop", (_, _) => StopProfile(id), ButtonKind.Secondary, Theme.GlyphStop);
        var edit = Kit.Button("Edit", (_, _) => OpenEditor(id), ButtonKind.Secondary, GlyphEdit);
        var shortcut = Kit.Button("Shortcut", (_, _) => CreateShortcut(id), ButtonKind.Ghost, Theme.GlyphShortcut);
        var open = Kit.Button("Open folder", (_, _) => OpenDataFolder(id), ButtonKind.Ghost, Theme.GlyphFolder);
        var delete = Kit.Button("Delete", (_, _) => Delete(id), ButtonKind.Ghost, Theme.GlyphDelete);
        // Ghost buttons have no border; their own padding spaces them, so the row fits a 1000 px window.
        shortcut.Margin = open.Margin = delete.Margin = new Padding(0, 4, 0, 4);
        stop.Enabled = false;
        Tip(launch, "Start Claude Desktop with this profile");
        Tip(stop, "Close this profile's Claude Desktop windows");
        Tip(edit, "Change the name, type or provider");
        Tip(shortcut, "Put a shortcut to this profile on your desktop");
        Tip(open, "Open this profile's data folder");
        Tip(delete, "Remove this profile");
        // Two groups: when the card is too narrow for one line, Shortcut / Open folder / Delete move down together.
        var main = Kit.Row(launch, stop, edit);
        var more = Kit.Row(shortcut, open, delete);
        foreach (var group in new[] { main, more })
        {
            group.WrapContents = false;
            group.Margin = Padding.Empty;
        }
        var actions = Kit.Row(main, more);
        actions.Margin = new Padding(0, 10, 0, 0);

        var message = NoteLabel();
        card.Add(info, folder, actions, message);

        // The provider text stays next to the type badge; the rows wrap instead of running past the card.
        var badgeReserve = TextRenderer.MeasureText("Official", Theme.Small).Width + 24 + 30;
        Fit(card, info);
        Fit(card, provider, badgeReserve);
        Fit(card, folder);
        Fit(card, actions);
        Fit(card, message);
        Theme.Style(card, Theme.Surface);

        return new ProfileView
        {
            Id = id, Name = p.Name, Card = card, State = state, Kind = kind, Provider = provider, Info = info,
            Gateway = gateway, Health = health, Folder = folder, Stop = stop, Message = message,
            Buttons = new Control[] { launch, stop, edit, shortcut, open, delete },
        };
    }

    private EditorView BuildEditor(DesktopProfile p)
    {
        var card = new Card("Edit " + CardTitle(p.Name, 48), "Changes apply the next time this profile starts.");
        var name = Kit.TextBox(p.Name, FieldWidth);
        var type = Kit.Combo(FieldWidth);
        type.Items.AddRange(new object[] { TypeOfficial, TypeThirdParty });
        type.SelectedIndex = p.Mode == DesktopMode.ThirdParty ? 1 : 0;
        var route = Kit.Combo(FieldWidth);
        var providers = FillRoutes(route, p.RouteProviderId);
        route.Enabled = type.SelectedIndex == 1;
        type.SelectedIndexChanged += (_, _) => route.Enabled = type.SelectedIndex == 1;
        var folders = Kit.Muted(FoldersText(p), FieldWidth);
        folders.UseMnemonic = false;

        var form = Kit.Form(FieldWidth);
        Kit.Field(form, "Name", name);
        Kit.Field(form, "Type", type);
        Kit.Field(form, "3P provider", route, "Pin one provider, or follow the one active in the tray.");
        Kit.Field(form, "Folders", folders);

        var save = Kit.Button("Save", (_, _) => Save(), ButtonKind.Primary, Theme.GlyphSave);
        var cancel = Kit.Button("Cancel", (_, _) => CloseEditor(), ButtonKind.Secondary);
        var write = Kit.Button("Write settings now", (_, _) => WriteSettings(), ButtonKind.Ghost, Theme.GlyphRefresh);
        Tip(write, "Write this profile's saved settings to its folders without starting Desktop");
        var buttons = Kit.Row(save, cancel, write);
        buttons.Margin = new Padding(0, 12, 0, 0);
        var message = NoteLabel();
        card.Add(form, buttons, message);
        Fit(card, buttons);
        Fit(card, message);

        name.KeyDown += (_, e) =>
        {
            if (e.KeyCode is not (Keys.Enter or Keys.Escape)) return;
            e.SuppressKeyPress = true;
            var accept = e.KeyCode == Keys.Enter;
            BeginInvoke(new Action(() => { if (accept) Save(); else CloseEditor(); }));
        };
        Theme.Style(card, Theme.Surface);

        return new EditorView
        {
            Id = p.Id, Card = card, NameBox = name, TypeBox = type, RouteBox = route, Folders = folders, Message = message,
            Buttons = new Control[] { write }, Providers = providers,
        };
    }

    /// <summary>"Follow the active provider" + every provider; selects <paramref name="selectedId"/>. Returns the list signature.</summary>
    private string FillRoutes(ComboBox route, string? selectedId)
    {
        var providers = _core.Store.Config.Providers.ToList();
        route.BeginUpdate();
        try
        {
            route.Items.Clear();
            route.Items.Add(FollowActive);
            foreach (var provider in providers) route.Items.Add(provider);
            var pick = selectedId is null ? null
                : providers.FirstOrDefault(x => string.Equals(x.Id, selectedId, StringComparison.OrdinalIgnoreCase));
            var index = pick is null ? 0 : route.Items.IndexOf(pick);
            route.SelectedIndex = index < 0 ? 0 : index;
        }
        finally { route.EndUpdate(); }
        return ProvidersSignature(providers);
    }

    /// <summary>
    /// Puts the page in order: header, notice, status line, one card per profile (the editor under its profile), help.
    /// Optional parts are added or removed rather than hidden: WinForms re-sorts siblings by window z-order when a
    /// control gets its window, and a hidden control (no window yet) would end up after the cards.
    /// </summary>
    private void Arrange()
    {
        var wanted = new List<Control> { _header };
        if (_showNotice) wanted.Add(_notice);
        if (_pageNote is not null) wanted.Add(_pageStatus);
        foreach (var id in _order)
        {
            if (!_cards.TryGetValue(id, out var view)) continue;
            wanted.Add(view.Card);
            if (_editor is { } editor && string.Equals(editor.Id, id, StringComparison.OrdinalIgnoreCase)) wanted.Add(editor.Card);
        }
        if (_signature is not null && _order.Count == 0) wanted.Add(_empty);
        wanted.Add(_about);

        _page.SuspendLayout();
        try
        {
            foreach (var stray in _page.Controls.Cast<Control>().Where(c => !wanted.Contains(c)).ToList())
                _page.Controls.Remove(stray);
            for (var i = 0; i < wanted.Count; i++)
            {
                if (wanted[i].Parent != _page) _page.Controls.Add(wanted[i]);
                if (_page.Controls.GetChildIndex(wanted[i]) != i) _page.Controls.SetChildIndex(wanted[i], i);
            }
        }
        finally { _page.ResumeLayout(true); }
        FitAll();
    }

    private void Discard(ProfileView view)
    {
        foreach (var button in view.Buttons) _tips.SetToolTip(button, null);
        _fits.Remove(view.Card);
        view.Card.Parent?.Controls.Remove(view.Card);
        foreach (var badge in new Control[] { view.Gateway, view.Health })
            if (badge.Parent is null) badge.Dispose(); // not in the row right now, so the card will not dispose it
        DisposeLater(view.Card);
    }

    /// <summary>
    /// Optional controls at the end of a row, in a fixed order. Like the page's optional parts they are added or
    /// removed rather than hidden, so the order holds once the row has windows.
    /// </summary>
    private static void SetTail(FlowLayoutPanel row, int fixedCount, params (Control Control, bool Show)[] items)
    {
        var want = items.Where(i => i.Show).Select(i => i.Control).ToList();
        var have = row.Controls.Cast<Control>().Skip(fixedCount).ToList();
        if (want.SequenceEqual(have)) return;
        row.SuspendLayout();
        try
        {
            foreach (var control in have) row.Controls.Remove(control);
            foreach (var control in want) row.Controls.Add(control);
        }
        finally { row.ResumeLayout(true); }
    }

    /// <summary>Disposes after the current event, so a card can be removed from its own button's Click handler.</summary>
    private void DisposeLater(Control control)
    {
        if (control.IsDisposed) return;
        try
        {
            if (IsHandleCreated && !IsDisposed && !Disposing)
            {
                BeginInvoke(new Action(() => { if (!control.IsDisposed) control.Dispose(); }));
                return;
            }
        }
        catch (InvalidOperationException) { /* no message loop any more: dispose right away */ }
        control.Dispose();
    }

    // ------------------------------------------------------------------ helpers

    private void Fit(Card card, Control control, int reserve = 0)
    {
        if (!_fits.TryGetValue(card, out var items))
        {
            items = new List<(Control Control, int Reserve)>();
            _fits[card] = items;
            card.SizeChanged += (_, _) => FitCard(card);
        }
        items.Add((control, reserve));
    }

    private void FitCard(Card card)
    {
        if (!_fits.TryGetValue(card, out var items)) return;
        // PageHost stretches cards by setting MinimumSize = MaximumSize = page width.
        var width = card.MinimumSize.Width > 0 ? card.MinimumSize.Width : card.Parent == _page ? card.Width : 0;
        var inner = width - card.Padding.Horizontal;
        if (inner < 240) return;
        foreach (var (control, reserve) in items)
        {
            var size = new Size(Math.Max(160, inner - reserve), 0);
            if (control.MaximumSize != size) control.MaximumSize = size;
        }
    }

    private void FitAll()
    {
        foreach (var card in _fits.Keys.ToList()) FitCard(card);
    }

    private void SetNote(string profileId, string text, Tone tone)
    {
        var note = new Note(text, tone, DateTime.UtcNow);
        _notes[profileId] = note;
        if (_cards.TryGetValue(profileId, out var view)) ApplyNote(view.Message, note);
    }

    private void ShowPageNote(string text, Tone tone, bool scroll)
    {
        try
        {
            _pageNote = new Note(text, tone, DateTime.UtcNow);
            UpdatePageStatus();
            Arrange();
            if (scroll && _pageStatus.Parent == _page) _page.ScrollControlIntoView(_pageStatus);
        }
        catch { /* only a status line */ }
    }

    /// <summary>Text and colour of the page status line; drops the note once it is old. Arrange adds or removes the line.</summary>
    private void UpdatePageStatus()
    {
        if (_pageNote is not { } note) return;
        if (DateTime.UtcNow - note.At >= NoteLifetime)
        {
            _pageNote = null;
            return;
        }
        SetText(_pageStatus, note.Text);
        var color = Theme.ToneColor(note.Tone);
        if (_pageStatus.ForeColor != color) _pageStatus.ForeColor = color;
    }

    private static void ApplyNote(Label label, Note? note)
    {
        if (note is not null && DateTime.UtcNow - note.At < NoteLifetime)
        {
            SetText(label, note.Text);
            var color = Theme.ToneColor(note.Tone);
            if (label.ForeColor != color) label.ForeColor = color;
            label.Visible = true;
        }
        else label.Visible = false;
    }

    private void ExpireNotes()
    {
        var now = DateTime.UtcNow;
        foreach (var (id, note) in _notes.ToList())
        {
            if (now - note.At < NoteLifetime) continue;
            _notes.Remove(id);
            if (_cards.TryGetValue(id, out var view)) ApplyNote(view.Message, null);
        }
        if (_pageNote is not null && now - _pageNote.At >= NoteLifetime)
        {
            _pageNote = null;
            Arrange();
        }
        if (_editor is { LastNote: { } last } editor && now - last.At >= NoteLifetime)
        {
            editor.LastNote = null;
            ApplyNote(editor.Message, null);
        }
    }

    /// <summary>
    /// Looks the profile up again by id at the moment of the action, so a card or editor whose profile was changed or
    /// removed in the meantime never acts on stale data or an index past the end of the list.
    /// </summary>
    private DesktopProfile? Find(string? id)
    {
        try { return _core.Store.Config.FindProfile(id); }
        catch (Exception) { return null; }
    }

    private bool IsRunning(DesktopProfile p)
    {
        try { return _core.Desktop.IsRunning(p); }
        catch (Exception) { return false; }
    }

    private string ProviderText(DesktopProfile p, AppConfig cfg)
    {
        if (p.Mode == DesktopMode.Official) return "claude.ai account";
        if (p.RouteProviderId is null) return "Follows the active provider: " + (_core.ActiveProvider?.Name ?? "none selected");
        return "Provider: " + (cfg.FindProvider(p.RouteProviderId)?.Name ?? p.RouteProviderId + " (not found)");
    }

    private AccountStatus? ProviderHealth(DesktopProfile p, AppConfig cfg)
    {
        var id = p.RouteProviderId ?? cfg.ActiveProviderId;
        return string.IsNullOrEmpty(id) ? null : _core.Health(id);
    }

    private void Tip(Control control, string text) => _tips.SetToolTip(control, text);

    private static Badge HeaderBadge(string text, Tone tone) => new(text, tone) { Margin = new Padding(0, 1, 0, 0) };

    private static Label NoteLabel() => new()
    {
        AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, BackColor = Color.Transparent, UseMnemonic = false,
        Margin = new Padding(0, 6, 0, 0), Visible = false,
    };

    private static void SetText(Control control, string text)
    {
        if (control.Text != text) control.Text = text;
    }

    private static void SetBadge(Badge badge, string text, Tone tone)
    {
        if (badge.Text != text) badge.Text = text;
        if (badge.Tone != tone) badge.Tone = tone;
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";

    /// <summary>Card titles are plain labels: keep them short and show "&amp;" literally.</summary>
    private static string CardTitle(string name, int max = 60) => Shorten(name, max).Replace("&", "&&");

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string FoldersText(DesktopProfile p) => $"Desktop: {p.DesktopDir}\nClaude Code: {p.ClaudeConfigDir}";

    private static string ProvidersSignature(IEnumerable<ProviderConfig> providers) =>
        string.Join("\n", providers.Select(x => x.Id + "\t" + x.Name));

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _tips.Dispose();
            // Optional parts that are off the page right now are not disposed with it.
            foreach (var part in new Control[] { _notice, _pageStatus, _empty })
                if (part.Parent is null) part.Dispose();
            foreach (var view in _cards.Values)
                foreach (var badge in new Control[] { view.Gateway, view.Health })
                    if (badge.Parent is null) badge.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed record Note(string Text, Tone Tone, DateTime At);

    /// <summary>The controls of one profile card that change after it is built.</summary>
    private sealed class ProfileView
    {
        public required string Id { get; init; }
        /// <summary>Name the card title was built with; a rename rebuilds the card.</summary>
        public required string Name { get; init; }
        public required Card Card { get; init; }
        public required Badge State { get; init; }
        public required Badge Kind { get; init; }
        public required Label Provider { get; init; }
        /// <summary>Type badge and provider text, then the optional warning badges.</summary>
        public required FlowLayoutPanel Info { get; init; }
        public required Badge Gateway { get; init; }
        public required Badge Health { get; init; }
        public required Label Folder { get; init; }
        public required KitButton Stop { get; init; }
        public required Label Message { get; init; }
        public required Control[] Buttons { get; init; }
    }

    /// <summary>The editor card for one profile (built when Edit is pressed, disposed when it closes).</summary>
    private sealed class EditorView
    {
        public required string Id { get; init; }
        public required Card Card { get; init; }
        public required TextBox NameBox { get; init; }
        public required ComboBox TypeBox { get; init; }
        public required ComboBox RouteBox { get; init; }
        public required Label Folders { get; init; }
        public required Label Message { get; init; }
        public required Control[] Buttons { get; init; }
        /// <summary>Provider list the route box was filled from.</summary>
        public required string Providers { get; set; }
        public Note? LastNote { get; set; }
    }
}
