using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VariLab.Models;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>
/// Issue #73 — Aperture Sweep window. Runs Aperture photometry on the current dataset at several
/// aperture sizes in one pass and tabulates how the target AND the comparison stars respond.
/// It never picks a "best" size: the user decides, with the comps as the reference for what is a
/// measurement effect rather than the star.
/// </summary>
public partial class ApertureSweepViewModel : ViewModelBase
{
    private readonly string _inputDirectory;
    private readonly double _ra, _dec;
    private readonly IReadOnlyList<PhotometryService.CompStarRef> _comps;
    private readonly bool _annulusFollows;
    private readonly double _annulusInnerX, _annulusOuterX;
    private readonly Action<double>? _applyMultiplier;
    private CancellationTokenSource? _cts;

    public string TargetName { get; }
    public string FilterCode { get; }

    public ApertureSweepViewModel(string inputDirectory, double ra, double dec,
        IReadOnlyList<PhotometryService.CompStarRef> comps, string targetName, string filterCode,
        bool annulusFollows, double annulusInnerX, double annulusOuterX, Action<double>? applyMultiplier)
    {
        _inputDirectory = inputDirectory;
        _ra = ra; _dec = dec; _comps = comps;
        TargetName = targetName; FilterCode = filterCode;
        _annulusFollows = annulusFollows; _annulusInnerX = annulusInnerX; _annulusOuterX = annulusOuterX;
        _applyMultiplier = applyMultiplier;
        AnnulusNote = annulusFollows
            ? "Sky annulus follows the aperture (same proportions as Auto)."
            : $"Sky annulus fixed at {annulusInnerX:0.##}-{annulusOuterX:0.##} x the aperture radius (Advanced setting).";
    }

    [ObservableProperty] private string _multipliersText = "1.3, 1.7, 2.2, 2.7, 3.2";
    [ObservableProperty] private bool   _isRunning;
    [ObservableProperty] private string _status = "Enter aperture multipliers (x reference FWHM) and click Run Sweep.";
    [ObservableProperty] private bool   _hasResults;
    [ObservableProperty] private ApertureSweepRowView? _selectedRow;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _targetDriftPoints;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _compDriftPoints;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _targetScatterPoints;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _compScatterPoints;
    public string AnnulusNote { get; }

    public ObservableCollection<ApertureSweepRowView> Rows { get; } = [];
    private List<ApertureSweepService.SweepRow> _rows = [];

    /// <summary>Set by the window to pick a CSV save path.</summary>
    public Func<string, Task<string?>>? PickSavePathFunc { get; set; }

