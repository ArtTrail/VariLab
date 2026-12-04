using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>
/// Photometry tab — runs multi-frame differential photometry (target + Stone
/// ensemble comps) across every frame in the input directory, sigma-clips
/// outlier frames, and combines comps into a weighted-median light curve.
/// </summary>
public partial class PhotometryViewModel : ViewModelBase
{
    private readonly DataViewModel      _data;
    private readonly CompStarsViewModel _compStars;
    private CancellationTokenSource?    _cts;

    /// <summary>Set by BatchRunService so its own Cancel button can interrupt whichever target
    /// is currently running here, not just take effect at the next target boundary — see the
    /// matching property on CompStarsViewModel for the full rationale.</summary>
    public CancellationToken? ExternalCancellationToken { get; set; }

    /// <summary>Issue #34 — pre-run Sensor/Detector confirmation. Wired by the view to a dialog;
    /// null (e.g. a headless caller) skips the popup. Returns false to abort the run.</summary>
    public Func<SensorSettingsService.RunSummary, Task<bool>>? ConfirmSensorSettingsAsync { get; set; }

    public PhotometryViewModel(DataViewModel data, CompStarsViewModel compStars)
    {
        _data      = data;
        _compStars = compStars;

        // Issue #72 — restore the last-used aperture sizing (Auto unless the user chose Manual).
        var cfg = ConfigService.Current;
        _loadingSizing        = true;
        ApertureManual        = cfg.ApertureManual;
        ApertureMultiplier    = cfg.ApertureMultiplier > 0 ? cfg.ApertureMultiplier : PhotometryService.DefaultApertureMultiplier;
        AnnulusFollowsAperture = cfg.AnnulusFollowsAperture;
        AnnulusInnerX         = cfg.AnnulusInnerX > 0 ? cfg.AnnulusInnerX : 3.0 / 1.7;
        AnnulusOuterX         = cfg.AnnulusOuterX > 0 ? cfg.AnnulusOuterX : 5.0 / 1.7;
        _loadingSizing        = false;
        UpdateSizingPreview();
    }

    // ── Issue #72: aperture sizing (Auto default, Manual override) ─────────────────────
    private bool _loadingSizing;

    /// <summary>false = Auto (original sizing, 1.7x reference FWHM); true = Manual multiplier.</summary>
    [ObservableProperty] private bool   _apertureManual;
    /// <summary>Aperture radius as a multiple of the reference-frame comp-median FWHM.</summary>
    [ObservableProperty] private double _apertureMultiplier = PhotometryService.DefaultApertureMultiplier;
    /// <summary>true = sky annulus scales with the aperture (recommended); false = Advanced inner/outer.</summary>
    [ObservableProperty] private bool   _annulusFollowsAperture = true;
    /// <summary>Advanced: annulus inner/outer radius as multiples of the aperture radius.</summary>
    [ObservableProperty] private double _annulusInnerX = 3.0 / 1.7;
    [ObservableProperty] private double _annulusOuterX = 5.0 / 1.7;

    /// <summary>The reference FWHM measured by the most recent Aperture run (px), used to preview
    /// what a Manual multiplier means in pixels before the next run. Null before any run.</summary>
    [ObservableProperty] private double? _lastSizingFwhmPx;
    /// <summary>Live preview of the sizing in pixels, from the last run's reference FWHM.</summary>
    [ObservableProperty] private string _sizingPreview = "";
    /// <summary>What the most recent Aperture run actually used (sizing mode + px), for exports.</summary>
    [ObservableProperty] private string _lastSizingSummary = "";
    /// <summary>Non-empty when the last Aperture run used the clipped-mean sky (quantized sky).</summary>
    [ObservableProperty] private string _lastSkyNote = "";

