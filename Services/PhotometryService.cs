using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace VariLab.Services;

public enum PhotometryMode { Aperture, PsfFit }

/// <summary>
/// Multi-frame differential photometry: given a target sky position and a Stone-method
/// comparison-star ensemble, extracts a calibrated light curve from a folder of
/// pre-calibrated, plate-solved FITS frames.
///
/// Pipeline (per exotic-proto's PHOTOMETRY_ROADMAP.md section 2):
///   1. Fix one aperture/annulus size from the reference (first) frame's measured FWHM —
///      a size that adapts per-frame would inject spurious flux changes into the light curve.
///   2. Per frame: WCS-project target + each comp star to pixel, fixed-aperture photometry.
///   3. Per comp: target_mag_i = comp_mag_i − 2.5·log10(target_flux / comp_flux_i).
///   4. Per-comp bias removal: each comp's catalog magnitude may come from a different
///      source (GSPC/APASS/G→V/VSP) with its own small systematic offset relative to the
///      others. That offset is constant across the run, not per-frame noise, so it is
///      estimated once (each comp's median implied-target-magnitude vs. the ensemble grand
///      median) and subtracted before combining — otherwise it inflates the reported error.
///   5. Ensemble-combine bias-corrected estimates via weighted median (weight = comp SNR).
///   6. Sigma-clip outlier frames (3σ, 2 passes).
/// </summary>
public static class PhotometryService
{
    // Real plate-solve drift for this class of data is well under this. RefineCentroid is a
    // flux-weighted centroid over its whole search window, so if a bright neighbor's PSF falls
    // inside that window — confirmed in a dense cluster field, where a Gaia source ~2.2 mag
    // brighter only 4.4" from the target pulled the centroid onto itself in ~65% of frames,
    // producing a bogus, ~1.6 mag-brighter light curve — the far more luminous neighbor can
    // dominate the weighted sum and drag the centroid most of the way onto it. A refined
    // position that's moved further than this from its WCS-projected starting point is far
    // more likely sitting on a different star than legitimately refined, so it's rejected
    // rather than trusted.
    private const double MaxCentroidDriftPx = 6.0;

    // A neighbor close enough to bias the target's own reference-frame FWHM measurement
    // without pulling the centroid past MaxCentroidDriftPx (so the guard above doesn't catch
    // it) can still blend into a fixed aperture sized from that inflated FWHM — confirmed on a
    // real case (KELT-8, a G=11.79 neighbor 9" away): target FWHM measured 11.0px vs. the comp
    // ensemble's clean 4.6-5.5px, and the resulting oversized aperture (sized from the target's
    // own inflated value) captured enough of the neighbor's flux to bias the light curve
    // ~0.17 mag bright. Comps are chosen to be isolated (Stone method's isolation check), so
    // their FWHM is a more trustworthy basis for aperture sizing than a single measurement
    // taken directly on the target — see the reference-frame sizing step below, which now
    // prefers the comp ensemble's median FWHM. This ratio is the threshold for a non-blocking
    // warning when the target's own FWHM still looks anomalously large relative to that
    // trustworthy comp baseline (case above was ~2.2x; comfortably below that to catch milder
    // contamination too, without flagging ordinary measurement noise).
    private const double FwhmMismatchWarningRatio = 1.5;

    public record CompStarRef(double Ra, double Dec, double? CatalogMag, string Label);

    public record FramePoint(
        string  FileName,
        double  Jd,
        double? Airmass,
        double  TargetMag,
        double  TargetMagErr,
        double  TargetFlux,
        double  TargetSnr,
        int     NCompsUsed,
        bool    Rejected,
        string? RejectReason,
        string? PierSide = null,
        bool    ExcludedFromTransit = false);

    public record PhotometryResult(
        List<FramePoint> Points,
        string            StatusMessage,
        double            ApertureRadiusPx,
        double            AnnulusInnerPx,
        double            AnnulusOuterPx,
        IReadOnlyDictionary<string, List<PerCompPoint>>? PerCompSeries = null,
        List<PerCompPoint>? TargetSeries = null,
        string? NearbyStarWarning = null,
        double? SizingFwhmPx = null,
        string? ApertureSizingNote = null,
        string? SkyEstimatorNote = null);

    /// <summary>One star's own per-frame diagnostic snapshot — for a comp star, the same
    /// bias-corrected magnitude estimate that feeds the weighted-median combination in Pass 2
    /// (kept instead of discarded); for the target, the same values as the main light curve
    /// point for that frame. Flux/PeakAdu/Background come for free from the aperture-photometry
    /// call already being made; FwhmX/FwhmY/Fwhm are an extra per-frame moment measurement
    /// (PsfService.Measure, a cheap fixed-window calculation, not an iterative fit) taken only
    /// for this diagnostic — none of the main pipeline (aperture sizing, target magnitude,
    /// ensemble combination) reads them. FwhmX/FwhmY (not just the isotropic mean) matter
    /// specifically because differential chromatic refraction elongates a PSF along one
    /// direction rather than broadening it symmetrically — a directional effect an averaged
    /// FWHM would wash out. Always exported (see ResultsViewModel) — this is what's used when
    /// investigating a suspected systematic, e.g. whether a light curve's drift tracks a
    /// position-dependent PSF elongation rather than a real magnitude change.</summary>
    public record PerCompPoint(
        double  Jd, double? Airmass, double Mag, double Weight,
        double  Flux, double PeakAdu, double Background,
        double? FwhmX, double? FwhmY, double? Fwhm);

    // ── Issue #72: aperture/annulus sizing ───────────────────────────────────────────────
    // Auto (the default, unchanged since v1.0): aperture = 1.7 x the comp ensemble's median
    // reference-frame FWHM, sky annulus = 3x / 5x FWHM, with the long-standing clamps.
    public const double DefaultApertureMultiplier = 1.7;
    public const double DefaultAnnulusInnerFwhm   = 3.0;
    public const double DefaultAnnulusOuterFwhm   = 5.0;

    /// <summary>Issue #72 — how the aperture and sky annulus are sized. <c>Manual = false</c> is the
    /// original automatic sizing, byte-for-byte. Manual sets the aperture to
    /// <see cref="Multiplier"/> x reference FWHM; the annulus either follows the aperture at the
    /// same proportions Auto uses (inner 3/1.7, outer 5/1.7 of the aperture radius) or, with
    /// <see cref="AnnulusFollows"/> off, uses <see cref="AnnulusInnerX"/>/<see cref="AnnulusOuterX"/>
    /// as multiples of the aperture radius. The annulus following the aperture is deliberate:
    /// enlarging the aperture inside a fixed annulus was measured to make a drifting light curve
    /// WORSE (the aperture's wings crowd the annulus), while scaling both together fixed it.
    /// Manual at 1.7 with the annulus following reproduces Auto (except Auto's tighter 30/45/70 px
    /// caps, which manual relaxes to 60/150/220 px for heavily defocused data).</summary>
    public sealed record ApertureSizing(
        bool   Manual         = false,
        double Multiplier     = DefaultApertureMultiplier,
        bool   AnnulusFollows = true,
        double AnnulusInnerX  = DefaultAnnulusInnerFwhm / DefaultApertureMultiplier,
        double AnnulusOuterX  = DefaultAnnulusOuterFwhm / DefaultApertureMultiplier)
    {
        public static readonly ApertureSizing Auto = new();

        public double EffectiveInnerX => AnnulusFollows ? DefaultAnnulusInnerFwhm / DefaultApertureMultiplier : AnnulusInnerX;
        public double EffectiveOuterX => AnnulusFollows ? DefaultAnnulusOuterFwhm / DefaultApertureMultiplier : AnnulusOuterX;

        /// <summary>Short human-readable label for logs, notes and reports.</summary>
        public string Describe() => !Manual
            ? "Auto (1.7x FWHM)"
            : AnnulusFollows
                ? $"Manual {Multiplier.ToString("0.##", CultureInfo.InvariantCulture)}x FWHM, annulus follows aperture"
                : $"Manual {Multiplier.ToString("0.##", CultureInfo.InvariantCulture)}x FWHM, annulus " +
                  $"{AnnulusInnerX.ToString("0.##", CultureInfo.InvariantCulture)}-{AnnulusOuterX.ToString("0.##", CultureInfo.InvariantCulture)}x aperture";
    }

