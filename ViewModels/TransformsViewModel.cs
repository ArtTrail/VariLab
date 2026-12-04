using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VariLab.Models;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>One saved calibration in the library list.</summary>
/// <summary>A suggested field for measuring the color term (Transforms tab table).</summary>
public sealed record CalibrationField(string Name, string Ra, string Dec, string Months, string Why);

public sealed record CalibrationItem(TransformService.Calibration Cal)
{
    public string Text => Cal.Describe();
}

/// <summary>
/// Issue #38 — Transforms tab. GENERATE a color-term calibration from a set of plate-solved frames
/// (a star-rich field per filter is best), save it as a calibration file (the format agreed for the
/// multi-observer campaign) and/or in VariLab's own library; the Results tab then APPLIES the library
/// calibration for the run's filter (TRANS=YES) when "Apply color transformation" is ticked.
/// </summary>
public partial class TransformsViewModel : ViewModelBase
{
    private readonly DataViewModel _data;
    private CancellationTokenSource? _cts;
    private TransformService.GenerateResult? _last;

    public TransformsViewModel(DataViewModel data)
    {
        _data = data;
        _filterCode = data.FilterCode;
        ReloadLibrary();
    }

    [ObservableProperty] private string _filterCode = "";
    [ObservableProperty] private string _setupId = "";
    [ObservableProperty] private int _maxFrames = 10;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _status = "Choose a folder of plate-solved frames of a star-rich field (one filter), then Generate.";
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private string _resultText = "";
    [ObservableProperty] private string _warningsText = "";
    [ObservableProperty] private string _checksText = "";
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _fitPoints;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _rejectedPoints;
    [ObservableProperty] private IReadOnlyList<PlotPoint>? _fitLine;
    [ObservableProperty] private CalibrationItem? _selectedCalibration;
    public ObservableCollection<CalibrationItem> Library { get; } = new();

    /// <summary>Suggested calibration fields, in RA order. Coordinates (J2000): open clusters from
    /// SIMBAD (Sesame, 2026-12-02); Landolt fields = median position of Landolt's (1992) standard
    /// stars in that field (VizieR II/183A). Landolt fields span up to ~1°, so a small field of view
    /// sees only part of one.</summary>
    public static IReadOnlyList<CalibrationField> SuggestedFields { get; } =
    [
        new("NGC 188",      "00 47 11.5", "+85 14 38", "All year (north)", "Old open cluster with many red giants; circumpolar from mid-northern sites"),
        new("Landolt SA 92", "00 55 30",  "+00 47 30", "Oct – Dec", "Equatorial standard field, reachable from both hemispheres"),
        new("Landolt SA 95", "03 53 48",  "+00 03 24", "Nov – Jan", "Equatorial standard field"),
        new("Landolt SA 98", "06 52 00",  "−00 19 42", "Jan – Mar", "Rich field with a wide color range"),
        new("M67 (NGC 2682)","08 51 23.0","+11 48 50", "Feb – Apr", "Calibration cluster: blue stragglers to red giants"),
        new("Landolt SA 101","09 56 54",  "−00 22 30", "Mar – Apr", "Equatorial standard field"),
        new("Landolt SA 104","12 42 30",  "−00 32 42", "Apr – May", "Equatorial standard field"),
        new("Landolt SA 107","15 39 06",  "−00 17 12", "May – Jul", "Equatorial standard field"),
        new("Landolt SA 110","18 42 54",  "+00 07 54", "Jul – Sep", "Milky Way field: rich, many red stars; good for a small field of view"),
        new("Landolt SA 113","21 42 00",  "+00 21 00", "Sep – Nov", "Equatorial standard field"),
        new("NGC 7790",     "23 58 27.1", "+61 12 36", "Sep – Dec", "Open cluster in the Milky Way; rich field"),
    ];

    public Func<string, Task<string?>>? PickFolderFunc { get; set; }
    public Func<string, Task<string?>>? PickSaveFileFunc { get; set; }
    public Func<Task<string?>>? PickOpenFileFunc { get; set; }

    public IReadOnlyList<string> FilterOptions => _data.FilterOptions;

    private void ReloadLibrary()
    {
        Library.Clear();
        foreach (var c in TransformService.LoadLibrary().OrderBy(c => c.Filter).ThenByDescending(c => c.ValidFrom))
            Library.Add(new CalibrationItem(c));
    }

