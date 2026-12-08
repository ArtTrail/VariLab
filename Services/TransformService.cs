using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace VariLab.Services;

/// <summary>
/// Issue #38 — transformation (color-term) calibration.
///
/// GENERATE (once per telescope + camera + filter): measure the instrumental magnitudes of many field
/// stars on a set of plate-solved frames and fit
///     M_standard − m_instrumental = ZP + T · (BP−RP)
/// where M_standard is the star's standardized magnitude in the observed band from Gaia DR3 synthetic
/// photometry (GSPC: Johnson-Kron-Cousins B/V/R/I and SDSS g/r/i/z, standardized to ~0.01–0.02 mag for
/// G ≲ 16) and BP−RP is its Gaia color. T is the color term of this setup in this band. The fit is
/// iteratively 3σ-clipped and T's uncertainty comes from a bootstrap. A wide color range and many stars
/// (≥ 50 ideally) are needed; a star-rich field gives a much better T than a sparse target field.
///
/// APPLY (per science run): in ensemble differential photometry the target's magnitude is set by the
/// comparison stars' catalog magnitudes, so a color term changes it by the constant
///     Δ = T · (color_target − mean color_comps)
/// (the zero point cancels). VariLab adds Δ to the exported magnitudes and marks them TRANS=YES.
///
/// The calibration file is the format agreed for the multi-observer campaign: observer code, setup ID,
/// filter, color term ± uncertainty, color index and reference band, observation date, number of stars,
/// color range, method and VariLab version.
/// </summary>
public static class TransformService
{
    public const string ColorIndexName = "Gaia DR3 BP-RP";
    public const string FileFormat = "VariLab color-term calibration v1";

    // ── Calibration file ────────────────────────────────────────────────────────────
    public sealed class Calibration
    {
        [JsonPropertyName("format")]          public string Format { get; set; } = FileFormat;
        [JsonPropertyName("observer_code")]   public string ObserverCode { get; set; } = "";
        [JsonPropertyName("setup_id")]        public string SetupId { get; set; } = "";
        [JsonPropertyName("filter")]          public string Filter { get; set; } = "";
        // JSON keys "colour_*" keep the original spelling so calibration files saved by earlier
        // builds still load.
        [JsonPropertyName("colour_index")]    public string ColorIndex { get; set; } = ColorIndexName;
        [JsonPropertyName("reference_band")]  public string ReferenceBand { get; set; } = "";
        [JsonPropertyName("colour_term")]     public double T { get; set; }
        [JsonPropertyName("colour_term_err")] public double TErr { get; set; }
        [JsonPropertyName("zero_point")]      public double ZeroPoint { get; set; }
        [JsonPropertyName("fit_rms")]         public double Rms { get; set; }
        [JsonPropertyName("n_stars")]         public int NStars { get; set; }
        [JsonPropertyName("colour_min")]      public double ColorMin { get; set; }
        [JsonPropertyName("colour_max")]      public double ColorMax { get; set; }
        [JsonPropertyName("observation_date")] public string ObservationDate { get; set; } = "";
        [JsonPropertyName("valid_from")]      public string ValidFrom { get; set; } = "";
        [JsonPropertyName("field_ra")]        public double FieldRa { get; set; }
        [JsonPropertyName("field_dec")]       public double FieldDec { get; set; }
        [JsonPropertyName("frames_used")]     public int FramesUsed { get; set; }
        [JsonPropertyName("method")]          public string Method { get; set; } = "";
        [JsonPropertyName("created_utc")]     public string CreatedUtc { get; set; } = "";
        [JsonPropertyName("varilab_version")] public string VariLabVersion { get; set; } = AppVersion.Version;
        [JsonPropertyName("notes")]           public string Notes { get; set; } = "";
        // Validation checks run when the calibration was generated (linearity, check stars,
        // repeatability against the library at that time). Empty in older files.
        [JsonPropertyName("checks")]          public string Checks { get; set; } = "";

        public string Describe() =>
            $"{(string.IsNullOrWhiteSpace(SetupId) ? "setup ?" : SetupId)} · {Filter} · T = {T:+0.0000;-0.0000} ± {TErr:0.0000} per mag of {ColorIndex} · N = {NStars} · colors {ColorMin:0.00}–{ColorMax:0.00} · {ObservationDate}";
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static void SaveFile(string path, Calibration c) => File.WriteAllText(path, JsonSerializer.Serialize(c, JsonOpts));

    public static Calibration LoadFile(string path)
    {
        var c = JsonSerializer.Deserialize<Calibration>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Empty calibration file.");
        if (string.IsNullOrWhiteSpace(c.Filter)) throw new InvalidDataException("The calibration file has no filter.");
        return c;
    }

