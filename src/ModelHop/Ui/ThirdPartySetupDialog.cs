using ModelHop.Core;
using ModelHop.Core.Gateway;

namespace ModelHop.Ui;

/// <summary>
/// Claude Desktop only applies third-party settings entered in its own configuration window
/// (Developer > Configure Third-Party Inference…). This dialog walks through it with copyable values.
/// </summary>
internal sealed class ThirdPartySetupDialog : Form
{
    public ThirdPartySetupDialog(AppCore core, DesktopProfile profile)
    {
        Text = "Connect Claude Desktop to ModelHop gateway";
        Font = Ui.Base;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);
        TopMost = true;

        var cfg = core.Store.Config;
        var baseUrl = $"http://127.0.0.1:{cfg.Gateway.Port}" +
                      (profile.RouteProviderId is null ? "" : $"/p/{Uri.EscapeDataString(profile.RouteProviderId)}");
        var models = string.Join(", ", ClaudeSlots.All.Select(s => s.Id));
        var route = profile.RouteProviderId is null
            ? $"the provider selected in the tray (now: {core.ActiveProvider?.Name ?? "none"})"
            : cfg.FindProvider(profile.RouteProviderId)?.Name ?? profile.RouteProviderId;

        var body = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };
        body.Controls.Add(Ui.Heading($"Connect \"{profile.Name}\" to the gateway"));
        body.Controls.Add(Ui.Hint("Claude Desktop only uses third-party settings that are entered in its own configuration window. " +
                                  $"Do this once for this profile. Afterwards Desktop's requests go to {route}.", 640));

        body.Controls.Add(Ui.Text("1. Start the profile", Ui.Bold));
        body.Controls.Add(Ui.Row(Ui.Button($"Launch \"{profile.Name}\"", (_, _) =>
        {
            try { core.Desktop.Launch(profile); }
            catch (Exception ex) { Ui.Error(this, ex); }
        }, primary: true)));

        body.Controls.Add(Ui.Text("2. On its sign-in screen (do not sign in), open the ☰ menu at the top-left and choose " +
                                  "Help → Troubleshooting → Enable Developer Mode.", Ui.Bold, null, 640));
        body.Controls.Add(Ui.Text("3. Open ☰ → Developer → Configure Third-Party Inference… and enter these values:", Ui.Bold, null, 640));

        var table = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Margin = new Padding(16, 4, 0, 8) };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 390));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        AddValue(table, "Provider", "Gateway", copy: false);
        AddValue(table, "Gateway base URL", baseUrl);
        AddValue(table, "Gateway API key", core.Store.LocalToken, secret: true);
        AddValue(table, "Auth scheme", "x-api-key", copy: false);
        AddValue(table, "Models", models);
        body.Controls.Add(table);
        body.Controls.Add(Ui.Hint("The models line is optional when model discovery is on: the gateway lists them itself. " +
                                  "Desktop keeps showing Claude model names; the gateway maps them to the provider's models " +
                                  "(see the Traffic tab for every request).", 640));

        body.Controls.Add(Ui.Text("4. Click Apply Changes, then Save & Restart. On the sign-in screen pick the option to start " +
                                  "with this configuration.", Ui.Bold, null, 640));
        body.Controls.Add(Ui.Hint("ModelHop must be running (it is the gateway). If the window reports a connection error, " +
                                  "check the Traffic tab and the gateway status on the Overview tab.", 640));

        var close = Ui.Button("Close", (_, _) => Close());
        body.Controls.Add(Ui.Row(close));
        CancelButton = close;
        Controls.Add(body);
    }

    private void AddValue(TableLayoutPanel table, string label, string value, bool copy = true, bool secret = false)
    {
        var row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 8, 3) }, 0, row);
        var box = new TextBox
        {
            Text = value,
            ReadOnly = true,
            Font = Ui.Mono,
            Width = 380,
            UseSystemPasswordChar = secret,
            Margin = new Padding(3, 5, 3, 3),
        };
        table.Controls.Add(box, 1, row);
        if (copy)
        {
            var b = Ui.Button("Copy", (_, _) =>
            {
                Clipboard.SetText(value);
                ((Button)table.GetControlFromPosition(2, row)!).Text = "Copied ✓";
            });
            table.Controls.Add(b, 2, row);
        }
    }
}
