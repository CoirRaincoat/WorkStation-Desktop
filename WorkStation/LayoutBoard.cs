using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WorkStation;

public sealed class LayoutBoard : Canvas
{
    private const int Columns = 12, Rows = 32, Gap = 12, Pitch = 38, BaseCount = 8;
    // Projects, Actions, RAM, Network, Proxy, Balance, Codex, CPU, then extras in the caller's order.
    // Each visible slot holds [column, row, column span, row span].
    private static readonly int[][] Default = [[0, 0, 7, 5], [7, 0, 5, 5], [0, 5, 6, 4], [6, 5, 6, 4], [], [], [], []];
    private static int MinRows(int index) => index switch { 0 or 1 => 5, 2 or 3 or 7 => 4, _ => 3 };
    private readonly List<int[][]> _undo = [], _redo = [];
    private Dictionary<string, int> _extras = new(StringComparer.Ordinal);
    private int Count => _slots.Length;
    private int[][] _slots = Default;
    private int[][]? _narrow;
    private bool _editing, _resizing, _folded;
    private Point _start;
    private int _drag = -1;
    private TranslateTransform? _floating;
    private readonly int[] _preview = new int[4];

    internal event Action? Changed;
    internal bool CanUndo => _undo.Count != 0;
    internal bool CanRedo => _redo.Count != 0;
    internal double GridHeight => _slots.Max(s => s.Length == 0 ? 0 : s[1] + s[3]) * Pitch;
    internal bool IsShown(int index) => (uint)index < (uint)Count && _slots[index].Length != 0;
    internal int IndexOfExtra(string id) => _extras.GetValueOrDefault(id, -1);
    public int[][] Snapshot() => _slots.Select(s => (int[])s.Clone()).ToArray();

    // Remap slots before detaching views. A HUD reorder must not transfer one card's
    // place to another, even when both cards display the same kind of data.
    internal void SetExtras(IReadOnlyList<(string Id, FrameworkElement View)> extras)
    {
        if (Editing) throw new InvalidOperationException("请先完成布局编辑。");
        var indices = new Dictionary<string, int>(extras.Count, StringComparer.Ordinal);
        var next = new int[BaseCount + extras.Count][];
        Array.Copy(_slots, next, BaseCount);
        bool changed = Count != next.Length;
        for (int i = 0; i < extras.Count; i++)
        {
            var (id, view) = extras[i];
            int index = BaseCount + i, old = IndexOfExtra(id);
            indices.Add(id, index);
            next[index] = old < 0 ? [] : _slots[old];
            changed |= old != index || !ReferenceEquals(Children[index], view);
        }
        if (!changed) return;
        if (next.All(s => s.Length == 0)) next[0] = Default[0];
        if (Count > BaseCount) Children.RemoveRange(BaseCount, Count - BaseCount);
        foreach (var item in extras) Children.Add(item.View);
        _extras = indices;
        Replace(next, true);
    }

    private static bool HasShape(int[][] slots, int extraCount) =>
        extraCount >= 0 && extraCount <= Array.MaxLength - BaseCount &&
        (slots.Length is 4 or BaseCount || slots.Length - BaseCount == extraCount) &&
        slots.All(s => s is { Length: 0 or 4 });

    // Import previews must reject collisions, never silently shift the supplied rows.
    internal static bool IsValidLayout(int[][]? layout, int extraCount) =>
        layout != null && HasShape(layout, extraCount) && Resolve(layout, -1, false);

    private int[][] Padded(int[][] layout)
    {
        if (layout.Length == Count) return layout;
        var expanded = new int[Count][];
        Array.Copy(layout, expanded, layout.Length);
        Array.Fill(expanded, Array.Empty<int>(), layout.Length, Count - layout.Length);
        return expanded;
    }

    public void Apply(int[][]? slots)
    {
        if (slots != null && HasShape(slots, _extras.Count))
        {
            var copy = slots.Select(s => (int[])s.Clone()).ToArray();
            if (Resolve(copy, -1)) { Replace(Padded(copy)); return; }
        }
        Replace(Padded(Default));
    }

    private void Replace(int[][] next, bool force = false)
    {
        bool notify = force || CanUndo || CanRedo || !SameLayout(next);
        _undo.Clear();
        _redo.Clear();
        Update(next, notify);
    }

    private bool SameLayout(int[][] next) => _slots.Zip(next).All(pair => pair.First.SequenceEqual(pair.Second));

