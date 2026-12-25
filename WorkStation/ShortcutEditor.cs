using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;

namespace WorkStation;

internal sealed class ShortcutEditor : Window
{
    internal Shortcut? Result { get; private set; }
    internal bool RestoreRequested { get; private set; }

    internal ShortcutEditor(Shortcut? original, string defaultKind)
    {
        Title = original == null ? "添加入口" : "编辑入口";
        Width = Math.Min(572, SystemParameters.WorkArea.Width - 24);
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 14;
        Foreground = (Brush)FindResource("Text");
        var blue = (Brush)FindResource("Blue");
        var muted = (Brush)FindResource("Sub");
        var panel = new StackPanel();
        var frame = new DockPanel { Margin = new Thickness(24, 18, 24, 20) };
        Content = new Border
        {
            BorderBrush = (Brush)FindResource("Stroke"), BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.FromRgb(26, 31, 51)), CornerRadius = new CornerRadius(14),
            Child = frame
        };
        var header = new TextBlock { Text = Title, FontSize = 19, FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(0, 0, 0, 16), Background = Brushes.Transparent };
        PreviewMouseLeftButtonDown += MainWindow.DragBackground;
        DockPanel.SetDock(header, Dock.Top);
        frame.Children.Add(header);
        TextBlock Caption(string text) => new() { Text = text, Foreground = muted, FontSize = 13,
            Margin = new Thickness(0, 12, 0, 5) };

