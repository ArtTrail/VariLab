using ClosedXML.Excel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace VariLab.Services;

/// <summary>
/// Loads and concatenates light-curve points from VariLab's per-run exports — AAVSO Extended
/// Format .txt files (NAME,DATE,MAG,MERR,FILT,…) and Report .xlsx ("Data" sheet: JD, {filter}mag,
/// MagErr, Airmass from row 3) — so period analysis can run on a multi-night curve for one target,
/// the way the validated NGC 5139 Python pipeline did by globbing per-night reports. JD/mag/err are
/// merged across files and sorted by time.
/// </summary>
public static class LightCurveFileLoader
{
    public sealed record Loaded(
        double[] Jd, double[] Mag, double[] Err,
        int FileCount,
        IReadOnlyList<string> Filters,
        IReadOnlyList<string> TargetNames,
        string? Warning)
    {
        /// <summary>Issue #70 — per point: index into <see cref="SourceFiles"/> (the file it came from).</summary>
        public int[] SourceIndex { get; init; } = [];
        /// <summary>Issue #70 — per point: its filter/band code ("" when unknown).</summary>
        public string[] PointFilter { get; init; } = [];
        /// <summary>Issue #70 — display names of the source files, indexed by <see cref="SourceIndex"/>.</summary>
        public IReadOnlyList<string> SourceFiles { get; init; } = [];
    }

    /// <summary>Parse and merge the given files. When <paramref name="targetFilter"/> is set, AAVSO
    /// rows whose NAME doesn't match it are skipped (xlsx has no name column, so those are taken as
    /// chosen). Unreadable files are skipped and noted in the warning.</summary>
    public static Loaded Load(IReadOnlyList<string> files, string? targetFilter)
    {
        var jd = new List<double>(); var mag = new List<double>(); var err = new List<double>();
        var filters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = new List<string>();
        int fileCount = 0;
        var src = new List<int>(); var pf = new List<string>();
        var sourceNames = new List<string>();

        foreach (var f in files)
        {
            int before = jd.Count;
            try
            {
                if (Path.GetExtension(f).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
                    ParseXlsx(f, jd, mag, err, filters, pf);
                else
                    ParseAavso(f, targetFilter, jd, mag, err, filters, targets, pf);
                if (jd.Count > before) fileCount++;
            }
            catch
            {
                skipped.Add(Path.GetFileName(f));
                // drop any partial rows from a file that failed midway, keeping the lists aligned
                if (jd.Count > before) { jd.RemoveRange(before, jd.Count - before); mag.RemoveRange(before, mag.Count - before); err.RemoveRange(before, err.Count - before); }
                if (pf.Count > before) pf.RemoveRange(before, pf.Count - before);
            }
            while (pf.Count < jd.Count) pf.Add("");
            int srcIdx = sourceNames.Count;
            sourceNames.Add(Path.GetFileName(f));
            while (src.Count < jd.Count) src.Add(srcIdx);
        }

        string? warn = null;
        if (filters.Count > 1)
            warn = $"Mixed filters loaded ({string.Join(", ", filters.OrderBy(s => s))}) — the period is still valid, " +
                   "but amplitude and mean magnitude mix bands.";
        if (skipped.Count > 0)
            warn = (warn is null ? "" : warn + "  ") + $"Skipped {skipped.Count} unreadable file(s): {string.Join(", ", skipped.Take(4))}" +
                   (skipped.Count > 4 ? "…" : "") + ".";

        var order = Enumerable.Range(0, jd.Count).ToArray();
        Array.Sort(order, (a, b) => jd[a].CompareTo(jd[b]));
        return new Loaded(
            order.Select(i => jd[i]).ToArray(),
            order.Select(i => mag[i]).ToArray(),
            order.Select(i => err[i]).ToArray(),
            fileCount, filters.OrderBy(s => s).ToList(), targets.OrderBy(s => s).ToList(), warn)
        {
            SourceIndex = order.Select(i => src[i]).ToArray(),
            PointFilter = order.Select(i => pf[i]).ToArray(),
            SourceFiles = sourceNames,
        };
    }

    /// <summary>Recursively find VariLab AAVSO export files (one per run) under a folder.</summary>
    public static IReadOnlyList<string> GatherAavsoFiles(string folder) =>
        !Directory.Exists(folder)
            ? Array.Empty<string>()
            : Directory.EnumerateFiles(folder, "*.txt", SearchOption.AllDirectories)
                .Where(p => Path.GetFileName(p).Contains("aavso", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p)
                .ToList();

    private static void ParseAavso(string path, string? targetFilter,
        List<double> jd, List<double> mag, List<double> err, HashSet<string> filters, HashSet<string> targets,
        List<string> pointFilter)
    {
        // Issue #71: exports from v1.6.0 on are pipe-delimited; older ones are comma-delimited.
        // Honor the file's own #DELIM= header (AAVSO also allows "comma"/"pipe" spelled out),
        // and split into at most 15 fields so commas inside NOTES never shift the columns.
        char delim = ',';
        foreach (var line in File.ReadLines(path))
        {
            var s = line.Trim();
            if (s.Length == 0) continue;
            if (s.StartsWith('#'))
            {
                if (s.StartsWith("#DELIM=", StringComparison.OrdinalIgnoreCase))
                {
                    var v = s[7..].Trim();
                    delim = v.Equals("comma", StringComparison.OrdinalIgnoreCase) ? ','
                          : v.Equals("pipe", StringComparison.OrdinalIgnoreCase) ? '|'
                          : v.Equals("tab", StringComparison.OrdinalIgnoreCase) ? '\t'
                          : v.Length > 0 ? v[0] : ',';
                }
                continue;
            }
            var f = s.Split(delim, 15);
            if (f.Length < 5) continue;
            string name = f[0].Trim();
            if (targetFilter is not null && !string.Equals(name, targetFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var j)) continue;
            if (!double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var m)) continue;
            double.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var e);
            jd.Add(j); mag.Add(m); err.Add(e > 0 ? e : double.NaN);
            targets.Add(name);
            if (!string.IsNullOrWhiteSpace(f[4])) filters.Add(f[4].Trim());
            pointFilter.Add(f[4].Trim());
        }
    }

    private static void ParseXlsx(string path,
        List<double> jd, List<double> mag, List<double> err, HashSet<string> filters, List<string> pointFilter)
    {
        using var wb = new XLWorkbook(path);
        var ws = wb.Worksheets.Contains("Data") ? wb.Worksheet("Data") : wb.Worksheet(1);

        // Row 2 is the header (JD, {filter}mag, MagErr, Airmass); data starts at row 3.
        string magHeader = ws.Cell(2, 2).GetString();   // e.g. "Rmag" → filter "R"
        string band = "";
        if (magHeader.EndsWith("mag", StringComparison.OrdinalIgnoreCase) && magHeader.Length > 3)
        {
            band = magHeader[..^3];
            filters.Add(band);
        }

        int last = ws.LastRowUsed()?.RowNumber() ?? 2;
        for (int r = 3; r <= last; r++)
        {
            var jc = ws.Cell(r, 1); var mc = ws.Cell(r, 2);
            if (!jc.TryGetValue(out double j) || !mc.TryGetValue(out double m)) continue;
            double e = ws.Cell(r, 3).TryGetValue(out double ev) ? ev : double.NaN;
            jd.Add(j); mag.Add(m); err.Add(e > 0 ? e : double.NaN);
            pointFilter.Add(band);
        }
    }
}
