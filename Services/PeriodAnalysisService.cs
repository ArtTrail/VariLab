using System;
using System.Collections.Generic;
using System.Linq;

namespace VariLab.Services;

/// <summary>
/// Issue #65 — period determination and phase-folding, ported value-for-value from the
/// validated NGC 5139 RR Lyrae Python reference (period_analysis.py). Pure, deterministic
/// numerics with no Avalonia/UI dependency, so it can be unit-validated against the Python
/// oracle on identical input.
///
/// Three independent period searches, then consensus adoption:
///   • multi-harmonic Analysis of Variance (mhAoV, primary) — Schwarzenberg-Czerny 1989/1996
///   • Phase Dispersion Minimization (PDM, unweighted) — Stellingwerf 1978
///   • multi-term Lomb-Scargle (standard normalization) — Lomb 1976 / Scargle 1982 / VanderPlas 2018
/// Weighted searches floor the per-point error at the target median so a few tiny-formal-error
/// points cannot dominate. The adopted period is taken by agreement across the three methods,
/// with the RRab 2× period-doubling ambiguity resolved to the shorter (fundamental) period.
/// A weighted truncated-Fourier model gives amplitude, mean magnitude, epoch of maximum light
/// and the Fourier parameters (R21, R31, φ21, φ31); bootstrap gives the period uncertainty.
/// </summary>
public static class PeriodAnalysisService
{
    /// <summary>How the adoption step treats a 2× period-doubling alias between the methods.
    /// <b>Fundamental</b> = pulsator default (RR Lyrae/Cepheid): when a 2× alias appears, adopt the
    /// shorter fundamental — the original validated behavior, unchanged. <b>Orbital</b> = eclipsing
    /// binary: an EB has two minima per cycle, so period finders lock onto half the orbital period;
    /// this adopts the <i>longer</i> (true orbital) period instead. <b>None</b> = don't second-guess
    /// the methods — adopt what they agree on, with no fundamental/alias adjustment either way.</summary>
    public enum DoublingPolicy { Fundamental, Orbital, None }

    public sealed record Options(
        double PeriodMinD = 0.20,
        double PeriodMaxD = 1.20,
        int Oversample = 8,
        int NHarmAov = 3,
        int NHarmLs = 4,
        int NHarmModel = 6,
        int PdmNbins = 10,
        int BootstrapN = 300,
        int RandomSeed = 20261003,
        DoublingPolicy Doubling = DoublingPolicy.Fundamental,
        double FapThreshold = 0.01,
        int MaxGridPoints = 400_000,
        System.Threading.CancellationToken Cancel = default,   // Cancel button
        IProgress<string>? Progress = null,                    // stage messages for the status line
        int MaxParallel = 0);                                  // cores to use (Settings → Max Parallel Workers); 0 = all

    /// <summary>Runs body(0…n−1) across up to opt.MaxParallel cores, honoring Cancel and reporting
    /// "stage NN%" about every 5%. Each index is computed independently, so the result is identical
    /// to a sequential loop.</summary>
    private static void ParFor(int n, Options opt, string stage, Action<int> body)
    {
        var po = new System.Threading.Tasks.ParallelOptions
        {
            CancellationToken = opt.Cancel,
            MaxDegreeOfParallelism = opt.MaxParallel > 0 ? opt.MaxParallel : -1,
        };
        int done = 0, step = Math.Max(1, n / 20);
        opt.Progress?.Report($"{stage} 0%");
        System.Threading.Tasks.Parallel.For(0, n, po, i =>
        {
            body(i);
            int d = System.Threading.Interlocked.Increment(ref done);
            if (opt.Progress is not null && d % step == 0) opt.Progress.Report($"{stage} {100 * d / n}%");
        });
    }

    /// <summary>The three periodograms over a shared period/frequency grid (for plotting).</summary>
    public sealed record Periodogram(
        double[] Periods, double[] Freqs,
        double[] ThetaAov, double[] ThetaPdm, double[] PowerLs);

    public sealed record FourierModel(
        double A0, double Amplitude, double MeanMag, double EpochMaxLightJd,
        double R21, double R31, double Phi21, double Phi31, double[] Coef, int NHarm);

    public sealed record Result(
        int NPoints, int NPointsRaw, double BaselineDays, int NErrFixed,
        double PAov, double PPdm, double PLs,
        double AdoptedPeriodD, string Confidence, string ConsensusNote,
        double Amplitude, double MeanV, double EpochMaxLightJd,
        double R21, double R31, double Phi21Rad, double Phi31Rad,
        double PErrD, double PErrRescaledD, double ReducedChi2, int NResidualOutliersGt4Sigma,
        double Fap, double FapSingle, bool Significant, double NEffFreqs, double FapThreshold,
        Periodogram Periodogram, FourierModel Model,
        double[] Jd, double[] Mag, double[] Err);

