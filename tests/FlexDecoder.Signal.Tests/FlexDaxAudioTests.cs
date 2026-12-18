using System.Buffers.Binary;
using FlexDecoder.Signal.Flex;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.Tests;

public sealed class FlexDaxAudioTests
{
    private static FlexDaxAudioSource Create(int dax = 1) => new("192.0.2.1", 4992, dax, NullLoggerFactory.Instance);

    [Fact]
    public void Follows_the_slice_with_its_dax_channel()
    {
        var source = Create(dax: 2);

        source.OnStatus("slice 0 in_use=1 RF_frequency=7.074000 mode=DIGU dax=1");
        Assert.Null(source.SliceIndex);

        source.OnStatus("slice 1 in_use=1 RF_frequency=14.074000 mode=USB dax=2");
        Assert.Equal(1u, source.SliceIndex);
        Assert.Equal(14_074_000, source.CenterFrequencyHz);
        Assert.Equal(FlexDaxAudioSource.DaxAudioRate, source.SampleRate);
        Assert.Equal("USB", source.SliceMode);

        // A retune sends only the changed field.
        source.OnStatus("slice 1 RF_frequency=14.080000");
        Assert.Equal(14_080_000, source.CenterFrequencyHz);

        // The channel moves to another slice.
        source.OnStatus("slice 1 dax=0");
        Assert.Null(source.SliceIndex);
        source.OnStatus("slice 0 dax=2");
        Assert.Equal(0u, source.SliceIndex);
        Assert.Equal(7_074_000, source.CenterFrequencyHz);
    }

    [Fact]
    public void Ignores_other_status()
    {
        var source = Create();

        source.OnStatus("display pan 0x40000000 center=13.276000 daxiq_channel=1");
        source.OnStatus("slice list 0 1");

        Assert.Null(source.SliceIndex);
        Assert.Equal(0, source.CenterFrequencyHz);
    }

    [Fact]
    public void Decodes_int16_mono_and_float_stereo_left_channel()
    {
        var source = Create();

        var mono = new byte[4];
        BinaryPrimitives.WriteInt16BigEndian(mono, 16384);
        BinaryPrimitives.WriteInt16BigEndian(mono.AsSpan(2), -32768);
        Assert.Equal([0.5f, -1f], source.DecodePayload(0x0123, mono));

        // Float stereo: byte order is learned from a few packets first.
        var stereo = new byte[64];
        for (var i = 0; i < 16; i++)
        {
            BinaryPrimitives.WriteSingleBigEndian(stereo.AsSpan(i * 4), i % 2 == 0 ? 0.25f * (1 + (i / 2)) / 8 : -0.9f);
        }

        float[]? left = null;
        for (var i = 0; i < 5 && left is null; i++)
        {
            left = source.DecodePayload(0x03E3, stereo);
        }

        Assert.NotNull(left);
        Assert.Equal(8, left.Length);
        Assert.All(left, v => Assert.True(v > 0));
        Assert.Equal(0.25f / 8, left[0], 6);
    }
}
