using System.Diagnostics;

namespace QcModelMaker;

internal sealed partial class MainForm : Form
{
    private static readonly Color Surface = Color.FromArgb(248, 247, 244);
    private static readonly Color Ink = Color.FromArgb(38, 37, 34);
    private static readonly Color Muted = Color.FromArgb(100, 91, 84);
    private static readonly Color Accent = Color.FromArgb(155, 62, 25);
    private static readonly Color Edge = Color.FromArgb(224, 218, 210);
    private readonly string workspace;
    private readonly Label gamePath = LabelFor("Looking for Team Fortress 2…", 9, Muted);
    private readonly Label cfgGamePath = LabelFor("Looking for Team Fortress 2…", 9, Muted);
    private readonly CosmeticPicker qcCosmetics = new(includeStyles: true) { Name = "qcCosmetics" };
    private readonly CosmeticPicker cfgCosmetics = new(includeStyles: false) { Name = "cfgCosmetics" };
    private readonly Control cfgResult;
    private readonly TextBox target = new()
    {
        AccessibleName = "Model path", Text = "freak_fortress_2/dummy/dummy.mdl", Dock = DockStyle.Fill
    };
    private readonly Label destination = LabelFor("", 9, Muted);
    private readonly TextBox log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill,
        Font = new Font("Consolas", 9), BackColor = Color.White, ForeColor = Ink
    };
    private readonly Button locate = ButtonFor("Browse TF2");
    private readonly Button locateCfg = ButtonFor("Browse TF2");
    private readonly CheckBox keepQc = new()
    {
        Text = "Keep QC files", Checked = true, AutoSize = true, Anchor = AnchorStyles.Left
    };
    private readonly CheckBox exportMaterials = new()
    {
        Text = "Export materials", Checked = true, AutoSize = true, Anchor = AnchorStyles.Left
    };
    private readonly Button build = ButtonFor("Build model", true);
    private readonly Button cancel = ButtonFor("Cancel");
    private readonly Button showOutput = ButtonFor("Open output");
    private readonly Button showProgress = ButtonFor("Open progress");
    private readonly Label status = LabelFor("", 9, Muted);
    private Tf2? tf2;
    private bool scanning;
    private CancellationTokenSource? activeBuild;

    public MainForm(string workspace)
    {
        this.workspace = workspace;
        Text = Program.AppName;
        Font = new Font("Segoe UI", 10);
        BackColor = Surface;
        ForeColor = Ink;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(880, 650);
        ClientSize = new Size(1050, 730);
        AutoScaleMode = AutoScaleMode.Dpi;

        var root = Table(1, 2, new Padding(22, 16, 22, 16));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(root);

        var heading = LabelFor(Program.AppName, 25, Ink, FontStyle.Bold);
        root.Controls.Add(heading, 0, 0);

        var tabs = new TabControl { Name = "toolTabs", AccessibleName = "Tools", Dock = DockStyle.Fill, Margin = Padding.Empty };
        var modelTab = new TabPage("QC Model Maker") { BackColor = Surface, Padding = new Padding(10) };
        var cfgTab = new TabPage("CFG Model Maker") { BackColor = Surface, Padding = new Padding(10) };
        var downloaderTab = new TabPage("CFG Download Writer") { BackColor = Surface, Padding = new Padding(10) };
        tabs.TabPages.AddRange([modelTab, cfgTab, downloaderTab]);
        root.Controls.Add(tabs, 0, 1);
        downloaderTab.Controls.Add(CreateDownloaderWriter());
        cfgResult = CreateCfgResult();
        cfgTab.Controls.Add(CreateModelPage(cfgCosmetics, cfgResult, cfgGamePath, locateCfg));
        modelTab.Controls.Add(CreateModelPage(qcCosmetics, CreateQcResult(), gamePath, locate));

        target.TextChanged += (_, _) => UpdateControls();
        build.Click += async (_, _) => await Build();
        cancel.Click += (_, _) => { cancel.Enabled = false; activeBuild?.Cancel(); };
        showOutput.Click += (_, _) => OpenOutput();
        showProgress.Click += (_, _) => OpenFolder("progress");
        Shown += async (_, _) => await LoadGame(null);
        FormClosing += (_, e) =>
        {
            if (activeBuild == null) return;
            e.Cancel = true;
            activeBuild.Cancel();
            status.Text = "Cancelling build…";
        };
        UpdateControls();
    }

    private Control CreateModelPage(Control picker, Control result, Label path, Button browse)
    {
        var modelPage = Table(1, 2, Padding.Empty);
        modelPage.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        modelPage.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var install = Table(2, 1, new Padding(12, 3, 10, 3));
        install.BackColor = Color.White;
        install.Margin = new Padding(0, 0, 0, 12);
        install.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        install.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        path.AutoEllipsis = true;
        install.Controls.Add(path, 0, 0);
        install.Controls.Add(browse, 1, 0);
        browse.Click += async (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "Select the Team Fortress 2 folder" };
            if (tf2 != null) dialog.SelectedPath = tf2.Root;
            if (dialog.ShowDialog(this) == DialogResult.OK) await LoadGame(dialog.SelectedPath);
        };
        modelPage.Controls.Add(install, 0, 0);

        var panes = Table(2, 1, Padding.Empty);
        panes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        panes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        modelPage.Controls.Add(panes, 0, 1);

        panes.Controls.Add(picker, 0, 0);
        panes.Controls.Add(result, 1, 0);
        return modelPage;
    }

    private Control CreateQcResult()
    {
        var right = Table(1, 8, new Padding(15));
        right.Margin = new Padding(8, 0, 0, 0);
        right.BackColor = Color.White;
        foreach (int height in new[] { 23, 32, 27, 30, 49, 25 }) right.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute, 47));
        right.Controls.Add(LabelFor("Model path", 10, Ink, FontStyle.Bold), 0, 0);
        right.Controls.Add(target, 0, 1);
        destination.AutoEllipsis = true;
        right.Controls.Add(destination, 0, 2);
        var outputOptions = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
        outputOptions.Controls.AddRange([keepQc, exportMaterials]);
        right.Controls.Add(outputOptions, 0, 3);
        var controls = Bar(build, cancel);
        right.Controls.Add(controls, 0, 4);
        right.Controls.Add(LabelFor("Build log", 10, Ink, FontStyle.Bold), 0, 5);
        right.Controls.Add(log, 0, 6);
        var footer = Table(2, 1, Padding.Empty);
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        status.AutoEllipsis = true;
        footer.Controls.Add(status, 0, 0);
        footer.Controls.Add(Bar(showProgress, showOutput), 1, 0);
        right.Controls.Add(footer, 0, 7);
        return right;
    }

    private void SetGamePath(string text) => gamePath.Text = cfgGamePath.Text = text;

    private async Task LoadGame(string? path)
    {
        scanning = true;
        SetGamePath("Reading TF2 item catalog…");
        UpdateControls();
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string settings = Path.Combine(appData, Program.AppName, "tf2-path.txt");
        string legacySettings = Path.Combine(appData, "QC Model Maker", "tf2-path.txt");
        try
        {
            var loaded = await Task.Run(() =>
            {
                string savedPath = File.Exists(settings) ? settings : legacySettings;
                string? configured = File.Exists(savedPath) ? File.ReadAllText(savedPath).Trim() : null;
                string? location = path ?? (Directory.Exists(configured) ? configured : Tf2.Discover());
                return location == null ? null : new Tf2(location);
            });
            if (IsDisposed) return;
            tf2 = loaded;
            IReadOnlyList<Cosmetic> allCosmetics = loaded == null ? [] : loaded.Catalog.Values.SelectMany(items => items)
                .DistinctBy(item => item.Id).OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(item => item.Id).ToList();
            qcCosmetics.SetCatalog(loaded, allCosmetics);
            cfgCosmetics.SetCatalog(loaded, allCosmetics);
            SetGamePath(tf2?.Root ?? "Choose your Team Fortress 2 installation.");
            status.Text = tf2 == null ? "TF2 not found" : "Ready";
            if (path != null && tf2 != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
                await File.WriteAllTextAsync(settings, tf2.Root);
            }
        }
        catch (Exception error)
        {
            if (IsDisposed) return;
            SetGamePath(tf2?.Root ?? "Could not read the TF2 installation.");
            status.Text = "Catalog unavailable";
            log.AppendText(error.Message + Environment.NewLine);
        }
        finally
        {
            scanning = false;
            if (!IsDisposed) UpdateControls();
        }
    }

    private void UpdateControls()
    {
        bool ready = !scanning && activeBuild == null;
        locate.Enabled = locateCfg.Enabled = ready;
        qcCosmetics.Enabled = ready;
        cfgCosmetics.Enabled = cfgResult.Enabled = !scanning;
        target.Enabled = ready;
        keepQc.Enabled = exportMaterials.Enabled = ready;
        cancel.Enabled = activeBuild != null;
        showOutput.Enabled = Directory.Exists(Path.Combine(workspace, "output"));
        showProgress.Enabled = Directory.Exists(Path.Combine(workspace, "progress"));
        try
        {
            string path = ModelBuild.ModelPath(target.Text);
            destination.Text = $"output/{ModelBuild.OutputPackageName(path)}/models/{path}";
            build.Enabled = ready && tf2 != null;
        }
        catch (ArgumentException error)
        {
            destination.Text = error.Message;
            build.Enabled = false;
        }
    }

    private async Task Build()
    {
        if (tf2 == null || activeBuild != null) return;
        var game = tf2;
        var selection = qcCosmetics.CurrentPlayer;
        var selected = qcCosmetics.Selected;
        var cosmetics = game.Catalog[selection.Key].Where(item => selected.ContainsKey(item.Id))
            .Select(item => selected[item.Id] is int style ? item.WithStyle(style) : item)
            .ToList();
        string path = ModelBuild.ModelPath(target.Text);
        bool keepQcFiles = keepQc.Checked;
        bool includeMaterials = exportMaterials.Checked;
        using var cancellation = new CancellationTokenSource();
        activeBuild = cancellation;
        log.Clear();
        status.Text = "Building…";
        UpdateControls();
        var reporter = new Progress<string>(message =>
        {
            log.AppendText(message + Environment.NewLine);
            if (!showProgress.Enabled) showProgress.Enabled = Directory.Exists(Path.Combine(workspace, "progress"));
        });
        void Report(string message) => ((IProgress<string>)reporter).Report(message);
        try
        {
            await Task.Run(async () =>
            {
                string tool = await Crowbar.Get(workspace, Report, cancellation.Token);
                return await new ModelBuild(game, workspace, tool, Report)
                    .Run(selection, cosmetics, path, cancellation.Token, keepQcFiles, includeMaterials);
            }, cancellation.Token);
            status.Text = "Build complete";
        }
        catch (OperationCanceledException) { status.Text = "Build cancelled"; }
        catch (Exception error)
        {
            status.Text = "Build failed";
            log.AppendText(error.Message + Environment.NewLine);
        }
        finally
        {
            activeBuild = null;
            UpdateControls();
        }
    }

    private void OpenOutput()
    {
        string folder = "output";
        try
        {
            string path = ModelBuild.ModelPath(target.Text);
            string package = Path.Combine(folder, ModelBuild.OutputPackageName(path));
            if (Directory.Exists(Path.Combine(workspace, package))) folder = package;
        }
        catch (ArgumentException) { }
        OpenFolder(folder);
    }

    private void OpenFolder(string name)
    {
        string directory = Path.Combine(workspace, name);
        if (Directory.Exists(directory))
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
    }

    private static Label LabelFor(string text, float size, Color color, FontStyle style = FontStyle.Regular) =>
        new() { Text = text, Font = new("Segoe UI", size, style), Dock = DockStyle.Fill,
            ForeColor = color, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };

    private static Button ButtonFor(string text, bool primary = false)
    {
        var button = new Button
        {
            Text = text, AutoSize = true, MinimumSize = new Size(0, 33), FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Accent : Color.White, ForeColor = primary ? Color.White : Ink,
            Padding = new Padding(8, 0, 8, 0), Margin = new Padding(0, 3, 7, 3)
        };
        button.FlatAppearance.BorderColor = primary ? Accent : Edge;
        return button;
    }

    private static TableLayoutPanel Table(int columns, int rows, Padding padding) =>
        new() { ColumnCount = columns, RowCount = rows, Dock = DockStyle.Fill, Padding = padding, Margin = Padding.Empty };

    private static FlowLayoutPanel Bar(params Button[] buttons)
    {
        var bar = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill, Margin = new(0, 4, 0, 0) };
        bar.Controls.AddRange(buttons);
        return bar;
    }
}
