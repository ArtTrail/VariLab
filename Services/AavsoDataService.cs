using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VariLab.Services;

/// <summary>
/// Period Analysis — downloads other observers' photometry of a star from the AAVSO International
/// Database (AID, through the VSX "api.delim" interface) and writes it as AAVSO Extended Format
/// files the tab loads like any other. One file per observer, so the tab's per-file/per-night
/// zero-point alignment can absorb each observer's calibration offset, and a bad observer can be
/// dropped from the list.
///
/// Kept: the chosen band only; CCD, DSLR and PEP observations (no visual estimates); not
/// "fainter than" limits; not flagged discrepant (val = T). Optionally the user's own observer
/// code is left out so nights already loaded from their own files aren't counted twice.
/// The "@@@" delimiter is used because observers' comment fields contain commas and pipes,
/// which shift the columns after them in the comma-delimited output.
/// </summary>
public static class AavsoDataService
{
    private const string VsxUrl = "https://vsx.aavso.org/index.php";
    private const string Delim = "@@@";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        // A long-observed star (e.g. RR Lyr) returns tens of thousands of rows; VSX can be slow.
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        c.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) VariLab/" + AppVersion.Version);
        c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        return c;
    }

    public sealed record Result(
        IReadOnlyList<string> Files, string Folder, int PointsKept, int ObserversKept,
        int ReturnedTotal, int OtherBand, int NotCcd, int Excluded, int OwnSkipped,
        int SmallObservers, int SmallObserverPoints, string? Error);

    private readonly record struct Obs(double Jd, double Mag, double Err, string Observer);

    public static double JdNow() => DateTime.UtcNow.ToOADate() + 2415018.5;

    /// <summary>Where downloads are saved: %AppData%\VariLab\AAVSO Data\{star band timestamp}\.</summary>
    public static readonly string DownloadRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VariLab", "AAVSO Data");

    /// <summary>True only for a file this service downloaded (inside <see cref="DownloadRoot"/>), so
    /// Delete Selected can never delete the user's own photometry.</summary>
    public static bool IsDownloadedFile(string path)
    {
        try
        {
            var root = Path.GetFullPath(DownloadRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>True when any AAVSO download is on disk (this session's or an earlier one's).</summary>
    public static bool AnyDownloadsOnDisk()
    {
        try { return Directory.Exists(DownloadRoot) && Directory.EnumerateFiles(DownloadRoot, "*", SearchOption.AllDirectories).Any(); }
        catch { return false; }
    }

    /// <summary>Delete every AAVSO download (the whole <see cref="DownloadRoot"/> folder, including
    /// downloads from earlier sessions). Returns the number of files deleted. Only ever touches
    /// that folder, never the user's own files.</summary>
    public static int DeleteAllDownloads()
    {
        if (!Directory.Exists(DownloadRoot)) return 0;
        int n = Directory.EnumerateFiles(DownloadRoot, "*", SearchOption.AllDirectories).Count();
        Directory.Delete(DownloadRoot, recursive: true);
        SessionLogService.Write($"[AAVSO data] deleted all downloads: {n} file(s) in {DownloadRoot}");
        return n;
    }

    /// <summary>Download <paramref name="star"/>'s AID photometry in <paramref name="band"/> between
    /// the two JDs and write one AAVSO file per observer with at least
    /// <paramref name="minPerObserver"/> points. Never throws for network/parse problems: the
    /// returned <see cref="Result.Error"/> says what went wrong.</summary>
    public static async Task<Result> DownloadAsync(string star, string band, double fromJd, double toJd,
        string? ownObserverCode, int minPerObserver, CancellationToken ct = default)
    {
        star = star.Trim(); band = band.Trim();
        Result Fail(string msg, int total = 0) => new([], "", 0, 0, total, 0, 0, 0, 0, 0, 0, msg);
        if (star.Length == 0) return Fail("No star name.");
        if (band.Length == 0) return Fail("No band.");

        string body;
        try
        {
            var url = $"{VsxUrl}?view=api.delim&ident={Uri.EscapeDataString(star)}" +
                      $"&fromjd={fromJd.ToString("F1", CultureInfo.InvariantCulture)}" +
                      $"&tojd={toJd.ToString("F1", CultureInfo.InvariantCulture)}&delimiter={Delim}";
            SessionLogService.Write($"[AAVSO data] requesting {url}");
            using var resp = await Http.GetAsync(url, ct);
            resp.EnsureSuccessStatusCode();
            body = await resp.Content.ReadAsStringAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Fail($"AAVSO download failed: {ex.Message}"); }

        var lines = body.Split('\n');
        if (lines.Length < 2 || !lines[0].Contains(Delim))
            return Fail("AAVSO returned no observations for this star (check the VSX spelling of the name).");

        var head = lines[0].TrimEnd('\r').Split(Delim);
        int Col(string name) => Array.FindIndex(head, h => h.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        int iJd = Col("JD"), iMag = Col("mag"), iErr = Col("uncert"), iBand = Col("band"), iBy = Col("by"),
            iFaint = Col("fainterThan"), iType = Col("obsType"), iVal = Col("val");
        if (iJd < 0 || iMag < 0 || iBand < 0 || iBy < 0)
            return Fail("AAVSO's reply was not in the expected format.");

        int total = 0, otherBand = 0, notCcd = 0, excluded = 0, own = 0;
        var kept = new List<Obs>();
        var bandCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string? ownCode = string.IsNullOrWhiteSpace(ownObserverCode) ? null : ownObserverCode.Trim();
        for (int k = 1; k < lines.Length; k++)
        {
            var line = lines[k].TrimEnd('\r');
            if (line.Length == 0) continue;
            var f = line.Split(Delim);
            if (f.Length < head.Length - 1) continue;
            total++;
            string F(int i) => i >= 0 && i < f.Length ? f[i].Trim() : "";
            if (F(iBand).Length > 0 && !F(iType).Equals("Visual", StringComparison.OrdinalIgnoreCase))
                bandCounts[F(iBand)] = bandCounts.GetValueOrDefault(F(iBand)) + 1;
            if (!F(iBand).Equals(band, StringComparison.OrdinalIgnoreCase)) { otherBand++; continue; }
            string type = F(iType);
            if (!(type.Equals("CCD", StringComparison.OrdinalIgnoreCase) || type.Equals("DSLR", StringComparison.OrdinalIgnoreCase)
                  || type.Equals("PEP", StringComparison.OrdinalIgnoreCase))) { notCcd++; continue; }
            if (F(iFaint) == "1" || F(iVal).Equals("T", StringComparison.OrdinalIgnoreCase)) { excluded++; continue; }
            if (!double.TryParse(F(iJd), NumberStyles.Float, CultureInfo.InvariantCulture, out var jd) ||
                !double.TryParse(F(iMag), NumberStyles.Float, CultureInfo.InvariantCulture, out var mag)) { excluded++; continue; }
            string by = F(iBy);
            if (ownCode is not null && by.Equals(ownCode, StringComparison.OrdinalIgnoreCase)) { own++; continue; }
            double.TryParse(F(iErr), NumberStyles.Float, CultureInfo.InvariantCulture, out var err);
            kept.Add(new Obs(jd, mag, err > 0 ? err : double.NaN, by.Length > 0 ? by : "unknown"));
        }

        var groups = kept.GroupBy(o => o.Observer, StringComparer.OrdinalIgnoreCase)
                         .OrderByDescending(g => g.Count()).ToList();
        var big = groups.Where(g => g.Count() >= minPerObserver).ToList();
        int smallObs = groups.Count - big.Count, smallPts = groups.Where(g => g.Count() < minPerObserver).Sum(g => g.Count());
        if (big.Count == 0)
            return new Result([], "", 0, 0, total, otherBand, notCcd, excluded, own, smallObs, smallPts,
                total == 0 ? "AAVSO has no observations of this star in that date range."
                           : $"No observer has at least {minPerObserver} usable {band} points in that date range." +
                             (bandCounts.Count > 0
                                 ? "  Bands AAVSO has for it (CCD/DSLR/PEP): " +
                                   string.Join(", ", bandCounts.OrderByDescending(b => b.Value).Take(6).Select(b => $"{b.Key} ({b.Value})")) + "."
                                 : ""));

        string safeStar = Sanitize(star);
        string folder = Path.Combine(DownloadRoot, $"{safeStar} {band} {DateTime.Now:yyyyMMdd_HHmmss}");
        var files = new List<string>();
        try
        {
            Directory.CreateDirectory(folder);
            var inv = CultureInfo.InvariantCulture;
            foreach (var g in big)
            {
                // Observation dates (UTC) of this observer's first and last point: shown in the file
                // name (what the Period Analysis list displays) and in a comment line in the file.
                double jd0 = g.Min(o => o.Jd), jd1 = g.Max(o => o.Jd);
                string d0 = JdToDate(jd0), d1 = JdToDate(jd1);
                string span = d0 == d1 ? d0 : $"{d0}_to_{d1}";
                int nNights = g.Select(o => Math.Floor(o.Jd - 0.5)).Distinct().Count();
                var sb = new StringBuilder();
                sb.AppendLine("#TYPE=Extended");
                sb.AppendLine($"#OBSCODE={g.Key}");
                sb.AppendLine($"#SOFTWARE=AAVSO International Database, downloaded by VariLab {AppVersion.Version}");
                sb.AppendLine("#DELIM=|");
                sb.AppendLine("#DATE=JD");
                sb.AppendLine("#OBSTYPE=CCD");
                sb.AppendLine($"# Observed {d0}{(d0 == d1 ? "" : " to " + d1)} UTC (JD {jd0.ToString("F4", inv)} to {jd1.ToString("F4", inv)}): " +
                              $"{g.Count()} points on {nNights} night(s), observer {g.Key}");
                sb.AppendLine("#NAME|DATE|MAG|MERR|FILT|TRANS|MTYPE|CNAME|CMAG|KNAME|KMAG|AMASS|GROUP|CHART|NOTES");
                foreach (var o in g.OrderBy(o => o.Jd))
                    sb.AppendLine($"{star}|{o.Jd.ToString("F5", inv)}|{o.Mag.ToString("F3", inv)}|" +
                                  $"{(double.IsNaN(o.Err) ? "na" : o.Err.ToString("F3", inv))}|{band}|na|STD|na|na|na|na|na|na|na|" +
                                  $"AAVSO International Database, observer {g.Key}");
                var path = Path.Combine(folder, $"{safeStar}_{band}_AID_{Sanitize(g.Key)}_{span}_aavso.txt");
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                files.Add(path);
            }
        }
        catch (Exception ex)
        {
            return new Result([], folder, 0, 0, total, otherBand, notCcd, excluded, own, smallObs, smallPts,
                $"Could not save the downloaded data: {ex.Message}");
        }

        SessionLogService.Write($"[AAVSO data] {star} {band}: {total} returned, {big.Sum(g => g.Count())} kept from " +
            $"{big.Count} observer(s); other band {otherBand}, visual/other type {notCcd}, limits/discrepant/unreadable {excluded}, " +
            $"own {own}, observers under {minPerObserver} points {smallObs} ({smallPts} pts) → {folder}");
        return new Result(files, folder, big.Sum(g => g.Count()), big.Count, total, otherBand, notCcd, excluded, own,
            smallObs, smallPts, null);
    }

    private static string JdToDate(double jd) =>
        DateTime.FromOADate(jd - 2415018.5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Sanitize(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var t = new string(s.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
        return t.Length == 0 ? "star" : t;
    }
}
