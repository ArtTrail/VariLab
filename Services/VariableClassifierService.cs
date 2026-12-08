using System;
using System.Collections.Generic;
using System.Linq;

namespace VariLab.Services;

/// <summary>
/// Issue #69 — heuristic light-curve classification to SUGGEST the variable type and the analysis
/// mode (preset / target type / extra analyzes). Deterministic period–amplitude–shape rules drawn
/// from the standard GCVS/VSX type definitions and the RR Lyrae / Cepheid Fourier-parameter
/// literature (Simon &amp; Lee 1981; Simon &amp; Teays 1982; Kovács &amp; Kupi 2007; Morgan et al. 2007 for
/// RRab vs RRc in R21/φ21; Skarka 2014 for RR Lyrae amplitudes).
///
/// Shape features come from the fitted Fourier model:
///  • rise fraction — the fraction of the cycle spent brightening (minimum → maximum light).
///    RRab ≈ 0.10–0.25, Cepheids ≈ 0.25–0.4, RRc ≈ 0.35–0.45, eclipsing/ellipsoidal ≈ 0.5.
///  • R21 — harmonic amplitude ratio; near-sinusoidal curves (RRc, contact binaries) have small R21.
///  • flat-maximum fraction — the fraction of the cycle within 10% of the amplitude of maximum light;
///    a long flat maximum with narrow minima is the signature of a detached eclipsing binary (EA).
///  • unequal alternate minima — the curve folded at 2P is fitted, and differing depths of the two
///    halves mean the true (orbital) period is 2P.
/// Amplitude limits assume V or a similar visual band; in R/I the amplitudes are smaller.
/// The result is a suggestion the user can override, with the reasons shown.
/// </summary>
public static class VariableClassifierService
{
    public sealed record Classification(
        string TypeName, string Confidence, IReadOnlyList<string> Reasons,
        string SuggestedPreset, string SuggestedTargetType, IReadOnlyList<string> SuggestedAnalyzes,
        double RiseFraction, double FlatMaxFraction, double AlternateMinimaDiff);

    // Preset / target-type names used by the Period Analysis tab.
    public const string PresetRR = "RR Lyrae", PresetDsct = "δ Scuti", PresetCep = "Cepheid",
                        PresetEB = "Eclipsing binary", PresetLong = "Long-period";
    public const string TypePulsator = "Pulsator", TypeEB = "Eclipsing binary", TypeOther = "Other",
                        TypeAperiodic = "Irregular / aperiodic";

