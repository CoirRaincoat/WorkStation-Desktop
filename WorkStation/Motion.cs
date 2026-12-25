using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WorkStation;

// Keep layout, focus and hit testing independent of the short visual transitions.
public static class Motion
{
    internal static bool Enabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
    private static readonly CubicEase Ease = new() { EasingMode = EasingMode.EaseOut };

    internal static DoubleAnimation Tween(double from, double to, int ms) =>
        new(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Ease, FillBehavior = FillBehavior.Stop };

    internal static void Settle(UIElement view, double x, double y, int ms)
    {
        if (!Enabled || (x == 0 && y == 0))
        {
            view.RenderTransform = Transform.Identity;
            return;
        }
        var offset = new TranslateTransform();
        view.RenderTransform = offset;
        if (y != 0) offset.BeginAnimation(TranslateTransform.YProperty, Tween(y, 0, ms));
        if (x != 0) offset.BeginAnimation(TranslateTransform.XProperty, Tween(x, 0, ms));
    }

    internal static void Reset(UIElement view)
    {
        view.BeginAnimation(UIElement.OpacityProperty, null);
        view.RenderTransform = Transform.Identity;
    }

    // Triggers set the final value. On rapid reversal, start at the current on-screen value.
    public static readonly DependencyProperty FadeProperty = DependencyProperty.RegisterAttached(
        "Fade", typeof(double), typeof(Motion), new PropertyMetadata(1d, (sender, args) =>
        {
            var view = (UIElement)sender;
            double from = view.Opacity, to = (double)args.NewValue;
            view.Opacity = to;
            view.BeginAnimation(UIElement.OpacityProperty, view.IsVisible && Enabled && from != to
                ? Tween(from, to, to == 0 ? 82 : 55) : null);
        }));
    public static double GetFade(UIElement view) => (double)view.GetValue(FadeProperty);
    public static void SetFade(UIElement view, double value) => view.SetValue(FadeProperty, value);

    public static readonly DependencyProperty ShiftXProperty = DependencyProperty.RegisterAttached(
        "ShiftX", typeof(double), typeof(Motion), new PropertyMetadata(0d, (sender, args) =>
        {
            var view = (UIElement)sender;
            var offset = view.RenderTransform as TranslateTransform ?? new TranslateTransform();
            double from = offset.X, to = (double)args.NewValue;
            view.RenderTransform = offset;
            offset.X = to;
            offset.BeginAnimation(TranslateTransform.XProperty, view.IsVisible && Enabled
                ? Tween(from, to, 92) : null);
        }));
    public static double GetShiftX(UIElement view) => (double)view.GetValue(ShiftXProperty);
    public static void SetShiftX(UIElement view, double value) => view.SetValue(ShiftXProperty, value);
}
