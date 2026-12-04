using Avalonia.Threading;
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

/// <summary>
/// Batch Process. The target list is typed (or imported) on the Data tab with Batch Process
/// switched on; Setup Batch opens the Batch window, where each target is Auto (selected and
/// measured automatically, as before) or Manual (configured by hand on the normal Comp Stars and
/// Photometry tabs, then saved to the batch with their Save … to Batch buttons). Start runs every
/// target through BatchRunService with the Data tab's frames folder, output folder, filter and
/// observer code — Manual targets with their saved comps and settings.
/// </summary>
public partial class BatchViewModel : ViewModelBase
{
    private readonly AppConfig _config = ConfigService.Current;
    private readonly DataViewModel _data;
    private readonly CompStarsViewModel _compStars;
    private readonly PhotometryViewModel _photometry;

    public BatchViewModel(DataViewModel data, CompStarsViewModel compStars, PhotometryViewModel photometry)
    {
        _data = data;
        _compStars = compStars;
        _photometry = photometry;
        _compStars.SaveCompsToBatchRequested = SaveCompsFromTab;
        _photometry.SavePhotometryToBatchRequested = SavePhotometryFromTab;
        Targets.CollectionChanged += (_, _) => RefreshStart();
        _autoApertureMode = AutoApertureModes.Contains(_config.BatchAutoAperture) ? _config.BatchAutoAperture : "Aperture Sweep";
        _autoMultiplier = _config.BatchAutoMultiplier is >= 0.5 and <= 4 ? _config.BatchAutoMultiplier : 1.5;
        _sweepMultipliersText = string.IsNullOrWhiteSpace(_config.BatchSweep) ? "0.8, 0.9, 1.0, 1.1, 1.2, 1.3, 1.4, 1.5, 1.6, 1.7, 1.8, 1.9, 2.0, 2.1, 2.2, 2.3, 2.4, 2.5, 2.6, 2.7" : _config.BatchSweep;
    }

    // ── Target list (Data tab) ──────────────────────────────────────────────────────────
    [ObservableProperty] private string _targetsText = "";
    public ObservableCollection<string> ImportedColumns { get; } = [];
    [ObservableProperty] private string? _selectedImportColumn;
    private string? _importedFilePath;

    /// <summary>CSV/XLSX picker for Import from File (set by the Data tab's code-behind).</summary>
    public Func<string?, Task<string?>>? FilePickerFunc { get; set; }

