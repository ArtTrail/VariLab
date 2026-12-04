using System;
using System.Collections.Generic;
using System.Linq;

namespace VariLab.Services;

/// <summary>
/// Times of maximum light, one per pulsation cycle that the data cover around maximum, and their
/// O−C against the Period Analysis ephemeris (epoch of maximum E0, period P). The standard way to
/// follow a pulsator's timing: Blazhko phase modulation shows as a wave in O−C (and in the
/// brightness at maximum) with period P_B; a slow period change shows as a curve.
///
/// Method, per cycle n: take the points within ±0.3 P of the predicted maximum E0 + n·P; find the
/// brightest (after a 3-point running median, so one outlier can't win); require data on both
/// sides of it (within 0.02–0.06 P) and 7+ points within ±0.06 P; fit a weighted parabola to those
/// points; its vertex is the time and magnitude of maximum. A cycle whose vertex lands more than
/// 0.03 P from the brightest point, or opens the wrong way, is skipped (maximum not covered).
/// The timing error is from the parabola-fit covariance.
/// </summary>
public static class MaximaTimingService
{
    public sealed record Maximum(int Cycle, double TimeJd, double TimeErr, double Mag, double OC, int N);

    public static List<Maximum> Find(IReadOnlyList<double> jdIn, IReadOnlyList<double> magIn, IReadOnlyList<double> errIn,
                                     double periodD, double epochJd)
    {
        var res = new List<Maximum>();
        if (!(periodD > 0) || !double.IsFinite(epochJd)) return res;
        var idx = Enumerable.Range(0, Math.Min(jdIn.Count, magIn.Count))
            .Where(i => double.IsFinite(jdIn[i]) && double.IsFinite(magIn[i])).OrderBy(i => jdIn[i]).ToArray();
        if (idx.Length < 10) return res;
        var t = idx.Select(i => jdIn[i]).ToArray();
        var m = idx.Select(i => magIn[i]).ToArray();
        var e = idx.Select(i => i < errIn.Count && errIn[i] > 0 && double.IsFinite(errIn[i]) ? errIn[i] : 0.02).ToArray();
        double P = periodD;

        int n0 = (int)Math.Floor((t[0] - epochJd) / P) - 1, n1 = (int)Math.Ceiling((t[^1] - epochJd) / P) + 1;
        for (int n = n0; n <= n1; n++)
        {
            double tc = epochJd + n * P;
            var win = Enumerable.Range(0, t.Length).Where(i => Math.Abs(t[i] - tc) <= 0.3 * P).ToArray();
            if (win.Length < 10) continue;
            // 3-point running median (in time order) to pick the brightest point robustly
            int kb = -1; double bestMed = double.MaxValue;
            for (int j = 1; j < win.Length - 1; j++)
            {
                double a = m[win[j - 1]], b = m[win[j]], c = m[win[j + 1]];
                double med = Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
                if (med < bestMed) { bestMed = med; kb = win[j]; }
            }
            if (kb < 0) continue;
            double tb = t[kb];
            var loc = win.Where(i => Math.Abs(t[i] - tb) <= 0.06 * P).ToArray();
            bool before = loc.Any(i => t[i] < tb - 0.02 * P), after = loc.Any(i => t[i] > tb + 0.02 * P);
            if (loc.Length < 7 || !before || !after) continue;

            // weighted parabola m = a + b·x + c·x², x = t − tb
            double S(Func<int, double> f) => loc.Sum(f);
            double W(int i) => 1.0 / (e[i] * e[i]);
            double X(int i) => t[i] - tb;
            double s0 = S(W), s1 = S(i => W(i) * X(i)), s2 = S(i => W(i) * X(i) * X(i)), s3 = S(i => W(i) * Math.Pow(X(i), 3)), s4 = S(i => W(i) * Math.Pow(X(i), 4));
            double y0 = S(i => W(i) * m[i]), y1 = S(i => W(i) * X(i) * m[i]), y2 = S(i => W(i) * X(i) * X(i) * m[i]);
            var A = new[] { new[] { s0, s1, s2 }, new[] { s1, s2, s3 }, new[] { s2, s3, s4 } };
            double[] cf;
            try { cf = NumericsShared.SolveSpd(A, new[] { y0, y1, y2 }); } catch { continue; }
            if (cf is not { Length: 3 } || !(cf[2] > 0)) continue;           // must open upward (a brightness peak)
            double xv = -cf[1] / (2 * cf[2]);
            if (Math.Abs(xv) > 0.03 * P) continue;
            double magMax = cf[0] + cf[1] * xv + cf[2] * xv * xv;

            // timing error from the fit covariance: x_v = −b/(2c); scale by the reduced χ²
            double chi2 = loc.Sum(i => W(i) * Math.Pow(m[i] - (cf[0] + cf[1] * X(i) + cf[2] * X(i) * X(i)), 2));
            double red = loc.Length > 3 ? Math.Max(1.0, chi2 / (loc.Length - 3)) : 1.0;
            double err = double.NaN;
            try
            {
                var inv = Invert3(A);
                if (inv is not null)
                {
                    double db = -1 / (2 * cf[2]), dc = cf[1] / (2 * cf[2] * cf[2]);
                    double v = red * (db * db * inv[1, 1] + dc * dc * inv[2, 2] + 2 * db * dc * inv[1, 2]);
                    if (v > 0) err = Math.Sqrt(v);
                }
            }
            catch { }
            double tMax = tb + xv;
            res.Add(new Maximum(n, tMax, err, magMax, tMax - tc, loc.Length));
        }
        return res;
    }

    private static double[,]? Invert3(double[][] a)
    {
        double det = a[0][0] * (a[1][1] * a[2][2] - a[1][2] * a[2][1])
                   - a[0][1] * (a[1][0] * a[2][2] - a[1][2] * a[2][0])
                   + a[0][2] * (a[1][0] * a[2][1] - a[1][1] * a[2][0]);
        if (Math.Abs(det) < 1e-300) return null;
        var r = new double[3, 3];
        r[0, 0] = (a[1][1] * a[2][2] - a[1][2] * a[2][1]) / det;
        r[0, 1] = (a[0][2] * a[2][1] - a[0][1] * a[2][2]) / det;
        r[0, 2] = (a[0][1] * a[1][2] - a[0][2] * a[1][1]) / det;
        r[1, 0] = (a[1][2] * a[2][0] - a[1][0] * a[2][2]) / det;
        r[1, 1] = (a[0][0] * a[2][2] - a[0][2] * a[2][0]) / det;
        r[1, 2] = (a[0][2] * a[1][0] - a[0][0] * a[1][2]) / det;
        r[2, 0] = (a[1][0] * a[2][1] - a[1][1] * a[2][0]) / det;
        r[2, 1] = (a[0][1] * a[2][0] - a[0][0] * a[2][1]) / det;
        r[2, 2] = (a[0][0] * a[1][1] - a[0][1] * a[1][0]) / det;
        return r;
    }
}
