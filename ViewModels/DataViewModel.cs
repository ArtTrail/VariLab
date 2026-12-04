using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>
/// Data tab — input folder of pre-calibrated, plate-solved FITS frames,
/// plus the target star's sky position and observation filter.
/// </summary>
public partial class DataViewModel : ViewModelBase
{
    // Issue #42 — the single process-wide shared instance (NOT a private Load()'d copy), so a
    // save here can't clobber a field another view-model just set. See ConfigService.Current.
    private readonly AppConfig _config = ConfigService.Current;

    [ObservableProperty] private string _inputDirectory = "";
    [ObservableProperty] private string _outputDirectory = "";  // where VariLab_ResultsN export folders go
    [ObservableProperty] private string _targetName     = "";   // star designation, for AAVSO export
    [ObservableProperty] private string _targetRaText    = "";   // decimal degrees or sexagesimal (HH:MM:SS)
    [ObservableProperty] private string _targetDecText   = "";   // decimal degrees or sexagesimal (+DD:MM:SS)
    [ObservableProperty] private string _filterCode      = "V";
    [ObservableProperty] private string _aavsoObserverCode = "";   // persisted across sessions — see constructor
    [ObservableProperty] private string _status          = "";
    [ObservableProperty] private bool   _isLookingUp     = false;

    /// <summary>True only after a successful name→RA/Dec lookup for the CURRENT TargetName —
    /// reset to false whenever TargetName changes (a resolution for the old name doesn't carry
    /// over) or a lookup fails. Comp Stars' Run button is gated on this, since running against
    /// an unresolved/stale RA/Dec is guaranteed to fail downstream anyway.</summary>
    [ObservableProperty] private bool   _targetResolved  = false;

    /// <summary>True only right after a failed lookup — distinct from simply "!TargetResolved",
    /// which is also true before any lookup has ever been attempted (nothing wrong yet, just
    /// nothing tried). Drives the Status text turning red; TargetResolved alone drives the Run
    /// button gating.</summary>
    [ObservableProperty] private bool   _lookupFailed    = false;

    // Matches TransitLab's full filter-code list (EquipmentTargetViewModel.FilterCodes), plus
    // Rc/Ic/C which VariLab already recognized and TransitLab doesn't separately list. Most of
    // these (SU, U, Y, J, H, K, MA, MB, MI, N/A, ST*) have no comp-star magnitude source in
    // GaiaCompService's VSP/APASS/GSPC maps — selecting one just falls through to the G→V
    // last resort, same as in TransitLab.
    public string[] FilterOptions { get; } =
    [
        "SU", "SG", "SR", "SI", "SZ",
        "U", "B", "V", "R", "Rc", "I", "Ic",
        "Y", "J", "H", "K",
        "CBB", "C", "CV", "IJ", "L", "MA", "MB", "MI", "N/A",
        "RJ", "STB", "STHBN", "STHBW", "STU", "STV", "STY",
    ];

    public DataViewModel() : this(true) { }

    /// <param name="autoDetectTarget">false for Batch Process's headless copy (see AutoDetectTarget).</param>
    public DataViewModel(bool autoDetectTarget)
    {
        AutoDetectTarget = autoDetectTarget;
        _aavsoObserverCode = _config.AavsoObserverCode;
        _aavsoGroup = _config.AavsoGroup;

        // Restore the last-used Target Directory (via the property setter, not the backing
        // field, so it drives the same auto-fill/auto-detect as a fresh Browse… pick). This
        // also fires OnInputDirectoryChanged below, which — since OutputDirUserSet is still
        // false at this point — defaults OutputDirectory to the PARENT of the Target Directory.
        //
        // The Output Directory always defaults to the Target Directory's parent each session; it
        // is NOT restored from a previously-remembered value (that used to stick the output to a
        // stale folder from an earlier session even after the Target Directory changed). Browsing
        // to a different Output Directory still overrides it for the rest of the current session.
        if (!string.IsNullOrEmpty(_config.LastTargetDirectory))
            InputDirectory = _config.LastTargetDirectory;
    }

    /// <summary>Issue #38 — optional AAVSO GROUP value (e.g. a campaign ID) for exported records.</summary>
    [ObservableProperty] private string _aavsoGroup = "";
    partial void OnAavsoGroupChanged(string value)
    {
        _config.AavsoGroup = value;
        ConfigService.Save(_config);
    }

    partial void OnAavsoObserverCodeChanged(string value)
    {
        _config.AavsoObserverCode = value;
        ConfigService.Save(_config);
    }

