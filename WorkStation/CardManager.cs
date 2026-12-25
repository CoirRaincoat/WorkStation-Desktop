using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace WorkStation;

public partial class MainWindow
{
    private readonly List<(HudCard Card, TextBlock Text)> _cardDetails = [];
    private ContextMenu Options(Button anchor) => new()
    {
        Style = (Style)FindResource("Choices"), PlacementTarget = anchor,
        Placement = PlacementMode.Bottom, MinWidth = Math.Max(anchor.ActualWidth,165)
    };

    private static void Option(ContextMenu menu, string title, bool selected, Action click)
    {
        var item = new MenuItem { Header = new TextBlock { Text = title, MaxWidth = 370,
            TextTrimming = TextTrimming.CharacterEllipsis }, IsChecked = selected };
        item.Click += (_,_) => click();
        menu.Items.Add(item);
    }

    private void UpdateMonitorLabel()
    {
        if (_draft is not { } s) return;
        MonitorLabel.Text = s.MonitorId == "" ? "跟随主显示器" :
            Native.Monitors().FirstOrDefault(m => m.Id == s.MonitorId).Label ?? "显示器离线 · 暂用主屏";
    }

    private void ChooseMonitor(object sender, RoutedEventArgs e)
    {
        if (_draft is not { } s) return;
        var menu = Options(MonitorBtn);
        void Add(string id, string name) => Option(menu, name, s.MonitorId == id, () =>
        {
            s.MonitorId = id;
            UpdateMonitorLabel();
            Preview();
        });
        Add("", "跟随主显示器");
        foreach (var (id, label) in Native.Monitors()) Add(id, label);
        menu.IsOpen = true;
    }

    private void ChooseAdapter(object sender, RoutedEventArgs e) => AdapterMenu(AdapterBtn,null);

    private async void AdapterMenu(Button anchor, HudCard? extra)
    {
        if (_draft is not { } s) return;
        anchor.IsEnabled = false;
        try
        {
            var adapters = await Task.Run(Metrics.Adapters);
            if (_draft != s || _closing || !anchor.IsVisible) return;
            var menu = Options(anchor);
            void Add(string? id,string name) => Option(menu,name,(extra == null ? s.AdapterId : extra.NetworkId) == id,() =>
            {
                string clean = name.Replace("（未连接）","");
                if (extra == null)
                {
                    s.AdapterId = id!;
                    s.AdapterName = clean;
                    Preview();
                    return;
                }
                int i = s.Cards.IndexOf(extra);
                if (i < 0) return;
                s.Cards[i] = extra with { NetworkId = id, NetworkName = id == null ? null : clean };
                RowsChanged(i);
            });
            if (extra != null) Add(null,"跟随默认网卡");
            Add("", "自动选择物理网卡");
            foreach (var (id, name) in adapters) Add(id,name);
            menu.IsOpen = true;
        }
        finally { anchor.IsEnabled = true; }
    }

    private async void OpenClash(object? sender, RoutedEventArgs? e)
    {
        if (_dialog || Board.Editing || _launching || _closing) return;
        string? error = await Task.Run(() =>
        {
            try
            {
                foreach (var dir in new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.Programs })
                {
                    string root = Environment.GetFolderPath(dir);
                    if (root.Length == 0) continue;
                    string link = Path.Combine(root,"Clash Party.lnk");
                    if (!File.Exists(link)) continue;
                    Process.Start(new ProcessStartInfo(link) { UseShellExecute = true })?.Dispose();
                    return null;
                }
                return "未在开始菜单找到 Clash Party 快捷方式。";
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
            { return "无法打开 Clash Party，请检查开始菜单快捷方式。"; }
        });
        if (_closing || error == null) return;
        if (InSettings) KeyFeedback.Text = error; else Warn(error);
    }

    private void RefreshQuotaClick(object sender, RoutedEventArgs e) => _metrics.RefreshQuota();

    private void AddHudCard(object sender, RoutedEventArgs e)
    {
        if (_draft is not { } s) return;
        var menu = Options((Button)sender);
        foreach (var template in Settings.BuiltIns)
            Option(menu,template.Title,false,() =>
            {
                s.Cards.Add(template with { Id = Guid.NewGuid().ToString("N"), Enabled = true, Extra = true,
                    Format = template.Kind == "Memory" ? "Percent" : "" });
                RowsChanged(s.Cards.Count - 1);
            });
        menu.IsOpen = true;
    }

