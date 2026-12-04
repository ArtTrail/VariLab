using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VariLab.Services;

/// <summary>
/// Shared Gaia DR3 TAP access for Comp Stars and Transforms.
///
/// 1. Rate-limit back-off: when a Gaia archive answers 429 (Too Many Requests) or 503 (busy),
///    the request is retried on the SAME server after waiting (the server's Retry-After if it
///    gives one, else 10 s, 20 s, 40 s), instead of moving straight to the next mirror — which
///    during an archive-wide rush (e.g. a data release) is usually just as busy.
/// 2. Saved copies: Gaia DR3 is a frozen catalog, so a query's answer never changes. Every
///    successful answer is saved under %AppData%\VariLab\GaiaCache and reused next time, so a
///    rerun of a field (another night, another method, a batch) needs no Gaia server at all.
///    Field (cone) searches match a saved copy whose center is within 10″ and whose radius and
///    magnitude limit match; other queries (GSPC magnitudes, Transforms standards) match exactly.
/// </summary>
public static class GaiaTapService
{
    // Heidelberg (gaia.ari.uni-heidelberg.de) was removed 2026-12-02: with the Gaia DR4 release
    // it dropped every gaiadr3.* table (queries now fail "Unknown table gaiadr3.gaia_source") and
    // serves gaiadr4.* only. ESA's archive still serves DR3.
    //
    // NASA/IPAC IRSA (added 2026-12-03) is the backup for gaia_source queries (Comp Stars). It
    // serves the full DR3 gaia_source under the name gaia_dr3_source, with ESA's column names,
    // but has NO synthetic_photometry_gspc table — so GSPC magnitudes and Transforms standards
    // stay ESA-only.
    public sealed record Endpoint(string Url, IReadOnlyDictionary<string, string> Tables)
    {
        public string Host => new Uri(Url).Host;

        /// <summary>The query rewritten for this server's table names, or null when the query
        /// uses a gaiadr3.* table this server doesn't carry.</summary>
        public string? Adapt(string adql)
        {
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(adql, @"gaiadr3\.\w+", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                if (!Tables.ContainsKey(m.Value.ToLowerInvariant())) return null;
            foreach (var (from, to) in Tables)
                adql = System.Text.RegularExpressions.Regex.Replace(adql, System.Text.RegularExpressions.Regex.Escape(from), to,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return adql;
        }
    }

    public static readonly Endpoint[] Endpoints =
    [
        new("https://gea.esac.esa.int/tap-server/tap/sync", new Dictionary<string, string>
        {
            ["gaiadr3.gaia_source"] = "gaiadr3.gaia_source",
            ["gaiadr3.synthetic_photometry_gspc"] = "gaiadr3.synthetic_photometry_gspc",
        }),
        new("https://irsa.ipac.caltech.edu/TAP/sync", new Dictionary<string, string>
        {
            ["gaiadr3.gaia_source"] = "gaia_dr3_source",
        }),
    ];

    private static readonly HttpClient Http = CreateHttp();
    private static HttpClient CreateHttp()
    {
        // Long timeout: a full field query took 27-31 s on Heidelberg with ESA down (2026-11-26)
        // and exceeded 60 s under load.
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"VariLab/{AppVersion.Version}");
        return h;
    }

    private static readonly int[] BusyWaitSeconds = [10, 20, 40];
    private const int MaxRetryAfterSeconds = 90;
    private const int MaxSavedQueries = 1000;

