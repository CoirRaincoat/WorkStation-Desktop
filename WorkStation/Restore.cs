using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WorkStation;

// The two review windows share the same compact frame and scrolling step list.
internal sealed class ReviewWindow : Window
{
    internal readonly StackPanel Rows = new(), Commands = new() { Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Right };
    internal readonly TextBlock Hint = new() { TextWrapping = TextWrapping.Wrap, Margin = new(2,10,2,6) };
    internal readonly ScrollViewer Scroll;
    internal readonly TextBlock Subheading;
    internal bool Busy;

    internal ReviewWindow(Window owner, string title, string subtitle)
    {
        Title = title;
        Owner = owner;
        Width = Math.Min(596, SystemParameters.WorkArea.Width - 20);
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height - 18;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 14;
        Foreground = (Brush)FindResource("Text");
        Background = new SolidColorBrush(Color.FromRgb(26,31,51));
        var header = new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeights.SemiBold,
            Background = Brushes.Transparent, TextTrimming = TextTrimming.CharacterEllipsis };
        PreviewMouseLeftButtonDown += MainWindow.DragBackground;
        Subheading = new() { Text = subtitle, Foreground = (Brush)FindResource("Sub"), FontSize = 13,
            Margin = new(0,7,0,14), TextWrapping = TextWrapping.Wrap };
        var top = new StackPanel { Children = { header, Subheading } };
        var bottom = new StackPanel { Children = { Hint, Commands } };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Hint.Foreground = (Brush)FindResource("Sub");
        Scroll = new() { Content = Rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Max(120, Math.Min(430, MaxHeight - 255)) };
        Content = new Border { Padding = new(20,18,20,16), BorderThickness = new(1),
            BorderBrush = (Brush)FindResource("Stroke"),
            Child = new DockPanel { Children = { top, bottom, Scroll } } };
        PreviewKeyDown += (_,e) => { if (e.Key == Key.Escape && !Busy) Close(); };
    }

    internal Button Command(string name, bool primary = false)
    {
        var button = new Button { Content = name, MinWidth = 75, Margin = new(6,4,0,0), Padding = new(14,7,14,7) };
        if (primary) button.Background = new SolidColorBrush(Color.FromRgb(57,94,173));
        Commands.Children.Add(button);
        return button;
    }

    internal void Row(UIElement content) => Rows.Children.Add(new Border {
        Child = content, Style = (Style)FindResource("Card"), Padding = new(12,8,12,8), Margin = new(0,0,3,6) });
}

public partial class MainWindow
{
    private void RestoreLast(object sender, RoutedEventArgs e)
    {
        if (_dialog || Board.Editing || _launching) return;
        _dialog = true;
        try { ReviewSession(null); }
        finally { _dialog = false; Keyboard.Focus(Query); }
    }

