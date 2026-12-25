using System;
using System.Windows;
using System.Windows.Media;

namespace WorkStation;

// Only record while a chart is visible. An empty history never produces a fictitious curve.
public sealed class Trend : FrameworkElement
{
    private readonly double[] _one = new double[120], _two = new double[120];
    private static readonly Pen Guide = new(new SolidColorBrush(Color.FromArgb(30,160,184,255)),1);
    private static readonly (Pen Stroke, Brush Fill) Upload = Ink(196,160,255), Download = Ink(113,221,255),
        Usage = Ink(131,180,255);
    static Trend() => Guide.Freeze();

    private static (Pen, Brush) Ink(byte r, byte g, byte b)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(r,g,b)),1.8);
        var fill = new LinearGradientBrush(Color.FromArgb(60,r,g,b),Color.FromArgb(0,r,g,b),90);
        pen.Freeze();
        fill.Freeze();
        return (pen,fill);
    }
    private int _count, _next;
    public bool Network { get; set; }

    public void Append(double a, double b = 0)
    {
        if (!double.IsFinite(a) || !double.IsFinite(b))
        {
            if (_count > 0) { _count = _next = 0; InvalidateVisual(); }
            return;
        }
        _one[_next] = a; _two[_next] = b;
        _next = (_next + 1) % _one.Length;
        _count = Math.Min(_count + 1, _one.Length);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth; var h = ActualHeight;
        if (w < 4 || h < 4) return;
        for (int i = 1; i <= 3; i++) dc.DrawLine(Guide,new(0,h*i/4),new(w,h*i/4));
        if (_count == 0) return;
        double max = Network ? 0.02 : 100;
        if (Network)
        {
            for (int i=0; i<_count; i++) max=Math.Max(max,Math.Max(_one[i],_two[i])*1.1);
            Draw(_two, Upload);
        }
        Draw(_one,Network ? Download : Usage);
        void Draw(double[] history, (Pen Stroke, Brush Fill) style)
        {
            double span = Math.Max(12, _count - 1);
            Point At(int i) => new(3+(w-6)*(1-(_count-1-i)/span),
                h-4-(h-8)*history[(_next-_count+i+history.Length)%history.Length]/max);
            var first = At(0); var last = At(_count-1);
            var path = new StreamGeometry();
            using (var g = path.Open())
            {
                g.BeginFigure(new Point(first.X, h),true,false);
                g.LineTo(first,false,false);
                for (int i=1; i<_count; i++) g.LineTo(At(i),true,true);
                g.LineTo(new Point(last.X,h),false,false);
            }
            path.Freeze();
            dc.DrawGeometry(style.Fill,style.Stroke,path);
            dc.DrawEllipse(style.Stroke.Brush,null,last,2.5,2.5);
        }
    }
}
