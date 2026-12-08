using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace VariLab.Services;

/// <summary>Loads and saves config.json in %AppData%\VariLab\ — the last-used AAVSO Observer
/// Code, and each directory field's own last-used value (Data tab's Target/Output
/// Directories, Batch window's Input/Results Directories), so none of them need re-picking
/// every session.</summary>
public static class ConfigService
{
    private static readonly string AppDataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VariLab");

    private static readonly string ConfigPath = Path.Combine(AppDataDir, "config.json");

    // Issue #42 — a single process-wide config instance, lazily loaded once. Previously every
    // view-model (Data/Batch/Settings/MainWindow) called Load() independently at construction
    // and held its own long-lived copy, saving the WHOLE object back on any unrelated change
    // (e.g. picking a directory). Because those copies were loaded before another one's edit,
    // whichever saved LAST silently overwrote fields it never touched back to their stale
    // values — concretely, the Sensor/Detector popup's "Don't show again" checkbox (saves
    // ShowSettingsBeforeRun=false) kept getting reverted to true by the next directory pick.
    // Routing every read/write through this single shared instance means there is only ever one
    // in-memory copy to go stale, so a save from any one view-model can no longer clobber a
    // field another one just set.
    private static AppConfig? _current;

    /// <summary>The one shared, process-wide config instance. All reads/writes should go through
    /// this (not a private per-view-model copy) — see the class remarks on issue #42.</summary>
    public static AppConfig Current => _current ??= Load();

    /// <summary>True when config.json was already on disk when it was first loaded this run, i.e.
    /// VariLab has been run on this machine before (an upgrade, not a brand-new install).</summary>
    public static bool ExistedAtStartup { get; private set; }

    /// <summary>Loads config.json fresh from disk. Prefer <see cref="Current"/> for normal
    /// read/write use; this is for the rare case of deliberately re-reading the file (there is
    /// currently no such case in the app, since <see cref="Current"/> is the single source of
    /// truth for the lifetime of the process).</summary>
    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                ExistedAtStartup = true;
                var json = File.ReadAllText(ConfigPath);
                return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
            }
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Config] Load failed: {ex.Message}");
        }
        return new AppConfig();
    }

    /// <summary>Saves <see cref="Current"/> to config.json.</summary>
    public static void Save() => Save(Current);

    public static void Save(AppConfig cfg)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Config] Save failed: {ex.Message}");
        }
    }
}

public class AppConfig
{
    public string AavsoObserverCode { get; set; } = "";

    // Each directory field remembers its own last-used value independently (not a single
    // shared "last directory") — LastTargetDirectory kept under its original name for
    // backward compatibility with config.json files that already exist on disk.
    public string LastTargetDirectory { get; set; } = "";
    public string LastOutputDirectory { get; set; } = "";
    public string LastBatchInputDirectory { get; set; } = "";
    public string LastBatchResultsDirectory { get; set; } = "";
    public string LastImportFilePath { get; set; } = "";
    // Period Analysis tab: each of its three browse buttons starts where IT was last used.
    public string LastPeriodLoadFilesDirectory  { get; set; } = "";
    public string LastPeriodLoadFolderDirectory { get; set; } = "";
    public string LastPeriodSaveDirectory       { get; set; } = "";
    // Automator (Tools menu): last settings.
    public string AutomatorFolder      { get; set; } = "";
    public string AutomatorStartTime   { get; set; } = "";
    public string AutomatorOutputFolder { get; set; } = "";   // blank = the monitored folder's parent
    public string AutomatorAperture    { get; set; } = "Aperture Sweep";
    public double AutomatorMultiplier  { get; set; } = 1.5;
    public string AutomatorSweep       { get; set; } = "0.8, 0.9, 1.0, 1.1, 1.2, 1.3, 1.4, 1.5, 1.6, 1.7, 1.8, 1.9, 2.0, 2.1, 2.2, 2.3, 2.4, 2.5, 2.6, 2.7";   // 1.0 and Auto (1.7) are always measured
    // Batch Process: the aperture for Auto targets, remembered between sessions.
    public string BatchAutoAperture    { get; set; } = "Aperture Sweep";
    public double BatchAutoMultiplier  { get; set; } = 1.5;
    public string BatchSweep           { get; set; } = "0.8, 0.9, 1.0, 1.1, 1.2, 1.3, 1.4, 1.5, 1.6, 1.7, 1.8, 1.9, 2.0, 2.1, 2.2, 2.3, 2.4, 2.5, 2.6, 2.7";
    public bool   AutomatorRunAperture { get; set; } = true;
    public bool   AutomatorRunPsfFit   { get; set; } = false;
    public bool   AutomatorPopUp       { get; set; } = true;