    public bool CanApply => SelectedRow is not null && !IsRunning && _applyMultiplier is not null;
    partial void OnSelectedRowChanged(ApertureSweepRowView? value) => OnPropertyChanged(nameof(CanApply));
    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(CanApply));

    private List<double>? ParseMultipliers(out string? error)
    {
        error = null;
        var list = new List<double>();
        foreach (var tok in MultipliersText.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!double.TryParse(NumericParseService.Normalize(tok), NumberStyles.Float, CultureInfo.InvariantCulture, out var m)
                || m < 0.5 || m > 4.0)
            {
                error = $"\"{tok}\" is not a multiplier between 0.5 and 4.";
                return null;
            }
            list.Add(m);
        }
        list = list.Distinct().OrderBy(m => m).ToList();
        if (list.Count == 0) { error = "Enter at least one multiplier."; return null; }
        if (list.Count > 25) { error = "Use at most 25 multipliers."; return null; }
        return list;
    }

    [RelayCommand]
    private async Task RunSweep()
    {
        if (IsRunning) return;
        var mults = ParseMultipliers(out var err);
        if (mults is null) { Status = err!; return; }

        var sizings = new List<PhotometryService.ApertureSizing> { PhotometryService.ApertureSizing.Auto };
        sizings.AddRange(mults.Select(m =>
            new PhotometryService.ApertureSizing(true, m, _annulusFollows, _annulusInnerX, _annulusOuterX)));

        IsRunning = true;
        StartElapsedTimer();
        _cts = new CancellationTokenSource();
        Rows.Clear(); HasResults = false;
        try
        {
            var progress = new Progress<string>(s => Status = s);
            var results = await PhotometryService.RunApertureSweepAsync(
                _inputDirectory, _ra, _dec, _comps, sizings, progress, _cts.Token);
            _rows = sizings.Select((z, k) => ApertureSweepService.BuildRow(z, results[k])).ToList();
            var refMag = ApertureSweepService.GuardReferenceMag(_rows);
            foreach (var r in _rows) Rows.Add(new ApertureSweepRowView(r, refMag));

            var manual = _rows.Where(r => !r.IsAuto).ToList();
            TargetDriftPoints   = manual.Where(r => r.Target is not null).Select(r => new PlotPoint(r.AperturePx, Math.Abs(r.Target!.DriftMag))).ToList();
            CompDriftPoints     = manual.Where(r => r.CompMedianAbsDrift.HasValue).Select(r => new PlotPoint(r.AperturePx, r.CompMedianAbsDrift!.Value)).ToList();
            TargetScatterPoints = manual.Where(r => r.Target is not null).Select(r => new PlotPoint(r.AperturePx, r.Target!.LinResidMag)).ToList();
            CompScatterPoints   = manual.Where(r => r.CompMedianLinResid.HasValue).Select(r => new PlotPoint(r.AperturePx, r.CompMedianLinResid!.Value)).ToList();
            HasResults = Rows.Count > 0;
            var fwhm = results.FirstOrDefault()?.SizingFwhmPx;
            Status = $"✓  Sweep done: {Rows.Count} sizes" + (fwhm is > 0 ? $", reference FWHM {fwhm:F2} px." : ".");
            SessionLogService.Write($"[ApertureSweep] {TargetName}: " + string.Join(" | ", _rows.Select(r =>
                $"{r.Sizing} ap={r.AperturePx:F1} drift={r.Target?.DriftMag:+0.000;-0.000} compsMedDrift={r.CompMedianAbsDrift:0.000}")));
        }
        catch (OperationCanceledException) { Status = "Canceled."; }
        catch (Exception ex)
        {
            Status = $"✗  {ex.Message}";
            SessionLogService.Write($"[ApertureSweep] failed: {ex}");
        }
        finally
        {
            IsRunning = false;
            StopElapsedTimer();
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private async Task SaveCsv()
    {
        if (_rows.Count == 0 || PickSavePathFunc is null) return;
        var safe = string.Concat((TargetName.Length > 0 ? TargetName : "target").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var path = await PickSavePathFunc($"{safe}_ApertureSweep_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            File.WriteAllText(path, ApertureSweepService.ToCsv(_rows, TargetName, FilterCode));
            Status = $"✓  Saved {Path.GetFileName(path)}";
        }
        catch (Exception ex) { Status = $"✗  Save failed: {ex.Message}"; }
    }

    /// <summary>Copies the selected row's multiplier to the Photometry tab as a Manual setting.
    /// It does not re-run anything; the next Photometry run uses it.</summary>
    [RelayCommand]
    private void ApplySelected()
    {
        if (SelectedRow is null || _applyMultiplier is null) return;
        _applyMultiplier(SelectedRow.Row.IsAuto ? double.NaN : SelectedRow.Row.Multiplier);
        Status = SelectedRow.Row.IsAuto
            ? "Photometry tab set back to Auto. Re-run Photometry to apply."
            : $"Photometry tab set to Manual {SelectedRow.Row.Multiplier:0.0#}x FWHM. Re-run Photometry to apply.";
        CloseRequested?.Invoke();   // the choice is made; the window closes (the Photometry tab shows the setting)
    }

    /// <summary>Raised after Use Selected Size so the window closes.</summary>
    public event Action? CloseRequested;
}

/// <summary>Display wrapper for one sweep row (formatted strings for the grid).</summary>
public sealed class ApertureSweepRowView
{
    public ApertureSweepService.SweepRow Row { get; }
    private readonly double? _refMag;
    public ApertureSweepRowView(ApertureSweepService.SweepRow row, double? refMag = null) { Row = row; _refMag = refMag; }

    private static string F(double? v, string fmt) => v.HasValue && double.IsFinite(v.Value) ? v.Value.ToString(fmt, CultureInfo.InvariantCulture) : "n/a";

    public string Sizing         => Row.Sizing;
    public string Aperture       => F(Row.AperturePx, "F1");
    public string Annulus        => $"{F(Row.AnnulusInnerPx, "F1")}-{F(Row.AnnulusOuterPx, "F1")}";
    public string Frames         => $"{Row.FramesUsed}/{Row.FramesTotal}";
    public string TargetDrift    => F(Row.Target?.DriftMag, "+0.000;-0.000");
    public string TargetLinResid => F(Row.Target?.LinResidMag, "0.0000");
    public string TargetP2P      => F(Row.Target?.PointToPointMag, "0.0000");
    public string CompsDrift     => F(Row.CompMedianAbsDrift, "0.000");
    public string CompsMaxDrift  => F(Row.CompMaxAbsDrift, "0.000");
    public string CompsLinResid  => F(Row.CompMedianLinResid, "0.0000");
    public string CompsUsed      => Row.CompsUsed.ToString(CultureInfo.InvariantCulture);
    /// <summary>Target median magnitude and its difference from the 1.0 x FWHM aperture's; flagged
    /// when the level guard would exclude it from the automatic choice (a neighbor's light).</summary>
    public string TargetLevel    => Row.TargetMedianMag is { } m && double.IsFinite(m)
        ? F(m, "0.000") + (_refMag is { } r0 ? $" ({(m - r0).ToString("+0.000;-0.000", CultureInfo.InvariantCulture)})" : "")
          + (ApertureSweepService.FailsLevelGuard(Row, _refMag) ? " neighbor?" : "")
        : "n/a";
}