    /// <summary>Set by the view's code-behind to the platform folder picker. Second arg is the
    /// starting directory to suggest — each field passes its own current value, not a value
    /// shared across fields (see BrowseInputDirectory/BrowseOutputDirectory).</summary>
    public System.Func<string, string?, Task<string?>>? FolderPickerFunc { get; set; }

    private string? _lastAutoDetectedDir;

    // Issue #54 — non-empty when the selected input folder mixes more than one FILTER value
    // (e.g. SG/SR/SI in one directory); shown as a warning banner on the Data tab. Empty means a
    // single filter (or none detected). The pipeline still runs — this only surfaces that it
    // would blend bands into one light curve instead of doing it silently.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMixedFilterWarning))]
    private string _mixedFilterWarning = "";

    public bool HasMixedFilterWarning => !string.IsNullOrEmpty(MixedFilterWarning);

    /// <summary>True once the user has explicitly browsed to an Output Directory — after that,
    /// changing the Target Directory no longer overwrites it. Mirrors TransitLab's
    /// SaveDirUserSet pattern for the same "Directory to Save Plots" auto-fill-once behavior.</summary>
    public bool OutputDirUserSet { get; set; } = false;

    [RelayCommand]
    private async Task BrowseInputDirectory()
    {
        if (FolderPickerFunc is null) return;
        var path = await FolderPickerFunc("Select folder of pre-calibrated, plate-solved FITS frames", InputDirectory);
        if (!string.IsNullOrEmpty(path))
            InputDirectory = path;
    }

    [RelayCommand]
    private async Task BrowseOutputDirectory()
    {
        if (FolderPickerFunc is null) return;
        var path = await FolderPickerFunc("Select folder for VariLab's exported results", OutputDirectory);
        if (!string.IsNullOrEmpty(path))
        {
            // Overrides the parent-of-Target default for the rest of this session only — not
            // persisted, so the next session again defaults Output to the Target's parent.
            OutputDirectory = path;
            OutputDirUserSet = true;
        }
    }

    /// <summary>Raised whenever InputDirectory is set to a new value, so the other tabs (Comp
    /// Stars, Photometry, Results) can clear their previous dataset's stale results.</summary>
    public event Action? InputDirectoryChanged;

    /// <summary>Raised whenever TargetName is set to a new value, so the other tabs (Comp Stars,
    /// Photometry, Results) can clear their previous target's stale results — covers the case
    /// where the Target Directory is unchanged but the user has switched to a different star
    /// within the same field (e.g. a different variable in the same cluster).</summary>
    public event Action? TargetNameChanged;

    // ── Target position epoch ─────────────────────────────────────────────────────────
    // A target position is either a catalog position (epoch 2000.0: VSX/SIMBAD/NEA, or typed
    // in) or one for the frames' own date (corrected for proper motion at Look Up, or picked on
    // an image in the Field Viewer). Comp Stars must know which, or it applies the proper-motion
    // correction to a position that already has it (a perfect pick of HD 189733 would land
    // 6.7" off the other way). The epoch is tied to the exact RA/Dec text it was set with, so
    // typing new coordinates, or anything else that rewrites them, reverts to 2000.0 by itself.
    private (string Ra, string Dec, double Epoch, string Note)? _positionEpoch;

    /// <summary>Epoch (decimal year) of the current Target RA/Dec: 2000.0 unless the position was
    /// corrected at Look Up or picked on an image.</summary>
    public double TargetEpoch =>
        _positionEpoch is { } p && p.Ra == TargetRaText && p.Dec == TargetDecText ? p.Epoch : 2000.0;

    /// <summary>Shown under the coordinates: what date the position is for and where it came from.</summary>
    [ObservableProperty] private string _targetPositionNote = "";

    /// <summary>Sets the target coordinates as a position for <paramref name="epoch"/> (the
    /// frames' date). Used by the Field Viewer's Pick Target and by Look Up's correction.</summary>
    public void SetTargetPosition(double ra, double dec, double epoch, string note)
    {
        var raS  = ra.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
        var decS = dec.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
        _positionEpoch = (raS, decS, epoch, note);
        TargetRaText  = raS;
        TargetDecText = decS;
        UpdatePositionNote();
    }

    partial void OnTargetRaTextChanged(string value)  => UpdatePositionNote();
    partial void OnTargetDecTextChanged(string value) => UpdatePositionNote();

    private void UpdatePositionNote()
    {
        if (_positionEpoch is { } p && p.Ra == TargetRaText && p.Dec == TargetDecText)
            TargetPositionNote = p.Note;
        else
            TargetPositionNote = string.IsNullOrWhiteSpace(TargetRaText) ? ""
                : "Catalog position (epoch 2000). Comp Stars corrects it for the star's motion.";
    }