    // ---------------------------------------------------------------------------------
    // Public entry point
    // ---------------------------------------------------------------------------------
    /// <summary>Run the full period analysis on a light curve. Arrays need not be sorted;
    /// non-finite / non-positive errors are replaced with the median error (the point is kept),
    /// matching the Python reference. Throws if fewer than a handful of usable points.</summary>
    public static Result Analyze(IReadOnlyList<double> jdIn, IReadOnlyList<double> magIn,
                                 IReadOnlyList<double> errIn, Options? options = null)
    {
        var opt = options ?? new Options();
        if (jdIn.Count != magIn.Count || jdIn.Count != errIn.Count)
            throw new ArgumentException("jd, mag and err must be the same length.");

        // ---- load / clean (mirror load_target's error handling + JD sort) ----
        int n0raw = jdIn.Count;
        var jdL = new List<double>(n0raw); var magL = new List<double>(n0raw); var errL = new List<double>(n0raw);
        for (int i = 0; i < n0raw; i++)
        {
            double j = jdIn[i], m = magIn[i], e = errIn[i];
            if (double.IsNaN(j) || double.IsNaN(m)) continue;   // j or m missing => skip point
            jdL.Add(j); magL.Add(m); errL.Add(e);
        }
        if (jdL.Count < 8)
            throw new InvalidOperationException($"Too few usable points for a period search ({jdL.Count}).");

        // median of the finite, positive errors; replace bad errors with it (keep the point)
        var goodErr = errL.Where(e => !double.IsNaN(e) && !double.IsInfinity(e) && e > 0).ToArray();
        double medE = goodErr.Length > 0 ? Median(goodErr) : 0.01;
        int nErrFixed = 0;
        for (int i = 0; i < errL.Count; i++)
        {
            double e = errL[i];
            if (double.IsNaN(e) || double.IsInfinity(e) || e <= 0) { errL[i] = medE; nErrFixed++; }
        }

        // sort by JD
        int n0 = jdL.Count;
        var order = Enumerable.Range(0, n0).ToArray();
        Array.Sort(order, (p, q) => jdL[p].CompareTo(jdL[q]));
        var jd = new double[n0]; var mag = new double[n0]; var err = new double[n0];
        for (int i = 0; i < n0; i++) { jd[i] = jdL[order[i]]; mag[i] = magL[order[i]]; err[i] = errL[order[i]]; }

        double baseline = jd[^1] - jd[0];

        // ROBUST WEIGHTS: floor the errors at the target median so no point carries more than
        // the median weight (formal MagErr are underestimated and heterogeneous).
        double medErrAll = Median(err);
        var errS = new double[n0];
        for (int i = 0; i < n0; i++) errS[i] = Math.Max(err[i], medErrAll);

        // ---- frequency grid: np.arange(1/Pmax, 1/Pmin, df), df = 1/(baseline*oversample) ----
        // Uniform in FREQUENCY (not log in period): these periodograms need uniform frequency
        // resolution so a narrow high-frequency peak isn't stepped over. A very wide range on a
        // long baseline can demand an enormous grid, so cap the point count (coarsening df) to keep
        // the search bounded — RefinePeak then sharpens the AoV peak off the coarser grid.
        double df = 1.0 / (baseline * opt.Oversample);
        double fStart = 1.0 / opt.PeriodMaxD, fStop = 1.0 / opt.PeriodMinD;
        int nf = (int)Math.Max(0, Math.Ceiling((fStop - fStart) / df));
        if (nf > opt.MaxGridPoints)
        {
            nf = opt.MaxGridPoints;
            df = (fStop - fStart) / nf;   // coarsen to fit the cap
        }
        var freqs = new double[nf];
        for (int i = 0; i < nf; i++) freqs[i] = fStart + i * df;

        // ---- primary: multi-harmonic AoV (floored weights) ----
        var thAov = MhaovPeriodogram(jd, mag, errS, freqs, opt.NHarmAov, opt);
        double fAov = freqs[ArgMax(thAov)];
        fAov = RefinePeak(jd, mag, errS, fAov, df, opt.NHarmAov);
        double pAov = 1.0 / fAov;

        // ---- cross-check: PDM (unweighted) ----
        var thPdm = PdmPeriodogram(jd, mag, freqs, opt.PdmNbins, opt);
        double pPdm = 1.0 / freqs[ArgMinIgnoreNaN(thPdm)];

        // ---- cross-check: multi-term Lomb-Scargle, standard normalization (floored weights) ----
        // Standard-normalization power is (rss0 - rss)/rss0 for the fit_mean + nterms model, so its
        // peak is argmax of that == argmin of the model's weighted RSS. This is the EXACT direct
        // least-squares periodogram — identical to astropy LombScargle(...).power(method="chi2").
        // NOTE: the Python reference used astropy's DEFAULT method ("auto" -> "fastchi2"), an FFT
        // approximation that can return power > 1 / < 0; on 70/71 NGC 5139 targets the two agree
        // exactly, and on the one that differs (V0833_Cen, a LOW/visual-review target) the fast
        // approximation mislocated the peak to a higher-RSS frequency while this exact result
        // agrees with AoV. Do NOT "fix" this to match the approximation — exact is correct here.
        var powerLs = LombScarglePeriodogram(jd, mag, errS, freqs, opt.NHarmLs, opt);
        double pLs = 1.0 / freqs[ArgMax(powerLs)];

        // ---- detection significance: analytic false-alarm probability of the AoV peak ----
        // The mhAoV statistic is ~ F(p−1, n−p) under the white-noise null (Schwarzenberg-Czerny
        // 1996). The single-frequency FAP is the F-survival at the peak; a baseline/independent-
        // frequencies penalty (N_eff ≈ baseline × frequency-range searched; VanderPlas 2018) then
        // accounts for having scanned a whole grid. A large global FAP means "no significant period"
        // — the key guard that stops this reporting a spurious period for a non-periodic star.
        int pAovTerms = 2 * opt.NHarmAov + 1;
        double thAovMax = thAov.Max();
        double fapSingle = FSurvival(thAovMax, pAovTerms - 1, n0 - pAovTerms);
        double nEff = Math.Max(1.0, baseline * (fStop - fStart));
        double fap;
        if (double.IsNaN(fapSingle)) fap = double.NaN;
        else if (fapSingle <= 0) fap = 0.0;
        else if (fapSingle >= 1) fap = 1.0;
        else fap = 1.0 - Math.Exp(nEff * Math.Log(1.0 - fapSingle));   // 1−(1−p)^N_eff, stable form
        bool significant = !double.IsNaN(fap) && fap <= opt.FapThreshold;

        // ---- consensus adoption ----
        var (adoptedP, confidence, consensusNote) = RobustAdopt(pAov, pPdm, pLs, opt.Doubling);

        // ---- Fourier model at the adopted period (floored weights) ----
        var fm = FourierFit(jd, mag, errS, adoptedP, opt.NHarmModel);

        // Safety net against a degenerate fit: if the baseline doesn't span enough cycles of the
        // adopted period the weighted least-squares design matrix is near-singular and the
        // coefficients blow up (amplitudes of thousands/millions of mag). No real star varies by
        // more than ~15 mag, so an amplitude past a generous ceiling — or any non-finite value —
        // means the fit is meaningless; fail with a clear message instead of reporting nonsense.
        if (!double.IsFinite(fm.Amplitude) || !double.IsFinite(fm.MeanMag) || fm.Amplitude > 50.0)
            throw new InvalidOperationException(
                "Period fit did not converge — the baseline is too short to constrain a period in this range " +
                "(need data spanning at least ~2 cycles).");

        var resid = new double[n0];
        var modelAtJd = ModelCurve(jd, fm.Coef, adoptedP, fm.NHarm);
        for (int i = 0; i < n0; i++) resid[i] = mag[i] - modelAtJd[i];
        int nOut4 = 0; for (int i = 0; i < n0; i++) if (Math.Abs(resid[i]) / err[i] > 4.0) nOut4++;

        int pModel = 2 * opt.NHarmModel + 1;
        int dof = n0 - pModel;
        double redChi2 = double.NaN;
        if (dof > 0) { double s = 0; for (int i = 0; i < n0; i++) { double z = resid[i] / err[i]; s += z * z; } redChi2 = s / dof; }

        // ---- period uncertainty: bootstrap (seeded; derived uncertainty, not bit-identical to NumPy) ----
        double pErr = Bootstrap(jd, mag, errS, adoptedP, df, opt);
        double pErrRescaled = double.IsNaN(redChi2) ? pErr : pErr * Math.Sqrt(Math.Max(1.0, redChi2));

        var periodogram = new Periodogram(freqs.Select(f => 1.0 / f).ToArray(), freqs, thAov, thPdm, powerLs);

        return new Result(
            n0, n0raw, baseline, nErrFixed,
            pAov, pPdm, pLs,
            adoptedP, confidence, consensusNote,
            fm.Amplitude, fm.MeanMag, fm.EpochMaxLightJd,
            fm.R21, fm.R31, fm.Phi21, fm.Phi31,
            pErr, pErrRescaled, redChi2, nOut4,
            fap, fapSingle, significant, nEff, opt.FapThreshold,
            periodogram, fm, jd, mag, err);
    }

