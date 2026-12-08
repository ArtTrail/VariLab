using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VariLab.ViewModels;

namespace VariLab.Services;

/// <summary>
/// Drives the full Data -&gt; Comp Stars -&gt; Photometry -&gt; Results pipeline across a list of
/// targets, one at a time, for the Batch Process window. Deliberately does NOT reimplement any
/// of that pipeline — it constructs the exact same ViewModel graph MainWindowViewModel already
/// wires up (no View/Window needed, since none of those ViewModels have any View dependency) and
/// invokes the same RunCommand a button click already calls. Every success/failure already lands
/// on disk exactly the way a manual run's does, via the existing VariLab_Results_.../
/// VariLab_FAILED_... mechanism (FailureReportService) built into those ViewModels — this service
/// only adds progress narration and the one Data-tab-level failure case
/// (LookUpCoordinates isn't itself wired to FailureReportService, since a failed lookup during
/// manual use isn't a dead end the way it is here) and per-target subfolder creation.
/// </summary>
public static class BatchRunService
{
    /// <summary>Replaces characters invalid in a Windows folder name — target names are used
    /// as-is for the per-target subfolder, no assumption about their format (unlike this
    /// project's own "V{N} Cen" convention, kept generic on purpose).</summary>
    private static string SanitizeForPath(string s) =>
        string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    /// <summary>One target of a batch. Manual = run with the comps and photometry settings saved
    /// while configuring it (no new comp selection); Auto = look up, select comps and measure
    /// automatically, as before.</summary>
    public sealed record BatchJob(string Name, bool Manual,
        BatchSetupService.CompSnapshot? Comps = null, BatchSetupService.PhotometrySnapshot? Photometry = null);

    /// <summary>How Auto targets size the aperture: "Auto" (1.7 x FWHM), "Fixed" (Multiplier x FWHM,
    /// annulus following, never closer than 3-5 x FWHM), or "Sweep" (measure SweepMultipliers plus Auto
    /// and use the size with the least target point-to-point scatter — ApertureSweepService.PickBest).</summary>
    public sealed record AutoApertureOptions(string Mode, double Multiplier, IReadOnlyList<double> SweepMultipliers)
    {
        public string Describe() => Mode switch
        {
            "Fixed" => $"fixed {Multiplier:0.##} x FWHM",
            "Sweep" => $"Aperture Sweep of " +
                       (SweepMultipliers.Count > 6
                           ? $"{SweepMultipliers.Min():0.0#}–{SweepMultipliers.Max():0.0#} ({SweepMultipliers.Count} sizes)"
                           : string.Join(", ", SweepMultipliers.Select(m => m.ToString("0.##")))) +
                       " x FWHM (+ 1.0 and Auto), lowest target point-to-point scatter within 0.10 mag of the 1.0 x level",
            _ => "Auto (1.7 x FWHM)",
        };
    }

    /// <summary>Auto-only batch (the original call): every target selected automatically.</summary>
    public static Task RunAsync(string inputDirectory, string resultsBaseDirectory, IReadOnlyList<string> targetNames,
        bool runAperture, bool runPsfFit, string filterCode, string? aavsoObserverCode, int maxCompStars,
        IProgress<string> progress, CancellationToken ct, Func<string, Task>? onPlotProduced = null,
        Action<int, int, string>? onTargetStart = null) =>
        RunAsync(inputDirectory, resultsBaseDirectory, targetNames.Select(n => new BatchJob(n, false)).ToList(),
            runAperture, runPsfFit, filterCode, aavsoObserverCode, maxCompStars, progress, ct, onPlotProduced, onTargetStart);

