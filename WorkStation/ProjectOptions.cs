using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WorkStation;

public partial class MainWindow
{
    private void ProjectOptions(Shortcut entry) => ShowProjectOptions(entry, [], null);

    private void RetryProject(Shortcut entry, List<ProjectItem> opened, string error) =>
        ShowProjectOptions(entry, opened, error);

    private void ShowProjectOptions(Shortcut entry, List<ProjectItem> opened, string? error, bool directRetry = false)
    {
        if (_dialog || _launching || Board.Editing || InSettings || _closing || !IsVisible || entry.Kind != "Project") return;
        _dialog = true;
        bool edit = false, restore = false, dismiss = false;
        try
        {
            var dialog = new ReviewWindow(this, entry.Name + "   ·   项目操作", entry.Target);
            var pending = entry.ProjectItems();
            var direct = entry.DirectItems();
            bool fromRecovery = directRetry;
            var close = dialog.Command("关闭");
            var change = dialog.Command("编辑项目");
            var recover = dialog.Command("恢复上次");
            var fallback = dialog.Command("普通启动");
            var start = dialog.Command("打开项目", true);
            start.IsDefault = true;
            recover.Visibility = ShowWhen(entry.LastSession is { Items.Count: > 0 });
            fallback.Visibility = ShowWhen(entry.LayoutLink.Length > 0);
            fallback.ToolTip = "跳过 PowerToys，直接打开「随项目打开」和「交给布局」的入口。";
            close.Click += (_, _) => dialog.Close();
            change.Click += (_, _) => { edit = true; dialog.Close(); };
            recover.Click += (_, _) => { restore = true; dialog.Close(); };
            var rows = new List<(ProjectItem Item, string Mode, TextBlock State, Button Open)>();
            var blue = (Brush)FindResource("Blue");
            var muted = (Brush)FindResource("Sub");
            var cyan = (Brush)FindResource("Cyan");
            int revision = 0;
            foreach (var (item, mode) in entry.ProjectEntries())
            {
                var open = new Button { Content = "打开", Foreground = blue, MinWidth = 65,
                    Padding = new Thickness(8,4,8,4), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(open, Dock.Right);
                var state = new TextBlock { Foreground = muted, Margin = new Thickness(7, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 126 };
                DockPanel.SetDock(state, Dock.Right);
                var label = new TextBlock { Text = item.Label, FontWeight = FontWeights.SemiBold };
                var policy = new TextBlock { Text = ProjectItem.ModeLabel(mode), Foreground = muted,
                    Margin = new Thickness(12,0,0,0), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                var path = new TextBlock { Text = item.Target, ToolTip = item.Target, FontSize = 12, Foreground = muted,
                    Margin = new Thickness(0,4,0,0), TextTrimming = TextTrimming.CharacterEllipsis };
                dialog.Row(new DockPanel { Children = { open, state, new StackPanel { Children = {
                    new StackPanel { Orientation = Orientation.Horizontal, Children = { label, policy } }, path } } } });
                rows.Add((item, mode, state, open));
                open.Click += async (_, _) => await LaunchSelection(item);
            }

            // Abandon old probe results on retry or close. Slow drives never hold up an explicit launch.
            async Task Refresh()
            {
                int ticket = ++revision;
                start.IsEnabled = (directRetry ? direct : pending).Except(opened).Any();
                start.Content = error != null && opened.Count > 0 ? "重试未打开项" : "打开项目";
                if (directRetry) start.Content = "普通启动";
                fallback.Visibility = ShowWhen(!directRetry && entry.LayoutLink.Length > 0);
                fallback.IsEnabled = !opened.Any(i => i.Kind == "Layout") && direct.Except(opened).Any();
                string guidance = entry.LayoutLink.Length == 0 ? "可确认属于此项目的窗口会优先复用。"
                    : direct.Length == 0 ? "仅关联了布局。可在「编辑项目」添加备用启动项。"
                    : "普通启动将跳过布局，补开「随项目打开」和「交给布局」的入口。";
                dialog.Hint.Text = error == null ? guidance : error + "\n" + guidance;
                dialog.Hint.Foreground = error == null ? muted : Brushes.LightSalmon;
                foreach (var row in rows)
                {
                    bool done = opened.Contains(row.Item);
                    row.Open.IsEnabled = !done && row.Mode != "Off" && !(directRetry && row.Item.Kind == "Layout");
                    row.Open.Content = "打开";
                    row.State.Text = done ? "已发起" : row.Mode == "Off" ? "已停用" : !row.Open.IsEnabled ? "已跳过" : "检查中…";
                    row.State.Foreground = done ? cyan : muted;
                }
                foreach (var row in rows.Where(r => r.Open.IsEnabled))
                {
                    var (active, starting, problem) = await row.Item.ProbeAsync();
                    if (ticket != revision) return;
                    row.Open.Content = active ? "切换" : "打开";
                    row.State.Text = problem ?? (starting ? "启动中" : active ? "已打开" : "待打开");
                    row.State.Foreground = problem != null ? Brushes.LightSalmon : active ? cyan : muted;
                }
            }

            async Task LaunchSelection(ProjectItem? single, bool withoutLayout = false)
            {
                if (dialog.Busy) return;
                revision++;
                dialog.Busy = true;
                dialog.Commands.IsEnabled = dialog.Rows.IsEnabled = false;
                dialog.Hint.Text = single == null ? "正在打开项目…" : $"正在打开 {single.Label}…";
                try
                {
                    if (single == null)
                    {
                        directRetry |= withoutLayout;
                        error = await OpenProject(entry, opened, CancellationToken.None, markUsed: true,
                            withoutLayout: directRetry, recordSession: !fromRecovery);
                    }
                    else
                    {
                        error = await Task.Run(single.Open);
                        // A one-off open must not replace the last full launch plan.
                        if (error == null) MarkUsed(entry);
                    }
                }
                finally
                {
                    dialog.Busy = false;
                    dialog.Commands.IsEnabled = dialog.Rows.IsEnabled = true;
                }
                if (error == null) dialog.DialogResult = true;
                else await Refresh();
            }
            start.Click += async (_, _) => await LaunchSelection(null);
            fallback.Click += async (_, _) => await LaunchSelection(null, withoutLayout: true);
            dialog.Loaded += async (_, _) => await Refresh();
            dialog.Closing += (_, e) => { e.Cancel = dialog.Busy; revision++; };
            dismiss = dialog.ShowDialog() == true;
            if (restore) ReviewSession(entry);
        }
        finally { _dialog = false; Keyboard.Focus(Query); }
        if (edit) Edit(entry, entry.Kind);
        else if (dismiss) Dismiss(false);
    }
}