    /// <summary>The sizing the next Aperture run will use.</summary>
    public PhotometryService.ApertureSizing CurrentSizing() =>
        !ApertureManual
            ? PhotometryService.ApertureSizing.Auto
            : new PhotometryService.ApertureSizing(true, ApertureMultiplier, AnnulusFollowsAperture,
                                                   AnnulusInnerX, AnnulusOuterX);

    partial void OnApertureManualChanged(bool value)         => SizingChanged();
    partial void OnApertureMultiplierChanged(double value)   => SizingChanged();
    partial void OnAnnulusFollowsApertureChanged(bool value) => SizingChanged();
    partial void OnAnnulusInnerXChanged(double value)        => SizingChanged();
    partial void OnAnnulusOuterXChanged(double value)        => SizingChanged();
    partial void OnLastSizingFwhmPxChanged(double? value)    => UpdateSizingPreview();

    /// <summary>false for the headless Batch Process graph: a target's saved sizing is applied to
    /// it without overwriting the Photometry tab's remembered (Settings) sizing.</summary>
    public bool PersistSizing { get; set; } = true;

    // ── Batch Process (Manual mode) ──────────────────────────────────────────────────────
    [ObservableProperty] private string _batchConfigText = "";
    public bool IsBatchConfiguring => !string.IsNullOrEmpty(BatchConfigText);
    partial void OnBatchConfigTextChanged(string value) => OnPropertyChanged(nameof(IsBatchConfiguring));
    public Action? SavePhotometryToBatchRequested { get; set; }

    [RelayCommand]
    private void SavePhotometryToBatch()
    {
        if (!IsAperture && !IsPsfFit) { Status = "Check at least one of Aperture / PSF Fit before saving."; return; }
        SavePhotometryToBatchRequested?.Invoke();
    }

    public BatchSetupService.PhotometrySnapshot TakeBatchSnapshot() =>
        new(IsAperture, IsPsfFit, ApertureManual, ApertureMultiplier, AnnulusFollowsAperture, AnnulusInnerX, AnnulusOuterX);

    public void ApplyBatchSnapshot(BatchSetupService.PhotometrySnapshot s)
    {
        IsAperture = s.IsAperture; IsPsfFit = s.IsPsfFit;
        ApertureMultiplier = s.ApertureMultiplier;
        AnnulusInnerX = s.AnnulusInnerX; AnnulusOuterX = s.AnnulusOuterX;
        AnnulusFollowsAperture = s.AnnulusFollowsAperture;
        ApertureManual = s.ApertureManual;
    }

    private void SizingChanged()
    {
        UpdateSizingPreview();
        if (_loadingSizing || !PersistSizing) return;
        var cfg = ConfigService.Current;
        cfg.ApertureManual         = ApertureManual;
        cfg.ApertureMultiplier     = ApertureMultiplier;
        cfg.AnnulusFollowsAperture = AnnulusFollowsAperture;
        cfg.AnnulusInnerX          = AnnulusInnerX;
        cfg.AnnulusOuterX          = AnnulusOuterX;
        ConfigService.Save();
    }

    private void UpdateSizingPreview()
    {
        var sizing = CurrentSizing();
        if (LastSizingFwhmPx is not > 0)
        {
            SizingPreview = ApertureManual
                ? $"Aperture = {ApertureMultiplier:0.##} x reference FWHM (measured at the start of the run)."
                : "Auto: aperture = 1.7 x reference FWHM, annulus = 3x / 5x FWHM (measured at the start of the run).";
            return;
        }
        var (ap, ai, ao) = PhotometryService.ComputeApertureSizes(LastSizingFwhmPx, sizing);
        SizingPreview = $"With the last run's reference FWHM ({LastSizingFwhmPx:F2} px): aperture {ap:F1} px, " +
                        $"annulus {ai:F1}-{ao:F1} px";
    }

    /// <summary>Issue #73 — set by the view to open the Aperture Sweep window.</summary>
    public Action<ApertureSweepViewModel>? OpenApertureSweepFunc { get; set; }

