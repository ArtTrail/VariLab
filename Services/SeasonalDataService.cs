using System;
using System.Collections.Generic;
using System.Linq;

namespace VariLab.Services;

/// <summary>
/// Issue #70 — multi-season light curves built from many nights'/filters' exports.
///  • Segments: each loaded file is a segment, further split wherever the data have a gap longer
///    than <see cref="SegmentGapDays"/> (so a file holding several nights becomes several segments).
///  • Zero-point alignment: a small per-night offset (calibration, comps, transparency) adds scatter
///    and can hide or bias a period. Given a trial period, fit the Fourier light-curve model jointly
///    with one constant offset per segment (the largest segment is the reference, offset 0), then
///    subtract the offsets. Segments too small to constrain an offset are left unchanged.
///  • Alias awareness: the spectral window of the sampling shows which sampling frequencies
///    (1 sidereal day, 1 synodic month, 1 year) produce strong aliases, and the periodogram is checked
///    for peaks at f0 ± those frequencies that are nearly as strong as the adopted one.
/// </summary>
public static class SeasonalDataService
{
    public const double SegmentGapDays = 0.5;

    public sealed record Segment(int Id, string Label, int N, double StartJd, double EndJd);

    public sealed record AlignmentResult(
        double[] AlignedMag, IReadOnlyList<(Segment Seg, double Offset, bool Fitted)> Offsets,
        double RmsBefore, double RmsAfter, int SegmentsFitted, int SegmentsSkipped);

    public sealed record AliasCandidate(double PeriodD, double FreqCd, string Relation, double PowerRatio);

    public sealed record AliasReport(
        IReadOnlyList<(string Name, double FreqCd, double WindowAmp)> Window,
        IReadOnlyList<AliasCandidate> Candidates, string Summary);

    /// <summary>Splits points into segments: by source index, then by time gaps within each.</summary>
    public static int[] BuildSegments(double[] jd, int[] sourceIndex, IReadOnlyList<string> sourceNames, out List<Segment> segments)
    {
        int n = jd.Length;
        var seg = new int[n];
        segments = new List<Segment>();
        var order = Enumerable.Range(0, n).OrderBy(i => sourceIndex[i]).ThenBy(i => jd[i]).ToArray();
        int cur = -1, lastSrc = int.MinValue; double lastJd = double.NaN;
        var members = new List<List<int>>();
        foreach (int i in order)
        {
            if (sourceIndex[i] != lastSrc || jd[i] - lastJd > SegmentGapDays)
            {
                cur++; members.Add(new List<int>());
            }
            seg[i] = cur; members[cur].Add(i);
            lastSrc = sourceIndex[i]; lastJd = jd[i];
        }
        for (int s = 0; s < members.Count; s++)
        {
            var mm = members[s];
            int src = sourceIndex[mm[0]];
            string name = src >= 0 && src < sourceNames.Count ? sourceNames[src] : $"segment {s + 1}";
            segments.Add(new Segment(s, name, mm.Count, mm.Min(i => jd[i]), mm.Max(i => jd[i])));
        }
        return seg;
    }

    /// <summary>Joint fit of an <paramref name="nharm"/>-harmonic Fourier model at
    /// <paramref name="periodD"/> plus one offset per segment; returns the aligned magnitudes.</summary>
    public static AlignmentResult AlignZeroPoints(double[] jd, double[] mag, double[] err, int[] seg,
        IReadOnlyList<Segment> segments, double periodD, int nharm = 6, int minPoints = 5)
    {
        int n = jd.Length;
        var good = err.Where(e => double.IsFinite(e) && e > 0).ToArray();
        double med = good.Length > 0 ? NumericsShared.Median(good) : 0.01;
        var w = err.Select(e => { double ee = double.IsFinite(e) && e > 0 ? Math.Max(e, med) : med; return 1 / (ee * ee); }).ToArray();
        double t0 = jd.Min();
        var t = jd.Select(j => j - t0).ToArray();
        double f = 1.0 / periodD;

        // which segments get a fitted offset: enough points AND some pulsation-phase coverage
        var fit = new bool[segments.Count];
        foreach (var s in segments)
        {
            var idx = Enumerable.Range(0, n).Where(i => seg[i] == s.Id).ToArray();
            int cov = idx.Select(i => { double p = t[i] * f; p -= Math.Floor(p); return (int)(p * 10); }).Distinct().Count();
            fit[s.Id] = idx.Length >= minPoints && cov >= 2;
        }
        int reference = segments.Where(s => fit[s.Id]).OrderByDescending(s => s.N).Select(s => s.Id).DefaultIfEmpty(-1).First();
        var offCols = segments.Where(s => fit[s.Id] && s.Id != reference).Select(s => s.Id).ToList();
        var col = new Dictionary<int, int>();
        for (int k = 0; k < offCols.Count; k++) col[offCols[k]] = k;

        int p = 1 + 2 * nharm + offCols.Count;
        if (reference < 0 || n <= p + 3)
            return new AlignmentResult((double[])mag.Clone(), segments.Select(s => (s, 0.0, false)).ToList(),
                Rms(mag), Rms(mag), 0, segments.Count);

        var ata = new double[p][]; for (int r = 0; r < p; r++) ata[r] = new double[p];
        var aty = new double[p]; var row = new double[p];
        for (int i = 0; i < n; i++)
        {
            Array.Clear(row);
            row[0] = 1;
            for (int k = 1; k <= nharm; k++) { double ph = 2 * Math.PI * k * f * t[i]; row[2 * k - 1] = Math.Cos(ph); row[2 * k] = Math.Sin(ph); }
            if (col.TryGetValue(seg[i], out int c)) row[1 + 2 * nharm + c] = 1;
            for (int r = 0; r < p; r++) { aty[r] += w[i] * row[r] * mag[i]; for (int cc = r; cc < p; cc++) ata[r][cc] += w[i] * row[r] * row[cc]; }
        }
        for (int r = 0; r < p; r++) for (int cc = 0; cc < r; cc++) ata[r][cc] = ata[cc][r];
        double[] coef;
        try { coef = NumericsShared.SolveSpd(ata, aty); }
        catch { return new AlignmentResult((double[])mag.Clone(), segments.Select(s => (s, 0.0, false)).ToList(), Rms(mag), Rms(mag), 0, segments.Count); }

        var offsets = segments.Select(s => (s, col.TryGetValue(s.Id, out int c) ? coef[1 + 2 * nharm + c] : 0.0, fit[s.Id])).ToList();
        var aligned = new double[n];
        for (int i = 0; i < n; i++) aligned[i] = mag[i] - (col.TryGetValue(seg[i], out int c) ? coef[1 + 2 * nharm + c] : 0.0);

        // scatter about the Fourier model before vs after (model refit on each)
        double before = ModelRms(t, mag, w, f, nharm), after = ModelRms(t, aligned, w, f, nharm);
        return new AlignmentResult(aligned, offsets, before, after, offCols.Count + 1, segments.Count - offCols.Count - 1);
    }