    /// <summary>Issue #72 — the aperture radius and annulus radii (px) for a given reference FWHM.
    /// <paramref name="sizingFwhm"/> null (no star measurable on the reference frame) falls back to
    /// the historic fixed 8/14/22 px in Auto; Manual then scales from a nominal FWHM of 8/1.7 px so
    /// the multiplier still means the same thing relative to that fallback.</summary>
    public static (double Aperture, double AnnulusInner, double AnnulusOuter) ComputeApertureSizes(
        double? sizingFwhm, ApertureSizing? sizing)
    {
        sizing ??= ApertureSizing.Auto;
        if (!sizing.Manual)
        {
            if (sizingFwhm is not > 0) return (8.0, 14.0, 22.0);
            double ap = Math.Clamp(DefaultApertureMultiplier * sizingFwhm.Value, 3.0, 30.0);
            double ai = Math.Clamp(DefaultAnnulusInnerFwhm * sizingFwhm.Value, ap + 2, 45.0);
            double ao = Math.Clamp(DefaultAnnulusOuterFwhm * sizingFwhm.Value, ai + 4, 70.0);
            return (ap, ai, ao);
        }
        double fwhm = sizingFwhm is > 0 ? sizingFwhm.Value : 8.0 / DefaultApertureMultiplier;
        double mult = Math.Clamp(sizing.Multiplier, 0.3, 6.0);
        double r    = Math.Clamp(mult * fwhm, 2.0, 60.0);
        double inX  = Math.Max(1.0, sizing.EffectiveInnerX);
        double outX = Math.Max(inX, sizing.EffectiveOuterX);
        double rin  = inX * r, rout = outX * r;
        // Following the aperture, the annulus never comes closer to the star than Auto's 3-5 x FWHM:
        // a small aperture (e.g. 1 x FWHM) would otherwise pull the annulus in to ~1.8-2.9 x FWHM,
        // inside the star's own wings (and, in a cluster, more cluster light), biasing the sky high.
        // Larger apertures still scale the annulus outward with them, as measured to work best.
        if (sizing.AnnulusFollows)
        {
            rin  = Math.Max(rin,  DefaultAnnulusInnerFwhm * fwhm);
            rout = Math.Max(rout, DefaultAnnulusOuterFwhm * fwhm);
        }
        rin  = Math.Clamp(rin, r + 2, 150.0);
        rout = Math.Clamp(rout, rin + 4, 220.0);
        return (r, rin, rout);
    }

    /// <summary>One comp's raw magnitude estimate for one frame, before bias correction.</summary>
    private record CompEstimate(
        int CompIndex, double Mag, double Weight,
        double Flux, double PeakAdu, double Background,
        double? FwhmX, double? FwhmY, double? Fwhm);

    /// <summary>Raw per-frame photometry, before ensemble bias correction/combination.</summary>
    private record RawFrame(
        string  FileName,
        double  Jd,
        double? Airmass,
        double  TargetFlux,
        double  TargetSnr,
        double  TargetPeakAdu,
        double  TargetBackground,
        double? TargetFwhmX,
        double? TargetFwhmY,
        double? TargetFwhm,
        List<CompEstimate>? Estimates,   // null if rejected
        string? RejectReason,
        string? PierSide = null);

    public static async Task<PhotometryResult> RunAsync(
        string                      inputDirectory,
        double                      targetRa,
        double                      targetDec,
        IReadOnlyList<CompStarRef>  comps,
        PhotometryMode              mode            = PhotometryMode.Aperture,
        IProgress<string>?          progress        = null,
        CancellationToken           ct              = default,
        IReadOnlyList<(double Ra, double Dec)>? targetNeighbors = null,
        ApertureSizing?             apertureSizing  = null)
    {
        // Issue #64 — frames the user excluded in the Field Viewer are skipped.
        var files = FrameExclusionService.FindIncludedFits(inputDirectory);
        int excludedCount = FitsHeaderService.FindAllFits(inputDirectory).Length - files.Length;
        if (excludedCount > 0)
        {
            progress?.Report($"Skipping {excludedCount} frame(s) excluded in the Field Viewer.");
            SessionLogService.Write($"[Photometry] {excludedCount} frame(s) excluded by the user are skipped.");
        }
        if (files.Length == 0)
            return new PhotometryResult([], excludedCount > 0
                ? "✗  Every frame in the input directory is excluded (Field Viewer)."
                : "✗  No FITS files found in the input directory.", 0, 0, 0);
        if (comps.Count == 0)
            return new PhotometryResult([], "✗  No comparison stars — run Comp Stars first.", 0, 0, 0);

        return mode == PhotometryMode.PsfFit
            ? await RunPsfFitAsync(inputDirectory, targetRa, targetDec, comps, files, progress, ct, targetNeighbors)
            : await RunApertureAsync(targetRa, targetDec, comps, files, progress, ct, apertureSizing);
    }

    /// <summary>What the Aperture Preview draws: the reference frame (the first frame not
    /// excluded, the same one a run sizes from), the FWHM a run would size from, and the target's
    /// and each comp's centroided pixel position on that frame.</summary>
    public sealed record ApertureReference(
        string FramePath, float[,] Pixels, WcsService.WcsInfo Wcs, double? SizingFwhm,
        double PixelScaleArcsec, (double X, double Y) Target,
        IReadOnlyList<(string Label, double X, double Y)> Comps);

    /// <summary>Loads the <see cref="ApertureReference"/> for the Aperture Preview. Positions are
    /// centroided exactly as a run does (8 px search, rejected if it drifts more than 6 px).
    /// Null if there is no frame, no plate solution or no readable pixels.</summary>
    public static async Task<ApertureReference?> LoadApertureReferenceAsync(
        string inputDirectory, double targetRa, double targetDec, IReadOnlyList<CompStarRef> comps,
        CancellationToken ct = default)
    {
        var files = FrameExclusionService.FindIncludedFits(inputDirectory);
        if (files.Length == 0) return null;
        var (fwhm, _, _, _) = await MeasureReferenceFwhmAsync(targetRa, targetDec, comps, files, null, ct);
        var hdr = SafeReadHeader(files[0]);
        var wcs = hdr is null ? null : WcsService.ReadWcs(hdr);
        var img = await Task.Run(() => PsfService.ReadFitsPixels(files[0]), ct);
        if (wcs is null || img is null) return null;

        (double X, double Y)? Locate(double ra, double dec)
        {
            var p = WcsService.SkyToPixel(wcs, ra, dec);
            if (p is null) return null;
            var (cx, cy) = PsfService.RefineCentroid(img, p.Value.X, p.Value.Y, 8.0);
            return Distance(p.Value.X, p.Value.Y, cx, cy) > MaxCentroidDriftPx ? (p.Value.X, p.Value.Y) : (cx, cy);
        }
        var t = Locate(targetRa, targetDec);
        if (t is null) return null;
        var compPos = new List<(string, double, double)>();
        foreach (var c in comps)
            if (Locate(c.Ra, c.Dec) is { } cp) compPos.Add((c.Label, cp.X, cp.Y));

        var a = WcsService.PixelToSky(wcs, t.Value.X, t.Value.Y);
        var b = WcsService.PixelToSky(wcs, t.Value.X + 100, t.Value.Y);
        double scale = Math.Sqrt(Math.Pow((b.Ra - a.Ra) * Math.Cos(a.Dec * Math.PI / 180), 2) + Math.Pow(b.Dec - a.Dec, 2)) * 3600 / 100;
        return new ApertureReference(files[0], img, wcs, fwhm, scale, t.Value, compPos);
    }

