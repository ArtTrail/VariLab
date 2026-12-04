using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace VariLab.Services;

/// <summary>
/// Issue #73 — statistics for the Aperture Sweep: how the target's light curve AND the comparison
/// stars respond as the aperture size changes. Deliberately makes no recommendation: choosing the
/// size that flattens the target's own light curve would suppress genuine variability, which is
/// what VariLab exists to detect. Showing the comps alongside lets the user tell a systematic
/// (aperture/PSF) effect — the comps move too — from the star itself.
/// </summary>
public static class ApertureSweepService
{
    /// <summary>Light-curve statistics for one series.</summary>
    /// <param name="DriftMag">Linear trend over the run (slope x time span), mag.</param>
    /// <param name="LinResidMag">RMS scatter about that linear trend, mag.</param>
    /// <param name="PointToPointMag">Robust point-to-point scatter (1.4826 x MAD of successive
    /// differences / sqrt 2), mag — insensitive to slow trends.</param>
    public sealed record SeriesStats(int N, double DriftMag, double LinResidMag, double PointToPointMag);

    public sealed record CompStats(string Label, SeriesStats Stats);

    public sealed record SweepRow(
        string Sizing, double Multiplier, bool IsAuto,
        double AperturePx, double AnnulusInnerPx, double AnnulusOuterPx,
        int FramesUsed, int FramesTotal,
        SeriesStats? Target,
        double? CompMedianAbsDrift, double? CompMedianLinResid, double? CompMaxAbsDrift,
        int CompsUsed, IReadOnlyList<CompStats> PerComp,
        double? TargetMedianMag = null);

    /// <summary>Level guard: a size whose median target magnitude differs from the 1.0 x FWHM
    /// aperture's by more than this is not chosen automatically. A larger aperture takes in more of
    /// a neighbor's light; when that neighbor is brighter and constant, the target's light curve gets
    /// QUIETER (lower scatter) while it mostly measures the neighbor. M15 11/20/2026: V0953 at 2.7 x
    /// FWHM had the lowest scatter of its sizes (26 mmag) but read 14.52 against a VSX range of
    /// 15.73-16.25; at 1.0 x it read 15.94. On an isolated target (V0804) the level drifted only
    /// 0.03 mag from 0.8 x to 1.0 x and 0.09 mag from 1.0 x to 2.7 x, so 0.10 mag only catches
    /// contamination. The reference is a FIXED size (1.0 x, always measured) rather than the
    /// smallest size listed, so the guard doesn't change with the list: measured from 0.8 x, the
    /// isolated target's slow drift crossed the limit at 2.4 x.</summary>
    public const double LevelGuardMag = 0.10;

    /// <summary>The aperture (x FWHM) whose level the guard compares against; always measured.</summary>
    public const double GuardReferenceMultiplier = 1.0;

    /// <summary>The level the guard compares against: the median target magnitude at 1.0 x FWHM;
    /// if that size wasn't measured (the interactive Sweep window measures only what's listed),
    /// the measured size closest to it. Null if none.</summary>
    public static double? GuardReferenceMag(IReadOnlyList<SweepRow> rows) =>
        rows.Where(r => r.FramesUsed > 0 && r.TargetMedianMag is { } m && double.IsFinite(m))
            .OrderBy(r => Math.Abs(r.Multiplier - GuardReferenceMultiplier)).ThenBy(r => r.IsAuto)
            .Select(r => r.TargetMedianMag).FirstOrDefault();

    /// <summary>True when the level guard rules this size out of the automatic choice.</summary>
    public static bool FailsLevelGuard(SweepRow r, double? refMag) =>
        refMag is { } m0 && r.TargetMedianMag is { } m && Math.Abs(m - m0) > LevelGuardMag;

    public static SeriesStats? Stats(IReadOnlyList<double> jd, IReadOnlyList<double> mag)
    {
        int n = Math.Min(jd.Count, mag.Count);
        if (n < 3) return null;
        double t0 = jd.Min();
        var t = jd.Take(n).Select(j => (j - t0) * 24.0).ToArray();   // hours
        var y = mag.Take(n).ToArray();
        double tm = t.Average(), ym = y.Average();
        double sxx = 0, sxy = 0;
        for (int i = 0; i < n; i++) { sxx += (t[i] - tm) * (t[i] - tm); sxy += (t[i] - tm) * (y[i] - ym); }
        double slope = sxx > 0 ? sxy / sxx : 0;
        double icpt = ym - slope * tm;
        double span = t.Max() - t.Min();
        double ss = 0;
        for (int i = 0; i < n; i++) { double r = y[i] - (icpt + slope * t[i]); ss += r * r; }
        double linRes = Math.Sqrt(ss / n);

        // point-to-point in time order
        var order = Enumerable.Range(0, n).OrderBy(i => t[i]).ToArray();
        var d = new List<double>(n - 1);
        for (int k = 1; k < n; k++) d.Add(y[order[k]] - y[order[k - 1]]);
        double med = Median(d);
        double mad = Median(d.Select(v => Math.Abs(v - med)).ToList());
        double p2p = 1.4826 * mad / Math.Sqrt(2.0);
        return new SeriesStats(n, slope * span, linRes, p2p);
    }

