using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WorkStation;

public partial class MainWindow
{
    private readonly List<Button> _buttons = [];
    private readonly List<Button> _compact = [], _all = [];
    private Shortcut[] _ordered = [];
    private readonly Dictionary<Shortcut,(Button Button, TextBlock Name)> _hits = [];
    private int _index;
    private bool _launching;
    private static readonly SolidColorBrush Highlight = Solid("#374775");
    private static readonly SolidColorBrush Tile = Solid("#42354262");
    private static SolidColorBrush Solid(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        b.Freeze();
        return b;
    }

    private TextBlock Glyph(string symbol, string shade, double size = 18) => new()
    {
        Text = symbol, FontFamily = (FontFamily)FindResource("Symbols"),
        Foreground = (Brush)FindResource(shade), VerticalAlignment = VerticalAlignment.Center, FontSize = size
    };

    private Button EntryButton(Shortcut entry, bool projectTile = false, bool result = false)
    {
        var (icon, tint) = entry.Kind switch
        {
            "Project" => ("\uE81E","Blue"), "Folder" => ("\uE8B7","Cyan"),
            "Action" => ("\uE768","Lavender"),
            "Url" => ("\uE774","Lavender"), _ => ("\uE756","Cyan")
        };
        var body = new DockPanel();
        var logo = Glyph(icon,tint,projectTile ? 22 : 17);
        logo.Margin = new Thickness(0,0,10,0);
        var name = new TextBlock { Text = entry.Name, FontSize = projectTile ? 16 : 14,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (projectTile)
        {
            var heading = new DockPanel { Margin = new Thickness(0,0,0,7) };
            heading.Children.Add(logo);
            var open = new Button { Content = Glyph("\uE712","Blue",17), Padding = new(6,1,6,1),
                ToolTip = "项目操作   Ctrl + K", HorizontalAlignment = HorizontalAlignment.Right };
            open.Click += (_, e) => { e.Handled = true; ProjectOptions(entry); };
            if (entry.Pinned) heading.Children.Add(Glyph("\uE718","Blue",13));
            heading.Children.Add(open);
            DockPanel.SetDock(heading,Dock.Top);
            body.Children.Add(heading);
            var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,9,0,0) };
            void Tool(bool enabled,string glyph,string color)
            {
                if (!enabled) return;
                var v = Glyph(glyph,color,14);
                v.Margin = new Thickness(0,0,14,0);
                tools.Children.Add(v);
            }
            var kinds = entry.ProjectItems().Select(item => item.Kind).ToHashSet();
            Tool(kinds.Contains("Layout"),"\uE8A9","Blue");
            Tool(kinds.Contains("Code"),"\uE943","Blue"); Tool(kinds.Contains("Terminal"),"\uE756","Cyan");
            Tool(kinds.Contains("Folder"),"\uE8B7","Sub"); Tool(kinds.Contains("Url"),"\uE774","Lavender");
            DockPanel.SetDock(tools,Dock.Bottom);
            body.Children.Add(tools);
        }
        else
        {
            body.Children.Add(logo);
            if (entry.Pinned)
            {
                var pin = Glyph("\uE718","Blue",12);
                DockPanel.SetDock(pin, Dock.Right);
                body.Children.Add(pin);
            }
        }
        string detail = entry.Kind == "Action" ? $"{entry.Steps.Count} 步  {entry.Hotkey}".Trim() : entry.Target;
        if (entry.Kind == "Action" && entry.Steps.Any(x => x.ReviewPending))
        {
            detail = "导入脚本待启用";
            name.Foreground = Brushes.LightSalmon;
        }
        if (result)
        {
            var destination = new TextBlock { Text = detail, TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 355, FlowDirection = FlowDirection.LeftToRight, Foreground = (Brush)FindResource("Sub"),
                FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10,0,0,0) };
            DockPanel.SetDock(destination,Dock.Right);
            body.Children.Add(destination);
        }
        body.Children.Add(name);
        var btn = new Button
        {
            Content = body, Tag = entry, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = projectTile ? Tile : Brushes.Transparent, BorderBrush = projectTile ?
                (Brush)FindResource("Stroke") : Brushes.Transparent,
            Padding = new Thickness(projectTile ? 14 : 9, 6, 9, 6), Margin = new Thickness(2,2,4,3),
            Height = projectTile ? 106 : result ? 47 : 42, Width = projectTile ? 181 : double.NaN,
            ToolTip = entry.Name + "\n" + detail + "\n右键编辑"
        };
        if (result) _hits[entry] = (btn,name);
        btn.Click += (_, e) => { if (ReferenceEquals(e.Source,btn)) Launch(entry); };
        btn.MouseRightButtonUp += (_, e) => { e.Handled = true; Edit(entry,entry.Kind); };
        btn.GotKeyboardFocus += (_, _) => { int i = _buttons.IndexOf(btn); if (i >= 0) SelectButton(i); };
        btn.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Up or Key.Down) || _buttons.Count == 0) return;
            Keyboard.Focus(Query);
            SelectButton((_index + (e.Key == Key.Down ? 1 : -1) + _buttons.Count) % _buttons.Count);
            e.Handled = true;
        };
        return btn;
    }

    private void BuildEntries()
    {
        _all.Clear(); _hits.Clear();
        Projects.Children.Clear(); Actions.Children.Clear();
        _ordered = _settings.Entries.OrderByDescending(s => s.Kind == "Project").ThenByDescending(s => s.Kind == "Action").ToArray();
        ListResults(false);
    }

    private void EnsureDashboard()
    {
        if (Projects.Children.Count != 0 || _all.Count != 0) return;
        foreach (var e in _ordered)
        {
            if (_settings.HiddenOnBoard.Contains(e.Id)) continue;
            bool project = e.Kind == "Project";
            var btn = EntryButton(e,project);
            _all.Add(btn);
            if (project) Projects.Children.Add(btn); else Actions.Children.Add(btn);
        }
        if (Projects.Children.Count < 2)
        {
            var add = new Button { Content = "＋   添加项目", Foreground = (Brush)FindResource("Sub"),
                Width = 138, Height = 106, BorderBrush = (Brush)FindResource("Divider"), Margin = new Thickness(2) };
            add.Click += AddProject;
            Projects.Children.Add(add);
        }
    }

    private void FillCompact(Shortcut? selected)
    {
        // Pins keep their order. The remaining slots prefer recent successes and then dashboard order.
        var top = _ordered.OrderByDescending(s => s.Pinned)
            .ThenByDescending(s => s.Pinned ? null : s.LastUsed).Take(4).ToArray();
        // When collapsing with F2 keep the current selection reachable until the next query or dismissal.
        if (selected != null && top.Length == 4 && !top.Contains(selected)) top[^1] = selected;
        if (Quick.Children.Count > 0 && _compact.Select(b => (Shortcut)b.Tag).SequenceEqual(top)) return;
        _compact.Clear();
        Quick.Children.Clear();
        foreach (var entry in top)
        {
            var btn = EntryButton(entry);
            _compact.Add(btn);
            Quick.Children.Add(btn);
        }
        if (top.Length == 0)
        {
            var add = new Button { Content = "＋  添加入口" };
            add.Click += AddAction;
            Quick.Children.Add(add);
        }
    }

    private void MarkUsed(Shortcut entry)
    {
        if (_closing || _settings.Entries.FirstOrDefault(s => s.Id == entry.Id) is not { } current) return;
        current.LastUsed = DateTimeOffset.UtcNow;
        Persist();
        if (!_expanded && !Searching) ListResults(IsVisible);
    }

    private void QueryChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsVisible || !IsInitialized || _source == null) return;
        ListResults(false);
        ResizeView(queryChange: true);
    }

    private void ListResults(bool retain)
    {
        if (retain && Searching) return; // F2 changes only the width of the same result list.
        var previous = retain && _index < _buttons.Count ? (Shortcut)_buttons[_index].Tag : null;
        if (_buttons.Count != 0) Paint(_buttons[_index],false);
        _buttons.Clear();
        Hint.Visibility = ShowWhen(Query.Text.Length == 0);
        if (Searching)
        {
            string term = Query.Text.Trim();
            var hits = _settings.Entries.Select(x => (Entry:x,Score:x.Score(term)))
                .Where(p=>p.Score >= 0).OrderByDescending(p=>p.Score).Take(30);
            foreach (var h in hits)
            {
                if (!_hits.TryGetValue(h.Entry,out var hit))
                {
                    if (_hits.Count >= 90) _hits.Clear();
                    EntryButton(h.Entry, result:true);
                    hit = _hits[h.Entry];
                }
                var range = h.Entry.HighlightRange(term);
                if (!range.Equals(hit.Name.Tag))
                {
                    hit.Name.Tag = range;
                    string label = h.Entry.Name;
                    if (range.End == 0) hit.Name.Text = label;
                    else
                    {
                        hit.Name.Inlines.Clear();
                        if (range.Start > 0) hit.Name.Inlines.Add(label[..range.Start]);
                        hit.Name.Inlines.Add(new Run(label[range.Start..range.End]) { Foreground = (Brush)FindResource("Cyan") });
                        if (range.End < label.Length) hit.Name.Inlines.Add(label[range.End..]);
                    }
                }
                _buttons.Add(hit.Button);
            }
            // Keep matching rows attached as the query narrows. Reparenting the
            // full list on every keystroke also resets hover and focus feedback.
            var rows = Matches.Children;
            for (int i = rows.Count - 1; i >= 0; i--)
                if (rows[i] is not Button button || !_buttons.Contains(button)) rows.RemoveAt(i);
            for (int i = 0; i < _buttons.Count; i++)
            {
                var button = _buttons[i];
                if (i < rows.Count && rows[i] == button) continue;
                if (button.Parent == Matches) rows.Remove(button);
                rows.Insert(i, button);
            }
            if (_buttons.Count == 0)
                Matches.Children.Add(new TextBlock { Text = "没有匹配的入口。按 F2 展开后可以添加。",
                    Foreground = (Brush)FindResource("Sub"), Margin = new Thickness(12,15,0,0) });
            Hits.ScrollToHome();
        }
        else if (_expanded)
        {
            EnsureDashboard();
            foreach (var button in _all)
                if (Board.IsShown(button.Parent == Projects ? 0 : 1)) _buttons.Add(button);
        }
        else
        {
            FillCompact(previous);
            _buttons.AddRange(_compact);
        }
        _index = -1;
        if (_buttons.Count == 0) { _index = 0; return; }
        SelectButton(Math.Max(0,_buttons.FindIndex(b=>b.Tag == previous)));
        if (retain && _expanded)
        {
            // The dashboard was collapsed when SelectButton ran. Scroll once it has been arranged.
            var selected = _buttons[_index];
            Dispatcher.InvokeAsync(() => { if (selected.IsVisible) selected.BringIntoView(); },
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void Paint(Button btn, bool selected, bool animate = false)
    {
        bool tile = btn.Parent == Projects;
        var fill = selected ? Highlight : tile ? Tile : Brushes.Transparent;
        if (animate && btn.IsVisible && Motion.Enabled && btn.Background is SolidColorBrush old)
        {
            Color from = old.Color, to = fill.Color;
            if (from.A == 0) from = Color.FromArgb(0, to.R, to.G, to.B);
            if (to.A == 0) to = Color.FromArgb(0, from.R, from.G, from.B);
            var wash = new SolidColorBrush(to);
            wash.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(from, to, TimeSpan.FromMilliseconds(60))
                { FillBehavior = FillBehavior.Stop });
            btn.Background = wash;
        }
        else btn.Background = fill;
        btn.BorderBrush = selected ? (Brush)FindResource("Blue") :
            tile ? (Brush)FindResource("Stroke") : Brushes.Transparent;
    }

    private void SelectButton(int i)
    {
        bool moving = _index >= 0 && _index < _buttons.Count && _index != i;
        if (moving) Paint(_buttons[_index], false, true);
        _index = i;
        Paint(_buttons[i], true, moving);
        if (_buttons[i].IsVisible) _buttons[i].BringIntoView();
    }

    private async void Launch(Shortcut entry)
    {
        if (_running != null) { _running.Activate(); return; }
        if (_launching || Board?.Editing == true || _dialog || InSettings || _closing) return;
        if (entry.Kind == "Action")
        {
            if (!IsActive || Exiting) Present();
            _dialog = true;
            try { RunAction(entry, this, false); }
            finally { _dialog = false; }
            return;
        }
        _launching = true;
        Dismiss(false);
        try
        {
            var opened = new List<ProjectItem>();
            string? error = entry.Kind == "Project" ? await OpenProject(entry, opened, CancellationToken.None, markUsed: true)
                : await Task.Run(new ProjectItem(entry.Kind, entry.Target).Open);
            if (error == null && entry.Kind != "Project") MarkUsed(entry);
            if (error != null && !_closing)
            {
                Warn(error); Present();
                if (entry.Kind == "Project") _ = Dispatcher.InvokeAsync(() => RetryProject(entry,opened,error));
            }
        }
        finally { _launching = false; }
    }

    private void AddProject(object sender,RoutedEventArgs e) => Edit(null,"Project");
    private void AddAction(object sender,RoutedEventArgs e) => Edit(null,"App");
    private void AddSequence(object sender,RoutedEventArgs e) => Edit(null,"Action");

    private void Edit(Shortcut? existing,string kind)
    {
        if (_dialog || Board.Editing || _launching) return;
        _dialog = true;
        try
        {
            Shortcut? result;
            if ((existing?.Kind ?? kind) == "Action")
            {
                ActionEditor? editor = null;
                editor = new ActionEditor(existing, _settings.Entries,
                    draft => RunAction(draft, editor!, true), CheckActionHotkey) { Owner = this };
                if (editor.ShowDialog() != true) return;
                result = editor.Result;
            }
            else
            {
                var editor = new ShortcutEditor(existing,kind) { Owner = this };
                if (editor.ShowDialog() != true) return;
                if (editor.RestoreRequested) { ReviewSession(existing); return; }
                result = editor.Result;
            }
            int i = existing == null ? _settings.Entries.Count : _settings.Entries.IndexOf(existing);
            if (existing != null) _settings.Entries.RemoveAt(i);
            if (result != null) _settings.Entries.Insert(i,result);
            else if (existing != null) _settings.HiddenOnBoard.Remove(existing.Id);
            if (existing?.Kind == "Action" && result == null)
                SetKeys(_settings.LauncherKey, _settings.HudKey, _settings.HudMoveKey, true, out _);
            BuildEntries();
            ResizeView();
            Persist();
        }
        finally { _dialog = false; Keyboard.Focus(Query); }
    }
}