    // ---------------------------------------------------------------------------------
    // Period-search methods
    // ---------------------------------------------------------------------------------

    /// <summary>Design matrix row count p = 2*nharm+1; columns [1, cos k, sin k], k=1..nharm.</summary>
    private static double[][] Design(double[] t, double f, int nharm)
    {
        int n = t.Length, p = 2 * nharm + 1;
        var a = new double[n][];
        for (int i = 0; i < n; i++)
        {
            var row = new double[p];
            row[0] = 1.0;
            double baseAng = 2.0 * Math.PI * f * t[i];
            for (int k = 1; k <= nharm; k++)
            {
                double ph = baseAng * k;
                row[2 * k - 1] = Math.Cos(ph);
                row[2 * k] = Math.Sin(ph);
            }
            a[i] = row;
        }
        return a;
    }

    /// <summary>Weighted least squares via weighted normal equations (AᵀWA)c = AᵀWy; returns the
    /// weighted residual sum of squares Σ w·(y−ŷ)² and the coefficients. Design is ≤ n×13 and
    /// well-conditioned (Fourier basis), so normal equations reproduce NumPy's lstsq RSS to
    /// floating tolerance.</summary>
    private static (double Rss, double[] Coef) WlsRss(double[][] a, double[] y, double[] w)
    {
        int n = a.Length, p = a[0].Length;
        var ata = new double[p][];
        for (int r = 0; r < p; r++) ata[r] = new double[p];
        var aty = new double[p];
        for (int i = 0; i < n; i++)
        {
            var row = a[i]; double wi = w[i], wyi = wi * y[i];
            for (int r = 0; r < p; r++)
            {
                double wr = wi * row[r];
                aty[r] += row[r] * wyi;
                var atar = ata[r];
                for (int c = r; c < p; c++) atar[c] += wr * row[c];
            }
        }
        for (int r = 0; r < p; r++) for (int c = 0; c < r; c++) ata[r][c] = ata[c][r];  // symmetrize

        var coef = SolveSpd(ata, aty);

        double rss = 0;
        for (int i = 0; i < n; i++)
        {
            var row = a[i]; double yhat = 0;
            for (int r = 0; r < p; r++) yhat += row[r] * coef[r];
            double d = y[i] - yhat;
            rss += w[i] * d * d;
        }
        return (rss, coef);
    }

