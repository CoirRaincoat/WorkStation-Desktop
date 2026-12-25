using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WorkStation;

// The system backdrop belongs to the HWND. Zoom its bounds and scale the
// already arranged content to match, without reflowing the cards at each size.
public sealed class PopupHost : Decorator
{
    private Native.ResizePath? _path;
    private readonly ScaleTransform _scale = new();
    private Size _full;
    private Action? _completed;
    private TimeSpan? _lastFrame;
    private long _started;
    private double _from, _progress, _duration;
    internal bool Exiting { get; private set; }
    internal bool Animating => _path != null;

    internal bool Start(Window owner, bool exiting, Action completed)
    {
        if (!Motion.Enabled) { Stop(); return false; }
        if (_path == null)
        {
            if (Native.PlanPopup(owner) is not { } path) return false;
            var dpi = VisualTreeHelper.GetDpi(owner);
            _full = new Size(path.End.Width / dpi.DpiScaleX, path.End.Height / dpi.DpiScaleY);
            _path = path;
            Child.RenderTransform = _scale;
            InvalidateMeasure();
            if (exiting) _progress = 1;
            else Apply(0);
            CompositionTarget.Rendering += Tick;
        }
        // On a second hotkey press, reverse from the frame currently on screen.
        Exiting = exiting;
        IsHitTestVisible = !exiting;
        _completed = completed;
        _lastFrame = null;
        _from = _progress;
        _duration = exiting ? 70 * Math.Max(.45, _from) : 100 * Math.Max(.45, 1 - _from);
        return true;
    }

    private void Tick(object? sender, EventArgs e)
    {
        var time = ((RenderingEventArgs)e).RenderingTime;
        if (!Animating || time == _lastFrame) return;
        long now = Stopwatch.GetTimestamp();
        if (_lastFrame == null)
        {
            _started = now;
            _lastFrame = time;
            return;
        }
        _lastFrame = time;
        double t = Stopwatch.GetElapsedTime(_started, now).TotalMilliseconds / _duration;
        if (t >= 1 || !Motion.Enabled)
        {
            var finish = _completed;
            if (!Exiting) Stop();
            finish?.Invoke(); // On exit hide before restoring full size.
            return;
        }
        double remaining = 1 - t;
        Apply(Exiting ? _from * (1 - t * (.4 + .6 * t))
            : 1 - (1 - _from) * remaining * remaining * remaining);
    }

    private void Apply(double progress)
    {
        _progress = progress;
        Opacity = .28 + .72 * progress;
        _path?.Move(progress);
    }

    internal void Stop()
    {
        if (_path is not { } path) return;
        CompositionTarget.Rendering -= Tick;
        _path = null;
        _completed = null;
        Exiting = false;
        IsHitTestVisible = true;
        Opacity = 1;
        Child.RenderTransform = Transform.Identity;
        InvalidateMeasure();
        if (IsVisible) path.Move(1);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!Animating) return base.MeasureOverride(availableSize);
        Child.Measure(_full);
        return default;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (!Animating) return base.ArrangeOverride(arrangeSize);
        Child.Arrange(new Rect(_full));
        _scale.ScaleX = arrangeSize.Width / _full.Width;
        _scale.ScaleY = arrangeSize.Height / _full.Height;
        return arrangeSize;
    }
}