    private void ReviewSession(Shortcut? project)
    {
        var recent = _settings.Entries.Where(e => e.Kind == "Project" && e.LastSession != null)
            .OrderByDescending(e => e.LastSession!.At).ToArray();
        project ??= recent.FirstOrDefault();
        if (project?.LastSession == null) { Warn("启动项目后，这里会保留可恢复的入口。"); return; }

        var dialog = new ReviewWindow(this, "恢复工作环境", "");
        var choose = dialog.Command("切换记录");
        choose.Visibility = ShowWhen(recent.Length > 1 || recent.Any(p => p.LastComplete != null));
        var options = dialog.Command("普通启动选项…");
        var close = dialog.Command("取消");
        var start = dialog.Command("恢复所选", true);
        var muted = (Brush)FindResource("Sub");
        var cyan = (Brush)FindResource("Cyan");
        var rows = new List<(CheckBox Box, ProjectItem Item, TextBlock State, bool Manual)>();
        var restored = new HashSet<ProjectItem>();
        int revision = 0;
        bool reviewFallback = false, stop = false, checking = false;
        options.Click += (_, _) => { reviewFallback = true; dialog.Close(); };

        void UpdateStart()
        {
            int count = rows.Count(r => r.Box.IsEnabled && r.Box.IsChecked == true);
            start.Content = count > 0 ? $"恢复所选  ·  {count}" : "恢复所选";
            start.IsEnabled = count > 0 && !dialog.Busy && !checking;
        }

        async void ShowProject(Shortcut entry, ProjectSession saved)
        {
            int ticket = ++revision;
            checking = true;
            project = entry;
            string kind = saved.Partial ? "部分启动" : saved == entry.LastComplete ? "最近完整启动" : "上次启动";
            dialog.Subheading.Text = $"{entry.Name}   ·   {saved.At.ToLocalTime():yyyy/MM/dd  HH:mm}   ·   {kind}";
            dialog.Hint.Text = saved.Partial && entry.LastComplete != null
                ? "这次只启动了部分入口。可从「切换记录」找回最近一次完整启动。"
                : "已打开的窗口默认跳过，勾选可切换。网页和 PowerToys 布局无法判断是否已打开。";
            dialog.Rows.Children.Clear();
            rows.Clear();
            options.Visibility = Visibility.Collapsed;
            close.Content = "取消";
            var skipWeb = new CheckBox { Content = "本次跳过网页", Margin = new(2,0,0,9) };
            if (saved.Items.Any(i => i.Kind == "Url")) dialog.Rows.Children.Add(skipWeb);
            foreach (var (item,mode) in saved.Plan(entry))
            {
                string? skip = restored.Contains(item) ? "本次已发起" : mode switch
                {
                    "Removed" => "已移除或路径改变", "Off" => "已停用", "Covered" => "由布局打开", _ => null
                };
                var state = new TextBlock { Foreground = muted, Margin = new(8,0,0,0),
                    VerticalAlignment = VerticalAlignment.Center, MaxWidth = 230, TextWrapping = TextWrapping.Wrap,
                    Text = skip ?? "检查中…" };
                DockPanel.SetDock(state,Dock.Right);
                var box = new CheckBox { Content = item.Label, IsChecked = false, IsEnabled = false,
                    Margin = new(0,3,10,3) };
                box.Click += (_,_) => UpdateStart();
                var path = new TextBlock { Text = item.Target, TextWrapping = TextWrapping.Wrap,
                    Margin = new(19,3,0,0), FontSize = 12, Foreground = muted };
                dialog.Row(new StackPanel { Children = { new DockPanel { Children = { state, box } }, path } });
                if (skip == null) rows.Add((box,item,state,mode == "Manual"));
            }
            var selectedWeb = new HashSet<ProjectItem>();
            skipWeb.Click += (_,_) =>
            {
                foreach (var r in rows.Where(r => r.Item.Kind == "Url" && !restored.Contains(r.Item)))
                {
                    if (skipWeb.IsChecked == true && r.Box.IsChecked == true) selectedWeb.Add(r.Item);
                    r.Box.IsChecked = skipWeb.IsChecked != true && selectedWeb.Remove(r.Item);
                    r.Box.IsEnabled = skipWeb.IsChecked != true;
                }
                UpdateStart();
            };
            UpdateStart();
            dialog.Scroll.ScrollToTop();
            if (rows.Count == 0) dialog.Hint.Text = "没有仍然启用且目标一致的入口。可切换记录或按当前配置启动。";
            // Discard late checks after switching projects, starting recovery or closing the dialog.
            await Task.WhenAll(rows.Select(async row =>
            {
                var (active,starting,error) = await row.Item.ProbeAsync();
                if (ticket != revision) return;
                bool manual = row.Manual;
                row.State.Text = error ?? (starting ? "启动中" : active ? "已打开 · 可切换" : manual ? "仅手动" :
                    row.Item.Kind == "Url" ? "可能重复打开" : row.Item.Kind == "Layout" ? "交给 PowerToys" : "可恢复");
                row.State.Foreground = error != null ? Brushes.LightSalmon : active || starting ? cyan : muted;
                row.Box.IsEnabled = !starting;
                row.Box.IsChecked = !active && !starting && !manual && error == null;
                if (row.Item.Kind == "Layout" && error != null && entry.DirectItems().Length > 0)
                    options.Visibility = Visibility.Visible;
            }));
            if (ticket != revision) return;
            checking = false;
            UpdateStart();
        }

        choose.Click += (_,_) =>
        {
            var menu = Options(choose);
            foreach (var entry in recent)
            {
                void Add(ProjectSession saved, string caption) =>
                    Option(menu,$"{entry.Name}  ·  {caption}  {saved.At.ToLocalTime():MM/dd HH:mm}",false,
                        () => ShowProject(entry,saved));
                Add(entry.LastSession!,entry.LastSession!.Partial ? "部分启动" : "上次启动");
                if (entry.LastComplete != null) Add(entry.LastComplete,"最近完整启动");
            }
            menu.IsOpen = true;
        };
        close.Click += (_,_) =>
        {
            if (!dialog.Busy) dialog.Close();
            else { stop = true; close.IsEnabled = false; close.Content = "正在停止"; }
        };
        dialog.Closing += (_,e) => { e.Cancel = dialog.Busy; if (!dialog.Busy) revision++; };
        start.Click += async (_,_) =>
        {
            var selected = rows.Where(r => r.Box.IsEnabled && r.Box.IsChecked == true).ToArray();
            if (selected.Length == 0 || dialog.Busy) return;
            revision++;
            stop = false;
            dialog.Busy = true;
            start.IsEnabled = choose.IsEnabled = options.IsEnabled = false;
            close.Content = "停止后续";
            dialog.Rows.IsEnabled = false;
            int failed = 0;
            try
            {
                foreach (var row in selected)
                {
                    if (stop) break;
                    row.State.Text = "正在打开…";
                    row.Box.BringIntoView();
                    var error = await Task.Run(row.Item.Open);
                    row.State.Text = error ?? "已发起";
                    row.State.Foreground = error == null ? cyan : Brushes.LightSalmon;
                    if (row.Item.Kind == "Layout") options.Visibility = ShowWhen(error != null && project.DirectItems().Length > 0);
                    if (error == null) { restored.Add(row.Item); row.Box.IsChecked = false; row.Box.IsEnabled = false; }
                    else failed++;
                }
            }
            finally
            {
                dialog.Busy = false;
                dialog.Rows.IsEnabled = close.IsEnabled = choose.IsEnabled = options.IsEnabled = true;
            }
            if (failed == 0 && !stop) { dialog.DialogResult = true; return; }
            dialog.Hint.Text = stop ? "已停止后续步骤，已打开的窗口和原清单均保留。" :
                $"{failed} 项未能打开。修复后可单独重试，原恢复清单仍然保留。";
            close.Content = "关闭";
            UpdateStart();
        };
        dialog.Loaded += (_,_) => ShowProject(project,project.LastSession!);
        if (dialog.ShowDialog() == true) Dispatcher.InvokeAsync(() => Dismiss(false));
        else if (reviewFallback)
        {
            var opened = restored.Intersect(project.DirectItems()).ToList();
            Dispatcher.InvokeAsync(() => ShowProjectOptions(project, opened, "按当前配置补开，不再调用原布局。",true));
        }
    }
}
