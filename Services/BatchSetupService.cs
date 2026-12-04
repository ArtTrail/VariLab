using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VariLab.Services;

/// <summary>
/// Batch Process (Manual mode): what is saved for each target while it is configured on the
/// normal Comp Stars and Photometry tabs, and the batch file (Save Batch / Open Batch) that holds
/// the whole setup so it can be rerun on another night's frames.
/// </summary>
public static class BatchSetupService
{
    /// <summary>The target as the Data tab held it when its comps were saved.</summary>
    public sealed class TargetSnapshot
    {
        public string  Name        { get; set; } = "";
        public string  RaText      { get; set; } = "";
        public string  DecText     { get; set; } = "";
        public double  Epoch       { get; set; } = 2000.0;
        public string  PositionNote { get; set; } = "";
        public string? VsxName     { get; set; }
    }

    /// <summary>One selected comp row: which star, its label/glyph, and whether it is included.</summary>
    public sealed record CompRowSnapshot(int StarIndex, string? Label, string Glyph, string? Reason, bool Included);

    /// <summary>One rejected-candidate row as shown in the list.</summary>
    public sealed record RejectedRowSnapshot(int X, int Y, double? Mag, string? MagSource, string CatalogSource, string? Reason);

    /// <summary>Everything the Comp Stars tab holds after a selection (plus Field Viewer edits).</summary>
    public sealed class CompSnapshot
    {
        public TargetSnapshot Target { get; set; } = new();
        public List<GaiaCompService.CompStarInfo> Stars { get; set; } = [];
        public List<CompRowSnapshot> SelectedRows { get; set; } = [];
        public List<RejectedRowSnapshot> RejectedRows { get; set; } = [];
        public List<GaiaCompService.RejectedCompInfo> RejectedStars { get; set; } = [];
        public GaiaCompService.TargetStarInfo? TargetInfo { get; set; }
        public double? TargetRaCorrected { get; set; }
        public double? TargetDecCorrected { get; set; }
        public double? TargetGMag { get; set; }
        public double? TargetBpRp { get; set; }
        /// <summary>Target neighbors for the PSF engine, as [ra, dec] pairs; null = none known.</summary>
        public List<double[]>? TargetNeighbors { get; set; }
        public string? TargetNeighborWarning { get; set; }
        public string? ReferenceFramePath { get; set; }
        public List<GaiaCompService.FieldStarInfo> FieldStars { get; set; } = [];
        /// <summary>Kept in memory for the Aperture Preview's neighbor check while configuring;
        /// not written to the batch file (it can hold thousands of stars).</summary>
        [JsonIgnore] public List<GaiaCompService.CatalogStar> FieldCatalog { get; set; } = [];
        public string Log { get; set; } = "";
        public DateTime SavedUtc { get; set; } = DateTime.UtcNow;

        public int IncludedCount => SelectedRows.FindAll(r => r.Included).Count;
    }

    /// <summary>The Photometry tab's settings for one target.</summary>
    public sealed record PhotometrySnapshot(
        bool IsAperture, bool IsPsfFit,
        bool ApertureManual, double ApertureMultiplier,
        bool AnnulusFollowsAperture, double AnnulusInnerX, double AnnulusOuterX)
    {
        public string Describe() =>
            $"{(IsAperture ? "Aperture" : "")}{(IsAperture && IsPsfFit ? " + " : "")}{(IsPsfFit ? "PSF Fit" : "")}; " +
            (ApertureManual ? $"Manual aperture {ApertureMultiplier:0.##} × FWHM" : "Auto aperture") +
            (ApertureManual && !AnnulusFollowsAperture ? $", annulus {AnnulusInnerX:0.##}–{AnnulusOuterX:0.##} × aperture" : "");
    }

    public sealed class TargetEntry
    {
        public string Name { get; set; } = "";
        public string Mode { get; set; } = "Auto";       // "Auto" | "Manual"
        public bool Included { get; set; } = true;
        public CompSnapshot? Comps { get; set; }
        public PhotometrySnapshot? Photometry { get; set; }
    }

    public sealed class BatchFile
    {
        public string Format { get; set; } = "VariLab batch setup v1";
        public string VariLabVersion { get; set; } = AppVersion.Version;
        public DateTime SavedUtc { get; set; } = DateTime.UtcNow;
        /// <summary>The frames folder the setup was made on — for reference only; opening a batch
        /// keeps the Data tab's current folder, so the same setup can run on another night.</summary>
        public string FramesFolder { get; set; } = "";
        public string Filter { get; set; } = "";
        public List<TargetEntry> Targets { get; set; } = [];
        /// <summary>The Gaia stars all targets' comp searches downloaded, merged (each star once —
        /// the targets share the frames, so their catalogs mostly overlap), one compact line per
        /// star: "ra dec G gaiaId". Restored to every Manual target on Open Batch so the Aperture
        /// Preview's neighbor check works without re-running the comp selection.</summary>
        public List<string> FieldCatalog { get; set; } = [];
    }

    private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

    /// <summary>Merges the targets' field catalogs (each Gaia star once) into compact lines.</summary>
    public static List<string> PackCatalog(IEnumerable<IEnumerable<GaiaCompService.CatalogStar>> catalogs)
    {
        var seen = new HashSet<string>();
        var lines = new List<string>();
        foreach (var cat in catalogs)
            foreach (var s in cat)
            {
                string key = s.GaiaId ?? $"{s.Ra:F5},{s.Dec:F5}";
                if (!seen.Add(key)) continue;
                lines.Add(string.Create(Inv, $"{s.Ra:F7} {s.Dec:F7} {s.G:F3} {s.GaiaId ?? "-"}"));
            }
        return lines;
    }

    public static List<GaiaCompService.CatalogStar> UnpackCatalog(IEnumerable<string> lines)
    {
        var list = new List<GaiaCompService.CatalogStar>();
        foreach (var l in lines)
        {
            var p = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 3 || !double.TryParse(p[0], System.Globalization.NumberStyles.Float, Inv, out var ra)
                || !double.TryParse(p[1], System.Globalization.NumberStyles.Float, Inv, out var dec)
                || !double.TryParse(p[2], System.Globalization.NumberStyles.Float, Inv, out var g)) continue;
            list.Add(new GaiaCompService.CatalogStar(ra, dec, g, p.Length > 3 && p[3] != "-" ? p[3] : null));
        }
        return list;
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static void Save(string path, BatchFile file)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(file, Json));
    }

    public static BatchFile Load(string path)
    {
        var f = JsonSerializer.Deserialize<BatchFile>(File.ReadAllText(path), Json)
                ?? throw new InvalidDataException("Empty batch file.");
        if (!f.Format.StartsWith("VariLab batch setup", StringComparison.Ordinal))
            throw new InvalidDataException("Not a VariLab batch setup file.");
        return f;
    }
}