    /// <summary>The observation epoch of the first frame not excluded, or null.</summary>
    public double? FramesEpoch()
    {
        if (string.IsNullOrWhiteSpace(InputDirectory)) return null;
        var first = FrameExclusionService.FindIncludedFits(InputDirectory).FirstOrDefault();
        return first is null ? null : GaiaCompService.ObsEpochFromFits(first);
    }

    /// <summary>
    /// Reads the first FITS file's header for OBJECT (→ Target Name, planet-letter suffix
    /// stripped) and FILTER, then automatically looks up RA/Dec once a name is filled in.
    /// Also defaults Output Directory to match, unless the user has already browsed their own.
    /// Persists the directory so the next launch defaults to this one.
    /// </summary>
    partial void OnInputDirectoryChanged(string value)
    {
        InputDirectoryChanged?.Invoke();

        // Issue #41 — default to the PARENT of the Target Directory (e.g. "...\aligned" for a
        // Target Directory of "...\aligned\pipelineout"), not the Target Directory itself:
        // results naturally belong next to the data being processed, one level up from the raw
        // frames. Falls back to the Target Directory unchanged if it has no parent (a drive
        // root) or the path can't be parsed.
        if (!OutputDirUserSet)
            OutputDirectory = ParentDirectoryOrSelf(value);

        _config.LastTargetDirectory = value;
        ConfigService.Save(_config);

        if (value == _lastAutoDetectedDir || !AutoDetectTarget) return;

        var fitsPath = FitsHeaderService.FindFirstFits(value);
        if (fitsPath is null) return;

        _lastAutoDetectedDir = value;
        _ = AutoDetectFromFitsAsync(fitsPath);
    }

    /// <summary>The name written to the AAVSO report's NAME field. WebObs accepts only names VSX
    /// knows as the star's own name, so when Look Up resolves the target in VSX this is VSX's name
    /// (e.g. HD 189733 → "V0452 Vul"); otherwise it's the name as typed.</summary>
    public string AavsoName => string.IsNullOrWhiteSpace(_vsxName) ? TargetName : _vsxName;
    private string? _vsxName;

    /// <summary>false for Batch Process's own (headless) Data tab: choosing the frames folder must
    /// not fill in Target Name from the OBJECT header and look it up — that background lookup could
    /// finish after the batch's first target was looked up and overwrite it.</summary>
    public bool AutoDetectTarget { get; set; } = true;

    // ── Batch Process (Manual mode) ──────────────────────────────────────────────────────
    /// <summary>Data tab's Batch Process switch: hides the single Target Name / RA / Dec and
    /// shows the batch target list instead.</summary>
    [ObservableProperty] private bool _isBatchMode;

    /// <summary>The batch coordinator (target list, Setup Batch), set by MainWindowViewModel.</summary>
    public BatchViewModel Batch { get; set; } = null!;

    public BatchSetupService.TargetSnapshot TakeTargetSnapshot() => new()
    {
        Name = TargetName, RaText = TargetRaText, DecText = TargetDecText,
        Epoch = TargetEpoch, PositionNote = TargetPositionNote, VsxName = _vsxName,
    };

    /// <summary>Puts a saved batch target back on the Data tab (name, position and its epoch,
    /// VSX name for the AAVSO report) without a new lookup. Setting the name clears the
    /// downstream tabs, exactly as typing a new name does.</summary>
    public void ApplyTargetSnapshot(BatchSetupService.TargetSnapshot t)
    {
        TargetName = t.Name;
        if (CoordinateParser.TryParseRa(t.RaText, out var ra) && CoordinateParser.TryParseDec(t.DecText, out var dec)
            && Math.Abs(t.Epoch - 2000.0) > 1e-6)
        {
            _positionEpoch = (t.RaText, t.DecText, t.Epoch, t.PositionNote);
            TargetRaText = t.RaText;
            TargetDecText = t.DecText;
            UpdatePositionNote();
        }
        else
        {
            _positionEpoch = null;
            TargetRaText = t.RaText;
            TargetDecText = t.DecText;
        }
        _vsxName = t.VsxName;
        TargetResolved = true;
        LookupFailed = false;
        Status = $"✓  {t.Name}: position from the batch setup (RA={t.RaText}, Dec={t.DecText})";
    }

    partial void OnTargetNameChanged(string value)
    {
        _vsxName = null;
        TargetResolved = false;
        LookupFailed   = false;
        TargetNameChanged?.Invoke();
    }

