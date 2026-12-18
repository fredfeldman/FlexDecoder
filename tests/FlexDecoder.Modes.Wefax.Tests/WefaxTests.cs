using System.IO.Compression;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Wefax.Tests;

public sealed class WefaxTests
{
    internal const double Rate = 8000;

    /// <summary>A test chart: a horizontal gradient, a grid, a diagonal line and a few solid blocks.</summary>
    internal static List<byte[]> Chart(int width, int lines)
    {
        var rows = new List<byte[]>();
        for (var y = 0; y < lines; y++)
        {
            var row = new byte[width];
            for (var x = 0; x < width; x++)
            {
                var v = 255 * x / width;
                if (x % 200 < 6 || y % 50 < 3)
                {
                    v = 0;
                }

                if (Math.Abs(x - (y * width / lines)) < 8)
                {
                    v = 0;
                }

                if (x > width / 2 && x < (width / 2) + 150 && y % 100 > 60)
                {
                    v = 255;
                }

                row[x] = (byte)v;
            }

            rows.Add(row);
        }

        return rows;
    }

    internal static List<WefaxEvent> Receive(float[] iq, WefaxReceiver? receiver = null, int block = 4000)
    {
        receiver ??= new WefaxReceiver(Rate);
        var events = new List<WefaxEvent>();
        for (var i = 0; i < iq.Length; i += block * 2)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(block * 2, iq.Length - i)), events);
        }

        return events;
    }

    /// <summary>Mean absolute difference per pixel, 0–255, over the lines both have.</summary>
    internal static double Error(IReadOnlyList<byte[]> expected, IReadOnlyList<byte[]> got)
    {
        var sum = 0.0;
        var n = 0;
        for (var y = 0; y < Math.Min(expected.Count, got.Count); y++)
        {
            for (var x = 0; x < expected[y].Length; x++)
            {
                sum += Math.Abs(expected[y][x] - got[y][x]);
                n++;
            }
        }

        return sum / Math.Max(1, n);
    }

    private static float[] Noisy(float[] iq, double snrDb, HfChannelProfile? profile = null, int seed = 1) =>
        HfChannelSimulator.Apply(iq, Rate, profile ?? HfChannelProfile.Awgn, 1, snrDb, 0, 0, 0, new Random(seed));

    [Fact]
    public void Clean_chart_is_straight_aligned_and_complete()
    {
        var chart = Chart(1809, 200);

        var events = Receive(WefaxEncoder.Encode(chart, Rate));

        var started = Assert.Single(events.OfType<WefaxStarted>());
        Assert.Equal(("start tone", "phasing", 120, 576), (started.StartedBy, started.Alignment, started.Lpm, started.Ioc));
        var image = Assert.Single(events.OfType<WefaxFinished>()).Image;
        Assert.Equal("stop tone", image.EndedBy);
        Assert.InRange(image.Lines.Count, 199, 201);
        // Lines go out live; the stop tone is confirmed 2 s in, and the image is trimmed then.
        Assert.InRange(events.OfType<WefaxLine>().Count(), 200, 206);
        Assert.True(Error(chart, image.Lines) < 4, $"error {Error(chart, image.Lines):0.0}");
    }

    [Theory]
    [InlineData(300)]
    [InlineData(-800)]
    public void Slant_is_measured_from_phasing(double ppm)
    {
        var chart = Chart(1809, 200);

        var image = Assert.Single(Receive(WefaxEncoder.Encode(chart, Rate, clockPpm: ppm)).OfType<WefaxFinished>()).Image;

        Assert.InRange(image.PeriodPpm, ppm - 10, ppm + 10);
        Assert.True(Error(chart, image.Lines) < 4, $"error {Error(chart, image.Lines):0.0}");
    }

    [Fact]
    public void Tuning_error_is_taken_from_the_start_tone()
    {
        var chart = Chart(1809, 100);

        var image = Assert.Single(Receive(WefaxEncoder.Encode(chart, Rate, offsetHz: 45)).OfType<WefaxFinished>()).Image;

        Assert.InRange(image.OffsetHz, 42, 48);
        Assert.True(Error(chart, image.Lines) < 5, $"error {Error(chart, image.Lines):0.0}");
    }

    [Theory]
    [InlineData(60, 288)]
    [InlineData(90, 576)]
    [InlineData(240, 576)]
    public void Line_rate_and_ioc_are_found(int lpm, int ioc)
    {
        var chart = Chart(WefaxSignal.PixelsPerLine(ioc), 80);

        var image = Assert.Single(Receive(WefaxEncoder.Encode(chart, Rate, lpm, ioc)).OfType<WefaxFinished>()).Image;

        Assert.Equal((lpm, ioc, WefaxSignal.PixelsPerLine(ioc)), (image.Lpm, image.Ioc, image.Width));
        Assert.True(Error(chart, image.Lines) < 5, $"error {Error(chart, image.Lines):0.0}");
    }

    [Fact]
    public void Noisy_chart_is_readable()
    {
        var chart = Chart(1809, 150);

        var image = Assert.Single(Receive(Noisy(WefaxEncoder.Encode(chart, Rate), 10)).OfType<WefaxFinished>()).Image;

        Assert.InRange(image.Lines.Count, 148, 152);
        Assert.True(Error(chart, image.Lines) < 30, $"error {Error(chart, image.Lines):0.0}");
    }

    [Fact]
    public void Chart_without_stop_tone_ends_when_the_signal_goes()
    {
        var chart = Chart(1809, 100);
        var iq = WefaxEncoder.Encode(chart, Rate, stopTone: false, tailSeconds: 0);
        // Receiver noise 50 dB below the signal.
        var silence = Noisy(new float[(int)(20 * Rate) * 2], 50, seed: 2);

        var image = Assert.Single(Receive([.. iq, .. silence]).OfType<WefaxFinished>()).Image;

        Assert.Equal("signal lost", image.EndedBy);
        Assert.InRange(image.Lines.Count, 100, 130);
    }

    [Fact]
    public void Manual_start_without_tones_or_phasing()
    {
        var chart = Chart(1809, 120);
        var iq = WefaxEncoder.Encode(chart, Rate, startTone: false, phasingSeconds: 0, stopTone: false, leadSeconds: 0, tailSeconds: 0);
        var receiver = new WefaxReceiver(Rate);
        var events = new List<WefaxEvent>();
        receiver.StartNow(events);

        events.AddRange(Receive(iq, receiver));
        receiver.StopNow(events);

        var image = Assert.Single(events.OfType<WefaxFinished>()).Image;
        Assert.Equal(("manual", "manual", "nominal"), (image.StartedBy, image.EndedBy, image.Alignment));
        Assert.InRange(image.Lines.Count, 119, 120);
        Assert.True(Error(chart, image.Lines) < 4, $"error {Error(chart, image.Lines):0.0}");
    }

    [Fact]
    public void Chart_without_start_tone_starts_on_its_phasing()
    {
        var chart = Chart(1809, 100);

        var events = Receive(WefaxEncoder.Encode(chart, Rate, startTone: false, clockPpm: 100));

        var image = Assert.Single(events.OfType<WefaxFinished>()).Image;
        Assert.Equal(("phasing", "phasing", "stop tone"), (image.StartedBy, image.Alignment, image.EndedBy));
        Assert.InRange(image.Lines.Count, 99, 101);
        Assert.True(Error(chart, image.Lines) < 4, $"error {Error(chart, image.Lines):0.0}");
    }

    [Fact]
    public void Noise_alone_starts_nothing()
    {
        var events = Receive(Noisy(new float[(int)(120 * Rate) * 2], -100, seed: 5));

        Assert.Empty(events);
    }

    [Fact]
    public void Png_has_the_image_and_text()
    {
        var rows = Chart(300, 20);
        using var ms = new MemoryStream();

        GrayPng.Write(ms, rows, new Dictionary<string, string> { ["Station"] = "DWD" });

        var png = ms.ToArray();
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png[..4]);
        var idat = IndexOf(png, "IDAT"u8.ToArray());
        var length = (png[idat - 4] << 24) | (png[idat - 3] << 16) | (png[idat - 2] << 8) | png[idat - 1];
        using var z = new ZLibStream(new MemoryStream(png, idat + 4, length), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        Assert.Equal(20 * 301, raw.Length);
        Assert.True(IndexOf(png, "Station\0DWD"u8.ToArray()) > 0);
    }

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        for (var i = 0; i + pattern.Length <= data.Length; i++)
        {
            if (data.AsSpan(i, pattern.Length).SequenceEqual(pattern))
            {
                return i;
            }
        }

        return -1;
    }
}
