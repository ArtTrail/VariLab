using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace VariLab.Services;

/// <summary>
/// Issue #66 — Blazhko-modulation detection for RR Lyrae (and other single-mode pulsators).
///
/// Method (standard frequency-domain characterization, e.g. Szeidl &amp; Jurcsik 2009; Benkő et al. 2010;
/// Alcock et al. 2003 for the triplet asymmetry):
///  1. Fit the main pulsation f0 and its harmonics k·f0 (f0 refined by nonlinear least squares) and
///     prewhiten them.
///  2. In the residuals, Blazhko modulation shows up as equidistant side peaks at k·f0 ± f_B. Search
///     f_B over [1.5/T, f_B,max] by stacking the residual amplitude at k·f0 ± f_B for the first
///     harmonics (so the side peaks reinforce each other while noise does not).
///  3. Test the best f_B with a nested-model F-test (harmonic model vs harmonic + side-peak model),
///     penalized for the number of independent f_B trials (N_eff = T·Δf_B), AND require the strongest
///     side peak to have S/N ≥ 4 against the residual spectrum — the same two criteria as #67.
///  4. Characterize: Blazhko period P_B = 1/f_B, side-peak amplitudes A₊/A₋ and asymmetry
///     Q = (A₊ − A₋)/(A₊ + A₋), and the modulation itself by fitting the pulsation light curve
///     separately in Blazhko-phase bins (amplitude and phase of the first harmonic vs Blazhko phase).
/// The single-period result is unchanged; this is an additional characterization layer.
/// </summary>
public static class BlazhkoService
{
    public sealed record Options(
        int    Harmonics     = 15,     // MAX main-pulsation harmonics; the number used is chosen by significance
        int    SideHarmonics = 3,      // harmonics whose side peaks are stacked/fitted
        double FBMaxCd       = 0.25,   // Blazhko frequency upper limit (P_B ≥ 4 d)
        int    Oversample    = 10,
        double FapThreshold  = 0.01,
        double MinSnr        = 4.0,
        int    PhaseBins     = 8);

    /// <summary>The pulsation fitted within one Blazhko-phase group. CurveMag is that fit sampled at
    /// CurveSamples pulsation phases 0…1, phase 0 = maximum light of the whole data set's mean curve,
    /// so the curves of all groups can be overlaid (the Blazhko "waveform" plot). R21/Phi31 are the
    /// Fourier shape parameters (cosine series, as in Period Analysis).</summary>
    public sealed record PhaseBin(double BlazhkoPhase, int N, double Amplitude, double PhaseShiftCycles, double MeanMag,
        double R21 = double.NaN, double Phi31 = double.NaN, double MaxMag = double.NaN, double MinMag = double.NaN,
        double[]? CurveMag = null);

    public const int CurveSamples = 100;

    /// <summary>Side peaks at k·f0 ± f_B, measured in the spectrum with only the pulsation removed.</summary>
    public sealed record SidePeak(int K, double APlus, double SnrPlus, double AMinus, double SnrMinus);

    public sealed record Result(
        bool Detected, string Verdict,
        double F0, double P0,
        double FB, double PB, double PBErr,
        double APlus, double AMinus, double Asymmetry, double SnrPlus, double SnrMinus,
        double Fap, double FStat,
        double AmplitudeModulation, double PhaseModulationCycles,
        double FBMinSearched, double FBMaxSearched, double Baseline,
        IReadOnlyList<PhaseBin> Bins,
        double[] StackFreqs, double[] StackPower,           // stacked side-peak spectrum vs f_B
        double[] ResidualOffsets, double[] ResidualAmpAtF0,  // residual spectrum around f0 (x = f − f0)
        IReadOnlyList<string> Notes,
        IReadOnlyList<SidePeak>? SidePeaks = null,
        double BlazhkoEpochJd = double.NaN,      // a time of largest pulsation amplitude (Blazhko phase 0)
        double Jd0 = double.NaN);                // time origin of Blazhko phase: ψ = frac((JD − Jd0)·f_B)