    /// <summary>Builds one sweep row from a finished Aperture result.</summary>
    /// <summary>Automatic choice for unattended runs (Batch / Automator sweep): among the sizes that
    /// keep at least 90% of the most frames any size kept, the one with the lowest point-to-point
    /// scatter of the TARGET's light curve. Point-to-point scatter compares each frame with the next
    /// (minutes apart), so it measures the noise in the target's own aperture — neighbor light,
    /// sky, centering — and not its variability, which changes little between consecutive frames;
    /// it does not reward flattening the light curve (drift / amplitude are not used).
    /// (The comps' scatter was used first, but in the M15 tests it hardly changed with aperture size
    /// — about 25–30 mmag at every size — so it chose among near-ties, while the target's own noise
    /// differed up to 2×.) Ties (within 0.5 mmag) go to the smaller aperture. Falls back to the comps'
    /// scatter when no size has target statistics. Null when nothing could be measured.
    /// Sizes whose level differs from the 1.0 x FWHM aperture's by more than LevelGuardMag are left
    /// out first (a neighbor's light, see LevelGuardMag).</summary>
    public static SweepRow? PickBest(IReadOnlyList<SweepRow> rows)
    {
        var refMag = GuardReferenceMag(rows);
        var guarded = rows.Where(r => !FailsLevelGuard(r, refMag)).ToList();
        if (guarded.Count > 0) rows = guarded;
        var cands = rows.Where(r => r.FramesUsed > 0 && r.Target is { } t && double.IsFinite(t.PointToPointMag)).ToList();
        if (cands.Count > 0)
        {
            int maxF = cands.Max(r => r.FramesUsed);
            return cands.Where(r => r.FramesUsed >= 0.9 * maxF)
                        .OrderBy(r => Math.Round(r.Target!.PointToPointMag * 2000) / 2000).ThenBy(r => r.AperturePx).First();
        }
        var comp = rows.Where(r => r.CompMedianLinResid is { } v && double.IsFinite(v) && r.FramesUsed > 0).ToList();
        if (comp.Count == 0) return null;
        int maxFrames = comp.Max(r => r.FramesUsed);
        return comp.Where(r => r.FramesUsed >= 0.9 * maxFrames)
                   .OrderBy(r => Math.Round(r.CompMedianLinResid!.Value, 4)).ThenBy(r => r.AperturePx).First();
    }

    public static SweepRow BuildRow(PhotometryService.ApertureSizing sizing, PhotometryService.PhotometryResult r)
    {
        var used = r.Points.Where(p => !p.Rejected).OrderBy(p => p.Jd).ToList();
        var target = Stats(used.Select(p => p.Jd).ToList(), used.Select(p => p.TargetMag).ToList());

        var perComp = CompDifferentials(r, used.Select(p => p.Jd).ToList());
        double? medDrift = perComp.Count > 0 ? Median(perComp.Select(c => Math.Abs(c.Stats.DriftMag)).ToList()) : null;
        double? medRes   = perComp.Count > 0 ? Median(perComp.Select(c => c.Stats.LinResidMag).ToList()) : null;
        double? maxDrift = perComp.Count > 0 ? perComp.Max(c => Math.Abs(c.Stats.DriftMag)) : null;

        return new SweepRow(
            sizing.Manual ? $"{sizing.Multiplier.ToString("0.0#", CultureInfo.InvariantCulture)}x" : "Auto",
            sizing.Manual ? sizing.Multiplier : PhotometryService.DefaultApertureMultiplier, !sizing.Manual,
            r.ApertureRadiusPx, r.AnnulusInnerPx, r.AnnulusOuterPx,
            used.Count, r.Points.Count, target, medDrift, medRes, maxDrift, perComp.Count, perComp,
            used.Count > 0 ? Median(used.Select(p => p.TargetMag).ToList()) : null);
    }

