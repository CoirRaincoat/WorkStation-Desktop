using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace WorkStation;

public partial class MainWindow
{
    private void ToggleHudHandles()
    {
        if (_closing || !_overlay.IsVisible) return;
        try
        {
            _overlay.ToggleHandles(() =>
            {
                if (InSettings) RefreshHudPlacement();
                else Persist();
            });
        }
        catch (Win32Exception)
        {
            const string message = "未能显示拖动锚点，请重试或在设置里选择停靠角落。";
            if (InSettings) KeyFeedback.Text = message; else Warn(message);
        }
    }
}

// This temporary layer is a separate HWND. Never remove click-through from the HUD.
internal sealed class HudHandles : Window
{
    private readonly Canvas _canvas = new();
    private readonly DispatcherTimer _timeout = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly IntPtr _hud;
    private readonly Size _size;
    private IntPtr _handle;
    private Border? _pressed;
    private long _readyAt;
    private Point _grab;
    private System.Drawing.Point _last;
    private (Forms.Screen Screen, HudPlacement Position)? _destination;
    internal (Forms.Screen Screen, HudPlacement Position)? Placement { get; private set; }

    internal HudHandles(Overlay hud)
    {
        Title = "WorkStation · 拖动锚点";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        AllowsTransparency = Topmost = UseLayoutRounding = true;
        ShowActivated = ShowInTaskbar = Focusable = false;
        Background = Brushes.Transparent;
        Owner = hud;
        _hud = new WindowInteropHelper(hud).Handle;
        Width = hud.Width;
        Height = hud.Height;
        _size = new Size(Width, Height);
        Content = _canvas;
        _timeout.Tick += (_, _) => Close();
    }

    internal void Display()
    {
        _handle = new WindowInteropHelper(this).EnsureHandle();
        Native.SetHudStyle(this, clickThrough: false);
        Native.AlignHandles(_hud, _handle);
        Show();
        _timeout.Start();
    }

    internal void AddGrip(Border cell)
    {
        var start = cell.TranslatePoint(new Point(), Owner);
        var end = cell.TranslatePoint(new Point(cell.ActualWidth, cell.ActualHeight), Owner);
        if (end.Y <= start.Y || end.X <= start.X) return;
        var dots = new UniformGrid { Columns = 2, Rows = 3, Width = 12, Height = 16 };
        for (int i = 0; i < 6; i++)
            dots.Children.Add(new Ellipse { Width = 3, Height = 3, Fill = (Brush)FindResource("Cyan") });
        var grip = new Border
        {
            Width = 22, Height = 24, Cursor = Cursors.Hand,
            Background = (Brush)FindResource("Stroke"), BorderBrush = (Brush)FindResource("Blue"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Child = dots
        };
        var box = new Viewbox { Child = grip, Height = Math.Min(24, end.Y - start.Y) };
        Canvas.SetLeft(box, start.X + 6);
        Canvas.SetTop(box, (start.Y + end.Y - box.Height) / 2);
        grip.MouseLeftButtonDown += Press;
        _canvas.Children.Add(box);
    }

    private void Press(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_pressed != null) return;
        _timeout.Stop();
        _pressed = (Border)sender;
        _pressed.BorderBrush = (Brush)FindResource("Cyan");
        _grab = e.GetPosition(this);
        _last = Forms.Cursor.Position;
        _readyAt = Environment.TickCount64 + 300;
        CompositionTarget.Rendering += Track;
    }

    private void Track(object? sender, EventArgs e)
    {
        if (_pressed == null) return;
        bool down = Native.PrimaryDown;
        if ((down || _destination != null) && Environment.TickCount64 >= _readyAt)
        {
            if (_pressed.Cursor != Cursors.SizeAll)
            {
                _pressed.Background = new SolidColorBrush(Color.FromRgb(25, 90, 120));
                _pressed.Cursor = Cursors.SizeAll;
            }
            var cursor = Forms.Cursor.Position;
            if (cursor != _last)
            {
                var screen = _destination is { } last && last.Screen.Bounds.Contains(cursor)
                    ? last.Screen : Forms.Screen.FromPoint(cursor);
                var position = Native.MoveHud(_hud, _handle, _size, _grab, cursor, screen.WorkingArea);
                if (position == null) { Close(); return; }
                _destination = (screen, position.Value);
                _last = cursor;
            }
        }
        if (down) return;
        if (_destination != null)
        {
            Placement = _destination;
            Close();
            return;
        }
        // A click or a stationary hold leaves the handles available for another try.
        CompositionTarget.Rendering -= Track;
        _pressed.Cursor = Cursors.Hand;
        _pressed.Background = (Brush)FindResource("Stroke");
        _pressed.BorderBrush = (Brush)FindResource("Blue");
        _pressed = null;
        _timeout.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        CompositionTarget.Rendering -= Track;
        _timeout.Stop();
        base.OnClosed(e);
    }
}
