using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace VariLab.Services;

/// <summary>
/// Issue #64 — quick per-frame quality scan for the Field Viewer (mirrors TransitLab's Image
/// Analysis "Scan Files"): the sky background level of each frame (median of a subsampled grid of
/// pixels) and its robust noise, plus whether the frame is plate-solved. Frames whose background
/// sits more than k robust σ above the median of all frames — clouds, twilight, moonlight, dew —
/// are flagged, so the user can exclude them from photometry in one click.
/// </summary>
public static class FrameScanService
{
    public sealed record FrameStat(string Path, string Name, double Background, double Noise, bool HasWcs, string? Error);

    public static async Task<List<FrameStat>> ScanAsync(IReadOnlyList<string> files, IProgress<string>? progress,
                                                        CancellationToken ct)
    {
        var results = new FrameStat[files.Count];
        int done = 0;
        var opts = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Clamp(ConfigService.Current.MaxParallelWorkers, 1, Environment.ProcessorCount),
        };
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count), opts, async (i, token) =>
        {
            results[i] = await Task.Run(() => ScanOne(files[i]), token);
            int d = Interlocked.Increment(ref done);
            progress?.Report($"Scanning frame {d}/{files.Count}: {Path.GetFileName(files[i])}");
        });
        return results.ToList();
    }

    public static FrameStat ScanOne(string path)
    {
        string name = Path.GetFileName(path);
        try
        {
            var hdr = FitsHeaderService.Read(path);
            bool wcs = WcsService.ReadWcs(hdr) is not null;
            var img = PsfService.ReadFitsPixels(path);
            if (img is null) return new FrameStat(path, name, double.NaN, double.NaN, wcs, "pixel read failed");
            int rows = img.GetLength(0), cols = img.GetLength(1);
            int step = Math.Max(1, (int)Math.Sqrt((double)rows * cols / 200_000));
            var v = new List<double>(200_000);
            for (int y = 0; y < rows; y += step)
                for (int x = 0; x < cols; x += step)
                {
                    double p = img[y, x];
                    if (double.IsFinite(p)) v.Add(p);
                }
            if (v.Count == 0) return new FrameStat(path, name, double.NaN, double.NaN, wcs, "no finite pixels");
            double med = NumericsShared.Median(v);
            double mad = 1.4826 * NumericsShared.Mad(v);
            return new FrameStat(path, name, med, mad, wcs, null);
        }
        catch (Exception ex) { return new FrameStat(path, name, double.NaN, double.NaN, false, ex.Message); }
    }

    /// <summary>Indices of frames whose background is more than <paramref name="sigma"/> robust σ
    /// above the median background of all frames (σ from the MAD of the backgrounds), plus frames
    /// that failed to read or have no plate solution.</summary>
    public static HashSet<int> Flag(IReadOnlyList<FrameStat> stats, double sigma, out double median, out double robustSigma)
    {
        var bg = stats.Select(s => s.Background).Where(double.IsFinite).ToArray();
        median = bg.Length > 0 ? NumericsShared.Median(bg) : double.NaN;
        robustSigma = bg.Length > 2 ? 1.4826 * NumericsShared.Mad(bg) : double.NaN;
        var flagged = new HashSet<int>();
        for (int i = 0; i < stats.Count; i++)
        {
            var s = stats[i];
            if (s.Error is not null || !s.HasWcs) { flagged.Add(i); continue; }
            if (double.IsFinite(robustSigma) && robustSigma > 0 && s.Background > median + sigma * robustSigma) flagged.Add(i);
        }
        return flagged;
    }
}
