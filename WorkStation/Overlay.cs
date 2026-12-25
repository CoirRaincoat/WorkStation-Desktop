using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;

namespace WorkStation;

internal sealed class Overlay : Window
{
    private static SolidColorBrush Ink(byte r, byte g, byte b, byte a = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly Brush Text = Ink(229,234,255), Blue = Ink(139,179,255),
        Cyan = Ink(125,222,255), Violet = Ink(205,171,255), Warning = Ink(255,190,113), Divider = Ink(168,185,243,58);
    private static readonly FontFamily Numbers = new("Cascadia Mono, Consolas, Microsoft YaHei UI");
    private sealed record Row(HudCard Card, Border Cell, int Width, int Compact, TextBlock Label,
        TextBlock Value, Run? Down, Run? Up, TextBlock? Delay, WrapPanel? Amounts);
    private readonly List<Row> _rows = [];
    private readonly SolidColorBrush _background = new(Color.FromRgb(25,29,48));
    private Settings? _settings;
    private Metrics? _last;
    private Size _area, _work;
    private (bool Horizontal, bool Icons, bool Labels) _style;
    private (string Monitor, string Corner, int Margin, bool AvoidCaption, HudPlacement? Free) _position;
    private HudHandles? _handles;
    private int _width;

    internal Overlay()
    {
        Title = "WorkStation · 参数台";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowActivated = ShowInTaskbar = Focusable = IsHitTestVisible = false;
        Topmost = UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        Foreground = Text;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
    }

    internal void Configure(Settings s)
    {
        _handles?.Close();
        if (!s.ShowHud || !s.Cards.Exists(c => c.Enabled))
        {
            if (IsVisible) Hide();
            Content = null;
            _settings = null;
            _rows.Clear();
            return;
        }

        var oldSize = (Width, Height);
        Build(s, IsVisible && _position.Monitor == s.MonitorId ? _work : Native.WorkSize(s.MonitorId));
        if (!IsVisible)
        {
            var handle = new WindowInteropHelper(this).EnsureHandle();
            if (HwndSource.FromHwnd(handle)?.CompositionTarget is { } surface)
                surface.RenderMode = RenderMode.SoftwareOnly;
            Native.SetHudStyle(this, clickThrough: true);
            Place();
            Show();
        }
        else if (_position != (s.MonitorId, s.Corner, s.MarginSize, s.AvoidCaption, s.HudPosition) ||
            oldSize != (Width, Height)) Place();
    }

    private bool SameCards(Settings s)
    {
        int index = 0;
        foreach (var card in s.Cards)
            if (card.Enabled && (index == _rows.Count || _rows[index++].Card != card)) return false;
        return index == _rows.Count;
    }

    // Measure against the destination screen before showing the click-through HWND.
    private void Build(Settings s, Size work)
    {
        _settings = s;
        _work = work;
        // Preview mutates the same settings instance throughout a slider drag.
        var style = (s.Horizontal, s.ShowIcons, s.ShowLabels);
        int gap = s.HudPosition == null ? s.MarginSize : 0;
        int topGap = s.HudPosition == null && s.AvoidCaption && s.Corner is "TopLeft" or "TopRight" ? Math.Max(40, gap) : gap;
        var area = new Size(Math.Max(160, work.Width - 2 * gap), Math.Max(50, work.Height - gap - topGap));
        bool rebuild = Content == null || style != _style || !SameCards(s);
        if (_background.Opacity != s.HudOpacity / 100d) _background.Opacity = s.HudOpacity / 100d;
        if (!rebuild && _area == area && FontSize == s.HudFont && (_width == s.HudWidth || s.Horizontal)) return;
        (_style, _area, _width) = (style, area, s.HudWidth);
        FontSize = s.HudFont;
        if (rebuild) BuildRows(s);
        SizeRows(s);
        if (rebuild && _last != null) Fill(_last);
        Fit();
    }

    private static Viewbox Scaled(UIElement child) => new()
    {
        StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Right, Child = child
    };

    private void BuildRows(Settings s)
    {
        _rows.Clear();
        var items = new WrapPanel { Orientation = s.Horizontal ? Orientation.Horizontal : Orientation.Vertical };
        foreach (var card in s.Cards)
        {
            if (!card.Enabled) continue;
            var (symbol, shade, label, width, compact) = card.Kind switch
            {
                "Memory" => ("\uE950",Blue,"内存", Percent(card, s) ? 105 : 216, Percent(card, s) ? 80 : 180),
                "Network" => ("\uE895",Cyan,card.Extra ? card.AdapterLabel(s) : "",card.Extra ? 315 : 250,card.Extra ? 266 : 208),
                "Proxy" => ("\uE774",Cyan,card.Group,280,205),
                "Balance" => ("\uE8C7",Violet,card.Group == "" ? "API" : card.Group,205,160),
                "Codex" => ("\uE943",Blue,card.Group != "" ? card.Group : s.Horizontal ? "7d" : "Codex 7d",158,122),
                "Cpu" => ("\uE964",Violet,"CPU",126,84),
                _ => ("\uE946",Warning,"未知",135,112)
            };
            if (card.Kind == "Codex" && card.Group.Length > 0)
            {
                label = label.Replace(" · ", "\n");
                (width, compact) = (195,155);
            }
            var row = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            if (s.ShowIcons)
                row.Children.Add(new TextBlock { Text = symbol, FontFamily = (FontFamily)FindResource("Symbols"),
                    Foreground = shade, Margin = new(0,0,7,0), VerticalAlignment = VerticalAlignment.Center });
            var title = new TextBlock { Text = label,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            if (s.ShowLabels && (label.Length > 0 || card.Kind == "Proxy")) row.Children.Add(title);
            var value = new TextBlock { Text = "—", FontFamily = card.Kind == "Proxy" ? FontFamily : Numbers,
                TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Run? down = null, up = null;
            TextBlock? delay = null;
            WrapPanel? amounts = null;
            if (card.Kind == "Network")
            {
                value.Inlines.Clear();
                value.Inlines.Add(down = new Run("↓ —") { Foreground = Cyan });
                value.Inlines.Add(up = new Run("  ↑ —") { Foreground = Violet });
            }
            if (card.Kind == "Proxy")
            {
                if (card.Format == "Delay")
                {
                    delay = new TextBlock { Text = "— ms", FontFamily = Numbers, Margin = new(6,0,0,0) };
                    var box = Scaled(delay);
                    DockPanel.SetDock(box, Dock.Right);
                    row.Children.Add(box);
                    width += 52;
                    compact += 44;
                }
                value.Margin = new(5,0,0,0);
                value.TextWrapping = TextWrapping.Wrap;
                row.Children.Add(value);
            }
            else if (card.Kind is "Balance" or "Codex")
            {
                amounts = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
                value.Margin = new(5,0,0,0);
                amounts.Children.Add(Scaled(value));
                row.Children.Add(amounts);
            }
            else row.Children.Add(Scaled(value));
            var cell = new Border
            {
                BorderBrush = Divider, Child = row,
                BorderThickness = items.Children.Count == 0 ? new Thickness(0) :
                    s.Horizontal ? new Thickness(1,0,0,0) : new Thickness(0,1,0,0)
            };
            items.Children.Add(cell);
            _rows.Add(new(card,cell,width,compact,title,value,down,up,delay,amounts));
        }
        Content = new Border
        {
            Child = Scaled(items), Padding = new(0,s.Horizontal ? 0 : 4,0,s.Horizontal ? 0 : 4),
            CornerRadius = new(11), BorderThickness = new(1),
            BorderBrush = Ink(170,190,255,108), Background = _background
        };
    }

    private void SizeRows(Settings s)
    {
        var items = (WrapPanel)((Viewbox)((Border)Content).Child).Child;
        double available = _area.Width - 2;
        if (s.Horizontal) items.MaxWidth = available;
        else items.MaxHeight = _area.Height - 10;
        double total = 0;
        foreach (var r in _rows) total += Math.Ceiling(r.Width * s.HudFont / 13d);
        bool compact = s.Horizontal && total > available;
        foreach (var r in _rows)
        {
            double width = s.Horizontal ? Math.Ceiling((compact ? r.Compact : r.Width) * s.HudFont / 13d) : s.HudWidth - 2;
            var panel = (DockPanel)r.Cell.Child;
            if (s.ShowIcons) ((TextBlock)panel.Children[0]).FontSize = s.HudFont + 3;
            panel.Margin = compact ? new(6,3,6,3) : new(10,4,10,4);
            r.Cell.Width = Math.Min(available, width);
            r.Cell.MinHeight = (s.Horizontal ? 23 : 18) + s.HudFont;
            r.Label.MaxWidth = r.Cell.Width * 0.33;
            bool redundant = r.Card.Kind is "Memory" or "Cpu" || r.Card.Kind == "Balance" && r.Card.Group == "";
            r.Label.Visibility = compact && s.ShowIcons && redundant ? Visibility.Collapsed : Visibility.Visible;
            if (r.Delay?.Parent is Viewbox delay) delay.MaxWidth = r.Cell.Width * 0.29;
        }
    }

    private static bool Percent(HudCard c, Settings s) =>
        c.Format == "Percent" || c.Format != "Capacity" && s.Horizontal;

    private void Fit()
    {
        var content = (Border)Content;
        content.Measure(_area);
        Width = Math.Ceiling(content.DesiredSize.Width);
        Height = Math.Ceiling(content.DesiredSize.Height);
    }

    private void Place()
    {
        if (_settings is not { } s) return;
        _position = (s.MonitorId, s.Corner, s.MarginSize, s.AvoidCaption, s.HudPosition);
        Native.Position(this, s.Corner, s.MarginSize, false, s.MonitorId, s.AvoidCaption, free: s.HudPosition);
    }

    internal void Reposition()
    {
        _handles?.Close();
        if (!IsVisible || _settings is not { } s) return;
        Build(s, Native.WorkSize(s.MonitorId));
        Place();
    }

    internal void ToggleHandles(Action moved)
    {
        if (_handles != null) { _handles.Close(); return; }
        if (!IsVisible || _settings is not { } s) return;
        UpdateLayout();
        var layer = _handles = new HudHandles(this);
        foreach (var row in _rows) layer.AddGrip(row.Cell);
        layer.Closed += (_, _) =>
        {
            _handles = null;
            if (!IsVisible) return;
            if (layer.Placement is { } drop)
            {
                s.HudPosition = drop.Position;
                if (s.MonitorId != "" || !drop.Screen.Primary) s.MonitorId = drop.Screen.DeviceName;
                Build(s, Native.WorkSize(s.MonitorId));
            }
            Fit();
            Place();
            if (layer.Placement != null) moved();
        };
        try { layer.Display(); }
        catch (System.ComponentModel.Win32Exception) { layer.Close(); throw; }
    }

    internal void Refresh(Metrics metrics)
    {
        _last = metrics;
        // Keep the grips stationary while readings change. Refit on release.
        if (!IsVisible || !Fill(metrics) || _handles != null) return;
        var old = (Width, Height);
        Fit();
        if (old != (Width, Height)) Place();
    }

    // Only the variable-length rows may require another measure pass.
    private bool Fill(Metrics metrics)
    {
        bool resize = false;
        foreach (var row in _rows)
        {
            var card = row.Card;
            string text;
            bool warning = false;
            switch (card.Kind)
            {
                case "Memory":
                    text = !double.IsFinite(metrics.RamPercent) ? "—" : Percent(card,_settings!) ?
                        $"{metrics.RamPercent:0}%" : $"{metrics.RamUsedGiB:0.0} / {metrics.RamTotalGiB:0.#} GiB";
                    break;
                case "Cpu":
                    text = double.IsFinite(metrics.CpuPercent) ? $"{metrics.CpuPercent:0}%" : "—";
                    break;
                case "Network":
                    bool bits = card.Format == "Bits";
                    var rates = metrics.SpeedFor(card.Adapter(_settings!));
                    string down = "↓ " + Speed(rates.Down,bits), up = "  ↑ " + Speed(rates.Up,bits);
                    if (row.Down!.Text != down) row.Down.Text = down;
                    if (row.Up!.Text != up) row.Up.Text = up;
                    continue;
                case "Proxy":
                    var p = metrics.Proxy.For(card.Group);
                    if (ReferenceEquals(row.Value.Tag, p)) continue;
                    row.Value.Tag = p;
                    warning = p.Warning;
                    bool stale = warning && p.Label.StartsWith("过期");
                    string label = stale || p.Label == "代理" && card.Group != "" ? card.Group : p.Label;
                    if (row.Label.Text != label) { row.Label.Text = label; resize = true; }
                    text = stale ? $"{p.Label} · {p.Value}" : p.Value;
                    if (row.Delay is { } delay)
                    {
                        string ms = p.DelayText;
                        if (delay.Text != ms) { delay.Text = ms; resize = true; }
                        delay.Foreground = warning || p.Delay == null || p.OldDelay ? Warning : Cyan;
                    }
                    break;
                case "Balance":
                case "Codex":
                    text = card.Kind == "Balance" ? metrics.BalanceFor(card.Group) : metrics.QuotaFor(card.Group);
                    resize |= FillAmounts(row.Amounts!, text);
                    continue;
                default: text = "暂不支持"; warning = true; break;
            }
            if (row.Value.Text != text)
            {
                row.Value.Text = text;
                resize |= card.Kind == "Proxy";
            }
            var color = warning ? Warning : Text;
            if (row.Value.Foreground != color) row.Value.Foreground = color;
        }
        return resize;
    }

    // Wrap between readings, keeping each number, unit and freshness marker together.
    private static bool FillAmounts(WrapPanel panel, string text)
    {
        if (panel.Tag as string == text) return false;
        panel.Tag = text;
        var parts = text.Split(" · ", StringSplitOptions.None);
        while (panel.Children.Count > parts.Length) panel.Children.RemoveAt(panel.Children.Count - 1);
        for (int i = 0; i < parts.Length; i++)
        {
            if (i == panel.Children.Count)
                panel.Children.Add(Scaled(new TextBlock { FontFamily = Numbers, Margin = new(8,0,0,0) }));
            var item = (TextBlock)((Viewbox)panel.Children[i]).Child;
            string value = parts[i];
            item.Text = value;
            item.Foreground = value is "—" or "未读取" or "不支持" || value.Contains("过期") ||
                value.Contains("待刷新") ? Warning : Text;
        }
        return true;
    }

    internal static string Speed(double value, bool bits = false)
    {
        if (!double.IsFinite(value)) return "—";
        if (bits) value *= 8;
        string unit = bits ? "bps" : "B/s";
        return value >= 1000 ? $"{value / 1000:0.#} G{unit}" :
            value >= 100 ? $"{value:0} M{unit}" : value >= 1 ? $"{value:0.#} M{unit}" : $"{value * 1000:0} K{unit}";
    }
}
