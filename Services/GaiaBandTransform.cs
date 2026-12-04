namespace VariLab.Services;

/// <summary>
/// Transforms a target's Gaia DR3 G magnitude + (BP−RP) color to a Johnson–Cousins band, using
/// the official Gaia EDR3 → Johnson-Cousins relations (Riello et al. 2021, A&A 649, A3, Table C.2).
/// Used to give a catalog magnitude reference for vetting, especially when the AAVSO database has
/// no observations in the band actually observed. Only Johnson–Cousins V/R/I are covered (R and I
/// mean Cousins Rc/Ic, which is what AAVSO's 'R'/'I' codes are); returns null for an unsupported
/// band, a missing color, or a color outside the relations' calibrated range (−0.5 &lt; BP−RP &lt; 5),
/// where the polynomial fit isn't trustworthy. Typical transform scatter is ~0.03–0.05 mag, so
/// treat the result as a "within a few hundredths" check, not an exact value.
/// </summary>
public static class GaiaBandTransform
{
    /// <summary>Gaia G + (BP−RP) → the given band's magnitude, or null if not transformable.</summary>
    public static double? ToBand(double? g, double? bpRp, string band)
    {
        if (g is null || bpRp is null) return null;
        double x = bpRp.Value;
        if (x < -0.5 || x > 5.0) return null;   // outside the relations' calibrated color range

        // Table C.2 gives G − band as a polynomial in (BP−RP); band = G − (that polynomial).
        double gMinusBand = band.Trim().ToUpperInvariant() switch
        {
            "V"            => -0.02704 + 0.01424 * x - 0.2156 * x * x + 0.01426 * x * x * x,
            "R" or "RC"    => -0.02275 + 0.3961 * x - 0.1243 * x * x - 0.01396 * x * x * x + 0.003775 * x * x * x * x,
            "I" or "IC"    =>  0.01753 + 0.76 * x - 0.0991 * x * x,
            _              => double.NaN,   // Sloan / Clear / Stromgren etc. — no relation here
        };
        return double.IsNaN(gMinusBand) ? null : g.Value - gMinusBand;
    }

    /// <summary>True if <see cref="ToBand"/> can produce a value for this band (ignoring color range).</summary>
    public static bool Supports(string band) =>
        band.Trim().ToUpperInvariant() is "V" or "R" or "RC" or "I" or "IC";
}
