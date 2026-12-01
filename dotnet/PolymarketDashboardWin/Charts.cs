using System.Globalization;
using System.Drawing.Drawing2D;

namespace PolymarketDashboard;

/// <summary>GDI+ replacements for the three chart.js charts:
/// cumulative P&L line, category-exposure doughnut and portfolio history line.
/// Colors/margins mirror styles.css; no dependencies.</summary>
public sealed class LineChart : Control
{
    private double[] _values = Array.Empty<double>();
    private string[] _labels = Array.Empty<string>();
    private Color _lineColor = Theme.Red;
    private string _yPrefix = "$";
    private string _ySuffix = "";
    private int _yDecimals;
    private bool _beginAtZero;
    private double? _suggestedMin, _suggestedMax;

    public LineChart()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        BackColor = Theme.Bg2;
        ForeColor = Theme.Text2;
    }

    public void SetSeries(double[] values, string[] labels, string lineHex, string fillRgba,
        string yPrefix, string ySuffix, int yDecimals, bool beginAtZero,
        double? suggestedMin = null, double? suggestedMax = null, string? tooltipLabel = null)
    {
        _values = values;
        _labels = labels;
        _lineColor = Theme.FromHex(lineHex);
        _yPrefix = yPrefix;
        _ySuffix = ySuffix;
        _yDecimals = yDecimals;
        _beginAtZero = beginAtZero;
        _suggestedMin = suggestedMin;
        _suggestedMax = suggestedMax;
        Invalidate();
    }

    private static Color FillFromLine(Color line, byte alpha) => Color.FromArgb(alpha, line);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        // chart area: leave room for y labels (left 46px) and x labels (bottom 16px)
        var padL = 46; var padB = 16; var padT = 8; var padR = 8;
        var plot = new Rectangle(padL, padT, Math.Max(1, Width - padL - padR), Math.Max(1, Height - padT - padB));

        using var gridPen = new Pen(Color.FromArgb(120, Theme.Border), 1f);
        // tickFont is the shared Theme.MonoTiny — never dispose shared fonts
        var tickFont = Theme.MonoTiny;
        using var tickBrush = new SolidBrush(Theme.Text3);

        double min, max;
        if (_values.Length == 0) { min = 0; max = 1; }
        else { min = _values.Min(); max = _values.Max(); }
        if (_beginAtZero) min = Math.Min(0, min);
        if (_suggestedMin.HasValue) min = Math.Min(min, _suggestedMin.Value);
        if (_suggestedMax.HasValue) max = Math.Max(max, _suggestedMax.Value);
        if (Math.Abs(max - min) < 1e-9) { max = min + 1; }
        // nice-tick range padding like chart.js
        var range = max - min;
        min -= range * 0.08; max += range * 0.08;

        // grid: 4 horizontal lines + y labels
        for (var i = 0; i <= 4; i++)
        {
            var frac = i / 4.0;
            var y = (float)(plot.Bottom - frac * plot.Height);
            g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
            var val = min + frac * (max - min);
            var text = _yPrefix + val.ToString($"N{_yDecimals}", CultureInfo.CurrentCulture) + _ySuffix;
            var sz = g.MeasureString(text, tickFont);
            g.DrawString(text, tickFont, tickBrush, plot.Left - sz.Width - 2, y - sz.Height / 2);
        }

        if (_values.Length > 0)
        {
            float X(int idx) => _values.Length == 1
                ? plot.Left + plot.Width / 2f
                : plot.Left + idx * plot.Width / (float)(_values.Length - 1);
            float Y(double v) => plot.Bottom - (float)((v - min) / (max - min) * plot.Height);

            var pts = _values.Select((v, i) => new PointF(X(i), Y(v))).ToArray();
            var polygon = new PointF[] { new(pts[0].X, plot.Bottom) }
                .Concat(pts).Concat(new[] { new PointF(pts[^1].X, plot.Bottom) }).ToArray();
            using var fillPath = new GraphicsPath();
            fillPath.AddPolygon(polygon);
            using var fillBrush = new SolidBrush(FillFromLine(_lineColor, 22));
            g.FillPath(fillBrush, fillPath);

            using var linePen = new Pen(_lineColor, 2f);
            g.DrawLines(linePen, pts);

            var pointRadius = _values.Length < 30 ? 3 : 0;
            if (pointRadius > 0)
                foreach (var pt in pts)
                    g.FillEllipse(new SolidBrush(_lineColor), pt.X - pointRadius, pt.Y - pointRadius, pointRadius * 2, pointRadius * 2);

            // x labels: max 8 ticks
            var tickCount = Math.Min(8, _values.Length);
            using var labelBrush = new SolidBrush(Theme.Text3);
            for (var i = 0; i < tickCount; i++)
            {
                var idx = _values.Length == 1 ? 0 : (int)Math.Round(i * (_values.Length - 1) / (double)Math.Max(1, tickCount - 1));
                var text = _labels.Length > idx ? _labels[idx] : "";
                var sz = g.MeasureString(text, tickFont);
                var x = X(idx) - sz.Width / 2;
                x = Math.Max(plot.Left, Math.Min(x, plot.Right - sz.Width));
                g.DrawString(text, tickFont, labelBrush, x, plot.Bottom + 2);
            }
        }
        else
        {
            var empty = I18n.T("emptyWaiting");
            var f = Theme.UiSmall;
            var sz = g.MeasureString(empty, f);
            using var b = new SolidBrush(Theme.Text3);
            g.DrawString(empty, f, b, (Width - sz.Width) / 2, (Height - sz.Height) / 2);
        }
    }
}