    private async Task AutoDetectFromFitsAsync(string fitsPath)
    {
        FitsHeaderService.FitsHeader hdr;
        try
        {
            hdr = FitsHeaderService.Read(fitsPath);
        }
        catch (Exception ex)
        {
            Status = $"✗  Could not read FITS header: {ex.Message}";
            SessionLogService.Write($"[Data] FITS header read failed: {ex}");
            return;
        }

        var filter = hdr.Get("FILTER");
        if (!string.IsNullOrWhiteSpace(filter))
            FilterCode = MatchFilterOption(filter);

        // Issue #54 — a folder that mixes photometric bands (e.g. SG/SR/SI) would otherwise be
        // silently combined into one meaningless multi-band light curve. Scan every frame's
        // FILTER header (header-only reads, off the UI thread) and surface a warning; the run is
        // still allowed (the user may have a reason), just no longer silent.
        var dir = InputDirectory;
        var distinctFilters = await Task.Run(() => FitsHeaderService.GetDistinctFilters(dir));
        if (distinctFilters.Count > 1)
        {
            MixedFilterWarning = $"⚠  This folder mixes {distinctFilters.Count} filters " +
                $"({string.Join(", ", distinctFilters)}). VariLab combines every FITS in the folder " +
                $"into one light curve — process one filter per folder, or the bands will blend.";
            SessionLogService.Write($"[Data] Mixed-filter folder ({distinctFilters.Count}): " +
                $"{string.Join(", ", distinctFilters)} — bands will blend if run as-is (#54).");
        }
        else
        {
            MixedFilterWarning = "";
        }

        var obj = hdr.Get("OBJECT");
        if (!string.IsNullOrWhiteSpace(obj))
        {
            TargetName = StripPlanetSuffix(obj);
            await LookUpCoordinates();
        }
    }

    /// <summary>A star name reduced for comparing spellings: lower case, no spaces/underscores/
    /// hyphens, and no leading zeros in number runs ("V 0921 Peg" and "v921peg" → "v921peg").</summary>
    private static string NormalizeStarName(string name)
    {
        var s = Regex.Replace(name.ToLowerInvariant(), @"[\s_\-]+", "");
        return Regex.Replace(s, @"(?<!\d)0+(?=\d)", "");
    }

    /// <summary>Strips a trailing single lowercase planet-letter designator, e.g. "KELT-8 b" → "KELT-8",
    /// "TOI-4463 A b" → "TOI-4463 A" (the uppercase host-star component letter is kept).</summary>
    private static string StripPlanetSuffix(string name)
        => Regex.Replace(name.Trim(), @"\s+[a-z]$", "");

    /// <summary>Issue #41 — the directory one level up from <paramref name="path"/>, or
    /// <paramref name="path"/> itself if it has no parent (a drive root) or isn't parseable.
    /// Trims a trailing separator first so "...\pipelineout\" resolves to "...\aligned", not
    /// back to "...\pipelineout" (Directory.GetParent treats a trailing separator as "already
    /// at this directory, no further to go").</summary>
    private static string ParentDirectoryOrSelf(string path)
    {
        try
        {
            var trimmed = path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            // Directory.GetParent("C:") is a .NET quirk: a bare "drive:" with no separator is
            // treated as a relative reference to that drive's OWN current directory, not the
            // root — so trimming "C:\" down to "C:" would silently return something unrelated
            // (e.g. the process's working directory) instead of null/the root. Keep one
            // separator for a bare drive root.
            if (Regex.IsMatch(trimmed, @"^[A-Za-z]:$"))
                trimmed += System.IO.Path.DirectorySeparatorChar;
            var parent = System.IO.Directory.GetParent(trimmed);
            return parent?.FullName ?? path;
        }
        catch
        {
            return path;
        }
    }

    /// <summary>The filter code and target name a frame's FILTER / OBJECT headers give (as the Data
    /// tab fills them in) — used by the Automator.</summary>
    public static (string Filter, string Target) FromFitsHeader(string fitsPath)
    {
        var dv = new DataViewModel(autoDetectTarget: false);
        var h = FitsHeaderService.Read(fitsPath);
        var f = h.Get("FILTER");
        var o = h.Get("OBJECT");
        return (string.IsNullOrWhiteSpace(f) ? "" : dv.MatchFilterOption(f.Trim()),
                string.IsNullOrWhiteSpace(o) ? "" : StripPlanetSuffix(o));
    }

    private string MatchFilterOption(string headerFilter)
    {
        foreach (var opt in FilterOptions)
            if (opt.Equals(headerFilter, StringComparison.OrdinalIgnoreCase))
                return opt;

        if (headerFilter.Equals("Clear", StringComparison.OrdinalIgnoreCase))
            return "CV";

        return headerFilter;
    }