    public static Classification Classify(PeriodAnalysisService.Result r, AperiodicAnalysisService.Result? aperiodic = null,
                                          string? filter = null)
    {
        var reasons = new List<string>();
        var analyzes = new List<string>();
        double P = r.AdoptedPeriodD, A = r.Amplitude;
        var (rise, flat, faintHalf) = ShapeFeatures(r.Model, P);
        double altDiff = AlternateMinima(r.Jd, r.Mag, r.Err, P);
        bool redBand = filter is not null && (filter.StartsWith("R", StringComparison.OrdinalIgnoreCase) ||
                                              filter.StartsWith("I", StringComparison.OrdinalIgnoreCase) ||
                                              filter.Equals("SR", StringComparison.OrdinalIgnoreCase) ||
                                              filter.Equals("SI", StringComparison.OrdinalIgnoreCase));
        double aScale = redBand ? 0.7 : 1.0;   // RR Lyrae / Cepheid amplitudes in R ≈ 0.7 × V
        if (redBand) reasons.Add($"Filter {filter}: amplitude limits scaled by 0.7 (amplitudes are smaller in red bands).");

        Classification Make(string type, string conf, string preset, string ttype) =>
            new(type, conf, reasons, preset, ttype, analyzes, rise, flat, altDiff);

        // ---- 1. no significant period ----
        if (!r.Significant)
        {
            reasons.Add(double.IsNaN(r.Fap)
                ? "No period search was run (Irregular / aperiodic target type)."
                : $"No significant period (false-alarm probability {MultiFrequencyService.Fmt(r.Fap)}).");
            if (aperiodic is not null)
            {
                if (!aperiodic.IsVariable)
                {
                    reasons.Add("The scatter is consistent with the measurement errors (χ² test).");
                    return Make("Constant / not detected as variable", "MED", "", TypeAperiodic);
                }
                reasons.Add($"Variable beyond the errors (intrinsic σ ≈ {aperiodic.IntrinsicSigma:0.000} mag).");
                if (aperiodic.Events.Any(e => e.Kind.StartsWith("Outburst"))) { reasons.Add("Discrete brightenings flagged: eruptive / cataclysmic (e.g. dwarf nova) behavior."); return Make("Eruptive / cataclysmic (outbursts)", "LOW", "", TypeAperiodic); }
                if (aperiodic.Events.Any(e => e.Kind.StartsWith("Fade"))) { reasons.Add("Discrete fades flagged: R CrB-type or YSO dimming behavior."); return Make("Fading (R CrB-type / YSO dipper)", "LOW", "", TypeAperiodic); }
                return Make("Irregular (L) / semiregular", "LOW", "", TypeAperiodic);
            }
            analyzes.Add("Run the Irregular / aperiodic analysis.");
            return Make("No significant period — irregular or non-variable", "LOW", "", TypeAperiodic);
        }

        reasons.Add($"Period {P:0.######} d, amplitude {A:0.000} mag, rise fraction {rise:0.00}, R21 {r.R21:0.00}.");

        // ---- 2. detached eclipsing binary: long flat maximum, narrow minima ----
        // (rise time is undefined on a flat maximum, so it is not used here)
        if (flat >= 0.45 && faintHalf <= 0.25)
        {
            reasons.Add($"Flat maximum for {flat * 100:0}% of the cycle, fainter than mid-light for only {faintHalf * 100:0}%: narrow eclipses.");
            if (altDiff > 0.15) { reasons.Add("Alternate minima differ in depth at 2P: the orbital period is 2P."); }
            reasons.Add("A finder often locks onto half the orbital period for eclipsing binaries; Eclipsing binary mode keeps the longer (orbital) period.");
            return Make("Eclipsing binary (EA, detached)", "MED", PresetEB, TypeEB);
        }

        // ---- 2a. the curve repeats twice per period: the period found is 2× the true one ----
        // A dominant 2nd harmonic means two humps per cycle. If the two halves are IDENTICAL and
        // each half is ASYMMETRIC (fast rise), it is a pulsator caught at twice its period — e.g.
        // when the true period lies below the Min period searched, so the search could only find
        // 2P. (An eclipsing/ellipsoidal binary at its orbital period has symmetric halves; a
        // contact binary usually also has slightly unequal minima.)
        if (r.R21 > 1.2)
        {
            var (halvesDiffer, halfRise) = HalfPeriodShape(r.Model, P);
            if (halvesDiffer < 0.08 && halfRise <= 0.42)
            {
                double ph = P / 2;
                double pMinSearched = r.Periodogram?.Periods is { Length: > 0 } ps ? ps.Min() : 0;
                reasons.Add($"The light curve repeats twice per period: both halves match (difference {halvesDiffer * 100:0}% of the amplitude) and each rises fast (rise fraction {halfRise:0.00}).");
                reasons.Add($"So the period found ({P:0.######} d) is twice the true one: P ≈ {ph:0.######} d" +
                            (ph < pMinSearched * 0.999 ? $", which is below the Min period searched ({pMinSearched:0.###} d), so the search could not find it." : "."));
                string preset = ph < 0.2 ? PresetDsct : ph <= 1.1 ? PresetRR : PresetCep;
                string type = ph < 0.2 ? "δ Scuti / short-period pulsator" : ph <= 1.1 ? "RR Lyrae" : "Cepheid";
                return Make($"{type} at P ≈ {ph:0.####} d (the period found is 2× the true period)", "MED", preset, TypePulsator);
            }
        }

        // ---- 2b. second harmonic dominates → two minima per cycle at THIS period (EW/ELL) ----
        if (r.R21 > 1.2)
        {
            reasons.Add($"The second harmonic dominates (R21 = {r.R21:0.00}): two minima per cycle, i.e. an eclipsing/ellipsoidal binary at its orbital period.");
            return Make(P < 1.0 ? "Eclipsing binary (EW, contact)" : "Eclipsing / ellipsoidal binary (EB/ELL)", "MED", PresetEB, TypeEB);
        }

        // ---- 3. alternate minima differ → orbital period is 2P (EB / ellipsoidal) ----
        if (altDiff > 0.25 && rise >= 0.4)
        {
            reasons.Add("The two halves of the 2P fold have different minimum depths: consistent with an eclipsing binary whose orbital period is 2P.");
            return Make(P < 0.5 ? "Eclipsing binary (EW, contact) — orbital period 2P" : "Eclipsing binary (EB/EW) — orbital period 2P", "MED", PresetEB, TypeEB);
        }

        // ---- 4. by period range ----
        if (P < 0.2)
        {
            if (rise >= 0.45 && A < 0.8 && r.R21 < 0.15)
            {
                reasons.Add("Symmetric, near-sinusoidal: could be a contact binary at half its orbital period; check the 2P fold.");
                analyzes.Add("Look at the 2× period fold for unequal minima.");
            }
            analyzes.Add("Run Multi-frequency (prewhitening): δ Scuti / SX Phe stars are often multiperiodic.");
            if (A >= 0.3 * aScale) { reasons.Add("Short period with large amplitude: high-amplitude δ Scuti (HADS) / SX Phe."); return Make("δ Scuti (HADS) / SX Phe", "MED", PresetDsct, TypePulsator); }
            reasons.Add("Short period with small amplitude: low-amplitude δ Scuti (or γ Dor if the period is near 0.3 d).");
            return Make("δ Scuti (low amplitude)", "LOW", PresetDsct, TypePulsator);
        }

        if (P <= 1.1)
        {
            bool rrabShape = rise <= 0.32 && r.R21 >= 0.3;
            bool sinusoidal = r.R21 < 0.25;
            if (rrabShape && P >= 0.35 && A >= 0.3 * aScale && A <= 1.8 * aScale)
            {
                reasons.Add("Fast rise, slow decline, strong harmonics (R21 ≥ 0.3): fundamental-mode RR Lyrae.");
                analyzes.Add("Check the Blazhko result (it runs automatically for RR Lyrae): about half of RRab stars are Blazhko-modulated.");
                if (P > 1.0) reasons.Add("P > 1.0 d overlaps the short-period Type II Cepheids (BL Her); long-period RRab exist but are rare.");
                return Make("RR Lyrae, fundamental mode (RRab)", P >= 0.4 && P <= 0.9 ? "HIGH" : "MED", PresetRR, TypePulsator);
            }
            // Long-period / low-amplitude RRab (e.g. Oosterhoff II, or amplitude diluted by blending in a
            // crowded field) have rounder light curves: rise up to ~0.4 and R21 down to ~0.2. RRc
            // essentially never exceed ~0.45 d, so an asymmetric curve above that is still an RRab.
            if (P >= 0.43 && rise <= 0.42 && r.R21 >= 0.2 && A >= 0.15 * aScale && A <= 1.8 * aScale)
            {
                reasons.Add("Asymmetric light curve above 0.43 d with moderate harmonics: fundamental-mode RR Lyrae (rounder than typical, as for long-period RRab or a blended/diluted amplitude).");
                analyzes.Add("Check the Blazhko result (it runs automatically for RR Lyrae): about half of RRab stars are Blazhko-modulated.");
                if (P > 1.0) reasons.Add("P > 1.0 d overlaps the short-period Type II Cepheids (BL Her).");
                return Make("RR Lyrae, fundamental mode (RRab)", "MED", PresetRR, TypePulsator);
            }
            if (sinusoidal && P >= 0.2 && P < 0.5 && A >= 0.15 * aScale && A <= 0.8 * aScale)
            {
                if (rise >= 0.47)
                {
                    reasons.Add("Near-sinusoidal and symmetric at 0.2–0.5 d: RRc and contact binaries (at half their orbital period) look alike here.");
                    analyzes.Add("Compare the 2× period fold: unequal alternate minima mean a contact binary.");
                    return Make("RR Lyrae, first overtone (RRc) — or contact binary (EW)", "LOW", PresetRR, TypePulsator);
                }
                reasons.Add("Near-sinusoidal, slightly asymmetric, 0.2–0.5 d: first-overtone RR Lyrae.");
                analyzes.Add("Check the Blazhko result (it runs automatically for RR Lyrae).");
                return Make("RR Lyrae, first overtone (RRc)", "MED", PresetRR, TypePulsator);
            }
            if (rise >= 0.45)
            {
                reasons.Add("Symmetric light curve: more like an eclipsing/ellipsoidal binary than a pulsator.");
                return Make("Eclipsing / ellipsoidal binary (EW/ELL)", "LOW", PresetEB, TypeEB);
            }
            reasons.Add("Period in the RR Lyrae range but the shape does not match RRab or RRc cleanly.");
            return Make("RR Lyrae? (shape ambiguous)", "LOW", PresetRR, TypePulsator);
        }

        if (P <= 50)
        {
            if (rise <= 0.42 && A >= 0.1 * aScale)
            {
                string sub = P < 4 ? "Type II Cepheid (BL Her) or anomalous Cepheid" : P < 20 ? "Cepheid (classical δ Cep or W Vir)" : "Cepheid (classical or W Vir / RV Tau)";
                reasons.Add("Asymmetric pulsation (rise faster than decline) at 1–50 d: Cepheid family.");
                return Make(sub, "MED", PresetCep, TypePulsator);
            }
            if (rise > 0.45)
            {
                reasons.Add("Symmetric light curve at 1–50 d: eclipsing, ellipsoidal or rotational (spotted) variable.");
                return Make("Eclipsing / ellipsoidal / rotational variable", "LOW", PresetEB, TypeEB);
            }
            return Make("Periodic variable, 1–50 d (type unclear)", "LOW", PresetCep, TypeOther);
        }

        // ---- long period ----
        if (A >= 2.5 * aScale) { reasons.Add("Period > 50 d and amplitude ≥ 2.5 mag: Mira."); return Make("Mira (M)", "MED", PresetLong, TypePulsator); }
        reasons.Add("Period > 50 d with modest amplitude: semiregular variable.");
        analyzes.Add("Semiregulars are often multiperiodic or irregular: try Multi-frequency and the aperiodic analysis.");
        return Make("Semiregular (SR)", "LOW", PresetLong, TypePulsator);
    }

