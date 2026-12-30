namespace QcModelMaker;

internal sealed partial class MainForm
{
    private sealed class CosmeticPicker : TableLayoutPanel
    {
        private sealed record CosmeticRow(Cosmetic Item, CosmeticStyle? Style, bool FitsClass)
        {
            public override string ToString() => Style == null ? Item.Name : $"{Item.Name} ({Style})";
        }

        private readonly ComboBox player = new()
        {
            Name = "playerClass", AccessibleName = "Player class", DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill
        };
        private readonly CheckBox filterPerClass = new()
        {
            Name = "filterPerClass", Text = "Filter Per Class", Checked = true, AutoSize = true, Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 0, 0, 0)
        };
        private readonly TextBox search = new()
        {
            Name = "cosmeticSearch", AccessibleName = "Search cosmetics", PlaceholderText = "Search name or item ID", Dock = DockStyle.Fill
        };
        private readonly CheckedListBox picks = new()
        {
            Name = "cosmetics", AccessibleName = "Cosmetics", CheckOnClick = true, Dock = DockStyle.Fill, IntegralHeight = false,
            BorderStyle = BorderStyle.FixedSingle
        };
        private readonly Label pickedCount = LabelFor("", 9, Muted);
        private readonly Button clear = ButtonFor("Clear selection");
        private readonly Dictionary<string, Dictionary<int, int?>> selected = new(StringComparer.OrdinalIgnoreCase);
        private readonly bool includeStyles;
        private IReadOnlyList<Cosmetic> allCosmetics = [];
        private Tf2? game;
        private bool rebuildingList;

        public event EventHandler? SelectionChanged;

        public PlayerClass CurrentPlayer => (PlayerClass)player.SelectedItem!;
        public IReadOnlyDictionary<int, int?> Selected => CurrentSelection;
        private Dictionary<int, int?> CurrentSelection => selected[CurrentPlayer.Key];

        public CosmeticPicker(bool includeStyles)
        {
            this.includeStyles = includeStyles;
            ColumnCount = 1;
            RowCount = 6;
            Dock = DockStyle.Fill;
            Padding = new Padding(15);
            Margin = new Padding(0, 0, 8, 0);
            BackColor = Color.White;
            foreach (int height in new[] { 23, 38, 23, 36 }) RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            RowStyles.Add(new RowStyle(SizeType.Absolute, 47));

            var classHeader = Table(2, 1, Padding.Empty);
            classHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            classHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            classHeader.Controls.Add(LabelFor("Player class", 10, Ink, FontStyle.Bold), 0, 0);
            classHeader.Controls.Add(filterPerClass, 1, 0);
            Controls.Add(classHeader, 0, 0);
            Controls.Add(player, 0, 1);
            Controls.Add(LabelFor("Cosmetics", 10, Ink, FontStyle.Bold), 0, 2);
            Controls.Add(search, 0, 3);
            Controls.Add(picks, 0, 4);

            var selectionBar = Table(2, 1, Padding.Empty);
            selectionBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            selectionBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            selectionBar.Controls.Add(pickedCount, 0, 0);
            selectionBar.Controls.Add(clear, 1, 0);
            Controls.Add(selectionBar, 0, 5);

            foreach (var item in Tf2.Classes)
            {
                player.Items.Add(item);
                selected.Add(item.Key, []);
            }
            player.SelectedIndex = 0;
            player.SelectedIndexChanged += (_, _) =>
            {
                RefreshCosmetics();
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            };
            filterPerClass.CheckedChanged += (_, _) => RefreshCosmetics();
            search.TextChanged += (_, _) => RefreshCosmetics();
            picks.ItemCheck += ChangeCosmeticSelection;
            clear.Click += (_, _) =>
            {
                CurrentSelection.Clear();
                RefreshCosmetics();
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            };
            RefreshCosmetics();
        }

        public void SetCatalog(Tf2? catalog, IReadOnlyList<Cosmetic> items)
        {
            game = catalog;
            allCosmetics = items;
            if (game != null) RestoreCompatibleSelections(game);
            RefreshCosmetics();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private bool ShowStyles(Cosmetic item) => includeStyles && item.Styles.Count > 1;

        private void ChangeCosmeticSelection(object? sender, ItemCheckEventArgs e)
        {
            if (rebuildingList || picks.Items[e.Index] is not CosmeticRow row) return;
            if (!row.FitsClass)
            {
                e.NewValue = e.CurrentValue;
                return;
            }

            int id = row.Item.Id;
            int? style = row.Style?.Number;
            var choices = CurrentSelection;
            bool hadSelection = choices.TryGetValue(id, out int? previous);
            if (e.NewValue == CheckState.Checked)
            {
                choices[id] = style;
                if (hadSelection && previous != style)
                {
                    foreach (int index in picks.CheckedIndices)
                    {
                        if (picks.Items[index] is not CosmeticRow other || other.Item.Id != id) continue;
                        picks.SetItemChecked(index, false);
                        break;
                    }
                }
            }
            else if (hadSelection && previous == style)
            {
                choices.Remove(id);
            }
            else return;

            UpdateSelectionCount();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void RestoreCompatibleSelections(Tf2 catalog)
        {
            foreach (var (key, choices) in selected)
            {
                if (choices.Count == 0) continue;
                var items = catalog.Catalog[key].ToDictionary(item => item.Id);
                foreach (var (id, style) in choices.ToArray())
                {
                    if (!items.TryGetValue(id, out var item))
                        choices.Remove(id);
                    else if (!ShowStyles(item))
                        choices[id] = null;
                    else if (!item.Styles.Any(option => option.Number == style))
                        choices[id] = item.Styles[0].Number;
                }
            }
        }

        private void RefreshCosmetics()
        {
            var highlighted = picks.SelectedItem as CosmeticRow;
            string filter = search.Text.Trim();
            var choices = CurrentSelection;
            rebuildingList = true;
            picks.BeginUpdate();
            try
            {
                picks.Items.Clear();
                if (game != null)
                {
                    var classItems = game.Catalog[CurrentPlayer.Key];
                    bool perClass = filterPerClass.Checked;
                    var itemsById = perClass ? null : classItems.ToDictionary(item => item.Id);
                    foreach (var listed in perClass ? classItems : allCosmetics)
                    {
                        var classItem = perClass ? listed : itemsById!.GetValueOrDefault(listed.Id);
                        var item = classItem ?? listed;
                        bool fitsClass = classItem != null;
                        if (ShowStyles(item))
                            foreach (var style in item.Styles) AddRow(new(item, style, fitsClass));
                        else
                            AddRow(new(item, null, fitsClass));
                    }
                }
            }
            finally
            {
                picks.EndUpdate();
                rebuildingList = false;
            }
            player.Enabled = filterPerClass.Checked;
            search.Enabled = picks.Enabled = game != null;
            UpdateSelectionCount();

            void AddRow(CosmeticRow row)
            {
                int id = row.Item.Id;
                if (!row.ToString().Contains(filter, StringComparison.CurrentCultureIgnoreCase) && id.ToString() != filter)
                    return;
                int? style = row.Style?.Number;
                bool isChecked = row.FitsClass && choices.TryGetValue(id, out int? chosen) && chosen == style;
                int index = picks.Items.Add(row, isChecked);
                if (highlighted != null && highlighted.Item.Id == id && highlighted.Style?.Number == style)
                    picks.SelectedIndex = index;
            }
        }

        private void UpdateSelectionCount()
        {
            clear.Enabled = CurrentSelection.Count > 0;
            pickedCount.Text = $"{CurrentSelection.Count} selected · {picks.Items.Count} shown";
        }
    }
}
