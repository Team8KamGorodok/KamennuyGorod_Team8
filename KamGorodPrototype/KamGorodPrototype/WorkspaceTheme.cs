namespace KamGorodPrototype;

internal static class WorkspaceTheme
{
    internal static readonly Color Surface = Color.FromArgb(249, 250, 252);
    internal static readonly Color Field = Color.FromArgb(255, 255, 255);
    internal static readonly Color Text = Color.FromArgb(27, 35, 51);
    internal static readonly Color Selection = Color.FromArgb(255, 226, 199);

    internal static void StylePicker(ComboBox picker)
    {
        picker.FlatStyle = FlatStyle.Flat;
        picker.BackColor = Field;
        picker.ForeColor = Text;
        picker.DrawMode = DrawMode.OwnerDrawFixed;
        picker.DrawItem -= DrawOption;
        picker.DrawItem += DrawOption;
    }

    private static void DrawOption(object? sender, DrawItemEventArgs e)
    {
        if (sender is not ComboBox picker) return;
        var selected = (e.State & DrawItemState.Selected) != 0;
        using var brush = new SolidBrush(selected ? Selection : Field);
        e.Graphics.FillRectangle(brush, e.Bounds);
        if (e.Index < 0 || e.Index >= picker.Items.Count) return;
        DrawText(e.Graphics, picker.GetItemText(picker.Items[e.Index]) ?? "", picker.Font, e.Bounds, Text);
    }

    private static void DrawText(Graphics graphics, string text, Font font, Rectangle bounds, Color color)
    {
        bounds.Inflate(-3, 0);
        TextRenderer.DrawText(graphics, text, font, bounds, color,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    internal static void FitQueue(ListView list)
    {
        if (!list.IsHandleCreated || list.ClientSize.Width <= 0) return;
        int remaining = list.ClientSize.Width;
        for (int i = 0; i < list.Columns.Count - 1; i++)
            remaining -= list.Columns[i].Width;
        int width = Math.Max(TextRenderer.MeasureText("Статус  ", list.Font).Width, remaining);
        var last = list.Columns[list.Columns.Count - 1];
        if (last.Width != width) last.Width = width;
    }

    internal static void StyleQueue(ListView list)
    {
        list.OwnerDraw = true;
        list.HandleCreated += (_, _) => FitQueue(list);
        list.SizeChanged += (_, _) => FitQueue(list);
        list.ColumnWidthChanging += (_, e) => {
            if (e.ColumnIndex == list.Columns.Count - 1) {
                e.Cancel = true;
                e.NewWidth = list.Columns[e.ColumnIndex].Width;
            }
        };
        list.ColumnWidthChanged += (_, e) => {
            if (e.ColumnIndex < list.Columns.Count - 1) FitQueue(list);
        };
        list.DrawColumnHeader += (_, e) => {
            using var background = new SolidBrush(Color.FromArgb(58, 68, 90));
            e.Graphics.FillRectangle(background, e.Bounds);
            DrawText(e.Graphics, e.Header?.Text ?? "", list.Font, e.Bounds, Color.White);
        };
        // Details view paints each cell in DrawSubItem, including its background.
        list.DrawItem += (_, e) => e.DrawDefault = false;
        list.DrawSubItem += (_, e) => {
            if (e.Item == null || e.SubItem == null) return;
            using var brush = new SolidBrush(e.Item.Selected ? Selection : Surface);
            e.Graphics.FillRectangle(brush, e.Bounds);
            if (e.Item.Selected && e.ColumnIndex == 0) {
                using var marker = new SolidBrush(Color.FromArgb(238, 103, 13));
                e.Graphics.FillRectangle(marker, e.Bounds.Left, e.Bounds.Top, 4, e.Bounds.Height);
            }
            DrawText(e.Graphics, e.SubItem.Text, list.Font, e.Bounds,
                e.ColumnIndex == 3 && !e.Item.Selected ? e.Item.ForeColor : Text);
        };
        list.ItemSelectionChanged += (_, e) => {
            if (e.Item != null) list.Invalidate(e.Item.Bounds);
        };
    }
}
