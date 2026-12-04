using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace VariLab.Services;

/// <summary>
/// Issue #67 — multiperiodic analysis by iterative prewhitening (the Period04 approach, in native C#).
/// Order of work, as in standard RR Lyrae / pulsator practice:
///  1. the main frequency f1 (the Period Analysis result when given, else the strongest peak);
///  2. f1's harmonic series k·f1, as many as are significant (nested F-test, p &lt; 0.001) — INCLUDING
///     harmonics above the search range, whose 1-day aliases otherwise land inside it and are
///     mistaken for new frequencies (e.g. 3f1 − 1 c/d);
///  3. significant slow brightness changes (periods ≥ 4 d: night-to-night zero-point drifts or
///     mean-brightness modulation), whose 1-day aliases otherwise fall beside every real peak;
///  4. then iterative prewhitening of the residuals for further independent frequencies: find the
///     strongest peak, refit all terms simultaneously (amplitudes/phases linear), subtract, repeat
///     until the next peak is no longer significant.
///
/// Significance of each new peak uses BOTH criteria, so neither alone admits a spurious frequency:
///  • the analytic false-alarm probability of a single-sinusoid peak (F-test, (2, n−3) dof) with the
///    bandwidth / independent-frequency penalty N_eff ≈ T·Δf — the same test Phase 1 uses for the
///    main period (Schwarzenberg-Czerny 1996; VanderPlas 2018), and
///  • the amplitude signal-to-noise ratio S/N ≥ 4 (Breger et al. 1993), with noise = mean amplitude
///    of the residual spectrum in a window around the peak after prewhitening it.
/// Combination frequencies (n·fi, fi ± fj) and harmonics are labeled using the frequency
/// resolution 1.5/T (Loumos &amp; Deeming 1978).
///
/// Also used by Blazhko detection (#66), which prewhitens the main pulsation and its harmonics and
/// inspects the residual spectrum for side peaks.
/// </summary>
public static class MultiFrequencyService
{
    /// <summary>How a slow term is described: its period, or — when the period is longer than the
    /// data span, which no data set can measure — as a trend over the whole span.</summary>
    public static string SlowTermText(double f, double baseline) =>
        1.0 / f > baseline ? $"a trend over the whole {baseline:0.#}-d data span" : $"P = {1.0 / f:0.#} d";

    /// <summary>Cores used by the amplitude spectra (Find Frequencies, Check Blazhko): Settings →
    /// Max Parallel Workers, set by the Period Analysis tab before each run. 0 = all cores.</summary>
    public static int MaxParallel { get; set; }

    /// <summary>A further frequency within this distance of f1 or a harmonic is labeled a side peak.</summary>
    public const double SidePeakMaxOffset = 0.25;   // c/d

    public sealed record Options(
        double FreqMin,                 // c/d
        double FreqMax,                 // c/d
        int    Oversample      = 10,
        int    MaxFrequencies  = 12,
        double FapThreshold    = 0.01,
        double MinSnr          = 4.0,
        double NoiseWindow     = 1.0,   // c/d, full width of the window used for S/N noise
        int    MaxGridPoints   = 300_000,
        double PrimaryFreq     = 0);    // c/d; the Period Analysis result's 1/P (0 = strongest peak)

    /// <summary>One detected frequency. Amplitude is the semi-amplitude of the sinusoid (mag);
    /// phase φ is for m(t) = … + A·sin(2π(f·(t − T0) + φ)), T0 = the analysis reference epoch.</summary>
    public sealed record Frequency(
        int Index, double FreqCd, double PeriodD, double Amplitude, double Phase,
        double FreqErr, double AmplitudeErr, double Snr, double Fap, string Label);

    public sealed record Result(
        IReadOnlyList<Frequency> Frequencies,
        double T0, double Baseline, int NPoints,
        double ResidualRms, double ZeroPoint,
        double[] SpectrumFreqs, double[] OriginalAmplitude, double[] ResidualAmplitude,
        string StopReason,
        double[] Jd, double[] Mag, double[] Residuals,
        int SearchedCount = 0, int HarmonicCount = 0, int SlowCount = 0,
        IReadOnlyList<string>? Notes = null);

