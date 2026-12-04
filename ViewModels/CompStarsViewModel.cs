using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>One row in the Comp Stars tab's combined table — either a selected comp or a
/// rejected candidate, distinguished by <see cref="Selected"/>/<see cref="StatusGlyph"/>.
/// An ObservableObject (not a plain record) specifically so <see cref="IsIncluded"/> can be
/// toggled live from the view (issue #4: let the user de-select an automatically-selected
/// comp) without rebuilding the row or the whole Rows collection.</summary>
public partial class CompRow : ObservableObject
{
    public bool    Selected      { get; }
    public string  StatusGlyph   { get; }
    public string? Label         { get; }
    public int     X             { get; }
    public int     Y             { get; }
    public double? Mag           { get; }
    public string? MagSource     { get; }
    public string? FilterBand    { get; }
    public double? FwhmPx        { get; }
    public double? Snr           { get; }
    public string  CatalogSource { get; }
    public double? SepArcsec     { get; }
    public double? BpRp          { get; }
    public double? Ruwe          { get; }
    public string? Reason        { get; }

    /// <summary>Back-reference to the original selected star (null for rejected rows) — lets
    /// PhotometryViewModel filter out user-deselected comps without any id-matching.</summary>
    public GaiaCompService.CompStarInfo? Source { get; }

    /// <summary>Catalog name shown in the list and the Field Viewer tooltip (AUID
    /// label for VSP stars, Gaia DR3 id otherwise); blank for rejected rows.</summary>
    public string Name => NameOverride ?? Source?.DisplayName ?? "";

    /// <summary>Set for the target's row, which has no comp catalog entry.</summary>
    public string? NameOverride { get; init; }

    /// <summary>Only meaningful when <see cref="Selected"/> is true. Defaults to included;
    /// unchecking it on the Comp Stars tab excludes this comp from Photometry without removing
    /// it from the list — it stays visible so it can be toggled back on, and so the tab still
    /// shows exactly what the automated pipeline actually selected.</summary>
    [ObservableProperty] private bool _isIncluded = true;

    public CompRow(bool selected, string statusGlyph, string? label, int x, int y, double? mag,
        string? magSource, string? filterBand, double? fwhmPx, double? snr, string catalogSource,
        double? sepArcsec, double? bpRp, double? ruwe, string? reason,
        GaiaCompService.CompStarInfo? source = null)
    {
        Selected = selected; StatusGlyph = statusGlyph; Label = label; X = x; Y = y; Mag = mag;
        MagSource = magSource; FilterBand = filterBand; FwhmPx = fwhmPx; Snr = snr;
        CatalogSource = catalogSource; SepArcsec = sepArcsec; BpRp = bpRp; Ruwe = ruwe;
        Reason = reason; Source = source;
    }
}

/// <summary>
/// Comp Stars tab — runs the Stone method (Gaia DR3 + AAVSO VSP + APASS DR9 + GSPC)
/// against a reference frame from the Data tab's input directory to build the
/// ensemble comparison-star set used for differential photometry.
/// </summary>
public partial class CompStarsViewModel : ViewModelBase
{
    private readonly DataViewModel _data;
    private CancellationTokenSource? _cts;

    /// <summary>Set by BatchRunService so its own Cancel button can interrupt whichever target
    /// is currently running here, not just take effect at the next target boundary — this
    /// ViewModel's own Cancel button (unreachable from the headless Batch window) still works
    /// unaffected, since interactive use never sets this and Run() falls back to a plain
    /// unlinked CancellationTokenSource exactly as before.</summary>
    public CancellationToken? ExternalCancellationToken { get; set; }

