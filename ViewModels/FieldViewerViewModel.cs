using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>One frame in the Field Viewer's list.</summary>
public partial class FrameRow : ObservableObject
{
    public string Path { get; }
    public string Name { get; }
    [ObservableProperty] private string _background = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isExcluded;
    internal Action<FrameRow>? ExcludedChanged;
    partial void OnIsExcludedChanged(bool value) => ExcludedChanged?.Invoke(this);
    public FrameRow(string path, bool excluded) { Path = path; Name = System.IO.Path.GetFileName(path); _isExcluded = excluded; }
}

/// <summary>A star marker for the viewer overlay (sky position; projected per frame).</summary>
public sealed record OverlayStar(string Label, double Ra, double Dec, string Kind, string? Tip = null);   // Kind: comp | compOff | rejected | target; Tip = hover text

public enum ViewerClickMode { None, PickTarget, EditComps }

/// <summary>
/// Issue #64 — Field Viewer: the input screen's field image (TransitLab-style). Lists every frame
/// with a background scan and exclude checkboxes (excluded frames are skipped by photometry), shows
/// the selected frame with the target and comparison stars marked, and lets the user pick the
/// target or add/remove comparison stars by clicking on the image.
/// </summary>
public partial class FieldViewerViewModel : ViewModelBase
{
    private readonly DataViewModel _data;
    private readonly CompStarsViewModel _comps;
    private CancellationTokenSource? _scanCts;
    private List<FrameScanService.FrameStat>? _scan;

    public string Directory { get; }
    public ObservableCollection<FrameRow> Frames { get; } = new();

    [ObservableProperty] private FrameRow? _selectedFrame;
    [ObservableProperty] private double _flagSigma = 3.0;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _scanStatus = "Click Scan Frames to measure each frame's sky background (clouds, twilight, moonlight show up as high background).";
    [ObservableProperty] private string _exclusionSummary = "";
    [ObservableProperty] private string _status = "";
    // Click actions are off by default (a click then does nothing, so looking around can't change
    // anything); Pick Target and Edit Comps are toggles, at most one on at a time.
    [ObservableProperty] private bool _modePickTarget;
    [ObservableProperty] private bool _modeEditComps;
    /// <summary>Show the dotted markers (and tooltips) for other stars the comp search considered.</summary>
    [ObservableProperty] private bool _showOtherStars = true;
    partial void OnShowOtherStarsChanged(bool value) => OverlayChanged?.Invoke();

    /// <summary>The frame currently shown: pixels + WCS (null WCS = not plate-solved).</summary>
    public float[,]? Pixels { get; private set; }
    public WcsService.WcsInfo? Wcs { get; private set; }
    private double? _frameEpoch;   // DATE-OBS of the frame shown, as a decimal year
    /// <summary>Raised (on the UI thread) after a new frame is loaded, or the overlay changed.</summary>
    public event Action? FrameChanged;
    public event Action? OverlayChanged;

    /// <summary>Set by the window: ask the user for a comp's catalog magnitude (null = canceled).</summary>
    public Func<string, double?, Task<double?>>? AskMagnitudeFunc { get; set; }

    public FieldViewerViewModel(DataViewModel data, CompStarsViewModel comps)
    {
        _data = data; _comps = comps;
        Directory = data.InputDirectory;
        var excluded = FrameExclusionService.GetExcluded(Directory);
        foreach (var f in FitsHeaderService.FindAllFits(Directory))
        {
            var row = new FrameRow(f, excluded.Contains(System.IO.Path.GetFileName(f)));
            row.ExcludedChanged = _ => SaveExclusions();
            Frames.Add(row);
        }
        UpdateExclusionSummary();
        SelectedFrame = Frames.FirstOrDefault(r => !r.IsExcluded) ?? Frames.FirstOrDefault();
        if (Frames.Count == 0) Status = "No FITS files in the Target Directory (Data tab).";
        _comps.Rows.CollectionChanged += (_, _) => { OverlayChanged?.Invoke(); UpdateExclusionSummary(); };
    }

