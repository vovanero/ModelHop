# ModelHop UI kit

WinForms (.NET 10), no third-party packages. Everything visual goes through `Theme` and the kit controls so light
and dark mode both work. **Never hard-code colours or fonts**; use `Theme.*`.

## Theme (`Ui/Kit/Theme.cs`)
- Colours: `Theme.Window` (page background), `Surface` (cards), `SurfaceAlt` (inputs, hover), `Border`, `Text`, `Muted`,
  `Accent` (violet, primary actions), `AccentSoft`, `OnAccent`, `Success`, `Warning`, `Danger`, `Info`, `Theme.Dark`.
- Fonts: `Theme.Body`, `Small`, `Strong`, `Section` (card titles), `Title` (page title), `Stat` (big numbers), `Mono`,
  `Theme.Icon(size)` for Segoe Fluent/MDL2 glyphs (`Theme.GlyphHome`, `GlyphPlay`, `GlyphStop`, `GlyphAdd`, `GlyphDelete`,
  `GlyphFolder`, `GlyphRefresh`, `GlyphCheck`, `GlyphWarning`, `GlyphKey`, `GlyphCopy`, `GlyphSave`, `GlyphSearch`,
  `GlyphTerminal`, `GlyphShortcut`, `GlyphMore`, `GlyphShield`, `GlyphLock`, `GlyphUnlock`, `GlyphGateway`, `GlyphSparkle`, `GlyphDownload`, ...).
- `Theme.ToneColor(Tone)`, `Theme.Mix(a, b, t)`, `Theme.RoundRect(rect, radius)`, `Theme.Smooth(g)`.
- `Theme.Style(control, background)` colours standard controls (TextBox, ComboBox, Label, CheckBox, ListView, ...);
  MainForm calls it for every page after `RefreshView`, so plain controls are themed automatically.

## Controls (`Ui/Kit/Controls.cs`)
- `new Card(title, subtitle, headerAction)` — rounded surface. Add content with `card.Add(a, b, c)` or `card.Content.Controls.Add(...)`.
  `headerAction` is an optional control shown at the right of the title (e.g. a Ghost button or Badge).
- `KitButton` — `Kit.Button(text, onClick, ButtonKind.Primary|Secondary|Ghost|Danger, glyph)`. One Primary per card at most.
- `Badge(text, Tone)` — pill with dot: `Tone.Success` (running/ok), `Warning`, `Danger` (errors), `Info`, `Accent`, `Neutral`.
- `ToggleSwitch(text)` — a CheckBox drawn as a switch (`Checked`, `CheckedChanged` work as usual). Use for on/off settings.
- `StatTile(caption, value, tone)` — big number + caption (dashboards). Set `.Value`, `.Caption`, `.Tone`.
- `NavButton` — sidebar only.
- `PageHost` — the scrolling page body; stretches `Card`s and `TableLayoutPanel`s (and controls with `Tag = "stretch"`) to the
  page width (max 1100).

## Helpers (`Ui/Kit/Kit.cs`)
- `var page = Kit.Page(this, "Title", "One-line subtitle");` adds a `PageHost` to the page UserControl and returns it.
  Add cards to `page.Controls`.
- `Kit.Columns(cardA, cardB[, cardC])` — equal-width columns (dashboard rows).
- `Kit.Row(...)` (left-to-right, wraps), `Kit.Stack(...)` (top-down).
- `Kit.Form()` + `Kit.Field(form, "Label", control, optionalHint)` — label/field grid (label 170 px, field 460 px).
- `Kit.Label`, `Kit.Muted` (small grey hint), `Kit.Strong`, `Kit.Section`, `Kit.Divider()`, `Kit.TextBox(...)`, `Kit.Combo(width, editable)`.
- The older `Ui.*` helpers (`Ui.Button`, `Ui.Group`, `Ui.Text`, `Ui.Hint`, `Ui.Form`, `Ui.AddRow`, `Ui.Box`, `Ui.Row`, `Ui.Stack`) now
  return kit controls too, so existing code keeps compiling; prefer `Kit.*` in new code.
- `ComboSearch.Attach(combo, () => listOfStrings)` — search-as-you-type for long model lists (in `Ui/Ui.cs`).

## Page contract
- Pages are `UserControl`s implementing `IPage { void RefreshView(); }` (interface declared in `OverviewPage.cs`).
- `RefreshView` is called when the page is shown and whenever config, vault, gateway, active provider or account health change.
  It must be idempotent, must not overwrite a field the user is editing (check `ContainsFocus`), and must not throw.
- Pages talk to `AppCore` only (`_core.Store`, `_core.Vault`, `_core.Gateway`, `_core.Desktop`, `_core.Cli`, `_core.Usage`,
  `_core.Traffic`, `_core.Health(id)`, `_core.CheckAccountAsync`, `_core.AutoConfigureModelsAsync`, ...). Do not change Core.
- Launching Desktop profiles always goes through `DesktopActions.Launch(core, profile, owner)`.
- Status/result messages: a `Label` near the action (green `Theme.Success`, amber `Theme.Warning`, red `Theme.Danger`), or `Ui.Error/Info/Confirm` dialogs.

## Visual rules
- Calm, modern Windows 11 / GitHub Desktop style: neutral surfaces, generous spacing, one accent colour.
- Page = title + one-line subtitle, then cards. Card = short title + optional one-line subtitle + content.
- Show state with Badges and StatTiles rather than coloured sentences. Keep hints to one short line (`Kit.Muted`).
- Put rarely used or technical options in a card titled "Advanced" at the bottom of the page.
- Layout must work from a 1000 px wide window (page content ~ 680 px) up to wide screens. Field widths <= 460 px.
- All UI text is English. Keep wording short and concrete.