    // ── Calibration frames: a cumulative list, built with Load Files / Load Folder / Use Data Tab
    //    Folder (each adds to it, duplicates skipped), trimmed with Remove Selected / Clear. ──
    public System.Collections.ObjectModel.ObservableCollection<LoadedFileItem> CalibrationFiles { get; } = new();
    [ObservableProperty] private LoadedFileItem? _selectedCalibrationFile;
    [ObservableProperty] private string _calibrationFilesSummary = "";
    public bool HasCalibrationFiles => CalibrationFiles.Count > 0;

    /// <summary>Set by the view: multi-select FITS file picker.</summary>
    public Func<Task<IReadOnlyList<string>?>>? PickFitsFilesFunc { get; set; }

    [RelayCommand]
    private async Task LoadFiles()
    {
        if (PickFitsFilesFunc is null) return;
        var files = await PickFitsFilesFunc();
        if (files is null || files.Count == 0) return;
        AddCalibrationFiles(files, $"Load Files: {files.Count} file(s) picked");
    }

    [RelayCommand]
    private async Task LoadFolder()
    {
        if (PickFolderFunc is null) return;
        var d = await PickFolderFunc("");
        if (string.IsNullOrWhiteSpace(d)) return;
        AddCalibrationFiles(FrameExclusionService.FindIncludedFits(d), $"Load Folder: {d}");
    }

    [RelayCommand]
    private void UseDataTabFolder()
    {
        if (string.IsNullOrWhiteSpace(_data.InputDirectory) || !Directory.Exists(_data.InputDirectory)) { Status = "The Data tab has no frames folder set."; return; }
        AddCalibrationFiles(FrameExclusionService.FindIncludedFits(_data.InputDirectory), $"Use Data Tab Folder: {_data.InputDirectory}");
        if (string.IsNullOrWhiteSpace(FilterCode)) FilterCode = _data.FilterCode;
    }

    [RelayCommand]
    private void RemoveSelectedFile()
    {
        if (SelectedCalibrationFile is null) return;
        SessionLogService.Write($"[Transforms] Remove Selected: {SelectedCalibrationFile.Name}");
        CalibrationFiles.Remove(SelectedCalibrationFile);
        SelectedCalibrationFile = null;
        UpdateCalibrationSummary();
    }

    [RelayCommand]
    private void ClearFiles()
    {
        SessionLogService.Write($"[Transforms] Clear: {CalibrationFiles.Count} file(s) removed");
        CalibrationFiles.Clear();
        SelectedCalibrationFile = null;
        UpdateCalibrationSummary();
    }

    private void AddCalibrationFiles(IReadOnlyList<string> files, string what)
    {
        int added = 0;
        foreach (var f in files)
            if (!CalibrationFiles.Any(x => string.Equals(x.FullPath, f, StringComparison.OrdinalIgnoreCase)))
            { CalibrationFiles.Add(new LoadedFileItem(f, Path.GetFileName(f))); added++; }
        SessionLogService.Write($"[Transforms] {what} — {files.Count} FITS found, {added} added, {CalibrationFiles.Count} loaded in total");
        // Filter from the first newly loaded frame's FILTER header (the user can still change it).
        if (added > 0)
            try
            {
                var f = FitsHeaderService.Read(files.First(x => CalibrationFiles.Any(c => c.FullPath == x))).Get("FILTER")?.Trim();
                if (!string.IsNullOrWhiteSpace(f) && _data.FilterOptions.Contains(f)) FilterCode = f;
            }
            catch { }
        UpdateCalibrationSummary();
        if (files.Count == 0) Status = "No FITS frames found there.";
        else if (added == 0) Status = "Those frames are already loaded.";
    }

    /// <summary>"N frames from M folder(s) · filters …" — warns when the FILTER headers differ,
    /// since a calibration must use one filter.</summary>
    private void UpdateCalibrationSummary()
    {
        OnPropertyChanged(nameof(HasCalibrationFiles));
        if (CalibrationFiles.Count == 0) { CalibrationFilesSummary = ""; return; }
        var filters = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in CalibrationFiles.Take(500))
            try { var f = FitsHeaderService.Read(c.FullPath).Get("FILTER")?.Trim(); filters.Add(string.IsNullOrEmpty(f) ? "(none)" : f); } catch { }
        int folders = CalibrationFiles.Select(c => Path.GetDirectoryName(c.FullPath)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        CalibrationFilesSummary = $"{CalibrationFiles.Count} frame(s) from {folders} folder(s)  |  FILTER header(s): {string.Join(", ", filters)}" +
            (filters.Count > 1 ? "\n⚠ More than one filter loaded — a calibration must use one filter. Remove the others." : "");
    }