    /// <summary>Issue #73 — opens the Aperture Sweep for the current dataset, using exactly the
    /// target position (incl. #61 proper-motion correction) and comp list a normal run would use.</summary>
    [RelayCommand]
    private void OpenApertureSweep()
    {
        if (OpenApertureSweepFunc is null) return;
        if (!CoordinateParser.TryParseRa(_data.TargetRaText, out var ra) ||
            !CoordinateParser.TryParseDec(_data.TargetDecText, out var dec))
        {
            Status = "Aperture Sweep: enter target RA/Dec on the Data tab first.";
            return;
        }
        var comps = _compStars.Rows
            .Where(r => r.Selected && r.IsIncluded && r.Source is not null)
            .Select(r => new PhotometryService.CompStarRef(
                r.Source!.Ra, r.Source.Dec, r.Source.Mag, $"{r.Label} ({r.Source.CatalogSource})"))
            .ToList();
        if (comps.Count < 2)
        {
            Status = "Aperture Sweep: run Comp Stars first (needs at least 2 comparison stars).";
            return;
        }
        if (_compStars.TargetRaCorrected is { } corrRa && _compStars.TargetDecCorrected is { } corrDec)
        {
            ra = corrRa;
            dec = corrDec;
        }
        var vm = new ApertureSweepViewModel(_data.InputDirectory, ra, dec, comps, _data.TargetName, _data.FilterCode,
            AnnulusFollowsAperture, AnnulusInnerX, AnnulusOuterX,
            applyMultiplier: m =>
            {
                if (double.IsNaN(m)) { ApertureManual = false; return; }
                ApertureMultiplier = m;
                ApertureManual = true;
            });
        OpenApertureSweepFunc(vm);
    }