    /// <summary>Each comp measured against the sum of the OTHER comps (leave-one-out), on the
    /// frames the target was accepted in. Only comps present in at least 80% of those frames are
    /// used, and only frames where all of them were measured, so the ensemble's membership never
    /// changes mid-run (which would itself create jumps).</summary>
    private static List<CompStats> CompDifferentials(PhotometryService.PhotometryResult r, List<double> acceptedJd)
    {
        var result = new List<CompStats>();
        if (r.PerCompSeries is null || r.PerCompSeries.Count < 2 || acceptedJd.Count < 5) return result;
        static long Key(double jd) => (long)Math.Round(jd * 1e7);
        var accepted = acceptedJd.Select(Key).ToHashSet();

        var flux = new Dictionary<string, Dictionary<long, double>>();
        foreach (var (label, series) in r.PerCompSeries)
        {
            var m = new Dictionary<long, double>();
            foreach (var p in series)
                if (p.Flux > 0 && accepted.Contains(Key(p.Jd))) m[Key(p.Jd)] = p.Flux;
            flux[label] = m;
        }
        var keep = flux.Where(kv => kv.Value.Count >= 0.8 * accepted.Count).Select(kv => kv.Key).ToList();
        if (keep.Count < 2) return result;
        var frames = accepted.Where(k => keep.All(c => flux[c].ContainsKey(k))).OrderBy(k => k).ToList();
        if (frames.Count < 5) return result;

        foreach (var c in keep)
        {
            var jd = new List<double>(); var mag = new List<double>();
            foreach (var k in frames)
            {
                double others = keep.Where(o => o != c).Sum(o => flux[o][k]);
                if (others <= 0) continue;
                jd.Add(k / 1e7);
                mag.Add(-2.5 * Math.Log10(flux[c][k] / others));
            }
            var st = Stats(jd, mag);
            if (st is not null) result.Add(new CompStats(c, st));
        }
        return result;
    }

    /// <summary>CSV of the sweep: one summary line per sizing, then per-comp detail.</summary>
    public static string ToCsv(IReadOnlyList<SweepRow> rows, string targetName, string filter)
    {
        var inv = CultureInfo.InvariantCulture;
        string F(double? v, string fmt = "F4") => v.HasValue && double.IsFinite(v.Value) ? v.Value.ToString(fmt, inv) : "";
        var sb = new StringBuilder();
        sb.AppendLine($"# VariLab Aperture Sweep  target={targetName}  filter={filter}  generated={DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine("# drift = linear trend over the run (mag); linres = RMS about that trend; p2p = point-to-point scatter.");
        sb.AppendLine("# Comps = each comparison star vs the sum of the other comps (leave-one-out).");
        sb.AppendLine($"# target_median_mag = the target's median magnitude at that size; level_vs_1.0x = difference from the 1.0 x FWHM aperture's. " +
                      $"Sizes more than {LevelGuardMag.ToString("0.00", inv)} mag off (level_guard = excluded) are not chosen automatically: that much change means a neighbor's light.");
        var refMag = GuardReferenceMag(rows);
        sb.AppendLine("sizing,aperture_px,annulus_inner_px,annulus_outer_px,frames_used,frames_total,target_drift,target_linres,target_p2p,comps_used,comps_median_abs_drift,comps_median_linres,comps_max_abs_drift,target_median_mag,level_vs_1.0x,level_guard");
        foreach (var r in rows)
            sb.AppendLine(string.Join(",", r.Sizing, F(r.AperturePx, "F2"), F(r.AnnulusInnerPx, "F2"), F(r.AnnulusOuterPx, "F2"),
                r.FramesUsed, r.FramesTotal, F(r.Target?.DriftMag), F(r.Target?.LinResidMag), F(r.Target?.PointToPointMag),
                r.CompsUsed, F(r.CompMedianAbsDrift), F(r.CompMedianLinResid), F(r.CompMaxAbsDrift),
                F(r.TargetMedianMag, "F3"), F(r.TargetMedianMag - refMag, "+0.000;-0.000"),
                FailsLevelGuard(r, refMag) ? "excluded" : "ok"));
        sb.AppendLine();
        sb.AppendLine("sizing,comp,drift,linres,p2p");
        foreach (var r in rows)
            foreach (var c in r.PerComp)
                sb.AppendLine(string.Join(",", r.Sizing, c.Label.Replace(",", ";"), F(c.Stats.DriftMag), F(c.Stats.LinResidMag), F(c.Stats.PointToPointMag)));
        return sb.ToString();
    }

    private static double Median(List<double> v)
    {
        if (v.Count == 0) return double.NaN;
        var s = v.OrderBy(x => x).ToList();
        int m = s.Count / 2;
        return s.Count % 2 == 0 ? (s[m - 1] + s[m]) / 2.0 : s[m];
    }
}