    private void Update(int[][] next, bool notify = true)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        _slots = next;
        _narrow = null;
        for (int i = 0; i < Children.Count; i++)
        {
            Children[i].ClipToBounds = true;
            Children[i].Visibility = IsShown(i % Count) ? Visibility.Visible : Visibility.Collapsed;
        }
        InvalidateMeasure();
        if (notify) Changed?.Invoke();
    }

    // History entries are immutable. Only edit a fresh snapshot.
    private void Commit(int[][] next)
    {
        if (SameLayout(next)) return;
        if (_undo.Count >= 32) _undo.RemoveAt(0);
        _undo.Add(_slots);
        _redo.Clear();
        Update(next);
    }

    internal void Reset() => Commit(Padded(Default));
    internal void Undo() => Transfer(_undo, _redo);
    internal void Redo() => Transfer(_redo, _undo);

    private void Transfer(List<int[][]> from, List<int[][]> to)
    {
        if (from.Count == 0) return;
        to.Add(_slots);
        var next = from[^1];
        from.RemoveAt(from.Count - 1);
        Update(next);
    }

    internal bool SetShown(int index, bool shown)
    {
        if ((uint)index >= (uint)Count) return false;
        if (IsShown(index) == shown) return true;
        var next = (int[][])_slots.Clone();
        if (!shown)
        {
            if (_slots.Count(s => s.Length > 0) == 1) return false;
            next[index] = [];
            if (Editing) Commit(next); else Replace(next);
            return true;
        }

        // Fill a gap without moving any visible tile. Prefer the original width.
        int h = MinRows(index), preferred = index < 4 ? Default[index][2] : 4;
        for (int y = 0; y <= Rows - h; y++)
        for (int w = preferred; w >= 4; w--)
        for (int x = 0; x <= Columns - w; x++)
        {
            if (_slots.Any(s => s.Length != 0 && Overlaps(s, x, y, w, h))) continue;
            next[index] = [x, y, w, h];
            if (Editing) Commit(next); else Replace(next);
            return true;
        }
        return false;
    }

    private static bool Overlaps(int[] s, int x, int y, int w, int h) =>
        s[0] < x + w && s[0] + s[2] > x && s[1] < y + h && s[1] + s[3] > y;

    private static IEnumerable<int> VisibleOrder(int[][] slots, int first = -1) =>
        Enumerable.Range(0, slots.Length).Where(i => slots[i].Length > 0)
            .OrderBy(i => i == first ? -1 : slots[i][1]).ThenBy(i => slots[i][0]);

    // Reserve the moved tile first. Push conflicts down in their original reading order.
    private static bool Resolve(int[][] slots, int moved, bool shift = true)
    {
        var used = new List<int[]>(BaseCount);
        foreach (int i in VisibleOrder(slots, moved))
        {
            var s = slots[i];
            if (s[2] is < 4 or > Columns || s[3] < MinRows(i) || s[3] > 12 ||
                s[0] < 0 || s[0] > Columns - s[2] || s[1] < 0 || s[1] > Rows - s[3]) return false;
            int previous;
            do
            {
                previous = s[1];
                foreach (var r in used)
                {
                    if (!Overlaps(r, s[0], s[1], s[2], s[3])) continue;
                    if (!shift) return false;
                    s[1] = r[1] + r[3];
                }
            } while (previous != s[1]);
            if (s[1] + s[3] > Rows) return false;
            used.Add(s);
        }
        return used.Count > 0;
    }

    // The narrow-screen projection is never saved or added to history.
    private int[][] DisplaySlots()
    {
        if (!_folded) return _slots;
        if (_narrow != null) return _narrow;
        int y = 0;
        var result = (int[][])_slots.Clone();
        foreach (int i in VisibleOrder(_slots))
        {
            int height = _slots[i][3];
            result[i] = [0, y, Columns, height];
            y += height;
        }
        return _narrow = result;
    }

    private Rect Bounds(int[][] display, int i, double width)
    {
        var s = _drag >= 0 && i == _drag + Count ? _preview : display[i % Count];
        if (s.Length == 0) return new Rect();
        double unit = (width + Gap) / Columns;
        return new Rect(unit * s[0], Pitch * s[1], Math.Max(0, unit * s[2] - Gap), Pitch * s[3] - Gap);
    }

    protected override Size MeasureOverride(Size available)
    {
        double width = double.IsFinite(available.Width) ? available.Width : ActualWidth;
        bool folded = width < 700;
        if (_folded != folded)
        {
            _folded = folded;
            if (IsMouseCaptured) ReleaseMouseCapture();
            if (Editing) UpdateHandles();
        }
        var display = DisplaySlots();
        double height = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            var bounds = Bounds(display, i, width);
            Children[i].Measure(bounds.Size);
            height = Math.Max(height, bounds.Bottom);
        }
        return new Size(0, height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var display = DisplaySlots();
        for (int i = 0; i < Children.Count; i++)
            Children[i].Arrange(Bounds(display, i, size.Width));
        return size;
    }

    public bool Editing
    {
        get => _editing;
        set
        {
            if (_editing == value) return;
            if (IsMouseCaptured) ReleaseMouseCapture();
            _editing = value;
            if (!value) Children.RemoveRange(Count, Count);
            for (int i = 0; i < Count; i++)
            {
                Children[i].IsEnabled = !value;
                if (!value) continue;
                var cover = new Border
                {
                    Visibility = Children[i].Visibility,
                    CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1.5),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(122, 162, 247)),
                    Background = new SolidColorBrush(Color.FromArgb(26, 100, 150, 250)), Tag = i,
                    Child = new TextBlock
                    {
                        Text = "◢", FontSize = 17, Foreground = Brushes.LightSkyBlue,
                        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                        Width = 24, Height = 24, Cursor = Cursors.SizeNWSE, TextAlignment = TextAlignment.Center
                    }
                };
                cover.MouseLeftButtonDown += StartDrag;
                Children.Add(cover);
            }
            if (value) UpdateHandles();
        }
    }

    private void UpdateHandles()
    {
        for (int i = Count; i < Children.Count; i++)
        {
            var cover = (Border)Children[i];
            cover.Child.Visibility = _folded ? Visibility.Collapsed : Visibility.Visible;
            cover.Cursor = _folded ? Cursors.Arrow : Cursors.SizeAll;
            cover.ToolTip = _folded ? "当前窗口较窄，临时单列显示。加宽后可拖动和缩放。" : null;
        }
    }

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        if (_folded) return;
        var cover = (Border)sender;
        _start = e.GetPosition(this);
        _resizing = cover.Child.IsMouseOver;
        if (!CaptureMouse()) return;
        _drag = (int)cover.Tag;
        Array.Copy(_slots[_drag], _preview, 4);
        SetZIndex(cover, 2);
        if (!_resizing && Motion.Enabled)
        {
            SetZIndex(Children[_drag], 1);
            Children[_drag].RenderTransform = _floating = new TranslateTransform();
        }
        Cursor = _resizing ? Cursors.SizeNWSE : Cursors.SizeAll;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag < 0) return;
        var d = e.GetPosition(this) - _start;
        int dx = (int)Math.Round(d.X * Columns / (ActualWidth + Gap));
        int dy = (int)Math.Round(d.Y / Pitch);
        var s = _slots[_drag];
        // Follow the mouse between grid lines. Only the outline snaps to the proposed slot.
        if (_floating != null)
        {
            double unit = (ActualWidth + Gap) / Columns;
            _floating.X = Math.Clamp(d.X, -s[0] * unit, (Columns - s[0] - s[2]) * unit);
            _floating.Y = Math.Clamp(d.Y, -s[1] * Pitch, (Rows - s[1] - s[3]) * Pitch);
        }
        int offset = _resizing ? 2 : 0;
        int x = _resizing ? Math.Clamp(s[2] + dx, 4, Columns - s[0]) : Math.Clamp(s[0] + dx, 0, Columns - s[2]);
        int y = _resizing ? Math.Clamp(s[3] + dy, MinRows(_drag), Math.Min(12, Rows - s[1]))
                          : Math.Clamp(s[1] + dy, 0, Rows - s[3]);
        if (_preview[offset] == x && _preview[offset + 1] == y) return;
        bool remeasure = _resizing || _preview[1] != y;
        _preview[offset] = x;
        _preview[offset + 1] = y;
        if (remeasure) InvalidateMeasure(); else InvalidateArrange();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag < 0) return;
        if (!_preview.AsSpan().SequenceEqual(_slots[_drag]))
        {
            var next = Snapshot();
            Array.Copy(_preview, next[_drag], 4);
            if (Resolve(next, _drag))
            {
                // Commit changes the layout origin and releases capture synchronously.
                if (_floating != null)
                {
                    var old = _slots[_drag];
                    _floating.X -= (_preview[0] - old[0]) * (ActualWidth + Gap) / Columns;
                    _floating.Y -= (_preview[1] - old[1]) * Pitch;
                }
                Commit(next);
            }
        }
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_drag < 0) return;
        SetZIndex(Children[_drag + Count], 0);
        if (_floating != null)
        {
            var tile = Children[_drag];
            SetZIndex(tile, 0);
            if (IsVisible) Motion.Settle(tile, _floating.X, _floating.Y, 78);
            else tile.RenderTransform = Transform.Identity;
            _floating = null;
        }
        _drag = -1;
        Cursor = null;
        InvalidateMeasure();
    }
}
