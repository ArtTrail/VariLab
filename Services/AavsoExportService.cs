using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace VariLab.Services;

/// <summary>
/// Writes the AAVSO Extended Format for ensemble differential photometry.
/// Format per exotic-proto's PHOTOMETRY_ROADMAP.md section 4.
/// TRANS is "NO" unless a transformation (color-term) correction was applied (issue #38).
/// The file is pipe-delimited and ASCII-only (issue #71) so it passes AAVSO WebObs validation.
/// CNAME="ENSEMBLE" is AAVSO's documented convention for ensemble comparison-star
/// photometry, where no single comp star name/magnitude applies. Since the Extended
/// Format record only carries the ensemble average (no per-comp fields), AAVSO's own
/// guidance is to list which comps were used in the NOTES field — see
/// https://www.aavso.org/comparison-star-and-check-star-labels-when-submitting-observations
/// </summary>
public static class AavsoExportService
{
    public record ExportRow(double Jd, double Mag, double MagErr, double? Airmass);

    /// <summary>
    /// Builds the "Ensemble comps: ..." NOTES-field text listing every selected comp star.
    /// AUID is used when the comp came from AAVSO VSP (the AAVSO-native identifier); comps
    /// sourced from Gaia/APASS/GSPC only (no AUID) are identified by Gaia DR3 source ID —
    /// a globally unique, publicly cross-referenceable catalog ID, in the same spirit AAVSO's
    /// own guidance already endorses using APASS/VizieR-sourced comps when no VSP chart exists.
    /// Semicolons separate entries (the file itself is pipe-delimited since issue #71).
    /// </summary>
    public static string BuildCompNotes(IReadOnlyList<GaiaCompService.CompStarInfo> comps)
    {
        if (comps.Count == 0) return "";

        var labels = comps.Select(c =>
            !string.IsNullOrWhiteSpace(c.Auid) ? c.Auid! :
            !string.IsNullOrWhiteSpace(c.GaiaId) ? $"GAIA DR3 {c.GaiaId}" :
            // Issue #64 — a comp the user added on the image: identify it by position
            c.CatalogSource == "Manual" || c.MagSource == "manual"
                ? $"manual RA {c.Ra.ToString("F5", CultureInfo.InvariantCulture)} Dec {c.Dec.ToString("F5", CultureInfo.InvariantCulture)} mag {(c.Mag ?? double.NaN).ToString("F3", CultureInfo.InvariantCulture)}" :
            "unlabeled");

        return $"Ensemble comps: {string.Join("; ", labels)}";
    }