    // ─────────────────────────────────────────────────────────────────────────────────
    // Amplitude spectrum (weighted single-sinusoid least squares with a floating mean)
    // ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>Weighted amplitude spectrum: at each frequency, fit y = c + a·cos + b·sin by WLS
    /// and return sqrt(a²+b²). Also returns, per frequency, the fractional reduction of the weighted
    /// RSS ((rss0 − rss)/rss0), used for the F-test. Parallelized over frequency.</summary>
    public static (double[] Amp, double[] Reduction) AmplitudeSpectrum(
        double[] t, double[] y, double[] w, double[] freqs, CancellationToken ct = default)
    {
        int n = t.Length, nf = freqs.Length;
        var amp = new double[nf];
        var red = new double[nf];
        double sw = 0, swy = 0, swyy = 0;
        for (int i = 0; i < n; i++) { sw += w[i]; swy += w[i] * y[i]; swyy += w[i] * y[i] * y[i]; }
        double rss0 = swyy - swy * swy / sw;

        Parallel.For(0, nf, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = MaxParallel > 0 ? MaxParallel : -1 }, k =>
        {
            double f = freqs[k];
            double sc = 0, ss = 0, scc = 0, sss = 0, scs = 0, syc = 0, sys = 0;
            for (int i = 0; i < n; i++)
            {
                double ph = 2.0 * Math.PI * f * t[i];
                double c = Math.Cos(ph), s = Math.Sin(ph), wi = w[i], wy = wi * y[i];
                sc += wi * c; ss += wi * s;
                scc += wi * c * c; sss += wi * s * s; scs += wi * c * s;
                syc += wy * c; sys += wy * s;
            }
            // normal equations for [c0, a, b]
            var m = new[] { new[] { sw, sc, ss }, new[] { sc, scc, scs }, new[] { ss, scs, sss } };
            var rhs = new[] { swy, syc, sys };
            var x = Solve3(m, rhs);
            if (x is null) { amp[k] = 0; red[k] = 0; return; }
            amp[k] = Math.Sqrt(x[1] * x[1] + x[2] * x[2]);
            // weighted RSS = Σw y² − xᵀ·rhs (normal-equation identity)
            double rss = swyy - (x[0] * rhs[0] + x[1] * rhs[1] + x[2] * rhs[2]);
            red[k] = rss0 > 0 ? Math.Max(0, (rss0 - rss) / rss0) : 0;
        });
        return (amp, red);
    }

    /// <summary>Uniform frequency grid [fmin, fmax] with step 1/(T·oversample), capped in size.</summary>
    public static double[] Grid(double fmin, double fmax, double baseline, int oversample, int maxPoints)
    {
        fmin = Math.Max(fmin, 1e-6);
        double df = 1.0 / (baseline * oversample);
        int nf = (int)Math.Ceiling((fmax - fmin) / df) + 1;
        if (nf > maxPoints) { nf = maxPoints; df = (fmax - fmin) / (nf - 1); }
        if (nf < 2) nf = 2;
        var g = new double[nf];
        for (int i = 0; i < nf; i++) g[i] = fmin + i * df;
        return g;
    }

    // ─────────────────────────────────────────────────────────────────────────────────
    // Prewhitening
    // ─────────────────────────────────────────────────────────────────────────────────

    public static Result Analyze(IReadOnlyList<double> jdIn, IReadOnlyList<double> magIn,
                                 IReadOnlyList<double> errIn, Options opt,
                                 IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var (t, y, w, jd, mag) = Prepare(jdIn, magIn, errIn);
        int n = t.Length;
        double T = t[^1] - t[0];
        if (T <= 0) throw new InvalidOperationException("Baseline is zero.");
        double fmax = opt.FreqMax;
        double fmin = Math.Max(opt.FreqMin, 0.5 / T);    // below ~1/(2T) a sinusoid is unconstrained
        if (fmax <= fmin) throw new InvalidOperationException("Frequency range is empty for this baseline.");
        var freqs = Grid(fmin, fmax, T, opt.Oversample, opt.MaxGridPoints);
        double df = freqs[1] - freqs[0];
        double nEff = Math.Max(1.0, T * (fmax - fmin));
        double res = 1.0 / T;
        var notes = new List<string>();
        var (origAmp, origRed) = AmplitudeSpectrum(t, y, w, freqs, ct);

        // ── 1. main frequency f1 ──
        progress?.Report("Fitting the main frequency and its harmonics…");
        int k1 = 0;
        if (opt.PrimaryFreq > fmin && opt.PrimaryFreq < fmax)
        {
            for (int k = 1; k < freqs.Length; k++) if (Math.Abs(freqs[k] - opt.PrimaryFreq) < Math.Abs(freqs[k1] - opt.PrimaryFreq)) k1 = k;
        }
        else for (int k = 1; k < origAmp.Length; k++) if (origAmp[k] > origAmp[k1]) k1 = k;
        double fap1 = Fap(origRed[k1], n, nEff);
        double f1 = RefineFrequency(t, y, w, opt.PrimaryFreq > fmin && opt.PrimaryFreq < fmax ? opt.PrimaryFreq : freqs[k1], df);
        {
            var c1 = LinearFit(t, y, w, [f1]);
            var r1 = Residuals(t, y, [f1], c1);
            double a1 = Math.Sqrt(c1[1] * c1[1] + c1[2] * c1[2]);
            double nz = WindowNoise(t, r1, w, f1, opt.NoiseWindow, T, ct);
            double snr1 = nz > 0 ? a1 / nz : double.PositiveInfinity;
            if (fap1 > opt.FapThreshold || snr1 < opt.MinSnr)
            {
                var (ra, _) = AmplitudeSpectrum(t, y, w, freqs, ct);
                return new Result([], jd[0], T, n, Math.Sqrt(y.Select(v => (v - Wmean(y, w)) * (v - Wmean(y, w))).Average()), Wmean(y, w),
                    freqs, origAmp, ra, $"no significant frequency (strongest peak {freqs[k1]:F5} c/d: FAP {Fmt(fap1)}, S/N {snr1:F1})",
                    jd, mag, y.Select(v => v - Wmean(y, w)).ToArray(), 0, 0, 0, notes);
            }
        }

        // ── 2. harmonics of f1 (all significant ones, also above the search range) ──
        int hMax = Math.Max(1, Math.Min(15, (n - 10) / 4));
        hMax = Math.Max(1, Math.Min(hMax, (int)Math.Floor(50.0 / f1)));
        f1 = BlazhkoService.RefineHarmonicF0(t, y, w, f1, Math.Min(6, hMax), T);
        int H = BlazhkoService.SelectHarmonics(t, y, w, f1, hMax);
        f1 = BlazhkoService.RefineHarmonicF0(t, y, w, f1, H, T);
        var harm = Enumerable.Range(1, H).Select(k => k * f1).ToList();
        if (H > 1)
            notes.Add($"f1 is fitted together with its {H - 1} significant harmonics (2f1–{H}f1; each added while significant, nested F-test p < 0.001) before other frequencies are searched" +
                      (H * f1 > fmax ? $". Harmonics above the search range (> {fmax:0.##} c/d) are included, because leaving them out lets their 1-day aliases appear inside the range as false frequencies." : "."));

        // ── 3. everything else by prewhitening, strongest peak first, over [0.5/T, fmax]. Peaks
        //       below the search range (periods ≥ 4 d and longer than the range) are slow brightness
        //       changes (zero-point drifts, mean-brightness modulation): fitted, listed, but not
        //       counted toward Max frequencies. ──
        var extra = new List<double>();     // further frequencies inside the search range
        var low = new List<double>();       // slow changes below it
        var fapExtra = new List<double>();
        double fLowMin = 0.5 / T, fLowMax = Math.Min(0.25, fmin);
        bool doLow = fLowMax > fLowMin * 1.5;
        var lowGrid = doLow ? Grid(fLowMin, fLowMax, T, opt.Oversample, 20000) : [];
        int nLow = lowGrid.Length;
        var fullGrid = doLow ? lowGrid.Concat(freqs).ToArray() : freqs;
        double nEffFull = Math.Max(1.0, T * (fmax - (doLow ? fLowMin : fmin)));
        string stop = "";
        var edgeRejected = new List<double>();   // slow-range candidates that refined onto the 0.25 c/d edge
        int edgeSkips = 0;
        int maxExtra = Math.Max(0, opt.MaxFrequencies - 1);
        var resid = Residuals(t, y, harm, LinearFit(t, y, w, harm));
        for (int iter = 0; iter < maxExtra + 8; iter++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"Prewhitening: searching for frequency {extra.Count + 2}…");
            var (amp, red) = AmplitudeSpectrum(t, resid, w, fullGrid, ct);
            var taken = harm.Concat(extra).Concat(low).Concat(edgeRejected).ToList();
            int kBest = -1; double best = -1;
            for (int k = 0; k < amp.Length; k++)
            {
                if (amp[k] <= best) continue;
                // Slow-change range: only a true local maximum counts. Its end points (and a rise
                // into the edge at 0.25 c/d, beyond which the range isn't searched) are not peaks —
                // they are the tail of power outside the range and would be fitted as a spurious
                // "slow change" exactly at the edge.
                if (k < nLow && (k == 0 || k == nLow - 1 || amp[k] < amp[k - 1] || amp[k] < amp[k + 1])) continue;
                bool near = false;
                foreach (var f0 in taken) if (Math.Abs(fullGrid[k] - f0) < res) { near = true; break; }
                if (!near) { best = amp[k]; kBest = k; }
            }
            if (kBest < 0) { stop = "no further peak in range"; break; }
            bool isLow = fullGrid[kBest] < fmin;
            double fap = Fap(red[kBest], n, nEffFull);
            double step = isLow ? (fullGrid[1] - fullGrid[0]) : df;
            double fNew = RefineFrequency(t, resid, w, fullGrid[kBest], step);
            // A slow-change peak that refines onto (or past) the top edge of the slow range is the
            // tail of power above 0.25 c/d, outside the searched range — not a slow change. Skip it.
            if (isLow && fNew >= fLowMax - res)
            {
                edgeRejected.Add(fullGrid[kBest]);
                if (++edgeSkips > 20) { stop = "no further peak in range"; break; }
                iter--;
                continue;
            }
            var trial = harm.Concat(extra).Concat(low).Append(fNew).ToList();
            var cT = LinearFit(t, y, w, trial);
            var trialResid = Residuals(t, y, trial, cT);
            double a = Math.Sqrt(cT[^2] * cT[^2] + cT[^1] * cT[^1]);
            double snr;
            if (isLow) snr = double.PositiveInfinity;   // S/N window is undefined at ~0 c/d; FAP decides
            else { double noise = WindowNoise(t, trialResid, w, fNew, opt.NoiseWindow, T, ct); snr = noise > 0 ? a / noise : double.PositiveInfinity; }
            if (fap > opt.FapThreshold || snr < opt.MinSnr)
            {
                stop = $"next peak at {fullGrid[kBest]:F5} c/d not significant (FAP {Fmt(fap)}, S/N {(double.IsInfinity(snr) ? "n/a" : snr.ToString("F1"))}; need FAP ≤ {Fmt(opt.FapThreshold)} and S/N ≥ {opt.MinSnr:0.#})";
                break;
            }
            if (isLow) { if (low.Count >= 8) { stop = "8 slow changes fitted"; break; } low.Add(fNew); }
            else { extra.Add(fNew); fapExtra.Add(fap); }
            // improve all: refine f1 (harmonics locked) and every further frequency against the others
            (f1, extra, low) = ImproveAll(t, y, w, f1, H, extra, low, T, df);
            harm = Enumerable.Range(1, H).Select(k => k * f1).ToList();
            var allNow = harm.Concat(extra).Concat(low).ToList();
            resid = Residuals(t, y, allNow, LinearFit(t, y, w, allNow));
            if (extra.Count >= maxExtra && !isLow) { stop = $"reached the maximum of {opt.MaxFrequencies} frequencies"; break; }
        }
        if (maxExtra == 0 && stop == "") stop = "maximum of 1 frequency";
        if (stop == "") stop = "no further significant peak";
        if (low.Count > 0)
            notes.Add($"Fitted {low.Count} significant slow brightness change(s) ({string.Join(", ", low.Select(f => SlowTermText(f, T)))}): " +
                      "night-to-night zero-point drifts or mean-brightness modulation. Leaving them in would put their 1-day aliases beside every real peak. " +
                      "If they are large, try Align nights.");

        // ── final simultaneous fit: f1, its harmonics, further frequencies, slow terms ──
        var all = harm.Concat(extra).Concat(low).ToList();
        var coef = LinearFit(t, y, w, all);
        resid = Residuals(t, y, all, coef);
        double sigRes = Math.Sqrt(resid.Select(v => v * v).Average());

        // labels: f1 and further frequencies, named by their table row (f1 = row 1, further ones
        // follow the H harmonic rows); daily aliases are also checked against every harmonic of f1
        var searched = new List<double> { f1 }; searched.AddRange(extra);
        var names = new List<string> { "f1" }; names.AddRange(extra.Select((_, i) => $"f{H + 1 + i}"));
        var labelsSearched = LabelCombinations(searched, 1.5 / T, names);
        const double sd = 1.0027379;
        for (int i = 1; i < searched.Count; i++)
        {
            if (labelsSearched[i] != "independent") continue;
            for (int k = 2; k <= H + 6 && labelsSearched[i] == "independent"; k++)
                for (int m = 1; m <= 3 && labelsSearched[i] == "independent"; m++)
                {
                    double d = searched[i] - k * f1;
                    if (Math.Abs(Math.Abs(d) - m * sd) < 1.5 / T)
                        labelsSearched[i] = $"{k}f1{(d > 0 ? "+" : "−")}{m} c/d: daily alias of a harmonic";
                }
        }
        // A peak close beside f1 or one of its harmonics (within 0.25 c/d, i.e. a modulation period
        // of 4 d or longer — the range the Blazhko check searches) is a side peak: the signature of
        // amplitude/phase modulation (Blazhko), not an independent pulsation mode.
        for (int i = 1; i < searched.Count; i++)
        {
            if (labelsSearched[i] != "independent") continue;
            int kBest = 0; double dBest = double.MaxValue;
            for (int k = 1; k <= H; k++)
            {
                double d = searched[i] - k * f1;
                if (Math.Abs(d) < Math.Abs(dBest)) { dBest = d; kBest = k; }
            }
            if (kBest > 0 && Math.Abs(dBest) <= SidePeakMaxOffset && Math.Abs(dBest) >= 1.5 / T)
                labelsSearched[i] = $"side peak of {(kBest == 1 ? "f1" : $"{kBest}f1")} ({(dBest > 0 ? "+" : "−")}{Math.Abs(dBest):0.0000} c/d = {1 / Math.Abs(dBest):0.#} d): possible Blazhko or other modulation";
        }
        labelsSearched[0] = "main frequency";

        var list = new List<Frequency>();
        var noiseCache = new Dictionary<int, double>();
        for (int i = 0; i < all.Count; i++)
        {
            double aC = coef[2 * i + 1], bC = coef[2 * i + 2];
            double A = Math.Sqrt(aC * aC + bC * bC);
            double phase = Math.Atan2(aC, bC) / (2 * Math.PI);
            phase -= Math.Floor(phase);
            double sa = Math.Sqrt(2.0 / n) * sigRes;
            double sf1 = Math.Sqrt(6.0 / n) * sigRes / (Math.PI * T * Math.Max(1e-9, Math.Sqrt(coef[1] * coef[1] + coef[2] * coef[2])));
            double sf = A > 0 ? Math.Sqrt(6.0 / n) * sigRes / (Math.PI * T * A) : double.NaN;
            double snr = double.NaN;
            if (i < H + extra.Count) { double nz = WindowNoise(t, resid, w, all[i], opt.NoiseWindow, T, ct); snr = nz > 0 ? A / nz : double.PositiveInfinity; }
            string label; double fap = double.NaN;
            if (i < H) { label = i == 0 ? labelsSearched[0] : $"{i + 1}f1 (harmonic)"; if (i == 0) fap = fap1; else sf = (i + 1) * sf1; }
            else if (i < H + extra.Count) { label = labelsSearched[i - H + 1]; fap = fapExtra[i - H]; }
            else label = $"slow change ({SlowTermText(all[i], T)}): zero-point drift or mean-brightness modulation";
            list.Add(new Frequency(i + 1, all[i], 1.0 / all[i], A, phase, sf, sa, snr, fap, label));
        }

        var (residAmp, _) = AmplitudeSpectrum(t, resid, w, freqs, ct);
        return new Result(list, jd[0], T, n, sigRes, coef[0], freqs, origAmp, residAmp, stop, jd, mag, resid,
                          1 + extra.Count, H - 1, low.Count, notes);
    }

    private static double Fap(double reduction, int n, double nEff)
    {
        double F = reduction < 1 ? (reduction / 2.0) / ((1 - reduction) / Math.Max(1, n - 3)) : double.PositiveInfinity;
        double p = NumericsShared.FSurvival(F, 2, Math.Max(1, n - 3));
        return p <= 0 ? 0 : p >= 1 ? 1 : 1.0 - Math.Exp(nEff * Math.Log(1.0 - p));
    }

    /// <summary>"Improve all" (as in Period04): alternately refine f1 with its harmonics locked and
    /// each further / slow frequency, each against the data minus the other fitted terms.</summary>
    private static (double F1, List<double> Extra, List<double> Low) ImproveAll(double[] t, double[] y, double[] w,
        double f1, int H, List<double> extra, List<double> low, double T, double df)
    {
        extra = extra.ToList(); low = low.ToList();
        for (int pass = 0; pass < 2; pass++)
        {
            var others = extra.Concat(low).ToList();
            var harm = Enumerable.Range(1, H).Select(k => k * f1).ToList();
            var all = harm.Concat(others).ToList();
            var c = LinearFit(t, y, w, all);
            // y minus the other terms → refine f1's harmonic series
            var yH = Subtract(t, y, all, c, from: H, to: all.Count);
            f1 = BlazhkoService.RefineHarmonicF0(t, yH, w, f1, H, T);
            harm = Enumerable.Range(1, H).Select(k => k * f1).ToList();
            for (int j = 0; j < others.Count; j++)
            {
                all = harm.Concat(extra).Concat(low).ToList();
                c = LinearFit(t, y, w, all);
                int idx = H + j;
                var yJ = Subtract(t, y, all, c, except: idx);
                double fRef = RefineFrequency(t, yJ, w, all[idx], j < extra.Count ? df : Math.Min(df, 0.1 / T));
                if (j < extra.Count) extra[j] = fRef; else low[j - extra.Count] = fRef;
            }
        }
        return (f1, extra, low);
    }

    /// <summary>y minus the fitted terms [from, to) (or all terms except one), keeping the mean.</summary>
    private static double[] Subtract(double[] t, double[] y, IReadOnlyList<double> f, double[] c, int from = -1, int to = -1, int except = -1)
    {
        var r = (double[])y.Clone();
        for (int j = 0; j < f.Count; j++)
        {
            bool use = except >= 0 ? j != except : (j >= from && j < to);
            if (!use) continue;
            for (int i = 0; i < t.Length; i++)
            {
                double ph = 2 * Math.PI * f[j] * t[i];
                r[i] -= c[2 * j + 1] * Math.Cos(ph) + c[2 * j + 2] * Math.Sin(ph);
            }
        }
        return r;
    }

    /// <summary>Clean + sort the light curve; returns time relative to the first point (days),
    /// mag, and weights 1/err² with errors floored at the median (same robust weighting as Phase 1).</summary>
    public static (double[] T, double[] Y, double[] W, double[] Jd, double[] Mag) Prepare(
        IReadOnlyList<double> jdIn, IReadOnlyList<double> magIn, IReadOnlyList<double> errIn)
    {
        var idx = Enumerable.Range(0, Math.Min(jdIn.Count, magIn.Count))
            .Where(i => double.IsFinite(jdIn[i]) && double.IsFinite(magIn[i]))
            .OrderBy(i => jdIn[i]).ToArray();
        if (idx.Length < 10) throw new InvalidOperationException($"Too few usable points ({idx.Length}).");
        var errs = idx.Select(i => i < errIn.Count ? errIn[i] : double.NaN).ToArray();
        var good = errs.Where(e => double.IsFinite(e) && e > 0).ToArray();
        double med = good.Length > 0 ? NumericsShared.Median(good) : 0.01;
        var jd = idx.Select(i => jdIn[i]).ToArray();
        var mag = idx.Select(i => magIn[i]).ToArray();
        var t = jd.Select(j => j - jd[0]).ToArray();
        var w = errs.Select(e => { double ee = double.IsFinite(e) && e > 0 ? Math.Max(e, med) : med; return 1.0 / (ee * ee); }).ToArray();
        return (t, mag, w, jd, mag);
    }

    public static double Wmean(double[] y, double[] w)
    {
        double sw = 0, s = 0;
        for (int i = 0; i < y.Length; i++) { sw += w[i]; s += w[i] * y[i]; }
        return s / sw;
    }

    /// <summary>Parabolic refinement of an amplitude-spectrum peak on a fine local grid.</summary>
    public static double RefineFrequency(double[] t, double[] y, double[] w, double f0, double df)
    {
        const int span = 20;
        var fine = Enumerable.Range(-span, 2 * span + 1).Select(i => f0 + i * df / 4.0).Where(f => f > 0).ToArray();
        var (a, _) = AmplitudeSpectrum(t, y, w, fine);
        int k = 0; for (int i = 1; i < a.Length; i++) if (a[i] > a[k]) k = i;
        if (k > 0 && k < a.Length - 1)
        {
            double d = a[k - 1] - 2 * a[k] + a[k + 1];
            double sh = d != 0 ? 0.5 * (a[k - 1] - a[k + 1]) / d : 0;
            return fine[k] + sh * (fine[1] - fine[0]);
        }
        return fine[k];
    }

    /// <summary>Linear WLS of a sum of sinusoids at FIXED frequencies: returns [c0, a1, b1, …].</summary>
    public static double[] LinearFit(double[] t, double[] y, double[] w, IReadOnlyList<double> f)
    {
        int p = 1 + 2 * f.Count, n = t.Length;
        var ata = new double[p][]; for (int r = 0; r < p; r++) ata[r] = new double[p];
        var aty = new double[p];
        var row = new double[p];
        for (int i = 0; i < n; i++)
        {
            row[0] = 1;
            for (int j = 0; j < f.Count; j++)
            {
                double ph = 2 * Math.PI * f[j] * t[i];
                row[2 * j + 1] = Math.Cos(ph); row[2 * j + 2] = Math.Sin(ph);
            }
            double wi = w[i];
            for (int r = 0; r < p; r++)
            {
                aty[r] += wi * row[r] * y[i];
                for (int c = r; c < p; c++) ata[r][c] += wi * row[r] * row[c];
            }
        }
        for (int r = 0; r < p; r++) for (int c = 0; c < r; c++) ata[r][c] = ata[c][r];
        return NumericsShared.SolveSpd(ata, aty);
    }

    public static double[] Residuals(double[] t, double[] y, IReadOnlyList<double> f, double[] coef)
    {
        var r = new double[t.Length];
        for (int i = 0; i < t.Length; i++)
        {
            double v = coef[0];
            for (int j = 0; j < f.Count; j++)
            {
                double ph = 2 * Math.PI * f[j] * t[i];
                v += coef[2 * j + 1] * Math.Cos(ph) + coef[2 * j + 2] * Math.Sin(ph);
            }
            r[i] = y[i] - v;
        }
        return r;
    }

    private static double Wrss(double[] r, double[] w) { double s = 0; for (int i = 0; i < r.Length; i++) s += w[i] * r[i] * r[i]; return s; }

    /// <summary>Simultaneous refinement of all frequencies by damped Gauss-Newton (Levenberg-
    /// Marquardt) on the full nonlinear model; amplitudes/phases re-solved linearly at each step.
    /// Falls back to the starting frequencies if a step does not reduce the residual.</summary>
    public static (double[] F, double[] Coef) NonlinearRefit(double[] t, double[] y, double[] w, IReadOnlyList<double> f0)
    {
        var f = f0.ToArray();
        var coef = LinearFit(t, y, w, f);
        double rss = Wrss(Residuals(t, y, f, coef), w);
        double lambda = 1e-3;
        int n = t.Length, m = f.Length;
        for (int it = 0; it < 30; it++)
        {
            // Jacobian of the model wrt frequencies (coefficients held at current values)
            var r = Residuals(t, y, f, coef);
            var jtj = new double[m][]; for (int a = 0; a < m; a++) jtj[a] = new double[m];
            var jtr = new double[m];
            var jrow = new double[m];
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < m; j++)
                {
                    double ph = 2 * Math.PI * f[j] * t[i];
                    jrow[j] = 2 * Math.PI * t[i] * (-coef[2 * j + 1] * Math.Sin(ph) + coef[2 * j + 2] * Math.Cos(ph));
                }
                for (int a = 0; a < m; a++)
                {
                    jtr[a] += w[i] * jrow[a] * r[i];
                    for (int b = a; b < m; b++) jtj[a][b] += w[i] * jrow[a] * jrow[b];
                }
            }
            for (int a = 0; a < m; a++) for (int b = 0; b < a; b++) jtj[a][b] = jtj[b][a];
            bool improved = false;
            for (int tries = 0; tries < 8; tries++)
            {
                var damped = jtj.Select((rowA, a) => rowA.Select((v, b) => a == b ? v * (1 + lambda) : v).ToArray()).ToArray();
                double[] step;
                try { step = NumericsShared.SolveSpd(damped, jtr); } catch { break; }
                var fTry = f.Select((v, j) => v + step[j]).ToArray();
                if (fTry.Any(v => !(v > 0) || !double.IsFinite(v))) { lambda *= 10; continue; }
                var cTry = LinearFit(t, y, w, fTry);
                double rssTry = Wrss(Residuals(t, y, fTry, cTry), w);
                if (rssTry < rss)
                {
                    double rel = (rss - rssTry) / rss;
                    f = fTry; coef = cTry; rss = rssTry; lambda = Math.Max(lambda / 10, 1e-9);
                    improved = true;
                    if (rel < 1e-10) it = 1000;   // converged
                    break;
                }
                lambda *= 10;
            }
            if (!improved) break;
        }
        return (f, coef);
    }

    /// <summary>Mean amplitude of the residual spectrum within ±window/2 of f (excluding the
    /// central resolution element) — the standard Breger S/N noise estimate.</summary>
    public static double WindowNoise(double[] t, double[] resid, double[] w, double f, double window, double T, CancellationToken ct)
    {
        double half = Math.Max(window / 2.0, 5.0 / T);
        double lo = Math.Max(1e-6, f - half), hi = f + half;
        int npts = 400;
        var g = Enumerable.Range(0, npts).Select(i => lo + (hi - lo) * i / (npts - 1)).Where(v => Math.Abs(v - f) > 1.0 / T).ToArray();
        if (g.Length == 0) return 0;
        var (a, _) = AmplitudeSpectrum(t, resid, w, g, ct);
        return a.Average();
    }

    /// <summary>Labels each frequency, in this order: a nightly systematic (≈ k c/d), a harmonic
    /// (k·fi) or daily alias (fi ± k c/d) of an earlier frequency, or a two-term combination
    /// (fi ± fj) — matching within <paramref name="tol"/> (c/d). Nightly-systematic frequencies are
    /// not used as parents of harmonics/combinations (their multiples are nightly too).
    /// <paramref name="names"/> gives each frequency's displayed name (default f1, f2, …).</summary>
    public static List<string> LabelCombinations(IReadOnlyList<double> f, double tol, IReadOnlyList<string>? names = null)
    {
        string N(int i) => names is not null && i < names.Count ? names[i] : $"f{i + 1}";
        const double sd = 1.0027379;   // sidereal day, c/d
        var labels = new List<string>();
        var nightly = new bool[f.Count];
        for (int i = 0; i < f.Count; i++)
        {
            string lab = "";
            // Single-site night-time sampling: power at k c/d is usually a nightly systematic
            // (extinction/airmass, detector).
            for (int k = 1; k <= 6 && lab == ""; k++)
                if (Math.Abs(f[i] - k * sd) < tol) { lab = $"≈{k} c/d: likely a nightly systematic"; nightly[i] = true; }
            for (int j = 0; j < i && lab == ""; j++)
            {
                if (nightly[j]) continue;
                for (int k = 2; k <= 6 && lab == ""; k++)
                    if (Math.Abs(f[i] - k * f[j]) < tol) lab = $"{k}{N(j)}";
            }
            // f_j ± k c/d: a daily alias of an earlier frequency that survived prewhitening
            for (int j = 0; j < i && lab == ""; j++)
            {
                if (nightly[j]) continue;
                for (int k = 1; k <= 3 && lab == ""; k++)
                    if (Math.Abs(Math.Abs(f[i] - f[j]) - k * sd) < tol) lab = $"{N(j)}{(f[i] > f[j] ? "+" : "−")}{k} c/d: possible daily alias";
            }
            for (int j = 0; j < i && lab == ""; j++)
            {
                if (nightly[j]) continue;
                for (int k = j + 1; k < i && lab == ""; k++)
                {
                    if (nightly[k]) continue;
                    if (Math.Abs(f[i] - (f[j] + f[k])) < tol) lab = $"{N(j)}+{N(k)}";
                    else if (Math.Abs(f[i] - Math.Abs(f[j] - f[k])) < tol) lab = $"|{N(j)}-{N(k)}|";
                    else if (Math.Abs(f[i] - (2 * f[j] + f[k])) < tol) lab = $"2{N(j)}+{N(k)}";
                    else if (Math.Abs(f[i] - (2 * f[j] - f[k])) < tol) lab = $"2{N(j)}-{N(k)}";
                }
            }
            labels.Add(lab == "" ? "independent" : lab);
        }
        return labels;
    }

    public static string Fmt(double p) =>
        double.IsNaN(p) ? "n/a" : p < 1e-4 ? p.ToString("0.0e+0", System.Globalization.CultureInfo.InvariantCulture)
                                           : p.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

    private static double[]? Solve3(double[][] m, double[] b)
    {
        double det(double[][] a) =>
            a[0][0] * (a[1][1] * a[2][2] - a[1][2] * a[2][1]) -
            a[0][1] * (a[1][0] * a[2][2] - a[1][2] * a[2][0]) +
            a[0][2] * (a[1][0] * a[2][1] - a[1][1] * a[2][0]);
        double d = det(m);
        if (Math.Abs(d) < 1e-300 || !double.IsFinite(d)) return null;
        var x = new double[3];
        for (int c = 0; c < 3; c++)
        {
            var mc = m.Select(r => (double[])r.Clone()).ToArray();
            for (int r = 0; r < 3; r++) mc[r][c] = b[r];
            x[c] = det(mc) / d;
        }
        return x;
    }
}

