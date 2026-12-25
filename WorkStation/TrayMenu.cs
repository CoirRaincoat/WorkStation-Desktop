using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace WorkStation;

// Keep the shell's positioning, keyboard navigation and dismissal behavior.
internal sealed class TrayMenu : ContextMenuStrip
{
    private readonly MenuRenderer _dark = new();
    private readonly Font _label = new("Microsoft YaHei UI", 10f);

    internal TrayMenu()
    {
        Font = _label;
        Renderer = _dark;
    }

    internal ToolStripMenuItem Command(string text, string glyph, EventHandler click)
    {
        var item = new ToolStripMenuItem(text, null, click) { Tag = glyph };
        Items.Add(item);
        return item;
    }

    protected override void OnOpening(CancelEventArgs e)
    {
        base.OnOpening(e);
        if (e.Cancel) return;
        if (SystemInformation.HighContrast) RenderMode = ToolStripRenderMode.System;
        else Renderer = _dark;
        // WinForms sizes each row separately from the popup. Give them the
        // same width so both shortcut text and hit targets reach the right edge.
        int Px(int n) => LogicalToDeviceUnits(n);
        int width = Px(276);
        using var dc = CreateGraphics();
        foreach (ToolStripItem item in Items)
            if (item is ToolStripMenuItem command)
                width = Math.Max(width, _dark.Measure(dc, command) + Px(88));
        MinimumSize = new Size(width, 0);
        width = GetPreferredSize(Size.Empty).Width;
        int edge = Math.Max(0, Px(5) - Padding.Top);
        Items[0].Margin = new Padding(0, edge, 0, 0);
        Items[^1].Margin = new Padding(0, 0, 0, edge);
        foreach (ToolStripItem item in Items)
        {
            item.AutoSize = false;
            item.Size = new Size(width, Px(item is ToolStripSeparator ? 6 : 38));
        }
        RoundCorners();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (IsHandleCreated) RoundCorners();
    }

    private void RoundCorners()
    {
        if (SystemInformation.HighContrast) { Region = null; return; }
        if (Width < 1 || Height < 1) return;
        using var path = new GraphicsPath();
        path.AddRoundedRectangle(ClientRectangle, LogicalToDeviceUnits(new Size(10, 10)));
        Region = new Region(path);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _dark.Dispose(); _label.Dispose(); }
    }

    private sealed class MenuRenderer : ToolStripRenderer, IDisposable
    {
        private readonly Font _symbols = new(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            ? "Segoe Fluent Icons" : "Segoe MDL2 Assets", 12f);
        private readonly Font _keys = new("Segoe UI", 9f);
        private const TextFormatFlags Flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        private static readonly Color Ink = Color.FromArgb(229, 234, 255), Muted = Color.FromArgb(166, 181, 218),
            Dim = Color.FromArgb(114, 126, 159), Pink = Color.FromArgb(255, 158, 177);

        private static string Chord(string? text) => text?.Replace("+", "\u2009+\u2009") ?? "";

        internal int Measure(Graphics dc, ToolStripMenuItem item) =>
            TextRenderer.MeasureText(dc, item.Text, item.Font, Size.Empty, Flags).Width +
            TextRenderer.MeasureText(dc, Chord(item.ShortcutKeyDisplayString), _keys, Size.Empty, Flags).Width;

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var background = new LinearGradientBrush(e.ToolStrip.ClientRectangle,
                Color.FromArgb(36, 44, 71), Color.FromArgb(25, 29, 48), 75f);
            e.Graphics.FillRectangle(background, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var line = new Pen(Color.FromArgb(77, 89, 125));
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawRoundedRectangle(line, new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1),
                e.ToolStrip.LogicalToDeviceUnits(new Size(10, 10)));
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int inset = e.ToolStrip!.LogicalToDeviceUnits(12), y = e.Item.Height / 2;
            using var line = new Pen(Color.FromArgb(64, 74, 104));
            e.Graphics.DrawLine(line, inset, y, e.Item.Width - inset, y);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var item = e.Item;
            int Px(int n) => e.ToolStrip!.LogicalToDeviceUnits(n);
            var glyph = (string)item.Tag!;
            bool exit = glyph == "\uE7E8";
            if (item.Selected && item.Enabled)
            {
                var bounds = new Rectangle(Px(5), Px(1), e.ToolStrip!.Width - Px(10), item.Height - Px(2));
                using var fill = new SolidBrush(exit ? Color.FromArgb(80, 47, 72) : Color.FromArgb(55, 76, 121));
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.FillRoundedRectangle(fill, bounds, new Size(Px(7), Px(7)));
            }
            var color = !item.Enabled ? Dim : exit ? Pink : glyph switch
            {
                "\uE713" => Color.FromArgb(202, 176, 255),
                "\uE9F9" => Color.FromArgb(119, 225, 246),
                _ => Color.FromArgb(134, 182, 255)
            };
            TextRenderer.DrawText(e.Graphics, glyph, _symbols, new Rectangle(Px(9), 0, Px(26), item.Height),
                color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(e.Text)) return;
            bool label = e.Text == e.Item.Text;
            int Px(int n) => e.ToolStrip!.LogicalToDeviceUnits(n);
            var area = new Rectangle(Px(42), 0, e.ToolStrip!.Width - Px(56), e.Item.Height);
            var text = e.Text;
            if (!label)
            {
                text = Chord(text);
                int width = TextRenderer.MeasureText(e.Graphics, text, _keys, Size.Empty, Flags).Width + Px(14);
                area = new Rectangle(area.Right - width, (area.Height - Px(22)) / 2, width, Px(22));
                using var cap = new SolidBrush(Color.FromArgb(e.Item.Enabled ? 31 : 14, 145, 163, 215));
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.FillRoundedRectangle(cap, area, new Size(Px(5), Px(5)));
            }
            var color = !e.Item.Enabled ? Dim : label || e.Item.Selected ? Ink : Muted;
            TextRenderer.DrawText(e.Graphics, text, label ? e.TextFont : _keys, area, color,
                Flags | (label ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter));
        }

        public void Dispose() { _symbols.Dispose(); _keys.Dispose(); }
    }
}