    public static Result Analyze(IReadOnlyList<double> jdIn, IReadOnlyList<double> magIn, IReadOnlyList<double> errIn,
                                 double pulsationPeriodD, Options? options = null, CancellationToken ct = default)
    {
        var opt = options ?? new Options();
        var (t, y, w, jd, _) = MultiFrequencyService.Prepare(jdIn, magIn, errIn);
        int n = t.Length;
        double T = t[^1] - t[0];
        var notes = new List<string>();
        if (!(pulsationPeriodD > 0)) throw new ArgumentException("A pulsation period is required (run Analyze Period first).");

        // ---- 1. refine f0 with its harmonic series, then prewhiten ----
        // Real RRab light curves need many harmonics (sharp rise); leftover unfitted harmonics would
        // leak into the residual spectrum and masquerade as side peaks. Add harmonics while each new
        // one is significant (nested F-test, p < 0.001), up to opt.Harmonics.
        int hMax = Math.Max(1, Math.Min(opt.Harmonics, (n - 10) / 4));
        double f0 = RefineHarmonicF0(t, y, w, 1.0 / pulsationPeriodD, Math.Min(6, hMax), T);
        int H = SelectHarmonics(t, y, w, f0, hMax);
        f0 = RefineHarmonicF0(t, y, w, f0, H, T);
        notes.Add($"Main pulsation modeled with {H} harmonics (each significant at p < 0.001).");
        var harm = Enumerable.Range(1, H).Select(k => k * f0).ToList();
        var cH = MultiFrequencyService.LinearFit(t, y, w, harm);
        var resid = MultiFrequencyService.Residuals(t, y, harm, cH);

        // Guard: if the pulsation model itself is unreasonable (a wrong period, or too little
        // phase coverage, makes the harmonic fit blow up), side-peak statistics are meaningless.
        {
            double mn = double.MaxValue, mx = double.MinValue;
            for (int s = 0; s < 500; s++)
            {
                double ph = s / 500.0, v = cH[0];
                for (int k = 1; k <= H; k++) v += cH[2 * k - 1] * Math.Cos(2 * Math.PI * k * ph) + cH[2 * k] * Math.Sin(2 * Math.PI * k * ph);
                mn = Math.Min(mn, v); mx = Math.Max(mx, v);
            }
            double dataRange = y.Max() - y.Min();
            if (!(mx - mn < 5.0) || mx - mn > 2.0 * dataRange)
            {
                notes.Add($"The pulsation model at P = {1 / f0:0.#####} d is unreasonable (model amplitude {mx - mn:0.##} mag vs a data range of {dataRange:0.##} mag). " +
                          "The period is probably wrong or the phase coverage too thin — check the period analysis (and its 2× alias) before testing for Blazhko modulation.");
                return Empty(f0, T, 1.5 / T, Math.Min(opt.FBMaxCd, 0.3 * f0), Array.Empty<double>(), Array.Empty<double>(), notes,
                             "Not testable: the pulsation fit is unreliable (check the period)");
            }
        }

        double fbMin = 1.5 / T;
        double fbMax = Math.Min(opt.FBMaxCd, 0.3 * f0);
        int K = Math.Max(1, Math.Min(opt.SideHarmonics, H));

        // ---- 1b. prewhiten significant LOW-frequency terms (slow mean-brightness changes) ----
        // Blazhko stars often vary in mean brightness at f_B too, and night-to-night zero-point
        // drifts add low-frequency power. On single-site data the 1-day aliases of that power
        // (m·1.0027 c/d − f_low) land right beside f0 and can out-shout the real side peaks, so remove
        // the significant ones first (CLEAN-style, FAP ≤ 0.001 each, up to 5) and keep them in BOTH
        // models of the significance test.
        var low = new List<double>();
        double fLowMin = 0.5 / T, fLowMax = fbMax;
        if (fLowMax > fLowMin)
        {
            var lowGrid = MultiFrequencyService.Grid(fLowMin, fLowMax, T, opt.Oversample, 20000);
            double nEffLow = Math.Max(1.0, T * (fLowMax - fLowMin));
            var edgeRejected = new List<double>();
            for (int it = 0, skips = 0; it < 5; it++)
            {
                ct.ThrowIfCancellationRequested();
                var (aL, rL) = MultiFrequencyService.AmplitudeSpectrum(t, resid, w, lowGrid, ct);
                // Only an interior local maximum is a peak; the top end of the range (and a rise into
                // it) is the tail of power above the range, which would otherwise be "removed" as a
                // spurious slow change exactly at the edge (e.g. 4 d).
                int kL = -1;
                // The bottom end stays allowed: power rising toward the longest periods is a real
                // trend over the whole span (night-to-night drift), and it is removed as such.
                for (int i = 0; i < aL.Length - 1; i++)
                {
                    if ((i > 0 && aL[i] < aL[i - 1]) || aL[i] < aL[i + 1]) continue;
                    if (edgeRejected.Any(fr => Math.Abs(lowGrid[i] - fr) < 1.0 / T)) continue;
                    if (kL < 0 || aL[i] > aL[kL]) kL = i;
                }
                if (kL < 0) break;
                double fRefL = MultiFrequencyService.RefineFrequency(t, resid, w, lowGrid[kL], lowGrid[1] - lowGrid[0]);
                if (fRefL >= fLowMax - 1.0 / T)
                {
                    edgeRejected.Add(lowGrid[kL]);
                    if (++skips > 20) break;
                    it--;
                    continue;
                }
                double r = rL[kL];
                double Fl = r < 1 ? (r / 2.0) / ((1 - r) / Math.Max(1, n - 3)) : double.PositiveInfinity;
                double pl = NumericsShared.FSurvival(Fl, 2, Math.Max(1, n - 3));
                double fapL = pl <= 0 ? 0 : pl >= 1 ? 1 : 1.0 - Math.Exp(nEffLow * Math.Log(1.0 - pl));
                if (fapL > 0.001) break;
                low.Add(fRefL);
                var basisL = harm.Concat(low).ToList();
                resid = MultiFrequencyService.Residuals(t, y, basisL, MultiFrequencyService.LinearFit(t, y, w, basisL));
            }
        }
        var baseFreqs = harm.Concat(low).ToList();
        double rssH = Wrss(resid, w);
        int pH = 1 + 2 * baseFreqs.Count;
        if (low.Count > 0)
            notes.Add($"Removed {low.Count} significant slow brightness change(s) first ({string.Join(", ", low.Select(f => MultiFrequencyService.SlowTermText(f, T)))}): " +
                      "mean-brightness modulation or night-to-night zero-point drifts, whose 1-day aliases would otherwise fall beside the main peak.");

        // Residual spectrum around f0 for display (x = f − f0), always produced.
        double span = Math.Max(fbMax * 1.2, 5.0 / T);
        var offs = Enumerable.Range(0, 801).Select(i => -span + 2 * span * i / 800.0).ToArray();
        var (ampAtF0, _) = MultiFrequencyService.AmplitudeSpectrum(t, resid, w, offs.Select(o => f0 + o).Where(f => f > 0).ToArray(), ct);
        if (ampAtF0.Length != offs.Length) offs = offs.Where(o => f0 + o > 0).ToArray();

        if (fbMin >= fbMax)
        {
            notes.Add($"Baseline {T:0.#} d is too short to resolve a Blazhko period: side peaks closer than 1.5/T = {fbMin:0.###} c/d " +
                      $"(P_B longer than {1 / fbMin:0.#} d) cannot be separated from the main peak. Longer coverage is needed.");
            return Empty(f0, T, fbMin, fbMax, offs, ampAtF0, notes, "Not testable: baseline too short");
        }

        // ---- 2. stacked side-peak spectrum over f_B ----
        double dfb = 1.0 / (T * opt.Oversample);
        int nfb = (int)Math.Min(20000, Math.Ceiling((fbMax - fbMin) / dfb) + 1);
        dfb = (fbMax - fbMin) / Math.Max(1, nfb - 1);
        var fbGrid = Enumerable.Range(0, nfb).Select(i => fbMin + i * dfb).ToArray();
        var stack = new double[nfb];
        for (int k = 1; k <= K; k++)
        {
            ct.ThrowIfCancellationRequested();
            var plus  = fbGrid.Select(fb => k * f0 + fb).ToArray();
            var minus = fbGrid.Select(fb => k * f0 - fb).Where(f => f > 0).ToArray();
            var (ap, _) = MultiFrequencyService.AmplitudeSpectrum(t, resid, w, plus, ct);
            var (am, _) = MultiFrequencyService.AmplitudeSpectrum(t, resid, w, minus, ct);
            for (int i = 0; i < nfb; i++) stack[i] += ap[i] + (i < am.Length ? am[i] : 0);
        }
        int kb = 0; for (int i = 1; i < nfb; i++) if (stack[i] > stack[kb]) kb = i;
        double fB = RefineFb(t, y, w, f0, H, K, fbGrid[kb], dfb, low);

        // ---- 3. nested-model test: harmonics + side peaks (k·f0 ± f_B, k = 1..K) ----
        var full = new List<double>(baseFreqs);
        for (int k = 1; k <= K; k++) { full.Add(k * f0 + fB); if (k * f0 - fB > 0) full.Add(k * f0 - fB); }
        var cF = MultiFrequencyService.LinearFit(t, y, w, full);
        var residF = MultiFrequencyService.Residuals(t, y, full, cF);
        double rssF = Wrss(residF, w);
        int pF = 1 + 2 * full.Count;
        int q = pF - pH;
        double Fst = (rssH > rssF && n - pF > 0) ? ((rssH - rssF) / q) / (rssF / (n - pF)) : 0;
        double pSingle = NumericsShared.FSurvival(Fst, q, Math.Max(1, n - pF));
        double nEff = Math.Max(1.0, T * (fbMax - fbMin));
        double fap = pSingle <= 0 ? 0 : pSingle >= 1 ? 1 : 1.0 - Math.Exp(nEff * Math.Log(1.0 - pSingle));

        // Side-peak amplitudes at f0 ± f_B, measured the Period04 way: in the amplitude spectrum of the
        // data with ONLY the main pulsation removed (the simultaneous-fit coefficients of closely spaced
        // sinusoids are poorly conditioned on gappy single-site data and can inflate). S/N is against
        // the mean residual amplitude after the full harmonic + side-peak fit.
        var (sideAmp, _) = MultiFrequencyService.AmplitudeSpectrum(t, resid, w, new[] { f0 + fB, Math.Max(1e-6, f0 - fB) }, ct);
        double aPlus = sideAmp[0], aMinus = sideAmp[1];
        // Amplitudes from the simultaneous fit (harmonics + slow terms + side peaks): unbiased when the
        // side peaks are real, but poorly conditioned when they are not — so use them only for the
        // REPORTED amplitudes, never for the S/N detection test.
        int iP = baseFreqs.Count, iM = baseFreqs.Count + 1;
        double FitA(int idx) => Math.Sqrt(cF[2 * idx + 1] * cF[2 * idx + 1] + cF[2 * idx + 2] * cF[2 * idx + 2]);
        double aPlusFit = FitA(iP), aMinusFit = FitA(iM);
        double noise = MultiFrequencyService.WindowNoise(t, residF, w, f0, Math.Max(2 * fbMax, 0.5), T, ct);
        double snrP = noise > 0 ? aPlus / noise : 0, snrM = noise > 0 ? aMinus / noise : 0;
        double Q = (aPlus + aMinus) > 0 ? (aPlus - aMinus) / (aPlus + aMinus) : 0;
        double sigRes = Math.Sqrt(residF.Select(v => v * v).Average());
        double aSide = Math.Max(aPlus, aMinus);
        double sfB = aSide > 0 ? Math.Sqrt(6.0 / n) * sigRes / (Math.PI * T * aSide) : double.NaN;
        double pB = 1.0 / fB, pBerr = sfB / (fB * fB);

        bool detected = fap <= opt.FapThreshold && Math.Max(snrP, snrM) >= opt.MinSnr;
        // Reported A₊/A₋ and Q stay the spectrum amplitudes — the same ones their S/N and the
        // side-peak table use. (Swapping in the simultaneous-fit amplitudes on a detection made
        // them disagree: on gappy data the fit inflated a weak side, e.g. 0.0016 → 0.0057 mag.)
        _ = aPlusFit; _ = aMinusFit;

        // ---- 3b. side peaks at k·f0 ± f_B for each stacked harmonic (full triplets or not) ----
        var sidePeaks = new List<SidePeak>();
        for (int k = 1; k <= K; k++)
        {
            var (ak, _) = MultiFrequencyService.AmplitudeSpectrum(t, resid, w, new[] { k * f0 + fB, Math.Max(1e-6, k * f0 - fB) }, ct);
            double nk = MultiFrequencyService.WindowNoise(t, residF, w, k * f0, Math.Max(2 * fbMax, 0.5), T, ct);
            sidePeaks.Add(new SidePeak(k, ak[0], nk > 0 ? ak[0] / nk : 0, ak[1], nk > 0 ? ak[1] / nk : 0));
        }

        // ---- 4. modulation in Blazhko-phase bins ----
        // Pulsation phase 0 = maximum light of the mean (all-data) curve, so the per-bin curves line up.
        double phMax0 = 0;
        {
            double best = double.MaxValue;
            for (int s = 0; s < 1000; s++)
            {
                double ph = s / 1000.0, v = cH[0];
                for (int k = 1; k <= H; k++) v += cH[2 * k - 1] * Math.Cos(2 * Math.PI * k * ph) + cH[2 * k] * Math.Sin(2 * Math.PI * k * ph);
                if (v < best) { best = v; phMax0 = ph; }
            }
        }
        var bins = PhaseBins(t, y, w, f0, fB, Math.Min(H, 4), opt.PhaseBins, phMax0);

        // Blazhko epoch: the Blazhko phase of largest amplitude, from a sinusoid fitted to the
        // per-bin amplitudes (needs 3+ bins), expressed as the first such time after the first point.
        double epochB = double.NaN;
        if (bins.Count >= 3)
        {
            double s0 = 0, sc = 0, ss = 0, scc = 0, sss = 0, scs = 0, sy = 0, syc = 0, sys = 0;
            foreach (var b in bins)
            {
                double c = Math.Cos(2 * Math.PI * b.BlazhkoPhase), s = Math.Sin(2 * Math.PI * b.BlazhkoPhase), a = b.Amplitude;
                s0 += 1; sc += c; ss += s; scc += c * c; sss += s * s; scs += c * s; sy += a; syc += a * c; sys += a * s;
            }
            var m = new[] { new[] { s0, sc, ss }, new[] { sc, scc, scs }, new[] { ss, scs, sss } };
            double[]? sol = null;
            try { sol = NumericsShared.SolveSpd(m, new[] { sy, syc, sys }); } catch { }
            if (sol is { Length: 3 } && (sol[1] != 0 || sol[2] != 0))
            {
                double psiMax = Math.Atan2(sol[2], sol[1]) / (2 * Math.PI);
                psiMax -= Math.Floor(psiMax);
                epochB = jd[0] + psiMax / fB;
            }
        }
        double ampMod = bins.Count >= 3 ? bins.Max(b => b.Amplitude) - bins.Min(b => b.Amplitude) : double.NaN;
        double phMod = bins.Count >= 3 ? bins.Max(b => b.PhaseShiftCycles) - bins.Min(b => b.PhaseShiftCycles) : double.NaN;

        // ---- caveats ----
        if (pB > T / 2) notes.Add($"P_B ({pB:0.#} d) is longer than half the baseline ({T:0.#} d): fewer than two Blazhko cycles are covered, and a slow period change can mimic close side peaks. Treat as provisional.");
        // A sampling cycle only matters if the data actually carry it (strong spectral-window peak)
        // and f_B matches it within the frequency resolution.
        double WindowAmp(double fw) { double sc = 0, ss = 0; foreach (var x in t) { sc += Math.Cos(2 * Math.PI * fw * x); ss += Math.Sin(2 * Math.PI * fw * x); } return Math.Sqrt(sc * sc + ss * ss) / t.Length; }
        if (T > 365.25 && Math.Abs(fB - 1 / 365.25) < 0.5 / T && WindowAmp(1 / 365.25) > 0.2)
            notes.Add("f_B coincides with 1/year: the side peaks may come from seasonal sampling or season-to-season zero-point differences.");
        if (T > 29.53 && Math.Abs(fB - 1 / 29.53) < 0.5 / T && WindowAmp(1 / 29.53) > 0.2)
            notes.Add("f_B coincides with the lunar month, which is also strong in the sampling: the side peaks may come from moonlight-driven gaps or sky-background changes.");
        if (detected && Math.Min(snrP, snrM) < 3) notes.Add("Only one side peak is strong (doublet rather than a full triplet) — common in Blazhko stars, but also consistent with an additional, non-Blazhko frequency.");
        if (bins.Count < 3) notes.Add("Too few points per Blazhko phase bin to map the amplitude/phase modulation.");
        if (detected && low.Any(fl => Math.Abs(fl - fB) < 1.0 / T))
            notes.Add("The mean brightness is also modulated at the Blazhko period (a common Blazhko signature).");

        string verdict = detected
            ? $"Blazhko modulation detected: P_B = {pB:0.##} ± {pBerr:0.##} d"
            : $"No significant Blazhko modulation (best candidate P_B = {pB:0.##} d, FAP {MultiFrequencyService.Fmt(fap)}, side-peak S/N {Math.Max(snrP, snrM):0.#})";

        return new Result(detected, verdict, f0, 1 / f0, fB, pB, pBerr, aPlus, aMinus, Q, snrP, snrM, fap, Fst,
            ampMod, phMod, fbMin, fbMax, T, bins, fbGrid, stack, offs, ampAtF0, notes,
            sidePeaks, epochB, jd[0]);
    }