    /// <summary>Weighted RSS of the constant (weighted-mean) model: Σ w·(y − ȳ_w)².</summary>
    private static double ConstModelRss(double[] y, double[] w)
    {
        double sw = 0, swy = 0;
        for (int i = 0; i < y.Length; i++) { sw += w[i]; swy += w[i] * y[i]; }
        double mean = swy / sw;
        double rss = 0;
        for (int i = 0; i < y.Length; i++) { double d = y[i] - mean; rss += w[i] * d * d; }
        return rss;
    }

    /// <summary>mhAoV over a frequency grid. With opt (the full search grid) the frequencies are spread
    /// over several cores; without it (RefinePeak's small local grids) it runs sequentially.</summary>
    private static double[] MhaovPeriodogram(double[] t, double[] y, double[] err, double[] freqs, int nharm, Options? opt = null)
    {
        var w = new double[t.Length];
        for (int i = 0; i < t.Length; i++) w[i] = 1.0 / (err[i] * err[i]);
        int n = t.Length, p = 2 * nharm + 1;
        double rss0 = ConstModelRss(y, w);
        double norm = (double)(n - p) / (p - 1);
        var theta = new double[freqs.Length];
        void One(int i)
        {
            var (rss, _) = WlsRss(Design(t, freqs[i], nharm), y, w);
            theta[i] = rss > 0 ? norm * (rss0 - rss) / rss : 0.0;
        }
        if (opt is not null) ParFor(freqs.Length, opt, "AoV periodogram", One);
        else for (int i = 0; i < freqs.Length; i++) One(i);
        return theta;
    }

