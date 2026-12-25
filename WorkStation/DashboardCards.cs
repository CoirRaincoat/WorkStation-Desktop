using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WorkStation;

public partial class MainWindow
{
    private sealed record TileView(Border View, TextBlock Title, TextBlock Value, TextBlock Detail);
    private readonly Dictionary<string,TileView> _extraViews = [];
    private int BoardIndex(HudCard card) => card.Extra ? Board.IndexOfExtra(card.Id) : card.Index;
    private static string NodeText(HudCard card, ClashParty.Reading p) => card.Format != "Delay" ? p.Value :
        p.Value + "  ·  " + p.DelayText;

    private void SyncExtraCards(Settings s)
    {
        var extras = s.Cards.Where(c => c.Extra).OrderBy(c => c.Id,StringComparer.Ordinal).ToArray();
        if (extras.Length == 0 && _extraViews.Count == 0) return;
        var tiles = new List<(string,FrameworkElement)>(extras.Length);
        foreach (var card in extras)
        {
            if (!_extraViews.TryGetValue(card.Id,out var tile))
            {
                var title = new TextBlock { Style = (Style)FindResource("Title"), TextTrimming = TextTrimming.CharacterEllipsis };
                var value = new TextBlock { FontSize = 17, Margin = new(0,6,0,2), TextTrimming = TextTrimming.CharacterEllipsis };
                var detail = new TextBlock { FontSize = 12, Foreground = (Brush)FindResource("Sub"), TextTrimming = TextTrimming.CharacterEllipsis };
                var view = new Border { Style = (Style)FindResource("Card"),
                    Child = new StackPanel { Children = { title,value,detail } } };
                _extraViews[card.Id] = tile = new(view,title,value,detail);
            }
            tile.Title.Text = CardName(card);
            tile.Title.ToolTip = tile.Title.Text;
            tiles.Add((card.Id,tile.View));
        }
        foreach (var id in _extraViews.Keys.Where(id => !extras.Any(c => c.Id == id)).ToArray())
            _extraViews.Remove(id);
        Board.SetExtras(tiles);
    }

    private static string CardName(HudCard card) => card.Group.Length == 0 ? card.Title : card.Title + " · " + card.Group;

    private void UpdateDashboard()
    {
        foreach (var c in _settings.Cards)
        {
            if (!Board.IsShown(BoardIndex(c))) continue;
            TileView? extra = c.Extra ? _extraViews.GetValueOrDefault(c.Id) : null;
            void Readout(TextBlock value, TextBlock detail, string reading, string info, string color, bool warn)
            {
                if (value.Text != reading) { value.Text = reading; value.ToolTip = reading; }
                if (detail.Text != info) { detail.Text = info; detail.ToolTip = info; }
                var shade = warn ? Brushes.LightSalmon : (Brush)FindResource(color);
                if (value.Foreground != shade) value.Foreground = shade;
            }
            switch (c.Kind)
            {
                case "Memory":
                    var memory = !double.IsFinite(_metrics.RamPercent) ? "—" : c.Format == "Percent"
                        ? $"{_metrics.RamPercent:0.#}%" : $"{_metrics.RamUsedGiB:0.0} / {_metrics.RamTotalGiB:0.#} GiB";
                    if (extra == null) Ram.Text = memory;
                    else Readout(extra.Value,extra.Detail,memory,"物理内存","Blue",false);
                    break;
                case "Network":
                    bool bits = c.Format == "Bits";
                    var rates = _metrics.SpeedFor(c.Adapter(_settings));
                    string down = "↓ " + Overlay.Speed(rates.Down,bits), up = "↑ " + Overlay.Speed(rates.Up,bits);
                    string nic = c.AdapterLabel(_settings);
                    if (extra == null) { Down.Text = down; Up.Text = up; NetGraph.ToolTip = nic; }
                    else Readout(extra.Value,extra.Detail,down + "   " + up,nic,"Cyan",false);
                    break;
                case "Cpu":
                    var cpu = double.IsFinite(_metrics.CpuPercent) ? $"{_metrics.CpuPercent:0.#}%" : "—";
                    if (extra == null) Processor.Text = cpu;
                    else Readout(extra.Value,extra.Detail,cpu,"总占用率","Cyan",false);
                    break;
                case "Proxy":
                    var p = _metrics.Proxy.For(c.Group);
                    if (extra == null && ProxyTitle.Text != CardName(c))
                    {
                        ProxyTitle.Text = CardName(c);
                        ProxyTitle.ToolTip = ProxyTitle.Text;
                    }
                    Readout(extra?.Value ?? NodeValue,extra?.Detail ?? NodePath,NodeText(c,p),
                        p.Label + (p.Detail.Length == 0 ? "" : " · " + p.Detail),"Text",p.Warning);
                    break;
                case "Balance":
                case "Codex":
                    bool money = c.Kind == "Balance";
                    var title = extra?.Title ?? (money ? MoneyTitle : QuotaTitle);
                    string label = c.Group == "" ? money ? "API 余额" : "Codex 周剩余" : c.Group;
                    if (title.Text != label) { title.Text = label; title.ToolTip = label; }
                    string reading = money ? _metrics.BalanceFor(c.Group) : _metrics.QuotaFor(c.Group);
                    string info = money ? _metrics.BalanceDetail(c.Group) : _metrics.QuotaDetail(c.Group);
                    Readout(extra?.Value ?? (money ? BalanceValue : CodexValue),extra?.Detail ?? (money ? BalanceInfo : CodexInfo),
                        reading,info,money ? "Lavender" : "Blue",reading.Contains("过期") || reading.Contains("待刷新"));
                    break;
                default:
                    if (extra != null) Readout(extra.Value,extra.Detail,"暂不支持",c.Kind,"Sub",true);
                    break;
            }
        }
    }
}