    private static double ModelRms(double[] t, double[] y, double[] w, double f, int nharm)
    {
        var h = Enumerable.Range(1, nharm).Select(k => k * f).ToList();
        var r = MultiFrequencyService.Residuals(t, y, h, MultiFrequencyService.LinearFit(t, y, w, h));
        return Math.Sqrt(r.Select(v => v * v).Average());
    }

    private static double Rms(double[] v) { double m = v.Average(); return Math.Sqrt(v.Select(x => (x - m) * (x - m)).Average()); }

    /// <summary>Spectral-window amplitudes at the classic sampling frequencies, and alias candidates:
    /// periodogram peaks at f0 ± k·f_w (k = 1, 2) whose power is at least
    /// <paramref name="ratioThreshold"/> of the adopted peak.</summary>
    public static AliasReport CheckAliases(double[] jd, double[] periodogramFreqs, double[] power, double adoptedPeriodD,
                                           double ratioThreshold = 0.7)
    {
        var win = new List<(string, double, double)>();
        var named = new (string Name, double F)[]
        {
            ("1 sidereal day", 1.0027379), ("1 synodic month", 1.0 / 29.530589), ("1 year", 1.0 / 365.25),
        };
        double T = jd.Max() - jd.Min();
        foreach (var (name, fw) in named)
        {
            if (1.0 / fw > 1.5 * T) continue;      // that cycle isn't sampled at all
            double sc = 0, ss = 0;
            foreach (var j in jd) { double ph = 2 * Math.PI * fw * j; sc += Math.Cos(ph); ss += Math.Sin(ph); }
            win.Add((name, fw, Math.Sqrt(sc * sc + ss * ss) / jd.Length));
        }

        var cands = new List<AliasCandidate>();
        if (periodogramFreqs.Length > 2 && adoptedPeriodD > 0)
        {
            double f0 = 1.0 / adoptedPeriodD;
            double pk = PowerNear(periodogramFreqs, power, f0, 1.0 / T);
            foreach (var (name, fw, wa) in win)
            {
                if (wa < 0.2) continue;          // weak window peak → weak aliases
                foreach (int k in new[] { 1, 2 })
                    foreach (int sgn in new[] { -1, 1 })
                    {
                        double fa = f0 + sgn * k * fw;
                        if (fa <= 0) { fa = -fa; }
                        if (fa < periodogramFreqs[0] || fa > periodogramFreqs[^1]) continue;
                        double pa = PowerNear(periodogramFreqs, power, fa, 1.0 / T);
                        if (pk > 0 && pa / pk >= ratioThreshold)
                            cands.Add(new AliasCandidate(1 / fa, fa, $"f0 {(sgn > 0 ? "+" : "−")} {(k > 1 ? k + "×" : "")}({name})", pa / pk));
                    }
            }
        }
        cands = cands.GroupBy(c => Math.Round(c.FreqCd, 5)).Select(g => g.First()).OrderByDescending(c => c.PowerRatio).ToList();
        string summary = cands.Count == 0
            ? "No strong sampling aliases of the adopted period."
            : "Possible sampling alias(es): " + string.Join("; ", cands.Take(4).Select(c =>
                $"P = {c.PeriodD:0.######} d ({c.Relation}, {c.PowerRatio * 100:0}% of the adopted peak)")) +
              ". An alias this strong can be the true period; extra data at other times of night/season resolves it.";
        return new AliasReport(win, cands, summary);
    }

    private static double PowerNear(double[] freqs, double[] power, double f, double res)
    {
        double best = 0;
        int lo = LowerBound(freqs, f - res / 2), hi = LowerBound(freqs, f + res / 2);
        for (int i = Math.Max(0, lo - 1); i <= Math.Min(freqs.Length - 1, hi); i++) if (power[i] > best) best = power[i];
        return best;
    }

    private static int LowerBound(double[] a, double x)
    {
        int lo = 0, hi = a.Length;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (a[mid] < x) lo = mid + 1; else hi = mid; }
        return lo;
    }
}