/// <summary>Small shared numerics for the Phase 2–4 period-analysis services (kept separate from
/// <see cref="PeriodAnalysisService"/> so the validated single-period engine is untouched).</summary>
internal static class NumericsShared
{
    public static double Median(IReadOnlyList<double> v)
    {
        if (v.Count == 0) return double.NaN;
        var s = v.ToArray(); Array.Sort(s);
        int n = s.Length;
        return n % 2 == 1 ? s[n / 2] : 0.5 * (s[n / 2 - 1] + s[n / 2]);
    }

    public static double Mad(IReadOnlyList<double> v)
    {
        double m = Median(v);
        return Median(v.Select(x => Math.Abs(x - m)).ToArray());
    }

    /// <summary>P(F &gt; x) for the F distribution (d1, d2).</summary>
    public static double FSurvival(double x, int d1, int d2)
    {
        if (double.IsPositiveInfinity(x)) return 0.0;
        if (!(x > 0) || d1 <= 0 || d2 <= 0) return 1.0;
        double xx = d2 / (d2 + (double)d1 * x);
        return RegBetaI(xx, d2 / 2.0, d1 / 2.0);
    }

    /// <summary>Upper tail of the chi-square distribution: Q(k/2, x/2).</summary>
    public static double ChiSquareSurvival(double x, int k)
    {
        if (!(x > 0)) return 1.0;
        return GammaQ(k / 2.0, x / 2.0);
    }

