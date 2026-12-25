using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace WorkStation;

public partial class MainWindow : Window
{
    private readonly Metrics _metrics = new();
    private readonly Overlay _overlay = new();
    private readonly Forms.NotifyIcon _tray = new();
    private string? _startupWarning;
    private readonly DispatcherTimer _graphTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Settings _settings;
    private WorkbenchAnchor? _anchor = Settings.LoadPosition();
    private Size? _anchorWorkArea;
    private HotkeyWindow? _source;
    private IntPtr _previous;
    private bool _expanded, _dialog, _closing, _composing;
    private readonly bool _manageRendering = RenderOptions.ProcessRenderMode == RenderMode.Default;
    private readonly DispatcherTimer _idleRelease = new(DispatcherPriority.ApplicationIdle)
        { Interval = TimeSpan.FromSeconds(2) };
    private long _nextCollection, _heapThreshold = 10 * 1024 * 1024;
    private bool InSettings => _draft != null;
    private bool Exiting => Popup?.Exiting == true;
    private bool Searching => !string.IsNullOrWhiteSpace(Query.Text);
    private bool ChartsVisible => IsVisible && !InSettings && _expanded && !Searching;

    public MainWindow()
    {
        _settings = Settings.Load(out var warning);
        _startupWarning = warning;
        Closing += OnClosing;
        PreviewMouseLeftButtonDown += DragBackground;
        _metrics.Changed += UpdateReadings;
        _idleRelease.Tick += ReleaseIdleResources;
    }

    // Keep the tray and overlay independent of WPF's search box, board and settings tree.
    private void EnsureWorkbench()
    {
        if (Board != null) return;
        InitializeComponent();
        SyncExtraCards(_settings);
        Board!.Apply(_settings.Layout);
        Board.Changed += BoardChanged;
        _graphTimer.Tick += (_, _) => AppendGraphs();
        TextCompositionManager.AddPreviewTextInputStartHandler(Query, (_, _) => _composing = true);
        TextCompositionManager.AddPreviewTextInputHandler(Query, (_, _) => _composing = false);
        Query.LostKeyboardFocus += (_, _) => _composing = false;
        BuildEntries();
        UpdatePanelButton(_settings);
        if (_startupWarning != null) Warn(_startupWarning);
    }

    // Prepare the search template and text services without showing or activating the window.
    private void PrepareSearch()
    {
        if (_closing || Board != null || !(_settings.PreloadSearch ?? _overlay.IsVisible)) return;
        EnsureWorkbench();
        new WindowInteropHelper(this).EnsureHandle();
        var root = (FrameworkElement)Content;
        var size = new Size(Width, Height);
        root.Measure(size);
        root.Arrange(new Rect(size));
    }