    /// <summary>Unattended Aperture Sweep (Batch / Automator): measures the target and comps at each
    /// multiplier (plus Auto), picks a size with ApertureSweepService.PickBest, writes the sweep table
    /// as CSV into <paramref name="csvDir"/> (if given), and sets this tab's sizing to the chosen size.
    /// Returns a one-line summary, or null when no size could be chosen (sizing left unchanged).</summary>
    public async Task<string?> AutoSweepAsync(IReadOnlyList<double> multipliers, IProgress<string>? progress,
        CancellationToken ct, string? csvDir = null)
    {
        if (!CoordinateParser.TryParseRa(_data.TargetRaText, out var ra) || !CoordinateParser.TryParseDec(_data.TargetDecText, out var dec))
            return null;
        if (_compStars.TargetRaCorrected is { } cr && _compStars.TargetDecCorrected is { } cd) { ra = cr; dec = cd; }
        var comps = _compStars.Rows.Where(r => r.Selected && r.IsIncluded && r.Source is not null)
            .Select(r => new PhotometryService.CompStarRef(r.Source!.Ra, r.Source.Dec, r.Source.Mag, $"{r.Label} ({r.Source.CatalogSource})"))
            .ToList();
        if (comps.Count < 2) return null;
        var sizings = new List<PhotometryService.ApertureSizing> { PhotometryService.ApertureSizing.Auto };
        // 1.0 x FWHM is always measured: it is the level guard's reference (ApertureSweepService).
        sizings.AddRange(multipliers.Append(ApertureSweepService.GuardReferenceMultiplier).Distinct().OrderBy(m => m)
            .Select(m => new PhotometryService.ApertureSizing(true, m, AnnulusFollowsAperture, AnnulusInnerX, AnnulusOuterX)));
        var results = await PhotometryService.RunApertureSweepAsync(_data.InputDirectory, ra, dec, comps, sizings, progress, ct);
        var rows = sizings.Select((z, k) => ApertureSweepService.BuildRow(z, results[k])).ToList();
        if (csvDir is not null)
            try
            {
                Directory.CreateDirectory(csvDir);
                var safe = string.Concat(_data.TargetName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                File.WriteAllText(Path.Combine(csvDir, $"{safe}_ApertureSweep_{DateTime.Now:yyyyMMdd_HHmmss}.csv"),
                    ApertureSweepService.ToCsv(rows, _data.TargetName, _data.FilterCode));
            }
            catch { }
        var best = ApertureSweepService.PickBest(rows);
        var refMag = ApertureSweepService.GuardReferenceMag(rows);
        string table = string.Join("; ", rows.Select(r => $"{r.Sizing} {r.AperturePx:F1}px target p2p {r.Target?.PointToPointMag:0.0000} level {r.TargetMedianMag:0.000}" +
            (ApertureSweepService.FailsLevelGuard(r, refMag) ? " (excluded: level more than 0.10 mag off 1.0 × FWHM — neighbor light)" : "") +
            $" comps {r.CompMedianLinResid:0.0000} ({r.FramesUsed}/{r.FramesTotal})"));
        SessionLogService.Write($"[ApertureSweep] {_data.TargetName} (automatic): {table}");
        if (best is null) return null;
        if (best.IsAuto) ApertureManual = false;
        else { ApertureMultiplier = best.Multiplier; ApertureManual = true; }
        var excluded = rows.Where(r => ApertureSweepService.FailsLevelGuard(r, refMag)).Select(r => r.Sizing).ToList();
        return $"sweep chose {best.Sizing} ({best.AperturePx:F1} px; target point-to-point scatter {best.Target?.PointToPointMag * 1000:0.0} mmag, {best.FramesUsed}/{best.FramesTotal} frames)" +
               (excluded.Count > 0 ? $"; {string.Join(", ", excluded)} not considered: level more than 0.10 mag off the 1.0 × FWHM level (neighbor light)" : "");
    }

    /// <summary>Set by the view to open the Aperture Preview window.</summary>
    public Action<AperturePreviewViewModel>? OpenAperturePreviewFunc { get; set; }

    /// <summary>Opens the Aperture Preview: the aperture and annulus at true scale around the
    /// target and every included comp, on the frame a run sizes from, with the same target
    /// position (incl. proper-motion correction) and comp list a run uses.</summary>
    [RelayCommand]
    private void OpenAperturePreview()
    {
        if (OpenAperturePreviewFunc is null) return;
        if (!CoordinateParser.TryParseRa(_data.TargetRaText, out var ra) ||
            !CoordinateParser.TryParseDec(_data.TargetDecText, out var dec))
        {
            Status = "Aperture Preview: enter target RA/Dec on the Data tab first.";
            return;
        }
        if (_compStars.TargetRaCorrected is { } corrRa && _compStars.TargetDecCorrected is { } corrDec)
        {
            ra = corrRa;
            dec = corrDec;
        }
        var comps = _compStars.Rows
            .Where(r => r.Selected && r.IsIncluded && r.Source is not null)
            .Select(r => new PhotometryService.CompStarRef(
                r.Source!.Ra, r.Source.Dec, r.Source.Mag, string.IsNullOrWhiteSpace(r.Name) ? r.Label ?? "" : $"{r.Label}  {r.Name}"))
            .ToList();
        var vm = new AperturePreviewViewModel(this, _data.TargetName, _compStars.FieldCatalog);
        OpenAperturePreviewFunc(vm);
        _ = vm.LoadAsync(_data.InputDirectory, ra, dec, comps);
    }

    // ── Run Log ──────────────────────────────────────────────────────────────────────────
    /// <summary>Live log of the current/last run: every progress message (each frame, every line
    /// the PSF engine prints) and the run's [Photometry] session-log lines, time-stamped. Shown on
    /// the tab and in the pop-out log window. Capped so a very long PSF run stays responsive.</summary>
    public ObservableCollection<string> LogLines { get; } = new();
    private const int MaxLogLines = 5000;

    /// <summary>Set by the view to open the Run Log in its own window.</summary>
    public Action? PopOutLogFunc { get; set; }
    [RelayCommand] private void PopOutLog() => PopOutLogFunc?.Invoke();

    private void AppendLog(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (var part in text.Replace("\r", "").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(part)) continue;
            LogLines.Add($"[{DateTime.Now:HH:mm:ss}]  {part.TrimEnd()}");
        }
        while (LogLines.Count > MaxLogLines) LogLines.RemoveAt(0);
    }