    public static double RegBetaI(double x, double a, double b)
    {
        if (x <= 0.0) return 0.0;
        if (x >= 1.0) return 1.0;
        double bt = Math.Exp(GammaLn(a + b) - GammaLn(a) - GammaLn(b) + a * Math.Log(x) + b * Math.Log(1.0 - x));
        return x < (a + 1.0) / (a + b + 2.0) ? bt * Betacf(x, a, b) / a : 1.0 - bt * Betacf(1.0 - x, b, a) / b;
    }

    private static double Betacf(double x, double a, double b)
    {
        const int MAXIT = 300; const double EPS = 3.0e-12; const double FPMIN = 1.0e-300;
        double qab = a + b, qap = a + 1.0, qam = a - 1.0;
        double c = 1.0, d = 1.0 - qab * x / qap;
        if (Math.Abs(d) < FPMIN) d = FPMIN;
        d = 1.0 / d; double h = d;
        for (int m = 1; m <= MAXIT; m++)
        {
            int m2 = 2 * m;
            double aa = m * (b - m) * x / ((qam + m2) * (a + m2));
            d = 1.0 + aa * d; if (Math.Abs(d) < FPMIN) d = FPMIN;
            c = 1.0 + aa / c; if (Math.Abs(c) < FPMIN) c = FPMIN;
            d = 1.0 / d; h *= d * c;
            aa = -(a + m) * (qab + m) * x / ((a + m2) * (qap + m2));
            d = 1.0 + aa * d; if (Math.Abs(d) < FPMIN) d = FPMIN;
            c = 1.0 + aa / c; if (Math.Abs(c) < FPMIN) c = FPMIN;
            d = 1.0 / d; double del = d * c; h *= del;
            if (Math.Abs(del - 1.0) < EPS) break;
        }
        return h;
    }