    private static double[] LombScarglePeriodogram(double[] t, double[] y, double[] err, double[] freqs, int nterms, Options opt)
    {
        var w = new double[t.Length];
        for (int i = 0; i < t.Length; i++) w[i] = 1.0 / (err[i] * err[i]);
        double rss0 = ConstModelRss(y, w);
        var power = new double[freqs.Length];
        ParFor(freqs.Length, opt, "Lomb-Scargle periodogram", i =>
        {
            var (rss, _) = WlsRss(Design(t, freqs[i], nterms), y, w);
            power[i] = rss0 > 0 ? (rss0 - rss) / rss0 : 0.0;
        });
        return power;
    }

    private static double[] PdmPeriodogram(double[] t, double[] y, double[] freqs, int nbins, Options opt)
    {
        double var = SampleVariance(y);
        var edges = new double[nbins + 1];
        for (int b = 0; b <= nbins; b++) edges[b] = (double)b / nbins;
        var theta = new double[freqs.Length];
        ParFor(freqs.Length, opt, "PDM periodogram", i =>
        {
            double f = freqs[i];
            // bin assignment == np.digitize(ph, edges)-1, with idx==nbins clamped to nbins-1
            var binVals = new List<double>[nbins];
            for (int b = 0; b < nbins; b++) binVals[b] = new List<double>();
            for (int k = 0; k < t.Length; k++)
            {
                double ph = Mod1(t[k] * f);
                int idx = DigitizeRight(edges, ph) - 1;
                if (idx == nbins) idx = nbins - 1;
                if (idx < 0) idx = 0;
                binVals[idx].Add(y[k]);
            }
            double num = 0; int dof = 0;
            for (int b = 0; b < nbins; b++)
            {
                var yb = binVals[b];
                if (yb.Count > 1) { num += (yb.Count - 1) * SampleVariance(yb); dof += yb.Count - 1; }
            }
            theta[i] = (dof > 0 && var > 0) ? (num / dof) / var : double.NaN;
        });
        return theta;
    }

    /// <summary>Parabolic refinement of the mhAoV peak around frequency f0 (± span·df grid).</summary>
    private static double RefinePeak(double[] t, double[] y, double[] err, double f0, double df, int nharm, int span = 30)
    {
        int m = 2 * span + 1;
        double a0 = f0 - span * df, step = df;   // linspace(f0-span*df, f0+span*df, m) has step df
        var fine = new List<double>(m);
        for (int i = 0; i < m; i++) { double f = a0 + i * step; if (f > 0) fine.Add(f); }
        var fineArr = fine.ToArray();
        var th = MhaovPeriodogram(t, y, err, fineArr, nharm);
        int k = ArgMax(th);
        if (k > 0 && k < fineArr.Length - 1)
        {
            double y0 = th[k - 1], y1 = th[k], y2 = th[k + 1];
            double denom = y0 - 2 * y1 + y2;
            double shift = denom != 0 ? 0.5 * (y0 - y2) / denom : 0.0;
            return fineArr[k] + shift * (fineArr[1] - fineArr[0]);
        }
        return fineArr[k];
    }

    // ---------------------------------------------------------------------------------
    // Fourier light-curve model
    // ---------------------------------------------------------------------------------
    private static FourierModel FourierFit(double[] t, double[] y, double[] err, double period, int nharm)
    {
        double f = 1.0 / period;
        var w = new double[t.Length];
        for (int i = 0; i < t.Length; i++) w[i] = 1.0 / (err[i] * err[i]);
        var (_, coef) = WlsRss(Design(t, f, nharm), y, w);

        double a0 = coef[0];
        var ak = new double[nharm]; var phik = new double[nharm];
        for (int k = 0; k < nharm; k++)
        {
            double a = coef[2 * k + 1], b = coef[2 * k + 2];
            ak[k] = Math.Sqrt(a * a + b * b);
            phik[k] = Math.Atan2(-b, a);     // m = a0 + Σ Ak cos(2π k f t + φk)
        }

        // sample one cycle: ph = linspace(0,1,2000,endpoint=False)
        const int ns = 2000;
        double mn = double.PositiveInfinity, mx = double.NegativeInfinity; int argmin = 0;
        for (int s = 0; s < ns; s++)
        {
            double ph = (double)s / ns, val = a0;
            for (int k = 0; k < nharm; k++) val += ak[k] * Math.Cos(2 * Math.PI * (k + 1) * ph + phik[k]);
            if (val < mn) { mn = val; argmin = s; }
            if (val > mx) mx = val;
        }
        double amp = mx - mn;
        double phMaxlight = (double)argmin / ns;      // brightest => minimum magnitude
        // The model's phase is f·t with t in absolute JD, so phase 0 is at JD 0, NOT at the first
        // observation. The first maximum on or after the first observation is the first t ≥ tmin
        // with f·t ≡ phMaxlight (mod 1). (Adding phMaxlight·P to tmin, as before, put the epoch at
        // an arbitrary phase that changed with the 6th decimal of the period.)
        double tMin = t.Min();
        double cyc = Math.Ceiling(f * tMin - phMaxlight);
        double t0 = (cyc + phMaxlight) / f;

        double r21 = ak[1] / ak[0], r31 = ak[2] / ak[0];
        double phi21 = Mod2Pi(phik[1] - 2 * phik[0]);
        double phi31 = Mod2Pi(phik[2] - 3 * phik[0]);
        return new FourierModel(a0, amp, a0, t0, r21, r31, phi21, phi31, coef, nharm);
    }