    public ViewerClickMode Mode => ModePickTarget ? ViewerClickMode.PickTarget : ModeEditComps ? ViewerClickMode.EditComps : ViewerClickMode.None;
    partial void OnModePickTargetChanged(bool value)
    {
        if (value) { ModeEditComps = false; Status = "Pick Target: click the target star. Its position is centroided and sent to the Data tab."; }
        else if (!ModeEditComps) Status = "";
    }
    partial void OnModeEditCompsChanged(bool value)
    {
        if (value) { ModePickTarget = false; Status = "Edit Comps: click a comp to include/exclude it, a gray rejected candidate or a dashed red star to add it (its catalog magnitude is filled in), or any other star to add it with a magnitude you enter."; }
        else if (!ModePickTarget) Status = "";
    }

    partial void OnSelectedFrameChanged(FrameRow? value)
    {
        _loadTask = LoadFrameAsync(value);
        OnPropertyChanged(nameof(FramePositionText));
    }

    // ── playback ─────────────────────────────────────────────────────────────────────
    private Task? _loadTask;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PlayButtonText))] private bool _isPlaying;
    /// <summary>Frames per second (the real rate is capped by how fast a frame loads).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PlaySpeedText))] private double _playSpeed = 2.0;
    [ObservableProperty] private bool _playSkipsExcluded = true;
    public string PlayButtonText => IsPlaying ? "Pause" : "Play";
    public string PlaySpeedText => $"{PlaySpeed:0.#} frames/s";
    public string FramePositionText => SelectedFrame is null || Frames.Count == 0 ? ""
        : $"Frame {Frames.IndexOf(SelectedFrame) + 1} of {Frames.Count}";

    [RelayCommand]
    private void TogglePlay()
    {
        if (IsPlaying) { IsPlaying = false; return; }
        if (Frames.Count == 0) return;
        IsPlaying = true;
        _ = PlayLoopAsync();
    }

    /// <summary>Steps through the frames at PlaySpeed, waiting for each frame to finish loading
    /// before timing the next, so a slow disk slows playback instead of piling up loads.</summary>
    private async Task PlayLoopAsync()
    {
        while (IsPlaying)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int cur = SelectedFrame is null ? -1 : Frames.IndexOf(SelectedFrame);
            int next = -1;
            for (int k = 1; k <= Frames.Count; k++)
            {
                int j = ((cur + k) % Frames.Count + Frames.Count) % Frames.Count;
                if (!PlaySkipsExcluded || !Frames[j].IsExcluded) { next = j; break; }
            }
            if (next < 0) { IsPlaying = false; Status = "Nothing to play: every frame is excluded."; break; }
            SelectedFrame = Frames[next];
            try { if (_loadTask is not null) await _loadTask; } catch { }
            int wait = (int)(1000.0 / Math.Clamp(PlaySpeed, 0.1, 30) - sw.ElapsedMilliseconds);
            await Task.Delay(Math.Max(15, wait));
        }
    }

    private async Task LoadFrameAsync(FrameRow? row)
    {
        if (row is null) return;
        Status = $"Loading {row.Name}…";
        var (pix, wcs, err) = await Task.Run(() =>
        {
            try
            {
                var hdr = FitsHeaderService.Read(row.Path);
                var w = WcsService.ReadWcs(hdr);
                var p = PsfService.ReadFitsPixels(row.Path);
                return (p, w, p is null ? "Couldn't read the pixel data." : (string?)null);
            }
            catch (Exception ex) { return ((float[,]?)null, (WcsService.WcsInfo?)null, ex.Message); }
        });
        if (SelectedFrame != row) return;    // user moved on while it loaded
        Pixels = pix; Wcs = wcs;
        _frameEpoch = GaiaCompService.ObsEpochFromFits(row.Path);
        Status = err ?? (wcs is null ? $"{row.Name}: not plate-solved — overlays and picking need a WCS." : $"{row.Name}");
        FrameChanged?.Invoke();
    }

    // ── overlay ──────────────────────────────────────────────────────────────────────
    public IReadOnlyList<OverlayStar> OverlayStars()
    {
        var list = new List<OverlayStar>();
        foreach (var r in _comps.Rows)
        {
            if (r.Selected && r.Source is { } s)
                list.Add(new OverlayStar(r.Label ?? "", s.Ra, s.Dec, r.IsIncluded ? "comp" : "compOff", CompTip(r)));
            else if (!r.Selected && _rejectedSky.TryGetValue((r.X, r.Y), out var sky))
                list.Add(new OverlayStar("", sky.Ra, sky.Dec, "rejected",
                    $"Rejected candidate ({r.CatalogSource})" +
                    (r.Mag is { } rm ? $"\n{r.FilterBand} {rm:F3} ({r.MagSource})" : "") +
                    (string.IsNullOrWhiteSpace(r.Reason) ? "" : $"\n{r.Reason}")));
        }
        if (ShowOtherStars)
            foreach (var f in _comps.FieldStars)
            {
                // Skip one that has since been added as a manual comp (it now has a green ring).
                if (_comps.Rows.Any(r => r.Selected && r.Source is { } cs &&
                        Math.Abs(cs.Ra - f.Ra) * Math.Cos(f.Dec * Math.PI / 180) * 3600 < 2 && Math.Abs(cs.Dec - f.Dec) * 3600 < 2))
                    continue;
                list.Add(new OverlayStar("", f.Ra, f.Dec, "other", OtherTip(f)));
            }
        var t = TargetSky();
        if (t is { } ts)
        {
            // A catalog position (epoch 2000) that nothing has corrected yet can sit visibly
            // beside a fast-moving star, so say so. Normally Look Up has already corrected it.
            bool uncorrected = _data.TargetEpoch == 2000.0 && _comps.TargetRaCorrected is null;
            string label = uncorrected ? $"{_data.TargetName} (catalog position — run Comp Stars to correct for motion)" : _data.TargetName;
            string tip = $"Target: {_data.TargetName}" +
                (_comps.TargetInfo is { GaiaId: { } gid } ? $"  Gaia DR3 {gid}" : "");
            if (_comps.TargetInfo is { } ti)
            {
                // Same details as the comps' tooltips, for a direct comparison.
                if (ti.EstMag is { } em) tip += $"\n{_data.FilterCode} ≈ {em:F3} ({ti.EstMagSource}, estimate)";
                if (ti.GMag is { } g) tip += $"\nG {g:F3}";
                var extra = new List<string>();
                if (ti.BpRp is { } c) extra.Add($"BP-RP {c:F2}");
                if (ti.Ruwe is { } u) extra.Add($"RUWE {u:F2}");
                if (ti.Snr is { } snr) extra.Add($"SNR {snr:F0}");
                if (ti.FwhmPx is { } fw) extra.Add($"FWHM {fw:F1} px");
                if (extra.Count > 0) tip += "\n" + string.Join("   ", extra);
                if (ti.Saturated) tip += "\n⚠ Saturated on the reference frame";
            }
            tip += $"\nRA {ts.Ra:F6}°  Dec {ts.Dec:F6}°\n" +
                (uncorrected ? "Catalog position (epoch 2000), not yet corrected for the star's motion."
                 : _data.TargetEpoch != 2000.0 ? _data.TargetPositionNote
                 : "Corrected for proper motion to the observation date.");
            if (_comps.TargetInfo is null) tip += "\nRun Comp Stars for the star's magnitude, color and SNR.";
            list.Add(new OverlayStar(label, ts.Ra, ts.Dec, "target", tip));
        }
        return list;
    }

    private string OtherTip(GaiaCompService.FieldStarInfo f)
    {
        var lines = new List<string> { $"Alternate comp (not used): {f.DisplayName}" };
        if (f.Mag is { } m) lines.Add($"{_data.FilterCode} {m:F3} ({f.MagSource})");
        var extra = new List<string>();
        if (f.GMag is { } g) extra.Add($"G {g:F2}");
        if (f.BpRp is { } c) extra.Add($"BP-RP {c:F2}");
        if (f.Ruwe is { } u) extra.Add($"RUWE {u:F2}");
        if (extra.Count > 0) lines.Add(string.Join("   ", extra));
        lines.Add($"Why not: {f.Reason}");
        lines.Add("To add it: turn on Edit Comps, then click the star.");
        return string.Join("\n", lines);
    }

    private static string CompTip(CompRow r)
    {
        var lines = new List<string> { $"{r.Label}  {r.Name}".Trim() };
        if (r.Mag is { } m) lines.Add($"{r.FilterBand} {m:F3} ({r.MagSource})");
        var extra = new List<string>();
        if (r.BpRp is { } c) extra.Add($"BP-RP {c:F2}");
        if (r.Ruwe is { } u) extra.Add($"RUWE {u:F2}");
        if (r.Snr is { } snr) extra.Add($"SNR {snr:F0}");
        if (extra.Count > 0) lines.Add(string.Join("   ", extra));
        if (!r.IsIncluded) lines.Add("Excluded by you — not used in photometry");
        return string.Join("\n", lines);
    }

    // Rejected candidates are stored in reference-frame pixels; convert once via the reference WCS.
    private readonly Dictionary<(int, int), (double Ra, double Dec)> _rejectedSky = new();
    public void PrepareRejectedSky()
    {
        _rejectedSky.Clear();
        var refPath = FrameExclusionService.FindIncludedFits(Directory).FirstOrDefault();
        if (refPath is null) return;
        try
        {
            var w = WcsService.ReadWcs(FitsHeaderService.Read(refPath));
            if (w is null) return;
            foreach (var r in _comps.Rows.Where(r => !r.Selected))
                _rejectedSky[(r.X, r.Y)] = WcsService.PixelToSky(w, r.X, r.Y);
        }
        catch { }
    }

    private (double Ra, double Dec)? TargetSky()
    {
        // A position already for the frames' date (Look Up correction, or a pick) is used as is;
        // it is also the newest — a pick made after Comp Stars ran must not be hidden behind the
        // older run's corrected position. Otherwise prefer Comp Stars' corrected position.
        if (_data.TargetEpoch == 2000.0 && _comps.TargetRaCorrected is { } a && _comps.TargetDecCorrected is { } b) return (a, b);
        if (CoordinateParser.TryParseRa(_data.TargetRaText, out var ra) && CoordinateParser.TryParseDec(_data.TargetDecText, out var dec)) return (ra, dec);
        return null;
    }

    // ── clicks ───────────────────────────────────────────────────────────────────────
    public async Task OnImageClickAsync(double col, double row)
    {
        if (Pixels is null || Mode == ViewerClickMode.None) return;
        var (cx, cy) = PsfService.RefineCentroid(Pixels, col, row, 8.0);
        if (!double.IsFinite(cx) || !double.IsFinite(cy) || Math.Abs(cx - col) > 10 || Math.Abs(cy - row) > 10) { cx = col; cy = row; }
        (double Ra, double Dec)? pos = null;
        if (Wcs is not null) pos = WcsService.PixelToSky(Wcs, cx, cy);

        switch (Mode)
        {
            case ViewerClickMode.PickTarget:
                if (pos is not { } tp) { Status = "This frame has no plate solution — pick on a solved frame."; return; }
                // A picked position is where the star is on THIS frame's date, so it is stored
                // with that epoch and Comp Stars won't apply the proper-motion correction again.
                double epoch = _frameEpoch ?? _data.FramesEpoch() ?? 2000.0;
                _data.SetTargetPosition(tp.Ra, tp.Dec, epoch, $"Picked on the image (position for {epoch:F2}, the frames' date).");
                _comps.ForgetTargetCorrection();
                Status = $"✓ Target set on the Data tab: RA {tp.Ra:F6}°, Dec {tp.Dec:F6}° (centroided). Run Comp Stars again to rebuild the ensemble around it.";
                OverlayChanged?.Invoke();
                break;
            case ViewerClickMode.EditComps:
                if (pos is not { } cp) { Status = "This frame has no plate solution — edit comps on a solved frame."; return; }
                await EditCompAsync(cp.Ra, cp.Dec);
                break;
        }
    }

    private double PixelDistance((double Ra, double Dec) a, (double Ra, double Dec) b)
    {
        if (Wcs is null) return double.MaxValue;
        var pa = WcsService.SkyToPixel(Wcs, a.Ra, a.Dec); var pb = WcsService.SkyToPixel(Wcs, b.Ra, b.Dec);
        if (pa is null || pb is null) return double.MaxValue;
        return Math.Sqrt(Math.Pow(pa.Value.X - pb.Value.X, 2) + Math.Pow(pa.Value.Y - pb.Value.Y, 2));
    }

    private async Task EditCompAsync(double ra, double dec)
    {
        if (_comps.Rows.Count == 0 && _comps.Stars.Count == 0)
        {
            Status = "Run Comp Stars first — manual edits add to (or remove from) the automatically selected ensemble.";
            return;
        }
        // 1) an existing selected comp nearby → toggle include
        var near = _comps.Rows.Where(r => r.Selected && r.Source is not null)
            .Select(r => (r, d: PixelDistance((r.Source!.Ra, r.Source.Dec), (ra, dec)))).OrderBy(z => z.d).FirstOrDefault();
        if (near.r is not null && near.d <= 12)
        {
            near.r.IsIncluded = !near.r.IsIncluded;
            Status = $"{near.r.Label}: {(near.r.IsIncluded ? "included again" : "excluded")} — applies to the next Photometry run.";
            OverlayChanged?.Invoke();
            return;
        }
        // 2) a rejected candidate nearby → promote it (it has a catalog magnitude)
        var rej = _comps.Rows.Where(r => !r.Selected && _rejectedSky.ContainsKey((r.X, r.Y)))
            .Select(r => (r, d: PixelDistance(_rejectedSky[(r.X, r.Y)], (ra, dec)))).OrderBy(z => z.d).FirstOrDefault();
        double? mag = null; string magSource = "manual", catalog = "Manual";
        CompRow? replaces = null;
        GaiaCompService.FieldStarInfo? fromField = null;
        // 2b) one of the "other stars" (dashed red) nearby → add it with its catalog magnitude
        var other = _comps.FieldStars
            .Select(f => (f, d: PixelDistance((f.Ra, f.Dec), (ra, dec)))).OrderBy(z => z.d).FirstOrDefault();
        if (!(rej.r is not null && rej.d <= 8 && rej.r.Mag is not null) &&
            other.f is { } fs && other.d <= 8 && fs.Mag is { } fm)
        {
            mag = fm; magSource = fs.MagSource ?? "catalog"; catalog = fs.Auid is not null ? "VSP" : "Gaia";
            if (AskMagnitudeFunc is not null)
            {
                var confirm = await AskMagnitudeFunc(
                    $"{fs.DisplayName} wasn't used by the automatic selection ({fs.Reason}). Add it as a comp? Catalog magnitude ({fs.MagSource}):", fm);
                if (confirm is null) { Status = "Not added."; return; }
                mag = confirm;
            }
            (ra, dec) = (fs.Ra, fs.Dec);
            fromField = fs;
        }
        else if (rej.r is not null && rej.d <= 8 && rej.r.Mag is { } rm)
        {
            mag = rm; magSource = rej.r.MagSource ?? "catalog"; catalog = rej.r.CatalogSource;
            if (AskMagnitudeFunc is not null)
            {
                var confirm = await AskMagnitudeFunc(
                    $"This star was rejected by the automatic selection ({rej.r.Reason}). Add it anyway? Catalog magnitude:", rm);
                if (confirm is null) { Status = "Not added."; return; }
                mag = confirm;
            }
            (ra, dec) = _rejectedSky[(rej.r.X, rej.r.Y)];
            replaces = rej.r;
        }
        else
        {
            if (AskMagnitudeFunc is null) { Status = "Can't ask for a magnitude here."; return; }
            mag = await AskMagnitudeFunc(
                $"Manual comparison star at RA {ra:F5}°, Dec {dec:F5}°. Enter its catalog magnitude in the {_data.FilterCode} band (e.g. from AAVSO VSP or APASS):", null);
            if (mag is null) { Status = "Not added."; return; }
        }
        var label = _comps.AddManualComp(ra, dec, mag.Value, magSource, catalog, _data.FilterCode, replaces, fromField);
        Status = label is null ? "Couldn't add the comp (no plate solution on the reference frame)." : $"✓ Added {label} (mag {mag:0.000}) — applies to the next Photometry run.";
        OverlayChanged?.Invoke();
    }

    // ── scan / exclusions ────────────────────────────────────────────────────────────
    [RelayCommand]
    private async Task ScanFrames()
    {
        if (IsScanning || Frames.Count == 0) return;
        IsScanning = true;
        _scanCts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<string>(s => ScanStatus = s);
            _scan = await FrameScanService.ScanAsync(Frames.Select(f => f.Path).ToList(), progress, _scanCts.Token);
            ApplyScan();
        }
        catch (OperationCanceledException) { ScanStatus = "Scan canceled."; }
        catch (Exception ex) { ScanStatus = $"Scan failed: {ex.Message}"; }
        finally { IsScanning = false; }
    }

    [RelayCommand] private void CancelScan() => _scanCts?.Cancel();

    partial void OnFlagSigmaChanged(double value) { if (_scan is not null) ApplyScan(); }

    private void ApplyScan()
    {
        if (_scan is null) return;
        var flagged = FrameScanService.Flag(_scan, FlagSigma, out var med, out var sig);
        for (int i = 0; i < Frames.Count && i < _scan.Count; i++)
        {
            var s = _scan[i];
            Frames[i].Background = double.IsFinite(s.Background) ? s.Background.ToString("F0", CultureInfo.InvariantCulture) : "n/a";
            Frames[i].Status = s.Error is not null ? "unreadable" : !s.HasWcs ? "no WCS" : flagged.Contains(i) ? "⚑ high background" : "ok";
        }
        ScanStatus = $"Scanned {_scan.Count} frames: median background {med:F0}, robust σ {sig:F0}; {flagged.Count} flagged (> {FlagSigma:0.#}σ above median, unreadable, or not plate-solved).";
    }

    [RelayCommand]
    private void ExcludeFlagged()
    {
        if (_scan is null) { ScanStatus = "Scan the frames first."; return; }
        var flagged = FrameScanService.Flag(_scan, FlagSigma, out _, out _);
        foreach (var i in flagged) if (i < Frames.Count) Frames[i].IsExcluded = true;
        ScanStatus = $"Excluded {flagged.Count} flagged frame(s).";
    }

    [RelayCommand]
    private void RestoreAll()
    {
        foreach (var f in Frames) f.IsExcluded = false;
        ScanStatus = "All frames restored.";
    }

    private bool _saving;
    private void SaveExclusions()
    {
        if (_saving) return;
        _saving = true;
        try { FrameExclusionService.SetExcluded(Directory, Frames.Where(f => f.IsExcluded).Select(f => f.Name)); }
        finally { _saving = false; }
        UpdateExclusionSummary();
    }

    private void UpdateExclusionSummary()
    {
        int n = Frames.Count(f => f.IsExcluded);
        ExclusionSummary = n == 0 ? $"{Frames.Count} frames, none excluded"
                                  : $"{Frames.Count} frames, {n} excluded (skipped by photometry; files are not moved)";
        // The comps were chosen on the first frame not excluded at the time. If that frame is
        // now excluded (e.g. it turned out cloudy), the comp list should be rebuilt.
        if (_comps.Rows.Count > 0 && _comps.ReferenceFramePath is { } refPath &&
            Frames.FirstOrDefault(f => string.Equals(f.Path, refPath, StringComparison.OrdinalIgnoreCase)) is { IsExcluded: true })
            ExclusionSummary += $"  ⚠ The comps were chosen on {System.IO.Path.GetFileName(refPath)}, which is now excluded — run Comp Stars again.";
    }
}