    // Transforms tab: Load Files and Load Folder each remember their own last folder.
    public string LastTransformsLoadFilesDirectory  { get; set; } = "";
    public string LastTransformsLoadFolderDirectory { get; set; } = "";
    public string SkippedUpdateVersion { get; set; } = "";

    // Issue #49 — the app version whose "What's New" popup has already been shown. On launch, if
    // this differs from the running AppVersion AND is non-empty (i.e. the user is coming from an
    // earlier version, not a brand-new install), the Revision History is shown once as a What's
    // New popup, then this is set to the current version so it doesn't show again until the next
    // update. Empty on a fresh install (and on the first run of the version that introduced this
    // feature), which just records the current version without showing anything.
    public string LastWhatsNewVersion { get; set; } = "";

    // Issue #33 — fallback detector read noise (electrons) used in the SNR/noise model when a
    // frame's FITS header carries no read-noise keyword (RDNOISE/READNOIS/…) and the active
    // Sensor/Detector profile is in "From header" mode. ~2 e- is typical for a cooled CMOS
    // camera. Set <= 0 to disable the read-noise term entirely.
    public double DefaultReadNoiseElectrons { get; set; } = 2.0;

    // Issue #34 — Tools → Settings → Sensor/Detector. Saved sensor profiles (gain + read noise,
    // each either read from the FITS header or entered manually), the name of the active one,
    // and whether to show the pre-run settings confirmation popup.
    public List<SensorProfile> SensorProfiles     { get; set; } = new();
    public string              ActiveSensorProfile { get; set; } = "";
    public bool                ShowSettingsBeforeRun { get; set; } = true;

    // Issue #35-adjacent — PSF Fit: rebuild the ePSF every N frames instead of using one static
    // model for the whole run, so it tracks seeing/focus drift (helps crowded/blended targets).
    // 0 = single static ePSF (original behavior); a typical value for a long run is ~40-50.
    public int EpsfRebuildInterval { get; set; } = 0;

    // Issue #47 — max parallel workers for the Aperture (C#) and PSF Fit (Python) per-frame
    // loops. Default 4 matches the measured-safe value baked in before this was configurable
    // (see PhotometryService.cs / psf_engine.py comments) — this workload is often disk-I/O-
    // bound, so raising it is NOT automatically faster and was measured to be actively slower
    // at higher counts on at least one 24-core machine. User-configurable since every machine's
    // core count and storage (HDD/SSD/NVMe) differs; test on your own hardware before raising it.
    public int MaxParallelWorkers { get; set; } = 4;

    // Issue #72 — Aperture photometry sizing. Manual=false (default) is the original automatic
    // sizing (1.7x reference FWHM, annulus 3x/5x FWHM). Manual uses ApertureMultiplier x FWHM;
    // the annulus follows the aperture at Auto's proportions unless AnnulusFollowsAperture is
    // off, in which case AnnulusInnerX/AnnulusOuterX are multiples of the aperture radius.
    public bool   ApertureManual         { get; set; } = false;
    public double ApertureMultiplier     { get; set; } = 1.7;
    public bool   AnnulusFollowsAperture { get; set; } = true;
    public double AnnulusInnerX          { get; set; } = 3.0 / 1.7;
    public double AnnulusOuterX          { get; set; } = 5.0 / 1.7;

    // Issue #38 — apply the library color-term calibration for the run's filter on export
    // (TRANS=YES). Off by default: untransformed output is unchanged unless the user opts in.
    public bool   ApplyTransforms        { get; set; } = false;
    // The telescope + camera Setup ID whose calibration the transformation uses (must match the
    // library calibration's Setup ID; empty = not chosen yet).
    public string TransformSetupId       { get; set; } = "";

    // Issue #38 (campaign work) — optional AAVSO GROUP value (e.g. a campaign/slot ID) written into
    // every exported AAVSO record. Blank = "na".
    public string AavsoGroup             { get; set; } = "";
}

/// <summary>Issue #34 — one named Sensor/Detector profile. Each of gain and read noise is either
/// taken from the FITS header (with an app-default fallback when the header has no valid keyword)
/// or entered manually to override the header. Gain and read noise scale the SNR/uncertainty
/// model only — they do not change measured magnitudes (gain cancels in the flux ratio).</summary>
public class SensorProfile
{
    public string Name { get; set; } = "Default";

    /// <summary>true = use EGAIN/GAIN from the header (fallback 1.0 e-/ADU); false = use GainManual.</summary>
    public bool   GainFromHeader { get; set; } = true;
    public double GainManual     { get; set; } = 1.0;

    /// <summary>true = use RDNOISE/READNOIS/… from the header (fallback DefaultReadNoiseElectrons);
    /// false = use ReadNoiseManual.</summary>
    public bool   ReadNoiseFromHeader { get; set; } = true;
    public double ReadNoiseManual     { get; set; } = 2.0;
}
