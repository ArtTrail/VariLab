using System;
using System.Linq;

namespace VariLab.Services;

/// <summary>
/// Issue #34 — resolves the effective detector gain and read noise for a run from the active
/// Sensor/Detector profile (Tools → Settings) plus the FITS header, and reports where each value
/// came from so the pre-run confirmation popup can show it and flag discrepancies.
///
/// These values scale the SNR/uncertainty model ONLY — they do not change measured magnitudes
/// (gain cancels in the differential flux ratio; read noise only nudges the SNR-weighted median).
///
/// <see cref="PsfService.GetGain"/> / <see cref="PsfService.GetReadNoise"/> delegate here, so the
/// whole pipeline (comp validation, aperture + PSF diagnostics) honors the active profile without
/// any call-site changes. <see cref="Current"/> is cached; <see cref="Reload"/> refreshes it after
/// the Settings window saves.
/// </summary>
public static class SensorSettingsService
{
    /// <summary>Fallback gain used when the profile is in "From header" mode and the header has no
    /// valid EGAIN/GAIN keyword (treats ADU as electrons — the neutral choice for an unknown
    /// camera).</summary>
    public const double DefaultGainEPerAdu = 1.0;

    private static SensorProfile? _current;
    private static double _defaultReadNoise = 2.0;

    /// <summary>The active Sensor/Detector profile (built-in default until the user saves one).</summary>
    public static SensorProfile Current
    {
        get { if (_current is null) Reload(); return _current!; }
    }

    /// <summary>App-default read noise (e-) — the header-mode fallback; from AppConfig so it stays
    /// user-editable (issue #33).</summary>
    public static double DefaultReadNoiseElectrons => _defaultReadNoise;

    /// <summary>Re-read the active profile + defaults from config.json. Called at first use and by
    /// the Settings view-model after a save, so a changed profile takes effect on the next run.</summary>
    public static void Reload()
    {
        var cfg = ConfigService.Current;   // issue #42 — the shared instance, not a fresh disk read
        _defaultReadNoise = cfg.DefaultReadNoiseElectrons;
        _current = cfg.SensorProfiles.FirstOrDefault(p => p.Name == cfg.ActiveSensorProfile)
                   ?? new SensorProfile();
    }

    // ── Resolution ─────────────────────────────────────────────────────────────

    /// <summary>One resolved detector value, with a human-readable source and an optional note
    /// (a discrepancy or fallback reason) for the pre-run popup.</summary>
    public record ResolvedValue(double Value, string Source, string? Note);

    public static ResolvedValue ResolveGain(FitsHeaderService.FitsHeader? hdr)
    {
        var p = Current;
        double? egain = hdr?.GetDouble("EGAIN");
        double? gain  = hdr?.GetDouble("GAIN");
        bool   egOk   = egain is >= 0.1 and <= 10.0;
        bool   gOk    = gain  is >= 0.1 and <= 10.0;
        double headerVal = egOk ? egain!.Value : gOk ? gain!.Value : double.NaN;
        string headerKey = egOk ? "EGAIN" : "GAIN";
        bool   headerValid = egOk || gOk;

        if (!p.GainFromHeader)
        {
            double v = Math.Clamp(p.GainManual, 0.001, 100.0);
            string? note = headerValid && Math.Abs(headerVal - v) > 1e-9
                ? $"manual override {v:0.###} e-/ADU (header {headerKey}={headerVal:0.###})"
                : null;
            return new ResolvedValue(v, "manual", note);
        }

        if (headerValid)
            return new ResolvedValue(headerVal, $"FITS header ({headerKey})", null);

        string note2 = gain.HasValue
            ? $"header GAIN={gain.Value:0.#} isn't a valid e-/ADU — ignored"
            : "no EGAIN/GAIN keyword in header";
        return new ResolvedValue(DefaultGainEPerAdu, $"app default ({DefaultGainEPerAdu:0.#} e-/ADU)", note2);
    }

    public static ResolvedValue ResolveReadNoise(FitsHeaderService.FitsHeader? hdr)
    {
        var p = Current;
        double? hv = null; string? key = null;
        foreach (var k in new[] { "RDNOISE", "READNOIS", "RDNOISEE", "RDNOISE1", "READNOISE" })
        {
            var v = hdr?.GetDouble(k);
            if (v is >= 0.0 and <= 100.0) { hv = v; key = k; break; }
        }

        if (!p.ReadNoiseFromHeader)
        {
            double v = Math.Clamp(p.ReadNoiseManual, 0.0, 100.0);
            string? note = hv.HasValue && Math.Abs(hv.Value - v) > 1e-9
                ? $"manual override {v:0.##} e- (header {key}={hv.Value:0.##})"
                : null;
            return new ResolvedValue(v, "manual", note);
        }

        if (hv.HasValue)
            return new ResolvedValue(hv.Value, $"FITS header ({key})", null);

        double dflt = Math.Clamp(_defaultReadNoise, 0.0, 100.0);
        return new ResolvedValue(dflt, $"app default ({dflt:0.#} e-)", "no read-noise keyword in header");
    }

    // ── Pre-run summary ───────────────────────────────────────────────────────

    public record RunSummary(ResolvedValue Gain, ResolvedValue ReadNoise, string ProfileName,
                             bool HasNotes, string? Problem);

    /// <summary>Resolve gain + read noise against the first frame in <paramref name="inputDir"/>
    /// for the pre-run popup. Never throws — an unreadable/empty directory is reported via
    /// <see cref="RunSummary.Problem"/> and the values fall back to the profile's non-header side.</summary>
    public static RunSummary BuildRunSummary(string? inputDir)
    {
        FitsHeaderService.FitsHeader? hdr = null;
        string? problem = null;
        try
        {
            if (string.IsNullOrWhiteSpace(inputDir))
                problem = "No input directory set.";
            else
            {
                var files = FitsHeaderService.FindAllFits(inputDir);
                if (files.Length == 0) problem = "No FITS files found in the input directory.";
                else hdr = FitsHeaderService.Read(files[0]);
            }
        }
        catch (Exception ex) { problem = $"Could not read a reference frame: {ex.Message}"; }

        var g = ResolveGain(hdr);
        var r = ResolveReadNoise(hdr);
        bool notes = g.Note is not null || r.Note is not null || problem is not null;
        return new RunSummary(g, r, Current.Name, notes, problem);
    }
}