    /// <summary>Regularized upper incomplete gamma Q(a, x) (Numerical Recipes gser/gcf).</summary>
    public static double GammaQ(double a, double x)
    {
        if (x < 0 || a <= 0) return 1.0;
        if (x == 0) return 1.0;
        if (x < a + 1)
        {
            double ap = a, sum = 1.0 / a, del = sum;
            for (int n = 0; n < 500; n++) { ap += 1; del *= x / ap; sum += del; if (Math.Abs(del) < Math.Abs(sum) * 3e-14) break; }
            return Math.Max(0, 1.0 - sum * Math.Exp(-x + a * Math.Log(x) - GammaLn(a)));
        }
        double b = x + 1 - a, c = 1.0 / 1e-300, d = 1.0 / b, h = d;
        for (int i = 1; i < 500; i++)
        {
            double an = -i * (i - a); b += 2;
            d = an * d + b; if (Math.Abs(d) < 1e-300) d = 1e-300;
            c = b + an / c; if (Math.Abs(c) < 1e-300) c = 1e-300;
            d = 1.0 / d; double del = d * c; h *= del;
            if (Math.Abs(del - 1.0) < 3e-14) break;
        }
        return Math.Exp(-x + a * Math.Log(x) - GammaLn(a)) * h;
    }

    public static double GammaLn(double xx)
    {
        double[] cof = { 76.18009172947146, -86.50532032941677, 24.01409824083091,
                         -1.231739572450155, 0.1208650973866179e-2, -0.5395239384953e-5 };
        double x = xx, y = xx, tmp = x + 5.5;
        tmp -= (x + 0.5) * Math.Log(tmp);
        double ser = 1.000000000190015;
        for (int j = 0; j < 6; j++) { y += 1.0; ser += cof[j] / y; }
        return -tmp + Math.Log(2.5066282746310005 * ser / x);
    }