    // Library of calibrations kept by this VariLab install (%AppData%\VariLab\transforms.json).
    private static readonly string LibraryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VariLab", "transforms.json");

    public static List<Calibration> LoadLibrary()
    {
        try
        {
            if (File.Exists(LibraryPath))
                return JsonSerializer.Deserialize<List<Calibration>>(File.ReadAllText(LibraryPath)) ?? new();
        }
        catch (Exception ex) { SessionLogService.Write($"[Transforms] library load failed: {ex.Message}"); }
        return new();
    }

    public static void SaveLibrary(List<Calibration> lib)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LibraryPath)!);
        File.WriteAllText(LibraryPath, JsonSerializer.Serialize(lib, JsonOpts));
    }

    /// <summary>Shown in place of an empty Setup ID.</summary>
    public const string NoSetupLabel = "(no setup ID)";

    /// <summary>The distinct Setup IDs in the library (an empty one as <see cref="NoSetupLabel"/>).</summary>
    public static List<string> SetupIds(IEnumerable<Calibration> lib) =>
        lib.Select(c => string.IsNullOrWhiteSpace(c.SetupId) ? NoSetupLabel : c.SetupId.Trim())
           .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The library calibration to use for a run: same filter AND same Setup ID, the most
    /// recent one whose valid-from date is on or before the observation date. No fallback to another
    /// setup or to a calibration made after the observation — a color term belongs to one telescope +
    /// camera + filter, so the wrong one would silently mis-correct. Null with the reason in
    /// <paramref name="why"/> when none qualifies.</summary>
    public static Calibration? FindForRun(IEnumerable<Calibration> lib, string filter, string setupId,
                                          DateTime? obsDate, out string why)
    {
        string sid = setupId == NoSetupLabel ? "" : (setupId ?? "").Trim();
        string shown = sid.Length == 0 ? NoSetupLabel : sid;
        var f = lib.Where(c => string.Equals(c.Filter, filter, StringComparison.OrdinalIgnoreCase)
                            && string.Equals((c.SetupId ?? "").Trim(), sid, StringComparison.OrdinalIgnoreCase)).ToList();
        if (f.Count == 0)
        {
            why = $"no calibration for setup {shown} and filter {filter} in the library (Transforms tab).";
            return null;
        }
        DateTime Parse(Calibration c) => DateTime.TryParse(c.ValidFrom.Length > 0 ? c.ValidFrom : c.ObservationDate, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : DateTime.MinValue;
        why = "";
        if (obsDate is not { } od) return f.OrderByDescending(Parse).First();
        var valid = f.Where(c => Parse(c) <= od).OrderByDescending(Parse).FirstOrDefault();
        if (valid is null)
            why = $"setup {shown}, filter {filter} has no calibration valid on {od:yyyy-MM-dd} " +
                  $"(the earliest is valid from {f.Min(Parse):yyyy-MM-dd}).";
        return valid;
    }

    // ── Apply ───────────────────────────────────────────────────────────────────────
    public sealed record ApplyResult(bool Ok, double Delta, double TargetColor, double MeanCompColor, int NComps, string Message);

    public static ApplyResult ComputeDelta(Calibration cal, double? targetBpRp, IEnumerable<double?> compBpRp)
    {
        var comps = compBpRp.Where(c => c is { } v && double.IsFinite(v)).Select(c => c!.Value).ToList();
        if (targetBpRp is not { } tc || !double.IsFinite(tc))
            return new(false, 0, double.NaN, double.NaN, comps.Count, "The target has no Gaia BP−RP color, so the color term can't be applied.");
        if (comps.Count == 0)
            return new(false, 0, tc, double.NaN, 0, "None of the comparison stars has a Gaia BP−RP color, so the color term can't be applied.");
        double mc = comps.Average();
        double delta = cal.T * (tc - mc);
        string extrap = (tc < cal.ColorMin - 0.1 || tc > cal.ColorMax + 0.1)
            ? $" Caution: the target color {tc:0.00} is outside the calibration's color range {cal.ColorMin:0.00}–{cal.ColorMax:0.00} (extrapolated)."
            : "";
        return new(true, delta, tc, mc, comps.Count,
            $"Δ = T × (target − comps) = {cal.T:+0.0000;-0.0000} × ({tc:0.000} − {mc:0.000}) = {delta:+0.0000;-0.0000} mag ({comps.Count} comps with BP−RP).{extrap}");
    }

    // ── Generate: standards ─────────────────────────────────────────────────────────
    public sealed record Standard(long SourceId, double Ra, double Dec, double G, double BpRp, double Mag, double MagErr);

    private static readonly Dictionary<string, (string Col, string Name)> GspcBand = new(StringComparer.OrdinalIgnoreCase)
    {
        ["V"] = ("v_jkc", "Johnson V (Gaia DR3 GSPC)"), ["B"] = ("b_jkc", "Johnson B (Gaia DR3 GSPC)"),
        ["R"] = ("r_jkc", "Cousins R (Gaia DR3 GSPC)"), ["Rc"] = ("r_jkc", "Cousins R (Gaia DR3 GSPC)"),
        ["I"] = ("i_jkc", "Cousins I (Gaia DR3 GSPC)"), ["Ic"] = ("i_jkc", "Cousins I (Gaia DR3 GSPC)"),
        ["SG"] = ("g_sdss", "SDSS g (Gaia DR3 GSPC)"), ["SR"] = ("r_sdss", "SDSS r (Gaia DR3 GSPC)"),
        ["SI"] = ("i_sdss", "SDSS i (Gaia DR3 GSPC)"), ["SZ"] = ("z_sdss", "SDSS z (Gaia DR3 GSPC)"),
        // CV = clear (unfiltered) frames reduced to V (AAVSO code CV). Calibrated against Gaia V like
        // a V filter; a clear passband's color term is much larger, so the Linearity check matters most.
        ["CV"] = ("v_jkc", "Johnson V (Gaia DR3 GSPC), from a clear filter"),
    };

    public static bool IsSupportedFilter(string filter) => GspcBand.ContainsKey(filter);
    public static string ReferenceBandName(string filter) => GspcBand.TryGetValue(filter, out var b) ? b.Name : filter;

    private static readonly HttpClient Http = CreateHttp();
    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"VariLab/{AppVersion.Version}");
        return h;
    }

    /// <summary>Gaia DR3 standards in the field. Stars whose BP−RP color is contaminated by a
    /// neighbor (or the background) are dropped: Gaia measures BP and RP through a wide window, so a
    /// blend adds flux to BP+RP that G doesn't see. The test is the corrected flux excess factor C*
    /// of Riello et al. (2021, A&amp;A 649, A3, eq. 6 and Table 2): a star is kept when |C*| ≤ 3·σ_C*(G).
    /// Returns the kept stars and how many were dropped as blended.</summary>
    public static async Task<(List<Standard> Stars, int Blended)> QueryStandardsAsync(double ra, double dec, double radiusDeg, string filter,
        double gMin, double gMax, CancellationToken ct)
    {
        if (!GspcBand.TryGetValue(filter, out var band)) throw new NotSupportedException($"Filter '{filter}' has no Gaia GSPC standard band.");
        var inv = CultureInfo.InvariantCulture;
        string adql = $"""
            SELECT g.source_id, g.ra, g.dec, g.phot_g_mean_mag, g.bp_rp, s.{band.Col}_mag, s.{band.Col}_flux, s.{band.Col}_flux_error, g.phot_bp_rp_excess_factor
            FROM gaiadr3.gaia_source AS g JOIN gaiadr3.synthetic_photometry_gspc AS s ON s.source_id = g.source_id
            WHERE CONTAINS(POINT('ICRS', g.ra, g.dec), CIRCLE('ICRS', {ra.ToString("F6", inv)}, {dec.ToString("F6", inv)}, {radiusDeg.ToString("F5", inv)})) = 1
              AND g.phot_g_mean_mag BETWEEN {gMin.ToString("F2", inv)} AND {gMax.ToString("F2", inv)}
              AND g.bp_rp IS NOT NULL AND s.{band.Col}_mag IS NOT NULL
            """;
        string csv;
        try { csv = await GaiaTapService.QueryAsync(adql, 5000, "Transforms standards", ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { throw new InvalidOperationException($"Gaia standard-star query failed ({ex.Message})."); }
        var list = new List<Standard>();
        int blended = 0;
        foreach (var line in csv.Split('\n').Skip(1))
        {
            var c = line.Trim().Split(',');
            if (c.Length < 8) continue;
            if (!long.TryParse(c[0], out var id)) continue;
            double P(int i) => double.TryParse(c[i], NumberStyles.Float, inv, out var v) ? v : double.NaN;
            double flux = P(6), fe = P(7), mag = P(5);
            if (!double.IsFinite(mag)) continue;
            double me = flux > 0 && fe > 0 ? 1.0857 * fe / flux : 0.02;
            double excess = c.Length > 8 ? P(8) : double.NaN;
            if (IsBlended(excess, P(4), P(3))) { blended++; continue; }
            list.Add(new Standard(id, P(1), P(2), P(3), P(4), mag, me));
        }
        return (list, blended);
    }

    /// <summary>Riello et al. 2021 (A&amp;A 649, A3): corrected BP/RP flux excess
    /// C* = C − f(BP−RP), with f from their Table 2, and its 1σ scatter for well-behaved isolated
    /// stars σ_C*(G) = 0.0059898 + 8.817481e-12·G^7.618399 (their eq. 18). A star with
    /// |C*| &gt; 3σ_C* has BP/RP flux that G doesn't account for: a blend or bad background.
    /// Missing values are not treated as blended.</summary>
    public static bool IsBlended(double excessFactor, double bpRp, double g)
    {
        if (!double.IsFinite(excessFactor) || !double.IsFinite(bpRp) || !double.IsFinite(g)) return false;
        double x = bpRp;
        double f = x < 0.5 ? 1.154360 + 0.033772 * x + 0.032277 * x * x
                 : x < 4.0 ? 1.162004 + 0.011464 * x + 0.049255 * x * x - 0.005879 * x * x * x
                 :           1.057572 + 0.140537 * x;
        double cStar = excessFactor - f;
        double sigma = 0.0059898 + 8.817481e-12 * Math.Pow(g, 7.618399);
        return Math.Abs(cStar) > 3.0 * sigma;
    }

    // ── Generate: measurement + fit ─────────────────────────────────────────────────
    public sealed record StarPoint(long SourceId, double Color, double Standard, double Instrumental, double Diff, double DiffErr, bool Used);

    public sealed record GenerateResult(
        Calibration Cal, IReadOnlyList<StarPoint> Points, int StandardsQueried, int StandardsMeasured,
        int FramesUsed, double AperturePx, string Summary, IReadOnlyList<string> Warnings,
        IReadOnlyList<CheckResult> Checks);

    /// <summary>One validation check. Verdict: "pass", "warn" or "info".</summary>
    public sealed record CheckResult(string Name, string Verdict, string Detail)
    {
        public string Line => $"{(Verdict == "pass" ? "✓" : Verdict == "warn" ? "⚠" : "–")} {Name}: {Detail}";
    }

    public static Task<GenerateResult> GenerateAsync(string directory, string filter, string observerCode, string setupId,
        int maxFrames, IProgress<string>? progress, CancellationToken ct) =>
        GenerateAsync(FrameExclusionService.FindIncludedFits(directory), filter, observerCode, setupId, maxFrames, progress, ct);

    /// <summary>Generates a calibration from an explicit list of frames (Load Files / Load Folder).</summary>
    public static async Task<GenerateResult> GenerateAsync(IReadOnlyList<string> files, string filter, string observerCode, string setupId,
        int maxFrames, IProgress<string>? progress, CancellationToken ct)
    {
        if (files.Count == 0) throw new InvalidOperationException("No FITS frames loaded.");
        // Plate-solved frames only, evenly spaced through the set.
        var solved = new List<(string Path, FitsHeaderService.FitsHeader Hdr, WcsService.WcsInfo Wcs)>();
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            try { var h = FitsHeaderService.Read(f); var w = WcsService.ReadWcs(h); if (w is not null) solved.Add((f, h, w)); } catch { }
        }
        if (solved.Count == 0) throw new InvalidOperationException("None of the frames is plate-solved. Plate-solve them first.");
        int nUse = Math.Clamp(maxFrames, 1, solved.Count);
        var use = Enumerable.Range(0, nUse).Select(i => solved[(int)Math.Round(i * (solved.Count - 1) / Math.Max(1.0, nUse - 1))]).Distinct().ToList();

        // Field center and radius from the first frame's WCS.
        var first = use[0];
        int nx = first.Hdr.GetInt("NAXIS1") ?? 0, ny = first.Hdr.GetInt("NAXIS2") ?? 0;
        if (nx <= 0 || ny <= 0) { var px0 = PsfService.ReadFitsPixels(first.Path); if (px0 is not null) { ny = px0.GetLength(0); nx = px0.GetLength(1); } }
        var (cra, cdec) = WcsService.PixelToSky(first.Wcs, nx / 2.0, ny / 2.0);
        var (ra0, dec0) = WcsService.PixelToSky(first.Wcs, 0, 0);
        double radius = Math.Sqrt(Math.Pow((ra0 - cra) * Math.Cos(cdec * Math.PI / 180), 2) + Math.Pow(dec0 - cdec, 2)) * 1.02;

        progress?.Report("Querying Gaia DR3 standard stars (synthetic photometry) in the field…");
        var (standards, blended) = await QueryStandardsAsync(cra, cdec, radius, filter, 8.0, 16.5, ct);
        if (blended > 0) SessionLogService.Write($"[Transforms] {blended} Gaia standard(s) dropped: BP−RP color contaminated by a neighbor (flux excess, Riello et al. 2021)");
        if (standards.Count < 10) throw new InvalidOperationException($"Only {standards.Count} Gaia standards with synthetic {filter} photometry in this field — use a star-richer field.");

        // Measure each standard on each frame.
        var perStar = new Dictionary<long, List<double>>();
        double apUsed = double.NaN;
        int framesDone = 0;
        foreach (var (path, hdr, wcs) in use)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"Measuring standards on frame {framesDone + 1}/{use.Count}: {Path.GetFileName(path)}");
            var img = await Task.Run(() => PsfService.ReadFitsPixels(path), ct);
            if (img is null) continue;
            int rows = img.GetLength(0), cols = img.GetLength(1);
            double sat = PsfService.EstimateSaturation(hdr), gain = PsfService.GetGain(hdr), rn = PsfService.GetReadNoise(hdr);
            double exptime = hdr.GetDouble("EXPTIME") ?? hdr.GetDouble("EXPOSURE") ?? 1.0;
            if (!(exptime > 0)) exptime = 1.0;

            // positions of standards inside the frame
            var inFrame = new List<(Standard S, double X, double Y)>();
            foreach (var s in standards)
            {
                var p = WcsService.SkyToPixel(wcs, s.Ra, s.Dec);
                if (p is null) continue;
                if (p.Value.X < 60 || p.Value.Y < 60 || p.Value.X > cols - 60 || p.Value.Y > rows - 60) continue;
                inFrame.Add((s, p.Value.X, p.Value.Y));
            }
            // FWHM from the brighter half of the standards → aperture
            var fwhms = new List<double>();
            foreach (var (s, x, y) in inFrame.OrderBy(z => z.S.G).Take(40))
            {
                var (cx, cy) = PsfService.RefineCentroid(img, x, y, 8.0);
                var psf = PsfService.Measure(img, (int)Math.Round(cx), (int)Math.Round(cy), sat, gain, rn);
                if (psf is { Success: true, FwhmMean: > 0 } && !psf.Saturated) fwhms.Add(psf.FwhmMean);
            }
            if (fwhms.Count < 3) continue;
            double fwhm = NumericsShared.Median(fwhms);
            var (ap, ai, ao) = PhotometryService.ComputeApertureSizes(fwhm, PhotometryService.ApertureSizing.Auto);
            apUsed = ap;
            // isolation: no other Gaia standard (G ≤ 16.5) within the outer annulus
            foreach (var (s, x, y) in inFrame)
            {
                bool crowded = inFrame.Any(o => o.S.SourceId != s.SourceId && Math.Abs(o.X - x) < ao && Math.Abs(o.Y - y) < ao &&
                                                Math.Sqrt((o.X - x) * (o.X - x) + (o.Y - y) * (o.Y - y)) < ao);
                if (crowded) continue;
                var (cx, cy) = PsfService.RefineCentroid(img, x, y, Math.Max(5, 1.5 * ap));
                if (Math.Sqrt((cx - x) * (cx - x) + (cy - y) * (cy - y)) > 4.0) continue;
                var ph = PsfService.MeasureAperture(img, cx, cy, ap, ai, ao, sat, gain, rn, clippedMeanSky: true);
                if (!ph.Success || ph.Saturated || ph.Snr < 50 || ph.Flux <= 0) continue;
                double inst = -2.5 * Math.Log10(ph.Flux / exptime);
                if (!perStar.TryGetValue(s.SourceId, out var l)) perStar[s.SourceId] = l = new List<double>();
                l.Add(inst);
            }
            framesDone++;
        }
        if (framesDone == 0) throw new InvalidOperationException("No frame could be measured (too few unsaturated stars to estimate the FWHM).");

        var byId = standards.ToDictionary(s => s.SourceId);
        var pts = new List<StarPoint>();
        foreach (var (id, insts) in perStar)
        {
            if (insts.Count < Math.Max(1, framesDone / 2)) continue;
            var s = byId[id];
            double inst = NumericsShared.Median(insts);
            double scat = insts.Count > 2 ? 1.4826 * NumericsShared.Mad(insts) / Math.Sqrt(insts.Count) : 0.01;
            double err = Math.Sqrt(s.MagErr * s.MagErr + scat * scat + 0.005 * 0.005);
            pts.Add(new StarPoint(id, s.BpRp, s.Mag, inst, s.Mag - inst, err, true));
        }
        var warnings = new List<string>();
        if (pts.Count < 10) throw new InvalidOperationException($"Only {pts.Count} standards could be measured cleanly (unsaturated, isolated, S/N ≥ 50) — use a star-richer field or more exposure.");

        var (fitPts, zp, T, tErr, rms) = Fit(pts);
        var used = fitPts.Where(p => p.Used).ToList();
        double cmin = used.Min(p => p.Color), cmax = used.Max(p => p.Color);
        if (cmax - cmin < 1.0) warnings.Add($"The color range of the measured stars is narrow ({cmin:0.00}–{cmax:0.00}); T is poorly constrained. A field with both blue and red stars gives a better calibration.");
        if (used.Count < 50) warnings.Add($"Only {used.Count} stars were used; 50 or more give a more reliable color term.");
        if (Math.Abs(T) < 2 * tErr) warnings.Add("The color term is consistent with zero at the 2σ level: for this setup the transformation changes little.");

        var checks = Validate(fitPts, T, tErr, filter, setupId, LoadLibrary());
        foreach (var c in checks) SessionLogService.Write($"[Transforms] check {c.Line}");
        string obsDate = (first.Hdr.Get("DATE-OBS") ?? "").Trim();
        if (obsDate.Length >= 10) obsDate = obsDate[..10];
        var cal = new Calibration
        {
            ObserverCode = observerCode, SetupId = setupId, Filter = filter,
            ReferenceBand = ReferenceBandName(filter), T = T, TErr = tErr, ZeroPoint = zp, Rms = rms,
            NStars = used.Count, ColorMin = cmin, ColorMax = cmax,
            ObservationDate = obsDate, ValidFrom = obsDate, FieldRa = cra, FieldDec = cdec, FramesUsed = framesDone,
            Method = $"Field-star fit: {ReferenceBandName(filter)} − instrumental vs {ColorIndexName}; aperture {apUsed:0.0} px (1.7×FWHM); " +
                     "isolated, unsaturated, S/N ≥ 50 stars; blended BP−RP colors dropped (flux excess C*, Riello et al. 2021); median over frames; iterative 3σ clipping; bootstrap (1000) uncertainty.",
            CreatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            Notes = string.Join(" ", warnings),
            Checks = string.Join(" | ", checks.Select(c => c.Line)),
        };
        string summary = $"T = {T:+0.0000;-0.0000} ± {tErr:0.0000} mag per mag of {ColorIndexName} in {filter}; zero point {zp:0.000}; " +
                         $"fit RMS {rms:0.000} mag; {used.Count} of {pts.Count} measured stars used ({standards.Count} Gaia standards queried{(blended > 0 ? $", {blended} more dropped as blended" : "")}) over {framesDone} frame(s); colors {cmin:0.00}–{cmax:0.00}.";
        var folders = files.Select(f => Path.GetDirectoryName(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        SessionLogService.Write($"[Transforms] {files.Count} frame(s) loaded from {(folders.Count == 1 ? folders[0] : $"{folders.Count} folders")}: {summary}");
        return new GenerateResult(cal, fitPts, standards.Count, pts.Count, framesDone, apUsed, summary, warnings, checks);
    }

    // ── Validation checks ───────────────────────────────────────────────────────────
    // The color-term method is published for large surveys (refs [43][44] in the User Guide);
    // these checks show whether it holds for THIS setup:
    //   1. Linearity     — is a straight line in color enough, or is there curvature?
    //   2. Check stars   — does T improve stars NOT used to fit it (5-fold cross-validation)?
    //   3. Repeatability — does T agree with earlier calibrations of the same setup and filter?

    public static List<CheckResult> Validate(List<StarPoint> fitPts, double T, double tErr, string filter, string setupId,
        IEnumerable<Calibration> library)
    {
        var inv = CultureInfo.InvariantCulture;
        var u = fitPts.Where(p => p.Used).ToList();
        var list = new List<CheckResult>();

        // 1. Linearity: weighted quadratic fit. The curvature's effect is the largest gap between
        //    the parabola and the best straight line over the color range, |q|·range²/8.
        if (u.Count >= 12)
        {
            double cmin = u.Min(p => p.Color), cmax = u.Max(p => p.Color), range = cmax - cmin;
            double q = Quad(u);
            var rng = new Random(381);
            var qs = new List<double>();
            for (int b = 0; b < 500; b++)
            {
                var s = Enumerable.Range(0, u.Count).Select(_ => u[rng.Next(u.Count)]).ToList();
                if (s.Select(p => p.Color).Distinct().Count() >= 4) qs.Add(Quad(s));
            }
            double qErr = qs.Count > 10 ? Math.Sqrt(qs.Select(x => (x - qs.Average()) * (x - qs.Average())).Sum() / (qs.Count - 1)) : double.NaN;
            double effect = Math.Abs(q) * range * range / 8.0;
            var (zpL, tL) = Wls(u);
            var sorted = u.OrderBy(p => p.Color).ToList();
            var bins = new List<string>();
            for (int k = 0; k < 4; k++)
            {
                int a = k * sorted.Count / 4, e = (k + 1) * sorted.Count / 4;
                var bin = sorted.Skip(a).Take(e - a).ToList();
                if (bin.Count == 0) continue;
                double med = NumericsShared.Median(bin.Select(p => p.Diff - (zpL + tL * p.Color)).ToList());
                bins.Add($"{bin.First().Color.ToString("0.00", inv)}–{bin.Last().Color.ToString("0.00", inv)}: {med.ToString("+0.000;-0.000", inv)}");
            }
            bool curved = double.IsFinite(qErr) && Math.Abs(q) > 3 * qErr && effect > 0.02;
            list.Add(new CheckResult("Linearity", curved ? "warn" : "pass",
                (curved
                    ? $"the stars curve away from a straight line by up to {effect.ToString("0.000", inv)} mag across the color range, so one color term fits this setup only roughly; choose comps close in color to the target"
                    : $"a straight line fits (curvature effect {effect.ToString("0.000", inv)} mag over colors {cmin.ToString("0.00", inv)}–{cmax.ToString("0.00", inv)})")
                + $". Median residual by color: {string.Join(", ", bins)}."));
        }
        else list.Add(new CheckResult("Linearity", "info", $"not tested: needs 12 or more stars ({u.Count} used)."));

        // 2. Check stars: 5-fold cross-validation. Each star is predicted from a fit to the OTHER
        //    stars, once with the color term and once with a zero point only (= untransformed).
        if (u.Count >= 15)
        {
            var ordered = u.OrderBy(p => p.SourceId).ToList();
            double s0 = 0, s1 = 0; int n = 0;
            var foldT = new List<double>();
            for (int f = 0; f < 5; f++)
            {
                var train = ordered.Where((_, i) => i % 5 != f).ToList();
                var test  = ordered.Where((_, i) => i % 5 == f).ToList();
                if (test.Count == 0 || train.Select(p => p.Color).Distinct().Count() < 3) continue;
                var (zp1, t1) = Wls(train);
                foldT.Add(t1);
                double wsum = train.Sum(p => 1.0 / Math.Max(1e-6, p.DiffErr * p.DiffErr));
                double zp0 = train.Sum(p => p.Diff / Math.Max(1e-6, p.DiffErr * p.DiffErr)) / wsum;
                foreach (var p in test)
                {
                    s0 += Math.Pow(p.Diff - zp0, 2);
                    s1 += Math.Pow(p.Diff - (zp1 + t1 * p.Color), 2);
                    n++;
                }
            }
            double rms0 = Math.Sqrt(s0 / Math.Max(1, n)), rms1 = Math.Sqrt(s1 / Math.Max(1, n));
            string spread = foldT.Count > 1 ? $"; T fitted on each fifth left out: {foldT.Min().ToString("+0.000;-0.000", inv)} to {foldT.Max().ToString("+0.000;-0.000", inv)}" : "";
            bool better = rms1 < rms0 - 0.001;
            bool tNearZero = Math.Abs(T) < 2 * tErr;
            list.Add(new CheckResult("Check stars", better ? "pass" : (tNearZero ? "info" : "warn"),
                better
                    ? $"stars left out of the fit land closer to their Gaia standard magnitudes with the color term: scatter {rms0.ToString("0.000", inv)} → {rms1.ToString("0.000", inv)} mag ({n} stars, 5-fold cross-validation){spread}."
                    : $"the color term does not reduce the scatter of stars left out of the fit ({rms0.ToString("0.000", inv)} → {rms1.ToString("0.000", inv)} mag, {n} stars){spread}. " +
                      (tNearZero ? "T is consistent with zero, so this setup needs little or no transformation."
                                 : "T may not be reliable for this setup; measure it again on a richer field.")));
        }
        else list.Add(new CheckResult("Check stars", "info", $"not tested: needs 15 or more stars ({u.Count} used)."));

        // 3. Repeatability against the library (same filter and setup ID).
        string sid = (setupId ?? "").Trim();
        var prior = library.Where(c => string.Equals(c.Filter, filter, StringComparison.OrdinalIgnoreCase)
                                    && string.Equals((c.SetupId ?? "").Trim(), sid, StringComparison.OrdinalIgnoreCase)
                                    && double.IsFinite(c.T) && c.TErr > 0).ToList();
        if (prior.Count == 0 || !(tErr > 0))
            list.Add(new CheckResult("Repeatability", "info",
                $"no earlier calibration of setup '{(sid.Length == 0 ? "(blank)" : sid)}' in {filter} in the library. Add this one, then measure T on 2 or more other nights or fields; each new measurement is compared with those already in the library."));
        else
        {
            var parts = new List<string>(); double worst = 0;
            foreach (var c in prior.OrderBy(c => c.ObservationDate))
            {
                double z = (T - c.T) / Math.Sqrt(tErr * tErr + c.TErr * c.TErr);
                worst = Math.Max(worst, Math.Abs(z));
                parts.Add($"{c.ObservationDate}: {c.T.ToString("+0.000;-0.000", inv)} ± {c.TErr.ToString("0.000", inv)} ({Math.Abs(z).ToString("0.0", inv)}σ)");
            }
            var all = prior.Select(c => (T: c.T, TErr: c.TErr)).Append((T: T, TErr: tErr)).ToList();
            double ws = all.Sum(a => 1 / (a.TErr * a.TErr)), wm = all.Sum(a => a.T / (a.TErr * a.TErr)) / ws;
            bool ok = worst <= 2.0;
            list.Add(new CheckResult("Repeatability", ok ? "pass" : "warn",
                (ok ? $"agrees with {prior.Count} earlier calibration(s) within 2σ"
                    : $"differs from an earlier calibration by {worst.ToString("0.0", inv)}σ; check the frames (focus, cloud, wrong filter) or whether the setup changed")
                + $". Earlier: {string.Join("; ", parts)}. Weighted mean of all {all.Count}: {wm.ToString("+0.000;-0.000", inv)} ± {(1 / Math.Sqrt(ws)).ToString("0.000", inv)}."));
        }
        return list;
    }

    /// <summary>Curvature q of a weighted fit Diff = a + b·c + q·c².</summary>
    private static double Quad(List<StarPoint> p)
    {
        var m = new double[3, 4];
        foreach (var s in p)
        {
            double w = 1.0 / Math.Max(1e-6, s.DiffErr * s.DiffErr);
            double[] x = [1, s.Color, s.Color * s.Color];
            for (int i = 0; i < 3; i++) { for (int j = 0; j < 3; j++) m[i, j] += w * x[i] * x[j]; m[i, 3] += w * x[i] * s.Diff; }
        }
        for (int c = 0; c < 3; c++)   // Gauss-Jordan with partial pivoting
        {
            int piv = c;
            for (int r = c + 1; r < 3; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[piv, c])) piv = r;
            if (Math.Abs(m[piv, c]) < 1e-12) return 0;
            for (int k = 0; k < 4; k++) (m[c, k], m[piv, k]) = (m[piv, k], m[c, k]);
            for (int r = 0; r < 3; r++)
            {
                if (r == c) continue;
                double f = m[r, c] / m[c, c];
                for (int k = 0; k < 4; k++) m[r, k] -= f * m[c, k];
            }
        }
        return m[2, 3] / m[2, 2];
    }

    /// <summary>Weighted linear fit Diff = ZP + T·Color with iterative 3σ (robust) clipping, then a
    /// bootstrap of the surviving stars for T's uncertainty.</summary>
    public static (List<StarPoint> Points, double Zp, double T, double TErr, double Rms) Fit(List<StarPoint> pts)
    {
        var used = pts.Select(p => p with { Used = true }).ToList();
        double zp = 0, T = 0;
        for (int it = 0; it < 10; it++)
        {
            (zp, T) = Wls(used.Where(p => p.Used).ToList());
            var res = used.Where(p => p.Used).Select(p => p.Diff - (zp + T * p.Color)).ToList();
            double sig = 1.4826 * NumericsShared.Mad(res);
            if (!(sig > 0)) break;
            bool changed = false;
            for (int i = 0; i < used.Count; i++)
            {
                bool keep = Math.Abs(used[i].Diff - (zp + T * used[i].Color)) <= 3 * Math.Max(sig, used[i].DiffErr);
                if (keep != used[i].Used) { used[i] = used[i] with { Used = keep }; changed = true; }
            }
            if (!changed) break;
        }
        var u = used.Where(p => p.Used).ToList();
        (zp, T) = Wls(u);
        double rms = Math.Sqrt(u.Average(p => Math.Pow(p.Diff - (zp + T * p.Color), 2)));
        var rng = new Random(38);
        var boots = new List<double>();
        for (int b = 0; b < 1000; b++)
        {
            var s = Enumerable.Range(0, u.Count).Select(_ => u[rng.Next(u.Count)]).ToList();
            if (s.Select(p => p.Color).Distinct().Count() < 3) continue;
            boots.Add(Wls(s).T);
        }
        double tErr = boots.Count > 10 ? Math.Sqrt(boots.Select(x => (x - boots.Average()) * (x - boots.Average())).Sum() / (boots.Count - 1)) : double.NaN;
        return (used, zp, T, tErr, rms);
    }

    private static (double Zp, double T) Wls(List<StarPoint> p)
    {
        double sw = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
        foreach (var q in p)
        {
            double w = 1.0 / Math.Max(1e-6, q.DiffErr * q.DiffErr);
            sw += w; sx += w * q.Color; sy += w * q.Diff; sxx += w * q.Color * q.Color; sxy += w * q.Color * q.Diff;
        }
        double d = sw * sxx - sx * sx;
        if (Math.Abs(d) < 1e-12) return (sy / sw, 0);
        double T = (sw * sxy - sx * sy) / d;
        return ((sy - T * sx) / sw, T);
    }
}