    /// <summary>Rise fraction, flat-maximum fraction and the fraction of the cycle fainter than
    /// mid-light, from the Fourier model (mag: smaller = brighter).</summary>
    private static (double Rise, double FlatMax, double FaintHalf) ShapeFeatures(PeriodAnalysisService.FourierModel m, double period)
    {
        const int ns = 1000;
        var tt = Enumerable.Range(0, ns).Select(i => (double)i / ns * period).ToArray();
        var v = PeriodAnalysisService.ModelCurve(tt, m.Coef, period, m.NHarm);
        int iMax = 0, iMin = 0;              // iMax = maximum LIGHT (min mag); iMin = minimum light
        for (int i = 1; i < ns; i++) { if (v[i] < v[iMax]) iMax = i; if (v[i] > v[iMin]) iMin = i; }
        double rise = ((iMax - iMin) % ns + ns) % ns / (double)ns;   // from minimum light to maximum light
        double amp = v[iMin] - v[iMax];
        double flat = amp > 0 ? v.Count(x => x - v[iMax] <= 0.1 * amp) / (double)ns : 0;
        double mid = 0.5 * (v[iMin] + v[iMax]);
        double faintHalf = v.Count(x => x > mid) / (double)ns;
        return (rise, flat, faintHalf);
    }

