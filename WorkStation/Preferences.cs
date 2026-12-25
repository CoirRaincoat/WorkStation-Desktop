using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace WorkStation;

public partial class MainWindow
{
    private Settings? _draft;
    private readonly Dictionary<int,string> _keys = [];
    private Dictionary<int,string> _actionKeys = [];
    private int _nextId = 1;
    private int _workId, _panelId, _moveId;

    // WM_HOTKEY needs a handle, but no top-level window or composition target.
    private sealed class HotkeyWindow : Forms.NativeWindow
    {
        private readonly Action<int> _handle;
        internal HotkeyWindow(Action<int> handle)
        {
            _handle = handle;
            CreateHandle(new Forms.CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE
        }
        protected override void WndProc(ref Forms.Message m)
        {
            if (m.Msg == 0x0312) _handle((int)m.WParam);
            else base.WndProc(ref m);
        }
    }

    private void HotkeyPressed(int id)
    {
        if (!_closing && (!_dialog || _running != null || id == _workId))
        {
            // Registered combinations arrive as WM_HOTKEY instead of PreviewKeyDown.
            if (InSettings && IsActive && Keyboard.FocusedElement is TextBox input &&
                (input == WorkKey || input == PanelKey || input == MoveKey) && _keys.TryGetValue(id, out string? gesture))
            {
                input.Text = gesture;
                KeyFeedback.Text = "";
                return;
            }
            if (_running != null && id != _panelId && id != _moveId) _running.Activate();
            else if (id == _workId)
            {
                if (IsVisible && IsActive && !Exiting && !_dialog) Dismiss(); else Present();
            }
            else if (id == _panelId) TogglePanel(null,EventArgs.Empty);
            else if (id == _moveId) ToggleHudHandles();
            else if (_actionKeys.TryGetValue(id, out var actionId) &&
                _settings.Entries.FirstOrDefault(s => s.Id == actionId && s.Kind == "Action") is { } action)
                Launch(action);
        }
    }

    // Register replacements first, retaining existing bindings on conflict.
    private string? CheckActionHotkey(Shortcut action)
    {
        SetKeys(_settings.LauncherKey, _settings.HudKey, _settings.HudMoveKey, false, out var error, action);
        return error;
    }

    private bool SetKeys(string work,string hud,string move,bool startup,out string? error, Shortcut? replacement = null,
        IReadOnlyList<Shortcut>? source = null, bool preview = false)
    {
        var problems = new List<string>();
        int Bind(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            foreach (var pair in _keys)
                if (pair.Value == text) return pair.Key;

            try
            {
                if (new KeyGestureConverter().ConvertFromInvariantString(text) is KeyGesture key &&
                    key.Modifiers != ModifierKeys.None)
                {
                    int id = _nextId++;
                    if (Native.Register(_source!.Handle,id,(uint)key.Modifiers,(uint)KeyInterop.VirtualKeyFromKey(key.Key)))
                    {
                        _keys.Add(id,text);
                        return id;
                    }
                }
            }
            catch (Exception ex) when (ex is FormatException or NotSupportedException or ArgumentException) { }
            problems.Add(text);
            return 0;
        }
        int a = Bind(work), b = Bind(hud);
        error = a == b && a != 0 ? "工作台和参数台需要不同的热键。" :
            a == 0 || b == 0 ? $"热键不可用 {string.Join("、",problems)}，请在设置中更换。" : null;
        var actions = new Dictionary<int,string>();
        var entries = (source ?? _settings.Entries).Where(s => s.Kind == "Action" && s.Id != replacement?.Id);
        if (replacement != null) entries = entries.Append(replacement);
        foreach (var action in entries)
        {
            if (action.Hotkey.Length == 0 || action.Steps.Any(step => step.ReviewPending)) continue;
            int id = Bind(action.Hotkey);
            if (id == 0 || id == a || id == b || !actions.TryAdd(id, action.Id))
                error ??= $"操作「{action.Name}」的热键 {action.Hotkey} 不可用或重复。";
        }
        // Older configurations may already use the new default for an action.
        // On startup keep that action registered and leave the tray command available.
        int moveId = Bind(move);
        if (moveId == 0 || moveId == a || moveId == b || actions.ContainsKey(moveId))
        {
            error ??= $"移动参数台的热键 {move} 不可用或重复，请在设置中更换。";
            moveId = 0;
        }
        if (!preview && (startup || error == null))
        {
            _workId = a;
            _panelId = b == a ? 0 : b;
            _moveId = moveId;
            _actionKeys = actions;
        }
        foreach (int old in _keys.Keys.Where(i => i != _workId && i != _panelId && i != _moveId && !_actionKeys.ContainsKey(i)).ToArray())
        {
            Native.Unregister(_source!.Handle,old);
            _keys.Remove(old);
        }
        return error == null;
    }

