using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VariLab.Models;
using VariLab.Services;
using VariLab.Views.Controls;

namespace VariLab.ViewModels;

/// <summary>One row of the multi-frequency table (#67), pre-formatted for the grid.</summary>
public sealed record FrequencyRowView(string Index, string Freq, string Period, string Amplitude, string Phase, string Snr, string Label);

/// <summary>One flagged outburst/fade (#68), pre-formatted.</summary>
public sealed record EventRowView(string Kind, string Start, string End, string Peak, string Points);

/// <summary>
/// Period Analysis — the multi-purpose additions (v1.6.0):
///  #67 Multi-frequency prewhitening, #66 Blazhko check, #68 irregular/aperiodic branch,
///  #69 type suggestion, #70 per-band analysis, per-night zero-point alignment and alias warnings.
/// The original single-period analysis (validated 71/71) is unchanged; these add to it.
/// </summary>
public partial class PeriodAnalysisViewModel
{
    // ── #70: band selection + zero-point alignment ───────────────────────────────────
    public const string AllBandsLabel = "All bands (combined)";
    public ObservableCollection<string> BandOptions { get; } = new();
    [ObservableProperty] private string? _selectedBand;
    [ObservableProperty] private bool _hasMultipleBands;
    // #87: on by default; multi-night data nearly always carry small night-to-night zero-point
    // differences, whose 1-day aliases would otherwise sit beside the real peak.
    [ObservableProperty] private bool _alignZeroPoints = true;
    [ObservableProperty] private string _alignmentText = "";
    [ObservableProperty] private string _aliasText = "";
    [ObservableProperty] private bool _hasAliasWarning;
    private LightCurveFileLoader.Loaded? _loaded;
    private SeasonalDataService.AlignmentResult? _lastAlignment;

    // The light curve the last analysis actually used (band-selected, zero-point aligned if chosen).
    private double[]? _usedJd, _usedMag, _usedErr;

    // ── #69: classification suggestion ───────────────────────────────────────────────
    [ObservableProperty] private bool _hasClassification;
    [ObservableProperty] private string _classificationText = "";
    [ObservableProperty] private string _classificationReasons = "";
    private VariableClassifierService.Classification? _classification;

    // ── #67: multi-frequency ─────────────────────────────────────────────────────────
    [ObservableProperty] private int _maxFrequencies = 12;
    [ObservableProperty] private double _minSnr = 4.0;
    [ObservableProperty] private bool _isMultiRunning;
    [ObservableProperty] private bool _hasMulti;
    [ObservableProperty] private string _multiStatus = "";
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _multiOriginalSpectrum;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _multiResidualSpectrum;
    [ObservableProperty] private double? _multiMarker;
    public ObservableCollection<FrequencyRowView> FrequencyRows { get; } = new();
    private MultiFrequencyService.Result? _multi;

    // ── #66: Blazhko ─────────────────────────────────────────────────────────────────
    [ObservableProperty] private bool _isBlazhkoRunning;
    [ObservableProperty] private bool _hasBlazhko;
    [ObservableProperty] private string _blazhkoVerdict = "";
    [ObservableProperty] private string _blazhkoDetails = "";
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _blazhkoResidualSpectrum;
    [ObservableProperty] private double? _blazhkoMarker;
    [ObservableProperty] private double? _blazhkoMarkerMinus;   // −f_B, the other side peak
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _blazhkoAmplitudePoints;
    [ObservableProperty] private bool _hasBlazhkoBins;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _blazhkoPhasePoints;
    private BlazhkoService.Result? _blazhko;
    private bool _blazhkoRobust;   // detected both with and without zero-point alignment
    // Blazhko extras: light curve per Blazhko phase, shape (R21, φ31) per phase, times of maximum
    [ObservableProperty] private IReadOnlyList<PlotSeries>? _blazhkoWaveform;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _blazhkoR21Points;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _blazhkoPhi31Points;
    [ObservableProperty] private bool _hasMaxima;
    [ObservableProperty] private string _maximaText = "";
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _maximaOcPoints;
    [ObservableProperty] private IReadOnlyList<double>? _maximaOcErrors;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _maximaMagPoints;
    [ObservableProperty] private string _maximaXLabel = "";
    private List<MaximaTimingService.Maximum>? _maxima;

    // ── #68: aperiodic ───────────────────────────────────────────────────────────────
    [ObservableProperty] private bool _hasAperiodic;
    [ObservableProperty] private string _aperiodicVerdict = "";
    [ObservableProperty] private string _aperiodicStats = "";
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _aperiodicLightCurve;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _aperiodicEventPoints;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _structureFunctionPoints;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _acfPoints;
    public ObservableCollection<EventRowView> EventRows { get; } = new();
    [ObservableProperty] private bool _hasEvents;
    private AperiodicAnalysisService.Result? _aperiodic;

    public bool CanRunExtras => HasLoaded && !IsBusy;

    /// <summary>Any analysis running: Analyze Period, Find Frequencies, Check for Blazhko, or a batch (#89).</summary>
    public bool IsBusy => IsRunning || IsMultiRunning || IsBlazhkoRunning || IsBatchRunning;
    /// <summary>#90 — Save Results only when there is a result and nothing is running.</summary>
    public bool CanSaveResults => HasResult && !IsBusy;
    public bool CanRemoveSelected => SelectedLoadedFile is not null && !IsBusy;
    public bool CanClearLoaded => HasLoaded && !IsBusy;

