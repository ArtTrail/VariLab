using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace VariLab.Services;

/// <summary>
/// Looks up a target's observations in the AAVSO International Database (AID) via the VSX
/// delimited API and summarizes them per photometric band, so a VariLab run's measured mean
/// magnitude can be vetted against real archive data IN THE SAME BAND. On-demand only (one
/// network call per target) — deliberately NOT part of the automatic per-run pipeline, so a
/// batch over many targets never fires a query per target.
/// </summary>
public static class AidVettingService
{
    public sealed record BandResult(string Band, int N, int Observers, double Median, double Mean, double Lo, double Hi);

    public sealed record Lookup(
        string Target,
        IReadOnlyDictionary<string, BandResult> ByBand,
        IReadOnlyList<string> AvailableBands,
        string? Error);

    // AAVSO's www server 403s requests with no User-Agent and 301-redirects those that have one.
    // The UA MUST live on DefaultRequestHeaders (not the per-request message): .NET drops custom
    // per-message headers when it auto-follows the 301, which would make the redirected request
    // UA-less and 403 again. On the client defaults it survives the redirect. Confirmed working.
    // Hit vsx.aavso.org directly: www.aavso.org 301-redirects here (www → aavso.org → vsx.aavso.org),
    // and going straight to the final host avoids any header loss across that redirect chain.
    private static readonly HttpClient Http = CreateClient();
    private const string VsxUrl = "https://vsx.aavso.org/index.php";

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        c.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) VariLab/1.6");
        c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        return c;
    }

    /// <summary>Fetch and summarize AID observations for <paramref name="target"/>. Fail-open:
    /// on any network/parse error returns a Lookup with Error set and no bands, never throws.</summary>
    public static async Task<Lookup> FetchAsync(string target, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(target))
            return new Lookup(target ?? "", new Dictionary<string, BandResult>(), Array.Empty<string>(), "No target name.");

        try
        {
            // Wide JD window (2015 → ~2027) captures essentially all modern CCD photometry.
            var url = $"{VsxUrl}?view=api.delim&ident={Uri.EscapeDataString(target)}" +
                      "&fromjd=2457000&tojd=2461700&delimiter=,";
            using var resp = await Http.GetAsync(url, ct);
            resp.EnsureSuccessStatusCode();
            var body = await resp.Content.ReadAsStringAsync(ct);

            var rows = ParseDelim(body);
            if (rows.Count == 0)
                return new Lookup(target, new Dictionary<string, BandResult>(), Array.Empty<string>(),
                    "No AID observations returned for this target.");

            // group by band
            var byBand = new Dictionary<string, BandResult>();
            foreach (var g in rows.GroupBy(r => r.Band))
            {
                var mags = g.Where(r => r.Mag.HasValue).Select(r => r.Mag!.Value).OrderBy(m => m).ToArray();
                if (mags.Length == 0) continue;
                int observers = g.Select(r => r.Observer).Where(o => !string.IsNullOrEmpty(o)).Distinct().Count();
                byBand[g.Key] = new BandResult(g.Key, mags.Length, observers,
                    Median(mags), mags.Average(), mags[0], mags[^1]);
            }
            var avail = byBand.Keys.OrderByDescending(b => byBand[b].N).ToList();
            return new Lookup(target, byBand, avail, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new Lookup(target, new Dictionary<string, BandResult>(), Array.Empty<string>(),
                $"AID lookup failed: {ex.Message}");
        }
    }

    private readonly record struct Row(double? Mag, string Band, string Observer);

    private static List<Row> ParseDelim(string body)
    {
        var rows = new List<Row>();
        var lines = body.Split('\n');
        if (lines.Length < 2) return rows;

        var header = SplitCsv(lines[0]);
        int iMag = Array.FindIndex(header, h => h.Trim().Equals("mag", StringComparison.OrdinalIgnoreCase));
        int iBand = Array.FindIndex(header, h => h.Trim().Equals("band", StringComparison.OrdinalIgnoreCase));
        int iBy = Array.FindIndex(header, h => h.Trim().Equals("by", StringComparison.OrdinalIgnoreCase));
        if (iMag < 0 || iBand < 0) return rows;

        for (int li = 1; li < lines.Length; li++)
        {
            var f = SplitCsv(lines[li]);
            if (f.Length <= Math.Max(iMag, iBand)) continue;
            double? mag = double.TryParse(f[iMag], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ? m : null;
            string band = f[iBand].Trim();
            string by = iBy >= 0 && iBy < f.Length ? f[iBy].Trim() : "";
            if (string.IsNullOrEmpty(band)) continue;
            rows.Add(new Row(mag, band, by));
        }
        return rows;
    }

    // Minimal CSV field split — AID 'comment' fields can contain commas but sit at the end,
    // well past the mag/band/by columns we read, so a plain split is safe for those columns.
    private static string[] SplitCsv(string line) => line.TrimEnd('\r').Split(',');

    private static double Median(double[] sorted)
    {
        int n = sorted.Length;
        return n % 2 == 1 ? sorted[n / 2] : 0.5 * (sorted[n / 2 - 1] + sorted[n / 2]);
    }
}
