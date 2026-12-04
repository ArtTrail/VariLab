using System;
using System.Collections.Generic;
using System.Linq;

namespace VariLab.Services;

/// <summary>
/// Issue #68 — analysis branch for variables where a period search is meaningless: irregular (L),
/// semiregular, eruptive, cataclysmic (dwarf-nova outbursts), YSOs, R CrB-type fades.
///
///  • Variability detection — is the star variable beyond its measurement errors?
///      χ² of the light curve about its weighted mean, with its p-value; the intrinsic (excess)
///      scatter σ_int = sqrt(max(0, s² − ⟨σ²⟩)); and the von Neumann ratio η (mean square successive
///      difference / variance; η ≈ 2 for uncorrelated noise, η ≪ 2 for smooth, time-correlated
///      variability — von Neumann 1941; Sokolovsky et al. 2017).
///  • Characteristic timescale — first-order structure function SF(τ) = ⟨(m(t+τ) − m(t))²⟩ − 2⟨σ²⟩
///      in log-spaced lag bins (Simonetti et al. 1985), and the discrete autocorrelation function
///      (Edelson &amp; Krolik 1988). The timescale is where SF reaches half its plateau, and the ACF
///      e-folding lag.
///  • Outbursts / fades — points departing from the robust quiescent level by more than k robust σ
///      (combining the MAD scatter and the point's own error), grouped into events.
/// Reports descriptive statistics and a timescale instead of a Fourier model.
/// </summary>
public static class AperiodicAnalysisService
{
    public sealed record Options(double EventSigma = 5.0, int MinEventPoints = 2, double EventGapDays = 3.0,
                                 double VariableP = 0.001);

    public sealed record Event(string Kind, double StartJd, double EndJd, double PeakJd, double PeakDeltaMag, int NPoints);

    public sealed record Result(
        int NPoints, double BaselineDays,
        double WeightedMean, double Median, double Rms, double Mad,
        double Range5to95, double Brightest, double Faintest,
        double MeanError, double IntrinsicSigma,
        double Chi2Red, double PVariable, bool IsVariable, double VonNeumannEta,
        double SfTimescaleDays, double AcfEfoldDays, double SfPlateau,
        double[] SfLag, double[] SfValue, double[] AcfLag, double[] AcfValue,
        IReadOnlyList<Event> Events, double QuiescentLevel, double RobustSigma,
        string Verdict, IReadOnlyList<string> Notes,
        double[] Jd, double[] Mag);

    /// <summary>A variability timescale is meaningful only when the variation is correlated in time:
    /// von Neumann η clearly below 2 (≈ 2 = uncorrelated scatter).</summary>
    public static bool HasTimescale(double eta) => double.IsFinite(eta) && eta < 1.5;