    public CompStarsViewModel(DataViewModel data)
    {
        _data = data;
        // Run is gated on !LookupFailed (see CanRun) — Data tab's most recent name lookup, if
        // one was attempted, must not have failed. NotifyCanExecuteChanged() only re-evaluates
        // when explicitly told to, so this has to be wired to fire whenever LookupFailed changes.
        _data.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DataViewModel.LookupFailed) or nameof(DataViewModel.IsLookingUp))
            {
                RunCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(CanRunNow));
            }
        };
    }

    [ObservableProperty] private int     _maxCompStars           = 10;
    [ObservableProperty] private bool    _isRunning              = false;
    [ObservableProperty] private string  _status                 = "Not run yet.";
    [ObservableProperty] private string  _log                    = "";

    /// <summary>Set when the target itself has a Gaia neighbor closer than this pipeline's own
    /// comp-star isolation standard — a predictive warning shown before Photometry runs, not a
    /// blocking check (there's no fallback target to swap in the way a bad comp candidate can
    /// just be replaced). Null when the target is clear.</summary>
    [ObservableProperty] private string? _targetNeighborWarning  = null;

    /// <summary>Close neighbors of the target found during comp-star selection's Gaia query, handed
    /// to the PSF-fit engine so it can seed them into the fit without repeating the (slow, ESA-only)
    /// lookup itself. Null when the Gaia query didn't run (engine falls back to its own timeout-bounded
    /// lookup); a real (possibly empty) list when it did. Not an ObservableProperty — read by
    /// PhotometryViewModel when launching a PSF run, not bound to the UI.</summary>
    public IReadOnlyList<(double Ra, double Dec)>? TargetNeighbors { get; private set; }

    // Issue #61 — the target's proper-motion-corrected position (observation epoch) from the
    // Stone-method Gaia match; read by PhotometryViewModel so the run measures the target where
    // it actually sits in the frame. Null when no PM was available (callers use the raw coords).
    /// <summary>The frame the last Comp Stars run chose its comps on (the first frame not
    /// excluded at the time). The Field Viewer warns if that frame is later excluded.</summary>
    public string? ReferenceFramePath { get; private set; }

    public double? TargetRaCorrected  { get; private set; }
    public double? TargetDecCorrected { get; private set; }

    /// <summary>The target's own Gaia DR3 magnitude and color from the Stone-method match, so the
    /// Results tab can transform them to the observed band for magnitude vetting (AID + Gaia).</summary>
    public double? TargetGMag  { get; private set; }
    public double? TargetBpRp  { get; private set; }

    /// <summary>
    /// Wired by the code-behind to show a modal confirmation when Gaia, VSP, or APASS fails
    /// outright during a run — lets the user cancel rather than silently continuing with
    /// whatever sources did respond. Returning true continues; false cancels the run.
    /// </summary>
    public Func<string, string, Task<bool>>? ConfirmOnSourceFailure { get; set; }

    /// <summary>Wired by the code-behind to show a blocking, OK-only alert when most of the
    /// input directory's frames have no WCS solution — there's no "continue anyway" here,
    /// since a dataset that isn't plate-solved gives the pipeline nothing to work with.</summary>
    public Func<int, int, Task>? NotifyPlateSolveRequired { get; set; }

    /// <summary>Wired by the code-behind to show a blocking, OK-only alert when the resolved
    /// target position doesn't project onto the reference frame's plate solution (e.g. a stale
    /// FITS OBJECT header from a previous target). Args: targetRa, targetDec, frameRa, frameDec,
    /// separationDeg, fovArcmin. No "continue anyway" — a target outside the frame guarantees
    /// zero comp-star candidates downstream.</summary>
    public Func<double, double, double, double, double, double, Task>? NotifyTargetNotInFrame { get; set; }

    /// <summary>Wired by the code-behind to show a blocking, OK-only alert when the target's
    /// resolved position is close enough to this frame's pointing to pass the check above, but
    /// its projected pixel position still falls outside the frame's real bounds — e.g. a
    /// correctly-resolved target that simply isn't covered by this particular dataset's
    /// footprint. Args: targetRa, targetDec, pixelX, pixelY, naxis1, naxis2. No "continue
    /// anyway" — there's no real pixel data at the target's position to measure.</summary>
    public Func<double, double, int, int, int, int, Task>? NotifyTargetOffFrame { get; set; }

    public ObservableCollection<GaiaCompService.CompStarInfo> Stars { get; } = [];
    public ObservableCollection<GaiaCompService.RejectedCompInfo> RejectedStars { get; } = [];

    /// <summary>
    /// One row per candidate — selected comps and rejected comps combined into a single
    /// display list (green check / red X), rather than two separate tables. <see cref="Stars"/>
    /// and <see cref="RejectedStars"/> are kept as-is for downstream consumers (AAVSO NOTES
    /// field, Excel report sheets) — this is purely an additional view-friendly projection.
    /// </summary>
    public ObservableCollection<CompRow> Rows { get; } = [];

    /// <summary>The target's own row (0 or 1 item), shown above the comp list in the same
    /// columns so its color, magnitude and SNR can be compared with the comps'.</summary>
    public ObservableCollection<CompRow> TargetRows { get; } = [];

    /// <summary>The target as measured by the last run (also feeds the Field Viewer tooltip).</summary>
    public GaiaCompService.TargetStarInfo? TargetInfo { get; private set; }
    [ObservableProperty] private bool _hasTargetRow;

    /// <summary>Other stars the comp search considered but didn't use, with the reason (Field Viewer tooltips).</summary>
    public IReadOnlyList<GaiaCompService.FieldStarInfo> FieldStars { get; private set; } = [];

    /// <summary>All Gaia stars the last run downloaded (observation epoch), for neighbor checks.</summary>
    public IReadOnlyList<GaiaCompService.CatalogStar> FieldCatalog { get; private set; } = [];

    /// <summary>Blocks Run only when the Data tab's most recent lookup for the current target
    /// name actually failed — not simply "never looked up," which also leaves LookupFailed
    /// false and keeps this legitimate (e.g. RA/Dec typed in directly, no lookup ever used).
    /// Running against a name that just failed to resolve either reuses stale RA/Dec from a
    /// previous target or fails immediately downstream either way.</summary>
    private bool CanRun() => !_data.LookupFailed;

    /// <summary>Drives the Run button's IsEnabled binding directly — the button already binds
    /// IsEnabled explicitly (rather than relying on ICommand.CanExecute alone, which an
    /// explicit IsEnabled binding would just override), so CanRun's result needs its own
    /// change notification wired in on both triggers (IsRunning, Data tab's LookupFailed) to
    /// actually reach the UI.</summary>
    public bool CanRunNow => !IsRunning && CanRun() && !_data.IsLookingUp;   // not while the target is being looked up (e.g. right after Configure Target)

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(CanRunNow));

    /// <summary>Where failure reports (and, downstream, VariLab_Results_... exports) go for
    /// the current target — same OutputDirectory-then-InputDirectory-then-"." fallback
    /// ResultsViewModel.AutoExportAll uses, so a failure report and a later successful export
    /// for the same target land in the same base folder.</summary>
    private string FailureOutputDir() =>
        string.IsNullOrWhiteSpace(_data.OutputDirectory)
            ? (string.IsNullOrWhiteSpace(_data.InputDirectory) ? "." : _data.InputDirectory)
            : _data.OutputDirectory;

    private void ReportFailure(string stage, string reason) =>
        FailureReportService.Write(FailureOutputDir(), _data.TargetName, "CompStars",
            _data.InputDirectory, stage, reason);

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task Run()
    {
        if (IsRunning) return;

        // Issue #64 — the reference frame is the first frame the user has NOT excluded.
        var fitsPath = FrameExclusionService.FindIncludedFits(_data.InputDirectory).FirstOrDefault();
        if (fitsPath is null)
        {
            Status = FitsHeaderService.FindAllFits(_data.InputDirectory).Length > 0
                ? "Every frame is excluded (Field Viewer) — restore at least one."
                : "No FITS files found in the input directory.";
            ReportFailure("Comp Stars", Status);
            return;
        }
        ReferenceFramePath = fitsPath;

        // Pre-flight check: a dataset that was never plate-solved (or barely was — e.g. only
        // 1 of 89 frames actually has a WCS) wastes the user's time running comp-star selection
        // and photometry that can only reject almost everything. Block before that happens.
        var solveCheck = PlateSolveCheckService.CheckDirectory(_data.InputDirectory);
        if (solveCheck.Total > 0 && solveCheck.WithWcs < solveCheck.Total / 2.0)
        {
            Status = $"✗  Only {solveCheck.WithWcs}/{solveCheck.Total} frames are plate-solved — plate-solve this dataset first.";
            ReportFailure("Comp Stars", Status);
            if (NotifyPlateSolveRequired is not null)
                await NotifyPlateSolveRequired(solveCheck.WithWcs, solveCheck.Total);
            return;
        }

        if (!CoordinateParser.TryParseRa(_data.TargetRaText, out var ra) ||
            !CoordinateParser.TryParseDec(_data.TargetDecText, out var dec))
        {
            Status = "Enter target RA/Dec (decimal degrees or sexagesimal, e.g. 16:41:43) on the Data tab first.";
            ReportFailure("Comp Stars", Status);
            return;
        }

        // Filter drives the whole magnitude-lookup chain (VSP band, APASS column, GSPC column) —
        // proceeding without one silently picks up whatever FilterCode last held (e.g. left over
        // from a previous dataset, or an unrecognized FITS header value the dropdown couldn't
        // show as selected). Block rather than run comp selection against the wrong filter.
        if (string.IsNullOrWhiteSpace(_data.FilterCode) ||
            Array.IndexOf(_data.FilterOptions, _data.FilterCode) < 0)
        {
            Status = "Select a Filter on the Data tab before running Comp Star Selection.";
            ReportFailure("Comp Stars", Status);
            return;
        }

        Stars.Clear();
        RejectedStars.Clear();
        Rows.Clear();
        TargetRows.Clear();
        TargetInfo = null;
        FieldStars = [];
        FieldCatalog = [];
        HasTargetRow = false;
        Log = "";
        TargetNeighborWarning = null;
        TargetNeighbors = null;
        TargetRaCorrected = null;
        TargetDecCorrected = null;
        TargetGMag = null;
        TargetBpRp = null;
        IsRunning = true;
        StartElapsedTimer();
        Status = "Running Stone method comp-star selection…";
        _cts = ExternalCancellationToken is { } externalToken
            ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
            : new CancellationTokenSource();

        var progress    = new Progress<string>(s => Status = s);
        var logProgress = new Progress<string>(s => Log += s + "\n");

        try
        {
            var result = await GaiaCompService.FetchAsync(
                fitsPath, ra, dec, _data.FilterCode,
                string.IsNullOrWhiteSpace(_data.AavsoObserverCode) ? null : _data.AavsoObserverCode,
                useVsp: true,
                progress: progress,
                logProgress: logProgress,
                maxCompStars: MaxCompStars,
                confirmOnSourceFailure: ConfirmOnSourceFailure,
                notifyTargetNotInFrame: NotifyTargetNotInFrame,
                notifyTargetOffFrame: NotifyTargetOffFrame,
                ct: _cts.Token,
                targetEpoch: _data.TargetEpoch);

            Status = result.StatusMessage;
            TargetNeighborWarning = result.TargetNeighborWarning;
            TargetNeighbors = result.TargetNeighbors;
            TargetRaCorrected = result.TargetRaCorrected;    // issue #61
            TargetDecCorrected = result.TargetDecCorrected;
            TargetGMag = result.TargetGMag;                  // for AID + Gaia magnitude vetting
            TargetBpRp = result.TargetBpRp;
            TargetInfo = result.Target;
            FieldStars = result.FieldStars ?? [];
            FieldCatalog = result.FieldCatalog ?? [];
            if (result.Target is { } t)
                TargetRows.Add(new CompRow(true, "", "Target", t.X ?? 0, t.Y ?? 0, t.EstMag, t.EstMagSource ?? "—",
                    _data.FilterCode, t.FwhmPx, t.Snr, "Target", 0.0, t.BpRp, t.Ruwe,
                    t.Saturated ? "saturated on the reference frame" : null)
                    { NameOverride = string.IsNullOrWhiteSpace(_data.TargetName) ? t.DisplayName : $"{_data.TargetName} ({t.DisplayName})" });
            HasTargetRow = TargetRows.Count > 0;
            if (result.Stars is not null)
            {
                int compIndex = 1;
                // "C{n}" here must match PhotometryViewModel.Run()'s own labeling exactly
                // ($"C{i + 1} ({s.CatalogSource})", indexed by position in this same Stars
                // collection) — this is purely a display label so you can tell which physical
                // star is which comp while still on this tab, not a second source of truth.
                foreach (var s in result.Stars)
                {
                    Stars.Add(s);
                    Rows.Add(new CompRow(true, "✓", $"C{compIndex++}", s.X, s.Y, s.Mag, s.MagSource, s.FilterBand,
                        s.FwhmPx, s.Snr, s.CatalogSource, s.SepArcsec, s.BpRp, s.Ruwe, null, s));
                }
            }
            if (result.Rejected is not null)
                foreach (var r in result.Rejected)
                {
                    RejectedStars.Add(r);
                    Rows.Add(new CompRow(false, "✗", null, r.X, r.Y, r.Mag, r.MagSource, null,
                        null, null, r.CatalogSource, null, null, null, r.Reason));
                }

            if (Stars.Count == 0)
            {
                // No usable comps means neither Aperture nor PsfFit can proceed for this
                // target — capture the pipeline's own StatusMessage plus, if any candidates
                // were tested and rejected, a grouped breakdown of why, in the same terms the
                // Comp Stars tab's own Reason column already shows.
                var reason = result.StatusMessage;
                if (result.Rejected is { Count: > 0 })
                {
                    var byReason = result.Rejected
                        .GroupBy(r => r.Reason)
                        .OrderByDescending(g => g.Count())
                        .Select(g => $"{g.Count()} {g.Key}");
                    reason += Environment.NewLine + Environment.NewLine +
                              $"{result.Rejected.Count} candidate(s) tested and rejected:" +
                              Environment.NewLine + string.Join(Environment.NewLine, byReason);
                }
                ReportFailure("Comp Stars", reason);
            }
        }
        catch (System.OperationCanceledException)
        {
            Status = "Canceled.";
        }
        catch (System.Exception ex)
        {
            Status = $"✗  {ex.Message}";
            SessionLogService.Write($"[CompStars] Run failed: {ex}");
            ReportFailure("Comp Stars", $"Unhandled exception: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            StopElapsedTimer();
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    /// <summary>Resets comp-star selection results back to their pre-run state — called when
    /// the Data tab's input directory changes, so a new dataset doesn't show stale comps
    /// selected for the previous one. Cancels an in-progress run first, if any.</summary>
    /// <summary>Issue #64 — raised by the Field Viewer button; the main window opens the viewer.</summary>
    public Action? OpenFieldViewerRequested { get; set; }

    [RelayCommand]
    private void OpenFieldViewer()
    {
        if (string.IsNullOrWhiteSpace(_data.InputDirectory)) { Status = "Choose a Target Directory on the Data tab first."; return; }
        OpenFieldViewerRequested?.Invoke();
    }

    /// <summary>Issue #64 — adds a comparison star chosen on the image (Field Viewer): a rejected
    /// candidate the user overrides, or any star with a magnitude the user supplies. It joins the
    /// ensemble exactly like an automatically selected comp (included, labeled C{n}), and is
    /// listed in the AAVSO notes and Excel report. Returns the label, or null when the reference
    /// frame has no plate solution.</summary>
    public string? AddManualComp(double ra, double dec, double mag, string magSource, string catalogSource, string filter,
                                 CompRow? replacesRejected = null, GaiaCompService.FieldStarInfo? fromFieldStar = null)
    {
        // A comp added from one of the Field Viewer's "other stars" keeps its catalog identity
        // (Gaia id, AAVSO AUID/chart label) and color/RUWE, so the list shows its name, not "manual".
        var fs = fromFieldStar;
        var refPath = FrameExclusionService.FindIncludedFits(_data.InputDirectory).FirstOrDefault();
        if (refPath is null) return null;
        var w = WcsService.ReadWcs(FitsHeaderService.Read(refPath));
        if (w is null) return null;
        var px = WcsService.SkyToPixel(w, ra, dec);
        if (px is null) return null;
        double sep = double.NaN;
        double? tRa = TargetRaCorrected, tDec = TargetDecCorrected;
        if (tRa is null && CoordinateParser.TryParseRa(_data.TargetRaText, out var r0) && CoordinateParser.TryParseDec(_data.TargetDecText, out var d0)) { tRa = r0; tDec = d0; }
        if (tRa is { } a && tDec is { } b)
        {
            double dRa = (ra - a) * Math.Cos(b * Math.PI / 180.0), dDec = dec - b;
            sep = Math.Sqrt(dRa * dRa + dDec * dDec) * 3600.0;
        }
        int n = Rows.Count(r => r.Selected) + 1;
        while (Rows.Any(r => r.Label == $"C{n}")) n++;
        string label = $"C{n}";
        var info = new GaiaCompService.CompStarInfo(px.Value.X, px.Value.Y, ra, dec, mag, null, magSource, filter,
            null, null, false, catalogSource, fs?.GaiaId, fs?.Auid, double.IsFinite(sep) ? sep : 0, fs?.BpRp, fs?.Ruwe, fs?.VspLabel);
        Stars.Add(info);
        if (replacesRejected is not null) Rows.Remove(replacesRejected);
        Rows.Insert(Rows.Count(r => r.Selected), new CompRow(true, "✚", label, px.Value.X, px.Value.Y, mag, magSource, filter,
            null, null, catalogSource, double.IsFinite(sep) ? sep : null, fs?.BpRp, fs?.Ruwe, "added by you in the Field Viewer", info));
        SessionLogService.Write($"[CompStars] Manual comp {label} added: RA {ra:F6} Dec {dec:F6} mag {mag:F3} ({magSource})");
        return label;
    }

    public void Clear()
    {
        if (IsRunning) _cts?.Cancel();
        Stars.Clear();
        RejectedStars.Clear();
        Rows.Clear();
        TargetRows.Clear();
        TargetInfo = null;
        FieldStars = [];
        FieldCatalog = [];
        HasTargetRow = false;
        Log = "";
        Status = "Not run yet.";
        TargetNeighborWarning = null;
        TargetNeighbors = null;
        TargetRaCorrected = null;
        TargetDecCorrected = null;
        TargetGMag = null;
        TargetBpRp = null;
    }

    // ── Batch Process (Manual mode) ──────────────────────────────────────────────────────
    /// <summary>"Configuring X (3 of 8) for batch" — shows the strip with Save Comps to Batch.
    /// Empty when no batch target is being configured.</summary>
    [ObservableProperty] private string _batchConfigText = "";
    public bool IsBatchConfiguring => !string.IsNullOrEmpty(BatchConfigText);
    partial void OnBatchConfigTextChanged(string value) => OnPropertyChanged(nameof(IsBatchConfiguring));

    /// <summary>Set by the batch coordinator; invoked by Save Comps to Batch.</summary>
    public Action? SaveCompsToBatchRequested { get; set; }

    [RelayCommand]
    private void SaveCompsToBatch()
    {
        if (IsRunning) { Status = "Wait for comp-star selection to finish."; return; }
        if (!Rows.Any(r => r.Selected && r.IsIncluded && r.Source is not null))
        {
            Status = "No comparison star is included — run the selection, or include at least one comp, before saving.";
            return;
        }
        SaveCompsToBatchRequested?.Invoke();
    }

    public BatchSetupService.CompSnapshot TakeBatchSnapshot(BatchSetupService.TargetSnapshot target) => new()
    {
        Target = target,
        Stars = Stars.ToList(),
        SelectedRows = Rows.Where(r => r.Selected && r.Source is not null)
            .Select(r => new BatchSetupService.CompRowSnapshot(Stars.IndexOf(r.Source!), r.Label, r.StatusGlyph, r.Reason, r.IsIncluded))
            .Where(r => r.StarIndex >= 0).ToList(),
        RejectedRows = Rows.Where(r => !r.Selected)
            .Select(r => new BatchSetupService.RejectedRowSnapshot(r.X, r.Y, r.Mag, r.MagSource, r.CatalogSource, r.Reason)).ToList(),
        RejectedStars = RejectedStars.ToList(),
        TargetInfo = TargetInfo,
        TargetRaCorrected = TargetRaCorrected, TargetDecCorrected = TargetDecCorrected,
        TargetGMag = TargetGMag, TargetBpRp = TargetBpRp,
        TargetNeighbors = TargetNeighbors?.Select(n => new[] { n.Ra, n.Dec }).ToList(),
        TargetNeighborWarning = TargetNeighborWarning,
        ReferenceFramePath = ReferenceFramePath,
        FieldStars = FieldStars.ToList(),
        FieldCatalog = FieldCatalog.ToList(),
        Log = Log,
        SavedUtc = DateTime.UtcNow,
    };

    /// <summary>Puts a saved comp selection back on this tab (no new selection run), exactly as
    /// it was saved: the same comps, labels, included/excluded ticks, manual additions and
    /// rejected candidates, plus the target's corrected position and neighbors.</summary>
    public void RestoreBatchSnapshot(BatchSetupService.CompSnapshot s)
    {
        if (IsRunning) _cts?.Cancel();
        Stars.Clear(); RejectedStars.Clear(); Rows.Clear(); TargetRows.Clear();
        foreach (var st in s.Stars) Stars.Add(st);
        foreach (var rj in s.RejectedStars) RejectedStars.Add(rj);
        TargetInfo = s.TargetInfo;
        TargetRaCorrected = s.TargetRaCorrected; TargetDecCorrected = s.TargetDecCorrected;
        TargetGMag = s.TargetGMag; TargetBpRp = s.TargetBpRp;
        TargetNeighbors = s.TargetNeighbors?.Where(a => a.Length == 2).Select(a => (a[0], a[1])).ToList();
        TargetNeighborWarning = s.TargetNeighborWarning;
        ReferenceFramePath = s.ReferenceFramePath;
        FieldStars = s.FieldStars ?? [];
        FieldCatalog = s.FieldCatalog ?? [];
        if (s.TargetInfo is { } t)
            TargetRows.Add(new CompRow(true, "", "Target", t.X ?? 0, t.Y ?? 0, t.EstMag, t.EstMagSource ?? "—",
                _data.FilterCode, t.FwhmPx, t.Snr, "Target", 0.0, t.BpRp, t.Ruwe,
                t.Saturated ? "saturated on the reference frame" : null)
                { NameOverride = string.IsNullOrWhiteSpace(_data.TargetName) ? t.DisplayName : $"{_data.TargetName} ({t.DisplayName})" });
        HasTargetRow = TargetRows.Count > 0;
        foreach (var r in s.SelectedRows)
        {
            if (r.StarIndex < 0 || r.StarIndex >= Stars.Count) continue;
            var st = Stars[r.StarIndex];
            Rows.Add(new CompRow(true, r.Glyph, r.Label, st.X, st.Y, st.Mag, st.MagSource, st.FilterBand,
                st.FwhmPx, st.Snr, st.CatalogSource, st.SepArcsec, st.BpRp, st.Ruwe, r.Reason, st) { IsIncluded = r.Included });
        }
        foreach (var r in s.RejectedRows)
            Rows.Add(new CompRow(false, "✗", null, r.X, r.Y, r.Mag, r.MagSource, null, null, null, r.CatalogSource, null, null, null, r.Reason));
        Log = s.Log;
        Status = $"Comps from the batch setup: {s.IncludedCount} included (saved {s.SavedUtc.ToLocalTime():yyyy-MM-dd HH:mm}).";
    }

    /// <summary>Called when the target is re-picked on the image: the last run's corrected target
    /// position no longer applies, so Photometry and the Field Viewer use the picked position.</summary>
    public void ForgetTargetCorrection()
    {
        TargetRaCorrected = null;
        TargetDecCorrected = null;
    }
}