    /// <summary>Cholesky solve with Gaussian-elimination fallback.</summary>
    public static double[] SolveSpd(double[][] m, double[] b)
    {
        int p = b.Length;
        var l = new double[p][]; for (int i = 0; i < p; i++) l[i] = new double[p];
        bool spd = true;
        for (int i = 0; i < p && spd; i++)
            for (int j = 0; j <= i; j++)
            {
                double sum = m[i][j];
                for (int k = 0; k < j; k++) sum -= l[i][k] * l[j][k];
                if (i == j) { if (sum <= 0) { spd = false; break; } l[i][j] = Math.Sqrt(sum); }
                else l[i][j] = sum / l[j][j];
            }
        if (spd)
        {
            var yv = new double[p];
            for (int i = 0; i < p; i++) { double s = b[i]; for (int k = 0; k < i; k++) s -= l[i][k] * yv[k]; yv[i] = s / l[i][i]; }
            var x = new double[p];
            for (int i = p - 1; i >= 0; i--) { double s = yv[i]; for (int k = i + 1; k < p; k++) s -= l[k][i] * x[k]; x[i] = s / l[i][i]; }
            return x;
        }
        // Gaussian elimination with partial pivoting
        var a = m.Select(r => (double[])r.Clone()).ToArray(); var bb = (double[])b.Clone();
        for (int col = 0; col < p; col++)
        {
            int piv = col; for (int r = col + 1; r < p; r++) if (Math.Abs(a[r][col]) > Math.Abs(a[piv][col])) piv = r;
            (a[piv], a[col]) = (a[col], a[piv]); (bb[piv], bb[col]) = (bb[col], bb[piv]);
            if (Math.Abs(a[col][col]) < 1e-300) throw new InvalidOperationException("Singular system.");
            for (int r = col + 1; r < p; r++)
            {
                double fct = a[r][col] / a[col][col];
                for (int c = col; c < p; c++) a[r][c] -= fct * a[col][c];
                bb[r] -= fct * bb[col];
            }
        }
        var xs = new double[p];
        for (int i = p - 1; i >= 0; i--) { double s = bb[i]; for (int c = i + 1; c < p; c++) s -= a[i][c] * xs[c]; xs[i] = s / a[i][i]; }
        return xs;
    }
}