    public static Result Analyze(IReadOnlyList<double> jdIn, IReadOnlyList<double> magIn, IReadOnlyList<double> errIn,
                                 Options? options = null)
    {
        var opt = options ?? new Options();
        var idx = Enumerable.Range(0, Math.Min(jdIn.Count, magIn.Count))
            .Where(i => double.IsFinite(jdIn[i]) && double.IsFinite(magIn[i])).OrderBy(i => jdIn[i]).ToArray();
        if (idx.Length < 10) throw new InvalidOperationException($"Too few usable points ({idx.Length}).");
        var jd = idx.Select(i => jdIn[i]).ToArray();
        var m = idx.Select(i => magIn[i]).ToArray();
        var e0 = idx.Select(i => i < errIn.Count ? errIn[i] : double.NaN).ToArray();
        var good = e0.Where(v => double.IsFinite(v) && v > 0).ToArray();
        double medErr = good.Length > 0 ? NumericsShared.Median(good) : 0.01;
        var e = e0.Select(v => double.IsFinite(v) && v > 0 ? v : medErr).ToArray();
        int n = m.Length;
        double T = jd[^1] - jd[0];
        var notes = new List<string>();

        // ---- descriptive statistics ----
        double sw = e.Sum(v => 1 / (v * v));
        double wmean = m.Select((v, i) => v / (e[i] * e[i])).Sum() / sw;
        double mean = m.Average();
        double s2 = m.Sum(v => (v - mean) * (v - mean)) / (n - 1);
        double rms = Math.Sqrt(s2);
        double median = NumericsShared.Median(m);
        double mad = 1.4826 * NumericsShared.Mad(m);
        var sorted = m.OrderBy(v => v).ToArray();
        double Pct(double p) { double pos = p * (n - 1); int lo = (int)Math.Floor(pos); int hi = Math.Min(n - 1, lo + 1); return sorted[lo] + (pos - lo) * (sorted[hi] - sorted[lo]); }
        double range = Pct(0.95) - Pct(0.05);
        double meanErr2 = e.Average(v => v * v);
        double sigInt = Math.Sqrt(Math.Max(0, s2 - meanErr2));

        // ---- χ² variability test ----
        double chi2 = m.Select((v, i) => (v - wmean) * (v - wmean) / (e[i] * e[i])).Sum();
        double chi2r = chi2 / (n - 1);
        double pVar = NumericsShared.ChiSquareSurvival(chi2, n - 1);
        bool variable = pVar < opt.VariableP;
        if (variable && chi2r < 3 && sigInt < 2 * Math.Sqrt(meanErr2))
            notes.Add("Formally variable, but the excess scatter is small compared with the errors. Underestimated photometric errors produce the same signature; compare with a check star before concluding.");

        // ---- von Neumann ratio ----
        double msd = 0; for (int i = 1; i < n; i++) msd += (m[i] - m[i - 1]) * (m[i] - m[i - 1]);
        msd /= (n - 1);
        double eta = s2 > 0 ? msd / s2 : double.NaN;

        // ---- structure function (log-spaced lags) ----
        var (sfLag, sfVal) = StructureFunction(jd, m, e, meanErr2);
        // Plateau: the median SF at the longest lags (upper third, log-spaced), where a stationary
        // process has saturated. The sample variance under-estimates it for red-noise variability
        // on a finite baseline, which would bias the timescale low.
        double plateau = 2 * sigInt * sigInt;
        if (sfVal.Length >= 6)
        {
            var tail = sfVal.Skip(sfVal.Length * 2 / 3).ToArray();
            double sfPlat = NumericsShared.Median(tail);
            if (sfPlat > 0) plateau = Math.Max(plateau, sfPlat);
        }
        double sfTau = double.NaN;
        if (sfVal.Length >= 3 && plateau > 0)
        {
            // first lag where SF reaches half the plateau (log-interpolated)
            for (int k = 0; k < sfVal.Length; k++)
            {
                if (sfVal[k] >= 0.5 * plateau)
                {
                    if (k == 0) { sfTau = sfLag[0]; if (HasTimescale(eta)) notes.Add("The structure function is already at half its plateau at the shortest sampled lag: the timescale is at or below the sampling interval."); }
                    else
                    {
                        double f = (0.5 * plateau - sfVal[k - 1]) / (sfVal[k] - sfVal[k - 1]);
                        sfTau = Math.Exp(Math.Log(sfLag[k - 1]) + f * (Math.Log(sfLag[k]) - Math.Log(sfLag[k - 1])));
                    }
                    break;
                }
            }
            if (double.IsNaN(sfTau)) notes.Add("The structure function never reaches half its plateau: the variability timescale is longer than the baseline.");
            else if (T < 10 * sfTau) notes.Add("Timescales from a light curve shorter than ~10x the timescale are biased low; treat the value as a lower-limit-like estimate.");
        }

        // ---- discrete autocorrelation function (Edelson & Krolik), linear lag bins ----
        var (acfLag, acfVal) = Dacf(jd, m, e, T, meanErr2, s2);
        double acfE = double.NaN;
        for (int k = 0; k < acfVal.Length; k++)
            if (acfVal[k] < 1.0 / Math.E)
            {
                if (k == 0) acfE = acfLag[0];
                else { double f = (acfVal[k - 1] - 1 / Math.E) / (acfVal[k - 1] - acfVal[k]); acfE = acfLag[k - 1] + f * (acfLag[k] - acfLag[k - 1]); }
                break;
            }

        // ---- outbursts / fades ----
        double q = median;                        // quiescent level (robust)
        double robustSigma = mad;
        var events = new List<Event>();
        var flagged = new List<(int i, int sign)>();
        for (int i = 0; i < n; i++)
        {
            double sig = Math.Sqrt(robustSigma * robustSigma + e[i] * e[i]);
            double d = m[i] - q;
            if (Math.Abs(d) > opt.EventSigma * sig) flagged.Add((i, Math.Sign(d)));
        }
        int a = 0;
        while (a < flagged.Count)
        {
            int b = a;
            while (b + 1 < flagged.Count && flagged[b + 1].sign == flagged[a].sign &&
                   jd[flagged[b + 1].i] - jd[flagged[b].i] <= opt.EventGapDays) b++;
            int cnt = b - a + 1;
            if (cnt >= opt.MinEventPoints)
            {
                var members = flagged.Skip(a).Take(cnt).Select(x => x.i).ToList();
                int peak = flagged[a].sign < 0 ? members.OrderBy(i => m[i]).First() : members.OrderByDescending(i => m[i]).First();
                events.Add(new Event(flagged[a].sign < 0 ? "Outburst (brightening)" : "Fade (dimming)",
                    jd[members.First()], jd[members.Last()], jd[peak], m[peak] - q, cnt));
            }
            a = b + 1;
        }
        // A robust-σ outlier test is meaningless when the star varies all the time (MAD ~ range):
        if (events.Count == 0 && variable && range > 6 * robustSigma)
            notes.Add("Large-amplitude variability with no discrete events: consistent with continuous (e.g. semiregular/irregular) variation rather than outbursts.");

        string verdict;
        if (!variable)
            verdict = $"Not significantly variable (χ²/dof = {chi2r:0.00}, p = {MultiFrequencyService.Fmt(pVar)}); scatter is consistent with the errors.";
        else
        {
            // With η near 2 the excess scatter is uncorrelated from point to point (e.g. night-to-night
            // offsets or underestimated errors): there is no variability timescale to measure, and the
            // structure function's "half plateau at the shortest lag" would read as a meaningless ≈ 0 h.
            string ts = !HasTimescale(eta) ? "no measurable timescale (the extra scatter is uncorrelated from point to point)"
                      : double.IsFinite(sfTau) ? $"characteristic timescale ≈ {Fmt(sfTau)} (structure function)" : "timescale longer than the baseline";
            string ev = events.Count == 0 ? "" : $"; {events.Count(x => x.Kind.StartsWith("Outburst"))} outburst(s), {events.Count(x => x.Kind.StartsWith("Fade"))} fade(s) flagged";
            verdict = $"Variable (χ²/dof = {chi2r:0.0}, p = {MultiFrequencyService.Fmt(pVar)}), intrinsic σ ≈ {sigInt:0.000} mag, 5–95% range {range:0.000} mag; {ts}{ev}.";
        }

        return new Result(n, T, wmean, median, rms, mad, range, sorted[0], sorted[^1], Math.Sqrt(meanErr2), sigInt,
            chi2r, pVar, variable, eta, sfTau, acfE, plateau, sfLag, sfVal, acfLag, acfVal, events, q, robustSigma,
            verdict, notes, jd, m);
    }

