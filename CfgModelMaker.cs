namespace QcModelMaker;

internal sealed partial class MainForm
{
    private Control CreateCfgResult()
    {
        var result = Table(1, 3, new Padding(15));
        result.BackColor = Color.White;
        result.Margin = new Padding(8, 0, 0, 0);
        result.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        result.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        result.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));

        var text = new TextBox
        {
            Name = "wearableText", AccessibleName = "Wearable entries", Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 10),
            BackColor = Color.White, ForeColor = Ink, Dock = DockStyle.Fill
        };
        var write = ButtonFor("Write", true);
        write.Name = "writeWearables";
        var copy = ButtonFor("Copy");
        copy.Name = "copyWearables";
        var status = LabelFor("", 9, Muted);
        status.AutoEllipsis = true;

        var footer = Table(2, 1, Padding.Empty);
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.Controls.Add(status, 0, 0);
        footer.Controls.Add(Bar(write, copy), 1, 0);
        result.Controls.Add(LabelFor("Wearable entries", 10, Ink, FontStyle.Bold), 0, 0);
        result.Controls.Add(text, 0, 1);
        result.Controls.Add(footer, 0, 2);

        write.Enabled = copy.Enabled = false;
        cfgCosmetics.SelectionChanged += (_, _) =>
        {
            write.Enabled = cfgCosmetics.Selected.Count > 0;
            text.Clear();
            copy.Enabled = false;
            status.Text = "";
        };
        write.Click += (_, _) =>
        {
            text.Text = WearableConfig.Write(cfgCosmetics.Selected.Keys);
            copy.Enabled = text.TextLength > 0;
            status.Text = $"{cfgCosmetics.Selected.Count} entries written";
        };
        copy.Click += (_, _) => CopyToClipboard(text.Text, status);
        return result;
    }
}

internal static class WearableConfig
{
    public static string Write(IEnumerable<int> itemIds)
    {
        string line = Environment.NewLine;
        var blocks = itemIds.Order().Select((id, index) => string.Join(line,
            FormattableString.Invariant($"\"wearable{index + 1}\""),
            "{",
            FormattableString.Invariant($"\t\"index\"\t\t\"{id}\""),
            "\t\"show\"\t\t\"true\"",
            "}"));
        return string.Join(line, blocks);
    }
}