public sealed class DonutChart : Control
{
    private (string Label, double Value, string ColorHex)[] _entries = Array.Empty<(string, double, string)>();

    public DonutChart()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        BackColor = Theme.Bg2;
    }

    public void SetEntries(List<(string, double, string)> entries)
    {
        _entries = entries.ToArray();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        var legendWidth = 150;
        var area = new Rectangle(Theme.PadS, Theme.PadS, Math.Max(1, Width - legendWidth - Theme.PadS * 2),
            Math.Max(1, Height - Theme.PadS * 2));
        var diameter = Math.Min(area.Width, area.Height);
        var donut = new Rectangle(area.Left + (area.Width - diameter) / 2, area.Top + (area.Height - diameter) / 2, diameter, diameter);

        if (_entries.Length == 0)
        {
            var f = Theme.UiSmall;
            using var b = new SolidBrush(Theme.Text3);
            var text = I18n.T("catEmpty");
            var sz = g.MeasureString(text, f);
            g.DrawString(text, f, b, (Width - sz.Width) / 2, (Height - sz.Height) / 2);
            return;
        }

        var total = _entries.Sum(x => x.Value);
        if (total <= 0) return;
        var borderPen = new Pen(Theme.Bg2, 2f);
        float start = -90f;
        using var path = new GraphicsPath();
        foreach (var (_, value, colorHex) in _entries)
        {
            var sweep = (float)(value / total * 360.0);
            var brush = new SolidBrush(Theme.FromHex(colorHex));
            path.StartFigure();
            path.AddPie(donut, start, sweep == 360f ? 359.9f : sweep);
            g.FillPath(brush, path);
            path.Reset();
            start += sweep;
        }
        // cutout 65%
        var cut = new Rectangle(donut.X + (int)(donut.Width * 0.325), donut.Y + (int)(donut.Height * 0.325),
            (int)(donut.Width * 0.35), (int)(donut.Height * 0.35));
        using (var cutBrush = new SolidBrush(Theme.Bg2)) g.FillEllipse(cutBrush, cut);

        // legend at right — shared font, do not dispose
        var nameFont = Theme.MonoTiny;
        using var nameBrush = new SolidBrush(Theme.Text2);
        using var valBrush = new SolidBrush(Theme.Text);
        var y = donut.Top + 4;
        foreach (var (label, value, colorHex) in _entries.Take(8))
        {
            if (y > donut.Bottom - 14) break;
            g.FillRectangle(new SolidBrush(Theme.FromHex(colorHex)), area.Right - legendWidth + 8, y + 3, 10, 10);
            g.DrawString($"{label}", nameFont, nameBrush, area.Right - legendWidth + 22, y);
            var vt = I18n.FmtUsd(value);
            var vsz = g.MeasureString(vt, nameFont);
            g.DrawString(vt, nameFont, valBrush, Width - vsz.Width - Theme.PadS, y);
            y += 16;
        }
    }
}