    /// <summary>Drops the session log's own "[HH:mm:ss]" prefix (AppendLog adds one).</summary>
    private static string StripTimestamp(string line)
    {
        var t = line.TrimStart();
        return t.StartsWith('[') && t.Length > 10 && t[9] == ']' ? t[10..].TrimStart() : t;
    }

    [ObservableProperty] private bool   _isRunning = false;
    [ObservableProperty] private string _status    = "Not run yet.";
    [ObservableProperty] private string _summary   = "";
    [ObservableProperty] private double _apertureRadiusPx;
    [ObservableProperty] private double _annulusInnerPx;
    [ObservableProperty] private double _annulusOuterPx;

    // Aperture (default, always available) vs PSF Fit (requires the bundled Python engine to
    // be set up once — see PsfEngineSetup). Independent checkboxes, not mutually exclusive
    // (issue #9) — checking both runs Aperture fully (through its own Results export) then
    // PSF Fit fully, the same sequential "run both" pattern BatchRunService already used for
    // headless batch runs. (Previously plain booleans bound to RadioButtons rather than a
    // single Mode enum through ObjectConverters.Equal — confirmed on real testing that
    // converter doesn't implement ConvertBack, so the RadioButton visually toggled but never
    // actually wrote the new value back into the view model. Plain booleans still need no
    // converter, so that part of the reasoning carries over to the checkboxes.)
    [ObservableProperty] private bool _isAperture = true;
    [ObservableProperty] private bool _isPsfFit;

    /// <summary>Which mode the pass currently running (or the one that just finished) used —
    /// set explicitly by Run() before each pass rather than derived from IsAperture/IsPsfFit,
    /// since both of those can now be true at once (issue #9) and Mode still needs to
    /// unambiguously answer "which one is this result from" for ReportFailure, the Results
    /// tab's export tagging, etc.</summary>
    private PhotometryMode _currentRunMode = PhotometryMode.Aperture;
    public PhotometryMode Mode => _currentRunMode;

    /// <summary>True once a photometry run has produced at least one frame — gates the
    /// Exclude Transit button, which has nothing to show before that.</summary>
    [ObservableProperty] private bool _hasPoints;

    public ObservableCollection<PhotometryService.FramePoint> Points { get; } = [];

    /// <summary>Each comp star's own bias-corrected magnitude time series, keyed by its
    /// label — set after every run, regardless of whether the Results tab's per-comp
    /// diagnostics export is turned on, since retaining it costs nothing (a comp-count ×
    /// frame-count list of small structs) — only writing it to disk is opt-in.</summary>
    public IReadOnlyDictionary<string, List<PhotometryService.PerCompPoint>>? PerCompSeries { get; private set; }

    /// <summary>The target's own per-frame diagnostic snapshot (same fields as a comp's
    /// PerCompPoint) — exported alongside the comps' files when per-comp diagnostics is on, so
    /// the target's trend can be compared directly against each comp's.</summary>
    public List<PhotometryService.PerCompPoint>? TargetSeries { get; private set; }

    /// <summary>Raised after a photometry run finishes successfully, so the Results tab can
    /// auto-run its period search without requiring a manual button click.</summary>
    public event Action? Completed;

    /// <summary>Set by the view's code-behind to open the modal Exclude Transit popup and
    /// return the accepted per-frame excluded-flags array (parallel to the points passed in),
    /// or null if the user canceled.</summary>
    public Func<IReadOnlyList<PhotometryService.FramePoint>, string, Task<bool[]?>>? ExcludeTransitFunc { get; set; }

