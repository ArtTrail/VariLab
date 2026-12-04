using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>
/// Aperture Preview — the aperture and the annulus drawn at true scale on the reference frame
/// around the target and every comp, with up/down arrows for the aperture radius and the sky
/// ring's inner and outer edges (all in multiples of the reference FWHM, as a run sizes them).
///
/// It edits the Photometry tab's own sizing settings directly (no separate copy), so what is
/// drawn is exactly what the next Aperture run uses, the Aperture Sweep's "Use Selected Size"
/// shows up here at once, and the radii drawn come from the same
/// <see cref="PhotometryService.ComputeApertureSizes"/> a run calls.
/// </summary>
public partial class AperturePreviewViewModel : ViewModelBase
{
    private readonly PhotometryViewModel _phot;
    private bool _syncing;

    public string TargetName { get; }
    public PhotometryService.ApertureReference? Reference { get; private set; }
    public IReadOnlyList<GaiaCompService.CatalogStar> Catalog { get; }

    [ObservableProperty] private string _status = "Loading the reference frame…";
    [ObservableProperty] private bool _isLoaded;

    // Displayed sizes, in multiples of the reference FWHM.
    private double _apertureFwhm, _innerFwhm, _outerFwhm;
    [ObservableProperty] private bool _followAperture;

    [ObservableProperty] private string _apertureText = "";
    [ObservableProperty] private string _innerText = "";
    [ObservableProperty] private string _outerText = "";
    [ObservableProperty] private string _modeText = "";

    /// <summary>Raised when the aperture and annulus (or the loaded frame) change, so the window redraws.</summary>
    public event Action? Changed;

    public AperturePreviewViewModel(PhotometryViewModel phot, string targetName,
        IReadOnlyList<GaiaCompService.CatalogStar> catalog)
    {
        _phot = phot;
        TargetName = targetName;
        Catalog = catalog;
        ReadFromPhotometry();
        _phot.PropertyChanged += OnPhotometryChanged;
    }

    public void Detach() => _phot.PropertyChanged -= OnPhotometryChanged;

    public async Task LoadAsync(string inputDirectory, double ra, double dec, IReadOnlyList<PhotometryService.CompStarRef> comps)
    {
        try
        {
            Reference = await PhotometryService.LoadApertureReferenceAsync(inputDirectory, ra, dec, comps);
            if (Reference is null) { Status = "Couldn't load the reference frame (no frame, no plate solution, or unreadable)."; return; }
            IsLoaded = true;
            Status = Reference.SizingFwhm is > 0
                ? $"Reference frame: {System.IO.Path.GetFileName(Reference.FramePath)}   |   reference FWHM {Reference.SizingFwhm:F2} px = {Reference.SizingFwhm * Reference.PixelScaleArcsec:F1}\""
                : $"Reference frame: {System.IO.Path.GetFileName(Reference.FramePath)}   |   no FWHM measurable: sizes shown from the fallback";
            if (Catalog.Count == 0)
                Status += "   |   Run Comp Stars to enable the neighbor checks (they use its Gaia star list).";
            UpdateTexts();
            Changed?.Invoke();
        }
        catch (Exception ex) { Status = $"Couldn't load the reference frame: {ex.Message}"; }
    }

    // ── sizes ────────────────────────────────────────────────────────────────────────────
    private double Fwhm => Reference?.SizingFwhm is > 0 ? Reference.SizingFwhm.Value : 8.0 / PhotometryService.DefaultApertureMultiplier;
    // Guard rails: the annulus starts at least 2 px outside the aperture and is at least 4 px
    // wide (the same minimums ComputeApertureSizes enforces), expressed in FWHM units.
    private double GapF   => Math.Max(0.2, 2.0 / Fwhm);
    private double WidthF => Math.Max(0.5, 4.0 / Fwhm);

    public double ApertureFwhm
    {
        get => _apertureFwhm;
        set
        {
            if (_syncing) return;
            double v = Math.Round(Math.Clamp(value, 0.5, 4.0), 2);
            if (!FollowAperture) v = Math.Min(v, _innerFwhm - GapF);
            if (v < 0.5) v = 0.5;
            Push(v, _innerFwhm, _outerFwhm, FollowAperture);
        }
    }

    public double InnerFwhm
    {
        get => _innerFwhm;
        set
        {
            if (_syncing) return;
            double v = Math.Round(Math.Clamp(value, _apertureFwhm + GapF, _outerFwhm - WidthF), 2);
            Push(_apertureFwhm, v, _outerFwhm, follow: false);
        }
    }

    public double OuterFwhm
    {
        get => _outerFwhm;
        set
        {
            if (_syncing) return;
            double v = Math.Round(Math.Clamp(value, _innerFwhm + WidthF, 25.0), 2);
            Push(_apertureFwhm, _innerFwhm, v, follow: false);
        }
    }

    partial void OnFollowApertureChanged(bool value)
    {
        if (_syncing) return;
        Push(_apertureFwhm, _innerFwhm, _outerFwhm, value);
    }