    public static async Task RunAsync(
        string inputDirectory,
        string resultsBaseDirectory,
        IReadOnlyList<BatchJob> jobs,
        bool runAperture,                 // Auto targets
        bool runPsfFit,                   // Auto targets
        string filterCode,
        string? aavsoObserverCode,
        int maxCompStars,
        IProgress<string> progress,
        CancellationToken ct,
        Func<string, Task>? onPlotProduced = null,
        Action<int, int, string>? onTargetStart = null,
        AutoApertureOptions? autoAperture = null)
    {
        var data       = new DataViewModel(autoDetectTarget: false);   // no OBJECT-header lookup racing the batch's own
        var compStars  = new CompStarsViewModel(data);
        var photometry = new PhotometryViewModel(data, compStars) { PersistSizing = false };
        var results    = new ResultsViewModel(data, compStars, photometry);

        // Results is run explicitly per-mode in the per-target loop below (via
        // RunResultsAndMaybePopupAsync) instead of through photometry.Completed, so each
        // mode's own onPlotProduced check (issue #10) can run right after that mode's export
        // finishes — Completed is a plain synchronous Action with no way to await a callback
        // from it. ResultsViewModel.Run() is itself synchronous (RelayCommand, not
        // AsyncRelayCommand), so Execute(null) already blocks until AutoExportAll is done;
        // there's no race to worry about either way.

        // Without this, Cancel only ever took effect at the next target boundary (the
        // ThrowIfCancellationRequested() below) — each ViewModel's Run() spins up its own
        // private CancellationTokenSource with no link to this method's ct, so canceling a
        // batch mid-target (e.g. partway through a 900-frame PSF Fit run) previously did
        // nothing until that whole target finished. Linking both here makes Cancel interrupt
        // whichever stage is actually in flight.
        compStars.ExternalCancellationToken  = ct;
        photometry.ExternalCancellationToken = ct;

        // Every relayed/reported line is prefixed with whichever target the loop below is
        // currently on — once the "=== {targetName} ===" header line scrolls out of view (this
        // fires many times per second during PSF Fit), there'd otherwise be no way to tell which
        // target a given progress line belongs to.
        var currentTarget = "";

        // Issue #58: batch-level milestones (target x of y, resolved, lookup failed, skipped,
        // done) went ONLY to the in-app Progress Log via progress.Report — never to the
        // diagnostics .log file, whose only batch-run content is the raw per-frame
        // [Stone]/[PsfFit] lines. So a finished batch (or one whose last target failed early,
        // before any engine line) looked exactly like a hang in the file: its last line was a
        // mid-target engine entry with nothing after it. Mirror each milestone into the session
        // log too, so the file is self-contained and a completed run is visibly complete. The
        // per-frame Status relays below stay in-app only (they'd flood the file and the engine
        // already logs its own progress there).
        void Milestone(string msg)
        {
            progress.Report(msg);
            SessionLogService.Write($"[Batch] {msg.Trim()}");
        }

        // CompStarsViewModel.Run()/PhotometryViewModel.Run() already update their own Status
        // property live (frame-by-frame for PSF Fit) — that's what the Comp Stars/Photometry
        // tabs show in real time. Relaying every Status change into progress.Report here gives
        // the Batch window the same live view instead of going quiet for the full duration of
        // each stage and only reporting once it's completely finished.
        compStars.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CompStarsViewModel.Status))
                progress.Report($"  {currentTarget}  Comp Stars: {compStars.Status}");
        };
        photometry.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PhotometryViewModel.Status))
                progress.Report($"  {currentTarget}  {(photometry.IsPsfFit ? "PSF Fit" : "Aperture")}: {photometry.Status}");
        };

        // No interactive owner for a headless run — always continue past a VSP/Gaia/APASS
        // source failure with whatever did respond, matching the choice made by hand for every
        // one of these prompts during manual batch processing. NotifyPlateSolveRequired/
        // NotifyTargetNotInFrame/NotifyTargetOffFrame are left unwired on purpose: each is only
        // invoked "if not null" and has no real "continue anyway" option to offer even when a
        // human is watching, so leaving them null already produces the correct headless
        // behavior (straight through to the existing failure-reporting path).
        compStars.ConfirmOnSourceFailure = (_, _) => Task.FromResult(true);

        data.FilterCode        = filterCode;
        data.AavsoObserverCode = aavsoObserverCode ?? "";
        compStars.MaxCompStars = maxCompStars;

        // Setting InputDirectory (both here and inside DataViewModel's own constructor, which
        // restores the last-used directory from config) triggers a fire-and-forget auto-detect
        // of Target Name + a lookup, from whatever OBJECT header the first FITS frame happens to
        // have — stale, and not awaited by DataViewModel itself. Left to race against this
        // service's own per-target lookups, it could occasionally clobber the first target's
        // resolved RA/Dec with garbage. Waiting for it to settle once, up front, costs a few
        // seconds total for the whole batch and avoids the race entirely.
        data.InputDirectory = inputDirectory;
        await Task.Delay(500, ct);
        var waited = 0;
        while (data.IsLookingUp && waited < 15000)
        {
            await Task.Delay(250, ct);
            waited += 250;
        }

        // AutoDetectFromFitsAsync (fired by the InputDirectory setter above) reads the first
        // FITS frame's own FILTER header and can overwrite FilterCode with a value that isn't
        // one of DataViewModel's known FilterOptions (MatchFilterOption falls through to the
        // raw header string on no match) — and it does this before IsLookingUp even goes true,
        // so the wait loop above doesn't reliably guard it. Re-assert the user's chosen filter
        // now that any auto-detect has had time to run, so it always wins as the final value.
        data.FilterCode = filterCode;

        // Issue #54 — a mixed-band input folder blends filters into one light curve. In a headless
        // batch there's no Data-tab banner to see it, so record it as a milestone (in-app Progress
        // Log + diagnostics file). The batch still runs — the operator may intend it — but it's no
        // longer silent. Scanned directly here (header-only) rather than reading data's async
        // auto-detect, whose scan may not have finished by the time the wait loop above returns.
        var batchFilters = FitsHeaderService.GetDistinctFilters(inputDirectory);
        if (batchFilters.Count > 1)
            Milestone($"⚠  Mixed-filter input folder ({batchFilters.Count}: {string.Join(", ", batchFilters)}) " +
                      "— all bands will be combined into each target's light curve.");

        // Pre-filter blanks so the "x of y" count (issue #32) matches the real number of
        // targets actually processed, and the index stays contiguous.
        var list = jobs.Where(j => j.Name.Trim().Length > 0).ToList();
        var names = list.Select(j => j.Name.Trim()).ToList();
        // the sizing every Auto target uses: the Photometry tab's remembered (Settings) sizing
        var autoSizing = photometry.TakeBatchSnapshot();
        for (int ti = 0; ti < names.Count; ti++)
        {
            ct.ThrowIfCancellationRequested();
            var job = list[ti];
            var targetName = names[ti];
            currentTarget = targetName;

            onTargetStart?.Invoke(ti + 1, names.Count, targetName);   // issue #32: "Target x of y" + per-target timer reset
            Milestone($"=== {targetName}  ({ti + 1} of {names.Count}) ===");

            var targetDir = Path.Combine(resultsBaseDirectory, SanitizeForPath(targetName));
            Directory.CreateDirectory(targetDir);
            data.OutputDirectory = targetDir;
            data.OutputDirUserSet = true;

            bool doAperture = runAperture, doPsf = runPsfFit;
            if (job.Manual && job.Comps is { } saved && job.Photometry is { } ph)
            {
                // Manual target: the position, comps and settings saved while configuring it.
                data.ApplyTargetSnapshot(saved.Target);
                compStars.RestoreBatchSnapshot(saved);
                photometry.ApplyBatchSnapshot(ph);
                doAperture = ph.IsAperture; doPsf = ph.IsPsfFit;
                Milestone($"  Manual: saved comps ({saved.IncludedCount} included, saved {saved.SavedUtc.ToLocalTime():yyyy-MM-dd HH:mm}); {ph.Describe()}");
                if (compStars.Rows.Count(r => r.Selected && r.IsIncluded) == 0)
                {
                    Milestone("  skipped photometry: the saved setup has no included comp");
                    continue;
                }
            }
            else
            {
                if (job.Manual) Milestone("  ⚠ Manual target without a saved setup — running it automatically");
                var sz = autoAperture switch
                {
                    { Mode: "Fixed" } a => autoSizing with { ApertureManual = true, ApertureMultiplier = a.Multiplier, AnnulusFollowsAperture = true },
                    { Mode: "Auto" } or { Mode: "Sweep" } => autoSizing with { ApertureManual = false },
                    _ => autoSizing,
                };
                photometry.ApplyBatchSnapshot(sz with { IsAperture = runAperture, IsPsfFit = runPsfFit });
                data.TargetName = targetName;
                await data.LookUpCoordinatesCommand.ExecuteAsync(null);
                if (!data.TargetResolved)
                {
                    Milestone($"  lookup failed: {data.Status}");
                    // "Lookup", not "N/A": the mode tag goes into the folder name, and "/" split it into two folders.
                    FailureReportService.Write(targetDir, targetName, "Lookup", inputDirectory, "Data", data.Status);
                    continue;
                }
                Milestone($"  Auto: {data.Status}");

                await compStars.RunCommand.ExecuteAsync(null);
                if (compStars.Stars.Count == 0)
                {
                    Milestone("  skipped photometry: no usable comp stars");
                    continue;
                }
                if (autoAperture is { Mode: "Sweep" } sw && doAperture)
                {
                    Milestone($"  Aperture Sweep: {sw.Describe()}…");
                    var sweepProgress = new Progress<string>(m => progress.Report($"  {currentTarget}  Sweep: {m}"));
                    var chosen = await photometry.AutoSweepAsync(sw.SweepMultipliers, sweepProgress, ct, targetDir);
                    Milestone(chosen is null ? "  Aperture Sweep: no size could be chosen — using Auto (1.7 x FWHM)" : $"  Aperture Sweep: {chosen}");
                }
                else if (autoAperture is not null && doAperture) Milestone($"  Aperture: {autoAperture.Describe()}");
            }

            // IsAperture/IsPsfFit stopped being mutually exclusive when the interactive tab
            // gained "run both" support (issue #9) — Batch still wants exactly one mode per
            // RunCommand call, so both flags are set explicitly every time rather than relying
            // on the old auto-reset-the-other-one behavior that no longer exists.
            if (doAperture)
            {
                photometry.IsAperture = true;
                photometry.IsPsfFit   = false;
                await photometry.RunCommand.ExecuteAsync(null);
                await RunResultsAndMaybePopupAsync(results, onPlotProduced);
            }
            if (doPsf)
            {
                photometry.IsAperture = false;
                photometry.IsPsfFit   = true;
                await photometry.RunCommand.ExecuteAsync(null);
                await RunResultsAndMaybePopupAsync(results, onPlotProduced);
            }

            Milestone($"=== {targetName} done ===");
        }
    }

    /// <summary>Awaits the Results export for whichever mode just finished, then invokes
    /// onPlotProduced (issue #10, gated behind BatchViewModel's "Pop up the results plot"
    /// checkbox) only if a genuinely new PNG came out of it — AutoExportAll resets
    /// LastVariabilityPngPath back to its previous value on its own failure path, and leaves
    /// it untouched entirely if there were no points to export at all, so a plain null-check
    /// isn't enough to avoid re-showing a stale plot from an earlier target/mode.</summary>
    private static async Task RunResultsAndMaybePopupAsync(ResultsViewModel results, Func<string, Task>? onPlotProduced)
    {
        // ResultsViewModel.Run() is a plain synchronous void method (RelayCommand, not
        // AsyncRelayCommand — it has no ExecuteAsync), so Execute(null) already blocks until
        // AutoExportAll fully finishes; no race with the popup check below.
        var pngBefore = results.LastVariabilityPngPath;
        results.RunCommand.Execute(null);
        if (onPlotProduced is not null &&
            results.LastVariabilityPngPath is { } pngAfter &&
            pngAfter != pngBefore)
        {
            await onPlotProduced(pngAfter);
        }
    }
}