    /// <summary>For a curve with two humps per period: how much the two halves differ (rms of
    /// v(φ) − v(φ+½), in units of the amplitude) and the rise fraction within one half.</summary>
    private static (double HalvesDiffer, double HalfRise) HalfPeriodShape(PeriodAnalysisService.FourierModel m, double period)
    {
        const int ns = 1000;
        var tt = Enumerable.Range(0, ns).Select(i => (double)i / ns * period).ToArray();
        var v = PeriodAnalysisService.ModelCurve(tt, m.Coef, period, m.NHarm);
        double amp = v.Max() - v.Min();
        if (!(amp > 0)) return (1, 0.5);
        double ss = 0;
        for (int i = 0; i < ns / 2; i++) { double d = v[i] - v[i + ns / 2]; ss += d * d; }
        double differ = Math.Sqrt(ss / (ns / 2)) / amp;
        // average the two halves, then rise fraction within one half-cycle
        var half = Enumerable.Range(0, ns / 2).Select(i => 0.5 * (v[i] + v[i + ns / 2])).ToArray();
        int hn = half.Length, iMax = 0, iMin = 0;
        for (int i = 1; i < hn; i++) { if (half[i] < half[iMax]) iMax = i; if (half[i] > half[iMin]) iMin = i; }
        double rise = ((iMax - iMin) % hn + hn) % hn / (double)hn;
        return (differ, rise);
    }