    /// <summary>Writes the sizes into the Photometry tab's settings (Manual), then re-reads them.</summary>
    private void Push(double ap, double inner, double outer, bool follow)
    {
        _syncing = true;
        try
        {
            _phot.ApertureMultiplier = ap;
            _phot.AnnulusFollowsAperture = follow;
            if (!follow)
            {
                _phot.AnnulusInnerX = inner / ap;
                _phot.AnnulusOuterX = outer / ap;
            }
            _phot.ApertureManual = true;
        }
        finally { _syncing = false; }
        ReadFromPhotometry();
    }

    private void OnPhotometryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_syncing) return;
        if (e.PropertyName is nameof(PhotometryViewModel.ApertureMultiplier) or nameof(PhotometryViewModel.ApertureManual)
            or nameof(PhotometryViewModel.AnnulusFollowsAperture) or nameof(PhotometryViewModel.AnnulusInnerX)
            or nameof(PhotometryViewModel.AnnulusOuterX))
            ReadFromPhotometry();
    }

    private void ReadFromPhotometry()
    {
        var s = _phot.CurrentSizing();
        double m = s.Manual ? s.Multiplier : PhotometryService.DefaultApertureMultiplier;
        _syncing = true;
        try
        {
            _apertureFwhm = m;
            _innerFwhm = Math.Round(m * s.EffectiveInnerX, 2);
            _outerFwhm = Math.Round(m * s.EffectiveOuterX, 2);
            FollowAperture = s.AnnulusFollows;
        }
        finally { _syncing = false; }
        OnPropertyChanged(nameof(ApertureFwhm));
        OnPropertyChanged(nameof(InnerFwhm));
        OnPropertyChanged(nameof(OuterFwhm));
        ModeText = s.Manual ? $"Photometry tab: {s.Describe()}" : "Photometry tab: Auto (any change here switches it to Manual)";
        UpdateTexts();
        Changed?.Invoke();
    }

    /// <summary>The radii (px) a run would use right now: aperture, annulus inner, annulus outer.</summary>
    public (double Ap, double In, double Out) RadiiPx() =>
        PhotometryService.ComputeApertureSizes(Reference?.SizingFwhm, _phot.CurrentSizing());

    private void UpdateTexts()
    {
        var (ap, ri, ro) = RadiiPx();
        double sc = Reference?.PixelScaleArcsec ?? double.NaN;
        string Fmt(double f, double px) => double.IsFinite(sc)
            ? $"{f:0.0#}× FWHM = {px:F1} px = {px * sc:F1}\""
            : $"{f:0.0#}× FWHM = {px:F1} px";
        ApertureText = Fmt(_apertureFwhm, ap);
        InnerText    = Fmt(_innerFwhm, ri);
        OuterText    = Fmt(_outerFwhm, ro);
    }

    // ── neighbor checks ─────────────────────────────────────────────────────────────────
    /// <summary>A cataloged star near one of the measured stars, in that star's pixel frame.</summary>
    public sealed record Neighbor(double X, double Y, double G, double DistPx, string Where);

    /// <summary>
    /// Gaia stars that matter for the star at (x, y): one inside the aperture down to 5 mag
    /// fainter (≥1% of its light), or one in the annulus down to 2 mag fainter (a few faint
    /// stars in the ring are harmless — the sky is a clipped mean). The star itself (the
    /// catalog entry within 1.5" of its center) is left out. Also returns that star's own G.
    /// </summary>
    public (List<Neighbor> List, double? OwnG) Neighbors(double x, double y)
    {
        var list = new List<Neighbor>();
        if (Reference is null) return (list, null);
        var (ap, ri, ro) = RadiiPx();
        var w = Reference.Wcs;
        var near = new List<(GaiaCompService.CatalogStar S, double X, double Y, double D)>();
        foreach (var s in Catalog)
        {
            var p = WcsService.SkyToPixel(w, s.Ra, s.Dec);
            if (p is null) continue;
            double d = Math.Sqrt(Math.Pow(p.Value.X - x, 2) + Math.Pow(p.Value.Y - y, 2));
            if (d <= ro + 2) near.Add((s, p.Value.X, p.Value.Y, d));
        }
        double selfPx = 1.5 / Math.Max(0.05, Reference.PixelScaleArcsec);
        var self = near.Where(n => n.D <= Math.Max(selfPx, 3)).OrderBy(n => n.D).Select(n => (GaiaCompService.CatalogStar?)n.S).FirstOrDefault();
        double? ownG = self?.G;
        foreach (var n in near)
        {
            if (self is not null && ReferenceEquals(n.S, self)) continue;
            double limitAp = (ownG ?? 99) + 5.0, limitRing = (ownG ?? 99) + 2.0;
            if (n.D <= ap && n.S.G <= limitAp) list.Add(new Neighbor(n.X - x, n.Y - y, n.S.G, n.D, "aperture"));
            else if (n.D >= ri && n.D <= ro && n.S.G <= limitRing) list.Add(new Neighbor(n.X - x, n.Y - y, n.S.G, n.D, "annulus"));
        }
        return (list, ownG);
    }
}
