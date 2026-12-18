using FlexDecoder.Dsp;

namespace FlexDecoder.Identify;

/// <summary>A few seconds of a wideband I/Q stream, kept for detection, identification and trial decodes.</summary>
/// <param name="Samples">Interleaved I/Q.</param>
/// <param name="Rate">Complex samples per second.</param>
/// <param name="CentreHz">Frequency of 0 Hz.</param>
/// <param name="Start">When the first sample was received.</param>
/// <param name="Source">Stream name.</param>
public sealed record SignalCapture(float[] Samples, double Rate, double CentreHz, DateTimeOffset Start, string Source)
{
    public double Seconds => Samples.Length / 2 / Rate;

    public double LowHz => CentreHz - (Rate / 2);

    public double HighHz => CentreHz + (Rate / 2);

    /// <summary>Cuts out ± <paramref name="halfWidthHz"/> around <paramref name="centreHz"/>, decimated towards <paramref name="targetRate"/>.</summary>
    public (float[] Iq, double Rate) Extract(double centreHz, double halfWidthHz, double targetRate)
    {
        var limit = (0.5 * Rate) - Math.Abs(centreHz - CentreHz) - 1;
        halfWidthHz = Math.Min(halfWidthHz, limit * 0.95);
        var extractor = new ChannelExtractor(Rate, CentreHz, centreHz, 0, halfWidthHz, Math.Max(targetRate, 2.5 * halfWidthHz));
        var parts = new List<float[]>();
        var block = (int)Math.Min(Samples.Length / 2, Rate / 10) * 2;
        for (var i = 0; i < Samples.Length; i += block)
        {
            parts.Add(extractor.Process(Samples.AsSpan(i, Math.Min(block, Samples.Length - i))));
        }

        // Drop the filter's start-up.
        var skip = Math.Min(parts.Sum(p => p.Length), 2 * (int)Math.Ceiling(extractor.TapCount / (Rate / extractor.OutputRate)));
        return ([.. parts.SelectMany(p => p).Skip(skip)], extractor.OutputRate);
    }
}