    private void CaptureKey(object sender,KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.Tab) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift
            or Key.RightShift or Key.LWin or Key.RWin) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0
            || key is Key.F12 or Key.None or Key.ImeProcessed)
        {
            KeyFeedback.Text = "请用 Ctrl、Alt 或 Win 搭配其他按键，避开 F12。";
            return;
        }
        var gesture = new KeyGesture(key, Keyboard.Modifiers);
        ((TextBox)sender).Text = new KeyGestureConverter().ConvertToInvariantString(gesture);
        KeyFeedback.Text = "";
    }

    private void ApplyPanel(Settings s)
    {
        try { _overlay.Configure(s); }
        catch (Win32Exception)
        {
            _overlay.Hide();
            s.ShowHud = false;
            Warn("未能设置鼠标穿透，参数台已关闭。");
        }
        if (PanelBtn != null) UpdatePanelButton(s);
        UpdateSubscriptions();
        if (Board == null && (s.PreloadSearch ?? _overlay.IsVisible))
            Dispatcher.InvokeAsync(PrepareSearch, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private string PanelCaption(Settings s) => (_overlay.IsVisible ? "隐藏参数台" : "显示参数台") + "    " + s.HudKey;

    private void UpdatePanelButton(Settings s)
    {
        PanelBtn.Foreground = (Brush)FindResource(_overlay.IsVisible ? "Cyan" : "Sub");
        PanelBtn.ToolTip = PanelCaption(s);
    }

    private void TogglePanel(object? sender,EventArgs e)
    {
        if (_dialog && _running == null) return;
        if (_draft != null) { HudOn.IsChecked = HudOn.IsChecked != true; return; }
        _settings.ShowHud = !_settings.ShowHud;
        if (_settings.ShowHud && !_settings.Cards.Any(c => c.Enabled))
        {
            int memory = _settings.Cards.FindIndex(c => c.Kind == "Memory");
            _settings.Cards[memory] = _settings.Cards[memory] with { Enabled = true };
        }
        ApplyPanel(_settings);
        Persist();
    }

    private void DockHud(string corner)
    {
        if (_closing || _dialog) return;
        var s = _draft ?? _settings;
        bool changed = s.HudPosition != null || s.Corner != corner;
        s.HudPosition = null;
        s.Corner = corner;
        _overlay.Reposition();
        if (InSettings) RefreshHudPlacement();
        else if (changed) Persist();
    }

    private void InitPreferences()
    {
        foreach (var (id,caption) in new[] { ("TopLeft","左上"), ("TopRight","右上"), ("BottomLeft","左下"), ("BottomRight","右下") })
        {
            var b = new Button { Content = caption, Tag = id, Padding = new Thickness(4,5,4,5), Margin = new Thickness(2) };
            b.Click += (_,_) => { if (InSettings) DockHud(id); };
            Corners.Children.Add(b);
        }
        MoveHudButton.Click += (_, _) => ToggleHudHandles();
        foreach (var box in new[] { HudOn, AlignHorizontal, IconsOn, LabelsOn, AvoidCaption })
        {
            box.Checked += (_, _) => Preview();
            box.Unchecked += (_, _) => Preview();
        }
        foreach (var slider in new[] { HudWidth, HudAlpha, HudMargin, HudSize })
            slider.ValueChanged += (_, _) => Preview();
    }

    private void SettingsClick(object sender,RoutedEventArgs e) => OpenPreferences();

    private void ShowPreloadChoice() => PreloadButton.Content = _draft?.PreloadSearch switch
    {
        true => "搜索预热 · 开启 ⌄",
        false => "搜索预热 · 关闭 ⌄",
        null => "搜索预热 · 自动 ⌄"
    };

    private void ChoosePreload(object sender, RoutedEventArgs e)
    {
        if (_draft is not { } draft) return;
        var menu = Options(PreloadButton);
        void Add(bool? choice, string label) => Option(menu, label, draft.PreloadSearch == choice, () =>
        {
            draft.PreloadSearch = choice;
            ShowPreloadChoice();
        });
        Add(null, "自动 · 显示参数台时预热");
        Add(true, "开启 · 仅托盘时也预热");
        Add(false, "关闭 · 首次唤出时加载");
        menu.IsOpen = true;
    }

    private void OpenPreferences()
    {
        if (InSettings || _dialog || Board.Editing) return;
        if (Corners.Children.Count == 0) InitPreferences();
        HudOn.IsChecked = _settings.ShowHud;
        IconsOn.IsChecked = _settings.ShowIcons;
        LabelsOn.IsChecked = _settings.ShowLabels;
        AvoidCaption.IsChecked = _settings.AvoidCaption;
        HudSize.Value = _settings.HudFont;
        AlignHorizontal.IsChecked = _settings.Horizontal;
        HudWidth.Value = _settings.HudWidth;
        HudAlpha.Value = _settings.HudOpacity;
        HudMargin.Value = _settings.MarginSize;
        WorkKey.Text = _settings.LauncherKey;
        PanelKey.Text = _settings.HudKey;
        MoveKey.Text = _settings.HudMoveKey;
        PortBox.Text = _settings.MagpiePort.ToString(CultureInfo.InvariantCulture);
        KeyFeedback.Text = "";
        _draft = _settings.Copy();
        ShowPreloadChoice();
        BuildCardRows();
        CardScroll.ScrollToTop();
        RefreshHudPlacement();
        ResizeView(animateBounds: true);
        Preview();
        if (IsActive) HudOn.Focus();
    }

    private void Preview()
    {
        var s = _draft;
        if (s == null) return;
        s.ShowIcons = IconsOn.IsChecked == true;
        s.ShowLabels = LabelsOn.IsChecked == true;
        s.AvoidCaption = AvoidCaption.IsChecked == true;
        s.HudFont = (int)HudSize.Value;
        SizeLabel.Text = $"字号    {s.HudFont}";
        AdapterLabel.Text = "网卡   ·   " + (s.AdapterId == "" ? "自动选择物理网卡" : s.AdapterName);
        s.ShowHud = HudOn.IsChecked == true;
        s.Horizontal = AlignHorizontal.IsChecked == true;
        s.HudWidth = (int)HudWidth.Value;
        s.HudOpacity = (int)HudAlpha.Value;
        s.MarginSize = (int)HudMargin.Value;
        HudWidth.IsEnabled = !s.Horizontal;
        WidthLabel.Text = s.Horizontal ? "宽度    横排按内容自动换行" : $"纵向宽度    {s.HudWidth}";
        OpacityLabel.Text = $"背景不透明度    {s.HudOpacity}%";
        if (s.HudPosition is null) MarginLabel.Text = $"边缘距离    {s.MarginSize}";
        ApplyPanel(s);
        MoveHudButton.IsEnabled = _overlay.IsVisible;
    }

    private void RefreshHudPlacement()
    {
        if (_draft is not { } s) return;
        UpdateMonitorLabel();
        bool docked = s.HudPosition is null;
        HudMargin.IsEnabled = docked;
        AvoidCaption.IsEnabled = docked && s.Corner is "TopLeft" or "TopRight";
        MarginLabel.Text = docked ? $"边缘距离    {s.MarginSize}" : "自定义位置    ·    选择角落可恢复停靠";
        foreach (Button b in Corners.Children)
        {
            bool current = docked && (string)b.Tag == s.Corner;
            b.Background = current ? Highlight : Brushes.Transparent;
            b.BorderBrush = (Brush)FindResource(current ? "Blue" : "Stroke");
        }
    }

    private void EntryVisibility(object sender,RoutedEventArgs e)
    {
        if (_dialog || _draft is not { } s) return;
        var dialog = new ReviewWindow(this,"工作台入口","勾选在常用项目和快捷操作中显示的入口。隐藏后仍可搜索，固定项和热键不变。");
        var hidden = new HashSet<string>(s.HiddenOnBoard);
        foreach (var entry in _ordered)
        {
            var item = new CheckBox { Content = new TextBlock { Text = entry.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                IsChecked = !hidden.Contains(entry.Id), ToolTip = entry.Kind == "Action" ? $"{entry.Steps.Count} 步" : entry.Target };
            item.Click += (_,_) => { if (item.IsChecked == true) hidden.Remove(entry.Id); else hidden.Add(entry.Id); };
            string kind = entry.Kind switch { "Project" => "项目", "Action" => "多步", "Url" => "网页", "Folder" => "目录", _ => "工具" };
            var tag = new TextBlock { Text = kind, Foreground = (Brush)FindResource("Sub"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(tag,Dock.Right);
            dialog.Row(new DockPanel { Children = { tag,item } });
        }
        dialog.Hint.Text = "返回后点击「保存」生效。";
        dialog.Command("取消").Click += (_,_) => dialog.Close();
        dialog.Command("确定",true).Click += (_,_) => dialog.DialogResult = true;
        _dialog = true;
        try { if (dialog.ShowDialog() == true) s.HiddenOnBoard = hidden; }
        finally { _dialog = false; }
    }

    private void CancelSettings(object sender,RoutedEventArgs e) => LeavePreferences(false);
    private void SaveSettings(object sender,RoutedEventArgs e) => LeavePreferences(true);

    private void LeavePreferences(bool save)
    {
        bool entriesChanged = false;
        if (save && _draft != null)
        {
            if (_draft.ShowHud && !_draft.Cards.Any(c => c.Enabled))
            {
                KeyFeedback.Text = "至少保留一张卡片。如需隐藏，请关闭右上角的开关。";
                return;
            }
            if (!int.TryParse(PortBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port)
                || port is < 1 or > 65535)
            {
                KeyFeedback.Text = "Magpie 本机端口须为 1 至 65535 的整数。";
                PortBox.Focus();
                return;
            }
            if (!SetKeys(WorkKey.Text, PanelKey.Text, MoveKey.Text, false, out var error))
            {
                KeyFeedback.Text = error;
                return;
            }
            _draft.MagpiePort = port;
            _draft.LauncherKey = WorkKey.Text;
            _draft.HudKey = PanelKey.Text;
            _draft.HudMoveKey = MoveKey.Text;
            _draft.Layout = Board.Snapshot();
            entriesChanged = !_draft.HiddenOnBoard.SetEquals(_settings.HiddenOnBoard);
            _settings = _draft;
            Warn(null);
            Persist();
        }
        if (!save) SyncExtraCards(_settings);
        Board.Apply(_settings.Layout);
        _draft = null;
        if (entriesChanged) BuildEntries(); else if (IsVisible) ListResults(true);
        ApplyPanel(_settings);
        if (IsVisible) { ResizeView(animateBounds: true); Keyboard.Focus(Query); }
    }
}
