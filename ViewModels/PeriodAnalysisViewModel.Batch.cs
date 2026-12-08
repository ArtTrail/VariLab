using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>
/// #89 — Period Analysis batch mode. The user picks a parent folder; every subfolder (with all the
/// AAVSO exports anywhere beneath it) is one data set, and AAVSO exports lying directly in the parent
/// folder are grouped by target name. A data set is analyzed only when every file in it is for the
/// same target. Each one starts from an empty list (exactly as Clear Loaded), is analyzed with the
/// tab's current settings and saved like a manual Save Results into the chosen output folder.
/// </summary>
public partial class PeriodAnalysisViewModel
{
    [ObservableProperty] private bool _isBatchRunning;
    [ObservableProperty] private string _batchStatus = "";
    private bool _batchCanceled;
    private Task? _publishedTask;

    /// <summary>Set by the view: a two-button popup (title, message, confirm text, cancel text) → true if confirmed.</summary>
    public Func<string, string, string, string, Task<bool>>? ConfirmFunc { get; set; }

    /// <summary>Set by the view's code-behind. Pick the parent folder for a batch run.</summary>
    public Func<Task<string?>>? PickBatchFolderFunc { get; set; }

    /// <summary>One batch data set: a label, its files, and the target name(s) found in each file.</summary>
    private sealed record BatchGroup(string Label, IReadOnlyList<string> Files,
                                     IReadOnlyList<(string File, IReadOnlyList<string> Names)> PerFile)
    {
        public List<string> Targets => PerFile.SelectMany(p => p.Names)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsAavsoExport(string path) =>
        Path.GetFileName(path).Contains("aavso", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> NamesIn(string file)
    {
        try { return LightCurveFileLoader.Load(new[] { file }, targetFilter: null).TargetNames; }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>Subfolders first (alphabetical), each with every AAVSO export beneath it; then the
    /// AAVSO exports directly in the parent folder, grouped by target name. A loose file naming more
    /// than one target becomes its own group (and is skipped as mixed).</summary>
    private static List<BatchGroup> BuildBatchGroups(string parent)
    {
        var groups = new List<BatchGroup>();
        foreach (var sub in Directory.GetDirectories(parent).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var files = LightCurveFileLoader.GatherAavsoFiles(sub);
            if (files.Count == 0) continue;
            groups.Add(new BatchGroup(Path.GetFileName(sub), files,
                files.Select(f => (f, NamesIn(f))).ToList()));
        }

        var loose = Directory.EnumerateFiles(parent, "*.txt", SearchOption.TopDirectoryOnly)
            .Where(IsAavsoExport).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f => (File: f, Names: NamesIn(f))).ToList();
        foreach (var g in loose.Where(x => x.Names.Count == 1)
                               .GroupBy(x => x.Names[0], StringComparer.OrdinalIgnoreCase)
                               .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            groups.Add(new BatchGroup($"{g.Key} (files in the parent folder)", g.Select(x => x.File).ToList(),
                g.Select(x => (x.File, x.Names)).ToList()));
        foreach (var x in loose.Where(x => x.Names.Count != 1))
            groups.Add(new BatchGroup($"{Path.GetFileName(x.File)} (in the parent folder)", new[] { x.File },
                new[] { (x.File, x.Names) }));
        return groups;
    }

    // Concurrent so the second press (Cancel Batch) can run while the batch is in progress.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task BatchAnalyze()
    {
        if (IsBatchRunning)
        {
            _batchCanceled = true;
            _analyzeCts?.Cancel();
            Status = "Canceling the batch…";
            return;
        }
        if (IsBusy) return;
        if (!(MaxPeriodDays > MinPeriodDays) || MinPeriodDays <= 0)
        {
            Status = "Max period must be greater than Min period, and both positive.";
            return;
        }
        if (PickBatchFolderFunc is null || PickSaveFolderFunc is null) return;

        var parent = await PickBatchFolderFunc();
        if (string.IsNullOrWhiteSpace(parent)) return;
        List<BatchGroup> groups;
        try { groups = BuildBatchGroups(parent); }
        catch (Exception ex) { Status = $"Couldn't read {parent}: {ex.Message}"; return; }
        if (groups.Count == 0)
        {
            Status = $"Batch: no AAVSO export (*aavso*.txt) files found in or under {parent}.";
            LogAction($"Batch: {parent} — no AAVSO exports found");
            return;
        }

        var outDir = await PickSaveFolderFunc();
        if (string.IsNullOrWhiteSpace(outDir)) { Status = "Batch canceled (no output folder chosen)."; return; }

        // Band and file count vary per data set (each one's own band with the most points), so the
        // header lists only the settings shared by the whole batch.
        string settings = $"Batch — settings: Preset {SelectedPreset?.Name ?? "—"} · Target type {SelectedTargetType?.Name ?? "—"} · " +
                          $"Min/Max period {MinPeriodDays:0.###}–{MaxPeriodDays:0.###} d · Align nights {(AlignZeroPoints ? "ON" : "OFF")} · " +
                          $"Band: the one with the most points in each data set · {Math.Max(1, ConfigService.Current.MaxParallelWorkers)} parallel worker(s)";
        LogAction($"Batch: {parent} — {groups.Count} data set(s); results to {outDir}");
        LogAction(settings);

        var lines = new List<string>();
        int done = 0, skipped = 0, failed = 0, notRun = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _batchCanceled = false;
        IsBatchRunning = true;
        try
        {
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (_batchCanceled) { notRun++; lines.Add($"NOT RUN   {g.Label}: the batch was canceled."); continue; }
                BatchStatus = $"Batch {i + 1} of {groups.Count}: {g.Label} ({g.Files.Count} file(s))";

                // Same target only: every file in the data set must name the same one target.
                var targets = g.Targets;
                if (targets.Count != 1)
                {
                    skipped++;
                    var sb = new StringBuilder(targets.Count == 0
                        ? $"SKIPPED   {g.Label}: no target name found in its file(s)."
                        : $"SKIPPED   {g.Label}: more than one target ({string.Join(", ", targets)}). Files:");
                    if (targets.Count > 0)
                        foreach (var (file, names) in g.PerFile)
                            sb.Append($"\n            {Path.GetFileName(file)}: {(names.Count == 0 ? "no data rows" : string.Join(", ", names))}");
                    lines.Add(sb.ToString());
                    LogAction($"Batch: {g.Label} skipped — {(targets.Count == 0 ? "no target name" : "mixed targets " + string.Join(", ", targets))}");
                    continue;
                }

                // Clean start for every data set, exactly as Clear Loaded.
                ClearLoaded();
                AddFiles(g.Files);
                if (!HasLoaded)
                {
                    failed++;
                    lines.Add($"FAILED    {g.Label} [{targets[0]}]: {LoadedSummary.Replace('\n', ' ')}");
                    continue;
                }

                _publishedTask = null;
                await Analyze();
                if (_batchCanceled) { notRun++; lines.Add($"NOT RUN   {g.Label} [{targets[0]}]: canceled during the analysis."); continue; }
                if (!HasResult && _aperiodic is null)
                {
                    failed++;
                    lines.Add($"FAILED    {g.Label} [{targets[0]}]: {Status}");
                    continue;
                }
                // Let the VSX comparison finish so it is included in the saved summary.
                if (_publishedTask is { } pt) await Task.WhenAny(pt, Task.Delay(TimeSpan.FromSeconds(30)));

                try
                {
                    var (baseDir, _) = SaveResultsTo(outDir);
                    done++;
                    string what = _result is { } r
                        ? $"P = {r.AdoptedPeriodD:F6} ± {r.PErrRescaledD:F6} d [{r.Confidence}]{(r.Significant ? "" : ", NOT significant")}, " +
                          $"{r.NPoints} pts, baseline {r.BaselineDays:0.#} d"
                        : $"no period search (irregular / aperiodic): {AperiodicVerdict}";
                    string band = HasMultipleBands ? $", band {BandLabel}" : "";
                    lines.Add($"DONE      {g.Label} [{targets[0]}], {g.Files.Count} file(s){band}: {what}\n            → {baseDir}");
                }
                catch (Exception ex)
                {
                    failed++;
                    lines.Add($"FAILED    {g.Label} [{targets[0]}]: analyzed, but saving failed: {ex.Message}");
                    LogAction($"Batch: {g.Label} save failed: {ex.Message}");
                }
            }
        }
        finally
        {
            IsBatchRunning = false;
            BatchStatus = "";
            sw.Stop();
        }

        string head = $"Period Analysis batch — {DateTime.Now:yyyy-MM-dd HH:mm}\n" +
                      $"Parent folder : {parent}\nOutput folder : {outDir}\n{settings}\n" +
                      $"Data sets     : {groups.Count}  —  {done} done, {skipped} skipped, {failed} failed" +
                      (notRun > 0 ? $", {notRun} not run (canceled)" : "") +
                      $"  ({(int)sw.Elapsed.TotalMinutes}:{sw.Elapsed.Seconds:00})\n";
        string report = head + "\n" + string.Join("\n", lines) + "\n";
        string? reportPath = null;
        try
        {
            reportPath = Path.Combine(outDir, $"PeriodAnalysis_Batch_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
            File.WriteAllText(reportPath, report, Encoding.UTF8);
        }
        catch (Exception ex) { LogAction($"Batch: couldn't write the summary file: {ex.Message}"); reportPath = null; }
        LogResult("Batch summary", report);

        Status = $"Batch {(notRun > 0 ? "canceled" : "done")}: {done} of {groups.Count} data set(s) analyzed and saved" +
                 (skipped > 0 ? $", {skipped} skipped" : "") + (failed > 0 ? $", {failed} failed" : "") +
                 (reportPath is not null ? $". Summary: {reportPath}" : ".");
        // A short popup; the full per-target summary is in the file, opened only if the user asks.
        string counts = $"{done} of {groups.Count} data set(s) analyzed and saved" +
                        (skipped > 0 ? $", {skipped} skipped" : "") + (failed > 0 ? $", {failed} failed" : "") +
                        (notRun > 0 ? $", {notRun} not run (canceled)" : "") + ".";
        string title = notRun > 0 ? "Batch canceled" : "Batch finished";
        if (reportPath is not null && ConfirmFunc is not null)
        {
            if (await ConfirmFunc(title, $"{counts}\n\nThe summary is saved in the output folder.", "Open Summary", "Close"))
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(reportPath) { UseShellExecute = true }); }
                catch (Exception ex) { Status = $"Couldn't open the summary: {ex.Message}"; }
            }
        }
        else if (ShowInfoFunc is not null)
            await ShowInfoFunc(title, counts + (reportPath is null ? "  The summary file couldn't be written; see the session log." : ""));
    }
}
