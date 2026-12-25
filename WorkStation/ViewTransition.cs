using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace WorkStation;

public partial class MainWindow
{
    private FrameworkElement? _page, _outgoing, _incoming;
    private Native.ResizePath? _resize;
    private bool _changing;
    private TimeSpan? _lastFrame;
    private long _started;
    private double _duration, _fromTint, _toTint, _fromOpacity, _toOpacity;

    // The logical page changes immediately. Only its fading predecessor stays
    // visible, with pointer input disabled, until the transition finishes.
    private bool TransitionTo(FrameworkElement next, double width, double height, Native.ResizePath? path, bool queryChange)
    {
        // More keystrokes may resize the results, but must not replay the fade.
        if (queryChange && next == _page && _resize == null) return false;
        var previous = _page;
        bool switchPage = previous != null && next != previous;
        var outgoing = next == Preferences ? Home : previous;
        var incoming = previous == Preferences ? Home : next;
        bool reversing = incoming == _outgoing;
        double from = outgoing?.Opacity ?? 1;
        double to = reversing ? incoming.Opacity : 0;
        double tint = PageTint.Opacity;
        EndTransition();
        _page = next;
        _toTint = next == Preferences ? 1 : next == Dashboard ? .7 : next == Hits ? .35 : 0;
        bool animate = IsVisible && Motion.Enabled && !_closing;
        _resize = animate ? path : null;
        if (animate && switchPage)
        {
            _outgoing = outgoing!;
            _incoming = incoming;
            _outgoing.IsHitTestVisible = false;
            _outgoing.Opacity = _fromOpacity = from;
            _incoming.Opacity = _toOpacity = to;
            if (previous == Quick && next != Preferences) Foot.Opacity = to;
        }
        ShowLayers();
        if (_resize == null && _incoming == null)
        {
            PageTint.Opacity = _toTint;
            return false;
        }

        // Clip the full-size board while the frame grows. Otherwise a narrow
        // intermediate frame would trigger the single-column layout and reflow.
        if (_resize != null)
        {
            if (next == Dashboard || previous == Dashboard)
            {
                Dashboard.MinWidth = next == Dashboard ? Math.Max(0, width - 32) : Dashboard.ActualWidth;
                Dashboard.MinHeight = next == Dashboard ? Math.Max(0, height - 105) : Dashboard.ActualHeight;
            }
            if (next == Preferences || previous == Preferences)
            {
                Preferences.MinWidth = next == Preferences ? Math.Max(0, width - 44) : Preferences.ActualWidth;
                Preferences.MinHeight = next == Preferences ? Math.Max(0, height - 26) : Preferences.ActualHeight;
            }
        }
        PageTint.Opacity = _fromTint = tint;
        _duration = _resize == null ? 86 : next == Quick ? 110 : 132;
        if (reversing) _duration *= Math.Clamp(1 - to, .5, 1);
        _lastFrame = null;
        _changing = true;
        CompositionTarget.Rendering += TransitionFrame;
        return _resize != null;
    }

    private void ShowLayers()
    {
        Home.Visibility = ShowWhen(_page != Preferences || _outgoing == Home);
        Preferences.Visibility = ShowWhen(_page == Preferences || _outgoing == Preferences);
        if (_page != Preferences)
        {
            Quick.Visibility = ShowWhen(_page == Quick || _outgoing == Quick);
            Dashboard.Visibility = ShowWhen(_page == Dashboard || _outgoing == Dashboard);
            Hits.Visibility = ShowWhen(_page == Hits || _outgoing == Hits);
        }
        if (!InSettings && Preferences.Visibility == Visibility.Collapsed && CardRows.Children.Count > 0)
        {
            CardRows.Children.Clear();
            _cardDetails.Clear();
        }
        if (!Searching && Hits.Visibility == Visibility.Collapsed)
        {
            Matches.Children.Clear();
            _hits.Clear();
        }
    }

    private void TransitionFrame(object? sender, EventArgs e)
    {
        var time = ((RenderingEventArgs)e).RenderingTime;
        if (!_changing || time == _lastFrame) return;
        // WPF's predicted presentation time can jump after a costly first layout.
        // Use it only to deduplicate callbacks. Advance from the first actual frame.
        long now = Stopwatch.GetTimestamp();
        if (_lastFrame == null) _started = now;
        _lastFrame = time;
        double t = Stopwatch.GetElapsedTime(_started, now).TotalMilliseconds / _duration;
        static double Smooth(double x) => x * x * (3 - 2 * x);
        if (t >= 1 || !Motion.Enabled)
        {
            EndTransition(finishResize: true);
            PrepareRenderer();
            return;
        }
        // Start moving at once, then ease into the final size. Finish blending
        // before the largest frames so they don't need several translucent layers.
        if (_resize is { } path && t > 0) path.Move(1 - (1 - t) * (1 - t));
        double blend = _resize == null ? t : Math.Min(1, t / .72);
        PageTint.Opacity = _fromTint + (_toTint - _fromTint) * Smooth(blend);
        if (_incoming == null) return;
        _outgoing!.Opacity = _fromOpacity * (1 - Smooth(Math.Min(1, blend / .67)));
        _incoming.Opacity = _toOpacity + (1 - _toOpacity) * Smooth(Math.Max(0, (blend - .10) / .90));
        if (_outgoing == Quick) Foot.Opacity = _incoming.Opacity;
    }

    private void EndTransition(bool finishResize = false)
    {
        if (!_changing) return;
        CompositionTarget.Rendering -= TransitionFrame;
        _changing = false;
        if (finishResize) _resize?.Move(1);
        _resize = null;
        if (_outgoing != null)
        {
            _outgoing.Opacity = _incoming!.Opacity = 1;
            _outgoing.IsHitTestVisible = true;
            _outgoing = _incoming = null;
        }
        Dashboard.MinWidth = Dashboard.MinHeight = Preferences.MinWidth = Preferences.MinHeight = 0;
        Foot.Opacity = 1;
        PageTint.Opacity = _toTint;
        ShowLayers();
    }
}
