namespace FlexDecoder.Identify.Tests;

public sealed class RicianTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(0.5)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(20)]
    [InlineData(100)]
    public void Envelope_spread_from_noise_matches_simulation(double k)
    {
        // A constant envelope (power k) in complex Gaussian noise (power 1): the magnitude's cv².
        // The old 1/(2k) is right only for a strong signal; weak, it took away more than noise causes.
        var r = new Random(1);
        double s1 = 0, s2 = 0;
        const int n = 200_000;
        for (var i = 0; i < n; i++)
        {
            var re = Math.Sqrt(k) + (Gauss(r) / Math.Sqrt(2));
            var im = Gauss(r) / Math.Sqrt(2);
            var m = Math.Sqrt((re * re) + (im * im));
            s1 += m;
            s2 += m * m;
        }

        var mean = s1 / n;
        var simulated = (s2 / n / (mean * mean)) - 1;
        Assert.InRange(FeatureExtractor.RicianCv2(k), (simulated * 0.97) - 1e-4, (simulated * 1.03) + 1e-4);
    }

    private static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
}
