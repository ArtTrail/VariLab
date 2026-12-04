using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>
/// Automator (Tools menu), modeled on TransitLab's: watch a folder that receives calibrated,
/// plate-solved frames during the night; at the set time, process them unattended — the target
/// from the frames' OBJECT header, the filter from FILTER — through the normal pipeline
/// (BatchRunService, one Auto target): comps, photometry (Aperture with Auto / fixed / Aperture
/// Sweep sizing, and/or PSF Fit), Results export, optionally popping up the result plots.
/// </summary>
public partial class AutomatorViewModel : ViewModelBase
{
    private readonly AppConfig _cfg = ConfigService.Current;

    public AutomatorViewModel()
    {
        _monitorFolder = _cfg.AutomatorFolder;
        _startTime = _cfg.AutomatorStartTime;
        _outputFolder = _cfg.AutomatorOutputFolder;
        _apertureMode = AutoApertureModes.Contains(_cfg.AutomatorAperture) ? _cfg.AutomatorAperture : AutoApertureModes[0];
        _multiplier = _cfg.AutomatorMultiplier is >= 0.5 and <= 4 ? _cfg.AutomatorMultiplier : 1.5;
        _sweepText = string.IsNullOrWhiteSpace(_cfg.AutomatorSweep) ? "0.8, 0.9, 1.0, 1.1, 1.2, 1.3, 1.4, 1.5, 1.6, 1.7, 1.8, 1.9, 2.0, 2.1, 2.2, 2.3, 2.4, 2.5, 2.6, 2.7" : _cfg.AutomatorSweep;
        _runAperture = _cfg.AutomatorRunAperture;
        _runPsfFit = _cfg.AutomatorRunPsfFit;
        _popUpResults = _cfg.AutomatorPopUp;
    }

    public static string[] AutoApertureModes => BatchViewModel.AutoApertureModes;

    [ObservableProperty] private string _monitorFolder;
    [ObservableProperty] private string _outputFolder;         // blank = the monitored folder's parent
    [ObservableProperty] private string _startTime;            // "HH:mm" 24-hour; blank = process now
    [ObservableProperty] private string _apertureMode;
    [ObservableProperty] private double _multiplier;
    [ObservableProperty] private string _sweepText;
    [ObservableProperty] private bool   _runAperture;
    [ObservableProperty] private bool   _runPsfFit;
    [ObservableProperty] private bool   _popUpResults;
    [ObservableProperty] private bool   _isArmed;
    [ObservableProperty] private bool   _isProcessing;
    [ObservableProperty] private string _automationStatus = "Not armed.";
    [ObservableProperty] private string _countdownText = "";
    [ObservableProperty] private string _framesText = "";
    [ObservableProperty] private string _log = "";

    public bool IsFixed => ApertureMode.StartsWith("Fixed");
    public bool IsSweep => ApertureMode.StartsWith("Aperture Sweep");
    public bool CanEdit => !IsArmed;

    partial void OnApertureModeChanged(string value) { OnPropertyChanged(nameof(IsFixed)); OnPropertyChanged(nameof(IsSweep)); Persist(); }
    partial void OnMonitorFolderChanged(string value) { Persist(); UpdateFrameCount(); }
    partial void OnStartTimeChanged(string value) => Persist();
    partial void OnOutputFolderChanged(string value) => Persist();
    partial void OnMultiplierChanged(double value) => Persist();
    partial void OnSweepTextChanged(string value) => Persist();
    partial void OnRunApertureChanged(bool value) => Persist();
    partial void OnRunPsfFitChanged(bool value) => Persist();
    partial void OnPopUpResultsChanged(bool value) => Persist();
    partial void OnIsArmedChanged(bool value) { OnPropertyChanged(nameof(CanEdit)); ArmCommand.NotifyCanExecuteChanged(); DisarmCommand.NotifyCanExecuteChanged(); }

    private void Persist()
    {
        _cfg.AutomatorFolder = MonitorFolder ?? ""; _cfg.AutomatorStartTime = StartTime ?? "";
        _cfg.AutomatorOutputFolder = OutputFolder ?? "";
        _cfg.AutomatorAperture = ApertureMode ?? AutoApertureModes[0]; _cfg.AutomatorMultiplier = Multiplier;
        _cfg.AutomatorSweep = SweepText ?? ""; _cfg.AutomatorRunAperture = RunAperture; _cfg.AutomatorRunPsfFit = RunPsfFit;
        _cfg.AutomatorPopUp = PopUpResults;
        ConfigService.Save();
    }

    // ── Injected by the window ──────────────────────────────────────────────────────────
    public Func<string?, Task<string?>>? BrowseFolderFunc { get; set; }
    public Func<string, Task>? ShowPlotFunc { get; set; }
    public Action? CloseCallback { get; set; }

    [RelayCommand] private void Close() => CloseCallback?.Invoke();