    [RelayCommand]
    private async Task Generate()
    {
        if (IsRunning) return;
        if (CalibrationFiles.Count == 0) { Status = "Load the calibration frames first (Load Files, Load Folder or Use Data Tab Folder)."; return; }
        if (!TransformService.IsSupportedFilter(FilterCode)) { Status = $"Filter '{FilterCode}' has no standardized Gaia synthetic band (supported: B, V, R/Rc, I/Ic, SG, SR, SI, SZ, and CV for a clear filter reduced to V)."; return; }
        IsRunning = true; HasResult = false; StartElapsedTimer();
        _cts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<string>(s => Status = s);
            SessionLogService.Write($"[Transforms] Generate — {CalibrationFiles.Count} frame(s) loaded, filter {FilterCode}, setup '{SetupId.Trim()}', max frames {Math.Clamp(MaxFrames, 1, 50)}");
            var r = await TransformService.GenerateAsync(CalibrationFiles.Select(c => c.FullPath).ToList(), FilterCode, _data.AavsoObserverCode, SetupId.Trim(),
                                                          Math.Clamp(MaxFrames, 1, 50), progress, _cts.Token);
            _last = r;
            ResultText = r.Summary;
            WarningsText = string.Join("\n", r.Warnings.Select(w => "⚠ " + w));
            ChecksText = string.Join("\n\n", r.Checks.Select(c => c.Line));
            FitPoints = r.Points.Where(p => p.Used).Select(p => new PlotPoint(p.Color, p.Diff)).ToList();
            RejectedPoints = r.Points.Where(p => !p.Used).Select(p => new PlotPoint(p.Color, p.Diff)).ToList();
            double x0 = r.Points.Min(p => p.Color), x1 = r.Points.Max(p => p.Color);
            FitLine = new List<PlotPoint> { new(x0, r.Cal.ZeroPoint + r.Cal.T * x0), new(x1, r.Cal.ZeroPoint + r.Cal.T * x1) };
            HasResult = true;
            Status = "✓ Calibration generated. Save it to your library (used by the Results tab) and/or as a calibration file.";
        }
        catch (OperationCanceledException) { Status = "Canceled."; }
        catch (Exception ex) { Status = $"✗ {ex.Message}"; SessionLogService.Write($"[Transforms] generate failed: {ex}"); }
        finally { IsRunning = false; StopElapsedTimer(); }
    }

    [RelayCommand] private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void AddToLibrary()
    {
        if (_last is null) return;
        var lib = TransformService.LoadLibrary();
        lib.Add(_last.Cal);
        TransformService.SaveLibrary(lib);
        ReloadLibrary();
        Status = $"✓ Added to the library: {_last.Cal.Describe()}";
    }

    [RelayCommand]
    private async Task SaveCalFile()
    {
        if (_last is null || PickSaveFileFunc is null) return;
        string setup = string.IsNullOrWhiteSpace(_last.Cal.SetupId) ? "setup" : _last.Cal.SetupId;
        string obs = string.IsNullOrWhiteSpace(_last.Cal.ObserverCode) ? "observer" : _last.Cal.ObserverCode;
        string name = string.Concat($"{obs}_{setup}_{_last.Cal.Filter}_{_last.Cal.ObservationDate}_cal.json".Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var path = await PickSaveFileFunc(name);
        if (string.IsNullOrWhiteSpace(path)) return;
        try { TransformService.SaveFile(path, _last.Cal); Status = $"✓ Saved {Path.GetFileName(path)}"; }
        catch (Exception ex) { Status = $"✗ Save failed: {ex.Message}"; }
    }

    [RelayCommand]
    private async Task ImportCalFile()
    {
        if (PickOpenFileFunc is null) return;
        var path = await PickOpenFileFunc();
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var c = TransformService.LoadFile(path);
            var lib = TransformService.LoadLibrary(); lib.Add(c); TransformService.SaveLibrary(lib);
            ReloadLibrary();
            Status = $"✓ Imported into the library: {c.Describe()}";
        }
        catch (Exception ex) { Status = $"✗ Couldn't read the calibration file: {ex.Message}"; }
    }

    [RelayCommand]
    private void RemoveSelected()
    {
        if (SelectedCalibration is null) return;
        var lib = TransformService.LoadLibrary();
        var c = SelectedCalibration.Cal;
        lib.RemoveAll(x => x.CreatedUtc == c.CreatedUtc && x.Filter == c.Filter && x.SetupId == c.SetupId && Math.Abs(x.T - c.T) < 1e-12);
        TransformService.SaveLibrary(lib);
        ReloadLibrary();
        Status = "Removed from the library.";
    }
}
