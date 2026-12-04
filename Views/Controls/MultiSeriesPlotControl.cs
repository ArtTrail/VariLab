using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using System;
using System.Collections.Generic;
using System.Linq;
using VariLab.Models;

namespace VariLab.Views.Controls;

/// <summary>
/// Several labeled, colored lines on one set of axes, with a legend — e.g. the pulsation light
/// curve in each Blazhko-phase group. Hand-drawn like ScatterPlotControl (no charting library).
/// LightTheme draws it white (matplotlib-style) for PNG export; the default matches the app's
/// dark Nord plots.
/// </summary>
public class MultiSeriesPlotControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<PlotSeries>?> SeriesProperty =
        AvaloniaProperty.Register<MultiSeriesPlotControl, IReadOnlyList<PlotSeries>?>(nameof(Series));
    public static readonly StyledProperty<string> TitleProperty =
        AvaloniaProperty.Register<MultiSeriesPlotControl, string>(nameof(Title), "");
    public static readonly StyledProperty<string> XLabelProperty =
        AvaloniaProperty.Register<MultiSeriesPlotControl, string>(nameof(XLabel), "");
    public static readonly StyledProperty<string> YLabelProperty =
        AvaloniaProperty.Register<MultiSeriesPlotControl, string>(nameof(YLabel), "");
    public static readonly StyledProperty<bool> InvertYProperty =
        AvaloniaProperty.Register<MultiSeriesPlotControl, bool>(nameof(InvertY));
    public static readonly StyledProperty<bool> LightThemeProperty =
        AvaloniaProperty.Register<MultiSeriesPlotControl, bool>(nameof(LightTheme));

    public IReadOnlyList<PlotSeries>? Series { get => GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }
    public string Title  { get => GetValue(TitleProperty);  set => SetValue(TitleProperty, value); }
    public string XLabel { get => GetValue(XLabelProperty); set => SetValue(XLabelProperty, value); }
    public string YLabel { get => GetValue(YLabelProperty); set => SetValue(YLabelProperty, value); }
    public bool InvertY    { get => GetValue(InvertYProperty);    set => SetValue(InvertYProperty, value); }
    public bool LightTheme { get => GetValue(LightThemeProperty); set => SetValue(LightThemeProperty, value); }

    static MultiSeriesPlotControl()
    {
        AffectsRender<MultiSeriesPlotControl>(SeriesProperty, TitleProperty, XLabelProperty, YLabelProperty, InvertYProperty, LightThemeProperty);
    }

    public MultiSeriesPlotControl() { ClipToBounds = true; }

    /// <summary>Distinct colors for up to 8 series (Nord-friendly on dark, readable on white).</summary>
    public static readonly string[] Palette =
        ["#5e81ac", "#88c0d0", "#a3be8c", "#ebcb8b", "#d08770", "#bf616a", "#b48ead", "#8fbcbb"];

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 40 || h < 40) return;
        IBrush bg    = LightTheme ? Brushes.White : new SolidColorBrush(Color.Parse("#2e3440"));
        IBrush label = LightTheme ? new SolidColorBrush(Color.Parse("#333333")) : new SolidColorBrush(Color.Parse("#8892a0"));
        IPen axis    = new Pen(LightTheme ? new SolidColorBrush(Color.Parse("#555555")) : new SolidColorBrush(Color.Parse("#4c566a")), 1.0);
        IPen grid    = new Pen(LightTheme ? new SolidColorBrush(Color.Parse("#d0d0d0")) : new SolidColorBrush(Color.FromArgb(40, 150, 170, 200)), 1.0, dashStyle: DashStyle.Dash);
        ctx.DrawRectangle(bg, null, new Rect(0, 0, w, h));

        var series = Series?.Where(s => s.Points is { Count: > 0 }).ToList();
        if (series is null || series.Count == 0)
        {
            var ft = Text("No data yet.", 14, label);
            ctx.DrawText(ft, new Point(w / 2 - ft.Width / 2, h / 2 - ft.Height / 2));
            return;
        }
        var all = series.SelectMany(s => s.Points).ToList();
        double xMin = all.Min(p => p.X), xMax = all.Max(p => p.X), yMin = all.Min(p => p.Y), yMax = all.Max(p => p.Y);
        if (xMax - xMin < 1e-12) { xMin -= 0.5; xMax += 0.5; }
        if (yMax - yMin < 1e-12) { yMin -= 0.5; yMax += 0.5; }
        double pad = (yMax - yMin) * 0.08; yMin -= pad; yMax += pad;

        bool hasTitle = !string.IsNullOrEmpty(Title);
        int yDec = Math.Clamp(3 - (int)Math.Floor(Math.Log10(Math.Max(1e-9, yMax - yMin))), 0, 4);
        double mL = 72, mR = 16, mB = 40, mT = hasTitle ? 34 : 14;
        double pw = w - mL - mR, ph = h - mT - mB;
        if (pw < 10 || ph < 10) return;
        double X(double x) => mL + (x - xMin) / (xMax - xMin) * pw;
        double Y(double y) => InvertY ? mT + (y - yMin) / (yMax - yMin) * ph : mT + ph - (y - yMin) / (yMax - yMin) * ph;

        if (hasTitle) { var t = Text(Title, 14, label); ctx.DrawText(t, new Point(mL + pw / 2 - t.Width / 2, 8)); }
        for (int i = 0; i <= 4; i++)
        {
            double gy = mT + ph * i / 4.0;
            ctx.DrawLine(grid, new Point(mL, gy), new Point(mL + pw, gy));
            double yv = InvertY ? yMin + (yMax - yMin) * i / 4.0 : yMax - (yMax - yMin) * i / 4.0;
            var ft = Text(yv.ToString("F" + yDec), 10, label);
            ctx.DrawText(ft, new Point(mL - ft.Width - 6, gy - ft.Height / 2));
            double gx = mL + pw * i / 4.0;
            var fx = Text((xMin + (xMax - xMin) * i / 4.0).ToString("0.###"), 10, label);
            ctx.DrawText(fx, new Point(gx - fx.Width / 2, mT + ph + 4));
        }
        ctx.DrawLine(axis, new Point(mL, mT), new Point(mL, mT + ph));
        ctx.DrawLine(axis, new Point(mL, mT + ph), new Point(mL + pw, mT + ph));
        if (!string.IsNullOrEmpty(XLabel)) { var xl = Text(XLabel, 12, label); ctx.DrawText(xl, new Point(mL + pw / 2 - xl.Width / 2, h - 16)); }
        if (!string.IsNullOrEmpty(YLabel))
        {
            var yl = Text(YLabel, 12, label);
            using (ctx.PushTransform(Matrix.CreateRotation(-Math.PI / 2) * Matrix.CreateTranslation(4, mT + ph / 2 + yl.Width / 2)))
                ctx.DrawText(yl, new Point(0, 0));
        }

        using (ctx.PushClip(new Rect(mL, mT, pw, ph)))
        {
            foreach (var s in series)
            {
                var pen = new Pen(new SolidColorBrush(Color.Parse(s.Color)), 2.0);
                var geom = new StreamGeometry();
                using (var g = geom.Open())
                {
                    bool first = true; double lastX = double.NaN;
                    foreach (var p in s.Points.OrderBy(p => p.X))
                    {
                        var pt = new Point(X(p.X), Y(p.Y));
                        // a gap in X larger than a fifth of the range starts a new segment
                        if (first || p.X - lastX > (xMax - xMin) / 5) { g.BeginFigure(pt, false); first = false; }
                        else g.LineTo(pt);
                        lastX = p.X;
                    }
                }
                ctx.DrawGeometry(null, pen, geom);
                if (s.Points.Count <= 40)   // sparse series: mark the points too
                    foreach (var p in s.Points) ctx.DrawEllipse(pen.Brush, null, new Point(X(p.X), Y(p.Y)), 3, 3);
            }
        }

        // legend, top-right inside the plot
        var items = series.Select(s => (s, ft: Text(s.Label, 11, label))).ToList();
        double lw = items.Max(i => i.ft.Width) + 34, lh = items.Count * 16 + 8;
        double lx = mL + pw - lw - 6, ly = mT + 6;
        ctx.DrawRectangle(LightTheme ? new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)) : new SolidColorBrush(Color.FromArgb(220, 46, 52, 64)), axis, new Rect(lx, ly, lw, lh), 3, 3);
        for (int i = 0; i < items.Count; i++)
        {
            double yy = ly + 6 + i * 16 + 6;
            ctx.DrawLine(new Pen(new SolidColorBrush(Color.Parse(items[i].s.Color)), 3.0), new Point(lx + 6, yy), new Point(lx + 24, yy));
            ctx.DrawText(items[i].ft, new Point(lx + 28, yy - items[i].ft.Height / 2));
        }
    }

    private static FormattedText Text(string s, double size, IBrush brush) =>
        new(s, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Arial"), size, brush);
}
