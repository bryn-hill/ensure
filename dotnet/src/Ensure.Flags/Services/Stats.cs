namespace Ensure.Flags.Services;

/// <summary>Small, dependency-free statistics used for experiment results.</summary>
public static class Stats
{
    public const double Z95 = 1.959963984540054;

    /// <summary>Standard normal CDF (Abramowitz–Stegun 7.1.26 via erf, |error| &lt; 1.5e-7).</summary>
    public static double NormalCdf(double z) => 0.5 * (1 + Erf(z / Math.Sqrt(2)));

    public static double TwoSidedP(double z) => 2 * (1 - NormalCdf(Math.Abs(z)));

    private static double Erf(double x)
    {
        var sign = Math.Sign(x); x = Math.Abs(x);
        const double a1 = 0.254829592, a2 = -0.284496736, a3 = 1.421413741, a4 = -1.453152027, a5 = 1.061405429, p = 0.3275911;
        var t = 1 / (1 + p * x);
        var y = 1 - ((((a5 * t + a4) * t + a3) * t + a2) * t + a1) * t * Math.Exp(-x * x);
        return sign * y;
    }

    public sealed record Comparison(double Control, double Treatment, double AbsoluteDiff, double? RelativeLift, double CiLow, double CiHigh, double PValue);

    /// <summary>Two-proportion z-test (pooled for the p-value, unpooled for the confidence interval of the difference).</summary>
    public static Comparison? Proportions(long nC, long xC, long nT, long xT)
    {
        if (nC == 0 || nT == 0) return null;
        double pC = (double)xC / nC, pT = (double)xT / nT, diff = pT - pC;
        double pooled = (double)(xC + xT) / (nC + nT);
        double sePooled = Math.Sqrt(pooled * (1 - pooled) * (1.0 / nC + 1.0 / nT));
        double se = Math.Sqrt(pC * (1 - pC) / nC + pT * (1 - pT) / nT);
        double p = sePooled == 0 ? 1 : TwoSidedP(diff / sePooled);
        return new Comparison(pC, pT, diff, pC == 0 ? null : diff / pC, diff - Z95 * se, diff + Z95 * se, p);
    }

    /// <summary>Welch's t-test on per-user values, with a normal approximation (experiments have large samples).</summary>
    public static Comparison? Means(IReadOnlyList<double> control, IReadOnlyList<double> treatment)
    {
        if (control.Count < 2 || treatment.Count < 2) return null;
        var (mC, vC) = MeanVar(control);
        var (mT, vT) = MeanVar(treatment);
        var se = Math.Sqrt(vC / control.Count + vT / treatment.Count);
        var diff = mT - mC;
        var p = se == 0 ? 1 : TwoSidedP(diff / se);
        return new Comparison(mC, mT, diff, mC == 0 ? null : diff / mC, diff - Z95 * se, diff + Z95 * se, p);
    }

    public static (double Mean, double Variance) MeanVar(IReadOnlyList<double> xs)
    {
        double mean = xs.Average();
        double ss = xs.Sum(x => (x - mean) * (x - mean));
        return (mean, xs.Count > 1 ? ss / (xs.Count - 1) : 0);
    }

    /// <summary>
    /// Sample ratio mismatch: chi-square goodness of fit of observed counts against expected weights.
    /// A tiny p-value (below 0.001) usually means a bug in assignment or exposure logging, not a real effect.
    /// </summary>
    public static double SampleRatioPValue(IReadOnlyList<long> observed, IReadOnlyList<double> expectedShares)
    {
        var total = observed.Sum();
        if (total == 0 || observed.Count < 2) return 1;
        var shareSum = expectedShares.Sum();
        double chi = 0;
        for (int i = 0; i < observed.Count; i++)
        {
            var expected = total * expectedShares[i] / shareSum;
            if (expected > 0) chi += (observed[i] - expected) * (observed[i] - expected) / expected;
        }
        return ChiSquareSurvival(chi, observed.Count - 1);
    }

    /// <summary>P(X &gt; x) for a chi-square distribution with k degrees of freedom.</summary>
    public static double ChiSquareSurvival(double x, int k) => x <= 0 ? 1 : 1 - RegularizedGammaP(k / 2.0, x / 2.0);

    private static double RegularizedGammaP(double a, double x)
    {
        if (x < a + 1)
        {
            double sum = 1 / a, term = sum;
            for (int n = 1; n < 500; n++)
            {
                term *= x / (a + n);
                sum += term;
                if (Math.Abs(term) < Math.Abs(sum) * 1e-14) break;
            }
            return sum * Math.Exp(-x + a * Math.Log(x) - LogGamma(a));
        }
        // Continued fraction for Q(a, x) (Lentz's method).
        double b = x + 1 - a, c = 1 / 1e-300, d = 1 / b, h = d;
        for (int i = 1; i < 500; i++)
        {
            double an = -i * (i - a);
            b += 2;
            d = an * d + b; if (Math.Abs(d) < 1e-300) d = 1e-300;
            c = b + an / c; if (Math.Abs(c) < 1e-300) c = 1e-300;
            d = 1 / d;
            var delta = d * c;
            h *= delta;
            if (Math.Abs(delta - 1) < 1e-14) break;
        }
        return 1 - Math.Exp(-x + a * Math.Log(x) - LogGamma(a)) * h;
    }

    private static double LogGamma(double z)
    {
        double[] g = [676.5203681218851, -1259.1392167224028, 771.32342877765313, -176.61502916214059,
            12.507343278686905, -0.13857109526572012, 9.9843695780195716e-6, 1.5056327351493116e-7];
        if (z < 0.5) return Math.Log(Math.PI / Math.Abs(Math.Sin(Math.PI * z))) - LogGamma(1 - z);
        z -= 1;
        double x = 0.99999999999980993;
        for (int i = 0; i < g.Length; i++) x += g[i] / (z + i + 1);
        double t = z + g.Length - 0.5;
        return 0.5 * Math.Log(2 * Math.PI) + (z + 0.5) * Math.Log(t) - t + Math.Log(x);
    }
}
