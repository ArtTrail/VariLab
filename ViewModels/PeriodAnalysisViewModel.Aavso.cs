using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>Period Analysis — "Add AAVSO Data": other observers' photometry of the star from the
/// AAVSO International Database, added to the loaded files (one file per observer).</summary>
public partial class PeriodAnalysisViewModel
{
    [ObservableProperty] private string _aavsoStar = "";
    [ObservableProperty] private string _aavsoBand = "V";
    [ObservableProperty] private double _aavsoYears = 5;
    [ObservableProperty] private bool _aavsoSkipOwn = true;
    [ObservableProperty] private bool _isDownloadingAavso;
    [ObservableProperty] private string _aavsoStatus = "";

    /// <summary>Observers with fewer points than this are left out: a handful of points can't be
    /// given a reliable zero-point offset, so they would only add scatter.</summary>
    public const int AavsoMinPointsPerObserver = 10;

    private CancellationTokenSource? _aavsoCts;

    /// <summary>Set by the view: an OK popup (title, message).</summary>
    public Func<string, string, Task>? ShowInfoFunc { get; set; }

    /// <summary>Fill the star name and band from the loaded files. They follow the loaded files
    /// unless the user typed their own since the list was last emptied.</summary>
    private void PrefillAavso(string? target, string? filter)
    {
        _settingAavso = true;
        try
        {
            if (!_aavsoStarTouched && !string.IsNullOrWhiteSpace(target)) AavsoStar = target;
            if (!_aavsoBandTouched && !string.IsNullOrWhiteSpace(filter)) AavsoBand = filter;
        }
        finally { _settingAavso = false; }
    }
    /// <summary>The list was emptied (Clear Loaded, last file removed, new dataset): the next
    /// files loaded fill Star and Band again, even if the user had typed in them.</summary>
    private void ResetAavsoPrefill()
    {
        _aavsoStarTouched = _aavsoBandTouched = false;
        AavsoStatus = "";
    }
    private bool _aavsoStarTouched, _aavsoBandTouched, _settingAavso;
    partial void OnAavsoStarChanged(string value) { if (!_settingAavso) _aavsoStarTouched = true; }
    partial void OnAavsoBandChanged(string value) { if (!_settingAavso) _aavsoBandTouched = true; }

    // Concurrent so the same command's second press (the Cancel Download button) can run while
    // the download is in progress; the second press only cancels.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task AddAavsoData()
    {
        if (IsDownloadingAavso) { _aavsoCts?.Cancel(); return; }
        string star = (AavsoStar ?? "").Trim(), band = (AavsoBand ?? "").Trim();
        if (star.Length == 0) { AavsoStatus = "Enter the star's name (VSX spelling), or load your own files first."; return; }
        if (band.Length == 0) { AavsoStatus = "Enter the band, e.g. V."; return; }
        double years = Math.Clamp(AavsoYears, 0.1, 100);
        double to = AavsoDataService.JdNow(), from = to - years * 365.25;
        string? own = AavsoSkipOwn ? ConfigService.Current.AavsoObserverCode : null;

        LogAction($"Add AAVSO Data: {star}, band {band}, last {years:0.#} yr, skip own {(AavsoSkipOwn ? (string.IsNullOrWhiteSpace(own) ? "ON (no observer code set)" : "ON (" + own + ")") : "OFF")}");
        IsDownloadingAavso = true;
        AavsoStatus = $"Downloading {star} ({band}) from the AAVSO International Database… (large for well-observed stars; click again to cancel)";
        _aavsoCts = new CancellationTokenSource();
        try
        {
            var r = await AavsoDataService.DownloadAsync(star, band, from, to, own, AavsoMinPointsPerObserver, _aavsoCts.Token);
            if (r.Error is not null)
            {
                AavsoStatus = r.Error + (r.ReturnedTotal > 0 ? "  " + Breakdown(r, band) : "");
                LogAction("  " + AavsoStatus);
                if (ShowInfoFunc is not null)
                    await ShowInfoFunc("No AAVSO data added", $"{star} ({band}): {AavsoStatus}");
                return;
            }
            int before = LoadedFiles.Count;
            AddFiles(r.Files);
            bool turnedOnAlign = false;
            if (LoadedFiles.Count > 1 && !AlignZeroPoints) { AlignZeroPoints = true; turnedOnAlign = true; }
            AavsoStatus = $"Added {r.PointsKept} AAVSO {band} points from {r.ObserversKept} observer(s), one file each (saved in {r.Folder}).  " +
                          Breakdown(r, band) +
                          (turnedOnAlign ? "  Align night-to-night zero points was turned on, since different observers' calibrations differ." : "");
            LogAction("  " + AavsoStatus);
        }
        catch (OperationCanceledException)
        {
            AavsoStatus = "AAVSO download cancelled.";
            LogAction("  " + AavsoStatus);
        }
        finally
        {
            IsDownloadingAavso = false;
            _aavsoCts?.Dispose(); _aavsoCts = null;
        }
    }