    /// <summary>Measures the reference (first) frame's comp-median FWHM (falling back to the
    /// target's own) used to size the aperture, and the nearby-star warning. Shared by a normal
    /// Aperture run and the Aperture Sweep (issue #73) so both size from the same FWHM.</summary>
    private static async Task<(double? SizingFwhm, string? NearbyStarWarning, bool ClippedMeanSky, string? SkyNote)> MeasureReferenceFwhmAsync(
        double targetRa, double targetDec, IReadOnlyList<CompStarRef> comps, string[] files,
        IProgress<string>? progress, CancellationToken ct)
    {
        double? sizingFwhm = null;
        string? nearbyStarWarning = null;
        progress?.Report("⟳  Measuring reference FWHM…");

        string refPath = files[0];
        var refHdr = SafeReadHeader(refPath);
        var refWcs = refHdr is null ? null : WcsService.ReadWcs(refHdr);
        var refImg = await Task.Run(() => PsfService.ReadFitsPixels(refPath), ct);

        if (refHdr != null && refWcs != null && refImg != null)
        {
            double sat  = PsfService.EstimateSaturation(refHdr);
            double gain = PsfService.GetGain(refHdr);
            double rn   = PsfService.GetReadNoise(refHdr);   // issue #33

            // Comp ensemble FWHM — comps are chosen to be isolated, clean point sources
            // (Stone method's isolation check), so their FWHM is a more trustworthy basis for
            // sizing the aperture than a single measurement taken directly on the target.
            var compFwhms = new List<double>();
            foreach (var comp in comps)
            {
                var cpx = WcsService.SkyToPixel(refWcs, comp.Ra, comp.Dec);
                if (cpx is null) continue;
                var (ccx, ccy) = PsfService.RefineCentroid(refImg, cpx.Value.X, cpx.Value.Y, 8.0);
                if (Distance(cpx.Value.X, cpx.Value.Y, ccx, ccy) > MaxCentroidDriftPx) continue;
                var cpsf = PsfService.Measure(refImg, (int)Math.Round(ccx), (int)Math.Round(ccy), sat, gain, rn);
                if (cpsf is { Success: true, FwhmMean: > 0 }) compFwhms.Add(cpsf.FwhmMean);
            }
            double? compMedianFwhm = compFwhms.Count > 0 ? Median(compFwhms) : null;

            // Target's own reference-frame FWHM — refine before measuring: Measure() does a
            // single-shot moment calculation around the given position with no re-centering
            // search of its own, so if this reference frame's own WCS solution is off by even
            // a couple of pixels, the FWHM it computes inherits that error. A fixed, generous
            // 8px search here is safe (no aperture size is known yet to derive it from) since
            // real plate-solve drift for this class of data has been observed well under that.
            double? targetFwhm = null;
            var tpx = WcsService.SkyToPixel(refWcs, targetRa, targetDec);
            if (tpx is not null)
            {
                var (rcx, rcy) = PsfService.RefineCentroid(refImg, tpx.Value.X, tpx.Value.Y, 8.0);
                bool driftedOntoWrongStar = Distance(tpx.Value.X, tpx.Value.Y, rcx, rcy) > MaxCentroidDriftPx;
                var psf = driftedOntoWrongStar
                    ? null
                    : PsfService.Measure(refImg, (int)Math.Round(rcx), (int)Math.Round(rcy), sat, gain, rn);
                if (psf is { Success: true, FwhmMean: > 0 }) targetFwhm = psf.FwhmMean;
            }

            // Comp median is the primary sizing basis; the target's own measurement is only a
            // fallback for the rare case no comp could be measured on this particular frame.
            sizingFwhm = compMedianFwhm ?? targetFwhm;

            // Always logged (regardless of whether the warning threshold is met) so a run can be
            // diagnosed after the fact — in particular, whether targetFwhm came back null (e.g.
            // the reference frame's own centroid refinement decided it drifted onto the neighbor
            // rather than the target, per the 6px check above) is otherwise invisible.
            SessionLogService.Write(
                $"[Photometry] Ref-frame FWHM check — target: {(targetFwhm is > 0 ? $"{targetFwhm:F2}px" : "n/a")}" +
                $"  |  comp median: {(compMedianFwhm is > 0 ? $"{compMedianFwhm:F2}px" : "n/a")}" +
                $"  |  ratio: {(targetFwhm is > 0 && compMedianFwhm is > 0 ? $"{targetFwhm / compMedianFwhm:F2}" : "n/a")}");

            // Nearby-star flag: the target's own FWHM reading anomalously large relative to the
            // (trustworthy) comp baseline is the signature a close neighbor is blending into the
            // measurement — confirmed on the KELT-8 case cited above. Non-blocking — this is a
            // warning to go investigate, not a reason to stop the run.
            if (targetFwhm is > 0 && compMedianFwhm is > 0)
            {
                double ratio = targetFwhm.Value / compMedianFwhm.Value;
                if (ratio >= FwhmMismatchWarningRatio)
                {
                    nearbyStarWarning =
                        $"⚠ Target FWHM ({targetFwhm.Value:F1}px) is {ratio:F1}x the comp ensemble's " +
                        $"median ({compMedianFwhm.Value:F1}px) — possible nearby star blending into the " +
                        "aperture. Check the field for a close neighbor.";
                    SessionLogService.Write($"[Photometry] {nearbyStarWarning}");
                }
            }
        }

        // Sky estimator, decided ONCE per run from the reference frame (never per frame, so it can't
        // flip mid-run): the annulus median normally, a sigma-clipped mean when the sky is quantized.
        bool clippedMean = false;
        string? skyNote = null;
        if (refImg is not null && PsfService.IsSkyQuantized(refImg, out var spike))
        {
            clippedMean = true;
            skyNote = $"Sky estimator: clipped mean (quantized sky detected: {spike * 100:0}% of sky pixels share one value)";
            progress?.Report("Quantized sky background detected (very short / low-gain exposures) — using a clipped-mean sky.");
        }
        SessionLogService.Write(skyNote is not null
            ? $"[Photometry] {skyNote}"
            : "[Photometry] Sky estimator: annulus median (sky not quantized)");
        return (sizingFwhm, nearbyStarWarning, clippedMean, skyNote);
    }

