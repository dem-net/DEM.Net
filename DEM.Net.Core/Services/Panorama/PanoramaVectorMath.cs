using System;
using System.Numerics;

namespace DEM.Net.Core.Panorama;

/// <summary>
/// SIMD helpers for the panorama geometry (<see cref="Vector{T}"/>: 2 doubles with NEON, 4 with AVX2, 8 with
/// AVX-512). .NET has vector Log but no vector Atan, hence <see cref="Atan"/>.
/// </summary>
internal static class PanoramaVectorMath
{
    // Cephes atan, double precision: atan(x) = x + x·z·P(z)/Q(z), z = x², after reduction to |x| ≤ tan(π/8)
    private const double P0 = -8.750608600031904122785E-1, P1 = -1.615753718733365076637E1, P2 = -7.500855792314704667340E1,
        P3 = -1.228866684490136173410E2, P4 = -6.485021904942025371773E1;
    private const double Q0 = 2.485846490142306297962E1, Q1 = 1.650270098316988542046E2, Q2 = 4.328810604912902668951E2,
        Q3 = 4.853903996359136964868E2, Q4 = 1.945506571482613964425E2;
    private const double Tan3PiOver8 = 2.41421356237309504880, TanPiOver8Ish = 0.66;

    /// <summary>Arc tangent of each element, within a few ulps of <see cref="Math.Atan"/>.</summary>
    public static Vector<double> Atan(Vector<double> x)
    {
        var sign = Vector.LessThan(x, Vector<double>.Zero);
        var a = Vector.Abs(x);

        // a > tan(3π/8): atan(a) = π/2 − atan(1/a); a > 0.66: atan(a) = π/4 + atan((a − 1)/(a + 1))
        var big = Vector.GreaterThan(a, new Vector<double>(Tan3PiOver8));
        var mid = Vector.AndNot(Vector.GreaterThan(a, new Vector<double>(TanPiOver8Ish)), big);
        var one = Vector<double>.One;
        var reduced = Vector.ConditionalSelect(big, -one / a, Vector.ConditionalSelect(mid, (a - one) / (a + one), a));
        var offset = Vector.ConditionalSelect(big, new Vector<double>(Math.PI / 2),
            Vector.ConditionalSelect(mid, new Vector<double>(Math.PI / 4), Vector<double>.Zero));

        var z = reduced * reduced;
        var p = (((new Vector<double>(P0) * z + new Vector<double>(P1)) * z + new Vector<double>(P2)) * z + new Vector<double>(P3)) * z
            + new Vector<double>(P4);
        var q = ((((z + new Vector<double>(Q0)) * z + new Vector<double>(Q1)) * z + new Vector<double>(Q2)) * z + new Vector<double>(Q3)) * z
            + new Vector<double>(Q4);
        var r = offset + reduced + reduced * z * p / q;
        return Vector.ConditionalSelect(sign, -r, r);
    }
}
