using System;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>
/// Diagnostic-log trail for the Period Analysis tab, so every run can be reconstructed from the
/// session log: a settings line at the start of each run (Analyze, Find Frequencies, Check
/// Blazhko) and one line per action (files loaded / removed / cleared, results saved) and per
/// setting change (Preset, Target type, Align, Band). Typed number fields (Min/Max period, Max
/// frequencies, Min S/N) are not logged per keystroke; their values are in each run's settings line.
/// </summary>
public partial class PeriodAnalysisViewModel
{
    private static void LogAction(string text)
    {
        // every run starts with a settings line, so set the shared spectrum worker count here too
        MultiFrequencyService.MaxParallel = System.Math.Max(1, ConfigService.Current.MaxParallelWorkers);
        SessionLogService.Write($"[PeriodAnalysis] {text}");
    }

    /// <summary>The settings a run uses, as one line.</summary>
    private string SettingsLine(string run) =>
        $"{run} — settings: Preset {SelectedPreset?.Name ?? "—"} · Target type {SelectedTargetType?.Name ?? "—"} · " +
        $"Min/Max period {MinPeriodDays:0.###}–{MaxPeriodDays:0.###} d · Align nights {(AlignZeroPoints ? "ON" : "OFF")} · " +
        $"Band {(HasMultipleBands ? SelectedBand ?? "—" : (string.IsNullOrEmpty(BandLabel) ? "—" : BandLabel + " (only band)"))}" +
        (run == "Find Frequencies" ? $" · Max frequencies {MaxFrequencies} · Min S/N {MinSnr:0.#}" : "") +
        $" · {LoadedFiles.Count} file(s) · {Math.Max(1, ConfigService.Current.MaxParallelWorkers)} parallel worker(s)";

    partial void OnSelectedPresetChanged(PeriodPreset? oldValue, PeriodPreset? newValue)
    {
        if (oldValue is not null && newValue is not null && oldValue != newValue)
            LogAction($"Preset changed: {oldValue.Name} → {newValue.Name}");
    }

    partial void OnSelectedTargetTypeChanged(TargetTypeOption? oldValue, TargetTypeOption? newValue)
    {
        if (oldValue is not null && newValue is not null && oldValue != newValue)
            LogAction($"Target type changed: {oldValue.Name} → {newValue.Name}");
    }

    partial void OnAlignZeroPointsChanged(bool value) =>
        LogAction($"Align night-to-night zero points turned {(value ? "ON" : "OFF")}");

    partial void OnSelectedBandChanged(string? oldValue, string? newValue)
    {
        if (newValue is not null && oldValue != newValue)
            LogAction(oldValue is null ? $"Band set to {newValue}" : $"Band changed: {oldValue} → {newValue}");
    }
}