    [RelayCommand]
    private async Task BrowseFolder()
    {
        if (BrowseFolderFunc is null || IsArmed) return;
        var p = await BrowseFolderFunc(MonitorFolder);
        if (!string.IsNullOrWhiteSpace(p)) MonitorFolder = p;
    }

    [RelayCommand]
    private async Task BrowseOutputFolder()
    {
        if (BrowseFolderFunc is null || IsArmed) return;
        var p = await BrowseFolderFunc(string.IsNullOrWhiteSpace(OutputFolder) ? MonitorFolder : OutputFolder);
        if (!string.IsNullOrWhiteSpace(p)) OutputFolder = p;
    }

    /// <summary>Where results go: the Output folder when set, else the monitored folder's parent.</summary>
    private string ResolveOutputDir() =>
        !string.IsNullOrWhiteSpace(OutputFolder) ? OutputFolder.Trim()
        : Directory.GetParent(MonitorFolder.TrimEnd('\\', '/'))?.FullName ?? MonitorFolder;

    private void AppendLog(string s)
    {
        Log += s + "\n";
        if (Log.Length > 100_000) Log = Log[^80_000..];
    }

    private void UpdateFrameCount()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(MonitorFolder) || !Directory.Exists(MonitorFolder)) { FramesText = ""; return; }
            var files = FitsHeaderService.FindAllFits(MonitorFolder);
            if (files.Length == 0) { FramesText = "No FITS frames in the folder yet."; return; }
            var newest = files.Select(f => File.GetLastWriteTime(f)).Max();
            FramesText = $"{files.Length} FITS frame(s) in the folder; newest written {newest:HH:mm:ss}.";
        }
        catch { FramesText = ""; }
    }

    private BatchRunService.AutoApertureOptions? BuildAperture(out string? error)
    {
        error = null;
        if (IsFixed)
        {
            if (Multiplier is < 0.5 or > 4.0) { error = "Fixed aperture: use a multiple of FWHM between 0.5 and 4."; return null; }
            return new("Fixed", Multiplier, []);
        }
        if (IsSweep)
        {
            var list = new List<double>();
            foreach (var tok in (SweepText ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!double.TryParse(NumericParseService.Normalize(tok), NumberStyles.Float, CultureInfo.InvariantCulture, out var m) || m < 0.5 || m > 4.0)
                { error = $"Sweep: \"{tok}\" is not a multiple of FWHM between 0.5 and 4."; return null; }
                list.Add(m);
            }
            list = list.Distinct().OrderBy(m => m).ToList();
            if (list.Count is 0 or > 25) { error = "Sweep: enter 1 to 25 multiples of FWHM."; return null; }
            return new("Sweep", 0, list);
        }
        return new("Auto", PhotometryService.DefaultApertureMultiplier, []);
    }

    // ── Arm / Disarm ────────────────────────────────────────────────────────────────────
    private CancellationTokenSource? _cts;

    private bool CanArm() => !IsArmed;
    private bool CanDisarm() => IsArmed;

    [RelayCommand(CanExecute = nameof(CanArm))]
    private void Arm()
    {
        if (string.IsNullOrWhiteSpace(MonitorFolder) || !Directory.Exists(MonitorFolder)) { AutomationStatus = "⚠  Set an existing monitor folder first."; return; }
        if (!RunAperture && !RunPsfFit) { AutomationStatus = "⚠  Check at least one of Aperture / PSF Fit."; return; }
        if (!string.IsNullOrWhiteSpace(OutputFolder))
        {
            try { Directory.CreateDirectory(OutputFolder.Trim()); }
            catch (Exception ex) { AutomationStatus = $"⚠  Output folder can't be created: {ex.Message}"; return; }
        }
        BuildAperture(out var err);
        if (err is not null) { AutomationStatus = "⚠  " + err; return; }
        if (!string.IsNullOrWhiteSpace(StartTime) && !TimeSpan.TryParseExact(StartTime.Trim(), @"h\:mm", CultureInfo.InvariantCulture, out _))
        { AutomationStatus = "⚠  Start time must be HH:MM (24-hour), e.g. 05:45 — or blank to process now."; return; }
        IsArmed = true;
        Log = "";
        _cts = new CancellationTokenSource();
        SessionLogService.Write($"[Automator] Armed — folder {MonitorFolder}; output {ResolveOutputDir()}; process at {(string.IsNullOrWhiteSpace(StartTime) ? "once armed" : StartTime)}; " +
            $"{(RunAperture ? "Aperture" : "")}{(RunAperture && RunPsfFit ? " + " : "")}{(RunPsfFit ? "PSF Fit" : "")}; aperture {BuildAperture(out _)!.Describe()}; pop-up {(PopUpResults ? "on" : "off")}");
        _ = RunLoopAsync(_cts.Token);
    }

    [RelayCommand(CanExecute = nameof(CanDisarm))]
    private void Disarm()
    {
        _cts?.Cancel();
        if (!IsProcessing) { IsArmed = false; CountdownText = ""; AutomationStatus = "Disarmed."; }
        else AutomationStatus = "Canceling…";
        SessionLogService.Write("[Automator] Disarmed by user");
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            // 1. wait for the start time, showing the countdown and the frames arriving
            if (!string.IsNullOrWhiteSpace(StartTime) && TimeSpan.TryParseExact(StartTime.Trim(), @"h\:mm", CultureInfo.InvariantCulture, out var start))
            {
                var target = DateTime.Today.Add(start);
                if (target <= DateTime.Now) target = target.AddDays(1);
                int tick = 0;
                while (!ct.IsCancellationRequested && DateTime.Now < target)
                {
                    var rem = target - DateTime.Now;
                    AutomationStatus = $"Armed — processing at {target:HH:mm}";
                    CountdownText = $"Starts in {(int)rem.TotalHours:D2}:{rem.Minutes:D2}:{rem.Seconds:D2}";
                    if (tick++ % 15 == 0) UpdateFrameCount();
                    await Task.Delay(1000, ct);
                }
            }
            ct.ThrowIfCancellationRequested();

            // 2. let the last frame finish writing (newest file at least 60 s old, at most 5 min wait)
            for (int i = 0; i < 300; i++)
            {
                var files = FitsHeaderService.FindAllFits(MonitorFolder);
                if (files.Length > 0 && (DateTime.Now - files.Select(File.GetLastWriteTime).Max()).TotalSeconds >= 60) break;
                AutomationStatus = files.Length == 0 ? "Waiting for frames…" : "Waiting for the last frame to finish writing…";
                CountdownText = "";
                await Task.Delay(1000, ct);
            }
            UpdateFrameCount();

            // 3. process
            await ProcessAsync(ct);
        }
        catch (OperationCanceledException) { AutomationStatus = "Disarmed."; AppendLog("Canceled."); }
        catch (Exception ex)
        {
            AutomationStatus = $"✗  {ex.Message}";
            AppendLog("✗  " + ex.Message);
            SessionLogService.Write($"[Automator] failed: {ex}");
        }
        finally
        {
            Dispatcher.UIThread.Post(() => { IsArmed = false; IsProcessing = false; CountdownText = ""; _cts?.Dispose(); _cts = null; });
        }
    }

    private async Task ProcessAsync(CancellationToken ct)
    {
        var frames = FrameExclusionService.FindIncludedFits(MonitorFolder);
        if (frames.Length == 0) throw new InvalidOperationException("No FITS frames in the monitor folder.");
        var (filter, target) = DataViewModel.FromFitsHeader(frames[0]);
        if (string.IsNullOrWhiteSpace(target)) throw new InvalidOperationException("The frames have no OBJECT header to name the target.");
        if (string.IsNullOrWhiteSpace(filter)) throw new InvalidOperationException("The frames have no FILTER header.");
        var outDir = ResolveOutputDir();
        var ap = BuildAperture(out _)!;

        IsProcessing = true;
        StartElapsedTimer();
        CountdownText = "Running…";
        AutomationStatus = $"Processing {target} ({frames.Length} frames, filter {filter})…";
        SessionLogService.Write($"[Automator] Processing {target}: {frames.Length} frame(s), filter {filter}, output {outDir}, aperture {ap.Describe()}");
        var progress = new Progress<string>(AppendLog);
        var started = DateTime.Now.AddSeconds(-2);
        try
        {
            await BatchRunService.RunAsync(MonitorFolder, outDir, [new BatchRunService.BatchJob(target, false)],
                RunAperture, RunPsfFit, filter, ConfigService.Current.AavsoObserverCode, 10,
                progress, ct,
                PopUpResults && ShowPlotFunc is not null ? ShowPlotFunc : null,
                null, ap);
            // The pipeline reports failures as folders, not exceptions: say which happened.
            var tdir = Path.Combine(outDir, string.Concat(target.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)));
            var made = Directory.Exists(tdir) ? Directory.GetDirectories(tdir).Where(d => Directory.GetCreationTime(d) >= started).ToList() : [];
            int ok = made.Count(d => Path.GetFileName(d).StartsWith("VariLab_Results_"));
            int failed = made.Count(d => Path.GetFileName(d).StartsWith("VariLab_FAILED_"));
            bool lookupFailed = Log.Contains("lookup failed");
            AutomationStatus = ok > 0
                ? $"✓  Done: {target} — {ok} result set(s){(failed > 0 ? $", {failed} failed" : "")} in {tdir}"
                : lookupFailed ? $"✗  {target}: the name in the frames' OBJECT header could not be looked up (VSX / NASA / SIMBAD)."
                : $"✗  {target}: no results — see the log above and failure_reason.txt in {tdir}.";
            SessionLogService.Write($"[Automator] {AutomationStatus}");
        }
        finally { StopElapsedTimer(); IsProcessing = false; }
    }
}
