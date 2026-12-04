using System;

namespace VariLab.Services;

/// <summary>
/// Parses RA/Dec text fields that may be entered as plain decimal degrees or as
/// sexagesimal (RA: hours:minutes:seconds, Dec: degrees:minutes:seconds) — the
/// format FITS headers (OBJCTRA/OBJCTDEC) and most astronomy references use.
/// </summary>
public static class CoordinateParser
{
    /// <summary>Parse RA. Sexagesimal input is hours (converted ×15 to degrees).</summary>
    public static bool TryParseRa(string text, out double degrees)
        => TryParseSexagesimal(text, hoursToDegrees: true, out degrees);

    /// <summary>Parse Dec. Sexagesimal input is degrees (sign taken from the first token).</summary>
    public static bool TryParseDec(string text, out double degrees)
        => TryParseSexagesimal(text, hoursToDegrees: false, out degrees);

    private static bool TryParseSexagesimal(string text, bool hoursToDegrees, out double degrees)
    {
        degrees = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();

        // Plain decimal degrees — the common case. Routed through NumericParseService so a
        // comma-decimal locale user (e.g. "213,9153") parses correctly. Guarded against ':' and
        // ' ' so a colon- or space-separated sexagesimal value isn't swallowed here — Normalize
        // strips spaces, which would otherwise mash "14 15 39.7" into one bogus number.
        if (!text.Contains(':') && !text.Contains(' ') && NumericParseService.TryParse(text, out var plain))
        {
            degrees = plain;
            return true;
        }

        // Sexagesimal: "HH:MM:SS", "HH MM SS", "+DD:MM:SS", "-DD MM SS.S", 2- or 3-component.
        // Each component is parsed locale-tolerantly too, so "14:15:39,7" works on a comma locale.
        var parts = text.Split([':', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 3) return false;

        bool negative = parts[0].StartsWith('-');
        if (!NumericParseService.TryParse(parts[0].TrimStart('+', '-'), out var p0)) return false;
        if (!NumericParseService.TryParse(parts[1], out var p1)) return false;
        double p2 = 0;
        if (parts.Length == 3 && !NumericParseService.TryParse(parts[2], out p2)) return false;

        double magnitude = p0 + p1 / 60.0 + p2 / 3600.0;
        if (negative) magnitude = -magnitude;
        degrees = hoursToDegrees ? magnitude * 15.0 : magnitude;
        return true;
    }
}
