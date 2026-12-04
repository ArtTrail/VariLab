using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using VariLab.Services;
using VariLab.ViewModels;

namespace VariLab.Views;

/// <summary>Issue #64 — Field Viewer window (non-modal). Renders the selected frame with an
/// adjustable sky-relative stretch, zoom-to-cursor and drag-pan (same interaction as Pick Target),
/// and overlays the target and comparison stars projected through that frame's own WCS.</summary>
public partial class FieldViewerWindow : Window
{
    private FieldViewerViewModel? _vm;
    private WriteableBitmap? _bmp;
    private float[]? _sample;            // sorted subsample of the frame
    private double _sky, _sigma = 1;     // per-frame sky level and noise for the stretch
    private int _frameW, _frameH;
    private double _zoom = 1.0;
    private bool _fitPending = true;

    private bool _pressed, _dragged;
    private Point _pressViewport, _pressContent;
    private Vector _scrollStart;

    public FieldViewerWindow()
    {
        InitializeComponent();
        FitBtn.Click += (_, _) => FitToViewport();
        OneToOneBtn.Click += (_, _) => { _zoom = 1.0; ApplyZoom(); };
        AutoStretchBtn.Click += (_, _) => { BlackSlider.Value = 1; WhiteSlider.Value = 8; };
        BlackSlider.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) Restretch(); };
        WhiteSlider.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) Restretch(); };
        ZoomHost.PointerWheelChanged += OnWheel;
        ZoomHost.PointerPressed += OnPressed;
        ZoomHost.PointerMoved += OnMoved;
        ZoomHost.PointerReleased += OnReleased;
        DataContextChanged += (_, _) => Attach(DataContext as FieldViewerViewModel);
        // Stop playback when the window closes, and keep the playing frame visible in the list.
        Closed += (_, _) => { if (_vm is not null) _vm.IsPlaying = false; };
        FrameGrid.SelectionChanged += (_, _) =>
        {
            if (FrameGrid.SelectedItem is { } item) FrameGrid.ScrollIntoView(item, null);
        };
    }

    public static void Show(Window owner, FieldViewerViewModel vm)
    {
        var w = new FieldViewerWindow { DataContext = vm };
        w.Show(owner);
    }

    private void Attach(FieldViewerViewModel? vm)
    {
        if (_vm is not null) { _vm.FrameChanged -= OnFrameChanged; _vm.OverlayChanged -= OnOverlayChanged; }
        _vm = vm;
        if (vm is null) return;
        vm.FrameChanged += OnFrameChanged;
        vm.OverlayChanged += OnOverlayChanged;
        vm.AskMagnitudeFunc = AskMagnitudeAsync;
        vm.PrepareRejectedSky();
        if (vm.Pixels is not null) OnFrameChanged();
    }

    private void OnOverlayChanged() => Dispatcher.UIThread.Post(RedrawOverlay);

    private void OnFrameChanged() => Dispatcher.UIThread.Post(() =>
    {
        var pix = _vm?.Pixels;
        if (pix is null) { FrameImage.Source = null; Overlay.Children.Clear(); return; }
        _frameH = pix.GetLength(0); _frameW = pix.GetLength(1);
        // subsample (~250k values) for the per-frame sky statistics; slider moves only re-map
        int step = Math.Max(1, (int)Math.Sqrt((double)_frameW * _frameH / 250_000));
        var s = new System.Collections.Generic.List<float>();
        for (int y = 0; y < _frameH; y += step) for (int x = 0; x < _frameW; x += step) { float v = pix[y, x]; if (float.IsFinite(v)) s.Add(v); }
        _sample = s.ToArray(); Array.Sort(_sample);
        (_sky, _sigma) = SkyStats(_sample);
        Restretch();
        if (_fitPending) { _fitPending = false; Dispatcher.UIThread.Post(FitToViewport, DispatcherPriority.Background); }
        else ApplyZoom();
    });

    /// <summary>Sky level and noise as a 3σ-clipped mean and standard deviation (5 passes).
    /// Not percentiles: short low-gain frames have quantized sky values and a third of their
    /// pixels at exactly 0 after calibration, so percentile estimates jump between quantization
    /// steps from frame to frame (measured: 2.5 vs 15 ADU on consecutive HD 189733 frames),
    /// while the clipped mean/std stays within ~1% across the night.</summary>
    private static (double Sky, double Sigma) SkyStats(float[] s)
    {
        if (s.Length == 0) return (0, 1);
        double m = 0, sd = double.PositiveInfinity;
        for (int pass = 0; pass < 6; pass++)
        {
            double sum = 0, sum2 = 0; long n = 0;
            foreach (var v in s)
            {
                if (pass > 0 && Math.Abs(v - m) >= 3 * sd) continue;
                sum += v; sum2 += (double)v * v; n++;
            }
            if (n < 2) break;
            m = sum / n;
            sd = Math.Sqrt(Math.Max(0, sum2 / n - m * m));
            if (!(sd > 0)) break;
        }
        if (!(sd > 0) || double.IsInfinity(sd)) sd = Math.Max(1.0, (s[^1] - s[0]) / 100.0);
        return (m, sd);
    }

    private void Restretch()
    {
        var pix = _vm?.Pixels;
        if (pix is null || _sample is null) return;
        // Sky-relative stretch: black/white are set in sky-noise units around the frame's sky
        // level (computed once per frame in SkyStats), so one slider setting looks the same on
        // every frame.
        float lo = (float)(_sky - BlackSlider.Value * _sigma);
        float hi = (float)(_sky + WhiteSlider.Value * _sigma);
        if (hi <= lo) hi = lo + 1;
        float scale = 255f / (hi - lo);
        _bmp ??= null;
        if (_bmp is null || _bmp.PixelSize.Width != _frameW || _bmp.PixelSize.Height != _frameH)
            _bmp = new WriteableBitmap(new PixelSize(_frameW, _frameH), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = _bmp.Lock())
        {
            var row = new byte[fb.RowBytes];
            for (int y = 0; y < _frameH; y++)
            {
                for (int x = 0; x < _frameW; x++)
                {
                    float v = pix[y, x];
                    byte b = float.IsFinite(v) ? (byte)Math.Clamp((v - lo) * scale, 0f, 255f) : (byte)0;
                    int o = x * 4; row[o] = b; row[o + 1] = b; row[o + 2] = b; row[o + 3] = 255;
                }
                System.Runtime.InteropServices.Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, fb.RowBytes);
            }
        }
        FrameImage.Source = null;
        FrameImage.Source = _bmp;
    }

    private void FitToViewport()
    {
        double vw = Scroller.Bounds.Width, vh = Scroller.Bounds.Height;
        _zoom = (vw < 10 || vh < 10 || _frameW == 0) ? 0.2 : Math.Clamp(Math.Min(vw / _frameW, vh / _frameH), 0.02, 16.0);
        ApplyZoom();
    }

    private void ApplyZoom()
    {
        double w = _frameW * _zoom, h = _frameH * _zoom;
        ZoomHost.Width = w; ZoomHost.Height = h;
        FrameImage.Width = w; FrameImage.Height = h;
        Overlay.Width = w; Overlay.Height = h;
        ZoomText.Text = $"{_zoom * 100:0}%";
        RedrawOverlay();
    }

    private void RedrawOverlay()
    {
        Overlay.Children.Clear();
        if (_vm?.Wcs is not { } wcs) return;
        foreach (var s in _vm.OverlayStars())
        {
            var p = WcsService.SkyToPixel(wcs, s.Ra, s.Dec);
            if (p is null) continue;
            double cx = p.Value.X * _zoom, cy = p.Value.Y * _zoom;
            if (cx < -50 || cy < -50 || cx > _frameW * _zoom + 50 || cy > _frameH * _zoom + 50) continue;
            switch (s.Kind)
            {
                case "target": Crosshair(cx, cy, Brushes.Gold); Label(cx, cy, s.Label, Brushes.Gold, s.Tip); HoverSpot(cx, cy, 14, s.Tip); break;
                case "comp": Ring(cx, cy, 11, Brushes.LimeGreen, 1.8, tip: s.Tip); Label(cx, cy, s.Label, Brushes.LimeGreen, s.Tip); break;
                case "compOff": Ring(cx, cy, 11, Brushes.Orange, 1.4, dashed: true, tip: s.Tip); Label(cx, cy, s.Label + " (off)", Brushes.Orange, s.Tip); break;
                case "other": Ring(cx, cy, 10, OtherStarBrush, 2.2, dashed: true, tip: s.Tip); break;
                default: Ring(cx, cy, 7, Brushes.Gray, 1.0, tip: s.Tip); break;
            }
        }
    }

    // Bright red for the alternate comps ("other stars" the search considered but didn't use):
    // thick dashed rings that stand out on the gray sky, distinct from green comps and gold target.
    private static readonly IBrush OtherStarBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x4D, 0x4D));

    private void Ring(double cx, double cy, double r, IBrush brush, double thick, bool dashed = false, string? tip = null)
    {
        // Transparent fill (not null) so hovering anywhere inside the ring shows the tooltip,
        // not just over its 1-2 px outline.
        var e = new Ellipse { Width = 2 * r, Height = 2 * r, Stroke = brush, StrokeThickness = thick,
                              Fill = tip is null ? null : Brushes.Transparent };
        if (dashed) e.StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 3, 2 };
        if (tip is not null) ToolTip.SetTip(e, tip);
        Canvas.SetLeft(e, cx - r); Canvas.SetTop(e, cy - r);
        Overlay.Children.Add(e);
    }

    /// <summary>An invisible hover target (for the crosshair, whose thin lines are hard to hit).</summary>
    private void HoverSpot(double cx, double cy, double r, string? tip)
    {
        if (tip is null) return;
        var e = new Ellipse { Width = 2 * r, Height = 2 * r, Fill = Brushes.Transparent };
        ToolTip.SetTip(e, tip);
        Canvas.SetLeft(e, cx - r); Canvas.SetTop(e, cy - r);
        Overlay.Children.Add(e);
    }

    private void Label(double cx, double cy, string text, IBrush brush, string? tip = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var t = new TextBlock { Text = text, Foreground = brush, FontSize = 12, FontWeight = FontWeight.SemiBold };
        if (tip is not null) ToolTip.SetTip(t, tip);
        Canvas.SetLeft(t, cx + 13); Canvas.SetTop(t, cy - 8);
        Overlay.Children.Add(t);
    }

    private void Crosshair(double cx, double cy, IBrush brush)
    {
        const double gap = 6, len = 18;
        void Seg(double x1, double y1, double x2, double y2) =>
            Overlay.Children.Add(new Line { StartPoint = new Point(x1, y1), EndPoint = new Point(x2, y2), Stroke = brush, StrokeThickness = 1.6 });
        Seg(cx, cy - gap - len, cx, cy - gap); Seg(cx, cy + gap, cx, cy + gap + len);
        Seg(cx - gap - len, cy, cx - gap, cy); Seg(cx + gap, cy, cx + gap + len, cy);
        Ring(cx, cy, 6, brush, 1.5);
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        e.Handled = true;
        double old = _zoom, nz = Math.Clamp(_zoom * (e.Delta.Y > 0 ? 1.2 : 1 / 1.2), 0.02, 16.0);
        if (nz == old) return;
        var content = e.GetPosition(ZoomHost); var viewport = e.GetPosition(Scroller);
        double fx = content.X / old, fy = content.Y / old;
        _zoom = nz; ApplyZoom(); Scroller.UpdateLayout();
        Scroller.Offset = new Vector(fx * _zoom - viewport.X, fy * _zoom - viewport.Y);
    }

    private bool _rightPan;   // the current press is a right-button press: pan only, never a click action

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(ZoomHost).Properties;
        if (!props.IsLeftButtonPressed && !props.IsRightButtonPressed) return;
        _rightPan = props.IsRightButtonPressed;
        _pressed = true; _dragged = false;
        e.Handled = true;
        _pressViewport = e.GetPosition(Scroller); _pressContent = e.GetPosition(ZoomHost); _scrollStart = Scroller.Offset;
        e.Pointer.Capture(ZoomHost);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_pressed) return;
        var d = e.GetPosition(Scroller) - _pressViewport;
        if (!_dragged && (Math.Abs(d.X) > 4 || Math.Abs(d.Y) > 4)) _dragged = true;
        if (_dragged) Scroller.Offset = new Vector(_scrollStart.X - d.X, _scrollStart.Y - d.Y);
    }

    private async void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false; e.Pointer.Capture(null);
        if (_dragged || _rightPan || _vm is null) return;
        double col = Math.Clamp(_pressContent.X / _zoom, 0, _frameW - 1), row = Math.Clamp(_pressContent.Y / _zoom, 0, _frameH - 1);
        await _vm.OnImageClickAsync(col, row);
    }

    /// <summary>Small modal prompt for a comparison star's catalog magnitude.</summary>
    private async Task<double?> AskMagnitudeAsync(string message, double? initial)
    {
        double? result = null;
        var box = new TextBox { Text = initial?.ToString("0.000", CultureInfo.InvariantCulture) ?? "", Width = 160, Watermark = "e.g. 12.345" };
        var err = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap };
        var ok = new Button { Content = "Add Comp", Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel", Classes = { "toolbar" } };
        var dlg = new Window
        {
            Title = "Comparison star magnitude", Width = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false,
            Content = new StackPanel
            {
                Margin = new Thickness(16), Spacing = 10,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    box, err,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
                },
            },
        };
        ok.Click += (_, _) =>
        {
            if (double.TryParse(NumericParseService.Normalize(box.Text ?? ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && m > -5 && m < 25)
            { result = m; dlg.Close(); }
            else err.Text = "Enter a magnitude, e.g. 12.345";
        };
        cancel.Click += (_, _) => dlg.Close();
        await dlg.ShowDialog(this);
        return result;
    }
}