    /// <summary>
    /// Detects meridian (pier) flips from the FITS PIERSIDE keyword captured per frame and
    /// builds a NOTES-field remark documenting them, e.g. "Meridian flip detected (pier West
    /// -> East at JD 2461222.82340)". AAVSO's own recommendation for a session that crosses a
    /// meridian flip is to submit the photometry as measured (no manual offset correction) and
    /// document the flip in NOTES for future analysts — this is generated automatically rather
    /// than relying on the observer to remember to add it by hand. Returns null when no
    /// PIERSIDE keyword was present or no flip occurred, so it never manufactures a note where
    /// there's nothing to say.
    /// </summary>
    public static string? BuildFlipNote(IReadOnlyList<PhotometryService.FramePoint> points)
    {
        var ordered = points
            .Where(p => !p.Rejected && !string.IsNullOrEmpty(p.PierSide))
            .OrderBy(p => p.Jd)
            .ToList();
        if (ordered.Count < 2) return null;

        var flips = new List<string>();
        for (int i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].PierSide != ordered[i - 1].PierSide)
            {
                flips.Add($"{ordered[i - 1].PierSide} -> {ordered[i].PierSide} at JD " +
                          ordered[i].Jd.ToString("F5", CultureInfo.InvariantCulture));
            }
        }

        if (flips.Count == 0) return null;
        return flips.Count == 1
            ? $"Meridian flip detected (pier {flips[0]})"
            : $"Meridian flips detected (pier {string.Join("; ", flips)})";
    }

    // Maps VariLab's internal filter codes (used for comp-star magnitude source lookup in
    // GaiaCompService) to a valid AAVSO Extended Format FILT code. AAVSO's uploader validates
    // FILT against a fixed ShortName list (https://vsx.aavso.org/index.php?view=api.bands) —
    // several codes VariLab accepts for comp-star matching aren't on that list and get silently
    // rejected as "unexpected" errors at upload time. Each mapping below targets the same band
    // GaiaCompService already treats the code as equivalent to (e.g. "L" is already looked up
    // against V-band comp magnitudes everywhere else in the pipeline, so it's submitted as CV
    // here too, rather than introducing a second, inconsistent notion of what "L" means).
    private static readonly Dictionary<string, string> AavsoFilterMap =
        new(System.StringComparer.OrdinalIgnoreCase)
    {
        ["L"]   = "CV",   // Luminance — not an AAVSO band; already V-band-calibrated internally
        ["C"]   = "CV",   // bare "Clear" — AAVSO's code for this is CV
        ["CBB"] = "CR",   // Blue-Blocking Clear — already R-band-calibrated internally
        ["Rc"]  = "R",    // AAVSO's ShortName for Cousins R is bare "R", not "Rc"
        ["Ic"]  = "I",    // AAVSO's ShortName for Cousins I is bare "I", not "Ic"
    };

    /// <summary>Translates a VariLab filter code to its AAVSO-valid equivalent for submission,
    /// passing through unchanged any code already on AAVSO's accepted list.</summary>
    public static string ToAavsoFilterCode(string filterCode) =>
        AavsoFilterMap.GetValueOrDefault(filterCode, filterCode);

    /// <summary>Field delimiter for the exported file. Issue #71: the NOTES field legitimately
    /// contains commas (crowding flags, sensor summary), which collided with "#DELIM=," and made
    /// AAVSO WebObs see ~18 columns instead of 15. A pipe never occurs in VariLab's notes, and is
    /// one of the delimiters AAVSO's Extended Format accepts; an AAVSO-accepted submission was
    /// produced with exactly this change (2026-10-24).</summary>
    public const char Delimiter = '|';

    /// <summary>Issue #71: AAVSO expects plain ASCII. Replaces typographic punctuation VariLab's
    /// own notes use (em/en dash, curly quotes, arrows, plus-minus, Greek letters) with ASCII
    /// equivalents, strips any other non-ASCII character, and replaces the delimiter itself so a
    /// field can never split a record.</summary>
    public static string ToAavsoAscii(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            switch (ch)
            {
                case '\u2014': sb.Append("--"); break;                  // em dash
                case '\u2013': case '\u2212': sb.Append('-'); break;    // en dash, minus sign
                case '\u2018': case '\u2019': sb.Append('\''); break;
                case '\u201C': case '\u201D': sb.Append('"'); break;
                case '\u2192': sb.Append("->"); break;                  // right arrow
                case '\u00B1': sb.Append("+/-"); break;
                case '\u00D7': sb.Append('x'); break;
                case '\u2026': sb.Append("..."); break;
                case '\u00B0': sb.Append(" deg"); break;
                case '\u03B4': sb.Append("delta"); break;
                case '\u0394': sb.Append("Delta"); break;
                case '\u03C3': sb.Append("sigma"); break;
                case '\r': case '\n': case '\t': sb.Append(' '); break;
                default:
                    if (ch == Delimiter) sb.Append('/');
                    else if (ch >= 32 && ch < 127) sb.Append(ch);
                    break;                                              // other non-ASCII: dropped
            }
        }
        return sb.ToString();
    }

    /// <param name="transformed">Issue #38: true when the magnitudes have had a transformation
    /// (color-term) correction applied; writes TRANS=YES. Default false = TRANS=NO, unchanged.</param>
    /// <param name="group">AAVSO GROUP field (e.g. a campaign ID); null/blank = "na".</param>
    public static string Build(
        string starName,
        string observerCode,
        string filterCode,
        string softwareName,
        IReadOnlyList<ExportRow> rows,
        string? notes = null,
        bool transformed = false,
        string? group = null)
    {
        string aavsoFilterCode = ToAavsoAscii(ToAavsoFilterCode(filterCode));
        string notesField = string.IsNullOrWhiteSpace(notes) ? "na" : ToAavsoAscii(notes);
        string groupField = string.IsNullOrWhiteSpace(group) ? "na" : ToAavsoAscii(group).Trim();
        string nameField  = string.IsNullOrWhiteSpace(starName) ? "na" : ToAavsoAscii(starName).Trim();
        string d = Delimiter.ToString();
        var sb = new StringBuilder();
        sb.AppendLine("#TYPE=Extended");
        sb.AppendLine($"#OBSCODE={(string.IsNullOrWhiteSpace(observerCode) ? "na" : ToAavsoAscii(observerCode).Trim())}");
        sb.AppendLine($"#SOFTWARE={ToAavsoAscii(softwareName)}");
        sb.AppendLine($"#DELIM={d}");
        sb.AppendLine("#DATE=JD");
        sb.AppendLine("#OBSTYPE=CCD");
        sb.AppendLine("#" + string.Join(d, "NAME", "DATE", "MAG", "MERR", "FILT", "TRANS", "MTYPE", "CNAME",
                                        "CMAG", "KNAME", "KMAG", "AMASS", "GROUP", "CHART", "NOTES"));

        foreach (var r in rows)
        {
            string amass = r.Airmass.HasValue ? r.Airmass.Value.ToString("F2", CultureInfo.InvariantCulture) : "na";
            sb.AppendLine(string.Join(d,
                nameField,
                r.Jd.ToString("F5", CultureInfo.InvariantCulture),
                r.Mag.ToString("F3", CultureInfo.InvariantCulture),
                r.MagErr.ToString("F3", CultureInfo.InvariantCulture),
                aavsoFilterCode,
                transformed ? "YES" : "NO",   // TRANS
                "STD",          // MTYPE
                "ENSEMBLE",     // CNAME
                "na",           // CMAG
                "na",           // KNAME
                "na",           // KMAG
                amass,
                groupField,     // GROUP
                "na",           // CHART
                notesField));   // NOTES
        }

        return sb.ToString();
    }

    /// <summary>Writes an export produced by <see cref="Build"/> as plain ASCII (issue #71).</summary>
    public static void WriteFile(string path, string text) =>
        System.IO.File.WriteAllText(path, text, Encoding.ASCII);
}