    // Not readonly so the test harness can point it at a scratch folder (via reflection).
    private static string _cacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VariLab", "GaiaCache");
    public static string CacheDir => _cacheDir;
    private static string IndexPath => Path.Combine(CacheDir, "fields.json");
    private static readonly SemaphoreSlim IndexLock = new(1, 1);

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>Runs an ADQL query; returns the CSV text (header row starts with
    /// <paramref name="firstColumn"/>). Uses a saved copy of the identical query if there is
    /// one. Throws if every server fails.</summary>
    public static async Task<string> QueryAsync(string adql, int maxRec, string label,
        CancellationToken ct, IProgress<string>? progress = null, string firstColumn = "source_id")
    {
        string key = Hash($"{maxRec}\n{Normalize(adql)}");
        string file = Path.Combine(CacheDir, $"q_{key}.csv");
        var saved = TryRead(file, firstColumn);
        if (saved is not null)
        {
            SessionLogService.Write($"[GaiaTap] {label}: using saved copy ({Path.GetFileName(file)})");
            Touch(file);
            return saved;
        }
        var csv = await FetchAsync(adql, maxRec, label, ct, progress, firstColumn);
        Save(file, csv);
        Prune();
        return csv;
    }

    /// <summary>A cone (field) search. Reuses a saved field whose center is within 10″ of
    /// (ra, dec) and whose radius (±2 % or ±10″), magnitude limit and row limit match — so the
    /// same target on another night (position moved a fraction of an arcsecond by the
    /// proper-motion correction) still hits the saved copy.</summary>
    public static async Task<string> QueryConeAsync(double ra, double dec, double radiusDeg,
        double magLimit, int maxRec, string adql, string label,
        CancellationToken ct, IProgress<string>? progress = null)
    {
        var hit = await FindFieldAsync(ra, dec, radiusDeg, magLimit, maxRec);
        if (hit is not null)
        {
            var saved = TryRead(Path.Combine(CacheDir, hit.File), "source_id");
            if (saved is not null)
            {
                SessionLogService.Write($"[GaiaTap] {label}: using saved Gaia field from {hit.Saved:yyyy-MM-dd} " +
                    $"(center {Sep(ra, dec, hit.Ra, hit.Dec):F1}″ away, r={hit.RadiusDeg * 60:F2}′, G<{hit.MagLimit:F1}) — no Gaia server needed");
                progress?.Report($"Gaia: using saved field ({label})");
                Touch(Path.Combine(CacheDir, hit.File));
                return saved;
            }
        }

        var csv = await FetchAsync(adql, maxRec, label, ct, progress, "source_id");
        var name = $"f_{Hash($"{ra:F6},{dec:F6},{radiusDeg:F6},{magLimit:F2},{maxRec},{DateTime.UtcNow.Ticks}")}.csv";
        Save(Path.Combine(CacheDir, name), csv);
        await AddFieldAsync(new FieldEntry(ra, dec, radiusDeg, magLimit, maxRec, name, DateTime.Now));
        Prune();
        return csv;
    }

    // ── Network with rate-limit back-off ──────────────────────────────────────

    private static async Task<string> FetchAsync(string adql, int maxRec, string label,
        CancellationToken ct, IProgress<string>? progress, string firstColumn)
    {
        string lastErr = "no response";
        // Servers that carry every table this query uses, each with the query in its own table names.
        var usable = Endpoints.Select(ep => (Ep: ep, Q: ep.Adapt(adql)))
                              .Where(x => x.Q is not null).ToList();
        for (int e = 0; e < usable.Count; e++)
        {
            var endpoint = usable[e].Ep.Url;
            var query    = usable[e].Q!;
            var host     = usable[e].Ep.Host;
            // With a backup server still to try, a busy server is left at once rather than waited
            // on (ESA's DR4-release rush lasted days); the last usable server gets the waits.
            int maxWaits = e < usable.Count - 1 ? 0 : BusyWaitSeconds.Length;
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["REQUEST"] = "doQuery",
                        ["LANG"]    = "ADQL",
                        ["FORMAT"]  = "csv",
                        ["MAXREC"]  = maxRec.ToString(CultureInfo.InvariantCulture),
                        ["QUERY"]   = query,
                    });
                    using var resp = await Http.PostAsync(endpoint, form, ct);
                    int code = (int)resp.StatusCode;

                    if ((resp.StatusCode == HttpStatusCode.TooManyRequests || resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                        && attempt < maxWaits)
                    {
                        int wait = BusyWaitSeconds[attempt];
                        var ra = resp.Headers.RetryAfter;
                        if (ra?.Delta is { } d) wait = (int)Math.Ceiling(d.TotalSeconds);
                        else if (ra?.Date is { } dt) wait = (int)Math.Ceiling((dt - DateTimeOffset.UtcNow).TotalSeconds);
                        wait = Math.Clamp(wait, 2, MaxRetryAfterSeconds);
                        string why = code == 429 ? "too many requests" : "busy";
                        SessionLogService.Write($"[GaiaTap] {label}: {host} HTTP {code} ({why}) — waiting {wait} s, retry {attempt + 1}/{BusyWaitSeconds.Length}");
                        progress?.Report($"⏳  Gaia archive {host} is busy ({why}) — waiting {wait} s before retrying ({attempt + 1}/{BusyWaitSeconds.Length})");
                        await Task.Delay(TimeSpan.FromSeconds(wait), ct);
                        continue;
                    }

                    var body = await resp.Content.ReadAsStringAsync(ct);
                    if (resp.IsSuccessStatusCode &&
                        body.TrimStart().StartsWith(firstColumn, StringComparison.OrdinalIgnoreCase))
                    {
                        if (e > 0)
                        {
                            SessionLogService.Write($"[GaiaTap] {label}: answered by backup server {host}");
                            progress?.Report($"Gaia: answered by backup server {host}");
                        }
                        return body;
                    }

                    bool isHtml = body.TrimStart().StartsWith("<", StringComparison.Ordinal);
                    lastErr = $"{host}: HTTP {code} {resp.ReasonPhrase}" +
                              (resp.IsSuccessStatusCode ? (isHtml ? " (a web page, not data — archive likely down for maintenance)" : " (unexpected response)") : "");
                    SessionLogService.Write($"[GaiaTap] {label}: {lastErr}");
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    lastErr = $"{host}: {ex.Message}";
                    SessionLogService.Write($"[GaiaTap] {label}: {host} failed: {ex.Message}");
                    break;
                }
            }
            if (e < usable.Count - 1)
                progress?.Report($"⟳  Gaia server {host} did not answer — trying backup {usable[e + 1].Ep.Host}");
        }
        throw new InvalidOperationException($"All Gaia servers failed ({lastErr}).");
    }

    // ── Saved copies ──────────────────────────────────────────────────────────

    private sealed record FieldEntry(double Ra, double Dec, double RadiusDeg, double MagLimit,
        int MaxRec, string File, DateTime Saved);

    private static async Task<FieldEntry?> FindFieldAsync(double ra, double dec, double radiusDeg, double magLimit, int maxRec)
    {
        await IndexLock.WaitAsync();
        try
        {
            double tolDeg = Math.Max(10.0 / 3600.0, radiusDeg * 0.02);
            return LoadIndex()
                .Where(f => f.MaxRec == maxRec
                         && Math.Abs(f.MagLimit - magLimit) < 0.01
                         && Math.Abs(f.RadiusDeg - radiusDeg) <= tolDeg
                         && Sep(ra, dec, f.Ra, f.Dec) <= 10.0
                         && File.Exists(Path.Combine(CacheDir, f.File)))
                .OrderBy(f => Sep(ra, dec, f.Ra, f.Dec))
                .FirstOrDefault();
        }
        catch { return null; }
        finally { IndexLock.Release(); }
    }

    private static async Task AddFieldAsync(FieldEntry entry)
    {
        await IndexLock.WaitAsync();
        try
        {
            var list = LoadIndex();
            list.Add(entry);
            Directory.CreateDirectory(CacheDir);
            File.WriteAllText(IndexPath, JsonSerializer.Serialize(list));
        }
        catch (Exception ex) { SessionLogService.Write($"[GaiaTap] could not update saved-field index: {ex.Message}"); }
        finally { IndexLock.Release(); }
    }

    private static List<FieldEntry> LoadIndex()
    {
        try
        {
            if (File.Exists(IndexPath))
                return JsonSerializer.Deserialize<List<FieldEntry>>(File.ReadAllText(IndexPath)) ?? [];
        }
        catch { }
        return [];
    }

    private static string? TryRead(string file, string firstColumn)
    {
        try
        {
            if (!File.Exists(file)) return null;
            var text = File.ReadAllText(file, Encoding.UTF8);
            return text.TrimStart().StartsWith(firstColumn, StringComparison.OrdinalIgnoreCase) ? text : null;
        }
        catch { return null; }
    }

    private static void Save(string file, string csv)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, csv, new UTF8Encoding(false));
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception ex) { SessionLogService.Write($"[GaiaTap] could not save Gaia answer: {ex.Message}"); }
    }

    private static void Touch(string file)
    {
        try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); } catch { }
    }

    /// <summary>Keeps the newest-used MaxSavedQueries answers; drops index entries whose file is gone.</summary>
    private static void Prune()
    {
        try
        {
            var files = new DirectoryInfo(CacheDir).GetFiles("*.csv")
                .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            if (files.Count <= MaxSavedQueries) return;
            foreach (var f in files.Skip(MaxSavedQueries)) f.Delete();
            IndexLock.Wait();
            try
            {
                var keep = LoadIndex().Where(f => File.Exists(Path.Combine(CacheDir, f.File))).ToList();
                File.WriteAllText(IndexPath, JsonSerializer.Serialize(keep));
            }
            finally { IndexLock.Release(); }
        }
        catch { }
    }

    /// <summary>Deletes every saved Gaia answer.</summary>
    public static int ClearSaved()
    {
        int n = 0;
        try
        {
            if (!Directory.Exists(CacheDir)) return 0;
            foreach (var f in Directory.GetFiles(CacheDir)) { File.Delete(f); n++; }
        }
        catch { }
        return n;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string Normalize(string adql) =>
        string.Join(" ", adql.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries));

    private static string Hash(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..24].ToLowerInvariant();

    /// <summary>Angular separation in arcseconds.</summary>
    private static double Sep(double ra1, double dec1, double ra2, double dec2)
    {
        double d2r = Math.PI / 180.0;
        double sd = Math.Sin((dec2 - dec1) * d2r / 2), sr = Math.Sin((ra2 - ra1) * d2r / 2);
        double a = sd * sd + Math.Cos(dec1 * d2r) * Math.Cos(dec2 * d2r) * sr * sr;
        return 2 * Math.Asin(Math.Min(1, Math.Sqrt(a))) / d2r * 3600.0;
    }
}
