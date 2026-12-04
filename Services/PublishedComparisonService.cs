using System;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VariLab.Services;

/// <summary>
/// Compares a period-analysis result with the published values in the AAVSO Variable Star Index
/// (VSX, which incorporates the GCVS and survey catalogs): period, amplitude/brightness range,
/// variable type, and the timing of maximum light (O−C against the VSX ephemeris).
/// </summary>
public static class PublishedComparisonService
{
    // vsx.aavso.org directly: www.aavso.org 403s requests without a browser User-Agent and its
    // redirect drops the header (see AidVettingService).
    private const string VsxObjectUrl = "https://vsx.aavso.org/index.php?view=api.object&ident={0}&format=json";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public sealed record VsxEntry(string Name, string Type, double? Period, double? Epoch,
                                  string MaxMag, string MinMag, string Oid, bool EpochUncertain = false)
    {
        public string Url => $"https://www.aavso.org/vsx/index.php?view=detail.top&oid={Oid}";
    }

    /// <summary>The VSX entry for <paramref name="name"/>, or null if VSX has none (or didn't answer).</summary>
    public static async Task<VsxEntry?> LookupAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        using var req = new HttpRequestMessage(HttpMethod.Get, string.Format(VsxObjectUrl, Uri.EscapeDataString(name.Trim())));
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (VariLab)");
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("VSXObject", out var o) || o.ValueKind != JsonValueKind.Object) return null;
        string S(string k) => o.TryGetProperty(k, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.GetRawText()) : "";
        if (S("Name").Length == 0) return null;
        return new VsxEntry(S("Name"), S("VariabilityType"), Num(S("Period")), Num(S("Epoch")),
                            S("MaxMag"), S("MinMag"), S("OID"), EpochUncertain: S("Epoch").Contains(':'));
    }

    /// <summary>A VSX number: strips the ":" (uncertain) and similar marks VSX appends.</summary>
    private static double? Num(string s)
    {
        s = s.Trim().TrimEnd(':', '?', ')').TrimStart('(').Trim();
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>A VSX magnitude field such as "13.95 V" or "(0.82) V" → (value, band, isAmplitude).</summary>
    private static (double? Value, string Band, bool IsAmplitude) Mag(string s)
    {
        s = s.Trim();
        bool amp = s.StartsWith("(");
        var parts = s.Replace("(", "").Replace(")", "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        double? v = parts.Length > 0 ? Num(parts[0].TrimStart('<', '>')) : null;
        return (v, parts.Length > 1 ? parts[1] : "", amp);
    }

    /// <summary>
    /// Plain-text comparison of our result with the VSX entry. <paramref name="ourBrightest"/> /
    /// <paramref name="ourFaintest"/> are the Fourier model's extremes; <paramref name="band"/> is
    /// the filter analyzed (compared against the band VSX quotes its range in).
    /// </summary>
    public static string Compare(VsxEntry v, double period, double periodErr, double amplitude,
                                 double ourBrightest, double ourFaintest, double epochMax, string band,
                                 string? suggestedType)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine($"VSX: {v.Name}   type {(v.Type.Length > 0 ? v.Type : "—")}   period {(v.Period is { } vp ? vp.ToString("F7", inv) + " d" : "—")}   range {v.MaxMag} – {v.MinMag}");

        // Period
        if (v.Period is { } p0 && p0 > 0)
        {
            double d = period - p0;
            double ratio = period / p0;
            string sig = periodErr > 0 ? $" = {Math.Abs(d) / periodErr:0.0}σ of our uncertainty" : "";
            string verdict = Math.Abs(ratio - 2) < 0.02 ? "⚠ ours is 2× VSX's: an alias, or VSX lists half the true period"
                           : Math.Abs(ratio - 0.5) < 0.01 ? "⚠ ours is ½ VSX's: an alias, or VSX lists twice the true period (common for eclipsing binaries)"
                           : periodErr > 0 && Math.Abs(d) <= 3 * periodErr ? "✓ agrees within 3σ"
                           : Math.Abs(d) / p0 < 1e-4 ? "≈ close (within 0.01%), but beyond our 3σ"
                           : "⚠ differs";
            sb.AppendLine($"Period: ours {period.ToString("F7", inv)} ± {periodErr.ToString("F7", inv)} d, VSX {p0.ToString("F7", inv)} d → " +
                          $"difference {d.ToString("+0.0000000;-0.0000000", inv)} d ({d / p0 * 1e6:+0;-0} ppm{sig})  {verdict}");
        }
        else sb.AppendLine("Period: VSX lists no period for this star.");

        // Brightness range / amplitude (only meaningful in the same band)
        var (mx, mxBand, mxIsAmp) = Mag(v.MaxMag);
        var (mn, mnBand, mnIsAmp) = Mag(v.MinMag);
        string vBand = mnBand.Length > 0 ? mnBand : mxBand;
        bool sameBand = vBand.Length > 0 && string.Equals(vBand, band, StringComparison.OrdinalIgnoreCase);
        if (mx is { } bright && mn is { } faintOrAmp)
        {
            double vAmp = mnIsAmp ? faintOrAmp : faintOrAmp - bright;
            string bandNote = sameBand ? "" : $"  (VSX range is in {(vBand.Length > 0 ? vBand : "an unstated band")}, ours in {band}: amplitudes differ between bands)";
            sb.AppendLine($"Amplitude: ours {amplitude.ToString("F2", inv)} mag, VSX {vAmp.ToString("F2", inv)} mag → {(amplitude - vAmp).ToString("+0.00;-0.00", inv)} mag{bandNote}");
            if (!mnIsAmp && sameBand)
                sb.AppendLine($"Brightness: ours {ourBrightest.ToString("F2", inv)} – {ourFaintest.ToString("F2", inv)}, VSX {bright.ToString("F2", inv)} – {faintOrAmp.ToString("F2", inv)} → " +
                              $"maximum {(ourBrightest - bright).ToString("+0.00;-0.00", inv)}, minimum {(ourFaintest - faintOrAmp).ToString("+0.00;-0.00", inv)} mag (+ = ours fainter)");
        }

        // Timing of maximum light against the VSX ephemeris (meaningful for pulsators, whose VSX
        // epoch is a time of maximum; for eclipsing binaries VSX's epoch is a minimum).
        if (v.Period is { } pe && pe > 0 && v.Epoch is { } e0 && double.IsFinite(epochMax))
        {
            double cycles = Math.Round((epochMax - e0) / pe);
            double oc = epochMax - (e0 + cycles * pe);
            sb.AppendLine($"Maximum light: ours JD {epochMax.ToString("F4", inv)}; VSX ephemeris predicts JD {(e0 + cycles * pe).ToString("F4", inv)} " +
                          $"({cycles:0} cycles after its epoch) → O−C {oc.ToString("+0.0000;-0.0000", inv)} d = {oc / pe:+0.00;-0.00} in phase" +
                          (v.Type.StartsWith("E", StringComparison.OrdinalIgnoreCase) ? "  (VSX epoch for an eclipsing binary is a minimum, so expect about ±0.5 here)" : "") +
                          (v.EpochUncertain ? "  (VSX marks its epoch as uncertain \":\")" : "") +
                          // Over many cycles a small period error adds up: say how much of the O−C
                          // the period difference alone would explain.
                          (Math.Abs(cycles) > 100 ? $"  (over {cycles:0} cycles, the period difference alone accounts for {(period - pe) * cycles:+0.000;-0.000} d)" : ""));
        }

        if (!string.IsNullOrWhiteSpace(suggestedType) && v.Type.Length > 0)
            sb.AppendLine($"Type: VariLab suggests {suggestedType}; VSX lists {v.Type}.");
        return sb.ToString().TrimEnd();
    }
}
