using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VariLab.Models;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>One file in the Period Analysis tab's loaded-files list (full path + display name).</summary>
public sealed record LoadedFileItem(string FullPath, string Name);

/// <summary>A period-range preset for the search. Null Min/Max = "Custom" (leaves the fields alone).</summary>
public sealed record PeriodPreset(string Name, double? Min, double? Max);

/// <summary>A target-type choice that maps to the service's 2× period-doubling policy.
/// <paramref name="Aperiodic"/> = no period search; run the irregular/aperiodic analysis (#68).</summary>
public sealed record TargetTypeOption(string Name, PeriodAnalysisService.DoublingPolicy Policy, bool Aperiodic = false);

/// <summary>
/// Issue #65 — Period Analysis tab. Determines the variability period from the Photometry tab's
/// light curve by three independent methods (multi-harmonic AoV, PDM, multi-term Lomb-Scargle),
/// adopts one by consensus, fits a Fourier light-curve model, and shows the three periodograms,
/// the phase-folded curve with the model overlaid, and the 2×-period alias-check fold. The
/// numerics are <see cref="PeriodAnalysisService"/>, ported value-for-value from the validated
/// NGC 5139 RR Lyrae Python reference. Unlike the Results tab's short-period Lomb-Scargle (a fold
/// aid only), this is the full RR-Lyrae-range determination.
/// </summary>
public partial class PeriodAnalysisViewModel : ViewModelBase
{
    public PeriodAnalysisViewModel()
    {
        SelectedPreset     = Presets[0];      // RR Lyrae (sets Min/Max 0.2–1.2)
        SelectedTargetType = TargetTypes[0];  // Pulsator (Fundamental doubling)
        LoadedFiles.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasAavsoDownloads));
    }

    // ── Search presets + target type (Phase 1: multi-type period analysis) ────────────
    // A preset fills Min/Max for a variable class; the target type picks how a 2× period-doubling
    // alias is resolved (pulsators → shorter fundamental, eclipsing binaries → longer orbital).
    public IReadOnlyList<PeriodPreset> Presets { get; } = new[]
    {
        new PeriodPreset("RR Lyrae (0.2–1.2 d)",            0.2,  1.2),
        new PeriodPreset("δ Scuti / short-period (0.02–0.3 d)", 0.02, 0.3),
        new PeriodPreset("Cepheid (1–100 d)",               1.0,  100.0),
        new PeriodPreset("Eclipsing binary (0.1–100 d)",    0.1,  100.0),
        new PeriodPreset("Long-period (10–1000 d)",         10.0, 1000.0),
        new PeriodPreset("Custom",                          null, null),
    };

    public IReadOnlyList<TargetTypeOption> TargetTypes { get; } = new[]
    {
        new TargetTypeOption("Pulsator (RR Lyrae / Cepheid / δ Sct)", PeriodAnalysisService.DoublingPolicy.Fundamental),
        new TargetTypeOption("Eclipsing binary",                      PeriodAnalysisService.DoublingPolicy.Orbital),
        new TargetTypeOption("Other / unknown",                       PeriodAnalysisService.DoublingPolicy.None),
        new TargetTypeOption("Irregular / aperiodic (no period search)", PeriodAnalysisService.DoublingPolicy.None, Aperiodic: true),
    };

    [ObservableProperty] private PeriodPreset? _selectedPreset;
    [ObservableProperty] private TargetTypeOption? _selectedTargetType;

    partial void OnSelectedPresetChanged(PeriodPreset? value)
    {
        if (value is { Min: { } mn, Max: { } mx })   // "Custom" has null Min/Max → leave fields alone
        {
            MinPeriodDays = mn;
            MaxPeriodDays = mx;
        }
        UpdateSuggestionButton();
    }

    // Standalone tab: the light curve, target name, and filter all come from the LOADED files
    // (AAVSO NAME / FILT columns) — NOT from the Data/Photometry tabs. The Results tab already
    // runs a period search on the live photometry run; this tab is the multi-night, file-driven
    // version and is deliberately independent of whatever is selected elsewhere.
    private string? _loadedTargetName, _loadedFilter;

    // ── Search settings (RR Lyrae range by default) ──────────────────────────────────
    [ObservableProperty] private double _minPeriodDays = 0.20;
    [ObservableProperty] private double _maxPeriodDays = 1.20;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _status = "Load light-curve files (Load Files / Load Folder) to analyze a period.";
    [ObservableProperty] private bool _hasResult;

    // ── Multi-night data loaded from files (instead of the live run) ──────────────────
    // RR Lyrae periods (0.3–0.9 d) can't be found in a single night — the Python pipeline
    // concatenated many nights' per-night reports. These let the tab do the same from the UI.
    [ObservableProperty] private bool _hasLoaded;
    [ObservableProperty] private string _loadedSummary = "";
    private double[]? _loadedJd, _loadedMag, _loadedErr;

    // Cumulative set of source files — each "Load Files"/"Load Folder" press ADDS to this (deduped)
    // and the whole set is re-loaded, so a user can build up a multi-night curve a file at a time.
    // Shown as a removable list so a single file can be dropped without clearing everything.
    public System.Collections.ObjectModel.ObservableCollection<LoadedFileItem> LoadedFiles { get; } = new();
    [ObservableProperty] private LoadedFileItem? _selectedLoadedFile;

    /// <summary>Set by the view's code-behind. Multi-select light-curve files (AAVSO .txt / Report .xlsx).</summary>
    public Func<Task<IReadOnlyList<string>?>>? PickLightCurveFilesFunc { get; set; }
    /// <summary>Set by the view's code-behind. Pick a parent folder to gather all AAVSO exports under.</summary>
    public Func<Task<string?>>? PickLightCurveFolderFunc { get; set; }
    /// <summary>Set by the view's code-behind. Pick the folder to save the analysis results into.</summary>
    public Func<Task<string?>>? PickSaveFolderFunc { get; set; }

    // ── Headline result ───────────────────────────────────────────────────────────────
    [ObservableProperty] private string _adoptedPeriodText = "";
    [ObservableProperty] private string _confidence = "";
    [ObservableProperty] private string _consensusNote = "";
    [ObservableProperty] private string _methodsText = "";
    [ObservableProperty] private string _shapeText = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _significanceText = "";
    [ObservableProperty] private bool _isSignificant = true;

    // ── Plots ───────────────────────────────────────────────────────────────────────
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _aovPeriodogram;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _pdmPeriodogram;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _lsPeriodogram;
    [ObservableProperty] private double? _aovMarker;
    [ObservableProperty] private double? _pdmMarker;
    [ObservableProperty] private double? _lsMarker;

    [ObservableProperty] private IReadOnlyList<PlotPoint>? _foldedPoints;
    [ObservableProperty] private IReadOnlyList<double>? _foldedErrors;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _modelOverlay;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _aliasFoldedPoints;
    [ObservableProperty] private IReadOnlyList<string>? _foldedLabels;
    [ObservableProperty] private string _foldedTitle = "Phase-folded light curve";
    [ObservableProperty] private string _aliasTitle = "2× period (alias check)";

    private PeriodAnalysisService.Result? _result;

    /// <summary>Clear everything (new dataset / target). Mirrors the other tabs' Clear().</summary>
    public void Clear()
    {
        ClearResults();
        Status = "Load light-curve files (Load Files / Load Folder) to analyze a period.";
        LoadedFiles.Clear();
        SelectedLoadedFile = null;
        _loadedJd = _loadedMag = _loadedErr = null;
        _loadedTargetName = _loadedFilter = null;
        HasLoaded = false;
        LoadedSummary = "";
        ResetAavsoPrefill();
        ClearAdvanced();
    }

    // ── Load a multi-night light curve from files ─────────────────────────────────────
    [RelayCommand]
    private async Task LoadFiles()
    {
        if (IsBusy) return;
        if (PickLightCurveFilesFunc is null) return;
        var files = await PickLightCurveFilesFunc();
        if (files is null || files.Count == 0) return;
        LogAction($"Load Files: {files.Count} file(s) picked in {Path.GetDirectoryName(files[0])}");
        AddFiles(files);
    }

    [RelayCommand]
    private async Task LoadFolder()
    {
        if (IsBusy) return;
        if (PickLightCurveFolderFunc is null) return;
        var folder = await PickLightCurveFolderFunc();
        if (string.IsNullOrWhiteSpace(folder)) return;
        var files = LightCurveFileLoader.GatherAavsoFiles(folder);
        LogAction($"Load Folder: {folder} — {files.Count} AAVSO export(s) found");
        if (files.Count == 0)
        {
            LoadedSummary = $"No AAVSO export (*aavso*.txt) files found under {folder}.";
            return;
        }
        AddFiles(files);
    }

    /// <summary>Add newly-picked files to the cumulative set (skipping ones already loaded) and
    /// re-load the whole set, so loads accumulate across presses rather than replacing.</summary>
    private void AddFiles(IReadOnlyList<string> files)
    {
        int added = 0;
        foreach (var f in files)
            if (!LoadedFiles.Any(x => string.Equals(x.FullPath, f, StringComparison.OrdinalIgnoreCase)))
            {
                LoadedFiles.Add(new LoadedFileItem(f, Path.GetFileName(f)));
                added++;
            }
        if (added == 0)
        {
            Status = "Those file(s) are already loaded.";
            LogAction("  no new files (all already loaded)");
            return;
        }
        ReloadFromFiles();
        LogAction($"  {added} file(s) added; {LoadedFiles.Count} loaded in total — {LoadedSummary.Split('\n')[0]}");
    }

    /// <summary>Remove just the file selected in the loaded list (not the whole set) and re-load
    /// the rest.</summary>
    [RelayCommand]
    private void RemoveSelectedFile()
    {
        if (SelectedLoadedFile is null) return;
        LogAction($"Remove Selected: {SelectedLoadedFile.Name} ({LoadedFiles.Count - 1} file(s) left)");
        LoadedFiles.Remove(SelectedLoadedFile);
        SelectedLoadedFile = null;
        if (LoadedFiles.Count == 0)
        {
            ResetLoadedState();
            Status = "All loaded files removed — load files to analyze.";
        }
        else
        {
            ReloadFromFiles();
        }
    }

    [RelayCommand]
    private void ClearLoaded()
    {
        LogAction($"Clear Loaded: {LoadedFiles.Count} file(s) removed");
        LoadedFiles.Clear();
        SelectedLoadedFile = null;
        ResetLoadedState();
        Status = "Cleared loaded files — load files to analyze.";
    }

    private void ReloadFromFiles() =>
        ApplyLoaded(LightCurveFileLoader.Load(LoadedFiles.Select(x => x.FullPath).ToList(), targetFilter: null));

    /// <summary>#88 — removes every analysis result from the tab (headline, plots, VSX comparison,
    /// alignment / alias read-outs, type suggestion, multi-frequency, Blazhko, aperiodic). Called
    /// whenever the loaded data change, so nothing from an earlier data set is shown with new data.</summary>
    private void ClearResults()
    {
        _result = null;
        HasResult = false;
        AdoptedPeriodText = Confidence = ConsensusNote = MethodsText = ShapeText = Summary = "";
        SignificanceText = "";
        IsSignificant = true;
        AovPeriodogram = PdmPeriodogram = LsPeriodogram = null;
        FoldedPoints = AliasFoldedPoints = ModelOverlay = null;
        FoldedErrors = null;
        FoldedLabels = null;
        AovMarker = PdmMarker = LsMarker = null;
        FoldedTitle = "Phase-folded light curve";
        AliasTitle = "2× period (alias check)";
        _lastAlignment = null;
        _usedJd = _usedMag = _usedErr = null;
        AlignmentText = AliasText = "";
        HasAliasWarning = false;
        ClearDerived();
    }

    private void ResetLoadedState()
    {
        ClearResults();
        _loadedJd = _loadedMag = _loadedErr = null;
        _loadedTargetName = _loadedFilter = null;
        HasLoaded = false;
        LoadedSummary = "";
        ResetAavsoPrefill();
        ClearAdvanced();
    }

    private void ApplyLoaded(LightCurveFileLoader.Loaded l)
    {
        ClearResults();   // #88: the data changed, so earlier results no longer apply
        if (l.Jd.Length == 0)
        {
            _loadedJd = _loadedMag = _loadedErr = null;
            _loadedTargetName = _loadedFilter = null;
            HasLoaded = false;
            LoadedSummary = "No usable points in the loaded file(s)." + (l.Warning is not null ? "  " + l.Warning : "");
            ClearAdvanced();
            return;
        }
        _loadedJd = l.Jd; _loadedMag = l.Mag; _loadedErr = l.Err;
        HasLoaded = true;
        OnLoadedForAdvanced(l);   // #70: band list (default = the band with most points)

        // Target name + filter taken from the files themselves (single value, or null if ambiguous).
        _loadedTargetName = l.TargetNames.Count == 1 ? l.TargetNames[0] : null;
        _loadedFilter     = l.Filters.Count     == 1 ? l.Filters[0]     : null;
        PrefillAavso(_loadedTargetName, _loadedFilter);

        double baseline = l.Jd[^1] - l.Jd[0];
        string tgt = l.TargetNames.Count switch { 0 => "—", 1 => l.TargetNames[0], _ => string.Join(" / ", l.TargetNames) };
        string? multiTargetWarn = l.TargetNames.Count > 1
            ? $"Multiple targets in the loaded files ({tgt}) — they'll be analyzed together; load files for ONE target."
            : null;
        string? warn = (multiTargetWarn, l.Warning) switch
        {
            (null, null) => null,
            (not null, null) => multiTargetWarn,
            (null, not null) => l.Warning,
            _ => multiTargetWarn + "  " + l.Warning,
        };
        LoadedSummary =
            $"Loaded {l.Jd.Length} points from {l.FileCount} file(s)  |  target: {tgt}  |  " +
            $"filter(s): {(l.Filters.Count > 0 ? string.Join(", ", l.Filters) : "—")}  |  baseline {baseline:0.##} d" +
            (warn is not null ? $"\n⚠ {warn}" : "");
        Status = "Loaded light curve ready — click Analyze Period.";
    }

    [RelayCommand]
    private async Task Analyze()
    {
        if (!(MaxPeriodDays > MinPeriodDays) || MinPeriodDays <= 0)
        {
            Status = "Max period must be greater than Min period, and both positive.";
            return;
        }

        // This tab analyzes ONLY the light curve loaded from files (it's independent of the live
        // Photometry run — that one is covered by the Results tab's own period search).
        if (_loadedJd is not { Length: > 0 })
        {
            Status = "No light curve loaded — use 'Load Files' or 'Load Folder' first.";
            return;
        }
        // #68 — "Irregular / aperiodic" target type: no period search at all.
        if (IsAperiodicTargetType)
        {
            if (_loadedJd.Length < 10) { Status = $"Need at least 10 points (have {_loadedJd.Length})."; return; }
            LogAction(SettingsLine("Analyze Period"));
            AnalyzeAperiodicOnly();
            return;
        }

        LogAction(SettingsLine("Analyze Period"));
        // #70 — analyze ONE band (the selected one) unless "All bands" is chosen.
        var (jd, mag, err, src) = SelectedData();
        string source = $"loaded files, {jd.Length} pts" + (HasMultipleBands ? $", band {BandLabel}" : "");

        if (jd.Length < 20)
        {
            Status = $"Need at least ~20 points for a reliable period search (have {jd.Length}). " +
                     "Run Photometry, or load multiple nights' files.";
            return;
        }

        double baseline = jd[^1] - jd[0];

        // A period can only be determined when the data span at least ~2 full cycles of it; you
        // can't find a 0.2–1.2 d period in a single night's worth of frames. Without this guard a
        // too-short baseline makes every trial period longer than the data, the Fourier design
        // matrix goes singular, and the fit's amplitude/period explode into nonsense (e.g. a
        // "6 hr period, amplitude 1.5e6 mag" on a ~1 hr exoplanet run). Refuse clearly instead.
        if (baseline < 2.0 * MinPeriodDays)
        {
            Status = $"Baseline is only {baseline:0.###} d ({baseline * 24:0.0} hr) — too short to search " +
                     $"{MinPeriodDays:0.##}–{MaxPeriodDays:0.##} d. Period analysis needs data spanning at least " +
                     $"~2 cycles of the period (normally multi-night). This looks like a single-night run; for an " +
                     $"intra-night signal use the short-period search on the Results tab instead.";
            return;
        }

        // Can't resolve a period longer than the data covers — cap the search at the baseline so
        // the fit stays well-conditioned, and tell the user when the requested max was reduced.
        double effMax = Math.Min(MaxPeriodDays, baseline);
        string clampNote = effMax < MaxPeriodDays
            ? $"  (max capped to the {baseline:0.##} d baseline)"
            : "";

        var policy = SelectedTargetType?.Policy ?? PeriodAnalysisService.DoublingPolicy.Fundamental;
        _analyzeCts?.Dispose();
        _analyzeCts = new System.Threading.CancellationTokenSource();
        string head = $"Analyzing {jd.Length} points ({source}) over {MinPeriodDays:0.##}–{effMax:0.##} d{clampNote}";
        string stage = "starting";
        var progress = new Progress<string>(s => stage = s);
        int workers = Math.Max(1, ConfigService.Current.MaxParallelWorkers);   // Settings → Max Parallel Workers
        MultiFrequencyService.MaxParallel = workers;
        var opt = new PeriodAnalysisService.Options(PeriodMinD: MinPeriodDays, PeriodMaxD: effMax, Doubling: policy,
                                                    Cancel: _analyzeCts.Token, Progress: progress, MaxParallel: workers);

        IsRunning = true;
        bool canceled = false, periodDone = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // Elapsed-time display, updated every second while the search runs.
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Tick() { ElapsedText = $"{(int)sw.Elapsed.TotalMinutes}:{sw.Elapsed.Seconds:00}"; Status = $"{head} — {stage} …"; }
        timer.Tick += (_, _) => Tick();
        Tick();
        timer.Start();
        try
        {
            var (r, magUsed) = await Task.Run(() => AnalyzeWithAlignment(jd, mag, err, src, opt));
            _result = r;
            PopulateFrom(r);
            HasResult = true;
            AfterPeriodic(r, jd, magUsed, err);   // #70 aliases/alignment, #68 fallback, #69 suggestion
            periodDone = true;
            _publishedTask = ComparePublishedAsync(r);   // batch mode waits for it before saving
            LogResult($"Period analysis ({source}, {MinPeriodDays:0.##}–{effMax:0.##} d, {sw.Elapsed.TotalSeconds:0} s)",
                Summary + "\n" + AdvancedSummary() +
                (_loaded?.SourceFiles is { Count: > 0 } sf ? "\nFiles: " + string.Join(", ", sf.Select(Path.GetFileName)) : ""));

            // Then, automatically: Find Frequencies for any significant period, and the Blazhko
            // check when the type suggestion is an RR Lyrae star (the only stars it applies to).
            string extras = "";
            if (r.Significant)
            {
                stage = "Find Frequencies";
                await RunFindFrequenciesAsync(_analyzeCts.Token);
                extras = " + Find Frequencies";
                if (SuggestsRrLyrae)
                {
                    stage = "Blazhko check";
                    await RunBlazhkoAsync(_analyzeCts.Token);
                    extras += " + Blazhko check";
                }
                else LogAction("Blazhko check not run automatically: the type suggestion is not an RR Lyrae star (Check for Blazhko runs it anyway).");
            }
            Status = $"Done in {ElapsedText}{(extras.Length > 0 ? $" (period{extras})" : "")}. Adopted P = {r.AdoptedPeriodD:F6} d ({r.Confidence}); N = {r.NPoints}, baseline {r.BaselineDays:0.#} d.";
        }
        catch (OperationCanceledException)
        {
            canceled = true;
            Status = periodDone
                ? $"Canceled during {stage} after {ElapsedText}. The period result is complete; run {stage} again with its button."
                : $"Canceled after {ElapsedText}." + (HasResult ? " The result shown is from the previous run." : "");
            LogAction($"Analyze Period canceled after {sw.Elapsed.TotalSeconds:0} s (during {stage})");
        }
        catch (Exception ex)
        {
            Status = $"Period analysis failed: {ex.Message}";
            HasResult = false;
        }
        finally
        {
            timer.Stop();
            sw.Stop();
            ElapsedText = "";
            IsRunning = false;
        }
    }

    // ── Cancel + elapsed time for Analyze Period ──────────────────────────────────────
    private System.Threading.CancellationTokenSource? _analyzeCts;
    [ObservableProperty] private string _elapsedText = "";

    [RelayCommand]
    private void CancelAnalyze()
    {
        if (IsBatchRunning) _batchCanceled = true;   // #89: Cancel during a batch stops the whole batch
        if (!IsRunning || _analyzeCts is null) return;
        _analyzeCts.Cancel();
        Status = "Canceling…";
    }

    private void PopulateFrom(PeriodAnalysisService.Result r)
    {
        string name = string.IsNullOrWhiteSpace(_loadedTargetName) ? "" : _loadedTargetName + "  —  ";

        // Detection significance (false-alarm probability): leads the read-out so a non-periodic or
        // too-weak signal is called out before the adopted period is trusted.
        IsSignificant = r.Significant;
        SignificanceText = double.IsNaN(r.Fap)
            ? "Significance could not be computed"
            : r.Significant
                ? $"✓ Significant — false-alarm probability ≈ {FmtFap(r.Fap)} (peak well above noise)"
                : $"⚠ NOT significant — false-alarm probability ≈ {FmtFap(r.Fap)}. The data may be non-periodic, too sparse, or the signal too weak; treat the period below with caution.";

        AdoptedPeriodText = $"{r.AdoptedPeriodD:F6} ± {r.PErrRescaledD:F6} d";
        Confidence = r.Confidence;
        ConsensusNote = r.ConsensusNote;
        MethodsText =
            $"AoV {r.PAov:F6} d    PDM {r.PPdm:F6} d    Lomb-Scargle {r.PLs:F6} d";
        ShapeText =
            $"Amplitude {r.Amplitude:F3} mag    Mean {r.MeanV:F3} mag    Epoch(max light) JD {r.EpochMaxLightJd:F5}\n" +
            $"R21 {r.R21:F3}    R31 {r.R31:F3}    φ21 {r.Phi21Rad:F3} rad    φ31 {r.Phi31Rad:F3} rad";

        Summary =
            $"{name}Period analysis\n" +
            $"Significance   : {(double.IsNaN(r.Fap) ? "n/a" : $"FAP ≈ {FmtFap(r.Fap)}")}  " +
            $"[{(r.Significant ? "significant" : "NOT significant")}]\n" +
            $"Adopted period : {r.AdoptedPeriodD:F6} ± {r.PErrRescaledD:F6} d   [{r.Confidence}]\n" +
            $"  {r.ConsensusNote}\n" +
            $"Methods        : AoV={r.PAov:F6}  PDM={r.PPdm:F6}  LS={r.PLs:F6} d\n" +
            $"Amplitude      : {r.Amplitude:F3} mag\n" +
            $"Mean magnitude : {r.MeanV:F3}\n" +
            $"Epoch(max light): JD {r.EpochMaxLightJd:F5}\n" +
            $"Fourier params : R21={r.R21:F3} R31={r.R31:F3} φ21={r.Phi21Rad:F3} φ31={r.Phi31Rad:F3} rad\n" +
            $"Points / baseline: {r.NPoints} / {r.BaselineDays:0.#} d";

        var pg = r.Periodogram;
        AovPeriodogram = pg.Periods.Select((p, i) => new PlotPoint(p, pg.ThetaAov[i])).ToList();
        LsPeriodogram = pg.Periods.Select((p, i) => new PlotPoint(p, pg.PowerLs[i])).ToList();
        // PDM: theta is a dispersion (min = best); plot it as-is with the marker at the PDM period.
        PdmPeriodogram = pg.Periods
            .Select((p, i) => new PlotPoint(p, pg.ThetaPdm[i]))
            .Where(pt => !double.IsNaN(pt.Y)).ToList();
        AovMarker = r.PAov;
        PdmMarker = r.PPdm;
        LsMarker = r.PLs;

        // Phase-fold at the adopted period, with the Fourier model sampled over one cycle.
        double p0 = r.AdoptedPeriodD;
        double jd0 = r.Jd[0];                       // Jd is sorted ascending in the service
        FoldedPoints = BuildFold(r.Jd, r.Mag, jd0, p0);
        FoldedErrors = r.Err;    // index-parallel to FoldedPoints (same order as r.Jd/r.Mag); tooltip only
        AliasFoldedPoints = BuildFold(r.Jd, r.Mag, jd0, 2.0 * p0);
        FoldedLabels = BuildPointLabels(r.Jd);   // index-parallel to both folds: date + source (observer / file)
        ModelOverlay = BuildModelOverlay(r.Model, jd0, p0);

        FoldedTitle = $"Phase-folded at P = {p0:F6} d  (amp {r.Amplitude:F2} mag, N={r.NPoints}; red = Fourier model)";
        AliasTitle = $"Folded at 2×P = {2.0 * p0:F6} d  (alias check)";
    }

    /// <summary>Hover text for each folded point: its date/time (UTC) and where it came from: the
    /// AAVSO observer code for an Add AAVSO Data file, otherwise the file name. Points are matched
    /// to the loaded data by JD (the analysis keeps the loaded JDs unchanged).</summary>
    private List<string>? BuildPointLabels(double[] jd)
    {
        if (_loaded is not { } l || l.Jd.Length == 0) return null;
        var byJd = new Dictionary<long, int>();
        for (int k = 0; k < l.Jd.Length; k++) byJd.TryAdd((long)Math.Round(l.Jd[k] * 1e6), k);
        var labels = new List<string>(jd.Length);
        foreach (var t in jd)
        {
            string when = DateTime.FromOADate(t - 2415018.5).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
            string src = "";
            if (byJd.TryGetValue((long)Math.Round(t * 1e6), out int k) && k < l.SourceIndex.Length
                && l.SourceIndex[k] is int si && si >= 0 && si < l.SourceFiles.Count)
                src = SourceLabel(l.SourceFiles[si]);
            labels.Add(src.Length > 0 ? $"{when}\n{src}" : when);
        }
        return labels;
    }

    /// <summary>"AAVSO observer SAH" for a downloaded file (…_AID_{code}_{dates}_aavso.txt or the
    /// older …_AID_{code}_aavso.txt), otherwise the file name.</summary>
    private static string SourceLabel(string fileName)
    {
        var m = System.Text.RegularExpressions.Regex.Match(fileName, @"_AID_(.+?)(?:_\d{4}-\d{2}-\d{2}.*)?_aavso\.txt$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? $"AAVSO observer {m.Groups[1].Value}" : $"File: {fileName}";
    }

    private static List<PlotPoint> BuildFold(double[] jd, double[] mag, double jd0, double period)
    {
        var pts = new List<PlotPoint>(jd.Length);
        for (int i = 0; i < jd.Length; i++)
        {
            double ph = ((jd[i] - jd0) / period) % 1.0;
            if (ph < 0) ph += 1.0;
            pts.Add(new PlotPoint(ph, mag[i]));
        }
        return pts;
    }

    /// <summary>Human-readable false-alarm probability: percent for common values, scientific
    /// notation for very small ones.</summary>
    private static string FmtFap(double fap)
    {
        if (double.IsNaN(fap)) return "n/a";
        if (fap <= 0) return "< 1e-300";
        if (fap < 1e-4) return fap.ToString("0.0e+0", CultureInfo.InvariantCulture);
        if (fap < 0.01) return (fap * 100).ToString("0.00", CultureInfo.InvariantCulture) + "%";
        return (fap * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    private static List<PlotPoint> BuildModelOverlay(PeriodAnalysisService.FourierModel m, double jd0, double period)
    {
        const int ns = 400;
        var tt = new double[ns];
        for (int i = 0; i < ns; i++) tt[i] = jd0 + (double)i / ns * period;
        var vals = PeriodAnalysisService.ModelCurve(tt, m.Coef, period, m.NHarm);
        var pts = new List<PlotPoint>(ns);
        for (int i = 0; i < ns; i++) pts.Add(new PlotPoint((double)i / ns, vals[i]));
        return pts;
    }

    /// <summary>Prompts the user for a save folder, then writes the analysis outputs there: the
    /// text summary plus the two white matplotlib-style figures ported from the Python reference —
    /// a 3-panel periodogram (AoV / PDM / Lomb-Scargle) and the phase-folded light curve with the
    /// Fourier model overlaid alongside the 2×-period alias check.</summary>
    [RelayCommand]
    private async Task SaveResults()
    {
        if (IsBusy) { Status = "An analysis is running — save once it has finished."; return; }   // #90
        if ((_result is null || FoldedPoints is null) && _aperiodic is null) { Status = "Nothing to save — run the analysis first."; return; }
        if (PickSaveFolderFunc is null) { Status = "Save isn't available (no folder picker wired)."; return; }

        var pickedDir = await PickSaveFolderFunc();
        if (string.IsNullOrWhiteSpace(pickedDir)) { Status = "Save canceled."; return; }

        try
        {
            var (baseDir, what) = SaveResultsTo(pickedDir);
            Status = $"✓  Saved {what} → {baseDir}";
        }
        catch (Exception ex)
        {
            Status = $"Couldn't save results: {ex.Message}";
            LogAction($"Save Results failed: {ex.Message}");
        }
    }

    /// <summary>Writes the current results into a new subfolder (target_PeriodAnalysis_date_time) of
    /// <paramref name="pickedDir"/>. Used by Save Results and by batch mode (#89). Throws on I/O errors.
    /// Returns the subfolder and a short description of what was written.</summary>
    private (string BaseDir, string What) SaveResultsTo(string pickedDir)
    {
        string name = string.IsNullOrWhiteSpace(_loadedTargetName) ? "target" : _loadedTargetName;
        string safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        string ts   = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        // Each save gets its own subfolder, so result sets from different runs don't mix.
        string baseDir = Path.Combine(pickedDir, $"{safe}_PeriodAnalysis_{ts}");
        for (int k = 2; Directory.Exists(baseDir); k++)   // two saves of one target in the same second (batch)
            baseDir = Path.Combine(pickedDir, $"{safe}_PeriodAnalysis_{ts}_{k}");
        Directory.CreateDirectory(baseDir);
        string yLabel = string.IsNullOrWhiteSpace(_loadedFilter) ? "Mag" : $"{_loadedFilter}mag";
        string txtPath = Path.Combine(baseDir, $"{safe}_PeriodAnalysis_{ts}.txt");
        File.WriteAllText(txtPath, Summary + "\n" + AdvancedSummary(), System.Text.Encoding.UTF8);
        if (_multi is { Frequencies.Count: > 0 })
            SaveFrequencyCsv(Path.Combine(baseDir, $"{safe}_PeriodAnalysis_frequencies_{ts}.csv"));

        if (_result is null || FoldedPoints is null)
        {
            LogAction($"Save Results: {Directory.GetFiles(baseDir).Length} file(s) written to {baseDir}");
            return (baseDir, "summary");
        }
        double p = _result.AdoptedPeriodD;

        string pgPath = Path.Combine(baseDir, $"{safe}_PeriodAnalysis_periodogram_{ts}.png");
        PlotExportService.ExportPeriodogramPng(
            pgPath,
            AovPeriodogram ?? [], AovMarker,
            PdmPeriodogram ?? [], PdmMarker,
            LsPeriodogram ?? [], LsMarker,
            $"{name} — period search  (adopted P = {p:F6} d, {Confidence})");

        string foldPath = Path.Combine(baseDir, $"{safe}_PeriodAnalysis_folded_{ts}.png");
        PlotExportService.ExportFoldedPng(
            foldPath, FoldedPoints, ModelOverlay, AliasFoldedPoints ?? [], p, yLabel,
            $"{name} — folded at P = {p:F6} d");

        var extras = SaveAdvancedFiles(baseDir, safe, ts, name, yLabel);
        LogAction($"Save Results: {Directory.GetFiles(baseDir).Length} file(s) written to {baseDir}");
        return (baseDir, $"summary + periodogram + folded-curve plots{(extras > 0 ? $" + {extras} Blazhko / multi-frequency / maxima file(s)" : "")}");
    }
}