    private static async Task<PhotometryResult> RunApertureAsync(
        double                      targetRa,
        double                      targetDec,
        IReadOnlyList<CompStarRef>  comps,
        string[]                    files,
        IProgress<string>?          progress,
        CancellationToken           ct,
        ApertureSizing?             apertureSizing = null)
    {
        // ── Fix one aperture/annulus size from the reference (first) frame ────
        // Sized from the comp ensemble's FWHM, not the target's own — see
        // FwhmMismatchWarningRatio above for why. Issue #72: the multiplier is user-settable
        // (Manual), Auto unchanged.
        var (sizingFwhm, nearbyStarWarning, clippedMeanSky, skyNote) = await MeasureReferenceFwhmAsync(targetRa, targetDec, comps, files, progress, ct);
        apertureSizing ??= ApertureSizing.Auto;
        var (apertureRadiusPx, annulusInnerPx, annulusOuterPx) = ComputeApertureSizes(sizingFwhm, apertureSizing);
        string sizingNote = $"Aperture sizing: {apertureSizing.Describe()}" +
            (sizingFwhm is > 0 ? $"; reference FWHM {sizingFwhm.Value.ToString("F2", CultureInfo.InvariantCulture)} px" : "; reference FWHM n/a");
        SessionLogService.Write($"[Photometry] {sizingNote}");

        progress?.Report($"Aperture: {apertureRadiusPx:F1}px  |  Annulus: {annulusInnerPx:F1}-{annulusOuterPx:F1}px  |  {files.Length} frames");
        SessionLogService.Write($"[Photometry] Reference frame: {Path.GetFileName(files[0])}  |  Aperture: {apertureRadiusPx:F2}px  |  Annulus: {annulusInnerPx:F2}-{annulusOuterPx:F2}px");

        // ── Pass 1: raw per-comp estimates for every frame ─────────────────────
        // Each frame is processed independently (aperture/annulus size is already fixed above,
        // and results are only combined afterward in CombineAndBuildResult), so this is safe to
        // run across multiple cores at once — previously a strict one-frame-at-a-time loop, which
        // left every core but one idle for the whole run regardless of machine size. Written into
        // a pre-sized array (not a List) since concurrent writers can't safely share one List.
        // Capped well below core count by default: each frame's dominant cost is a large
        // synchronous pixel read (a full-size frame decodes to several hundred MB of doubles),
        // not the aperture/centroid math afterward, so this is really I/O-bound work wearing a
        // CPU-bound loop's clothes. Measured directly on real data (450-frame run, 24 logical
        // cores): MaxDegreeOfParallelism = cores-1 (23) thrashed disk I/O badly enough that it
        // was both SLOWER (671.4s) than a cap of 4 (371.5s) and made cancellation far worse
        // (13-33s latency, since ProcessFrameRaw can't abort a read that's already started, so
        // canceling has to wait for the slowest of however many concurrent reads are in
        // flight) — vs. 0.7-2.5s at a cap of 4, back in line with the old strictly-serial
        // loop's ~1.5s worst case. 4 wins on both throughput and responsiveness at once on THAT
        // machine/storage; don't assume it generalizes. Issue #47 — since disk medium and core
        // count vary a lot across the machines this app actually runs on, the cap is now a
        // user setting (Tools → Settings → Performance, default 4) rather than hardcoded.
        var fm = new FrameMeasure[files.Length];
        int completedFrames = 0;
        var parallelOptions = new ParallelOptions
        {
            CancellationToken      = ct,
            MaxDegreeOfParallelism = Math.Clamp(ConfigService.Current.MaxParallelWorkers, 1, Environment.ProcessorCount),
        };
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Length), parallelOptions, async (i, frameCt) =>
        {
            fm[i] = await Task.Run(() => ProcessFrameRawMulti(
                files[i], targetRa, targetDec, comps,
                [(apertureRadiusPx, annulusInnerPx, annulusOuterPx)], frameCt, clippedMeanSky, sizingFwhm), frameCt);
            int done = Interlocked.Increment(ref completedFrames);
            progress?.Report($"⟳  Frame {done}/{files.Length}: {Path.GetFileName(files[i])}");
        });
        var (chosen, posNote) = ChooseTargetPositions(fm);
        SessionLogService.Write($"[Photometry] {posNote}");

        return CombineAndBuildResult(chosen.Select(r => r[0]).ToList(), comps, apertureRadiusPx, annulusInnerPx, annulusOuterPx, nearbyStarWarning)
               with { SizingFwhmPx = sizingFwhm, ApertureSizingNote = $"{sizingNote}; {posNote}", SkyEstimatorNote = skyNote };
    }

    /// <summary>Issue #73 — Aperture Sweep: runs Aperture photometry on the same frames at several
    /// sizings in ONE pass over the data (each frame's pixels are read once and measured at every
    /// sizing), returning one full result per sizing in the order given. All sizings use the same
    /// reference-frame FWHM, so they differ only in aperture/annulus size.</summary>
    public static async Task<List<PhotometryResult>> RunApertureSweepAsync(
        string                       inputDirectory,
        double                       targetRa,
        double                       targetDec,
        IReadOnlyList<CompStarRef>   comps,
        IReadOnlyList<ApertureSizing> sizings,
        IProgress<string>?           progress = null,
        CancellationToken            ct       = default)
    {
        var files = FrameExclusionService.FindIncludedFits(inputDirectory);   // issue #64
        if (files.Length == 0 || comps.Count == 0 || sizings.Count == 0)
            return sizings.Select(_ => new PhotometryResult([],
                files.Length == 0 ? "✗  No FITS files found in the input directory." : "✗  No comparison stars — run Comp Stars first.",
                0, 0, 0)).ToList();

        var (sizingFwhm, nearbyStarWarning, clippedMeanSky, skyNote) = await MeasureReferenceFwhmAsync(targetRa, targetDec, comps, files, progress, ct);
        var sets = sizings.Select(z => ComputeApertureSizes(sizingFwhm, z)).ToList();
        SessionLogService.Write($"[Photometry] Aperture sweep: {sizings.Count} sizing(s), reference FWHM " +
            (sizingFwhm is > 0 ? $"{sizingFwhm.Value:F2}px" : "n/a") + ": " +
            string.Join("; ", sets.Select(t => $"{t.Aperture:F1}/{t.AnnulusInner:F1}-{t.AnnulusOuter:F1}px")));

        var fm = new FrameMeasure[files.Length];
        int completedFrames = 0;
        var parallelOptions = new ParallelOptions
        {
            CancellationToken      = ct,
            MaxDegreeOfParallelism = Math.Clamp(ConfigService.Current.MaxParallelWorkers, 1, Environment.ProcessorCount),
        };
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Length), parallelOptions, async (i, frameCt) =>
        {
            fm[i] = await Task.Run(() => ProcessFrameRawMulti(files[i], targetRa, targetDec, comps, sets, frameCt, clippedMeanSky, sizingFwhm), frameCt);
            int done = Interlocked.Increment(ref completedFrames);
            progress?.Report($"⟳  Sweep frame {done}/{files.Length}: {Path.GetFileName(files[i])}");
        });
        var (raw, posNote) = ChooseTargetPositions(fm);   // one choice for every sizing
        SessionLogService.Write($"[Photometry] Aperture sweep {posNote}");

        var results = new List<PhotometryResult>(sizings.Count);
        for (int k = 0; k < sizings.Count; k++)
        {
            var perSet = raw.Select(r => r[k]).ToList();
            var (ap, ai, ao) = sets[k];
            string note = $"Aperture sizing: {sizings[k].Describe()}; {posNote}";
            results.Add(CombineAndBuildResult(perSet, comps, ap, ai, ao, nearbyStarWarning)
                        with { SizingFwhmPx = sizingFwhm, ApertureSizingNote = note, SkyEstimatorNote = skyNote });
        }
        return results;
    }

    /// <summary>Pass 2, shared by both Aperture and PSF-fit modes: per-comp catalog-calibration
    /// bias removal, SNR-weighted-median combination, and sigma-clipping. Operates purely on
    /// <see cref="RawFrame"/>/<see cref="CompEstimate"/> values, so it doesn't care which
    /// engine measured the raw flux — aperture summing and PSF fitting both feed it the same
    /// shape of data.</summary>
    private static PhotometryResult CombineAndBuildResult(
        List<RawFrame> raw, IReadOnlyList<CompStarRef> comps,
        double apertureRadiusPx, double annulusInnerPx, double annulusOuterPx,
        string? nearbyStarWarning)
    {
        // ── Determine each comp's fixed catalog-calibration bias ──────────────
        // A comp's magnitude source (GSPC/APASS/G→V/VSP) can disagree with the others by a
        // roughly constant amount across the whole run — that's a calibration offset, not
        // per-frame noise, so it's removed once here rather than left to inflate the MAD below.
        int minSamples = Math.Max(3, raw.Count(f => f.Estimates is not null) / 4);
        var perCompMags = new Dictionary<int, List<double>>();
        foreach (var frame in raw)
        {
            if (frame.Estimates is null) continue;
            foreach (var e in frame.Estimates)
            {
                if (!perCompMags.TryGetValue(e.CompIndex, out var list))
                    perCompMags[e.CompIndex] = list = [];
                list.Add(e.Mag);
            }
        }

        var compMedians = perCompMags
            .Where(kv => kv.Value.Count >= minSamples)
            .ToDictionary(kv => kv.Key, kv => Median(kv.Value));

        double grandMedian = compMedians.Count > 0 ? Median(compMedians.Values.ToList()) : 0.0;
        var compOffsets = compMedians.ToDictionary(kv => kv.Key, kv => kv.Value - grandMedian);

        // ── Pass 2: bias-correct and combine ───────────────────────────────────
        var points = new List<FramePoint>(raw.Count);
        var perCompSeries = new Dictionary<int, List<PerCompPoint>>();
        var targetSeries = new List<PerCompPoint>();
        foreach (var frame in raw)
        {
            if (frame.Estimates is null)
            {
                points.Add(Reject(frame.FileName, frame.RejectReason ?? "unknown"));
                continue;
            }

            var corrected = frame.Estimates
                .Select(e => (Mag: e.Mag - compOffsets.GetValueOrDefault(e.CompIndex, 0.0), e.Weight))
                .ToList();

            for (int ei = 0; ei < frame.Estimates.Count; ei++)
            {
                var est = frame.Estimates[ei];
                if (!perCompSeries.TryGetValue(est.CompIndex, out var series))
                    perCompSeries[est.CompIndex] = series = new List<PerCompPoint>();
                series.Add(new PerCompPoint(frame.Jd, frame.Airmass, corrected[ei].Mag, corrected[ei].Weight,
                    est.Flux, est.PeakAdu, est.Background, est.FwhmX, est.FwhmY, est.Fwhm));
            }

            double targetMag = WeightedMedian(corrected);

            // Issue #28 — per-point uncertainty follows AAVSO/VPhot's ensemble formula
            //   Err = sqrt(scatter² + errsnr²)
            // (see the "Uncertainty estimates in ensemble photometry" VPhot discussion). The two
            // terms measure different, independent things and must be combined, not chosen between:
            //   • scatter (errcomp): the empirical disagreement AMONG the per-comp target-mag
            //     estimates for this frame (robust weighted MAD about their weighted median).
            //     This captures comp-to-comp systematics but is BLIND to the target's own photon
            //     noise, which is common-mode across every per-comp estimate in the frame (the same
            //     targetFlux feeds them all) and so cancels out of the scatter entirely.
            //   • errsnr: that missing photon/measurement term, 1.0857 / (S/N) mag. TargetSnr now
            //     includes read noise too (issue #33).
            // The old code reported EITHER scatter (≥2 comps) OR errsnr (1 comp), never both, which
            // under-reported the error on faint targets. With a single comp, scatter is 0 and this
            // reduces to the old 1.0857/SNR fallback, so that case is unchanged.
            //
            // Issue #46 — with exactly 2 comps, WeightedMad is degenerate: the weighted-median
            // algorithm (cumulative weight >= half the total) always resolves to the LOWER of two
            // equal-weight values, and MAD-of-those-two-deviations resolves the same way to 0 —
            // so it silently reports ~zero scatter regardless of how far apart the two comps
            // actually are. Verified directly (two comps 0.3 mag apart: WeightedMad reports the
            // floor 0.001, not 0.3) and by Monte Carlo (ratio to true uncertainty as low as 0.59).
            // Plain weighted standard deviation doesn't have this degeneracy and is far better
            // calibrated at N=2 (ratio 0.86-1.05 in the same tests); MAD stays in use for N>=3,
            // where it's already well-calibrated AND more robust to a genuine outlier comp.
            double errComp = corrected.Count switch
            {
                >= 3 => WeightedMad(corrected, targetMag),
                2    => WeightedStdDev(corrected),
                _    => 0.0,
            };
            double errSnr  = 1.0857 / Math.Max(1.0, frame.TargetSnr);
            double targetMagErr = Math.Sqrt(errComp * errComp + errSnr * errSnr);

            points.Add(new FramePoint(frame.FileName, frame.Jd, frame.Airmass, targetMag, targetMagErr,
                                       frame.TargetFlux, frame.TargetSnr, corrected.Count, false, null, frame.PierSide));

            targetSeries.Add(new PerCompPoint(frame.Jd, frame.Airmass, targetMag, frame.TargetSnr,
                frame.TargetFlux, frame.TargetPeakAdu, frame.TargetBackground,
                frame.TargetFwhmX, frame.TargetFwhmY, frame.TargetFwhm));
        }

        SigmaClip(points, sigma: 3.0, passes: 2);

        int nOk = points.Count(p => !p.Rejected);
        string msg = $"✓  {nOk}/{points.Count} frames used" +
                     (points.Count - nOk > 0 ? $"  ({points.Count - nOk} rejected)" : "") +
                     (nearbyStarWarning is not null ? $"   {nearbyStarWarning}" : "");

        var perCompByLabel = perCompSeries.ToDictionary(
            kv => comps[kv.Key].Label,
            kv => kv.Value);

        return new PhotometryResult(points, msg, apertureRadiusPx, annulusInnerPx, annulusOuterPx, perCompByLabel, targetSeries, nearbyStarWarning);
    }

    /// <summary>PSF-fit mode's Pass 1: invokes the bundled Python/Photutils engine ONCE for
    /// the whole dataset (not per-frame — matching how EXOTIC itself is invoked once for a
    /// whole reduction), reads its output CSV back into the same RawFrame/CompEstimate shape
    /// RunApertureAsync builds directly, then hands off to the identical, unmodified
    /// CombineAndBuildResult Pass 2. Aperture/annulus fields don't apply in this mode — 0 here
    /// signals "not applicable" to callers (ApertureRadiusPx etc. on PhotometryResult).</summary>
    private static async Task<PhotometryResult> RunPsfFitAsync(
        string                      inputDirectory,
        double                      targetRa,
        double                      targetDec,
        IReadOnlyList<CompStarRef>  comps,
        string[]                    files,
        IProgress<string>?          progress,
        CancellationToken           ct,
        IReadOnlyList<(double Ra, double Dec)>? targetNeighbors = null)
    {
        progress?.Report("⟳  Checking PSF-fit engine…");
        var runtime = await PsfEngineRuntimeService.ResolveAsync(ct);
        if (runtime is null)
        {
            return new PhotometryResult([],
                "✗  PSF-fit engine isn't set up yet — run PSF Engine Setup first (Photometry tab).",
                0, 0, 0);
        }

        string jobPath = Path.Combine(Path.GetTempPath(), $"varilab_psf_job_{Guid.NewGuid():N}.json");
        string csvPath = Path.Combine(Path.GetTempPath(), $"varilab_psf_out_{Guid.NewGuid():N}.csv");

        var targetNode = new JsonObject { ["ra"] = targetRa, ["dec"] = targetDec, ["label"] = "Target" };
        var compsArray = new JsonArray();
        foreach (var c in comps)
            compsArray.Add(new JsonObject
            {
                ["ra"] = c.Ra, ["dec"] = c.Dec,
                ["mag"] = c.CatalogMag ?? 0.0, ["label"] = c.Label,
            });

        var job = new JsonObject
        {
            ["input_dir"]   = inputDirectory,
            ["output_csv"]  = csvPath,
            ["target"]      = targetNode,
            ["comps"]       = compsArray,
            // Issue #35-adjacent — periodic ePSF rebuild interval (0 = single static ePSF).
            ["epsf_rebuild_interval"] = ConfigService.Current.EpsfRebuildInterval,
            // Issue #47 — user-configurable worker cap (default 4); see PhotometryService.cs's
            // Aperture-mode ParallelOptions for the fuller reasoning.
            ["max_parallel_workers"] = ConfigService.Current.MaxParallelWorkers,   // issue #42
            // Issue #64 — frame names excluded in the Field Viewer; the engine skips them.
            ["exclude_files"] = new JsonArray(FrameExclusionService.GetExcluded(inputDirectory)
                                    .Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
        };

        // #55 follow-up — pass the target's close neighbors already found by the comp-star Gaia
        // query so the engine seeds them directly and skips its own slow ESA-only re-query. Present
        // (even if empty) whenever comp selection's Gaia query ran; when null, the key is omitted
        // and the engine falls back to its own (timeout-bounded) find_target_neighbors lookup.
        if (targetNeighbors is not null)
        {
            var neighborArray = new JsonArray();
            foreach (var (nra, ndec) in targetNeighbors)
                neighborArray.Add(new JsonObject { ["ra"] = nra, ["dec"] = ndec });
            job["target_neighbors"] = neighborArray;
        }

        await File.WriteAllTextAsync(jobPath, job.ToJsonString(), ct);

        SessionLogService.Write($"[PsfFit] Job: {jobPath}  |  Output: {csvPath}  |  {files.Length} frames  |  {comps.Count} comps");
        progress?.Report($"⟳  Running PSF-fit engine on {files.Length} frames…");

        var psi = new ProcessStartInfo(runtime.PythonExePath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,       CreateNoWindow        = true,
        };
        psi.ArgumentList.Add(runtime.ScriptPath);
        psi.ArgumentList.Add(jobPath);

        // Issue #51-adjacent: on macOS this venv's SSL default CA path doesn't exist (needs
        // that Python's own "Install Certificates.command", never run for a bundled venv), so
        // any HTTPS call that doesn't explicitly pass a CA bundle (confirmed: astroquery's
        // Gaia TAP client, used for target-neighbor lookup) fails every time with a spurious
        // "self-signed certificate in certificate chain". Point it at the venv's own certifi
        // bundle explicitly rather than relying on each library's own SSL configuration.
        var cacertPath = PsfEngineRuntimeService.FindCertifiCacertPath();
        if (cacertPath != null)
            psi.EnvironmentVariables["SSL_CERT_FILE"] = cacertPath;

        // Issue #59: pin BLAS/OpenMP thread pools to one thread per worker PROCESS. Without this,
        // each of N PSF worker processes spins up one BLAS thread per core (N×cores threads),
        // whose reserved stacks/arenas exhausted system commit memory and OOM-killed runs on
        // many-core machines. Parallelism here comes from the worker processes, not threads. The
        // engine also sets these before importing numpy (belt-and-suspenders); set them here too
        // so it holds regardless of how the interpreter is launched.
        psi.EnvironmentVariables["OMP_NUM_THREADS"] = "1";
        psi.EnvironmentVariables["OPENBLAS_NUM_THREADS"] = "1";
        psi.EnvironmentVariables["MKL_NUM_THREADS"] = "1";
        psi.EnvironmentVariables["NUMEXPR_NUM_THREADS"] = "1";
        psi.EnvironmentVariables["VECLIB_MAXIMUM_THREADS"] = "1";

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Cannot start the PSF-fit engine process.");

        // WaitForExitAsync(ct) only stops *waiting* on cancellation — it does not touch the
        // child process itself, so without this the engine (and, once parallelized, its whole
        // worker pool) would keep running to completion in the background even after the user
        // cancels and the UI moves on, wasting CPU for however long was left and leaving the
        // process orphaned (Process.Dispose from `using` above doesn't kill it either).
        using var killOnCancel = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch { /* already exited between the check and the kill — fine */ }
        });

        var tail = new List<string>();

        // Surface a prominent warning if the engine had to SKIP the target-neighbor deblend
        // because its Gaia lookup failed or timed out (distinct from simply finding no neighbor).
        // When that happens a genuinely blended target is fit as an isolated star, quietly
        // degrading its PSF magnitude — the user should know, not discover it later from the log.
        string? deblendSkippedWarning = null;
        void WatchForDeblendSkip(string line)
        {
            if (deblendSkippedWarning is null &&
                (line.Contains("Gaia neighbor lookup failed", StringComparison.Ordinal) ||
                 line.Contains("Gaia neighbor lookup exceeded", StringComparison.Ordinal)))
            {
                deblendSkippedWarning =
                    "Could not check for a close neighbor of the target (the Gaia lookup failed), " +
                    "so it was fit as an isolated star. If this target has a close companion, its " +
                    "PSF magnitude may be unreliable — verify the comp-star Gaia query ran and that " +
                    "the PSF engine's astroquery dependency is installed.";
            }
        }

        try
        {
            var stdoutTask = DrainEngineOutputAsync(proc.StandardOutput, progress, tail, ct, WatchForDeblendSkip);
            var stderrTask = DrainEngineOutputAsync(proc.StandardError, null, tail, ct, WatchForDeblendSkip);
            await Task.WhenAll(stdoutTask, stderrTask);
            await proc.WaitForExitAsync(ct);
        }
        catch
        {
            // Issue #60: on ANY failure while waiting — cancellation is already covered by the
            // ct.Register above, but also an I/O error, a broken pipe, etc. — make sure the whole
            // engine process tree (the main process AND every PSF worker it spawned) is killed
            // before propagating, so no orphaned workers are left to accumulate and exhaust
            // system commit memory.
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* raced with exit */ }
            throw;
        }

        // Fold the engine's last meaningful lines into the failure message (issue #29) so the
        // failure_reason.txt is self-explanatory. E.g. an all-frames-skipped IMAGETYP problem
        // surfaces its actual "no FITS files found in input_dir" line here rather than only in
        // the session log.
        string EngineTail()
        {
            List<string> lines;
            lock (_tailLock) lines = new List<string>(tail);
            return lines.Count == 0 ? "" : Environment.NewLine + Environment.NewLine +
                   "Engine output (last lines):" + Environment.NewLine + string.Join(Environment.NewLine, lines);
        }

        if (proc.ExitCode != 0)
        {
            SessionLogService.Write($"[PsfFit] Engine exited with code {proc.ExitCode}.");
            return new PhotometryResult([],
                $"✗  PSF-fit engine exited with code {proc.ExitCode}.{EngineTail()}", 0, 0, 0);
        }

        if (!File.Exists(csvPath))
            return new PhotometryResult([],
                $"✗  PSF-fit engine finished but wrote no output.{EngineTail()}", 0, 0, 0);

        var raw = ParsePsfFitCsv(csvPath, comps);

        try { File.Delete(jobPath); } catch (Exception ex) { SessionLogService.Write($"[PsfFit] Could not delete temp job file '{jobPath}': {ex.Message}"); }
        try { File.Delete(csvPath); } catch (Exception ex) { SessionLogService.Write($"[PsfFit] Could not delete temp CSV '{csvPath}': {ex.Message}"); }
        // The engine's resume sidecars: ".progress" (frames attempted) and, since #76, ".raw"
        // (uncorrected per-frame rows). Both were left in %TEMP% after every run.
        foreach (var side in new[] { csvPath + ".progress", csvPath + ".raw" })
            try { if (File.Exists(side)) File.Delete(side); } catch (Exception ex) { SessionLogService.Write($"[PsfFit] Could not delete temp file '{side}': {ex.Message}"); }

        return CombineAndBuildResult(raw, comps, 0, 0, 0, deblendSkippedWarning);
    }

    // Keeps the last few "meaningful" engine output lines (issue #29) so that if the engine
    // exits non-zero, the returned failure message — and therefore the VariLab_FAILED_..._PsfFit
    // failure_reason.txt written for it — explains WHY, instead of just "check the session log."
    // Skips per-frame progress spam and library warnings, which aren't the cause of a failure.
    private static void RememberTailLine(List<string>? tail, string line)
    {
        if (tail is null) return;
        if (line.StartsWith("Frame ", StringComparison.Ordinal)) return;
        if (line.Contains("Warning", StringComparison.OrdinalIgnoreCase)) return;
        if (line.Contains("Skipping ", StringComparison.Ordinal) && tail.Count > 0 &&
            tail[^1].StartsWith("Skipping ", StringComparison.Ordinal))
            tail[^1] = line;   // collapse a run of "Skipping ..." lines to just the most recent
        else
            tail.Add(line);
        const int MaxTail = 6;
        while (tail.Count > MaxTail) tail.RemoveAt(0);
    }

    private static async Task DrainEngineOutputAsync(
        StreamReader reader, IProgress<string>? progress, List<string>? tail, CancellationToken ct,
        Action<string>? onLine = null)
    {
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (line.Length == 0) continue;
            SessionLogService.Write($"[PsfFit] {line}");
            if (line.StartsWith("Frame ", StringComparison.Ordinal))
                progress?.Report($"⟳  {line}");
            onLine?.Invoke(line);
            lock (_tailLock) RememberTailLine(tail, line);
        }
    }

    private static readonly object _tailLock = new();

    /// <summary>Reads the PSF engine's output CSV (jd,airmass,fwhm_px,{Label}_flux,
    /// {Label}_flux_err,... — one Target + one pair per comp, in job order) into the same
    /// RawFrame/CompEstimate shape RunApertureAsync's ProcessFrameRaw builds, computing each
    /// comp's implied target magnitude with the identical formula
    /// (comp_mag - 2.5*log10(target_flux/comp_flux)) — the only difference is where the raw
    /// flux came from.</summary>
    private static List<RawFrame> ParsePsfFitCsv(string csvPath, IReadOnlyList<CompStarRef> comps)
    {
        var lines = File.ReadAllLines(csvPath);
        var raw = new List<RawFrame>(Math.Max(0, lines.Length - 1));
        if (lines.Length < 2) return raw;

        var header = lines[0].Split(',');
        int Col(string name) => Array.IndexOf(header, name);

        int jdCol = Col("jd"), airmassCol = Col("airmass"), fwhmCol = Col("fwhm_px");
        int targetFluxCol = Col("Target_flux"), targetErrCol = Col("Target_flux_err");
        // Engine 1.6.0+: the frame's file name and, when the target couldn't be measured, the
        // engine's own reason (qfit too high, SNR below floor, fit didn't converge…).
        int fileCol = Col("file"), targetNoteCol = Col("Target_note");

        for (int li = 1; li < lines.Length; li++)
        {
            var cells = lines[li].Split(',');
            string name = fileCol >= 0 && fileCol < cells.Length && cells[fileCol].Length > 0 ? cells[fileCol] : $"row{li}";

            double? jd = jdCol >= 0 && double.TryParse(cells[jdCol], NumberStyles.Float, CultureInfo.InvariantCulture, out var jdv) ? jdv : null;
            if (jd is null) { raw.Add(RawReject(name, "no JD in PSF-fit output row")); continue; }

            double? airmass = airmassCol >= 0 && double.TryParse(cells[airmassCol], NumberStyles.Float, CultureInfo.InvariantCulture, out var amv) ? amv : null;
            double? fwhm = fwhmCol >= 0 && double.TryParse(cells[fwhmCol], NumberStyles.Float, CultureInfo.InvariantCulture, out var fwv) ? fwv : null;

            double? targetFlux = targetFluxCol >= 0 && double.TryParse(cells[targetFluxCol], NumberStyles.Float, CultureInfo.InvariantCulture, out var tfv) ? tfv : null;
            double? targetErr  = targetErrCol >= 0 && double.TryParse(cells[targetErrCol], NumberStyles.Float, CultureInfo.InvariantCulture, out var tev) ? tev : null;
            if (targetFlux is null || targetFlux <= 0 || targetErr is null || targetErr <= 0)
            {
                string note = targetNoteCol >= 0 && targetNoteCol < cells.Length ? cells[targetNoteCol].Trim() : "";
                // Keep the frame's time and airmass so a rejected row still shows when it was taken.
                raw.Add(RawReject(name, note.Length > 0
                    ? $"target not measurable (PSF-fit): {note}"
                    : "target not measurable this frame (PSF-fit)") with { Jd = jd.Value, Airmass = airmass });
                continue;
            }
            double targetSnr = targetFlux.Value / targetErr.Value;

            var estimates = new List<CompEstimate>();
            for (int ci = 0; ci < comps.Count; ci++)
            {
                var comp = comps[ci];
                if (comp.CatalogMag is null) continue;
                int fluxCol = Col($"{comp.Label}_flux");
                int errCol  = Col($"{comp.Label}_flux_err");
                if (fluxCol < 0 || errCol < 0) continue;
                if (!double.TryParse(cells[fluxCol], NumberStyles.Float, CultureInfo.InvariantCulture, out var cflux) || cflux <= 0) continue;
                if (!double.TryParse(cells[errCol], NumberStyles.Float, CultureInfo.InvariantCulture, out var cerr) || cerr <= 0) continue;

                double magFromComp = comp.CatalogMag.Value - 2.5 * Math.Log10(targetFlux.Value / cflux);
                estimates.Add(new CompEstimate(ci, magFromComp, Math.Max(1.0, cflux / cerr),
                    cflux, 0.0, 0.0, null, null, null));
            }

            if (estimates.Count == 0) { raw.Add(RawReject(name, "no usable comparison stars in this frame (PSF-fit)")); continue; }

            raw.Add(new RawFrame(name, jd.Value, airmass, targetFlux.Value, targetSnr,
                0.0, 0.0, null, null, fwhm, estimates, null));
        }

        return raw;
    }

    private static FitsHeaderService.FitsHeader? SafeReadHeader(string path)
    {
        try { return FitsHeaderService.Read(path); }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Photometry] Header read failed for '{Path.GetFileName(path)}': {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Issue #73 — measures one frame at SEVERAL aperture/annulus sets, reading the
    /// header and (expensive) pixel data once. With a single set this is exactly the original
    /// per-frame measurement. A frame-level failure before the pixel read (header/WCS/pixels)
    /// rejects the frame for every set.</summary>
    private static FrameMeasure ProcessFrameRawMulti(
        string file, double targetRa, double targetDec,
        IReadOnlyList<CompStarRef> comps,
        IReadOnlyList<(double AperR, double AnnIn, double AnnOut)> sets,
        CancellationToken ct = default, bool clippedMeanSky = false, double? centroidFwhm = null)
    {
        FrameMeasure All(RawFrame f) => new(Enumerable.Repeat(f, sets.Count).ToArray(), null, null);
        string name = Path.GetFileName(file);
        ct.ThrowIfCancellationRequested();

        var hdr = SafeReadHeader(file);
        if (hdr is null) return All(RawReject(name, "header read failed"));

        var wcs = WcsService.ReadWcs(hdr);
        if (wcs is null) return All(RawReject(name, "no WCS / plate solution"));

        // Cheap checks (header/WCS) are done — the pixel read below is the expensive part of
        // this frame (a full-size frame decodes to several hundred MB of doubles), so this is
        // the last point a queued-but-not-yet-really-started frame can bail out before paying
        // that cost. Once the read itself begins there's no further check inside it, so a
        // cancellation that lands mid-read still has to wait for this one frame to finish —
        // that's an accepted, much smaller latency than waiting on the comp loop too.
        ct.ThrowIfCancellationRequested();

        var image = PsfService.ReadFitsPixels(file);
        if (image is null) return All(RawReject(name, "pixel read failed (compressed or unreadable)"));

        double sat  = PsfService.EstimateSaturation(hdr);
        double gain = PsfService.GetGain(hdr);
        double rn   = PsfService.GetReadNoise(hdr);   // issue #33

        // Star positions are found ONCE per frame, independent of the aperture size. The earlier
        // center of mass over a box that grew with the aperture gave a different position at each
        // size in crowded fields — and rejected frames at some sizes but not others.
        // Search box: first the small one (1.5 × FWHM — what a 1 × FWHM aperture used, the most
        // precise centering on M15), then Auto's (1.5 × 1.7 × FWHM) when a neighbor pulls the small
        // one past the drift limit, then the peak-climb method. The same position is used for
        // every aperture size. (Auto's box first kept the frames but put small apertures off-center
        // in crowded spots — V0937 at 1.0 × went from 11 to 72 mmag; the peak method alone was
        // 6–20% noisier — so each is only a fallback.)
        double cf = centroidFwhm is > 0 ? centroidFwhm.Value : 0;
        double autoAper = cf > 0 ? DefaultApertureMultiplier * cf : sets.Max(z => z.AperR);
        double[] boxes = cf > 0
            ? [Math.Max(5.0, 1.5 * cf), Math.Max(5.0, 1.5 * autoAper)]
            : [Math.Max(5.0, 1.5 * autoAper)];
        (double X, double Y, double Drift) Locate(double px, double py)
        {
            (double X, double Y, double Drift) best = (px, py, double.MaxValue);
            foreach (var b in boxes)
            {
                var (x, y) = PsfService.RefineCentroid(image, px, py, b);
                double dd = Distance(px, py, x, y);
                if (dd <= MaxCentroidDriftPx) return (x, y, dd);
                if (dd < best.Drift) best = (x, y, dd);
            }
            var (qx, qy) = PsfService.RefineCentroidPeak(image, px, py, cf, MaxCentroidDriftPx);
            double qd = Distance(px, py, qx, qy);
            return qd <= MaxCentroidDriftPx || qd < best.Drift ? (qx, qy, qd) : best;
        }
        var tpx0 = WcsService.SkyToPixel(wcs, targetRa, targetDec);
        if (tpx0 is null) return All(RawReject(name, "target projects outside tangent plane"));

        // The target is measured at TWO positions per frame and the run picks one afterwards
        // (ChooseTargetPositions): its own centroid ("follow"), and its WCS position shifted by this
        // frame's plate-solve offset, which the comps' centroids measure ("anchored"; M15 11/20/2026
        // had a common ~3px shift in every frame). Following the centroid is the more precise choice
        // when it is steady — including a steady pull toward a blended neighbor — but in some
        // crowded spots it jumps between stars from frame to frame (V0973, V0829), and then the
        // anchored position is the steadier one.
        var compWcs = new (double X, double Y)?[comps.Count];
        var compPos = new (double X, double Y)?[comps.Count];
        for (int ci = 0; ci < comps.Count; ci++)
        {
            var cpx = WcsService.SkyToPixel(wcs, comps[ci].Ra, comps[ci].Dec);
            if (cpx is null) continue;
            compWcs[ci] = (cpx.Value.X, cpx.Value.Y);
            var (ccx0, ccy0, cd0) = Locate(cpx.Value.X, cpx.Value.Y);
            if (cd0 <= MaxCentroidDriftPx) compPos[ci] = (ccx0, ccy0);
        }
        var offs = Enumerable.Range(0, comps.Count).Where(i => compPos[i] is not null && compWcs[i] is not null)
            .Select(i => (Dx: compPos[i]!.Value.X - compWcs[i]!.Value.X, Dy: compPos[i]!.Value.Y - compWcs[i]!.Value.Y)).ToList();
        (double X, double Y)? anchor = offs.Count >= 3
            ? (tpx0.Value.X + Median(offs.Select(o => o.Dx).ToList()), tpx0.Value.Y + Median(offs.Select(o => o.Dy).ToList()))
            : null;
        var (fcx, fcy, targetDrift) = Locate(tpx0.Value.X, tpx0.Value.Y);
        bool followOk = targetDrift <= MaxCentroidDriftPx;

        RawFrame Measure(double tcx, double tcy, double aperR, double annIn, double annOut)
        {

            var targetPhot = PsfService.MeasureAperture(image, tcx, tcy, aperR, annIn, annOut, sat, gain, rn, clippedMeanSky);
            if (!targetPhot.Success) return RawReject(name, $"target: {targetPhot.Message}");

            // Diagnostic-only: a per-frame FWHM (X, Y, and mean) for the target, alongside the
            // aperture photometry already being done. PsfService.Measure is a fixed-window moment
            // calculation (not an iterative fit), cheap enough to run every frame — nothing in the
            // main pipeline reads these values, they only feed the diagnostic export.
            var targetPsf = PsfService.Measure(image, (int)Math.Round(tcx), (int)Math.Round(tcy), sat, gain, rn);
            double? targetFwhmX = targetPsf is { Success: true, FwhmX: > 0 } ? targetPsf.FwhmX : null;
            double? targetFwhmY = targetPsf is { Success: true, FwhmY: > 0 } ? targetPsf.FwhmY : null;
            double? targetFwhm  = targetPsf is { Success: true, FwhmMean: > 0 } ? targetPsf.FwhmMean : null;

            var estimates = new List<CompEstimate>();
            for (int ci = 0; ci < comps.Count; ci++)
            {
                ct.ThrowIfCancellationRequested();
                var comp = comps[ci];
                if (comp.CatalogMag is null || compPos[ci] is not { } cp) continue;
                var (ccx, ccy) = cp;

                var compPhot = PsfService.MeasureAperture(image, ccx, ccy, aperR, annIn, annOut, sat, gain, rn, clippedMeanSky);
                if (!compPhot.Success || compPhot.Saturated) continue;

                double magFromComp = comp.CatalogMag.Value - 2.5 * Math.Log10(targetPhot.Flux / compPhot.Flux);
                var compPsf = PsfService.Measure(image, (int)Math.Round(ccx), (int)Math.Round(ccy), sat, gain, rn);
                double? compFwhmX = compPsf is { Success: true, FwhmX: > 0 } ? compPsf.FwhmX : null;
                double? compFwhmY = compPsf is { Success: true, FwhmY: > 0 } ? compPsf.FwhmY : null;
                double? compFwhm  = compPsf is { Success: true, FwhmMean: > 0 } ? compPsf.FwhmMean : null;
                estimates.Add(new CompEstimate(ci, magFromComp, Math.Max(1.0, compPhot.Snr),
                    compPhot.Flux, compPhot.PeakAdu, compPhot.Background, compFwhmX, compFwhmY, compFwhm));
            }

            if (estimates.Count == 0) return RawReject(name, "no usable comparison stars in this frame");

            double  jd      = ToJulianDate(ParseDateObs(hdr.Get("DATE-OBS")));
            double? airmass = hdr.GetDouble("AIRMASS");
            string? pierSide = hdr.Get("PIERSIDE") is { Length: > 0 } ps ? ps : null;

            return new RawFrame(name, jd, airmass, targetPhot.Flux, targetPhot.Snr,
                targetPhot.PeakAdu, targetPhot.Background, targetFwhmX, targetFwhmY, targetFwhm,
                estimates, null, pierSide);
        }

        var follow = new RawFrame[sets.Count];
        var anchored = anchor is null ? null : new RawFrame[sets.Count];
        var driftReject = RawReject(name, $"target centroid drifted {targetDrift:F1}px from WCS position " +
                                          "(likely a nearby star, not a plate-solve error)");
        for (int k = 0; k < sets.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            follow[k] = followOk ? Measure(fcx, fcy, sets[k].AperR, sets[k].AnnIn, sets[k].AnnOut) : driftReject;
            if (anchored is not null)
                anchored[k] = Measure(anchor!.Value.X, anchor.Value.Y, sets[k].AperR, sets[k].AnnIn, sets[k].AnnOut);
        }
        return new FrameMeasure(follow, anchored,
            followOk && anchor is { } a ? (fcx - a.X, fcy - a.Y) : null);
    }

    /// <summary>One frame measured at every aperture set: with the target at its own centroid
    /// (Follow) and, when at least 3 comps located, at its plate-solve offset-corrected position
    /// (Anchored, else null). Resid = centroid minus anchor, when both exist.</summary>
    private sealed record FrameMeasure(RawFrame[] Follow, RawFrame[]? Anchored, (double Dx, double Dy)? Resid);

    /// <summary>Picks, for the whole run, where the target is measured: its own centroid unless that
    /// centroid is unsteady relative to the anchored position — robust jitter over 1.3 px, or more
    /// than 15% of frames jumping over 2 px from the run's typical offset (counting frames whose
    /// centroid failed the drift limit). M15 11/20/2026, 22 targets: steady targets measured 0.4–0.9
    /// px jitter and ≤5% jumps; the two that hopped between stars, 1.9 / 4.0 px and 30% / 63%.</summary>
    private static (RawFrame[][] Frames, string Note) ChooseTargetPositions(FrameMeasure[] fm)
    {
        RawFrame[][] Follow() => fm.Select(f => f.Follow).ToArray();
        int withAnchor = fm.Count(f => f.Anchored is not null);
        var res = fm.Where(f => f.Resid is not null).Select(f => f.Resid!.Value).ToList();
        if (withAnchor < Math.Max(5, fm.Length / 2) || res.Count < 5)
            return (Follow(), "target position: own centroid (too few frames with an anchored position to compare)");
        double mx = Median(res.Select(r => r.Dx).ToList()), my = Median(res.Select(r => r.Dy).ToList());
        double sx = 1.4826 * Median(res.Select(r => Math.Abs(r.Dx - mx)).ToList());
        double sy = 1.4826 * Median(res.Select(r => Math.Abs(r.Dy - my)).ToList());
        double jitter = Math.Sqrt(sx * sx + sy * sy);
        int failed = fm.Count(f => f.Anchored is not null && f.Resid is null);
        int jumps = res.Count(r => Distance(mx, my, r.Dx, r.Dy) > 2.0) + failed;
        double frac = (double)jumps / withAnchor;
        string stats = $"centroid jitter {jitter:F1} px, {jumps}/{withAnchor} frames jumped >2 px or failed";
        if (jitter <= 1.3 && frac <= 0.15)
            return (Follow(), $"target position: own centroid ({stats})");
        return (fm.Select(f => f.Anchored ?? f.Follow).ToArray(),
                $"target position: plate-solve position corrected by the comps' offset ({stats} — the centroid was jumping between stars)");
    }

    private static double Distance(double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1, dy = y2 - y1;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static RawFrame RawReject(string name, string reason) =>
        new(name, 0, null, 0, 0, 0, 0, null, null, null, null, reason);

    private static FramePoint Reject(string name, string reason) =>
        new(name, 0, null, 0, 0, 0, 0, 0, true, reason);

    private static DateTime ParseDateObs(string dateObs)
    {
        if (DateTime.TryParse(dateObs, null,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            return dt;
        return DateTime.UtcNow;
    }

    /// <summary>UTC DateTime → Julian Date, via the OLE Automation date epoch (JD 2415018.5).</summary>
    private static double ToJulianDate(DateTime utc) => utc.ToOADate() + 2415018.5;

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 0 ? (sorted[mid - 1] + sorted[mid]) / 2.0 : sorted[mid];
    }

    private static double WeightedMedian(List<(double Mag, double Weight)> items)
    {
        var sorted = items.OrderBy(i => i.Mag).ToList();
        double total = sorted.Sum(i => i.Weight);
        double cum = 0;
        foreach (var (mag, weight) in sorted)
        {
            cum += weight;
            if (cum >= total / 2.0) return mag;
        }
        return sorted[^1].Mag;
    }

    private static double WeightedMad(List<(double Mag, double Weight)> items, double center)
    {
        var devs = items.Select(i => (Dev: Math.Abs(i.Mag - center), i.Weight)).ToList();
        double mad = WeightedMedian(devs.Select(d => (d.Dev, d.Weight)).ToList());
        return Math.Max(mad * 1.4826, 0.001);
    }

    /// <summary>Issue #46 — plain weighted standard deviation, used ONLY for exactly 2 comps
    /// (see <see cref="WeightedMad"/>'s docs for why MAD is degenerate there). Verified by Monte
    /// Carlo against the true combined-estimate uncertainty: at N=2 this gives ratios of 0.86-1.05
    /// (vs MAD's 0.59-0.97), and does not regress the already-well-calibrated N>=3 behavior since
    /// it's never called there.</summary>
    private static double WeightedStdDev(List<(double Mag, double Weight)> items)
    {
        double total = items.Sum(i => i.Weight);
        double mean  = items.Sum(i => i.Mag * i.Weight) / total;
        double var_  = items.Sum(i => i.Weight * (i.Mag - mean) * (i.Mag - mean)) / total;
        return Math.Max(Math.Sqrt(var_), 0.001);
    }

    /// <summary>Sigma-clip outlier frames in-place by marking Rejected; 2 passes, 3σ.</summary>
    private static void SigmaClip(List<FramePoint> points, double sigma, int passes)
    {
        for (int pass = 0; pass < passes; pass++)
        {
            var active = points.Where(p => !p.Rejected).ToList();
            if (active.Count < 4) break;

            double mean = active.Average(p => p.TargetMag);
            double sd   = Math.Sqrt(active.Average(p => (p.TargetMag - mean) * (p.TargetMag - mean)));
            if (sd <= 0) break;

            bool anyClipped = false;
            for (int i = 0; i < points.Count; i++)
            {
                if (points[i].Rejected) continue;
                if (Math.Abs(points[i].TargetMag - mean) > sigma * sd)
                {
                    points[i] = points[i] with { Rejected = true, RejectReason = $"{sigma:F0}σ outlier" };
                    anyClipped = true;
                }
            }
            if (!anyClipped) break;
        }
    }
}