    /// <summary>Evaluate the fitted Fourier model at arbitrary times.</summary>
    public static double[] ModelCurve(double[] tEval, double[] coef, double period, int nharm)
    {
        double f = 1.0 / period;
        var a = Design(tEval, f, nharm);
        var outv = new double[tEval.Length];
        for (int i = 0; i < tEval.Length; i++)
        {
            double v = 0; var row = a[i];
            for (int r = 0; r < coef.Length; r++) v += row[r] * coef[r];
            outv[i] = v;
        }
        return outv;
    }

    // ---------------------------------------------------------------------------------
    // Consensus adoption
    // ---------------------------------------------------------------------------------
    private static (double Period, string Confidence, string Note) RobustAdopt(
        double pAov, double pPdm, double pLs, DoublingPolicy policy)
    {
        string[] names = { "AoV", "PDM", "LS" };
        double[] vals = { pAov, pPdm, pLs };

        static double Rel(double a, double b) => Math.Abs(a / b - 1.0);
        static bool IsDouble(double a, double b)
        {
            double lo = Math.Min(a, b), hi = Math.Max(a, b);
            return Math.Abs(hi / (2.0 * lo) - 1.0) < 0.06;
        }

        const double TOL = 0.012;
        var pairs = new List<(int, int)>();
        for (int i = 0; i < 3; i++) for (int j = i + 1; j < 3; j++) if (Rel(vals[i], vals[j]) < TOL) pairs.Add((i, j));
        var agree = new SortedSet<int>();
        foreach (var (i, j) in pairs) { agree.Add(i); agree.Add(j); }

        if (pairs.Count == 3)
            return (pAov, "HIGH", "all three methods agree");

        if (agree.Count >= 2)
        {
            var grp = agree.ToArray();
            var gnames = grp.Select(k => names[k]).ToArray();
            double gval = Median(grp.Select(k => vals[k]).ToArray());
            int outIdx = Enumerable.Range(0, 3).First(k => !agree.Contains(k));
            double ov = vals[outIdx];
            if (IsDouble(gval, ov))
            {
                if (gval < ov)
                {
                    // agreeing group = the shorter (fundamental); outlier = the 2× alias
                    if (policy == DoublingPolicy.Orbital)
                        return (ov, "MED",
                            $"eclipsing-binary mode: adopted the longer (orbital) period {ov:F5} d; {string.Join("+", gnames)}={gval:F5} is the half-period");
                    // Fundamental (unchanged) and None both keep the agreeing shorter group
                    double adoptedIn = gnames.Contains("AoV") ? pAov : gval;
                    return (adoptedIn, "MED",
                        $"{string.Join("+", gnames)} agree on the fundamental; {names[outIdx]}={ov:F5} is the 2x alias");
                }
                // agreeing group = the longer (2×); outlier = the shorter
                if (policy == DoublingPolicy.Orbital)
                    return (gval, "MED",
                        $"eclipsing-binary mode: adopted the longer (orbital) period {gval:F5} d; {names[outIdx]}={ov:F5} is the half-period");
                if (policy == DoublingPolicy.None)
                    return (gval, "MED",
                        $"{string.Join("+", gnames)} agree on {gval:F5} d; {names[outIdx]}={ov:F5} is the half-period (no fundamental/orbital adjustment applied)");
                // Fundamental (unchanged): second-guess to the shorter RRab fundamental
                return (ov, "LOW",
                    $"alias ambiguity: {string.Join("+", gnames)}={gval:F5} (2x) vs {names[outIdx]}={ov:F5}; adopted shorter (RRab fundamental) - VISUAL REVIEW");
            }
            double adopted = gnames.Contains("AoV") ? pAov : gval;
            return (adopted, "MED", $"{string.Join("+", gnames)} agree; {names[outIdx]}={ov:F5} is the outlier");
        }

        // no pair agrees
        double s = vals.Min();
        int doubleCount = vals.Where(v => v > 1.4 * s).Count(v => IsDouble(v, s));
        if (doubleCount >= 1)
        {
            if (policy == DoublingPolicy.Orbital)
                return (2.0 * s, "LOW",
                    $"double-alias pattern (AoV={pAov:F5} PDM={pPdm:F5} LS={pLs:F5}); eclipsing-binary mode adopted 2x the shortest - VISUAL REVIEW");
            // Fundamental (unchanged) and None adopt the shortest
            return (s, "LOW",
                $"double-alias pattern (AoV={pAov:F5} PDM={pPdm:F5} LS={pLs:F5}); adopted shortest - VISUAL REVIEW");
        }
        return (pAov, "LOW",
            $"no method consensus (AoV={pAov:F5} PDM={pPdm:F5} LS={pLs:F5}) - VISUAL REVIEW");
    }