    internal void Start(bool background)
    {
        // Keep startup and the first search frame independent of GPU setup.
        if (_manageRendering) RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        _source = new HotkeyWindow(HotkeyPressed);
        _tray.MouseDown += (_,e) =>
        {
            if (e.Button == Forms.MouseButtons.Right && _tray.ContextMenuStrip == null) CreateTrayMenu();
        };
        _tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!)
            ?? System.Drawing.SystemIcons.Application;
        _tray.Text = "WorkStation";
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) Present();
        };
        _tray.Visible = true;
        SystemEvents.DisplaySettingsChanged += MonitorChanged;
        if (!SetKeys(_settings.LauncherKey, _settings.HudKey, _settings.HudMoveKey, true, out string? error)) Warn(error);
        ApplyPanel(_settings);
        if (!background) Present();
    }

    private void CreateTrayMenu()
    {
        var menu = new TrayMenu();
        var open = menu.Command("打开工作台", "\uE8A9", (_, _) => Present());
        var resetWorkbench = menu.Command("重置工作台位置", "\uE81D", (_, _) => ResetWorkbenchPosition());
        var panel = menu.Command("显示参数台", "\uE9F9", TogglePanel);
        var move = menu.Command("移动参数台", "\uE7C2", (_, _) => ToggleHudHandles());
        var resetHud = menu.Command("重置参数台位置", "\uE81D", (_, _) => DockHud("TopRight"));
        menu.Command("卡片与热键", "\uE713", (_, _) => { Present(); OpenPreferences(); });
        menu.Items.Add(new Forms.ToolStripSeparator());
        var exit = menu.Command("退出 WorkStation", "\uE7E8", (_, _) =>
        {
            if (!_dialog) { _closing = true; Close(); }
        });
        menu.Opening += (_, _) =>
        {
            panel.Text = _overlay.IsVisible ? "隐藏参数台" : "显示参数台";
            move.Enabled = _overlay.IsVisible;
            resetWorkbench.Enabled = resetHud.Enabled = !_dialog;
            exit.Enabled = !_dialog;
            open.ShortcutKeyDisplayString = _keys.GetValueOrDefault(_workId, "");
            panel.ShortcutKeyDisplayString = _keys.GetValueOrDefault(_panelId, "");
            move.ShortcutKeyDisplayString = _keys.GetValueOrDefault(_moveId, "");
        };
        _tray.ContextMenuStrip = menu;
    }

    private void ResetWorkbenchPosition()
    {
        if (_closing || _dialog) return;
        _anchor = null;
        _anchorWorkArea = null;
        bool wasVisible = IsVisible;
        Present();
        // Present already positions a hidden window before its entrance animation.
        if (wasVisible) ResizeView();
        if (!Settings.SavePosition(null)) Warn("已居中，但未能清除保存的位置，重启后可能恢复原位置。");
    }

    private void MonitorChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() =>
    {
        if (_closing) return;
        _anchorWorkArea = null;
        _overlay.Reposition();
        UpdateMonitorLabel();
        if (IsVisible) ResizeView();
    });

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_closing) { e.Cancel = true; Dismiss(); return; }
        SystemEvents.DisplaySettingsChanged -= MonitorChanged;
        EndTransition();
        Popup?.Stop();
        _idleRelease.Stop();
        _graphTimer.Stop();
        _metrics.Dispose();
        foreach (int id in _keys.Keys) Native.Unregister(_source!.Handle, id);
        _source?.DestroyHandle();
        _overlay.Close();
        _tray.Visible = false;
        _tray.ContextMenuStrip?.Dispose();
        _tray.Icon?.Dispose();
        _tray.Dispose();
        Dispatcher.BeginInvoke(() => Application.Current.Shutdown());
    }

    internal void Present()
    {
        if (_closing) return;
        if (_dialog) { Native.RecallDialog(this); return; }
        _idleRelease.Stop();
        if (!IsActive) _previous = Native.Foreground();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible)
        {
            EnsureWorkbench();
            new WindowInteropHelper(this).EnsureHandle();
            ResizeView();
            Popup.Start(this, exiting: false, PrepareRenderer);
            Show();
        }
        else if (Exiting) Popup.Start(this, exiting: false, PrepareRenderer);
        Activate();
        if (!InSettings && !Board!.Editing) Keyboard.Focus(Query);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Native.ApplyAcrylic(this);
    }

    private void Dismiss(bool restore = true)
    {
        if (_dialog || Board == null || !IsVisible) return;
        // Launching a project must release the window and focus immediately.
        if (restore && IsActive && Motion.Enabled && WindowState != WindowState.Minimized)
        {
            if (Exiting) return;
            EndTransition(finishResize: true);
            if (Popup.Start(this, exiting: true, () => HideWorkbench(IsActive))) return;
        }
        HideWorkbench(restore && IsActive);
    }

    private void HideWorkbench(bool restore)
    {
        EndTransition();
        Hide();
        Popup.Stop();
        Motion.Reset(Home);
        Motion.Reset(Preferences);
        Motion.Reset(Quick);
        Motion.Reset(Hits);
        Motion.Reset(Dashboard);
        FocusManager.SetFocusedElement(this, null);
        _expanded = false;
        if (InSettings) LeavePreferences(false);
        if (Board.Editing) FinishLayout(false);
        if (Query.Text.Length != 0 || Query.CanUndo || Query.CanRedo)
        {
            Query.IsUndoEnabled = false;
            Query.Clear();
            Query.IsUndoEnabled = true;
        }
        ListResults(false);
        if (_all.Count > 24)
        {
            Projects.Children.Clear();
            Actions.Children.Clear();
            _all.Clear();
        }
        Warn(null);
        ResizeView(parking: true);
        UpdateSubscriptions();
        if (restore) Native.Restore(_previous);
        _idleRelease.Start();
    }

    private void SetRendering(RenderMode mode)
    {
        if (!_manageRendering || RenderOptions.ProcessRenderMode == mode) return;
        RenderOptions.ProcessRenderMode = mode;
        if (HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.CompositionTarget is { } surface)
            surface.RenderMode = mode;
    }

    private void ReleaseIdleResources(object? sender, EventArgs e)
    {
        _idleRelease.Stop();
        if (IsVisible || _closing || _dialog) return;
        SetRendering(RenderMode.SoftwareOnly);

        // A large settings/search session can leave unused heap segments committed
        // while the tiny HUD allocates too little to trigger another collection.
        if (_launching || Environment.TickCount64 < _nextCollection || GC.GetTotalMemory(false) < _heapThreshold) return;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        _heapThreshold = GC.GetTotalMemory(false) + 8 * 1024 * 1024;
        _nextCollection = Environment.TickCount64 + 60_000;
    }

    private void DismissClick(object sender, RoutedEventArgs e) => Dismiss();
    private void ExpandClick(object sender, RoutedEventArgs e) => Expand();

    // Preview runs before a ScrollViewer can take focus on a blank part of a page.
    internal static void DragBackground(object sender, MouseButtonEventArgs e)
    {
        if (Mouse.Captured != null || e.LeftButton != MouseButtonState.Pressed ||
            sender is not Window window || !IsDragSurface(window, e.OriginalSource as DependencyObject)) return;
        e.Handled = true;
        if (window is not MainWindow main) { window.DragMove(); return; }
        if (main.Exiting) return;
        main.Popup.Stop();
        main.EndTransition(finishResize: true);
        var before = Native.CaptureWorkbench(main);
        main.DragMove();
        main.RememberMove(before);
    }

    private void RememberMove(WorkbenchAnchor? before)
    {
        // DragMove also returns on a simple click. Never remember a temporary edge adjustment.
        if (!IsVisible || WindowState != WindowState.Normal || Exiting || _closing || before == null ||
            Native.CaptureWorkbench(this) is not { } after || after == before || after == _anchor) return;
        _anchor = after;
        _anchorWorkArea = null;
        if (!Settings.SavePosition(after)) Warn("工作台位置未能保存，当前会话仍会记住。");
    }

    private static bool IsDragSurface(Window window, DependencyObject? hit)
    {
        // A button may be hit on a glyph, a nested label or an inline Run.
        while (hit != window)
        {
            if (hit is null or ButtonBase or TextBoxBase or RangeBase or Thumb or Selector or Hyperlink) return false;
            hit = hit is ContentElement content
                ? ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent
                : VisualTreeHelper.GetParent(hit);
            // Layout covers own the tiles and their resize grips, not the gaps.
            if (hit is LayoutBoard { Editing: true }) return false;
        }
        return true;
    }

    private void Expand()
    {
        if (Board.Editing) return;
        _expanded = !_expanded;
        ListResults(true);
        ResizeView(animateBounds: true);
        Keyboard.Focus(Query);
    }

    private void ResizeView(bool queryChange = false, bool parking = false, bool animateBounds = false)
    {
        if (Exiting) return;
        Popup.Stop();
        bool visibleBoard = _expanded && !Searching;
        FrameworkElement next = InSettings ? Preferences : Searching ? Hits : visibleBoard ? Dashboard : Quick;
        bool boardChanged = (_page == Dashboard) != (next == Dashboard);
        ModeGlyph.Text = _expanded ? "\uE73F" : "\uE740";
        LayoutButton.Visibility = ShowWhen(visibleBoard);
        FilesButton.Visibility = ShowWhen(visibleBoard && !Board.Editing);
        Foot.Visibility = ShowWhen(_expanded || Searching);
        double notice = Notice.Visibility == Visibility.Visible ? 30 : 0;
        double width = InSettings ? 890 : _expanded ? 852 : 668;
        double height = InSettings ? 688 : notice + (visibleBoard ? Math.Max(484, Math.Min(738, 142 + Board.GridHeight)) :
            Searching ? 134 + Math.Clamp(_buttons.Count, 1, 6) * 52 : 134);
        var area = _anchor is { } saved ? _anchorWorkArea ??= Native.WorkSize(saved.MonitorId) : SystemParameters.WorkArea.Size;
        width = Math.Min(width, area.Width - 14);
        height = Math.Min(height, area.Height - 14);
        bool resized = Width != width || Height != height;
        bool place = !parking && (!queryChange || resized);
        var path = place && (_anchor != null || (animateBounds && IsVisible && Motion.Enabled))
            ? Native.PlanResize(this, width, height, _anchor) : null;
        bool moving = TransitionTo(next, width, height, animateBounds ? path : null, queryChange);
        if (!moving && path != null) path.Value.Move(1);
        else if (!moving && resized) { Width = width; Height = height; }
        if (parking) return;
        if (place && _anchor == null && !moving) Native.Position(this, "Center", 0, true, keepOrigin: queryChange);
        if (IsVisible && (!queryChange || boardChanged)) UpdateSubscriptions();
        PrepareRenderer();
    }

    private void PrepareRenderer()
    {
        // Switching during a fade stalls that fade. Use the idle gap between
        // the compact entrance and F2, then keep the device until idle release.
        bool Ready() => _manageRendering && IsVisible && !_closing && !Popup.Animating && !_changing &&
            RenderOptions.ProcessRenderMode != RenderMode.Default && (InSettings || ChartsVisible ||
            (_page == Quick && Motion.Enabled));
        if (Ready()) Dispatcher.InvokeAsync(() =>
        {
            if (Ready()) SetRendering(RenderMode.Default);
        }, DispatcherPriority.ApplicationIdle);
    }

    private static Visibility ShowWhen(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void Warn(string? text)
    {
        if (Notice == null) { _startupWarning = text; return; }
        Notice.Text = text ?? "";
        Notice.Visibility = ShowWhen(!string.IsNullOrEmpty(text));
        if (IsVisible && !InSettings) ResizeView();
    }

    private void Persist()
    {
        if (!_settings.Save()) Warn(_settings.ReadOnly ? "配置来自更高版本，当前只读，修改不会写回。" :
            "配置未能保存，当前修改仅在本次运行中有效。");
    }

    private void AppendGraphs()
    {
        if (Board.IsShown(2)) RamGraph.Append(_metrics.RamPercent);
        if (Board.IsShown(3)) NetGraph.Append(_metrics.DownMBs, _metrics.UpMBs);
        if (Board.IsShown(7)) CpuGraph.Append(_metrics.CpuPercent);
    }

    private void UpdateSubscriptions()
    {
        if (_closing) return;
        var s = _draft ?? _settings;
        bool shown = _overlay.IsVisible;
        bool board = ChartsVisible;
        bool displayed = board || InSettings && IsVisible;
        int mask = 0;
        var groups = new List<string>();
        var adapters = new List<string>();
        foreach (var card in s.Cards)
        {
            if (!(shown && card.Enabled || displayed && Board.IsShown(BoardIndex(card))) || card.Index < 0) continue;
            mask |= 1 << card.Index;
            if (card.Kind == "Proxy") groups.Add(card.Group);
            if (card.Kind == "Network") adapters.Add(card.Adapter(s));
        }
        bool Needs(int index) => (mask & (1 << index)) != 0;
        _metrics.Proxy.Watch(groups);
        _metrics.Watch(Needs(2), Needs(3), Needs(5) || Needs(6), Needs(7), s.AdapterId, s.MagpiePort, adapters);
        bool graph = board && (Board.IsShown(2) || Board.IsShown(3) || Board.IsShown(7));
        if (graph && !_graphTimer.IsEnabled) AppendGraphs();
        _graphTimer.IsEnabled = graph;
        UpdateReadings();
    }

    private void UpdateReadings()
    {
        _overlay.Refresh(_metrics);
        if (InSettings && _draft != null) UpdateCardDetails(_draft);
        if (ChartsVisible) UpdateDashboard();
    }

    private void BoardChanged()
    {
        BackStep.IsEnabled = Board.CanUndo;
        ForwardStep.IsEnabled = Board.CanRedo;
        if (!IsVisible || InSettings || _dialog) return;
        if (Board.Editing)
        {
            UpdateSubscriptions();
            return;
        }
        ListResults(false);
        ResizeView();
    }

    private void LayoutCardsClick(object sender, RoutedEventArgs e)
    {
        var menu = Options((Button)sender);
        List<string> labels = ["常用项目", "快捷操作", "内存", "网速", "Clash Party", "API 余额", "订阅额度", "CPU"];
        labels.AddRange(_settings.Cards.Where(c => c.Extra).OrderBy(c => c.Id,StringComparer.Ordinal).Select(c => "附加 · " + CardName(c)));
        for (int i = 0; i < labels.Count; i++)
        {
            int index = i;
            Option(menu, labels[i], Board.IsShown(i), () =>
            {
                bool ok = Board.SetShown(index,!Board.IsShown(index));
                FooterText.Text = ok ? "拖动模块调整位置，拖右下角缩放" : "至少保留一个模块，并留出足够空间。";
                if (ok && Board.IsShown(index))
                    Dispatcher.InvokeAsync(() => ((FrameworkElement)Board.Children[index]).BringIntoView(),
                        DispatcherPriority.Loaded);
            });
        }
        menu.IsOpen = true;
    }

    private void BackStepClick(object sender, RoutedEventArgs e) => Board.Undo();
    private void ForwardStepClick(object sender, RoutedEventArgs e) => Board.Redo();

    private void LayoutClick(object sender, RoutedEventArgs e)
    {
        if (Board.Editing) { FinishLayout(true); return; }
        Board.Editing = true;
        Projects.IsEnabled = Actions.IsEnabled = Query.IsEnabled = false;
        LayoutButton.Content = "完成";
        FilesButton.Visibility = Visibility.Collapsed;
        LayoutTools.Visibility = Visibility.Visible;
        BoardChanged();
        FooterText.Text = "拖动模块调整位置，拖右下角缩放";
    }

    private void FinishLayout(bool save)
    {
        Board.Editing = false;
        Projects.IsEnabled = Actions.IsEnabled = Query.IsEnabled = true;
        if (save) { _settings.Layout = Board.Snapshot(); Persist(); }
        else Board.Apply(_settings.Layout);
        LayoutTools.Visibility = Visibility.Collapsed;
        if (save) Board.Apply(_settings.Layout);
        if (IsVisible) { ListResults(false); ResizeView(); }
        LayoutButton.Content = "编辑布局";
        FooterText.Text = "Enter  打开      Ctrl+K  更多操作      Esc  收起";
        if (IsVisible) Keyboard.Focus(Query);
    }

    private void UndoLayoutClick(object sender, RoutedEventArgs e) => FinishLayout(false);
    private void ResetLayoutClick(object sender, RoutedEventArgs e) => Board.Reset();

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (Exiting) { e.Handled = true; return; }
        if (_composing || e.Key == Key.ImeProcessed || _dialog) return;
        if (e.Key == Key.Escape)
        {
            if (InSettings) LeavePreferences(false);
            else if (Board.Editing) FinishLayout(false);
            else if (Searching) Query.Clear();
            else Dismiss();
        }
        else if (Board.Editing && Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Z or Key.Y)
        {
            if (e.Key == Key.Z) Board.Undo(); else Board.Redo();
        }
        else if (InSettings || Board.Editing) return;
        else if (e.Key == Key.F2) Expand();
        else if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control && _buttons.Count > 0)
        {
            var entry = (Shortcut)_buttons[_index].Tag;
            if (entry.Kind == "Project") ProjectOptions(entry); else Edit(entry,entry.Kind);
        }
        else if (!Query.IsKeyboardFocused || _buttons.Count == 0) return;
        else if (e.Key is Key.Down or Key.Up)
            SelectButton((_index + (e.Key == Key.Down ? 1 : -1) + _buttons.Count) % _buttons.Count);
        else if (e.Key == Key.Return && !e.IsRepeat) Launch((Shortcut)_buttons[_index].Tag);
        else return;
        e.Handled = true;
    }
}