    /// <summary>Resolves TargetName to RA/Dec via AAVSO VSX → NASA Exoplanet Archive → SIMBAD, in order.</summary>
    [RelayCommand]
    private async Task LookUpCoordinates()
    {
        if (string.IsNullOrWhiteSpace(TargetName))
        {
            Status = "Enter a target name first.";
            return;
        }

        IsLookingUp = true;
        Status = "⟳  Trying AAVSO VSX…";
        var progress = new Progress<string>(s => Status = s);

        try
        {
            var result = await TargetResolverService.ResolveAsync(TargetName, progress);
            if (result is null)
            {
                TargetResolved = false;
                LookupFailed   = true;
                Status = $"✗  '{TargetName}' not found in VSX, NASA Exoplanet Archive, or SIMBAD.";
                return;
            }

            // Use VSX's official spelling when the typed name is just a variant of it ("V 0921 Peg",
            // "v921 peg" → "V0921 Peg"), so the AAVSO report's NAME is one WebObs recognizes. A
            // genuinely different name (an alias such as HD 189733 → V0452 Vul) is left as typed.
            // Renaming fires OnTargetNameChanged (clears stale results), so it's done before
            // TargetResolved is set below.
            if (result.Source.Contains("VSX", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(result.MatchedName) &&
                result.MatchedName != TargetName &&
                NormalizeStarName(result.MatchedName) == NormalizeStarName(TargetName))
            {
                SessionLogService.Write($"[Data] Target name '{TargetName}' → VSX spelling '{result.MatchedName}'");
                TargetName = result.MatchedName;
            }

            // An alias (HD 189733) is kept as the display/file name, but the AAVSO report uses VSX's
            // name (V0452 Vul): WebObs rejects a name it has no AUID for.
            if (result.Source.Contains("VSX", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(result.MatchedName))
            {
                _vsxName = result.MatchedName.Trim();
                if (_vsxName != TargetName)
                    SessionLogService.Write($"[Data] Target '{TargetName}' is '{_vsxName}' in VSX; the AAVSO report will use '{_vsxName}'");
            }

            _positionEpoch = null;
            TargetRaText  = result.Ra.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
            TargetDecText = result.Dec.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
            TargetResolved = true;
            LookupFailed   = false;
            string resolved = $"✓  Resolved via {result.Source} as '{result.MatchedName}'  " +
                              $"(RA={result.Ra:F6}, Dec={result.Dec:F6})";
            Status = resolved;

            // Move the catalog position (epoch 2000) to the frames' date with the star's Gaia
            // proper motion, so the Field Viewer and Comp Stars start on the star itself. Needs
            // the frames (for their date); without them, or if Gaia doesn't answer, the position
            // stays at epoch 2000 and Comp Stars applies the correction as before.
            var framesEpoch = await Task.Run(FramesEpoch);
            if (framesEpoch is { } toEpoch)
            {
                Status = resolved + "  ⟳ checking the star's motion (Gaia)…";
                try
                {
                    using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60));
                    var corr = await GaiaCompService.CorrectTargetPositionAsync(result.Ra, result.Dec, 2000.0, toEpoch, cts.Token);
                    if (corr is null)
                    {
                        Status = resolved;
                        SessionLogService.Write($"[Data] Proper-motion check: no Gaia match within 30\" of {result.Ra:F6} {result.Dec:F6} — position left at epoch 2000");
                    }
                    else
                    {
                        string note = corr.ShiftArcsec >= 0.05
                            ? $"Position for {toEpoch:F2} (the frames' date): moved {corr.ShiftArcsec:F1}\" from the catalog position for the star's proper motion."
                            : $"Position for {toEpoch:F2} (the frames' date); the star's proper motion is negligible.";
                        SetTargetPosition(corr.Ra, corr.Dec, toEpoch, note);
                        Status = corr.ShiftArcsec >= 0.05
                            ? resolved + $"  — corrected {corr.ShiftArcsec:F1}\" for proper motion"
                            : resolved;
                        SessionLogService.Write($"[Data] Proper-motion correction at Look Up: epoch 2000.0 → {toEpoch:F2}, " +
                            $"shift {corr.ShiftArcsec:F2}\" → RA={corr.Ra:F6} Dec={corr.Dec:F6} (Gaia G={corr.GMag:F2})");
                    }
                }
                catch (Exception ex)
                {
                    Status = resolved + "  (proper-motion check unavailable — Comp Stars will apply it)";
                    SessionLogService.Write($"[Data] Proper-motion check failed: {ex.Message} — position left at epoch 2000");
                }
            }
        }
        finally
        {
            IsLookingUp = false;
        }
    }
}