    // ---------------------------------------------------------------------------------
    // Bootstrap period uncertainty
    // ---------------------------------------------------------------------------------
    private static double Bootstrap(double[] jd, double[] mag, double[] errS, double adoptedP, double df, Options opt)
    {
        var rng = new Random(opt.RandomSeed);
        int n = jd.Length;
        var boot = new double[opt.BootstrapN];
        // Draw every resample's indices first, in the same order as the original sequential loop,
        // so the result is identical however many cores then compute the resamples.
        var draws = new int[opt.BootstrapN][];
        for (int b = 0; b < opt.BootstrapN; b++)
        {
            var d = new int[n];
            for (int i = 0; i < n; i++) d[i] = rng.Next(n);
            draws[b] = d;
        }
        ParFor(opt.BootstrapN, opt, "Period uncertainty (bootstrap)", b =>
        {
            var bj = new double[n]; var bm = new double[n]; var be = new double[n];
            var d = draws[b];
            for (int i = 0; i < n; i++) { int idx = d[i]; bj[i] = jd[idx]; bm[i] = mag[idx]; be[i] = errS[idx]; }
            boot[b] = 1.0 / RefinePeak(bj, bm, be, 1.0 / adoptedP, df, opt.NHarmAov);
        });
        return StdDev(boot);
    }

    // ---------------------------------------------------------------------------------
    // F-distribution survival (for the AoV significance / false-alarm probability)
    // ---------------------------------------------------------------------------------

    /// <summary>Upper-tail P(F > x) for the F-distribution with (d1, d2) dof, via the regularized
    /// incomplete beta function: SF(x) = I_{d2/(d2+d1·x)}(d2/2, d1/2). Returns 1 (not significant)
    /// for non-positive x or bad dof.</summary>
    private static double FSurvival(double x, int d1, int d2)
    {
        if (!(x > 0) || d1 <= 0 || d2 <= 0) return 1.0;
        double xx = d2 / (d2 + (double)d1 * x);
        return RegBetaI(xx, d2 / 2.0, d1 / 2.0);
    }