    private static string Fmt(double days) => days < 1 ? $"{days * 24:0.#} h" : $"{days:0.#} d";

    private static (double[] Lag, double[] Sf) StructureFunction(double[] jd, double[] m, double[] e, double meanErr2)
    {
        int n = jd.Length;
        double T = jd[^1] - jd[0];
        double minLag = double.MaxValue;
        for (int i = 1; i < n; i++) { double d = jd[i] - jd[i - 1]; if (d > 0 && d < minLag) minLag = d; }
        if (!(minLag < T)) return (Array.Empty<double>(), Array.Empty<double>());
        int nb = 25;
        double l0 = Math.Log(minLag), l1 = Math.Log(T);
        var sum = new double[nb]; var cnt = new int[nb]; var lagSum = new double[nb];
        // cap pair count for very large data sets: stride the inner loop
        int stride = n > 3000 ? (int)Math.Ceiling(n / 3000.0) : 1;
        for (int i = 0; i < n; i += stride)
            for (int j = i + 1; j < n; j++)
            {
                double lag = jd[j] - jd[i];
                if (lag <= 0) continue;
                int b = (int)((Math.Log(lag) - l0) / (l1 - l0) * nb);
                if (b < 0 || b >= nb) continue;
                double d = m[j] - m[i];
                sum[b] += d * d; cnt[b]++; lagSum[b] += lag;
            }
        var lags = new List<double>(); var vals = new List<double>();
        for (int b = 0; b < nb; b++)
            if (cnt[b] >= 10) { lags.Add(lagSum[b] / cnt[b]); vals.Add(Math.Max(0, sum[b] / cnt[b] - 2 * meanErr2)); }
        return (lags.ToArray(), vals.ToArray());
    }

    private static (double[] Lag, double[] Acf) Dacf(double[] jd, double[] m, double[] e, double T, double meanErr2, double s2)
    {
        int n = jd.Length;
        double mean = m.Average();
        double denom = Math.Max(1e-12, s2 - meanErr2);
        if (s2 - meanErr2 <= 0) return (Array.Empty<double>(), Array.Empty<double>());
        int nb = 30;
        double maxLag = T / 2;
        var sum = new double[nb]; var cnt = new int[nb];
        int stride = n > 3000 ? (int)Math.Ceiling(n / 3000.0) : 1;
        for (int i = 0; i < n; i += stride)
            for (int j = i + 1; j < n; j++)
            {
                double lag = jd[j] - jd[i];
                if (lag > maxLag) break;
                int b = (int)(lag / maxLag * nb);
                if (b >= nb) continue;
                sum[b] += (m[i] - mean) * (m[j] - mean) / denom; cnt[b]++;
            }
        var lags = new List<double>(); var vals = new List<double>();
        for (int b = 0; b < nb; b++) if (cnt[b] >= 10) { lags.Add((b + 0.5) * maxLag / nb); vals.Add(sum[b] / cnt[b]); }
        return (lags.ToArray(), vals.ToArray());
    }
}