    private static Result Empty(double f0, double T, double fbMin, double fbMax, double[] offs, double[] amp, List<string> notes, string verdict) =>
        new(false, verdict, f0, 1 / f0, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
            double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, fbMin, fbMax, T,
            Array.Empty<PhaseBin>(), Array.Empty<double>(), Array.Empty<double>(), offs, amp, notes);

    private static double Wrss(double[] r, double[] w) { double s = 0; for (int i = 0; i < r.Length; i++) s += w[i] * r[i] * r[i]; return s; }

    /// <summary>Number of harmonics of f0 to model: keep adding the next harmonic while it is
    /// significant by a nested-model F-test (2 extra parameters, p &lt; 0.001); stop at the first that
    /// is not (allowing one non-significant gap, since an odd/even harmonic can be weak).</summary>
    public static int SelectHarmonics(double[] t, double[] y, double[] w, double f0, int hMax)
    {
        int n = t.Length, best = 1, misses = 0;
        double Rss(int h) { var fr = Enumerable.Range(1, h).Select(k => k * f0).ToList(); return Wrss(MultiFrequencyService.Residuals(t, y, fr, MultiFrequencyService.LinearFit(t, y, w, fr)), w); }
        double prev = Rss(1);
        for (int h = 2; h <= hMax; h++)
        {
            double cur = Rss(h);
            int dof = n - (1 + 2 * h);
            if (dof <= 5) break;
            double F = cur > 0 ? ((prev - cur) / 2) / (cur / dof) : 0;
            double p = NumericsShared.FSurvival(F, 2, dof);
            if (p < 0.001) { best = h; misses = 0; }
            else if (++misses >= 2) break;
            prev = cur;
        }
        return best;
    }