    /// <summary>Regularized incomplete beta I_x(a,b) (Numerical Recipes, continued fraction).</summary>
    private static double RegBetaI(double x, double a, double b)
    {
        if (x <= 0.0) return 0.0;
        if (x >= 1.0) return 1.0;
        double bt = Math.Exp(GammaLn(a + b) - GammaLn(a) - GammaLn(b)
                             + a * Math.Log(x) + b * Math.Log(1.0 - x));
        return x < (a + 1.0) / (a + b + 2.0)
            ? bt * Betacf(x, a, b) / a
            : 1.0 - bt * Betacf(1.0 - x, b, a) / b;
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

    private static double GammaLn(double xx)
    {
        double[] cof = { 76.18009172947146, -86.50532032941677, 24.01409824083091,
                         -1.231739572450155, 0.1208650973866179e-2, -0.5395239384953e-5 };
        double x = xx, y = xx;
        double tmp = x + 5.5;
        tmp -= (x + 0.5) * Math.Log(tmp);
        double ser = 1.000000000190015;
        for (int j = 0; j < 6; j++) { y += 1.0; ser += cof[j] / y; }
        return -tmp + Math.Log(2.5066282746310005 * ser / x);
    }

    // ---------------------------------------------------------------------------------
    // Small numeric helpers
    // ---------------------------------------------------------------------------------

    /// <summary>Solve a symmetric positive-definite system M·x = b (Cholesky; falls back to
    /// partial-pivot Gaussian elimination if M is not quite SPD).</summary>
    private static double[] SolveSpd(double[][] m, double[] b)
    {
        int p = b.Length;
        var l = new double[p][];
        for (int i = 0; i < p; i++) l[i] = new double[p];
        bool spd = true;
        for (int i = 0; i < p && spd; i++)
        {
            for (int j = 0; j <= i; j++)
            {
                double sum = m[i][j];
                for (int k = 0; k < j; k++) sum -= l[i][k] * l[j][k];
                if (i == j)
                {
                    if (sum <= 0) { spd = false; break; }
                    l[i][j] = Math.Sqrt(sum);
                }
                else l[i][j] = sum / l[j][j];
            }
        }
        if (spd)
        {
            var yv = new double[p];
            for (int i = 0; i < p; i++)
            {
                double sum = b[i];
                for (int k = 0; k < i; k++) sum -= l[i][k] * yv[k];
                yv[i] = sum / l[i][i];
            }
            var x = new double[p];
            for (int i = p - 1; i >= 0; i--)
            {
                double sum = yv[i];
                for (int k = i + 1; k < p; k++) sum -= l[k][i] * x[k];
                x[i] = sum / l[i][i];
            }
            return x;
        }
        return SolveGauss(m, b);
    }

    private static double[] SolveGauss(double[][] mIn, double[] bIn)
    {
        int p = bIn.Length;
        var a = new double[p][];
        for (int i = 0; i < p; i++) { a[i] = (double[])mIn[i].Clone(); }
        var b = (double[])bIn.Clone();
        for (int col = 0; col < p; col++)
        {
            int piv = col; double best = Math.Abs(a[col][col]);
            for (int r = col + 1; r < p; r++) if (Math.Abs(a[r][col]) > best) { best = Math.Abs(a[r][col]); piv = r; }
            if (piv != col) { (a[piv], a[col]) = (a[col], a[piv]); (b[piv], b[col]) = (b[col], b[piv]); }
            double d = a[col][col];
            for (int r = col + 1; r < p; r++)
            {
                double factor = a[r][col] / d;
                if (factor == 0) continue;
                for (int c = col; c < p; c++) a[r][c] -= factor * a[col][c];
                b[r] -= factor * b[col];
            }
        }
        var x = new double[p];
        for (int i = p - 1; i >= 0; i--)
        {
            double sum = b[i];
            for (int c = i + 1; c < p; c++) sum -= a[i][c] * x[c];
            x[i] = sum / a[i][i];
        }
        return x;
    }

    private static double Median(double[] v)
    {
        if (v.Length == 0) return double.NaN;
        var s = (double[])v.Clone();
        Array.Sort(s);
        int n = s.Length;
        return n % 2 == 1 ? s[n / 2] : 0.5 * (s[n / 2 - 1] + s[n / 2]);
    }

    private static double SampleVariance(IReadOnlyList<double> v)
    {
        int n = v.Count;
        if (n < 2) return 0.0;
        double mean = 0; for (int i = 0; i < n; i++) mean += v[i]; mean /= n;
        double s = 0; for (int i = 0; i < n; i++) { double d = v[i] - mean; s += d * d; }
        return s / (n - 1);   // ddof=1
    }

    private static double StdDev(double[] v)
    {
        int n = v.Length;
        if (n < 2) return 0.0;
        double mean = 0; for (int i = 0; i < n; i++) mean += v[i]; mean /= n;
        double s = 0; for (int i = 0; i < n; i++) { double d = v[i] - mean; s += d * d; }
        return Math.Sqrt(s / (n - 1));
    }

    private static int ArgMax(double[] v)
    {
        int k = 0; double best = double.NegativeInfinity;
        for (int i = 0; i < v.Length; i++) if (v[i] > best) { best = v[i]; k = i; }
        return k;
    }

    private static int ArgMinIgnoreNaN(double[] v)
    {
        int k = -1; double best = double.PositiveInfinity;
        for (int i = 0; i < v.Length; i++) if (!double.IsNaN(v[i]) && v[i] < best) { best = v[i]; k = i; }
        return k < 0 ? 0 : k;
    }

    /// <summary>Positive floating remainder modulo 1 (matches NumPy's % for the phase fold).</summary>
    private static double Mod1(double x) { double r = x - Math.Floor(x); return r; }

    private static double Mod2Pi(double x) { double tp = 2 * Math.PI; double r = x % tp; return r < 0 ? r + tp : r; }

    /// <summary>np.digitize(x, edges) with right=False: number of edges &lt;= x ... actually the
    /// index i with edges[i-1] &lt;= x &lt; edges[i]. Implemented as searchsorted(edges, x, 'right').</summary>
    private static int DigitizeRight(double[] edges, double x)
    {
        int lo = 0, hi = edges.Length;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (x < edges[mid]) hi = mid; else lo = mid + 1; }
        return lo;
    }
}
