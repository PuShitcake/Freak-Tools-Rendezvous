using System.Runtime.InteropServices;

namespace QcModelMaker;

internal sealed partial class MainForm
{
    private Control CreateDownloaderWriter()
    {
        var layout = Table(2, 1, Padding.Empty);
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 43));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 57));

        var source = Table(1, 4, new Padding(15));
        source.BackColor = Color.White;
        source.Margin = new Padding(0, 0, 8, 0);
        for (int row = 0; row < 3; row++)
            source.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / 3));
        source.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        layout.Controls.Add(source, 0, 0);

        var result = Table(1, 3, new Padding(15));
        result.BackColor = Color.White;
        result.Margin = new Padding(8, 0, 0, 0);
        result.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        result.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        result.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        layout.Controls.Add(result, 1, 0);

        var text = new TextBox
        {
            Name = "downloaderText", AccessibleName = "Download entries",
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
            Font = new Font("Consolas", 10), BackColor = Color.White, ForeColor = Ink, Dock = DockStyle.Fill
        };
        var write = ButtonFor("Write", true);
        write.Name = "writeDownloader";
        var copy = ButtonFor("Copy");
        copy.Name = "copyDownloader";
        var status = LabelFor("", 9, Muted);
        status.Name = "downloaderStatus";
        status.AutoEllipsis = true;

        var footer = Table(2, 1, Padding.Empty);
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.Controls.Add(status, 0, 0);
        footer.Controls.Add(Bar(copy), 1, 0);
        result.Controls.Add(LabelFor("Download entries", 10, Ink, FontStyle.Bold), 0, 0);
        result.Controls.Add(text, 0, 1);
        result.Controls.Add(footer, 0, 2);
        source.Controls.Add(Bar(write), 0, 3);

        var pickers = new List<(ListBox Files, Button Clear)>();
        ListBox materials = AddPicker(0, "Materials", "materials", true, ".vmt", ".vtf");
        ListBox models = AddPicker(1, "Model", "models", false, ".mdl");
        ListBox sounds = AddPicker(2, "Sounds", "sound", false, ".mp3", ".wav");

        write.Click += (_, _) =>
        {
            text.Text = DownloaderPaths.Write(materials.Items.Cast<string>(), models.Items.Cast<string>(),
                sounds.Items.Cast<string>());
            copy.Enabled = text.TextLength > 0;
            status.Text = $"{pickers.Sum(picker => picker.Files.Items.Count)} entries written";
        };
        copy.Click += (_, _) => CopyToClipboard(text.Text, status);
        SelectionChanged();
        return layout;

        ListBox AddPicker(int row, string label, string prefix, bool allowOtherTypes, params string[] extensions)
        {
            var section = Table(2, 2, Padding.Empty);
            section.Margin = new Padding(0, 0, 0, 6);
            section.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            section.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            section.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            section.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            source.Controls.Add(section, 0, row);

            var list = new ListBox
            {
                Name = prefix + "Files", AccessibleName = $"{label} files", Dock = DockStyle.Fill,
                IntegralHeight = false, HorizontalScrollbar = true, Sorted = true
            };
            var browse = ButtonFor("Browse");
            browse.Name = prefix + "Browse";
            browse.AccessibleName = $"Browse {label}";
            var clear = ButtonFor("Clear");
            clear.Name = prefix + "Clear";
            clear.AccessibleName = $"Clear {label} files";
            pickers.Add((list, clear));

            string pattern = string.Join(';', extensions.Select(extension => "*" + extension));
            string filter = $"{label} ({pattern})|{pattern}";
            if (allowOtherTypes) filter += "|All files (*.*)|*.*";
            string lastFolder = Path.Combine(workspace, "output", prefix);
            if (!Directory.Exists(lastFolder)) lastFolder = Path.Combine(workspace, "output");

            browse.Click += (_, _) =>
            {
                using var dialog = new OpenFileDialog
                {
                    Title = $"Select {label} files", Filter = filter, InitialDirectory = lastFolder,
                    Multiselect = true, CheckFileExists = true, RestoreDirectory = true
                };
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                lastFolder = Path.GetDirectoryName(dialog.FileName)!;
                var paths = new HashSet<string>(list.Items.Cast<string>(), StringComparer.OrdinalIgnoreCase);
                bool changed = false;
                bool rejectedFile = false;
                list.BeginUpdate();
                try
                {
                    foreach (string file in dialog.FileNames)
                    {
                        if (!allowOtherTypes && !extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                        {
                            rejectedFile = true;
                            continue;
                        }
                        string path = DownloaderPaths.Relative(file, prefix);
                        if (!paths.Add(path)) continue;
                        list.Items.Add(path);
                        changed = true;
                    }
                }
                finally { list.EndUpdate(); }
                if (changed) SelectionChanged();
                if (rejectedFile) status.Text = $"Choose {string.Join(" or ", extensions)} files for {label}.";
            };
            clear.Click += (_, _) =>
            {
                list.Items.Clear();
                SelectionChanged();
            };
            section.Controls.Add(LabelFor(label, 10, Ink, FontStyle.Bold), 0, 0);
            section.Controls.Add(Bar(browse, clear), 1, 0);
            section.Controls.Add(list, 0, 1);
            section.SetColumnSpan(list, 2);
            return list;
        }

        void SelectionChanged()
        {
            foreach (var (files, clear) in pickers)
                clear.Enabled = files.Items.Count > 0;
            int count = pickers.Sum(picker => picker.Files.Items.Count);
            write.Enabled = count > 0;
            copy.Enabled = false;
            text.Clear();
            status.Text = count > 0 ? $"{count} files selected" : "";
        }
    }

    private static void CopyToClipboard(string text, Label status)
    {
        if (text.Length == 0) return;
        try
        {
            Clipboard.SetDataObject(text, true, 5, 80);
            status.Text = "Copied to clipboard";
        }
        catch (ExternalException)
        {
            status.Text = "Clipboard is busy. Try Copy again.";
        }
    }
}

internal static class DownloaderPaths
{
    public static string Relative(string file, string prefix)
    {
        string[] parts = file.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        // Browse paths can include a drive or a mod-install prefix. Downloader paths start at the asset folder.
        for (int index = parts.Length - 2; index >= 0; index--)
            if (parts[index].Equals(prefix, StringComparison.OrdinalIgnoreCase))
                return prefix + "/" + string.Join('/', parts, index + 1, parts.Length - index - 1);
        return prefix + "/" + parts[^1];
    }

    public static string Write(IEnumerable<string> materials, IEnumerable<string> models, IEnumerable<string> sounds)
    {
        static IOrderedEnumerable<string> Ordered(IEnumerable<string> paths) =>
            paths.Order(StringComparer.OrdinalIgnoreCase);
        static IEnumerable<string> FileEntries(IEnumerable<string> paths) =>
            Ordered(paths).Select(path => $"\"{path}\" \"\"");

        var modelEntries = Ordered(models).Select(path => $"\"{path[..^4]}\"\t\"mdl\"");
        return string.Join(Environment.NewLine, FileEntries(sounds).Concat(FileEntries(materials)).Concat(modelEntries));
    }
}