    /// <summary>Folds at 2P and compares the depths of the two minima (in units of the amplitude).
    /// ~0 for a pulsator (both halves identical); larger for an EB with unequal eclipses.</summary>
    private static double AlternateMinima(double[] jd, double[] mag, double[] err, double P)
    {
        try
        {
            if (jd.Length < 30) return 0;
            // Only meaningful when the data span several 2P cycles and cover the 2P phase well;
            // otherwise a 12-harmonic fit at 2P is unconstrained and its "minima" are artifacts.
            if (jd.Max() - jd.Min() < 4 * 2 * P) return 0;
            int covered = jd.Select(j => { double ph = (j / (2 * P)) % 1; if (ph < 0) ph += 1; return (int)(ph * 20); }).Distinct().Count();
            if (covered < 16) return 0;
            var (t, y, w, _, _) = MultiFrequencyService.Prepare(jd, mag, err);
            double f2 = 1.0 / (2 * P);
            int H = Math.Min(12, (t.Length - 5) / 3);
            if (H < 4) return 0;
            var h = Enumerable.Range(1, H).Select(k => k * f2).ToList();
            var c = MultiFrequencyService.LinearFit(t, y, w, h);
            const int ns = 1000;
            var v = new double[ns];
            for (int s = 0; s < ns; s++)
            {
                double ph = (double)s / ns, x = c[0];
                for (int k = 1; k <= H; k++) x += c[2 * k - 1] * Math.Cos(2 * Math.PI * k * ph) + c[2 * k] * Math.Sin(2 * Math.PI * k * ph);
                v[s] = x;
            }
            // faintest point in each half (offset so the global faintest sits in the first half)
            int g = Array.IndexOf(v, v.Max());
            double half1 = double.MinValue, half2 = double.MinValue;
            for (int s = 0; s < ns; s++)
            {
                int k = ((s - g + ns / 4) % ns + ns) % ns;
                if (k < ns / 2) half1 = Math.Max(half1, v[s]); else half2 = Math.Max(half2, v[s]);
            }
            double amp = v.Max() - v.Min();
            return amp > 0 ? Math.Abs(half1 - half2) / amp : 0;
        }
        catch { return 0; }
    }
}
