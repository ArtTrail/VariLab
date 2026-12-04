using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace VariLab.Services;

/// <summary>
/// Issue #64 — frames the user has excluded (e.g. clouds, trailing, a bad frame) for a given input
/// directory. Excluded frames are skipped by Aperture and PSF Fit photometry, the Aperture Sweep,
/// the reference-frame field image and Pick Target — without moving or deleting any files. The
/// list is remembered per directory in %AppData%\VariLab\frame_exclusions.json.
/// </summary>
public static class FrameExclusionService
{
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VariLab", "frame_exclusions.json");
    private static readonly object Gate = new();
    private static Dictionary<string, HashSet<string>>? _cache;

    private static string Key(string dir) =>
        Path.GetFullPath(dir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();

    private static Dictionary<string, HashSet<string>> Load()
    {
        if (_cache is not null) return _cache;
        _cache = new Dictionary<string, HashSet<string>>();
        try
        {
            if (File.Exists(StorePath))
            {
                var raw = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(StorePath));
                if (raw is not null)
                    foreach (var (k, v) in raw)
                        _cache[k] = new HashSet<string>(v, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) { SessionLogService.Write($"[FrameExclusion] load failed: {ex.Message}"); }
        return _cache;
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            var raw = _cache!.Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(s => s).ToList());
            File.WriteAllText(StorePath, JsonSerializer.Serialize(raw, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { SessionLogService.Write($"[FrameExclusion] save failed: {ex.Message}"); }
    }

    /// <summary>File names (not paths) excluded in this directory.</summary>
    public static IReadOnlySet<string> GetExcluded(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return new HashSet<string>();
        lock (Gate)
            return Load().TryGetValue(Key(directory), out var s)
                ? new HashSet<string>(s, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public static void SetExcluded(string directory, IEnumerable<string> fileNames)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        lock (Gate)
        {
            var map = Load();
            var set = new HashSet<string>(fileNames.Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n))!, StringComparer.OrdinalIgnoreCase);
            if (set.Count == 0) map.Remove(Key(directory)); else map[Key(directory)] = set;
            Save();
        }
        SessionLogService.Write($"[FrameExclusion] {directory}: {GetExcluded(directory).Count} frame(s) excluded");
    }

    /// <summary>The given FITS paths minus the excluded ones (order preserved).</summary>
    public static string[] Filter(string directory, string[] files)
    {
        var ex = GetExcluded(directory);
        return ex.Count == 0 ? files : files.Where(f => !ex.Contains(Path.GetFileName(f))).ToArray();
    }

    /// <summary>All FITS frames in a directory that are not excluded — use wherever a reference frame
    /// or the frame list for measurement is needed.</summary>
    public static string[] FindIncludedFits(string directory) =>
        Filter(directory, FitsHeaderService.FindAllFits(directory));
}
