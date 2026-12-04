using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using System.Collections.Generic;
using System.IO;
using VariLab.Models;
using VariLab.Views.Controls;

namespace VariLab.Services;

/// <summary>
/// Renders <see cref="VariabilityChartControl"/> plots (matplotlib-style, matching
/// EXOTIC's Stellar_Variability.png) off-screen to PNG bytes/files, for use both
/// as a standalone file export and for embedding into the Excel report. Defaults to
/// the standard astronomical magnitude convention (Y axis inverted — brighter/lower
/// magnitude numbers plotted higher, fainter/larger numbers lower), matching the
/// live in-app Results tab charts (<c>ScatterPlotControl</c> with InvertY=true).
/// </summary>
public static class PlotExportService
{
    public static void ExportStellarVariabilityPng(
        string path,
        IReadOnlyList<PlotPoint> points,
        IReadOnlyList<double> yErrors,
        string title, string xLabel, string yLabel,
        int width = 1200, int height = 800,
        string subtitle = "",
        bool invertY = true,
        (double XMin, double XMax, double YMin, double YMax)? fixedRange = null)
    {
        var bytes = RenderPngBytes(points, yErrors, title, xLabel, yLabel, width: width, height: height, subtitle: subtitle, invertY: invertY, fixedRange: fixedRange);

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, bytes);
    }

    public static byte[] RenderPngBytes(
        IReadOnlyList<PlotPoint> points,
        IReadOnlyList<double>? yErrors,
        string title, string xLabel, string yLabel,
        bool drawLine = false, double? markerX = null,
        int width = 900, int height = 600,
        string subtitle = "",
        bool invertY = true,
        // Issue #45 — an explicit (already auto-scaled+padded, e.g. via
        // VariabilityChartControl.ComputeAutoRange) axis range, so two related plots (Aperture
        // vs. PSF Fit for the same target/night) can be rendered on matching axes. Null preserves
        // the original per-plot auto-scale.
        (double XMin, double XMax, double YMin, double YMax)? fixedRange = null,
        double? markerX2 = null)
    {
        var control = new VariabilityChartControl
        {
            Points   = points,
            YErrors  = yErrors,
            Title    = title,
            Subtitle = subtitle,
            XLabel   = xLabel,
            YLabel   = yLabel,
            DrawLine = drawLine,
            MarkerX  = markerX,
            MarkerX2 = markerX2,
            Width    = width,
            Height   = height,
            InvertY  = invertY,
        };
        if (fixedRange is { } r)
        {
            control.FixedXMin = r.XMin; control.FixedXMax = r.XMax;
            control.FixedYMin = r.YMin; control.FixedYMax = r.YMax;
        }

        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));

        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        bitmap.Render(control);

        using var ms = new MemoryStream();
        bitmap.Save(ms);
        return ms.ToArray();
    }

    // ── Issue #65: period-analysis figures (ported from period_analysis.py make_figures) ──────

    /// <summary>Three stacked periodogram panels (multi-harmonic AoV, PDM, multi-term
    /// Lomb-Scargle) vs period, each with a dashed marker at that method's peak period — the
    /// white matplotlib-style equivalent of the Python reference's <c>{target}_periodogram.png</c>.</summary>
    public static void ExportPeriodogramPng(
        string path,
        IReadOnlyList<PlotPoint> aov, double? aovMarker,
        IReadOnlyList<PlotPoint> pdm, double? pdmMarker,
        IReadOnlyList<PlotPoint> ls, double? lsMarker,
        string title, int width = 1000, int panelHeight = 300)
    {
        VariabilityChartControl Panel(IReadOnlyList<PlotPoint> pts, double? marker, string t, string yLabel, bool showX) =>
            new()
            {
                Points = pts, DrawLine = true, MarkerX = marker, InvertY = false,
                Title = t, YLabel = yLabel, XLabel = showX ? "Period (days)" : "",
                Width = width, Height = panelHeight,
            };

        var stack = new StackPanel { Orientation = Orientation.Vertical, Background = Brushes.White, Width = width, Height = panelHeight * 3 };
        stack.Children.Add(Panel(aov, aovMarker, title, "AoV θ (higher=better)", false));
        stack.Children.Add(Panel(pdm, pdmMarker, "", "PDM θ (lower=better)", false));
        stack.Children.Add(Panel(ls, lsMarker, "", "Lomb-Scargle power", true));
        RenderControlToFile(path, stack, width, panelHeight * 3);
    }

    /// <summary>Two side-by-side phase-folded panels — left: folded at the adopted period with the
    /// Fourier model overlaid; right: folded at 2×P as an alias check — the white equivalent of the
    /// Python reference's <c>{target}_folded.png</c>.</summary>
    public static void ExportFoldedPng(
        string path,
        IReadOnlyList<PlotPoint> folded, IReadOnlyList<PlotPoint>? model,
        IReadOnlyList<PlotPoint> alias, double period, string yLabel,
        string title, int panelWidth = 620, int height = 540)
    {
        var left = new VariabilityChartControl
        {
            Points = folded, OverlayPoints = model, InvertY = true,
            Title = title, XLabel = "Phase", YLabel = yLabel,
            Width = panelWidth, Height = height,
        };
        var right = new VariabilityChartControl
        {
            Points = alias, InvertY = true,
            Title = $"2×P = {2 * period:F6} d (alias check)", XLabel = "Phase", YLabel = yLabel,
            Width = panelWidth, Height = height,
        };
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.White, Width = panelWidth * 2, Height = height };
        stack.Children.Add(left);
        stack.Children.Add(right);
        RenderControlToFile(path, stack, panelWidth * 2, height);
    }

    /// <summary>A single white chart (line or points) written to PNG — for the Blazhko,
    /// multi-frequency and times-of-maximum plots in Save Results.</summary>
    public static void ExportChartPng(string path, IReadOnlyList<PlotPoint> points, string title, string xLabel, string yLabel,
        bool drawLine = true, bool invertY = false, double? markerX = null, IReadOnlyList<double>? yErrors = null,
        int width = 1000, int height = 520, double? markerX2 = null)
    {
        var bytes = RenderPngBytes(points, yErrors, title, xLabel, yLabel, drawLine: drawLine, markerX: markerX,
                                   width: width, height: height, invertY: invertY, markerX2: markerX2);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>Several labeled lines on one white chart (e.g. the light curve per Blazhko phase).</summary>
    public static void ExportMultiSeriesPng(string path, IReadOnlyList<PlotSeries> series, string title, string xLabel, string yLabel,
        bool invertY = true, int width = 1000, int height = 600)
    {
        var c = new MultiSeriesPlotControl
        {
            Series = series, Title = title, XLabel = xLabel, YLabel = yLabel, InvertY = invertY, LightTheme = true,
            Width = width, Height = height,
        };
        RenderControlToFile(path, c, width, height);
    }

    /// <summary>Lays out, renders, and writes any control (e.g. a multi-panel StackPanel of charts)
    /// to a PNG, using the same off-screen RenderTargetBitmap technique as the single-chart export.</summary>
    private static void RenderControlToFile(string path, Control control, int width, int height)
    {
        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));

        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        bitmap.Render(control);

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = File.Create(path);
        bitmap.Save(fs);
    }
}
