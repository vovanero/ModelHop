using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ModelHop.Core;
using ModelHop.Core.Gateway;

namespace ModelHop.Ui;

/// <summary>
/// --render-screens &lt;folder&gt; [--dark]: builds the main window with demo data in a temporary folder (off screen)
/// and saves every page as a PNG, for design review without touching the real portable folder.
/// </summary>
internal static class ScreenRenderer
{
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    private static readonly (int Index, string Name)[] Pages =
    {
        (Tabs.Overview, "home"), (Tabs.Providers, "providers"), (Tabs.Profiles, "profiles"), (Tabs.Cli, "claude-code"), (Tabs.Rules, "rules"),
        (Tabs.Traffic, "traffic"), (Tabs.Logs, "logs"), (Tabs.Privacy, "privacy"), (Tabs.Security, "settings"),
    };

    public static int Run(string outDir, bool dark)
    {
        Theme.Apply(dark);
        Theme.ApplyNativeColorMode();
        Directory.CreateDirectory(outDir);
        var root = Path.Combine(Path.GetTempPath(), "mhp-screens-" + Guid.NewGuid().ToString("N")[..8]);
        var core = new AppCore(new PortablePaths(root));
        try
        {
            core.Store.Load();
            // Demo data lives in a temp folder; never touch the real user's .claude folder.
            core.Store.Update(c =>
            {
                c.Gateway.Port = 47998;
                c.Gateway.AutoStart = false;
                c.Rules.UserFolder = false;
                c.Rules.Text = ClaudeRules.EnglishCodeTemplate;
            });
            core.Vault.Open();
            Task.Run(() => core.Gateway.StartAsync(47998)).Wait();

            var zai = core.AddProvider(Presets.Find("zai")!, "Z.ai GLM");
            zai.Models.Default = "glm-5.3";
            zai.ContextWindow = 200_000;
            zai.KnownModels = new List<string> { "glm-5.3", "glm-5.3-flash", "glm-4.6", "glm-4.5-air" };
            core.SaveProvider(zai, "demo-key");
            var ds = core.AddProvider(Presets.Find("deepseek")!, "DeepSeek");
            core.SaveProvider(ds, "demo-key");
            var or = core.AddProvider(Presets.Find("openrouter")!, "OpenRouter");
            core.SaveProvider(or, "demo-key");
            core.SetActiveProvider(zai.Id);
            core.Store.Update(c => { c.Cli.CommandOn = true; c.Cli.OpensWith = zai.Id; });
            core.AddProfile("Work account", DesktopMode.Official, null);
            core.AddProfile("DeepSeek desktop", DesktopMode.ThirdParty, ds.Id);

            var now = DateTime.Now;
            var demo = new (int Min, ProviderConfig P, string In, string Out, int Status, long I, long O, string? Error)[]
            {
                (1, zai, "claude-opus-5-5", "glm-5.3", 200, 13_213, 167, null),
                (2, zai, "claude-haiku-5-5", "glm-4.5-air", 200, 725, 187, null),
                (4, ds, "claude-sonnet-5-5", "deepseek-flash", 200, 9_840, 512, null),
                (6, or, "claude-opus-5-5", "openai/gpt-5", 402, 0, 0, "Insufficient credits. Add more at openrouter.ai/settings/credits"),
                (9, zai, "claude-opus-5-5", "glm-5.3", 200, 14_922, 199, null),
            };
            foreach (var d in demo.Reverse()) // oldest first, as they would come in
            {
                var e = new RequestLogEntry(now.AddMinutes(-d.Min), "active", d.P.Id, d.P.Name, "POST", "/v1/messages", d.In, d.Out,
                    d.Status, 2_000 + d.Min * 350, d.I, d.O, true, d.Status == 200 ? "sanitized: output_config" : null, d.Error);
                core.Usage.Record(e);
                core.Traffic.Add(e);
            }

            using var form = new MainForm(core)
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-4000, -4000),
                ShowInTaskbar = false,
                Size = new Size(1240, 840),
            };
            form.Show();
            Pump();
            foreach (var (index, name) in Pages)
            {
                form.ShowTab(index);
                Pump();
                Capture(form, Path.Combine(outDir, $"{(dark ? "dark" : "light")}-{index}-{name}.png"));
                // Long pages: a second shot scrolled to the end, so cards below the fold can be reviewed too.
                if (FindHost(form) is { VerticalScroll.Visible: true } host)
                {
                    host.AutoScrollPosition = new Point(0, short.MaxValue);
                    Pump();
                    Capture(form, Path.Combine(outDir, $"{(dark ? "dark" : "light")}-{index}-{name}-end.png"));
                }
            }
            // Setup's window, as shown when an existing setup can be brought along.
            using (var setup = new InstallDialog(AppInstaller.DefaultFolder, Path.Combine(root, "ModelHopPortable"), update: false)
                   { StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000), ShowInTaskbar = false })
            {
                setup.Show();
                Pump();
                Capture(setup, Path.Combine(outDir, $"{(dark ? "dark" : "light")}-setup.png"));
            }

            // The import preview, with what a small notes file would give.
            var sample = ProviderImport.Parse(
                "OrcaRouter\nhttps://api.orcarouter.ai/v1/chat/completions\nkey: sk-demo-0123456789abcdef0123\nmodel: anthropic/claude-opus-5\n\n" +
                "DEEPSEEK_API_KEY=sk-demo-abcdef0123456789abcd\n\n" +
                "ANTHROPIC_BASE_URL=https://api.z.ai/api/anthropic\nANTHROPIC_AUTH_TOKEN=demo0123456789abcdef0123456789ab.Demo1234\nANTHROPIC_MODEL=glm-5.3");
            using (var import = new ImportProvidersDialog(sample, item => core.FindImportTarget(item) is not null, "providers.txt")
                   { StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000), ShowInTaskbar = false })
            {
                import.Show();
                Pump();
                Capture(import, Path.Combine(outDir, $"{(dark ? "dark" : "light")}-import.png"));
            }

            form.AllowClose = true;
            form.Close();
            return 0;
        }
        finally
        {
            core.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { Directory.Delete(root, recursive: true); } catch { /* temp */ }
        }
    }

    private static PageHost? FindHost(Control parent)
    {
        foreach (Control c in parent.Controls)
        {
            if (!c.Visible) continue;
            if (c is PageHost host) return host;
            if (FindHost(c) is { } inner) return inner;
        }
        return null;
    }

    private static void Pump()
    {
        for (var i = 0; i < 12; i++)
        {
            Application.DoEvents();
            Thread.Sleep(25);
        }
    }

    private static void Capture(Form form, string file)
    {
        // DrawToBitmap draws the whole window, title bar included, so the bitmap needs the window size.
        using var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(Point.Empty, form.Size));
        bmp.Save(file, ImageFormat.Png);
    }

    public static int RunLogged(string outDir, bool dark)
    {
        try { return Run(outDir, dark); }
        catch (Exception ex)
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "render-error.txt"), ex.ToString());
            return 2;
        }
    }
}
