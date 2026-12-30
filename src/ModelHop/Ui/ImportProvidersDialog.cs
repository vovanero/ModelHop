using ModelHop.Core;

namespace ModelHop.Ui;

/// <summary>Shows what an import found, so nothing is added that the person did not expect.</summary>
internal sealed class ImportProvidersDialog : DialogBase
{
    private readonly List<(CheckBox Box, ImportedProvider Item)> _rows = new();

    /// <param name="updates">True for an entry that updates a provider that already exists.</param>
    /// <param name="source">Where the entries come from, e.g. a file name.</param>
    public ImportProvidersDialog(IReadOnlyList<ImportedProvider> items, Func<ImportedProvider, bool> updates, string source)
        : base("Import providers", "Import", "Import providers",
            $"Found {items.Count} in {source}. Untick what you do not want.", Theme.GlyphDownload)
    {
        var list = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoScroll = true,
            MinimumSize = new Size(ContentWidth, 0),
            MaximumSize = new Size(ContentWidth, 330),
            Margin = new Padding(0, 0, 0, 10),
            BackColor = Theme.Surface,
        };
        foreach (var item in items)
        {
            var host = Uri.TryCreate(item.BaseUrl, UriKind.Absolute, out var uri) ? uri.Host : item.BaseUrl;
            var models = !item.HasModels ? "the template's models"
                : string.Join(", ", new[] { item.Opus, item.Sonnet, item.Haiku }.Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
            var box = new CheckBox
            {
                Text = $"{item.Name}  ({(updates(item) ? "updates the existing one" : "new")})\n" +
                       $"{host}  ·  {(item.ApiKey is null ? "no key in the file" : "key " + item.MaskedKey)}  ·  {models}",
                Checked = true,
                AutoSize = true,
                MaximumSize = new Size(ContentWidth - 26, 0),
                CheckAlign = ContentAlignment.TopLeft,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                Font = Theme.Body,
                Margin = new Padding(2, 4, 0, 8),
            };
            _rows.Add((box, item));
            list.Controls.Add(box);
        }
        Body.Controls.Add(list);
        AddHint("Keys are stored in the encrypted vault. The file itself is not changed: delete it if it should not keep your keys in plain text.");
    }

    public List<ImportedProvider> Chosen => _rows.Where(r => r.Box.Checked).Select(r => r.Item).ToList();

    protected override void OnOk()
    {
        if (Chosen.Count == 0) { ShowError("Tick at least one provider, or press Cancel."); return; }
        Done();
    }
}
