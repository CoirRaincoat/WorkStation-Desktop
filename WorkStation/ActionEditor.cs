using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace WorkStation;

internal sealed class ActionEditor : Window
{
    internal Shortcut? Result { get; private set; }

    private static readonly (string Kind, string Title)[] Types =
    [
        ("Project", "打开项目"), ("App", "打开程序"), ("Url", "打开网页"),
        ("Folder", "打开目录"), ("File", "打开文档"), ("Script", "运行脚本"),
        ("Delay", "等待时间"), ("WaitWindow", "等待窗口"), ("WaitService", "等待服务"),
        ("HudOn", "显示参数台"), ("HudOff", "隐藏参数台"), ("Notify", "显示通知")
    ];

    internal ActionEditor(Shortcut? original, IReadOnlyList<Shortcut> entries,
        Action<Shortcut> tryRun, Func<Shortcut, string?> checkHotkey)
    {
        Title = original == null ? "新建多步操作" : "编辑多步操作";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Width = Math.Min(838, SystemParameters.WorkArea.Width - 16);
        Height = Math.Min(658, SystemParameters.WorkArea.Height - 16);
        Background = new SolidColorBrush(Color.FromRgb(26, 31, 51));
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 14;
        Foreground = (Brush)FindResource("Text");
        var blue = (Brush)FindResource("Blue");
        var muted = (Brush)FindResource("Sub");
        var divider = (Brush)FindResource("Divider");
        var error = new SolidColorBrush(Color.FromRgb(255, 159, 164));
        var root = new DockPanel();
        Content = new Border { BorderBrush = (Brush)FindResource("Stroke"), BorderThickness = new Thickness(1),
            Padding = new Thickness(20, 16, 20, 14), Child = root };
        TextBlock Caption(string text) => new() { Text = text, Foreground = muted, FontSize = 12,
            Margin = new Thickness(1, 8, 0, 5) };
        Button Tool(string text, Action click, string? tip = null)
        {
            var button = new Button { Content = text, ToolTip = tip, Padding = new Thickness(10, 6, 10, 6) };
            button.Click += (_, _) => click();
            return button;
        }
        void Highlight(Button button, bool selected)
        {
            button.Background = selected ? divider : Brushes.Transparent;
            button.BorderBrush = selected ? blue : Brushes.Transparent;
            button.Foreground = selected ? blue : Foreground;
        }

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        var close = new Button { Content = "取消", IsCancel = true };
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        var pin = new CheckBox { Content = "固定到紧凑区", IsChecked = original?.Pinned == true,
            VerticalAlignment = VerticalAlignment.Center, Foreground = blue };
        DockPanel.SetDock(pin, Dock.Right);
        header.Children.Add(pin);
        var title = new TextBlock { Text = Title, FontSize = 20, FontWeight = FontWeights.SemiBold,
            Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center };
        PreviewMouseLeftButtonDown += MainWindow.DragBackground;
        header.Children.Add(title);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var name = new TextBox { Text = original?.Name ?? "", MaxLength = 80 };
        var alias = new TextBox { Text = original?.Alias ?? "" };
        var hotkey = new TextBox { Text = original?.Hotkey ?? "", IsReadOnly = true,
            ToolTip = "按下组合键设置全局热键，退格键清除" };
        var clear = Tool("×", () => hotkey.Clear(), "清除热键");
        DockPanel.SetDock(clear, Dock.Right);
        var top = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, -12, 16) };
        void Field(string label, UIElement input) => top.Children.Add(new StackPanel
            { Margin = new Thickness(0, 0, 12, 0), Children = { Caption(label), input } });
        Field("名称", name);
        Field("搜索别名（可选，用空格分隔）", alias);
        Field("全局热键（可选，点击后按组合键）", new DockPanel { Children = { clear, hotkey } });
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            Foreground = muted, FontSize = 13, Margin = new Thickness(4, 0, 10, 0) };
        void Feedback(string message, bool failed = true)
        {
            status.Text = message;
            status.Foreground = failed ? error : (Brush)FindResource("Cyan");
        }
        hotkey.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Tab or Key.Escape) return;
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift
                or Key.RightShift or Key.LWin or Key.RWin) return;
            if (Keyboard.Modifiers == ModifierKeys.None && key is Key.Back or Key.Delete) { hotkey.Clear(); return; }
            if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0
                || key is Key.F12 or Key.None or Key.ImeProcessed)
            {
                Feedback("请用 Ctrl、Alt 或 Win 搭配其他按键，避开 F12。");
                return;
            }
            hotkey.Text = new KeyGestureConverter().ConvertToInvariantString(new KeyGesture(key, Keyboard.Modifiers));
            status.Text = "";
        };

        // Keep edits and every trial independent of both the saved shortcut and any running copy.
        var steps = original?.Steps.Select(s => s with { }).ToList() ?? [];
        // Equal script steps must be approved separately. Reordering keeps their identity.
        var approved = new HashSet<ActionStep>(ReferenceEqualityComparer.Instance);
        var draftId = original?.Id ?? Guid.NewGuid().ToString("N");
        int current = 0;
        var list = new StackPanel();
        var edit = new StackPanel();
        var types = new UniformGrid { Columns = 3 };
        var section = new TextBlock { Style = (Style)FindResource("Title"), Margin = new Thickness(4, 4, 0, 9) };
        var fields = new StackPanel();
        edit.Children.Add(section);
        edit.Children.Add(types);
        edit.Children.Add(fields);
        var editor = new ScrollViewer { Content = edit, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var up = new Button { Content = "↑", ToolTip = "上移一步" };
        var down = new Button { Content = "↓", ToolTip = "下移一步" };
        var remove = new Button { Content = "移除", ToolTip = "移除这一步" };
        up.Click += (_, _) => Move(-1);
        down.Click += (_, _) => Move(1);
        remove.Click += (_, _) => { steps.RemoveAt(current); Select(Math.Max(0, Math.Min(current, steps.Count - 1))); };
        var add = Tool("＋  添加步骤", () =>
        {
            int empty = steps.FindIndex(s => s.Kind.Length == 0);
            if (empty < 0) { empty = steps.Count; steps.Add(new ActionStep()); }
            Select(empty);
        });
        add.Foreground = blue;
        add.BorderBrush = divider;
        add.Margin = new Thickness(0, 8, 0, 0);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Children = { up, down, remove } };
        DockPanel.SetDock(tools, Dock.Right);
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 7),
            Children = { tools, new TextBlock { Text = "执行步骤", Style = (Style)FindResource("Title") } } };
        DockPanel.SetDock(heading, Dock.Top);
        DockPanel.SetDock(add, Dock.Bottom);
        var card = (Style)FindResource("Card");
        var left = new Border { Style = card, Child = new DockPanel { Children = { heading, add,
            new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } } } };
        var right = new Border { Style = card, Margin = new Thickness(12, 0, 0, 0), Child = editor };
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.43, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.57, GridUnitType.Star) });
        Grid.SetColumn(right, 1);
        body.Children.Add(left);
        body.Children.Add(right);

        foreach (var (kind, text) in Types)
        {
            var button = Tool(text, () =>
            {
                if (steps.Count == 0) steps.Add(new ActionStep());
                if (steps[current].Kind == kind) return;
                steps[current] = new ActionStep { Kind = kind, Optional = steps[current].Optional };
                Select(current);
            });
            button.Tag = kind;
            button.Margin = new Thickness(1);
            types.Children.Add(button);
        }
        void Move(int delta)
        {
            int other = current + delta;
            (steps[current], steps[other]) = (steps[other], steps[current]);
            Select(other);
        }
        void Select(int index)
        {
            current = index;
            status.Foreground = muted;
            status.Text = "仅检查会验证填写格式。试运行会实际执行步骤。";
            up.IsEnabled = current > 0;
            down.IsEnabled = current + 1 < steps.Count;
            remove.IsEnabled = steps.Count > 0;
            section.Text = steps.Count == 0 ? "选择第一步" : $"第 {index + 1} 步   ·   操作类型";
            fields.Children.Clear();
            editor.ScrollToTop();
            list.Children.Clear();
            foreach (Button b in types.Children)
                Highlight(b, steps.Count != 0 && (string)b.Tag == steps[current].Kind);
            if (steps.Count == 0)
            {
                list.Children.Add(Caption("从右侧选择操作，开始编排。"));
                return;
            }
            TextBlock? selection = null;
            for (int i = 0; i < steps.Count; i++)
            {
                int pos = i;
                var step = steps[i];
                var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
                text.Text = Summary(step);
                var row = Tool("", () => Select(pos));
                row.Content = new DockPanel { Children =
                {
                    new TextBlock { Text = $"{i + 1:00}", Foreground = muted, Width = 30, FontSize = 13 }, text
                }};
                row.Margin = new Thickness(0, 2, 1, 2);
                row.Height = 46;
                row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                Highlight(row, i == current);
                list.Children.Add(row);
                if (i == current) selection = text;
            }
            selection!.Loaded += (_, _) => selection.BringIntoView();
            var s = steps[current];
            if (s.Kind.Length == 0) return;
            void Update() { selection.Text = Summary(s); status.Text = ""; }
            Action? resetReview = null;
            if (s.ReviewPending)
            {
                var approval = new CheckBox { IsChecked = approved.Contains(s), Foreground = (Brush)FindResource("Cyan"),
                    Content = "核对以下路径后，保存时启用此导入脚本" };
                approval.Click += (_, _) =>
                {
                    if (approval.IsChecked == true) approved.Add(s); else approved.Remove(s);
                    Update();
                };
                var paths = Caption("");
                paths.TextWrapping = TextWrapping.Wrap;
                paths.Margin = new Thickness(1, 0, 0, 3);
                void ShowPaths() => paths.Text = $"脚本  {s.Target}\n{s.ScriptDetails}";
                resetReview = () =>
                {
                    approved.Remove(s);
                    approval.IsChecked = false;
                    ShowPaths();
                };
                ShowPaths();
                fields.Children.Add(approval);
                fields.Children.Add(paths);
            }
            void Input(string label, string initial, Action<string> set, string? filter = null)
            {
                fields.Children.Add(Caption(label));
                var value = new TextBox { Text = initial };
                value.TextChanged += (_, _) =>
                {
                    set(value.Text.Trim().Trim('"'));
                    resetReview?.Invoke();
                    Update();
                };
                if (filter == null) { fields.Children.Add(value); return; }
                var browse = Tool("浏览…", () =>
                {
                    if (filter == "Folder")
                    {
                        var folder = new OpenFolderDialog { Title = label };
                        if (folder.ShowDialog(this) == true) value.Text = folder.FolderName;
                    }
                    else
                    {
                        var file = new OpenFileDialog { Filter = filter, Title = label };
                        if (file.ShowDialog(this) == true) value.Text = file.FileName;
                    }
                });
                browse.Foreground = blue;
                DockPanel.SetDock(browse, Dock.Right);
                fields.Children.Add(new DockPanel { Children = { browse, value } });
            }
            if (s.Kind == "Project")
            {
                fields.Children.Add(Caption("选择已保存的项目"));
                var projects = new StackPanel();
                foreach (var p in entries.Where(p => p.Kind == "Project"))
                {
                    var button = Tool(p.Name, () => { s.Target = p.Id; Select(current); }, p.Target);
                    Highlight(button, p.Id == s.Target);
                    projects.Children.Add(button);
                }
                if (projects.Children.Count == 0) projects.Children.Add(Caption("请先在工作台中添加项目。"));
                fields.Children.Add(new ScrollViewer { Content = projects, MaxHeight = 126, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            }
            switch (s.Kind)
            {
                case "App": Input("程序路径或名称", s.Target, v => s.Target = v, "应用程序|*.exe"); break;
                case "Folder": Input("文件夹路径", s.Target, v => s.Target = v, "Folder"); break;
                case "File": Input("文档路径", s.Target, v => s.Target = v, "文档|*.*"); break;
                case "Url": Input("网址（HTTP 或 HTTPS）", s.Target, v => s.Target = v); break;
                case "Notify": Input("通知内容", s.Target, v => s.Target = v); break;
                case "WaitWindow": Input("等待出现窗口的进程名", s.Target, v => s.Target = v); break;
                case "WaitService": Input("本机服务地址，如 http://localhost:5173/", s.Target, v => s.Target = v); break;
                case "Script":
                    Input("本机 PowerShell 脚本", s.Target, v => s.Target = v, "PowerShell 脚本|*.ps1");
                    Input("工作目录（可选）", s.WorkingDir, v => s.WorkingDir = v, "Folder");
                    break;
            }
            if (s.Kind is "Script" or "Delay" or "WaitService" or "WaitWindow")
            {
                var seconds = new TextBox { Text = s.Seconds.ToString(), Width = 74, MaxLength = 6 };
                seconds.TextChanged += (_, _) => { s.Seconds = int.TryParse(seconds.Text, out int n) ? n : 0; Update(); };
                var timing = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
                if (s.Kind == "Script")
                {
                    var wait = new CheckBox { Content = "等待脚本退出", IsChecked = s.WaitForExit };
                    seconds.IsEnabled = s.WaitForExit;
                    wait.Click += (_, _) => { seconds.IsEnabled = s.WaitForExit = wait.IsChecked == true; Update(); };
                    timing.Children.Add(wait);
                }
                timing.Children.Add(Caption(s.Kind == "Delay" ? "等待秒数    " : "超时秒数    "));
                timing.Children.Add(seconds);
                fields.Children.Add(timing);
            }
            var optional = new CheckBox { Content = "可选步骤，失败时跳过并继续", IsChecked = s.Optional,
                Foreground = muted, Margin = new Thickness(1, 13, 0, 1) };
            optional.Click += (_, _) => { s.Optional = optional.IsChecked == true; Update(); };
            fields.Children.Add(optional);
        }
        string Summary(ActionStep s) => s.Kind == "" ? "选择操作类型…" :
            (s.ReviewPending ? approved.Contains(s) ? "保存后启用  " : "待启用  " : "") +
            (s.Optional ? "可选  " : "") + s.Describe(entries);

        void Submit(bool save = false, bool run = false)
        {
            if (string.IsNullOrWhiteSpace(name.Text)) { Feedback("请填写操作名称。"); name.Focus(); return; }
            if (steps.Count == 0) { Feedback("请至少添加一个步骤。"); return; }
            int blocked = steps.FindIndex(s => s.ReviewPending && !approved.Contains(s));
            if (blocked < 0) blocked = steps.FindIndex(s => s.ReviewPending);
            if (run && blocked >= 0)
            {
                Select(blocked);
                Feedback($"第 {blocked + 1} 步的导入脚本尚未启用。请逐项核对并勾选，保存后再试运行。");
                return;
            }
            for (int i = 0; i < steps.Count; i++)
            {
                if (steps[i].Check(entries) is not string problem) continue;
                Select(i);
                Feedback($"第 {i + 1} 步  {problem}");
                return;
            }
            var item = new Shortcut { Id = draftId, Name = name.Text.Trim(), Alias = alias.Text.Trim(),
                Pinned = pin.IsChecked == true, LastUsed = original?.LastUsed,
                Kind = "Action", Hotkey = hotkey.Text, Steps = steps.Select(s => s with
                    { NeedsReview = s.NeedsReview && !(save && approved.Contains(s)) }).ToList() };
            if (run) { tryRun(item); return; }
            if (!save) { Feedback($"已检查 {steps.Count} 步，格式正确。未执行或保存。", false); return; }
            if (checkHotkey(item) is string conflict) { Feedback(conflict); return; }
            Result = item;
            DialogResult = true;
        }
        var delete = Tool("删除操作", () =>
        {
            if (MessageBox.Show(this, $"删除“{original?.Name}”及其步骤？不会删除目标文件。", "删除多步操作",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                DialogResult = true;
        });
        delete.Visibility = original == null ? Visibility.Collapsed : Visibility.Visible;
        delete.Foreground = error;
        var save = Tool("保存", () => Submit(save: true));
        save.Background = new SolidColorBrush(Color.FromRgb(57, 94, 173));
        save.MinWidth = 84;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Children =
            { Tool("仅检查", () => Submit()), Tool("试运行", () => Submit(run: true)), save } };
        DockPanel.SetDock(actions, Dock.Right);
        var bottom = new DockPanel { Margin = new Thickness(0, 14, 0, 0), Children = { delete, actions, status } };
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        root.Children.Add(body);
        Select(Math.Max(0, steps.FindIndex(s => s.ReviewPending)));
        Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
    }
}
