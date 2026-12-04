using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.Linq;
using VariLab.ViewModels;

namespace VariLab.Views;

/// <summary>Aperture Preview window: draws the target and comp cut-outs with the aperture and sky
/// ring at true scale, a curve-of-growth (brightness profile) for the target, and orange marks for
/// cataloged neighbors that fall inside an aperture or (bright ones) an annulus.</summary>
public partial class AperturePreviewWindow : Window
{
    private static readonly IBrush ApBrush    = new SolidColorBrush(Color.Parse("#EBCB8B"));   // Nord yellow
    private static readonly IBrush RingBrush  = new SolidColorBrush(Color.Parse("#88C0D0"));   // Nord frost
    private static readonly IBrush WarnBrush  = new SolidColorBrush(Color.Parse("#D08770"));   // Nord orange
    private static readonly IBrush CardBrush  = new SolidColorBrush(Color.Parse("#4C566A"));
    private static readonly IBrush TextBrush  = new SolidColorBrush(Color.Parse("#D8DEE9"));
    private static readonly IBrush DimBrush   = new SolidColorBrush(Color.Parse("#81A1C1"));

    private AperturePreviewViewModel? _vm;
    private double _sky, _sigma = 1;
    private bool _statsReady;

    public AperturePreviewWindow()
    {
        InitializeComponent();
        CloseBtn.Click += (_, _) => Close();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null) _vm.Changed -= OnChanged;
            _vm = DataContext as AperturePreviewViewModel;
            if (_vm is not null) _vm.Changed += OnChanged;
        };
        Closed += (_, _) => { if (_vm is not null) { _vm.Changed -= OnChanged; _vm.Detach(); } };
    }

    public static void Show(Window owner, AperturePreviewViewModel vm)
    {
        var w = new AperturePreviewWindow { DataContext = vm };
        w.Show(owner);
    }

    private bool _redrawQueued;
    private void OnChanged()
    {
        if (_redrawQueued) return;
        _redrawQueued = true;
        Dispatcher.UIThread.Post(() => { _redrawQueued = false; Redraw(); }, DispatcherPriority.Background);
    }

    private void Redraw()
    {
        var r = _vm?.Reference;
        TargetPanel.Children.Clear();
        CompPanel.Children.Clear();
        if (_vm is null || r is null) return;
        if (!_statsReady) { (_sky, _sigma) = FrameSkyStats(r.Pixels); _statsReady = true; }
        var (ap, ri, ro) = _vm.RadiiPx();

        TargetPanel.Children.Add(BuildCard($"Target: {_vm.TargetName}", r.Target.X, r.Target.Y, 400, ap, ri, ro));
        TargetPanel.Children.Add(BuildProfile(r.Pixels, r.Target.X, r.Target.Y, ap, ri, ro));
        foreach (var (label, x, y) in r.Comps)
            CompPanel.Children.Add(BuildCard(label, x, y, 210, ap, ri, ro));
    }

    // ── one cut-out with its rings ───────────────────────────────────────────────────────
    private Control BuildCard(string title, double x, double y, double size, double ap, double ri, double ro)
    {
        var pix = _vm!.Reference!.Pixels;
        int h = pix.GetLength(0), w = pix.GetLength(1);
        int half = (int)Math.Ceiling(ro * 1.2 + 4);
        int x0 = (int)Math.Round(x) - half, y0 = (int)Math.Round(y) - half, n = 2 * half + 1;
        double scale = size / n;

        // asinh stretch from just below the sky to the star's peak: shows the star's wings and any
        // faint neighbor without saturating the core.
        double peak = _sky + 10 * _sigma;
        for (int yy = -3; yy <= 3; yy++)
            for (int xx = -3; xx <= 3; xx++)
            {
                int px = (int)Math.Round(x) + xx, py = (int)Math.Round(y) + yy;
                if (px >= 0 && py >= 0 && px < w && py < h && float.IsFinite(pix[py, px])) peak = Math.Max(peak, pix[py, px]);
            }
        double lo = _sky - _sigma, soft = 3 * _sigma, norm = Math.Asinh((peak - lo) / soft);
        var bmp = new WriteableBitmap(new PixelSize(n, n), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = bmp.Lock())
        {
            var row = new byte[fb.RowBytes];
            for (int j = 0; j < n; j++)
            {
                for (int i = 0; i < n; i++)
                {
                    int px = x0 + i, py = y0 + j;
                    byte b = 0;
                    if (px >= 0 && py >= 0 && px < w && py < h && float.IsFinite(pix[py, px]))
                    {
                        double v = Math.Asinh(Math.Max(0, pix[py, px] - lo) / soft) / norm;
                        b = (byte)Math.Clamp(v * 255, 0, 255);
                    }
                    int o = i * 4; row[o] = b; row[o + 1] = b; row[o + 2] = b; row[o + 3] = 255;
                }
                System.Runtime.InteropServices.Marshal.Copy(row, 0, fb.Address + j * fb.RowBytes, fb.RowBytes);
            }
        }

        var canvas = new Canvas { Width = size, Height = size, Background = Brushes.Black, ClipToBounds = true };
        canvas.Children.Add(new Image { Source = bmp, Width = size, Height = size, Stretch = Stretch.Fill });
        double cx = (x - x0 + 0.5) * scale, cy = (y - y0 + 0.5) * scale;
        canvas.Children.Add(Circle(cx, cy, ap * scale, ApBrush, 1.8));
        canvas.Children.Add(Circle(cx, cy, ri * scale, RingBrush, 1.4));
        canvas.Children.Add(Circle(cx, cy, ro * scale, RingBrush, 1.4));

        var (neigh, ownG) = _vm.Neighbors(x, y);
        foreach (var nb in neigh)
            canvas.Children.Add(Circle(cx + nb.X * scale, cy + nb.Y * scale, Math.Max(4, 0.6 * (_vm.Reference.SizingFwhm ?? 6) * scale), WarnBrush, 2.0));

        var head = new StackPanel { Spacing = 2 };
        head.Children.Add(new TextBlock { Text = title + (ownG is { } g ? $"   (G {g:F1})" : ""), Foreground = TextBrush, FontWeight = FontWeight.SemiBold });
        if (neigh.Count == 0)
            head.Children.Add(new TextBlock { Text = "No cataloged neighbor in the aperture and annulus", Foreground = DimBrush, FontSize = 12 });
        foreach (var nb in neigh.OrderBy(z => z.DistPx))
            head.Children.Add(new TextBlock
            {
                Text = $"⚠ G {nb.G:F1} star in the {nb.Where}, {nb.DistPx:F0} px ({nb.DistPx * _vm.Reference.PixelScaleArcsec:F1}\") away",
                Foreground = WarnBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = size,
            });

        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(head);
        panel.Children.Add(canvas);
        return new Border
        {
            Child = panel, Padding = new Thickness(6), Margin = new Thickness(0, 0, 10, 10),
            BorderThickness = new Thickness(neigh.Count > 0 ? 2 : 1),
            BorderBrush = neigh.Count > 0 ? WarnBrush : CardBrush, CornerRadius = new CornerRadius(4),
        };
    }

    private static Ellipse Circle(double cx, double cy, double r, IBrush brush, double thick)
    {
        var e = new Ellipse { Width = 2 * r, Height = 2 * r, Stroke = brush, StrokeThickness = thick };
        Canvas.SetLeft(e, cx - r); Canvas.SetTop(e, cy - r);
        return e;
    }

    // ── brightness profile (curve of growth) ─────────────────────────────────────────────
    /// <summary>Fraction of the target's light inside radius r, sky (clipped mean in the current
    /// annulus) removed, normalized to the light inside the inner edge of the annulus. Where the
    /// curve flattens is where the star's light ends.</summary>
    private Control BuildProfile(float[,] pix, double x, double y, double ap, double ri, double ro)
    {
        int h = pix.GetLength(0), w = pix.GetLength(1);
        var ring = new List<double>();
        int R = (int)Math.Ceiling(ro) + 1;
        for (int j = -R; j <= R; j++)
            for (int i = -R; i <= R; i++)
            {
                int px = (int)Math.Round(x) + i, py = (int)Math.Round(y) + j;
                if (px < 0 || py < 0 || px >= w || py >= h || !float.IsFinite(pix[py, px])) continue;
                double d = Math.Sqrt(Math.Pow(px - x, 2) + Math.Pow(py - y, 2));
                if (d >= ri && d <= ro) ring.Add(pix[py, px]);
            }
        double sky = ClippedMean(ring);

        // Cumulative sky-subtracted flux vs radius, in 0.5 px steps out to the outer edge.
        var radii = new List<double>(); for (double rr = 1; rr <= ro; rr += 0.5) radii.Add(rr);
        var flux = new double[radii.Count];
        for (int j = -R; j <= R; j++)
            for (int i = -R; i <= R; i++)
            {
                int px = (int)Math.Round(x) + i, py = (int)Math.Round(y) + j;
                if (px < 0 || py < 0 || px >= w || py >= h || !float.IsFinite(pix[py, px])) continue;
                double d = Math.Sqrt(Math.Pow(px - x, 2) + Math.Pow(py - y, 2));
                double v = pix[py, px] - sky;
                for (int k = 0; k < radii.Count; k++) if (d <= radii[k]) flux[k] += v;
            }
        int kIn = radii.FindLastIndex(rr => rr <= ri);
        double total = kIn >= 0 ? flux.Take(kIn + 1).Max() : flux.Max();
        if (!(total > 0)) total = 1;

        const double W = 400, H = 190, L = 40, B = 26, T = 10, Rm = 10;
        double plotW = W - L - Rm, plotH = H - B - T;
        double X(double rr) => L + rr / ro * plotW;
        double Y(double f) => T + (1 - Math.Clamp(f, 0, 1.1) / 1.1) * plotH;

        var c = new Canvas { Width = W, Height = H, Background = new SolidColorBrush(Color.Parse("#2E3440")) };
        foreach (var f in new[] { 0.0, 0.5, 1.0 })
        {
            c.Children.Add(new Line { StartPoint = new Point(L, Y(f)), EndPoint = new Point(W - Rm, Y(f)), Stroke = CardBrush, StrokeThickness = 1 });
            var t = new TextBlock { Text = f.ToString("0.0"), Foreground = DimBrush, FontSize = 11 };
            Canvas.SetLeft(t, 8); Canvas.SetTop(t, Y(f) - 8); c.Children.Add(t);
        }
        void VLine(double rr, IBrush b, string label)
        {
            c.Children.Add(new Line { StartPoint = new Point(X(rr), T), EndPoint = new Point(X(rr), T + plotH), Stroke = b, StrokeThickness = 1.5, StrokeDashArray = [4, 3] });
            var t = new TextBlock { Text = label, Foreground = b, FontSize = 11 };
            Canvas.SetLeft(t, X(rr) - 12); Canvas.SetTop(t, H - B + 4); c.Children.Add(t);
        }
        VLine(ap, ApBrush, "ap");
        VLine(ri, RingBrush, "in");
        VLine(ro, RingBrush, "out");
        var line = new Polyline { Stroke = TextBrush, StrokeThickness = 2 };
        for (int k = 0; k < radii.Count; k++) line.Points.Add(new Point(X(radii[k]), Y(flux[k] / total)));
        c.Children.Add(line);

        int kAp = radii.FindLastIndex(rr => rr <= ap);
        double frac = kAp >= 0 ? flux[kAp] / total : 0;
        var caption = new TextBlock
        {
            Text = $"Brightness profile of the target: the aperture holds about {frac:P0} of the light inside the inner edge of the annulus. Where the curve flattens, the star's light has ended; an aperture there catches nearly all of it without adding extra sky.",
            Foreground = DimBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = W,
        };
        var sp = new StackPanel { Spacing = 4 };
        sp.Children.Add(c);
        sp.Children.Add(caption);
        return sp;
    }

    // ── sky statistics ───────────────────────────────────────────────────────────────────
    /// <summary>Frame sky level and noise as a 3σ-clipped mean/std of a ~250k-pixel subsample
    /// (the same estimator the Field Viewer's stretch uses).</summary>
    private static (double Sky, double Sigma) FrameSkyStats(float[,] pix)
    {
        int h = pix.GetLength(0), w = pix.GetLength(1);
        int step = Math.Max(1, (int)Math.Sqrt((double)w * h / 250_000));
        var s = new List<double>();
        for (int y = 0; y < h; y += step) for (int x = 0; x < w; x += step) { float v = pix[y, x]; if (float.IsFinite(v)) s.Add(v); }
        double m = s.Count > 0 ? s.Average() : 0, sd = double.PositiveInfinity;
        for (int pass = 0; pass < 6 && s.Count > 1; pass++)
        {
            var keep = pass == 0 ? s : s.Where(v => Math.Abs(v - m) < 3 * sd).ToList();
            if (keep.Count < 2) break;
            m = keep.Average();
            sd = Math.Sqrt(keep.Sum(v => (v - m) * (v - m)) / keep.Count);
            if (!(sd > 0)) break;
        }
        return (m, sd > 0 && double.IsFinite(sd) ? sd : 1);
    }

    private static double ClippedMean(List<double> v)
    {
        if (v.Count == 0) return 0;
        double m = v.Average(), sd = double.PositiveInfinity;
        for (int pass = 0; pass < 5; pass++)
        {
            var keep = pass == 0 ? v : v.Where(z => Math.Abs(z - m) < 3 * sd).ToList();
            if (keep.Count < 2) break;
            m = keep.Average();
            sd = Math.Sqrt(keep.Sum(z => (z - m) * (z - m)) / keep.Count);
            if (!(sd > 0)) break;
        }
        return m;
    }
}
