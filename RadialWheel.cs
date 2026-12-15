using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace FileExpImproved;

/// One slice of the action wheel. Keep = true means the wheel stays open after the slice runs (it opens a sub-page).
internal sealed record WheelSlice(string Label, Action Run, bool Keep = false);

/// GTA-style action wheel, drawn over the window. Slices run in order clockwise from the top.
/// The highlighted slice follows the pointer's direction from the hub, or the arrow keys.
internal sealed class RadialWheel : FrameworkElement
{
    public const double HubRadius = 64, OuterRadius = 190;

    WheelSlice[] _slices = Array.Empty<WheelSlice>();
    string _title = "";
    Point _center;
    int _hot = -1;

    public bool IsOpen => Visibility == Visibility.Visible;
    public int Hot => _hot;
    public WheelSlice HotSlice => _hot >= 0 && _hot < _slices.Length ? _slices[_hot] : null;

    public void Open(Point center, WheelSlice[] slices, string title)
    {
        _center = center;
        SetPage(slices, title);
        Visibility = Visibility.Visible;
    }

    public void SetPage(WheelSlice[] slices, string title)
    {
        _slices = slices;
        _title = title;
        _hot = -1;
        InvalidateVisual();
    }

    public void Close()
    {
        Visibility = Visibility.Collapsed;
        _slices = Array.Empty<WheelSlice>();
        _hot = -1;
    }

    /// Highlights the slice under the pointer. Returns its index, or -1 in the hub or outside the ring.
    public int Hover(Point p)
    {
        SetHot(IndexAt(p));
        return _hot;
    }

    /// Moves the highlight one slice clockwise (+1) or counter-clockwise (-1), wrapping around.
    public void Step(int delta)
    {
        int n = _slices.Length;
        if (n == 0) return;
        SetHot(_hot < 0 ? (delta > 0 ? 0 : n - 1) : ((_hot + delta) % n + n) % n);
    }

    void SetHot(int index)
    {
        if (index == _hot) return;
        _hot = index;
        InvalidateVisual();
    }

    public int IndexAt(Point p)
    {
        int n = _slices.Length;
        if (n == 0) return -1;
        var d = p - _center;
        if (d.Length < HubRadius || d.Length > OuterRadius + 8) return -1;
        // Angle measured clockwise from the top (0 degrees), so slice 0 is centred on the top.
        double deg = Math.Atan2(d.X, -d.Y) * 180 / Math.PI;
        if (deg < 0) deg += 360;
        double step = 360.0 / n;
        return (int)(((deg + step / 2) % 360) / step);
    }

    protected override void OnRender(DrawingContext dc)
    {
        int n = _slices.Length;
        if (n == 0) return;

        // A dark scrim and a solid disc keep the file list's text from showing through the labels.
        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)), null, new Rect(RenderSize));
        dc.DrawEllipse(Tint("PanelBg", 250), null, _center, OuterRadius + 8, OuterRadius + 8);

        double step = 360.0 / n;
        for (int i = 0; i < n; i++)
        {
            bool hot = i == _hot;
            var geometry = Sector(i * step - step / 2 + 1.2, i * step + step / 2 - 1.2);
            var fill = Tint(hot ? "SelectedBg" : "PanelBg", 255);
            var pen = hot ? new Pen(Tint("FocusFg", 255), 2) : new Pen(Tint("BorderFg", 255), 1);
            dc.DrawGeometry(fill, pen, geometry);
        }

        // Thin glowing ring and hub give the HUD look.
        dc.DrawEllipse(null, new Pen(Tint("FocusFg", 90), 6), _center, OuterRadius + 3, OuterRadius + 3);
        dc.DrawEllipse(Tint("PanelBg", 245), new Pen(Tint("FocusFg", 255), 1.5), _center, HubRadius - 4, HubRadius - 4);

        for (int i = 0; i < n; i++)
        {
            bool hot = i == _hot;
            var at = P((HubRadius + OuterRadius) / 2 + 4, i * step);
            var text = Text(_slices[i].Label, 13, hot, hot ? Tint("FocusFg", 255) : Tint("TextFg", 255));
            var origin = new Point(at.X - text.Width / 2, at.Y - text.Height / 2);
            if (hot) dc.DrawRoundedRectangle(Tint("FocusFg", 60), null, new Rect(origin.X - 10, origin.Y - 4, text.Width + 20, text.Height + 8), 9, 9);
            dc.DrawText(text, origin);
        }

        var hubText = Text(_title, 13, true, Tint("TextFg", 255));
        dc.DrawText(hubText, new Point(_center.X - hubText.Width / 2, _center.Y - hubText.Height / 2));
    }

    // Point at radius r, angle deg clockwise from the top.
    Point P(double r, double deg)
    {
        double rad = deg * Math.PI / 180;
        return new Point(_center.X + r * Math.Sin(rad), _center.Y - r * Math.Cos(rad));
    }

    Geometry Sector(double from, double to)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            bool large = to - from > 180;
            ctx.BeginFigure(P(HubRadius, from), true, true);
            ctx.LineTo(P(OuterRadius, from), true, false);
            ctx.ArcTo(P(OuterRadius, to), new Size(OuterRadius, OuterRadius), 0, large, SweepDirection.Clockwise, true, false);
            ctx.LineTo(P(HubRadius, to), true, false);
            ctx.ArcTo(P(HubRadius, from), new Size(HubRadius, HubRadius), 0, large, SweepDirection.Counterclockwise, true, false);
        }
        g.Freeze();
        return g;
    }

    // Colors come from the current theme, so the wheel changes with the rest of the window.
    SolidColorBrush Tint(string key, byte alpha)
    {
        var c = (TryFindResource(key) as SolidColorBrush)?.Color ?? Colors.Gray;
        return new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
    }

    FormattedText Text(string s, double size, bool bold, Brush brush) => new(
        s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal,
            bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
        size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
    {
        TextAlignment = TextAlignment.Left, // the box is the text's own width, so the callers can centre it exactly
        MaxTextWidth = 120,
    };
}