    [RelayCommand]
    private async Task ImportFromFile()
    {
        if (FilePickerFunc is null) return;
        var startDir = string.IsNullOrEmpty(_config.LastImportFilePath) ? null : System.IO.Path.GetDirectoryName(_config.LastImportFilePath);
        var path = await FilePickerFunc(startDir);
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var headers = TargetListImportService.ReadHeaders(path);
            if (headers.Length == 0) { ListStatus = "✗  That file has no header row to read."; return; }
            _importedFilePath = path;
            _config.LastImportFilePath = path;
            ConfigService.Save(_config);
            ImportedColumns.Clear();
            foreach (var h in headers) ImportedColumns.Add(h);
            SelectedImportColumn = headers[0];
            ListStatus = "Pick which column holds target names, then click \"Use column\".";
        }
        catch (Exception ex) { ListStatus = $"✗  Could not read {System.IO.Path.GetFileName(path)}: {ex.Message}"; }
    }

    [RelayCommand]
    private void UseImportedColumn()
    {
        if (_importedFilePath is null || SelectedImportColumn is null) return;
        var names = TargetListImportService.ReadColumn(_importedFilePath, SelectedImportColumn);
        TargetsText = string.Join(Environment.NewLine, names);
        ImportedColumns.Clear();
        ListStatus = $"✓  Imported {names.Count} target name(s) from \"{SelectedImportColumn}\".";
    }

    /// <summary>Status line under the Data tab's target list.</summary>
    [ObservableProperty] private string _listStatus = "";

    private List<string> ParseTargets() =>
        TargetsText.Split('\n').Select(t => t.Trim()).Where(t => t.Length > 0)
                   .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // ── Batch window ────────────────────────────────────────────────────────────────────
    public ObservableCollection<BatchTargetRow> Targets { get; } = [];
    [ObservableProperty] private BatchTargetRow? _selectedTarget;
    partial void OnSelectedTargetChanged(BatchTargetRow? value) => OnPropertyChanged(nameof(CanConfigure));

    /// <summary>Opens (or brings forward) the Batch window — set by MainWindow.</summary>
    public Action? OpenWindowFunc { get; set; }
    /// <summary>Switches the main window to a tab and brings it forward — set by MainWindow.</summary>
    public Action<int>? ShowMainTab { get; set; }
    public Func<string, Task<string?>>? SaveBatchFilePicker { get; set; }
    public Func<Task<string?>>? OpenBatchFilePicker { get; set; }

    /// <summary>Data tab → Setup Batch: build the list from the typed names (keeping the mode and
    /// any saved setup of names already listed) and open the Batch window.</summary>
    [RelayCommand]
    private void SetupBatch()
    {
        var names = ParseTargets();
        if (names.Count == 0) { ListStatus = "Enter at least one target name (one per line) first."; return; }
        SyncTargets(names);
        ListStatus = $"{names.Count} target(s) in the batch.";
        SessionLogService.Write($"[Batch] Setup Batch: {names.Count} target(s): {string.Join(", ", names)}");
        OpenWindowFunc?.Invoke();
    }

    private void SyncTargets(IReadOnlyList<string> names)
    {
        var keep = Targets.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var t in Targets) t.Changed -= RefreshStart;
        Targets.Clear();
        foreach (var n in names)
        {
            var row = keep.TryGetValue(n, out var old) ? old : new BatchTargetRow(n);
            row.Changed += RefreshStart;
            Targets.Add(row);
        }
        RefreshStart();
    }

    // ── Configure Target / Save … to Batch ─────────────────────────────────────────────
    private BatchTargetRow? _configuring;

    public bool CanConfigure => SelectedTarget is { IsManual: true } && !IsRunning;

    [RelayCommand]
    private async Task ConfigureTarget()
    {
        var row = SelectedTarget;
        if (row is null) { Status = "Select a target in the list first."; return; }
        if (!row.IsManual) { Status = "Set the target's Mode to Manual to configure it (Auto targets need no setup)."; return; }
        if (_compStars.IsRunning || _photometry.IsRunning) { Status = "Wait for the running Comp Stars / Photometry to finish."; return; }

        _configuring = row;
        int i = Targets.IndexOf(row) + 1;
        string strip = $"Configuring {row.Name} ({i} of {Targets.Count}) for the batch";
        SessionLogService.Write($"[Batch] Configure Target: {row.Name} ({i} of {Targets.Count})" +
            (row.CompsSaved ? " — restoring its saved comps" : " — new comp selection"));

        if (row.Comps is { } saved)
        {
            _data.ApplyTargetSnapshot(saved.Target);     // clears the tabs, then:
            _compStars.RestoreBatchSnapshot(saved);
        }
        else
        {
            _data.TargetName = row.Name;
        }
        if (row.Photometry is { } ph) _photometry.ApplyBatchSnapshot(ph);
        _compStars.BatchConfigText = strip;
        _photometry.BatchConfigText = strip;
        ShowMainTab?.Invoke(1);                          // Comp Stars
        Status = $"Configuring {row.Name}: set up its comps, Save Comps to Batch, then the Photometry tab and Save Photometry to Batch.";

        if (row.Comps is null)
        {
            _compStars.Status = $"Looking up {row.Name}… comp selection starts automatically.";
            await _data.LookUpCoordinatesCommand.ExecuteAsync(null);
            if (!_data.TargetResolved) { Status = $"✗  {row.Name}: {_data.Status}"; return; }
            if (_configuring == row) await _compStars.RunCommand.ExecuteAsync(null);
        }
    }

    private void SaveCompsFromTab()
    {
        var row = _configuring;
        if (row is null) return;
        if (!string.Equals(_data.TargetName, row.Name, StringComparison.OrdinalIgnoreCase))
        {
            _compStars.Status = $"The Comp Stars tab now holds {_data.TargetName}, not {row.Name} — click Configure Target again.";
            return;
        }
        var snap = _compStars.TakeBatchSnapshot(_data.TakeTargetSnapshot());
        row.SetComps(snap);
        _compStars.Status = $"✓  Comps saved to the batch for {row.Name}: {snap.IncludedCount} included. Next: Photometry tab → Save Photometry to Batch.";
        SessionLogService.Write($"[Batch] {row.Name}: comps saved ({snap.IncludedCount} included of {snap.SelectedRows.Count}; " +
            $"{snap.SelectedRows.Count(r => r.Glyph == "✚")} added by hand)");
        Status = $"{row.Name}: comps saved — now the Photometry tab.";
        RefreshStart();
        ShowMainTab?.Invoke(2);                          // Photometry
    }

    private void SavePhotometryFromTab()
    {
        var row = _configuring;
        if (row is null) return;
        var snap = _photometry.TakeBatchSnapshot();
        row.SetPhotometry(snap);
        _photometry.Status = $"✓  Photometry settings saved to the batch for {row.Name}: {snap.Describe()}.";
        SessionLogService.Write($"[Batch] {row.Name}: photometry saved ({snap.Describe()})");
        Status = $"{row.Name}: photometry saved.";
        if (row.CompsSaved)
        {
            EndConfiguring();
            AdvanceFrom(row);
        }
        RefreshStart();
    }

    /// <summary>After a target is fully saved: highlight the next included Manual target that still
    /// needs setup (or simply the next one), so Configure Target can be clicked straight away.</summary>
    private void AdvanceFrom(BatchTargetRow row)
    {
        int i = Targets.IndexOf(row);
        var next = Targets.Skip(i + 1).FirstOrDefault(t => t.Included && t.IsManual && !t.IsReady)
                   ?? Targets.FirstOrDefault(t => t.Included && t.IsManual && !t.IsReady)
                   ?? Targets.Skip(i + 1).FirstOrDefault(t => t.Included);
        if (next is not null) SelectedTarget = next;
        Status = next is { IsManual: true, IsReady: false }
            ? $"{row.Name} done. Next: {next.Name} — click Configure Target."
            : $"{row.Name} done. All Manual targets are set up.";
        OpenWindowFunc?.Invoke();                        // bring the Batch window forward
    }

    /// <summary>Clears the "Configuring …" strips (target finished, window closed, or batch mode off).</summary>
    public void EndConfiguring()
    {
        _configuring = null;
        _compStars.BatchConfigText = "";
        _photometry.BatchConfigText = "";
    }

    // ── Save / Open Batch ───────────────────────────────────────────────────────────────
    /// <summary>"M15_2026-11-20_VariLab_batch.json": the frames' OBJECT (the main target, e.g. the
    /// cluster) and observation date (DATE-OBS of the first frame), falling back to today's date.</summary>
    private string SuggestedBatchFileName()
    {
        string obj = "", date = DateTime.Now.ToString("yyyy-MM-dd");
        try
        {
            var first = FrameExclusionService.FindIncludedFits(_data.InputDirectory).FirstOrDefault();
            if (first is not null)
            {
                var h = FitsHeaderService.Read(first);
                obj = (h.Get("OBJECT") ?? "").Trim();
                var d = (h.Get("DATE-OBS") ?? "").Trim();
                if (d.Length >= 10 && DateTime.TryParse(d[..10], System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var dt)) date = dt.ToString("yyyy-MM-dd");
            }
        }
        catch { }
        obj = string.Concat(obj.Where(c => !char.IsWhiteSpace(c) && !System.IO.Path.GetInvalidFileNameChars().Contains(c)));
        return $"{(obj.Length > 0 ? obj + "_" : "")}{date}_VariLab_batch.json";
    }

    [RelayCommand]
    private async Task SaveBatch()
    {
        if (Targets.Count == 0) { Status = "No targets to save."; return; }
        if (SaveBatchFilePicker is null) return;
        var path = await SaveBatchFilePicker(SuggestedBatchFileName());
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var file = new BatchSetupService.BatchFile
            {
                FramesFolder = _data.InputDirectory, Filter = _data.FilterCode,
                Targets = Targets.Select(t => new BatchSetupService.TargetEntry
                    { Name = t.Name, Mode = t.Mode, Included = t.Included, Comps = t.Comps, Photometry = t.Photometry }).ToList(),
                FieldCatalog = BatchSetupService.PackCatalog(Targets.Where(t => t.Comps is not null).Select(t => t.Comps!.FieldCatalog)),
            };
            BatchSetupService.Save(path, file);
            Status = $"✓  Batch saved: {System.IO.Path.GetFileName(path)}";
            SessionLogService.Write($"[Batch] Saved batch setup: {path} ({Targets.Count} target(s))");
        }
        catch (Exception ex) { Status = $"✗  Could not save the batch: {ex.Message}"; }
    }

    [RelayCommand]
    private async Task OpenBatch()
    {
        if (IsRunning || OpenBatchFilePicker is null) return;
        var path = await OpenBatchFilePicker();
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var f = BatchSetupService.Load(path);
            var catalog = BatchSetupService.UnpackCatalog(f.FieldCatalog);
            foreach (var e in f.Targets) if (e.Comps is not null) e.Comps.FieldCatalog = catalog;
            EndConfiguring();
            foreach (var t in Targets) t.Changed -= RefreshStart;
            Targets.Clear();
            foreach (var e in f.Targets)
            {
                var row = new BatchTargetRow(e.Name, e.Mode == "Manual" ? "Manual" : "Auto") { Included = e.Included };
                row.SetComps(e.Comps);
                row.SetPhotometry(e.Photometry);
                row.Changed += RefreshStart;
                Targets.Add(row);
            }
            TargetsText = string.Join(Environment.NewLine, f.Targets.Select(t => t.Name));
            RefreshStart();
            string note = !string.IsNullOrWhiteSpace(f.FramesFolder) &&
                          !string.Equals(f.FramesFolder.TrimEnd('\\', '/'), _data.InputDirectory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
                ? $" It was set up on {f.FramesFolder}; it will run on the Data tab's folder ({_data.InputDirectory})." : "";
            Status = $"✓  Opened {System.IO.Path.GetFileName(path)}: {Targets.Count} target(s).{note}";
            SessionLogService.Write($"[Batch] Opened batch setup: {path} ({Targets.Count} target(s), set up on {f.FramesFolder})");
        }
        catch (Exception ex) { Status = $"✗  Could not open the batch: {ex.Message}"; }
    }

    // ── Auto-target options ─────────────────────────────────────────────────────────────
    [ObservableProperty] private int  _maxCompStars = 10;
    [ObservableProperty] private bool _runAperture = true;
    [ObservableProperty] private bool _runPsfFit = true;
    [ObservableProperty] private bool _popUpResultsPlot = false;

    public static string[] AutoApertureModes { get; } = ["Auto (1.7 × FWHM)", "Fixed × FWHM", "Aperture Sweep"];
    // Default Aperture Sweep (Auto, 1.7 x, is always added to the list); the choice is remembered.
    [ObservableProperty] private string _autoApertureMode = "Aperture Sweep";
    [ObservableProperty] private double _autoMultiplier = 1.5;
    [ObservableProperty] private string _sweepMultipliersText = "0.8, 0.9, 1.0, 1.1, 1.2, 1.3, 1.4, 1.5, 1.6, 1.7, 1.8, 1.9, 2.0, 2.1, 2.2, 2.3, 2.4, 2.5, 2.6, 2.7";
    public bool IsFixedAperture => AutoApertureMode.StartsWith("Fixed");
    public bool IsSweepAperture => AutoApertureMode.StartsWith("Aperture Sweep");
    partial void OnAutoApertureModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsFixedAperture)); OnPropertyChanged(nameof(IsSweepAperture));
        _config.BatchAutoAperture = value ?? "Aperture Sweep"; ConfigService.Save(_config);
    }
    partial void OnAutoMultiplierChanged(double value) { _config.BatchAutoMultiplier = value; ConfigService.Save(_config); }
    partial void OnSweepMultipliersTextChanged(string value) { _config.BatchSweep = value ?? ""; ConfigService.Save(_config); }

    /// <summary>The Auto-target aperture choice for BatchRunService (null error = OK).</summary>
    private BatchRunService.AutoApertureOptions? BuildAutoAperture(out string? error)
    {
        error = null;
        if (IsFixedAperture)
        {
            if (AutoMultiplier is < 0.5 or > 4.0) { error = "Fixed aperture: use a multiple of FWHM between 0.5 and 4."; return null; }
            return new("Fixed", AutoMultiplier, []);
        }
        if (IsSweepAperture)
        {
            var list = new List<double>();
            foreach (var tok in SweepMultipliersText.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!double.TryParse(NumericParseService.Normalize(tok), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var m) || m < 0.5 || m > 4.0)
                { error = $"Sweep: \"{tok}\" is not a multiple of FWHM between 0.5 and 4."; return null; }
                list.Add(m);
            }
            list = list.Distinct().OrderBy(m => m).ToList();
            if (list.Count is 0 or > 25) { error = "Sweep: enter 1 to 25 multiples of FWHM."; return null; }
            return new("Sweep", 0, list);
        }
        return new("Auto", PhotometryService.DefaultApertureMultiplier, []);
    }
    public bool HasAutoTargets => Targets.Any(t => t.Included && !t.IsManual);

    // ── Start / Cancel ──────────────────────────────────────────────────────────────────
    [ObservableProperty] private bool   _isRunning = false;
    [ObservableProperty] private string _log = "";
    [ObservableProperty] private string _status = "Not run yet.";

    /// <summary>Start is enabled when every Manual target has both its comps and its photometry
    /// saved (Auto targets need nothing).</summary>
    public bool CanStartBatch => !IsRunning && Targets.Any(t => t.Included) && Targets.All(t => t.IsReady);
    public string StartBlockedReason =>
        Targets.Count == 0 ? "No targets — use Setup Batch on the Data tab."
        : !Targets.Any(t => t.Included) ? "Every target is excluded."
        : Targets.FirstOrDefault(t => !t.IsReady) is { } t ? $"{Targets.Count(x => !x.IsReady)} Manual target(s) not ready, e.g. {t.Name}: {t.State.ToLowerInvariant()}."
        : "";

    private void RefreshStart()
    {
        OnPropertyChanged(nameof(CanStartBatch));
        OnPropertyChanged(nameof(StartBlockedReason));
        OnPropertyChanged(nameof(HasAutoTargets));
        OnPropertyChanged(nameof(CanConfigure));
    }

    partial void OnIsRunningChanged(bool value) => RefreshStart();

    private const int MaxLogChars = 200_000;
    private void AppendLog(string line)
    {
        Log += line + "\n";
        if (Log.Length <= MaxLogChars) return;
        int cut = Log.Length - MaxLogChars;
        int nl = Log.IndexOf('\n', cut);
        Log = nl >= 0 ? Log[(nl + 1)..] : Log[cut..];
    }

    private CancellationTokenSource? _cts;
    private List<BatchTargetRow>? _runRows;
    public Func<string, Task>? ShowPlotFunc { get; set; }
    public Func<SensorSettingsService.RunSummary, Task<bool>>? ConfirmSensorSettingsAsync { get; set; }

    [RelayCommand]
    private async Task Start()
    {
        if (!CanStartBatch) { Status = StartBlockedReason; return; }
        if (string.IsNullOrWhiteSpace(_data.InputDirectory) || string.IsNullOrWhiteSpace(_data.OutputDirectory))
        { Status = "Set the Target Directory and Output Directory on the Data tab first."; return; }
        if (HasAutoTargets && !RunAperture && !RunPsfFit)
        { Status = "Auto targets: check at least one of Aperture / PSF Fit."; return; }
        var autoAp = BuildAutoAperture(out var apErr);
        if (apErr is not null) { Status = apErr; return; }
        if (_compStars.IsRunning || _photometry.IsRunning)
        { Status = "Wait for the running Comp Stars / Photometry to finish."; return; }

        if (ConfirmSensorSettingsAsync is not null && ConfigService.Current.ShowSettingsBeforeRun)
        {
            var summary = SensorSettingsService.BuildRunSummary(_data.InputDirectory);
            if (!await ConfirmSensorSettingsAsync(summary)) { Status = "Canceled."; return; }
        }

        EndConfiguring();
        var runRows = Targets.Where(t => t.Included).ToList();
        _runRows = runRows;
        var jobs = runRows.Select(t => new BatchRunService.BatchJob(t.Name, t.IsManual, t.Comps, t.Photometry)).ToList();
        foreach (var t in Targets) t.RunStatus = t.Included ? "waiting" : "excluded";
        Log = "";
        IsRunning = true;
        StartElapsedTimer();
        TargetProgressText = ""; CurrentTargetElapsedText = ""; EstimatedCompletionText = "";
        int nManual = jobs.Count(j => j.Manual);
        Status = $"⟳  Running {jobs.Count} target(s) ({nManual} Manual, {jobs.Count - nManual} Auto)…";
        SessionLogService.Write($"[Batch] === Batch started: {jobs.Count} target(s), {nManual} Manual, {jobs.Count - nManual} Auto" +
            (HasAutoTargets ? $"; Auto: {(RunAperture ? "Aperture" : "")}{(RunAperture && RunPsfFit ? "+" : "")}{(RunPsfFit ? "PSF Fit" : "")}, max {MaxCompStars} comps, aperture {autoAp!.Describe()}" : "") +
            (Targets.Count(t => !t.Included) is > 0 and var nx ? $"; {nx} excluded" : "") +
            $"; frames {_data.InputDirectory}; output {_data.OutputDirectory}; filter {_data.FilterCode} ===");
        _cts = new CancellationTokenSource();
        var progress = new Progress<string>(AppendLog);
        try
        {
            await BatchRunService.RunAsync(
                _data.InputDirectory, _data.OutputDirectory, jobs,
                RunAperture, RunPsfFit,
                _data.FilterCode, _data.AavsoObserverCode, MaxCompStars,
                progress, _cts.Token,
                PopUpResultsPlot ? ShowPlotFunc : null,
                OnTargetStarted,
                HasAutoTargets ? autoAp : null);
            foreach (var t in runRows) if (t.RunStatus is "running" or "waiting") t.RunStatus = "done";
            Status = $"✓  Batch finished — {jobs.Count} target(s) processed.";
            SessionLogService.Write($"[Batch] ✓ Batch finished — {jobs.Count} target(s) processed.");
        }
        catch (OperationCanceledException)
        {
            foreach (var t in Targets) if (t.RunStatus is "running" or "waiting") t.RunStatus = "canceled";
            Status = "Canceled.";
            SessionLogService.Write("[Batch] Batch canceled by user.");
        }
        catch (Exception ex)
        {
            Status = $"✗  Batch failed: {ex.Message}";
            SessionLogService.Write($"[Batch] Run failed: {ex}");
        }
        finally
        {
            IsRunning = false;
            StopElapsedTimer();
            StopTargetTimer();
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    // ── Issue #32: per-target position ("Target x of y") + per-target elapsed timer ──────────
    // Separate from the total-run Elapsed timer in ViewModelBase — this one resets at each target.
    [ObservableProperty] private string _targetProgressText      = "";
    [ObservableProperty] private string _currentTargetElapsedText = "";

    // Issue #48 — "Est. completion" alongside the above, built from the same per-target timing
    // data: a running average of how long each COMPLETED target actually took, projected forward
    // over the targets still remaining (including the rest of the one currently in progress).
    [ObservableProperty] private string _estimatedCompletionText = "";

    private double _completedTargetSecondsSum;
    private int    _completedTargetCount;
    private int    _currentTargetIndex;   // 1-based
    private int    _targetTotalCount;

    private DispatcherTimer? _targetTimer;
    private DateTime _targetStartedAt;

    /// <summary>Called by BatchRunService as each target begins. Marshalled to the UI thread so
    /// the DispatcherTimer/observable updates are always safe regardless of caller context.</summary>
    private void OnTargetStarted(int index, int total, string name) =>
        Dispatcher.UIThread.Post(() =>
        {
            // Roll the JUST-FINISHED target's duration into the running average BEFORE resetting
            // the timer for the new one — skipped on the very first target, since there's no
            // prior target to have timed yet.
            if (index > 1)
            {
                _completedTargetSecondsSum += (DateTime.UtcNow - _targetStartedAt).TotalSeconds;
                _completedTargetCount++;
            }

            var rr = _runRows ?? Targets.ToList();
            if (index >= 1 && index <= rr.Count)
            {
                if (index > 1) rr[index - 2].RunStatus = "done";
                rr[index - 1].RunStatus = "running";
            }
            TargetProgressText       = $"Target {index} of {total}";
            _currentTargetIndex      = index;
            _targetTotalCount        = total;
            _targetStartedAt         = DateTime.UtcNow;
            CurrentTargetElapsedText = "00:00:00";
            UpdateEstimatedCompletion();
            if (_targetTimer is null)
            {
                _targetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _targetTimer.Tick += (_, _) =>
                {
                    CurrentTargetElapsedText = FormatElapsed(DateTime.UtcNow - _targetStartedAt);   // issue #39
                    UpdateEstimatedCompletion();
                };
            }
            _targetTimer.Start();
        });

    /// <summary>Recomputes <see cref="EstimatedCompletionText"/> from the running per-target
    /// average plus how far into the current target we already are. Deliberately just an
    /// average, not anything fancier — per-target time genuinely varies run to run (see the
    /// parallelism/time-of-day investigation), so a more elaborate model would be false
    /// precision; "Estimating…" until at least one full target has completed, since one data
    /// point isn't a rate yet.</summary>
    private void UpdateEstimatedCompletion()
    {
        if (_completedTargetCount == 0) { EstimatedCompletionText = "Estimating…"; return; }

        double avgSecPerTarget    = _completedTargetSecondsSum / _completedTargetCount;
        int    targetsAfterThis   = Math.Max(0, _targetTotalCount - _currentTargetIndex);
        double elapsedOnCurrent   = (DateTime.UtcNow - _targetStartedAt).TotalSeconds;
        double remainingOnCurrent = Math.Max(0, avgSecPerTarget - elapsedOnCurrent);
        double totalRemainingSec  = remainingOnCurrent + targetsAfterThis * avgSecPerTarget;

        var eta = DateTime.Now.AddSeconds(totalRemainingSec);
        EstimatedCompletionText = $"Est. batch completion: {eta:h:mm tt}  (~{FormatDurationApprox(TimeSpan.FromSeconds(totalRemainingSec))} of the batch remaining)";
    }

    /// <summary>A rough, human-scale duration for an estimate ("2h 15m", "45m") — second-level
    /// precision would be misleading for a projection built from an average.</summary>
    private static string FormatDurationApprox(TimeSpan ts)
    {
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}h {ts.Minutes}m";
        if (ts.TotalMinutes >= 1) return $"{ts.Minutes}m";
        return "under a minute";
    }

    private void StopTargetTimer()
    {
        _targetTimer?.Stop();
        _completedTargetSecondsSum = 0;
        _completedTargetCount      = 0;
        EstimatedCompletionText    = "";   // a forward-looking estimate is meaningless once stopped
    }
}