        string[] kinds = ["Project", "App", "Folder", "Url"];
        string[] prompts = ["项目根目录", "应用程序（.exe）", "文件夹路径", "网址（HTTP 或 HTTPS）"];
        int selected = Math.Max(0, Array.IndexOf(kinds, original?.Kind ?? defaultKind));
        var targets = new string?[kinds.Length];
        targets[selected] = original?.Target;
        var tabs = new UniformGrid { Columns = 4 };
        panel.Children.Add(tabs);
        var name = new TextBox { Text = original?.Name ?? "", MaxLength = 80 };
        var alias = new TextBox { Text = original?.Alias ?? "" };
        var target = new TextBox();
        var prompt = Caption("");
        var browse = new Button { Content = "浏览…", Foreground = blue, Margin = new Thickness(6, 0, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right);
        var pin = new CheckBox { Content = "固定到紧凑区", IsChecked = original?.Pinned ?? false,
            ToolTip = "紧凑区优先显示固定的入口，最多显示四个。", Margin = new Thickness(0, 8, 0, 2) };
        DockPanel.SetDock(pin, Dock.Right);
        panel.Children.Add(new DockPanel { Children = { pin, Caption("名称") } });
        panel.Children.Add(name);
        panel.Children.Add(prompt);
        panel.Children.Add(new DockPanel { Children = { browse, target } });
        panel.Children.Add(Caption("搜索别名（空格分隔，常用汉字自动匹配拼音首字母）"));
        panel.Children.Add(alias);
        Button ModePicker(string initial)
        {
            var button = new Button { MinWidth = 122, Padding = new Thickness(9, 5, 9, 5),
                BorderBrush = (Brush)FindResource("Stroke") };
            void Set(string value)
            {
                button.Tag = value;
                button.Content = ProjectItem.ModeLabel(value) + "   ▾";
                button.Foreground = value switch { "Auto" => blue, "Layout" => (Brush)FindResource("Lavender"), _ => muted };
            }
            Set(initial);
            button.Click += (_, _) =>
            {
                var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom,
                    Style = (Style)FindResource("Choices") };
                foreach (string mode in new[] { "Auto", "Manual", "Off", "Layout" })
                {
                    var option = new MenuItem { Header = ProjectItem.ModeLabel(mode), IsChecked = mode == (string)button.Tag };
                    option.Click += (_, _) => Set(mode);
                    menu.Items.Add(option);
                }
                menu.IsOpen = true;
            };
            return button;
        }
        var launch = new DockPanel();
        if (original?.LastSession is { Items.Count: > 0 } last)
        {
            var restore = new Button { Content = "恢复上次…", Foreground = blue, Padding = new Thickness(9, 4, 9, 4),
                ToolTip = $"查看 {last.At.ToLocalTime():MM/dd HH:mm} 的 {last.Items.Count} 个启动项。本次编辑将不保存。" };
            restore.Click += (_, _) => { RestoreRequested = true; DialogResult = true; };
            DockPanel.SetDock(restore, Dock.Right);
            launch.Children.Add(restore);
        }
        launch.Children.Add(Caption("各入口的打开方式"));
        var tools = new UniformGrid { Columns = 3, Margin = new Thickness(-4, -6, -4, 0) };
        Button AddTool(string label, string key)
        {
            var mode = ModePicker(original?.ProjectMode(key) ?? (key == "Folder" ? "Manual" : "Auto"));
            tools.Children.Add(new StackPanel { Margin = new Thickness(4,0,4,0), Children = { Caption(label), mode } });
            return mode;
        }
        var code = AddTool("VS Code", "Code");
        var terminal = AddTool("终端", "Terminal");
        var explorer = AddTool("文件夹", "Folder");
        var addUrl = new Button { Content = "＋  添加网页", Foreground = blue, Padding = new Thickness(8,4,8,4) };
        DockPanel.SetDock(addUrl, Dock.Right);
        var sites = new StackPanel();
        var project = new StackPanel { Margin = new Thickness(0,5,0,0), Children = { launch, tools,
            new DockPanel { Margin = new Thickness(0,8,0,2),
                Children = { addUrl, Caption("关联网页（可一次粘贴多行网址）") } }, sites } };
        panel.Children.Add(project);
        TextBox AddUrl(string value, string initial)
        {
            var mode = ModePicker(initial);
            mode.Margin = new Thickness(6, 0, 0, 0);
            var input = new TextBox { Text = value, AcceptsReturn = true, ToolTip = "HTTP 或 HTTPS 网址" };
            var removeLink = new Button { Content = "×", ToolTip = "移除网页", Foreground = muted };
            DockPanel.SetDock(removeLink, Dock.Right);
            DockPanel.SetDock(mode, Dock.Right);
            var row = new DockPanel { Margin = new Thickness(0,3,0,2), Tag = (input, mode),
                Children = { removeLink, mode, input } };
            sites.Children.Add(row);
            removeLink.Click += (_, _) => sites.Children.Remove(row);
            input.TextChanged += (_, _) =>
            {
                if (!input.Text.Contains('\n')) return;
                string[] lines = input.Text.Replace("\r", "").Split('\n');
                input.Text = lines[0];
                TextBox last = input;
                foreach (var line in lines.Skip(1))
                    if (!string.IsNullOrWhiteSpace(line) || lines.Length == 2) last = AddUrl(line.Trim(), (string)mode.Tag);
                last.Focus();
                last.CaretIndex = last.Text.Length;
            };
            return input;
        }
        addUrl.Click += (_, _) => AddUrl("", "Auto").Focus();
        if (original != null)
        {
            int index = 0;
            foreach (string url in original.Web.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                AddUrl(url, original.ProjectMode($"Url:{index++}"));
        }
        if (sites.Children.Count == 0) AddUrl("", "Auto");
        var paths = new StackPanel();
        var details = new Expander { Header = "工作区、终端目录与窗口布局", Content = paths,
            Foreground = blue, Margin = new Thickness(0, 12, 0, 0) };
        project.Children.Add(details);
        TextBox AddPath(string label, string? initial, string? filter = null)
        {
            var input = new TextBox { Text = initial ?? "" };
            var pick = new Button { Content = "浏览…", Foreground = blue, Margin = new Thickness(6, 0, 0, 0) };
            DockPanel.SetDock(pick, Dock.Right);
            paths.Children.Add(Caption(label));
            paths.Children.Add(new DockPanel { Children = { pick, input } });
            pick.Click += (_, _) =>
            {
                if (filter == null)
                {
                    var folder = new OpenFolderDialog { Title = label };
                    if (folder.ShowDialog(this) == true) input.Text = folder.FolderName;
                }
                else
                {
                    var file = new OpenFileDialog { Title = label, Filter = filter, DereferenceLinks = false };
                    if (file.ShowDialog(this) == true) input.Text = file.FileName;
                }
            };
            return input;
        }
        var workspace = AddPath("VS Code 工作区（留空使用项目根目录）", original?.Workspace,
            "VS Code 工作区 (*.code-workspace)|*.code-workspace");
        var terminalDir = AddPath("终端起始目录（留空使用项目根目录）", original?.TerminalDir);
        var layout = AddPath("PowerToys Workspaces 布局快捷方式（可选）", original?.LayoutLink,
            "布局快捷方式 (*.lnk)|*.lnk");
        var hint = Caption("已由 PowerToys 打开的入口请选「交给布局」，避免重复启动。选「普通启动」时会跳过布局并直接打开这些入口。");
        hint.TextWrapping = TextWrapping.Wrap;
        paths.Children.Add(hint);
        details.IsExpanded = layout.Text.Length + workspace.Text.Length + terminalDir.Text.Length > 0;
        SizeChanged += (_, e) =>
        {
            if (IsLoaded && e.HeightChanged && e.PreviousSize.Height > 0)
                Top += (e.PreviousSize.Height - e.NewSize.Height) / 2;
        };
        var error = Caption("");
        error.TextWrapping = TextWrapping.Wrap;
        error.Foreground = new SolidColorBrush(Color.FromRgb(255, 150, 158));

        void Select(int index)
        {
            error.Text = "";
            if (selected != index) targets[selected] = target.Text;
            selected = index;
            target.Text = targets[index] ?? "";
            prompt.Text = prompts[index];
            browse.Visibility = index == 3 ? Visibility.Collapsed : Visibility.Visible;
            project.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (Button tab in tabs.Children)
            {
                bool active = (int)tab.Tag == index;
                tab.Foreground = active ? blue : muted;
                tab.BorderBrush = active ? blue : Brushes.Transparent;
                tab.Background = active ? (Brush)FindResource("Divider") : Brushes.Transparent;
            }
        }
        foreach (string text in new[] { "项目", "程序", "文件夹", "网页" })
        {
            var tab = new Button { Content = text, Tag = tabs.Children.Count };
            tab.Click += (_, _) => Select((int)tab.Tag);
            tabs.Children.Add(tab);
        }
        Select(selected);
        browse.Click += (_, _) =>
        {
            string path;
            if (kinds[selected] == "App")
            {
                var file = new OpenFileDialog { Filter = "应用程序 (*.exe)|*.exe" };
                if (file.ShowDialog(this) != true) return;
                path = file.FileName;
            }
            else
            {
                var folder = new OpenFolderDialog { Title = prompt.Text };
                if (folder.ShowDialog(this) != true) return;
                path = folder.FolderName;
            }
            target.Text = path;
            if (string.IsNullOrWhiteSpace(name.Text))
                name.Text = selected == 1 ? Path.GetFileNameWithoutExtension(path) : new DirectoryInfo(path).Name;
        };

        var save = new Button { Content = "保存", IsDefault = true, Background = (Brush)FindResource("Divider"),
            BorderBrush = blue, MinWidth = 86 };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 72 };
        var remove = new Button { Content = "删除入口", Foreground = error.Foreground,
            Visibility = original == null ? Visibility.Collapsed : Visibility.Visible };
        DockPanel.SetDock(save, Dock.Right);
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(remove, Dock.Left);
        var footer = new StackPanel { Children = { error,
            new DockPanel { LastChildFill = false, Children = { remove, save, cancel } } } };
        DockPanel.SetDock(footer, Dock.Bottom);
        frame.Children.Add(footer);
        frame.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        remove.Click += (_, _) =>
        {
            if (MessageBox.Show(this, $"移除“{original?.Name}”入口？不会删除目标文件。", "删除入口",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                DialogResult = true;
        };
        static bool ValidUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" && uri.Host.Length > 0;
        save.Click += (_, _) =>
        {
            string kind = kinds[selected], path = target.Text.Trim().Trim('"');
            string Optional(TextBox field) => kind == "Project" ? field.Text.Trim().Trim('"') : "";
            string editorPath = Optional(workspace), cwd = Optional(terminalDir), link = Optional(layout);
            var urls = new List<string>();
            var modes = new Dictionary<string, string> { ["Code"] = (string)code.Tag,
                ["Terminal"] = (string)terminal.Tag, ["Folder"] = (string)explorer.Tag };
            if (kind == "Project")
            {
                var seen = new HashSet<string>();
                foreach (DockPanel row in sites.Children)
                {
                    var (input, mode) = ((TextBox, Button))row.Tag;
                    string url = input.Text.Trim();
                    if (url.Length == 0) continue;
                    if (!ValidUrl(url) || !seen.Add(new Uri(url).AbsoluteUri))
                    {
                        error.Text = "请填写有效且不重复的 HTTP 或 HTTPS 网址。";
                        input.Focus();
                        return;
                    }
                    modes[$"Url:{urls.Count}"] = (string)mode.Tag;
                    urls.Add(url);
                }
            }
            if (string.IsNullOrWhiteSpace(name.Text)) error.Text = "请输入名称。";
            else if (string.IsNullOrWhiteSpace(path)) error.Text = "请填写入口目标。";
            else if (kind is "Project" or "Folder" && !Path.IsPathFullyQualified(path)) error.Text = "请填写完整目录路径。";
            else if (kind == "App" && (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || path.Contains('"')))
                error.Text = "请选择 .exe 应用程序。";
            else if (kind == "Url" && !ValidUrl(path)) error.Text = "请输入完整的 HTTP 或 HTTPS 网址。";
            else if (editorPath != "" && (!Path.IsPathFullyQualified(editorPath) || !editorPath.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)))
                error.Text = "请填写 .code-workspace 文件的完整路径。";
            else if (cwd != "" && !Path.IsPathFullyQualified(cwd))
                error.Text = "请填写完整的终端起始目录。";
            else if (link != "" && (!Path.IsPathFullyQualified(link) || !link.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)))
                error.Text = "请填写 PowerToys 布局快捷方式 (.lnk) 的完整路径。";
            else if (kind == "Project" && link == "" && modes.ContainsValue("Layout"))
            {
                error.Text = "已选择「交给布局」，请关联 PowerToys 布局快捷方式。";
                details.IsExpanded = true;
                layout.Focus();
            }
            else if (kind == "Project" && link == "" && modes.Values.All(mode => mode == "Off"))
                error.Text = "请启用至少一个项目入口或选择窗口布局。";
            else
            {
                Result = new Shortcut { Kind = kind, Name = name.Text.Trim(), Target = path, Alias = alias.Text.Trim(),
                    Pinned = pin.IsChecked == true, LastUsed = original?.LastUsed,
                    Workspace = editorPath, TerminalDir = cwd, LayoutLink = link, Web = string.Join(Environment.NewLine, urls),
                    LastSession = kind == "Project" ? original?.LastSession : null,
                    LastComplete = kind == "Project" ? original?.LastComplete : null,
                    ProjectModes = kind == "Project" ? modes : null,
                    Editor = modes["Code"] == "Auto", Terminal = modes["Terminal"] == "Auto", Explorer = modes["Folder"] == "Auto" };
                if (original != null) Result.Id = original.Id;
                DialogResult = true;
            }
        };
        Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
    }
}