    private void CardOptions(Button anchor, int index)
    {
        if (_draft is not { } s) return;
        var card = s.Cards[index];
        var menu = Options(anchor);
        void Format(string format, string label) => Option(menu,label,card.Format == format,() =>
        {
            s.Cards[index] = card with { Format = format };
            RowsChanged(index);
        });
        if (card.Kind == "Memory")
        {
            Format("", "横排百分比 · 纵向容量");
            Format("Capacity", "已用 / 总量（GiB）");
            Format("Percent", "内存占用率（%）");
        }
        if (card.Kind == "Network")
        {
            Format("", "字节每秒   MB/s");
            Format("Bits", "比特每秒   Mbps");
            Option(menu,card.Extra ? "选择此卡网卡…" : "选择默认网卡…",false,
                () => AdapterMenu(anchor,card.Extra ? card : null));
        }
        if (card.Kind == "Proxy")
        {
            Option(menu,"打开 Clash Party",false,() => OpenClash(null,null));
            Option(menu,"同时显示最近延迟",card.Format == "Delay",() =>
            {
                s.Cards[index] = card with { Format = card.Format == "Delay" ? "" : "Delay" };
                RowsChanged(index);
            });
            void Group(string group) => Option(menu, group.Length == 0 ? "自动 · 跟随兜底规则" : group,
                card.Group == group, () =>
                {
                    s.Cards[index] = card with { Group = group };
                    RowsChanged(index);
                });
            Group("");
            foreach (var group in _metrics.Proxy.Groups) Group(group);
            if (_metrics.Proxy.Groups.Length == 0)
                KeyFeedback.Text = "请开启 Clash Party 卡片，连接本机服务后再选择策略组。";
        }
        if (card.Kind is "Balance" or "Codex")
        {
            var choices = card.Kind == "Balance" ? _metrics.BalanceSources : _metrics.WindowNames;
            void Pick(string label,string key) => Option(menu,label,card.Group == key,() =>
            {
                s.Cards[index] = card with { Group = key };
                RowsChanged(index);
            });
            Pick(card.Kind == "Balance" ? "所有可用余额" : "Codex 周额度","");
            foreach (var choice in choices) Pick(choice,choice);
            if (choices.Length == 0) KeyFeedback.Text = "启用这张卡片并连接 Magpie 后，可选择实际返回的来源或窗口。";
        }
        menu.IsOpen = true;
    }

    private void RowsChanged(int index)
    {
        KeyFeedback.Text = "";
        BuildCardRows();
        Preview();
        if (index >= 0 && index < CardRows.Children.Count)
        {
            var row = (FrameworkElement)CardRows.Children[index];
            Dispatcher.InvokeAsync(() => { if (row.IsVisible) row.BringIntoView(); }, DispatcherPriority.Loaded);
        }
    }

    private void BuildCardRows()
    {
        if (_draft is not { } s) return;
        SyncExtraCards(s);
        CardRows.Children.Clear();
        _cardDetails.Clear();
        var muted = (Brush)FindResource("Sub");
        var lavender = (Brush)FindResource("Lavender");
        for (int n = 0; n < s.Cards.Count; n++)
        {
            int i = n;
            var card = s.Cards[i];
            var panel = new DockPanel();
            Button Tool(string text, string tip, int width, Action clicked)
            {
                var b = new Button { Content = text, ToolTip = tip, Padding = new(1,1,1,1),
                    Width = width, Height = 25, FontSize = 14, Foreground = muted };
                b.Click += (_,_) => clicked();
                return b;
            }
            void Move(int to)
            {
                (s.Cards[i],s.Cards[to]) = (s.Cards[to],s.Cards[i]);
                RowsChanged(to);
            }
            var up = Tool("↑","上移",24,() => Move(i-1));
            var down = Tool("↓","下移",24,() => Move(i+1));
            up.IsEnabled = i > 0;
            down.IsEnabled = i+1 < s.Cards.Count;
            panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
                Margin = new(0,0,7,0), Children = { up, down } });

            void Right(UIElement control)
            {
                var slot = new Grid { Width = 58, Children = { control } };
                DockPanel.SetDock(slot,Dock.Right);
                panel.Children.Add(slot);
            }
            CheckBox Check(bool value,string tip) => new() { IsChecked = value, ToolTip = tip,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new(0), LayoutTransform = new ScaleTransform(1.18,1.18) };
            var hud = Check(card.Enabled, "在参数台显示" + card.Title);
            hud.Click += (_,_) =>
            {
                s.Cards[i] = s.Cards[i] with { Enabled = hud.IsChecked == true };
                KeyFeedback.Text = "";
                Preview();
            };
            Right(hud);
            if (BoardIndex(card) >= 0)
            {
                int slot = BoardIndex(card);
                var work = Check(Board.IsShown(slot), "在工作台显示" + card.Title);
                work.Click += (_,_) =>
                {
                    bool ok = Board.SetShown(slot,work.IsChecked == true);
                    if (!ok) work.IsChecked = Board.IsShown(slot);
                    KeyFeedback.Text = ok ? "" : "请至少保留一个工作台模块，并留出足够空间。";
                    UpdateSubscriptions();
                };
                Right(work);
            }
            else Right(new TextBlock { Text = "—", HorizontalAlignment = HorizontalAlignment.Center });
            if (card.Extra)
            {
                var remove = Tool("×","从两处移除这张额外卡片",24,() =>
                {
                    s.Cards.RemoveAt(i);
                    RowsChanged(Math.Min(i,s.Cards.Count-1));
                });
                DockPanel.SetDock(remove,Dock.Right);
                panel.Children.Add(remove);
            }