    /// <summary>Refines f0 by minimizing the RSS of the H-harmonic fit (parabolic search).</summary>
    public static double RefineHarmonicF0(double[] t, double[] y, double[] w, double f0, int H, double T)
    {
        double Rss(double f)
        {
            var h = Enumerable.Range(1, H).Select(k => k * f).ToList();
            return Wrss(MultiFrequencyService.Residuals(t, y, h, MultiFrequencyService.LinearFit(t, y, w, h)), w);
        }
        double step = 0.25 / T;
        for (int pass = 0; pass < 4; pass++)
        {
            var g = Enumerable.Range(-8, 17).Select(i => f0 + i * step).Where(f => f > 0).ToArray();
            var r = g.Select(Rss).ToArray();
            int k = 0; for (int i = 1; i < r.Length; i++) if (r[i] < r[k]) k = i;
            if (k > 0 && k < r.Length - 1)
            {
                double d = r[k - 1] - 2 * r[k] + r[k + 1];
                f0 = g[k] + (d != 0 ? 0.5 * (r[k - 1] - r[k + 1]) / d : 0) * step;
            }
            else f0 = g[k];
            step /= 6;
        }
        return f0;
    }

    private static double RefineFb(double[] t, double[] y, double[] w, double f0, int H, int K, double fb, double dfb,
                                   IReadOnlyList<double> lowFreqs)
    {
        double Rss(double b)
        {
            var fr = Enumerable.Range(1, H).Select(k => k * f0).Concat(lowFreqs).ToList();
            for (int k = 1; k <= K; k++) { fr.Add(k * f0 + b); if (k * f0 - b > 0) fr.Add(k * f0 - b); }
            return Wrss(MultiFrequencyService.Residuals(t, y, fr, MultiFrequencyService.LinearFit(t, y, w, fr)), w);
        }
        double step = dfb;
        for (int pass = 0; pass < 3; pass++)
        {
            var g = Enumerable.Range(-6, 13).Select(i => fb + i * step).Where(v => v > 0).ToArray();
            var r = g.Select(Rss).ToArray();
            int k = 0; for (int i = 1; i < r.Length; i++) if (r[i] < r[k]) k = i;
            fb = g[k];
            step /= 4;
        }
        return fb;
    }