    /// <summary>Set by the view's code-behind to open the PSF Engine Setup popup.</summary>
    public Func<Task>? OpenPsfSetupFunc { get; set; }

    [RelayCommand]
    private async Task OpenPsfSetup()
    {
        if (OpenPsfSetupFunc is not null) await OpenPsfSetupFunc();
    }

    private string FailureOutputDir() =>
        string.IsNullOrWhiteSpace(_data.OutputDirectory)
            ? (string.IsNullOrWhiteSpace(_data.InputDirectory) ? "." : _data.InputDirectory)
            : _data.OutputDirectory;

    private void ReportFailure(string stage, string reason) =>
        FailureReportService.Write(FailureOutputDir(), _data.TargetName,
            Mode == PhotometryMode.PsfFit ? "PsfFit" : "Aperture",
            _data.InputDirectory, stage, reason);

    [RelayCommand]
    private async Task Run()
    {
        if (IsRunning) return;

        if (!IsAperture && !IsPsfFit)
        {
            Status = "Check at least one of Aperture / PSF Fit.";
            ReportFailure("Photometry", Status);
            return;
        }

        if (!CoordinateParser.TryParseRa(_data.TargetRaText, out var ra) ||
            !CoordinateParser.TryParseDec(_data.TargetDecText, out var dec))
        {
            Status = "Enter target RA/Dec (decimal degrees or sexagesimal, e.g. 16:41:43) on the Data tab first.";
            ReportFailure("Photometry", Status);
            return;
        }

        // Built from Rows (not Stars) so a user-deselected comp (issue #4) is excluded, and
        // reusing each row's own already-assigned Label ("C3") rather than recomputing
        // position from this filtered list — a naive Select((s,i) => $"C{i+1}") would relabel
        // comps after a deselection (e.g. C3 becomes C2 once C2 is unchecked), silently
        // mismatching what the Comp Stars tab itself shows for the same star.
        var comps = _compStars.Rows
            .Where(r => r.Selected && r.IsIncluded && r.Source is not null)
            .Select(r => new PhotometryService.CompStarRef(
                r.Source!.Ra, r.Source.Dec, r.Source.Mag, $"{r.Label} ({r.Source.CatalogSource})"))
            .ToList();

        if (comps.Count == 0)
        {
            Status = "No comparison stars — run the Comp Stars tab first, or re-include a deselected comp.";
            ReportFailure("Photometry", Status);
            return;
        }

        // Issue #61 — if comp-star selection proper-motion corrected the target to the observation
        // epoch (a high-proper-motion target), measure at that corrected position instead of the
        // raw catalog one, so the aperture/PSF lands on the real star. Falls through to the raw
        // RA/Dec when no PM was available (low-PM target, or no Gaia match).
        if (_compStars.TargetRaCorrected is { } corrRa && _compStars.TargetDecCorrected is { } corrDec)
        {
            ra = corrRa;
            dec = corrDec;
        }

        // Issue #34 — show which gain/read noise this run will use (and flag any discrepancies)
        // before starting, unless the user opted out. Skipped when no callback is wired (headless).
        if (ConfirmSensorSettingsAsync is not null && ConfigService.Current.ShowSettingsBeforeRun)
        {
            var summary = SensorSettingsService.BuildRunSummary(_data.InputDirectory);
            if (!await ConfirmSensorSettingsAsync(summary)) { Status = "Canceled."; return; }
        }

        IsRunning = true;
        StartElapsedTimer();
        LogLines.Clear();
        _cts = ExternalCancellationToken is { } externalToken
            ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
            : new CancellationTokenSource();

        try
        {
            // Aperture fully first (through its own Results export via Completed), then PSF
            // Fit fully, when both are checked — same sequential pattern BatchRunService
            // already used headlessly. If Aperture throws, PSF Fit is skipped rather than
            // running against whatever partial state the exception left behind.
            if (IsAperture)
            {
                _currentRunMode = PhotometryMode.Aperture;
                await RunOnePassAsync(ra, dec, comps);
            }
            if (IsPsfFit)
            {
                _currentRunMode = PhotometryMode.PsfFit;
                await RunOnePassAsync(ra, dec, comps);
            }
        }
        catch (OperationCanceledException)
        {
            Status = "Canceled.";
            AppendLog("Canceled.");
        }
        catch (Exception ex)
        {
            Status = $"✗  {ex.Message}";
            AppendLog(Status);
            SessionLogService.Write($"[Photometry] Run failed: {ex}");
            ReportFailure("Photometry", $"Unhandled exception: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            StopElapsedTimer();
        }
    }

    /// <summary>Runs one full Aperture-or-PSF-Fit pass (whichever Mode currently says) and
    /// fires Completed so the Results tab exports it, before Run() potentially moves on to
    /// the other mode. Exceptions/cancellation propagate to Run()'s own try/catch.</summary>
    private async Task RunOnePassAsync(double ra, double dec, List<PhotometryService.CompStarRef> comps)
    {
        Points.Clear();
        Summary = "";
        Status  = "Starting…";
        AppendLog($"── {(Mode == PhotometryMode.PsfFit ? "PSF Fit" : "Aperture")}: {_data.TargetName}, {comps.Count} comps ──");
        // Every progress message (each frame, and every line the PSF engine prints) goes to the
        // Run Log as well as the one-line status, plus the run's own [Photometry] session-log lines.
        var progress = new Progress<string>(s => { Status = s; AppendLog(s); });
        IProgress<string> sessionSink = new Progress<string>(AppendLog);   // marshals to the UI thread
        void OnSessionLine(string line) { if (line.Contains("[Photometry]")) sessionSink.Report(StripTimestamp(line)); }
        SessionLogService.LineWritten += OnSessionLine;

        PhotometryService.PhotometryResult result;
        try
        {
            result = await PhotometryService.RunAsync(
                _data.InputDirectory, ra, dec, comps, Mode, progress, _cts!.Token,
                // Hand the PSF engine the target's close neighbors already found during comp-star
                // selection (#55 follow-up) so it can skip its own slow ESA Gaia re-query. Null if
                // comp selection's Gaia query didn't run — the engine then falls back to its own
                // (timeout-bounded) lookup.
                targetNeighbors: _compStars.TargetNeighbors,
                // Issue #72 — Aperture mode only; PSF Fit ignores it.
                apertureSizing: CurrentSizing());
        }
        finally { SessionLogService.LineWritten -= OnSessionLine; }
        AppendLog(result.StatusMessage);

        ApertureRadiusPx = result.ApertureRadiusPx;
        AnnulusInnerPx   = result.AnnulusInnerPx;
        AnnulusOuterPx   = result.AnnulusOuterPx;
        if (Mode == PhotometryMode.Aperture)
        {
            if (result.SizingFwhmPx is > 0) LastSizingFwhmPx = result.SizingFwhmPx;
            LastSizingSummary = BuildSizingSummary(result);
            LastSkyNote = result.SkyEstimatorNote ?? "";
        }
        else
        {
            LastSizingSummary = "";
            LastSkyNote = "";
        }
        Status           = result.StatusMessage;
        PerCompSeries    = result.PerCompSeries;
        TargetSeries     = result.TargetSeries;

        foreach (var p in result.Points)
            Points.Add(p);
        HasPoints = Points.Count > 0;

        var accepted = result.Points.Count(p => !p.Rejected);
        if (accepted == 0)
        {
            var reason = result.StatusMessage;
            if (result.Points.Count > 0)
            {
                var byReason = result.Points
                    .Where(p => p.Rejected)
                    .GroupBy(p => p.RejectReason ?? "unspecified")
                    .OrderByDescending(g => g.Count())
                    .Select(g => $"{g.Count()} {g.Key}");
                reason += Environment.NewLine + Environment.NewLine +
                          $"{result.Points.Count} frame(s) processed, 0 accepted:" +
                          Environment.NewLine + string.Join(Environment.NewLine, byReason);
            }
            ReportFailure("Photometry", reason);
        }

        RefreshSummary();
        Completed?.Invoke();
    }

    /// <summary>Issue #72 — one line describing the sizing a finished Aperture run used, e.g.
    /// "Auto (1.7x FWHM): aperture 12.6 px, annulus 22.3-37.1 px, reference FWHM 7.42 px".</summary>
    private static string BuildSizingSummary(PhotometryService.PhotometryResult r)
    {
        if (r.ApertureRadiusPx <= 0) return "";
        string mode = (r.ApertureSizingNote ?? "").Replace("Aperture sizing: ", "");
        int semi = mode.IndexOf(';');
        if (semi >= 0) mode = mode[..semi];
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return $"{mode}: aperture {r.ApertureRadiusPx.ToString("F1", inv)} px, annulus " +
               $"{r.AnnulusInnerPx.ToString("F1", inv)}-{r.AnnulusOuterPx.ToString("F1", inv)} px" +
               (r.SizingFwhmPx is > 0 ? $", reference FWHM {r.SizingFwhmPx.Value.ToString("F2", inv)} px" : "") +
               ((r.ApertureSizingNote ?? "").Contains("plate-solve position corrected")
                   ? "; target measured at its plate-solve position corrected by the comps (its centroid was jumping to a neighbor)" : "");
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    /// <summary>Resets photometry results back to their pre-run state — called when the Data
    /// tab's input directory changes, so a new dataset doesn't show a stale light curve from
    /// the previous one. Cancels an in-progress run first, if any.</summary>
    public void Clear()
    {
        if (IsRunning) _cts?.Cancel();
        Points.Clear();
        Summary          = "";
        Status           = "Not run yet.";
        ApertureRadiusPx = 0;
        AnnulusInnerPx   = 0;
        AnnulusOuterPx   = 0;
        LastSizingSummary = "";
        LastSkyNote      = "";
        HasPoints        = false;
        PerCompSeries    = null;
        TargetSeries     = null;
    }

    [RelayCommand]
    private async Task ExcludeTransit()
    {
        if (!HasPoints || ExcludeTransitFunc is null) return;

        var accepted = await ExcludeTransitFunc(Points.ToList(), $"{_data.FilterCode}mag");
        if (accepted is null || accepted.Length != Points.Count) return; // canceled

        for (int i = 0; i < Points.Count; i++)
            if (Points[i].ExcludedFromTransit != accepted[i])
                Points[i] = Points[i] with { ExcludedFromTransit = accepted[i] };

        RefreshSummary();

        // Same signal Run() sends when it finishes — Results needs to recompute stats/period
        // search/export using the now-current set of excluded frames, not just after a fresh run.
        Completed?.Invoke();
    }

    /// <summary>Recomputes the Mean mag / Amplitude / Range / Frames-used summary line from
    /// whichever frames currently count (not statistically rejected, not manually excluded).
    /// Called after a run and again after Exclude Transit changes what counts.</summary>
    private void RefreshSummary()
    {
        var used = Points.Where(p => !p.Rejected && !p.ExcludedFromTransit).ToList();
        if (used.Count == 0) { Summary = ""; return; }

        double mean = used.Average(p => p.TargetMag);
        double min  = used.Min(p => p.TargetMag);
        double max  = used.Max(p => p.TargetMag);
        Summary = $"Mean mag: {mean:F3}   |   Amplitude: {max - min:F3}   |   " +
                  $"Range: {min:F3} – {max:F3}   |   Frames used: {used.Count}/{Points.Count}";
    }

}