            string icon = card.Kind switch { "Proxy" => "\uE774", "Network" => "\uE895", "Balance" => "\uE8C7",
                "Codex" => "\uE943", "Cpu" => "\uE964", _ => "\uE950" };
            var logo = Glyph(icon,card.Kind is "Proxy" or "Network" ? "Cyan" : card.Index >= 5 ? "Lavender" : "Blue",18);
            logo.Margin = new(0,0,9,0);
            panel.Children.Add(logo);
            var text = new TextBlock { FontSize = 12, Foreground = muted,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0,1,0,0) };
            _cardDetails.Add((card,text));
            bool options = card.Kind is "Proxy" or "Memory" or "Network" or "Balance" or "Codex";
            var name = new TextBlock { Text = card.Title + (options ? "  ⌄" : ""),
                TextTrimming = TextTrimming.CharacterEllipsis, Foreground = card.Extra ? lavender : (Brush)FindResource("Text") };
            var detail = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name,text } };
            if (options)
            {
                var pick = new Button { Content = detail, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new(2,1,2,1) };
                pick.Click += (_,_) => CardOptions(pick,i);
                panel.Children.Add(pick);
            }
            else panel.Children.Add(detail);
            CardRows.Children.Add(new Border { Child = panel, Height = 52,
                BorderThickness = new(0,1,0,0), BorderBrush = (Brush)FindResource("Divider") });
        }
    }

    private void UpdateCardDetails(Settings s)
    {
        bool quota = false;
        for (int i = 0; i < _cardDetails.Count; i++)
        {
            var (card, text) = _cardDetails[i];
            bool active = s.Cards[i].Enabled && _overlay.IsVisible || Board.IsShown(BoardIndex(card));
            if (card.Kind == "Proxy")
            {
                var p = _metrics.Proxy.For(card.Group);
                string group = card.Group.Length == 0 ? "自动 · 跟随兜底规则" : card.Group;
                text.Text = active ? $"{p.Label} · {NodeText(card,p)}" : group;
                text.ToolTip = active && p.Detail != "" ? group + "\n" + p.Detail : group;
                continue;
            }
            quota |= active && card.Kind is ("Balance" or "Codex");
            if (card.Kind == "Network")
            {
                var rates = _metrics.SpeedFor(card.Adapter(s));
                string speed = active && double.IsFinite(rates.Down)
                    ? $"↓ {Overlay.Speed(rates.Down,card.Format=="Bits")}  ↑ {Overlay.Speed(rates.Up,card.Format=="Bits")}"
                    : card.Format == "Bits" ? "上下行 · Mbps" : "上下行 · MB/s";
                text.Text = card.AdapterLabel(s) + " · " + speed;
                text.ToolTip = text.Text;
                continue;
            }
            text.Text = card.Kind switch
            {
                "Memory" => (card.Format switch { "Capacity" => "容量 · GiB", "Percent" => "占用率", _ => "自动" }) +
                    (active && double.IsFinite(_metrics.RamPercent) ? $"  ·  {_metrics.RamPercent:0}%" : ""),
                "Cpu" => active && double.IsFinite(_metrics.CpuPercent) ? $"总占用率 · {_metrics.CpuPercent:0}%" : "总占用率",
                "Balance" or "Codex" => card.Group.Length == 0 ? "Magpie · 本机额度" : card.Group,
                _ => "当前版本不支持"
            };
            if (card.Kind is "Balance" or "Codex")
                text.ToolTip = card.Kind == "Balance" ? _metrics.BalanceDetail(card.Group) : _metrics.QuotaDetail(card.Group);
        }
        QuotaRefresh.IsEnabled = quota;
        QuotaStatus.Text = quota ? _metrics.MagpieStatus : "按需读取";
        QuotaStatus.ToolTip = QuotaStatus.Text;
    }
}