    /// <summary>Fits the pulsation (fixed f0, H harmonics) separately within each Blazhko-phase bin.</summary>
    private static List<PhaseBin> PhaseBins(double[] t, double[] y, double[] w, double f0, double fB, int H, int nBins, double phMax0 = 0)
    {
        var bins = new List<PhaseBin>();
        double? refPhase = null;
        var all = new List<(double c, PhaseBin b)>();
        for (int b = 0; b < nBins; b++)
        {
            double lo = (double)b / nBins, hi = (double)(b + 1) / nBins;
            var idx = Enumerable.Range(0, t.Length).Where(i =>
            {
                double ps = t[i] * fB; ps -= Math.Floor(ps);
                return ps >= lo && ps < hi;
            }).ToArray();
            int need = 4 * (2 * H + 1);
            if (idx.Length < need) continue;
            // require pulsation-phase coverage: at least 8 of 10 pulsation-phase bins populated, so a
            // per-bin Fourier fit is constrained everywhere (gaps make the amplitude meaningless)
            var cov = idx.Select(i => { double p = t[i] * f0; p -= Math.Floor(p); return (int)(p * 10); }).Distinct().Count();
            if (cov < 8) continue;
            var tt = idx.Select(i => t[i]).ToArray(); var yy = idx.Select(i => y[i]).ToArray(); var ww = idx.Select(i => w[i]).ToArray();
            var h = Enumerable.Range(1, H).Select(k => k * f0).ToList();
            double[] c;
            try { c = MultiFrequencyService.LinearFit(tt, yy, ww, h); } catch { continue; }
            // peak-to-peak of the fitted pulsation over one cycle
            double mn = double.MaxValue, mx = double.MinValue;
            for (int s = 0; s < 400; s++)
            {
                double ph = s / 400.0, v = c[0];
                for (int k = 1; k <= H; k++) v += c[2 * k - 1] * Math.Cos(2 * Math.PI * k * ph) + c[2 * k] * Math.Sin(2 * Math.PI * k * ph);
                mn = Math.Min(mn, v); mx = Math.Max(mx, v);
            }
            double phi1 = Math.Atan2(c[1], c[2]) / (2 * Math.PI);    // first-harmonic phase, cycles
            // shape: cosine-series amplitudes/phases, m = a0 + Σ A_k cos(2πk·φ + φ_k)
            double Ak(int k) => Math.Sqrt(c[2 * k - 1] * c[2 * k - 1] + c[2 * k] * c[2 * k]);
            double Pk(int k) => Math.Atan2(-c[2 * k], c[2 * k - 1]);
            double r21 = H >= 2 && Ak(1) > 0 ? Ak(2) / Ak(1) : double.NaN;
            double p31 = double.NaN;
            if (H >= 3) { p31 = Pk(3) - 3 * Pk(1); p31 -= 2 * Math.PI * Math.Floor(p31 / (2 * Math.PI)); }
            var curve = new double[CurveSamples];
            for (int s = 0; s < CurveSamples; s++)
            {
                double ph = phMax0 + (double)s / CurveSamples, v = c[0];
                for (int k = 1; k <= H; k++) v += c[2 * k - 1] * Math.Cos(2 * Math.PI * k * ph) + c[2 * k] * Math.Sin(2 * Math.PI * k * ph);
                curve[s] = v;
            }
            all.Add((phi1, new PhaseBin((lo + hi) / 2, idx.Length, mx - mn, 0, c[0], r21, p31, mn, mx, curve)));
        }
        if (all.Count == 0) return bins;
        // express phase shifts relative to the circular mean, wrapped to (−0.5, 0.5]
        double sx = all.Sum(a => Math.Cos(2 * Math.PI * a.c)), sy = all.Sum(a => Math.Sin(2 * Math.PI * a.c));
        refPhase = Math.Atan2(sy, sx) / (2 * Math.PI);
        foreach (var (c, b) in all)
        {
            double d = c - refPhase.Value; d -= Math.Round(d);
            bins.Add(b with { PhaseShiftCycles = d });
        }
        return bins;
    }
}