    /// <summary>Delete AAVSO is enabled when any AAVSO download is in the list or on disk.</summary>
    public bool HasAavsoDownloads =>
        LoadedFiles.Any(f => AavsoDataService.IsDownloadedFile(f.FullPath)) || AavsoDataService.AnyDownloadsOnDisk();

    /// <summary>Take every AAVSO download out of the list and delete all AAVSO downloads from disk
    /// (this session's and earlier ones). The user's own files are never deleted.</summary>
    [RelayCommand]
    private void DeleteAavsoFiles()
    {
        var aavso = LoadedFiles.Where(f => AavsoDataService.IsDownloadedFile(f.FullPath)).ToList();
        int deleted;
        try { deleted = AavsoDataService.DeleteAllDownloads(); }
        catch (Exception ex)
        {
            AavsoStatus = $"Could not delete the AAVSO downloads: {ex.Message}";
            LogAction("Delete AAVSO: " + AavsoStatus);
            OnPropertyChanged(nameof(HasAavsoDownloads));
            return;
        }
        foreach (var f in aavso) LoadedFiles.Remove(f);
        if (SelectedLoadedFile is not null && !LoadedFiles.Contains(SelectedLoadedFile)) SelectedLoadedFile = null;
        LogAction($"Delete AAVSO: {aavso.Count} AAVSO file(s) removed from the list; {deleted} file(s) deleted from disk; {LoadedFiles.Count} file(s) left in the list");
        if (LoadedFiles.Count == 0)
        {
            ResetLoadedState();
            Status = "All loaded files removed — load files to analyze.";
        }
        else if (aavso.Count > 0) ReloadFromFiles();
        AavsoStatus = $"Deleted {deleted} AAVSO file(s)" + (aavso.Count > 0 ? $"; {aavso.Count} taken out of the list." : ".");
        OnPropertyChanged(nameof(HasAavsoDownloads));
    }

    private static string Breakdown(AavsoDataService.Result r, string band)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (r.OtherBand > 0) parts.Add($"{r.OtherBand} in other bands");
        if (r.NotCcd > 0) parts.Add($"{r.NotCcd} visual or other non-CCD");
        if (r.Excluded > 0) parts.Add($"{r.Excluded} fainter-than limits or flagged discrepant");
        if (r.OwnSkipped > 0) parts.Add($"{r.OwnSkipped} your own");
        if (r.SmallObservers > 0) parts.Add($"{r.SmallObserverPoints} from {r.SmallObservers} observer(s) with under {AavsoMinPointsPerObserver} points");
        return parts.Count == 0 ? $"AAVSO returned {r.ReturnedTotal} observations." :
            $"AAVSO returned {r.ReturnedTotal} observations; not used: {string.Join(", ", parts)}.";
    }
}