    private void NotifyBusy()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanRunExtras));
        OnPropertyChanged(nameof(CanSaveResults));
        OnPropertyChanged(nameof(CanRemoveSelected));
        OnPropertyChanged(nameof(CanClearLoaded));
    }
    partial void OnHasLoadedChanged(bool value) => NotifyBusy();
    partial void OnHasResultChanged(bool value) => NotifyBusy();
    partial void OnSelectedLoadedFileChanged(LoadedFileItem? value) => NotifyBusy();
    partial void OnIsRunningChanged(bool value) => NotifyBusy();
    partial void OnIsMultiRunningChanged(bool value) => NotifyBusy();
    partial void OnIsBlazhkoRunningChanged(bool value) => NotifyBusy();
    partial void OnIsBatchRunningChanged(bool value) => NotifyBusy();

    private bool IsAperiodicTargetType => SelectedTargetType?.Aperiodic == true;

    private void ClearAdvanced()
    {
        _loaded = null; _lastAlignment = null; _usedJd = _usedMag = _usedErr = null;
        BandOptions.Clear(); SelectedBand = null; HasMultipleBands = false;
        AlignmentText = AliasText = ""; HasAliasWarning = false;
        ClearDerived();
    }

    /// <summary>Clears everything that depends on a particular analysis run.</summary>
    private void ClearDerived()
    {
        HasClassification = false; ClassificationText = ClassificationReasons = ""; _classification = null; CanApplySuggestion = false; SuggestionShort = "";
        HasPublished = false; PublishedText = PublishedUrl = ""; _publishedRequest++;
        HasMulti = false; MultiStatus = ""; FrequencyRows.Clear(); _multi = null;
        MultiOriginalSpectrum = MultiResidualSpectrum = null; MultiMarker = null;
        HasBlazhko = false; BlazhkoVerdict = BlazhkoDetails = ""; _blazhko = null; _blazhkoRobust = false;
        BlazhkoResidualSpectrum = BlazhkoAmplitudePoints = BlazhkoPhasePoints = null; BlazhkoMarker = BlazhkoMarkerMinus = null; HasBlazhkoBins = false;
        BlazhkoWaveform = null; BlazhkoR21Points = BlazhkoPhi31Points = null;
        HasMaxima = false; MaximaText = ""; MaximaOcPoints = MaximaMagPoints = null; MaximaOcErrors = null; _maxima = null;
        HasAperiodic = false; AperiodicVerdict = AperiodicStats = ""; _aperiodic = null;
        AperiodicLightCurve = AperiodicEventPoints = StructureFunctionPoints = AcfPoints = null;
        EventRows.Clear(); HasEvents = false;
    }

    /// <summary>#70 — called when files are (re)loaded: build the band list (default = the band
    /// with the most points, so bands are not blended unless the user chooses to).</summary>
    private void OnLoadedForAdvanced(LightCurveFileLoader.Loaded l)
    {
        _loaded = l;
        BandOptions.Clear();
        var bands = l.PointFilter.Where(b => !string.IsNullOrWhiteSpace(b))
            .GroupBy(b => b, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
        HasMultipleBands = bands.Count > 1;
        if (HasMultipleBands)
        {
            foreach (var b in bands) BandOptions.Add(b);
            BandOptions.Add(AllBandsLabel);
            SelectedBand = bands[0];
        }
        else SelectedBand = bands.FirstOrDefault();
        ClearDerived();
    }

    /// <summary>The loaded points restricted to the selected band (all points when one band / "All").</summary>
    private (double[] Jd, double[] Mag, double[] Err, int[] Src) SelectedData()
    {
        var l = _loaded!;
        bool all = !HasMultipleBands || SelectedBand is null || SelectedBand == AllBandsLabel || l.PointFilter.Length != l.Jd.Length;
        var idx = Enumerable.Range(0, l.Jd.Length)
            .Where(i => all || string.Equals(l.PointFilter[i], SelectedBand, StringComparison.OrdinalIgnoreCase)).ToArray();
        var src = l.SourceIndex.Length == l.Jd.Length ? idx.Select(i => l.SourceIndex[i]).ToArray() : idx.Select(_ => 0).ToArray();
        return (idx.Select(i => l.Jd[i]).ToArray(), idx.Select(i => l.Mag[i]).ToArray(), idx.Select(i => l.Err[i]).ToArray(), src);
    }

    private string BandLabel => HasMultipleBands ? (SelectedBand ?? AllBandsLabel) : (_loadedFilter ?? "");

    /// <summary>#70 — zero-point alignment around the period analysis. Returns the final result and
    /// the magnitudes it used. One alignment pass at the first-pass period, re-analysis, then a
    /// second alignment at the refined period and a final analysis.</summary>
    private (PeriodAnalysisService.Result R, double[] MagUsed) AnalyzeWithAlignment(
        double[] jd, double[] mag, double[] err, int[] src, PeriodAnalysisService.Options opt)
    {
        var r = PeriodAnalysisService.Analyze(jd, mag, err, opt);
        _lastAlignment = null;
        if (!AlignZeroPoints || _loaded is null) return (r, mag);
        var seg = SeasonalDataService.BuildSegments(jd, src, _loaded.SourceFiles, out var segs);
        if (segs.Count < 2) return (r, mag);
        double[] used = mag;
        for (int pass = 0; pass < 2; pass++)
        {
            var al = SeasonalDataService.AlignZeroPoints(jd, mag, err, seg, segs, r.AdoptedPeriodD);
            if (al.SegmentsFitted < 2) break;
            _lastAlignment = al;
            used = al.AlignedMag;
            r = PeriodAnalysisService.Analyze(jd, used, err, opt);
        }
        return (r, used);
    }

    /// <summary>Runs after the main period analysis: alias check, aperiodic fallback when the period
    /// is not significant, and the type suggestion.</summary>
    private void AfterPeriodic(PeriodAnalysisService.Result r, double[] jd, double[] magUsed, double[] err)
    {
        _usedJd = jd; _usedMag = magUsed; _usedErr = err;
        ClearDerived();

        // #70 alignment read-out
        if (_lastAlignment is { } al)
        {
            var fitted = al.Offsets.Where(o => o.Fitted).Select(o => o.Offset).ToList();
            AlignmentText = $"Zero-point alignment: {al.SegmentsFitted} segment(s) aligned" +
                            (al.SegmentsSkipped > 0 ? $", {al.SegmentsSkipped} too small to align (left as-is)" : "") +
                            $"; offsets {fitted.Min():+0.000;-0.000} to {fitted.Max():+0.000;-0.000} mag; " +
                            $"scatter about the model {al.RmsBefore:0.000} → {al.RmsAfter:0.000} mag.";
        }
        else AlignmentText = AlignZeroPoints ? "Zero-point alignment: needs at least two nights/segments with enough points — not applied." : "";

        // #70 alias check
        var ar = SeasonalDataService.CheckAliases(jd, r.Periodogram.Freqs, r.Periodogram.ThetaAov, r.AdoptedPeriodD);
        HasAliasWarning = ar.Candidates.Count > 0;
        AliasText = (HasAliasWarning ? "⚠ " : "✓ ") + ar.Summary +
                    (ar.Window.Count > 0 ? "  Sampling window: " + string.Join(", ", ar.Window.Select(w => $"{w.Name} {w.WindowAmp:0.00}")) + " (1 = every observation at the same phase of that cycle)." : "");

        // #68: no significant period → also characterize it as aperiodic
        if (!r.Significant) RunAperiodic(jd, magUsed, err);

        // #69 classification suggestion
        _classification = VariableClassifierService.Classify(r, _aperiodic, BandLabel);
        ShowClassification(_classification);
    }

    private void ShowClassification(VariableClassifierService.Classification c)
    {
        HasClassification = true;
        ClassificationText = $"Suggested type: {c.TypeName}  [{c.Confidence}]" +
            (c.SuggestedPreset.Length > 0 || c.SuggestedTargetType.Length > 0
                ? $"   →  preset {(c.SuggestedPreset.Length > 0 ? c.SuggestedPreset : "unchanged")}, target type {c.SuggestedTargetType}" : "");
        ClassificationReasons = string.Join("\n", c.Reasons.Select(s => "• " + s)) +
            (c.SuggestedAnalyzes.Count > 0 ? "\n" + string.Join("\n", c.SuggestedAnalyzes.Select(s => "→ " + s)) : "");
        UpdateSuggestionButton();
    }

    /// <summary>#69 — apply the suggested preset / target type (the user can still change them).
    /// Then re-runs the analysis with them straight away. Manual only: nothing is applied or
    /// prompted automatically.</summary>
    [RelayCommand]
    private async Task ApplySuggestion()
    {
        if (_classification is null || IsRunning) return;
        var c = _classification;
        var preset = SuggestedPresetOption(c);
        var tt = SuggestedTargetTypeOption(c);
        LogAction($"Apply Suggestion: Preset {(preset ?? SelectedPreset)?.Name}, Target type {(tt ?? SelectedTargetType)?.Name}");
        if (preset is not null) SelectedPreset = preset;
        if (tt is not null) SelectedTargetType = tt;
        if (!HasLoaded) { Status = "Suggestion applied to Preset / Target type."; return; }
        Status = "Suggestion applied to Preset / Target type — re-running the analysis…";
        await Analyze();
    }

    /// <summary>Apply Suggestion is enabled when the last run produced a suggestion that differs
    /// from the current Preset / Target type; SuggestionShort says what it would set.</summary>
    [ObservableProperty] private bool _canApplySuggestion;
    [ObservableProperty] private string _suggestionShort = "";

    private void UpdateSuggestionButton()
    {
        if (_classification is not { } c) { CanApplySuggestion = false; SuggestionShort = ""; return; }
        var sp = SuggestedPresetOption(c);
        var stt = SuggestedTargetTypeOption(c);
        bool differs = (sp is not null && sp != SelectedPreset) || (stt is not null && stt != SelectedTargetType);
        CanApplySuggestion = differs;
        SuggestionShort = sp is null && stt is null ? ""
            : $"Suggested: {(sp ?? SelectedPreset)?.Name} · {(stt ?? SelectedTargetType)?.Name}  [{c.Confidence}]" + (differs ? "" : "  (already set)");
    }
    partial void OnSelectedTargetTypeChanged(TargetTypeOption? value) => UpdateSuggestionButton();

    private PeriodPreset? SuggestedPresetOption(VariableClassifierService.Classification c) =>
        Presets.FirstOrDefault(p => c.SuggestedPreset.Length > 0 && p.Name.StartsWith(c.SuggestedPreset, StringComparison.OrdinalIgnoreCase));
    private TargetTypeOption? SuggestedTargetTypeOption(VariableClassifierService.Classification c) =>
        TargetTypes.FirstOrDefault(t => c.SuggestedTargetType.Length > 0 && t.Name.StartsWith(c.SuggestedTargetType, StringComparison.OrdinalIgnoreCase));

    // ── #68 aperiodic ────────────────────────────────────────────────────────────────
    private void RunAperiodic(double[] jd, double[] mag, double[] err)
    {
        try
        {
            var a = AperiodicAnalysisService.Analyze(jd, mag, err);
            _aperiodic = a;
            HasAperiodic = true;
            AperiodicVerdict = (a.IsVariable ? "" : "✓ ") + a.Verdict;
            AperiodicStats =
                $"N = {a.NPoints}, baseline {a.BaselineDays:0.#} d\n" +
                $"Weighted mean {a.WeightedMean:0.000}  median {a.Median:0.000}  RMS {a.Rms:0.000}  robust σ {a.Mad:0.000} mag\n" +
                $"Brightest {a.Brightest:0.000}  faintest {a.Faintest:0.000}  5–95% range {a.Range5to95:0.000} mag\n" +
                $"Mean error {a.MeanError:0.000}  intrinsic σ {a.IntrinsicSigma:0.000}  χ²/dof {a.Chi2Red:0.00}  p {MultiFrequencyService.Fmt(a.PVariable)}\n" +
                $"von Neumann η {a.VonNeumannEta:0.00} (≈2 = uncorrelated noise, ≪2 = smooth, time-correlated variation)\n" +
                (!AperiodicAnalysisService.HasTimescale(a.VonNeumannEta)
                    ? "Timescale: none measurable (η ≈ 2: the scatter is uncorrelated from point to point)"
                    : $"Timescale: structure function {(double.IsFinite(a.SfTimescaleDays) ? $"{a.SfTimescaleDays:0.##} d" : "longer than the baseline")}" +
                      $", autocorrelation e-folding {(double.IsFinite(a.AcfEfoldDays) ? $"{a.AcfEfoldDays:0.##} d" : "n/a")}") +
                (a.Notes.Count > 0 ? "\n" + string.Join("\n", a.Notes.Select(s => "• " + s)) : "");
            AperiodicLightCurve = a.Jd.Select((j, i) => new PlotPoint(j, a.Mag[i])).ToList();
            var evPts = new List<PlotPoint>();
            foreach (var ev in a.Events)
                for (int i = 0; i < a.Jd.Length; i++)
                    if (a.Jd[i] >= ev.StartJd && a.Jd[i] <= ev.EndJd) evPts.Add(new PlotPoint(a.Jd[i], a.Mag[i]));
            AperiodicEventPoints = evPts;
            StructureFunctionPoints = a.SfLag.Select((l, i) => new PlotPoint(Math.Log10(l), a.SfValue[i])).ToList();
            AcfPoints = a.AcfLag.Select((l, i) => new PlotPoint(l, a.AcfValue[i])).ToList();
            EventRows.Clear();
            foreach (var ev in a.Events)
                EventRows.Add(new EventRowView(ev.Kind, ev.StartJd.ToString("F3", CultureInfo.InvariantCulture),
                    ev.EndJd.ToString("F3", CultureInfo.InvariantCulture), ev.PeakDeltaMag.ToString("+0.00;-0.00", CultureInfo.InvariantCulture),
                    ev.NPoints.ToString(CultureInfo.InvariantCulture)));
            HasEvents = EventRows.Count > 0;
        }
        catch (Exception ex)
        {
            HasAperiodic = false;
            Status = $"Aperiodic analysis failed: {ex.Message}";
        }
    }

    /// <summary>#68 — the analysis for the "Irregular / aperiodic" target type: no period search.</summary>
    private void AnalyzeAperiodicOnly()
    {
        var (jd, mag, err, _) = SelectedData();
        _result = null;
        HasResult = false;
        ClearDerived();
        _usedJd = jd; _usedMag = mag; _usedErr = err;
        RunAperiodic(jd, mag, err);
        if (_aperiodic is not null)
        {
            _classification = VariableClassifierService.Classify(
                FakeNonSignificant(), _aperiodic, BandLabel);
            ShowClassification(_classification);
            Status = $"Done (irregular / aperiodic analysis, no period search). {_aperiodic.NPoints} points.";
            LogResult("Irregular / aperiodic analysis", AperiodicVerdict + "\n" + AperiodicStats + "\n" + ClassificationText);
        }
    }

    // The classifier's aperiodic branch only reads Significant/Fap from the periodic result.
    private static PeriodAnalysisService.Result FakeNonSignificant() =>
        new(0, 0, 0, 0, double.NaN, double.NaN, double.NaN, double.NaN, "", "", double.NaN, double.NaN, double.NaN,
            double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, 0,
            double.NaN, double.NaN, false, 0, 0.01,
            new PeriodAnalysisService.Periodogram([], [], [], [], []),
            new PeriodAnalysisService.FourierModel(0, 0, 0, 0, 0, 0, 0, 0, [0], 0), [], [], []);

    // ── #67 multi-frequency ──────────────────────────────────────────────────────────
    /// <summary>Re-run button (after changing Max frequencies / Min S/N). Also runs automatically
    /// after every Analyze Period that finds a significant period.</summary>
    [RelayCommand]
    private Task FindFrequencies() => RunFindFrequenciesAsync(System.Threading.CancellationToken.None);

    private async Task RunFindFrequenciesAsync(System.Threading.CancellationToken ct)
    {
        if (_loaded is null) { MultiStatus = "Load files first."; return; }
        if (!(MaxPeriodDays > MinPeriodDays) || MinPeriodDays <= 0) { MultiStatus = "Set a valid Min/Max period first."; return; }
        var (jd, mag, err) = _usedJd is not null ? (_usedJd, _usedMag!, _usedErr!) : SelectedDataNoSrc();
        double T = jd.Max() - jd.Min();
        double fmin = 1.0 / Math.Min(MaxPeriodDays, Math.Max(T, MinPeriodDays * 2));
        double fmax = 1.0 / MinPeriodDays;
        double fPrimary = _result is { AdoptedPeriodD: > 0 } pr ? 1.0 / pr.AdoptedPeriodD : 0;
        var opt = new MultiFrequencyService.Options(fmin, fmax, MaxFrequencies: Math.Clamp(MaxFrequencies, 1, 40), MinSnr: MinSnr,
                                                    PrimaryFreq: fPrimary);
        LogAction(SettingsLine("Find Frequencies"));
        IsMultiRunning = true;
        MultiStatus = $"Prewhitening {jd.Length} points over {fmin:0.####}–{fmax:0.###} c/d (periods {MinPeriodDays:0.###}–{1 / fmin:0.##} d)…";
        try
        {
            var progress = new Progress<string>(s => MultiStatus = s);
            var r = await Task.Run(() => MultiFrequencyService.Analyze(jd, mag, err, opt, progress, ct), ct);
            _multi = r;
            FrequencyRows.Clear();
            var inv = CultureInfo.InvariantCulture;
            foreach (var f in r.Frequencies)
                FrequencyRows.Add(new FrequencyRowView($"f{f.Index}",
                    $"{f.FreqCd.ToString("F6", inv)} ± {f.FreqErr.ToString("0.0e+0", inv)}",
                    f.PeriodD.ToString("F7", inv),
                    $"{f.Amplitude.ToString("F4", inv)} ± {f.AmplitudeErr.ToString("F4", inv)}",
                    f.Phase.ToString("F3", inv), (double.IsNaN(f.Snr) ? "–" : f.Snr.ToString("F1", inv)), f.Label));
            MultiOriginalSpectrum = Thin(r.SpectrumFreqs, r.OriginalAmplitude);
            MultiResidualSpectrum = Thin(r.SpectrumFreqs, r.ResidualAmplitude);
            MultiMarker = r.Frequencies.Count > 0 ? r.Frequencies[0].FreqCd : null;
            HasMulti = true;
            MultiStatus = MultiSummary(r);
            LogResult("Multi-frequency analysis", MultiStatus + "\n" + string.Join("\n", r.Frequencies.Select(f =>
                $"f{f.Index}: {f.FreqCd:F6} c/d  P = {f.PeriodD:F7} d  A = {f.Amplitude:F4} ± {f.AmplitudeErr:F4}  S/N = {SnrText(f.Snr)}  {f.Label}")));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { MultiStatus = "Canceled."; HasMulti = false; throw; }
        catch (Exception ex) { MultiStatus = $"Multi-frequency analysis failed: {ex.Message}"; HasMulti = false; }
        finally { IsMultiRunning = false; }
    }

    /// <summary>The Find Frequencies summary. Built from the current Blazhko result too, so it is
    /// rebuilt when Check Blazhko finishes after Find Frequencies (the order of the two buttons
    /// doesn't matter).</summary>
    private string MultiSummary(MultiFrequencyService.Result r)
    {
        {
            // Sort the rows after f1 and its harmonics into what they are, so the summary doesn't
            // count nightly systematics or aliases as frequencies of the star.
            var further = r.Frequencies.Skip(1 + r.HarmonicCount).Where(f => !f.Label.StartsWith("slow change")).ToList();
            var nightly = further.Where(f => f.Label.Contains("nightly systematic")).ToList();
            var aliases = further.Where(f => f.Label.Contains("alias")).ToList();
            var indep   = further.Where(f => f.Label == "independent").ToList();
            var sides   = further.Where(f => f.Label.StartsWith("side peak")).ToList();
            var combos  = further.Except(nightly).Except(aliases).Except(indep).Except(sides).ToList();
            string Rows(List<MultiFrequencyService.Frequency> l) => string.Join(", ", l.Select(f => $"f{f.Index}"));
            var parts = new List<string>();
            if (indep.Count > 0)   parts.Add($"{indep.Count} further independent frequenc{(indep.Count == 1 ? "y" : "ies")} ({Rows(indep)}); check its amplitude and S/N before treating it as real");
            if (sides.Count > 0)   parts.Add($"{sides.Count} side peak(s) beside f1 or a harmonic ({Rows(sides)}): possible Blazhko or other modulation, not separate modes — run Check Blazhko");
            // The Blazhko check looks directly at f1 ± f_B; prewhitening takes the strongest remaining
            // peak each time and stops at the first that isn't significant, so it can stop before
            // reaching a weaker Blazhko side peak. Say so rather than leave the two results to disagree.
            if (sides.Count == 0 && _blazhko is { Detected: true } bz && _blazhkoRobust)
                parts.Add($"the Blazhko check found modulation (P_B = {bz.PB:0.##} d, side-peak S/N {Math.Max(bz.SnrPlus, bz.SnrMinus):0.0}) — " +
                          "not listed here because prewhitening takes the strongest remaining peak each time and stopped at one that wasn't significant before reaching the side peak");
            if (combos.Count > 0)  parts.Add($"{combos.Count} combination(s) ({Rows(combos)})");
            if (nightly.Count > 0) parts.Add($"{nightly.Count} nightly systematic(s) at ≈ whole c/d ({Rows(nightly)}), not the star");
            if (aliases.Count > 0) parts.Add($"{aliases.Count} daily alias(es) ({Rows(aliases)}), not the star");
            if (r.SlowCount > 0)   parts.Add($"{r.SlowCount} slow change(s) (zero-point drift or mean-brightness modulation)");
            string head = r.SearchedCount == 0 ? $"No significant frequency found ({r.StopReason})."
                : (indep.Count == 0 && combos.Count == 0
                    ? (sides.Count > 0 || (_blazhko is { Detected: true } && _blazhkoRobust) ? "One pulsation mode, modulated: " : "Monoperiodic: ")
                    : "") +
                  $"f1 = {r.Frequencies[0].FreqCd:F6} c/d (P = {r.Frequencies[0].PeriodD:F7} d)" +
                  (r.HarmonicCount > 0 ? $" with {r.HarmonicCount} harmonic(s)" : "") +
                  (parts.Count > 0 ? "; also " + string.Join("; ", parts) : "; no other significant frequency") +
                  $". Stopped: {r.StopReason}. Residual RMS {r.ResidualRms:0.0000} mag.";
            return head + (r.SearchedCount > 0 ? $" Phases are for A·sin(2π(f(t − T0) + φ)), T0 = JD {r.T0:F5}." : "")
               + (r.Notes is { Count: > 0 } ns ? "\n" + string.Join("\n", ns.Select(s => "• " + s)) : "");
        }
    }

    private static string SnrText(double s) => double.IsNaN(s) ? "–" : s.ToString("F1", CultureInfo.InvariantCulture);

    private (double[] Jd, double[] Mag, double[] Err) SelectedDataNoSrc() { var (j, m, e, _) = SelectedData(); return (j, m, e); }

    /// <summary>Downsamples a long spectrum for display, keeping each chunk's maximum (peaks survive).</summary>
    private static List<PlotPoint> Thin(double[] x, double[] y, int maxPts = 4000)
    {
        if (x.Length <= maxPts) return x.Select((v, i) => new PlotPoint(v, y[i])).ToList();
        int chunk = (int)Math.Ceiling(x.Length / (double)maxPts);
        var pts = new List<PlotPoint>();
        for (int s = 0; s < x.Length; s += chunk)
        {
            int e = Math.Min(x.Length, s + chunk), k = s;
            for (int i = s; i < e; i++) if (y[i] > y[k]) k = i;
            pts.Add(new PlotPoint(x[k], y[k]));
        }
        return pts;
    }

    /// <summary>True when the type suggestion is an RR Lyrae star at the adopted period (RRab or
    /// RRc) — not a pulsator found at twice its period, which would make the Blazhko check meaningless.</summary>
    private bool SuggestsRrLyrae =>
        _classification is { } c && (c.TypeName.Contains("(RRab)") || c.TypeName.Contains("(RRc)")) && !c.TypeName.Contains("2×");

    // ── #66 Blazhko ──────────────────────────────────────────────────────────────────
    /// <summary>Manual button. Runs automatically after Analyze Period when the type suggestion is
    /// an RR Lyrae star (RRab / RRc) — the only stars the Blazhko effect applies to.</summary>
    [RelayCommand]
    private Task CheckBlazhko() => RunBlazhkoAsync(System.Threading.CancellationToken.None);

    private async Task RunBlazhkoAsync(System.Threading.CancellationToken ct)
    {
        if (_result is null || _usedJd is null) { BlazhkoVerdict = "Run Analyze Period first (the Blazhko check starts from the adopted pulsation period)."; HasBlazhko = true; return; }
        double[] jd = _usedJd, mag = _usedMag!, err = _usedErr!;
        double p0 = _result.AdoptedPeriodD;
        LogAction(SettingsLine("Check for Blazhko") + $" · pulsation period {p0:F7} d");
        IsBlazhkoRunning = true;
        BlazhkoVerdict = "Checking for Blazhko modulation…"; BlazhkoDetails = ""; HasBlazhko = true;
        try
        {
            // Robustness: night-to-night zero-point differences are the main systematic in
            // multi-night ground-based data, and they are not white noise, so the analytic FAP alone
            // can over-claim. When the data have several nights, run the check both with and without
            // per-night zero-point alignment and call it "detected" only if both agree on P_B.
            double[]? otherMag = null; string otherLabel = "";
            if (_loaded is not null)
            {
                var (sjd, smag, serr, src) = SelectedData();
                if (sjd.Length == jd.Length)
                {
                    var seg = SeasonalDataService.BuildSegments(sjd, src, _loaded.SourceFiles, out var segs);
                    if (segs.Count >= 2)
                    {
                        if (_lastAlignment is not null) { otherMag = smag; otherLabel = "without zero-point alignment"; }
                        else
                        {
                            var al = SeasonalDataService.AlignZeroPoints(sjd, smag, serr, seg, segs, p0);
                            if (al.SegmentsFitted >= 2) { otherMag = al.AlignedMag; otherLabel = "with night-to-night zero-point alignment"; }
                        }
                    }
                }
            }
            var b = await Task.Run(() => BlazhkoService.Analyze(jd, mag, err, p0, null, ct), ct);
            BlazhkoService.Result? b2 = otherMag is null ? null : await Task.Run(() => BlazhkoService.Analyze(jd, otherMag, err, p0, null, ct), ct);
            _blazhko = b;
            bool robust = b.Detected && (b2 is null || (b2.Detected && Math.Abs(b2.FB - b.FB) < 1.5 / b.Baseline));
            _blazhkoRobust = robust;
            if (b.Detected && !robust)
                BlazhkoVerdict = $"Possible Blazhko modulation, P_B = {b.PB:0.##} d — NOT robust: " +
                                 (b2!.Detected ? $"{otherLabel} the best P_B is {b2.PB:0.##} d instead." : $"not significant {otherLabel}.") +
                                 " Night-to-night calibration differences can create side peaks; more nights (or better-matched calibration) are needed to confirm.";
            else if (!b.Detected && b2 is { Detected: true })
                BlazhkoVerdict = $"No robust Blazhko detection: {b.Verdict.Replace("No significant Blazhko modulation", "not significant as analyzed")}; {otherLabel} a candidate appears at P_B = {b2.PB:0.##} d, so the evidence is inconclusive.";
            else
                BlazhkoVerdict = (robust ? "✓ " : "") + b.Verdict + (robust && b2 is not null ? $" (confirmed {otherLabel}: P_B = {b2.PB:0.##} d)" : "");
            var sb = new StringBuilder();
            sb.AppendLine($"Pulsation f0 = {b.F0:F6} c/d (P0 = {b.P0:F6} d); baseline {b.Baseline:0.#} d; Blazhko periods searched {1 / b.FBMaxSearched:0.#}–{1 / b.FBMinSearched:0.#} d.");
            if (double.IsFinite(b.FB))
            {
                sb.AppendLine($"Side peaks at f0 ± f_B: A₊ = {b.APlus:0.0000} (S/N {b.SnrPlus:0.0}), A₋ = {b.AMinus:0.0000} (S/N {b.SnrMinus:0.0}) mag; asymmetry Q = {b.Asymmetry:+0.00;-0.00}; FAP {MultiFrequencyService.Fmt(b.Fap)}.");
                if (b.Detected && double.IsFinite(b.AmplitudeModulation))
                    sb.AppendLine($"Across the Blazhko cycle: pulsation amplitude varies by {b.AmplitudeModulation:0.000} mag, phase by {b.PhaseModulationCycles:0.000} cycles ({b.Bins.Count} Blazhko-phase bins).");
                if (b.SidePeaks is { Count: > 0 } sps)
                {
                    sb.AppendLine("Side peaks by harmonic (amplitude mag, S/N):  k·f0 − f_B        k·f0 + f_B");
                    foreach (var s in sps)
                        sb.AppendLine($"   {(s.K == 1 ? "f0 " : $"{s.K}f0")}                                        {s.AMinus:0.0000} ({s.SnrMinus,4:0.0})    {s.APlus:0.0000} ({s.SnrPlus,4:0.0})");
                    int triplets = sps.Count(s => s.SnrPlus >= 4 && s.SnrMinus >= 4);
                    int any = sps.Count(s => s.SnrPlus >= 4 || s.SnrMinus >= 4);
                    sb.AppendLine($"   → {any} of {sps.Count} harmonics show a side peak at S/N ≥ 4; {triplets} a full triplet (both sides).");
                }
                if (b.Detected && double.IsFinite(b.BlazhkoEpochJd))
                    sb.AppendLine($"Blazhko ephemeris (largest pulsation amplitude): JD {b.BlazhkoEpochJd:F2} + {b.PB:0.##} × E  — from {b.Bins.Count} Blazhko-phase bins, so approximate.");
            }
            foreach (var n in b.Notes) sb.AppendLine("• " + n);
            BlazhkoDetails = sb.ToString().TrimEnd();
            BlazhkoResidualSpectrum = b.ResidualOffsets.Select((o, i) => new PlotPoint(o, b.ResidualAmpAtF0[i])).ToList();
            BlazhkoMarker = double.IsFinite(b.FB) ? b.FB : null;
            BlazhkoMarkerMinus = double.IsFinite(b.FB) ? -b.FB : null;
            HasBlazhkoBins = b.Detected && b.Bins.Count >= 3;
            BlazhkoAmplitudePoints = HasBlazhkoBins ? b.Bins.Select(x => new PlotPoint(x.BlazhkoPhase, x.Amplitude)).ToList() : null;
            BlazhkoPhasePoints = HasBlazhkoBins ? b.Bins.Select(x => new PlotPoint(x.BlazhkoPhase, x.PhaseShiftCycles)).ToList() : null;
            // light curve in each Blazhko-phase group (phase 0 = maximum light of the mean curve)
            BlazhkoWaveform = HasBlazhkoBins
                ? b.Bins.Where(x => x.CurveMag is not null).Select((x, i) => new PlotSeries(
                      $"Blazhko phase {x.BlazhkoPhase:0.00} (N={x.N})",
                      MultiSeriesPlotControl.Palette[i % MultiSeriesPlotControl.Palette.Length],
                      x.CurveMag!.Select((m, s) => new PlotPoint((double)s / BlazhkoService.CurveSamples, m)).ToList())).ToList()
                : null;
            BlazhkoR21Points = HasBlazhkoBins ? b.Bins.Where(x => double.IsFinite(x.R21)).Select(x => new PlotPoint(x.BlazhkoPhase, x.R21)).ToList() : null;
            BlazhkoPhi31Points = HasBlazhkoBins ? b.Bins.Where(x => double.IsFinite(x.Phi31)).Select(x => new PlotPoint(x.BlazhkoPhase, x.Phi31)).ToList() : null;
            if (HasBlazhkoBins)
                sb.AppendLine("Per Blazhko phase:  phase   N    amplitude  mag at max  R21    φ31\n" + string.Join("\n", b.Bins.Select(x =>
                    $"                    {x.BlazhkoPhase:0.00}  {x.N,4}   {x.Amplitude:0.000}      {x.MaxMag:0.000}     {x.R21:0.00}   {x.Phi31:0.00}")));
            BlazhkoDetails = sb.ToString().TrimEnd();

            // times of maximum light and their O−C (independent of the frequency method)
            ComputeMaxima(jd, mag, err);

            LogResult("Blazhko check", BlazhkoVerdict + "\n" + BlazhkoDetails +
                (b2 is null ? "" : $"\nSecond analysis ({otherLabel}): {b2.Verdict}; best P_B {b2.PB:0.##} d, side-peak S/N +{b2.SnrPlus:0.0} / -{b2.SnrMinus:0.0}") +
                (HasMaxima ? "\n" + MaximaText : ""));
            // Find Frequencies already run on this data: bring its summary in line with this result.
            if (_multi is not null && HasMulti && !IsMultiRunning)
            {
                var updated = MultiSummary(_multi);
                if (updated != MultiStatus)
                {
                    MultiStatus = updated;
                    LogResult("Multi-frequency summary (updated after the Blazhko check)", updated.Split('\n')[0]);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { BlazhkoVerdict = "Canceled."; throw; }
        catch (Exception ex) { BlazhkoVerdict = $"Blazhko check failed: {ex.Message}"; }
        finally { IsBlazhkoRunning = false; }
    }

    /// <summary>Times of maximum light vs the Period Analysis ephemeris. Plotted against Blazhko
    /// phase when modulation was detected (a Blazhko star shows a wave there), else against time.</summary>
    private void ComputeMaxima(double[] jd, double[] mag, double[] err)
    {
        HasMaxima = false; _maxima = null;
        if (_result is not { AdoptedPeriodD: > 0 } r || !double.IsFinite(r.EpochMaxLightJd)) return;
        var mx = MaximaTimingService.Find(jd, mag, err, r.AdoptedPeriodD, r.EpochMaxLightJd);
        _maxima = mx;
        if (mx.Count == 0)
        {
            MaximaText = "Times of maximum: no cycle covered maximum light well enough to time it (need data on both sides of the peak within one night).";
            HasMaxima = true;
            MaximaOcPoints = MaximaMagPoints = null; MaximaOcErrors = null;
            return;
        }
        bool byBlazhko = _blazhko is { Detected: true } bz && _blazhkoRobust && double.IsFinite(bz.FB) && double.IsFinite(bz.Jd0);
        double X(MaximaTimingService.Maximum m)
        {
            if (!byBlazhko) return m.TimeJd - 2460000;
            double psi = (m.TimeJd - _blazhko!.Jd0) * _blazhko.FB; return psi - Math.Floor(psi);
        }
        MaximaXLabel = byBlazhko ? "Blazhko phase" : "JD − 2460000";
        MaximaOcPoints = mx.Select(m => new PlotPoint(X(m), m.OC)).ToList();
        MaximaOcErrors = mx.Select(m => double.IsFinite(m.TimeErr) ? m.TimeErr : 0).ToList();
        MaximaMagPoints = mx.Select(m => new PlotPoint(X(m), m.Mag)).ToList();
        double rmsOc = Math.Sqrt(mx.Average(m => m.OC * m.OC));
        MaximaText = $"Times of maximum: {mx.Count} cycle(s) timed. O−C against Epoch(max) JD {r.EpochMaxLightJd:F4} + {r.AdoptedPeriodD:F7} × E: " +
                     $"{mx.Min(m => m.OC):+0.0000;-0.0000} to {mx.Max(m => m.OC):+0.0000;-0.0000} d (rms {rmsOc:0.0000} d = {rmsOc / r.AdoptedPeriodD:0.000} in phase); " +
                     $"magnitude at maximum {mx.Min(m => m.Mag):0.000} to {mx.Max(m => m.Mag):0.000}." +
                     (byBlazhko ? " Plotted against Blazhko phase: a wave in both is the Blazhko signature, found independently of the frequency method."
                                : " Plotted against time: a wave means modulation, a curve a slow period change.");
        HasMaxima = true;
    }

    // ── Comparison with published values (VSX) ───────────────────────────────────────
    [ObservableProperty] private string _publishedText = "";
    [ObservableProperty] private bool _hasPublished;
    [ObservableProperty] private string _publishedUrl = "";
    private int _publishedRequest;

    /// <summary>Looks the target up in VSX (which includes the GCVS) and compares period,
    /// amplitude, brightness range, type and timing of maximum with this result. Runs after every
    /// analysis; a VSX outage only leaves a note.</summary>
    private async Task ComparePublishedAsync(PeriodAnalysisService.Result r)
    {
        int req = ++_publishedRequest;
        string name = _loadedTargetName ?? "";
        HasPublished = true; PublishedUrl = "";
        if (name.Length == 0) { PublishedText = "No target name in the loaded files, so it can't be looked up in VSX."; return; }
        PublishedText = $"Looking up {name} in VSX…";
        try
        {
            var v = await PublishedComparisonService.LookupAsync(name);
            if (req != _publishedRequest) return;   // a newer analysis started meanwhile
            if (v is null) { PublishedText = $"{name} was not found in VSX (or VSX didn't answer)."; return; }
            double bright = ModelOverlay is { Count: > 0 } mo ? mo.Min(p => p.Y) : r.MeanV - r.Amplitude / 2;
            double faint  = ModelOverlay is { Count: > 0 } mo2 ? mo2.Max(p => p.Y) : r.MeanV + r.Amplitude / 2;
            PublishedText = PublishedComparisonService.Compare(v, r.AdoptedPeriodD, r.PErrRescaledD, r.Amplitude,
                bright, faint, r.EpochMaxLightJd, BandLabel, _classification?.TypeName);
            PublishedUrl = v.Url;
            LogResult("Comparison with VSX", PublishedText + "\n" + v.Url);
        }
        catch (Exception ex)
        {
            if (req == _publishedRequest) PublishedText = $"VSX lookup failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenPublished()
    {
        if (string.IsNullOrEmpty(PublishedUrl)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(PublishedUrl) { UseShellExecute = true }); }
        catch (Exception ex) { Status = $"Couldn't open the browser: {ex.Message}"; }
    }

    // ── Session log ──────────────────────────────────────────────────────────────────
    /// <summary>Writes a period-analysis result block to the session log (Tools → Diagnostics),
    /// one "[PeriodAnalysis]" line per text line, so every result is kept even if it isn't saved.</summary>
    private void LogResult(string heading, string text)
    {
        string who = string.IsNullOrWhiteSpace(_loadedTargetName) ? "" : _loadedTargetName + ": ";
        SessionLogService.Write($"[PeriodAnalysis] ── {who}{heading} ──");
        foreach (var line in text.Replace("\r", "").Split('\n'))
            if (!string.IsNullOrWhiteSpace(line)) SessionLogService.Write($"[PeriodAnalysis]   {line.TrimEnd()}");
    }

    // ── Save: extra sections + frequency table CSV ───────────────────────────────────
    private string AdvancedSummary()
    {
        var sb = new StringBuilder();
        if (HasMultipleBands) sb.AppendLine($"Band analyzed : {BandLabel}");
        if (!string.IsNullOrWhiteSpace(AlignmentText)) sb.AppendLine(AlignmentText);
        if (!string.IsNullOrWhiteSpace(AliasText)) sb.AppendLine("Aliases       : " + AliasText);
        if (_classification is not null)
        {
            sb.AppendLine();
            sb.AppendLine(ClassificationText);
            sb.AppendLine(ClassificationReasons);
        }
        if (HasPublished && PublishedText.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Comparison with published values (AAVSO VSX)");
            foreach (var line in PublishedText.Split('\n')) sb.AppendLine("  " + line.TrimEnd());
            if (PublishedUrl.Length > 0) sb.AppendLine("  " + PublishedUrl);
        }
        if (_multi is not null)
        {
            sb.AppendLine();
            sb.AppendLine("Multi-frequency analysis (iterative prewhitening)");
            sb.AppendLine($"  T0 = JD {_multi.T0:F5}; model A·sin(2π(f(t−T0)+φ)); residual RMS {_multi.ResidualRms:0.0000} mag; stop: {_multi.StopReason}");
            foreach (var f in _multi.Frequencies)
                sb.AppendLine($"  f{f.Index}: {f.FreqCd:F6} ± {f.FreqErr:0.0e+0} c/d  P = {f.PeriodD:F7} d  A = {f.Amplitude:F4} ± {f.AmplitudeErr:F4}  φ = {f.Phase:F3}  S/N = {SnrText(f.Snr)}  {f.Label}");
        }
        if (_blazhko is not null)
        {
            sb.AppendLine();
            sb.AppendLine("Blazhko check");
            sb.AppendLine("  " + BlazhkoVerdict);
            foreach (var line in BlazhkoDetails.Split('\n')) sb.AppendLine("  " + line.TrimEnd());
        }
        if (_aperiodic is not null)
        {
            sb.AppendLine();
            sb.AppendLine("Irregular / aperiodic analysis");
            sb.AppendLine("  " + AperiodicVerdict);
            foreach (var line in AperiodicStats.Split('\n')) sb.AppendLine("  " + line.TrimEnd());
            foreach (var ev in _aperiodic.Events)
                sb.AppendLine($"  {ev.Kind}: JD {ev.StartJd:F3}–{ev.EndJd:F3}, peak {ev.PeakDeltaMag:+0.00;-0.00} mag at JD {ev.PeakJd:F3}, {ev.NPoints} points");
        }
        return sb.ToString();
    }

    private void SaveFrequencyCsv(string path)
    {
        if (_multi is null || _multi.Frequencies.Count == 0) return;
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine($"# T0 (JD) = {_multi.T0.ToString("F5", inv)}; model A*sin(2*pi*(f*(t-T0)+phase))");
        sb.AppendLine("index,freq_cd,freq_err,period_d,amplitude_mag,amplitude_err,phase,snr,fap,label");
        foreach (var f in _multi.Frequencies)
            sb.AppendLine(string.Join(",", f.Index, f.FreqCd.ToString("F7", inv), f.FreqErr.ToString("E2", inv), f.PeriodD.ToString("F8", inv),
                f.Amplitude.ToString("F5", inv), f.AmplitudeErr.ToString("F5", inv), f.Phase.ToString("F4", inv), (double.IsNaN(f.Snr) ? "" : f.Snr.ToString("F2", inv)),
                double.IsNaN(f.Fap) ? "" : f.Fap.ToString("E2", inv), f.Label));
        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>Save Results: the Blazhko, multi-frequency and times-of-maximum plots (PNG) and the
    /// data behind them (CSV), for whatever has been run. Returns how many files were written.</summary>
    private int SaveAdvancedFiles(string dir, string safe, string ts, string name, string yLabel)
    {
        var inv = CultureInfo.InvariantCulture;
        int n = 0;
        string F(string kind, string ext) => Path.Combine(dir, $"{safe}_PeriodAnalysis_{kind}_{ts}.{ext}");
        string D(double v, string fmt) => double.IsFinite(v) ? v.ToString(fmt, inv) : "";

        if (_multi is not null && MultiOriginalSpectrum is { Count: > 0 })
        {
            PlotExportService.ExportChartPng(F("multifreq_spectrum", "png"), MultiOriginalSpectrum, $"{name} — amplitude spectrum (dashed = f1)",
                "Frequency (cycles/day)", "Amplitude (mag)", markerX: MultiMarker); n++;
            if (MultiResidualSpectrum is { Count: > 0 })
            { PlotExportService.ExportChartPng(F("multifreq_residual", "png"), MultiResidualSpectrum, $"{name} — residual spectrum after all significant frequencies", "Frequency (cycles/day)", "Amplitude (mag)"); n++; }
        }

        if (_blazhko is { } b)
        {
            if (BlazhkoResidualSpectrum is { Count: > 0 })
            {
                PlotExportService.ExportChartPng(F("blazhko_spectrum", "png"), BlazhkoResidualSpectrum, $"{name} — residual spectrum around f0 (dashed = ±f_B)",
                    "f − f0 (cycles/day)", "Amplitude (mag)", markerX: BlazhkoMarker, markerX2: BlazhkoMarker is { } bm ? -bm : null); n++;
                var sb = new StringBuilder("offset_cd,amplitude_mag\n");
                foreach (var p in BlazhkoResidualSpectrum) sb.AppendLine($"{p.X.ToString("F6", inv)},{p.Y.ToString("F6", inv)}");
                File.WriteAllText(F("blazhko_spectrum", "csv"), sb.ToString()); n++;
            }
            if (b.SidePeaks is { Count: > 0 })
            {
                var sb = new StringBuilder($"# f0 = {D(b.F0, "F7")} c/d, f_B = {D(b.FB, "F7")} c/d (P_B = {D(b.PB, "F3")} d); amplitudes from the spectrum with only the pulsation removed\n");
                sb.AppendLine("harmonic,a_minus_mag,snr_minus,a_plus_mag,snr_plus");
                foreach (var s in b.SidePeaks) sb.AppendLine($"{s.K},{D(s.AMinus, "F5")},{D(s.SnrMinus, "F2")},{D(s.APlus, "F5")},{D(s.SnrPlus, "F2")}");
                File.WriteAllText(F("blazhko_sidepeaks", "csv"), sb.ToString()); n++;
            }
            if (HasBlazhkoBins)
            {
                var sb = new StringBuilder($"# Blazhko phase = frac((JD - {D(b.Jd0, "F5")}) * {D(b.FB, "F7")}); Blazhko epoch (largest amplitude) JD {D(b.BlazhkoEpochJd, "F3")}\n");
                sb.AppendLine("blazhko_phase,n_points,amplitude_mag,phase_shift_cycles,mean_mag,mag_at_max,mag_at_min,r21,phi31_rad");
                foreach (var x in b.Bins)
                    sb.AppendLine($"{D(x.BlazhkoPhase, "F3")},{x.N},{D(x.Amplitude, "F4")},{D(x.PhaseShiftCycles, "F4")},{D(x.MeanMag, "F4")},{D(x.MaxMag, "F4")},{D(x.MinMag, "F4")},{D(x.R21, "F3")},{D(x.Phi31, "F3")}");
                File.WriteAllText(F("blazhko_bins", "csv"), sb.ToString()); n++;
                if (BlazhkoAmplitudePoints is { Count: > 0 }) { PlotExportService.ExportChartPng(F("blazhko_amplitude", "png"), BlazhkoAmplitudePoints, $"{name} — pulsation amplitude vs Blazhko phase", "Blazhko phase", "Amplitude (mag)"); n++; }
                if (BlazhkoPhasePoints is { Count: > 0 }) { PlotExportService.ExportChartPng(F("blazhko_phaseshift", "png"), BlazhkoPhasePoints, $"{name} — pulsation phase shift vs Blazhko phase", "Blazhko phase", "Phase shift (cycles)"); n++; }
                if (BlazhkoR21Points is { Count: > 0 }) { PlotExportService.ExportChartPng(F("blazhko_R21", "png"), BlazhkoR21Points, $"{name} — R21 vs Blazhko phase", "Blazhko phase", "R21"); n++; }
                if (BlazhkoPhi31Points is { Count: > 0 }) { PlotExportService.ExportChartPng(F("blazhko_phi31", "png"), BlazhkoPhi31Points, $"{name} — φ31 vs Blazhko phase", "Blazhko phase", "φ31 (rad)"); n++; }
                if (BlazhkoWaveform is { Count: > 0 })
                {
                    PlotExportService.ExportMultiSeriesPng(F("blazhko_waveform", "png"), BlazhkoWaveform,
                        $"{name} — light curve in each Blazhko phase (P_B = {b.PB:0.##} d)", "Pulsation phase (0 = mean maximum light)", yLabel); n++;
                    var sb2 = new StringBuilder("pulsation_phase," + string.Join(",", b.Bins.Select(x => $"mag_bphase_{x.BlazhkoPhase.ToString("F2", inv)}")) + "\n");
                    for (int s = 0; s < BlazhkoService.CurveSamples; s++)
                        sb2.AppendLine(((double)s / BlazhkoService.CurveSamples).ToString("F2", inv) + "," +
                                       string.Join(",", b.Bins.Select(x => x.CurveMag is { } c ? c[s].ToString("F4", inv) : "")));
                    File.WriteAllText(F("blazhko_waveform", "csv"), sb2.ToString()); n++;
                }
            }
        }

        if (_maxima is { Count: > 0 } mx && _result is { } r)
        {
            var sb = new StringBuilder($"# ephemeris: Epoch(max) JD {r.EpochMaxLightJd.ToString("F5", inv)} + {r.AdoptedPeriodD.ToString("F7", inv)} * E\n");
            bool bz = _blazhko is { Detected: true } && _blazhkoRobust && double.IsFinite(_blazhko.FB);
            sb.AppendLine("cycle_E,time_max_jd,time_err_d,mag_at_max,o_minus_c_d,n_points" + (bz ? ",blazhko_phase" : ""));
            foreach (var m in mx)
            {
                string extra = "";
                if (bz) { double psi = (m.TimeJd - _blazhko!.Jd0) * _blazhko.FB; extra = "," + (psi - Math.Floor(psi)).ToString("F3", inv); }
                sb.AppendLine($"{m.Cycle},{m.TimeJd.ToString("F5", inv)},{D(m.TimeErr, "F5")},{m.Mag.ToString("F4", inv)},{m.OC.ToString("F5", inv)},{m.N}{extra}");
            }
            File.WriteAllText(F("maxima_OC", "csv"), sb.ToString()); n++;
            if (MaximaOcPoints is { Count: > 0 })
            { PlotExportService.ExportChartPng(F("maxima_OC", "png"), MaximaOcPoints, $"{name} — O−C of maximum light", MaximaXLabel, "O−C (d)", drawLine: false, yErrors: MaximaOcErrors); n++; }
            if (MaximaMagPoints is { Count: > 0 })
            { PlotExportService.ExportChartPng(F("maxima_mag", "png"), MaximaMagPoints, $"{name} — magnitude at maximum light", MaximaXLabel, yLabel, drawLine: false, invertY: true); n++; }
        }
        return n;
    }
}
