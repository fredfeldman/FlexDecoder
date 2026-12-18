using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Settings;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Tones;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Tones.Tests;

public sealed class SelcalTests(ITestOutputHelper output)
{
    private const double Rate = 4000;

    private static string RandomCode(Random random, bool classic = false)
    {
        var pool = Enumerable.Range(0, classic ? Selcal.ClassicTones : Selcal.FrequenciesHz.Length).OrderBy(_ => random.Next()).Take(4).ToArray();
        return Selcal.Format(pool[0], pool[1], pool[2], pool[3]);
    }

    /// <summary>The call through the channel, with noise at <paramref name="snrDb"/> (both tones' power over the noise in 3 kHz).</summary>
    private static float[] OnAir(float[] call, double snrDb, Random random, HfChannelProfile? profile = null, double toneAmplitude = 0.5)
    {
        // Power while the tones are on: two tones of the given amplitude.
        var power = 2 * toneAmplitude * toneAmplitude;
        return HfChannelSimulator.Apply(call, Rate, profile ?? HfChannelProfile.Awgn, power, snrDb, 0, 0, 0, random);
    }

    private static List<SelcalCall> Decode(float[] iq)
    {
        var receiver = new SelcalReceiver(Rate);
        var calls = new List<SelcalCall>();
        for (var i = 0; i < iq.Length; i += 2 * 400)
        {
            calls.AddRange(receiver.Process(iq.AsSpan(i, Math.Min(2 * 400, iq.Length - i))));
        }

        calls.AddRange(receiver.Flush());
        return calls;
    }

    private static float[] Noise(double seconds, Random random) =>
        HfChannelSimulator.Apply(new float[2 * (int)(seconds * Rate)], Rate, HfChannelProfile.Awgn, 0.5, 0, 0, 0, 0, random);

    [Fact]
    public void Tone_table_is_the_registrars()
    {
        Assert.Equal(32, Selcal.Designators.Length);
        Assert.Equal(32, Selcal.FrequenciesHz.Distinct().Count());
        Assert.DoesNotContain('I', Selcal.Designators);
        Assert.DoesNotContain('N', Selcal.Designators);
        Assert.DoesNotContain('O', Selcal.Designators);
        Assert.Equal(312.6, Selcal.FrequenciesHz[Selcal.IndexOf('A')]);
        Assert.Equal(1479.1, Selcal.FrequenciesHz[Selcal.IndexOf('S')]);
        Assert.Equal(329.2, Selcal.FrequenciesHz[Selcal.IndexOf('T')]);
        Assert.Equal(1557.8, Selcal.FrequenciesHz[Selcal.IndexOf('9')]);
    }

    [Theory]
    [InlineData("AB-CD", true)]
    [InlineData("abcd", true)]
    [InlineData("AA-CD", false)]
    [InlineData("AI-CD", false)]
    [InlineData("AB-C", false)]
    [InlineData("T1-Z9", true)]
    public void Codes_parse_by_the_rules(string code, bool valid) => Assert.Equal(valid, Selcal.TryParse(code, out _));

    [Fact]
    public void Pairs_are_written_lowest_first() => Assert.Equal("AB-CD", Selcal.Format(1, 0, 3, 2));

    [Fact]
    public void Decodes_random_codes_from_all_32_tones()
    {
        var random = new Random(11);
        for (var n = 0; n < 40; n++)
        {
            var code = RandomCode(random);
            var calls = Decode(OnAir(SelcalEncoder.Call(code, Rate), 10, random));
            var call = Assert.Single(calls);
            Assert.Equal(code, call.Code);
            Assert.InRange(call.FirstPulseSeconds, 0.9, 1.1);
            Assert.InRange(call.SecondPulseSeconds, 0.9, 1.1);
            Assert.InRange(call.GapSeconds, 0.1, 0.3);
            Assert.InRange(call.StartSeconds, 0.4, 0.6);
            Assert.InRange(call.MistuneHz, -1, 1);
        }
    }

    [Theory]
    [InlineData(0.75, 0.1)]
    [InlineData(1.25, 0.3)]
    [InlineData(0.75, 0.3)]
    [InlineData(1.25, 0.1)]
    public void Decodes_the_extremes_of_the_timing(double pulse, double gap)
    {
        var random = new Random(5);
        for (var n = 0; n < 10; n++)
        {
            var code = RandomCode(random);
            var call = Assert.Single(Decode(OnAir(SelcalEncoder.Call(code, Rate, pulseSeconds: pulse, gapSeconds: gap), 10, random)));
            Assert.Equal(code, call.Code);
        }
    }

    [Theory]
    [InlineData(-22)]
    [InlineData(-16)]
    [InlineData(-9)]
    [InlineData(-4)]
    [InlineData(4)]
    [InlineData(9)]
    [InlineData(16)]
    [InlineData(22)]
    public void Decodes_off_tune_and_reports_the_offset(double mistune)
    {
        var random = new Random(3);
        for (var n = 0; n < 10; n++)
        {
            var code = RandomCode(random);
            var call = Assert.Single(Decode(OnAir(SelcalEncoder.Call(code, Rate, mistuneHz: mistune), 10, random)));
            Assert.Equal(code, call.Code);
            Assert.InRange(call.MistuneHz, mistune - 1, mistune + 1);
        }
    }

    [Fact]
    public void Four_tone_fit_finds_every_code_at_any_offset()
    {
        // Exact frequencies, so only the fit is tested: every code at offsets across the range.
        var random = new Random(21);
        int right = 0, missed = 0;
        for (var n = 0; n < 2000; n++)
        {
            var tones = Enumerable.Range(0, 32).OrderBy(_ => random.Next()).Take(4).ToArray();
            var offset = (random.NextDouble() * 2 - 1) * 24;
            var heard = tones.Select(t => Selcal.FrequenciesHz[t] + offset + ((random.NextDouble() - 0.5) * 2)).ToArray();
            if (SelcalReceiver.Fit(heard) is { } fit)
            {
                Assert.Equal(Selcal.Format(tones[0], tones[1], tones[2], tones[3]), Selcal.Format(fit.Tones[0], fit.Tones[1], fit.Tones[2], fit.Tones[3]));
                Assert.InRange(fit.Offset, offset - 1, offset + 1);
                right++;
            }
            else
            {
                missed++;
            }
        }

        output.WriteLine($"Fit: {right} right, {missed} not taken (ambiguous) of 2000");
        Assert.True(missed <= 40, $"{missed} not taken");
    }

    [Fact]
    public void Decodes_tones_of_unequal_level()
    {
        var random = new Random(8);
        for (var n = 0; n < 10; n++)
        {
            var code = RandomCode(random);
            Assert.Equal(code, Assert.Single(Decode(OnAir(SelcalEncoder.Call(code, Rate, secondLevel: 0.5), 10, random))).Code);
        }
    }

    [Fact]
    public void Decodes_back_to_back_calls()
    {
        var random = new Random(4);
        var codes = Enumerable.Range(0, 5).Select(_ => RandomCode(random)).ToList();
        var iq = codes.SelectMany(c => SelcalEncoder.Call(c, Rate, leadSeconds: 0.6, tailSeconds: 0.6)).ToArray();
        Assert.Equal(codes, Decode(OnAir(iq, 10, random)).Select(c => c.Code));
    }

    [Fact]
    public void Decodes_most_calls_through_fading()
    {
        var random = new Random(9);
        var right = 0;
        for (var n = 0; n < 30; n++)
        {
            var code = RandomCode(random);
            var calls = Decode(OnAir(SelcalEncoder.Call(code, Rate), 6, random, HfChannelProfile.Moderate));
            Assert.All(calls, c => Assert.Equal(code, c.Code));
            right += calls.Count;
        }

        output.WriteLine($"Moderate fading, 6 dB: {right}/30");
        Assert.True(right >= 24, $"{right}/30");
    }

    [Fact]
    public void Noise_gives_nothing()
    {
        var receiver = new SelcalReceiver(Rate);
        var random = new Random(1);
        var calls = new List<SelcalCall>();
        for (var block = 0; block < 60; block++)
        {
            calls.AddRange(receiver.Process(Noise(10, random)));
        }

        calls.AddRange(receiver.Flush());
        Assert.Empty(calls);
        Assert.Equal(0, receiver.Pulses);
    }

    [Fact]
    public void Steady_tones_and_a_lone_pulse_give_nothing()
    {
        var random = new Random(2);

        // Two tones held for 6 s: far longer than a pulse.
        var steady = SelcalEncoder.Call("AB-CD", Rate, pulseSeconds: 6, secondPulseSeconds: 0, gapSeconds: 0);
        Assert.Empty(Decode(OnAir(steady, 15, random)));

        // One pulse alone.
        var lone = SelcalEncoder.Call("AB-CD", Rate, secondPulseSeconds: 0);
        Assert.Empty(Decode(OnAir(lone, 15, random)));

        // Two pulses of the same tones 0.2 s apart.
        var pulse = SelcalEncoder.Call("AB-CD", Rate, secondPulseSeconds: 0, gapSeconds: 0, leadSeconds: 0.5, tailSeconds: 0.2);
        Assert.Empty(Decode(OnAir([.. pulse, .. pulse], 15, random)));

        // Pulses too far apart.
        var a = SelcalEncoder.Call("AB-CD", Rate, gapSeconds: 1.0);
        Assert.Empty(Decode(OnAir(a, 15, random)));
    }

    [Fact]
    public void Speech_gives_nothing()
    {
        var random = new Random(6);
        var speech = Speech(300, random);
        Assert.Empty(Decode(OnAir(speech, 20, random, toneAmplitude: Math.Sqrt(HfChannelSimulator.MeanPower(speech) / 2))));
    }

    [Fact]
    public void A_call_inside_speech_is_heard()
    {
        var random = new Random(7);
        var speech = Speech(20, random);
        var call = SelcalEncoder.Call("FK-PS", Rate, leadSeconds: 0, tailSeconds: 0);
        var start = (int)(8 * Rate) * 2;
        for (var i = 0; i < call.Length; i++)
        {
            speech[start + i] = call[i];
        }

        var found = Assert.Single(Decode(OnAir(speech, 15, random)));
        Assert.Equal("FK-PS", found.Code);
        Assert.InRange(found.StartSeconds, 7.9, 8.1);
    }

    /// <summary>Speech-like USB at the channel's baseband: harmonics of a gliding pitch through two formants, in syllables up to 0.5 s.</summary>
    private static float[] Speech(double seconds, Random random)
    {
        var n = (int)(seconds * Rate);
        var result = new float[2 * n];
        var phases = new double[40];
        var pitch = 110 + (60 * random.NextDouble());
        var syllableEnd = 0;
        double level = 0, f1 = 600, f2 = 1600;
        for (var i = 0; i < n; i++)
        {
            if (i >= syllableEnd)
            {
                level = random.NextDouble() < 0.75 ? 0.3 + random.NextDouble() : 0;
                syllableEnd = i + (int)(Rate * (0.08 + (0.42 * random.NextDouble())));
                f1 = 300 + (600 * random.NextDouble());
                f2 = 900 + (1200 * random.NextDouble());
                pitch = Math.Clamp(pitch + (30 * (random.NextDouble() - 0.5)), 85, 260);
            }

            double re = 0, im = 0;
            for (var h = 1; h < phases.Length; h++)
            {
                var hz = h * pitch;
                if (hz is < 250 or > 1700)
                {
                    continue;
                }

                phases[h] += 2 * Math.PI * (hz - SelcalMode.AudioCentreHz) / Rate;
                var a = Math.Exp(-Math.Pow((hz - f1) / 150, 2)) + (0.7 * Math.Exp(-Math.Pow((hz - f2) / 200, 2))) + 0.03;
                re += a * Math.Cos(phases[h]);
                im += a * Math.Sin(phases[h]);
            }

            result[2 * i] = (float)(level * re * 0.3);
            result[(2 * i) + 1] = (float)(level * im * 0.3);
        }

        return result;
    }

    [Fact]
    public void Sensitivity()
    {
        var random = new Random(12);
        foreach (var snr in new[] { 6, 0, -3, -6, -9, -12 })
        {
            int right = 0, wrong = 0;
            for (var n = 0; n < 30; n++)
            {
                var code = RandomCode(random);
                foreach (var call in Decode(OnAir(SelcalEncoder.Call(code, Rate), snr, random)))
                {
                    if (call.Code == code)
                    {
                        right++;
                    }
                    else
                    {
                        wrong++;
                    }
                }
            }

            output.WriteLine($"AWGN {snr,3} dB: {right}/30 right, {wrong} wrong");
            Assert.Equal(0, wrong);
            if (snr >= -6)
            {
                Assert.True(right >= 28, $"{snr} dB: {right}/30");
            }
        }
    }

    [Fact]
    public void Mode_reports_the_call_at_its_time_and_marks_a_repeat()
    {
        var events = new List<DecodeEvent>();
        using var decoder = new SelcalMode().CreateDecoder(new ChannelContext(8_891_000, Rate, "test", events.Add));
        var random = new Random(13);
        var t0 = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        var iq = OnAir(SelcalEncoder.Call("GH-JM", Rate, leadSeconds: 2, tailSeconds: 3), 10, random);
        var second = OnAir(SelcalEncoder.Call("GH-JM", Rate, leadSeconds: 1, tailSeconds: 2), 10, random);
        var block = 2 * 1000;
        var all = iq.Concat(second).ToArray();
        for (var i = 0; i < all.Length; i += block)
        {
            decoder.Process(all.AsSpan(i, Math.Min(block, all.Length - i)), t0.AddSeconds(i / 2 / Rate));
        }

        decoder.Flush();
        var messages = events.OfType<DecodedMessage>().ToList();
        Assert.Equal(2, messages.Count);
        Assert.Equal("SELCAL GH-JM", messages[0].Summary);
        Assert.Equal("SELCAL GH-JM (repeat)", messages[1].Summary);
        Assert.InRange((messages[0].Time - t0).TotalSeconds, 1.9, 2.1);
        Assert.Contains(messages[0].Fields, f => f.Key == "System" && f.Value == "16-tone");
        Assert.Equal(8_891_000, messages[0].FrequencyHz);
    }

    private sealed class Settings : ISettingsService
    {
        public AppSettings Current { get; } = new();

        public void Save()
        {
        }
    }

    [Fact]
    public void Page_channels_are_decoded_while_switched_on()
    {
        var settings = new Settings();
        var mode = new SelcalMode(settings);
        Assert.Equal(SelcalSettings.DefaultChannelsKhz.Select(k => k * 1e3), mode.AutoChannelFrequencies);
        Assert.Contains(8_831_000.0, mode.AutoChannelFrequencies);

        var changed = 0;
        mode.AutoChannelsChanged += (_, _) => changed++;
        settings.Current.Selcal.ChannelsKhz = [8864, 8891];
        mode.ReloadChannels();
        Assert.Equal([8_864_000.0, 8_891_000.0], mode.AutoChannelFrequencies);

        settings.Current.Selcal.Enabled = false;
        mode.ReloadChannels();
        Assert.Empty(mode.AutoChannelFrequencies);
        Assert.Equal(2, changed);
        Assert.Empty(new SelcalMode().AutoChannelFrequencies);
    }

    [Fact]
    public void Calls_reach_the_page_but_trial_decodes_do_not()
    {
        var mode = new SelcalMode(new Settings());
        var heard = new List<SelcalReception>();
        mode.CallHeard += (_, r) => heard.Add(r);
        var random = new Random(14);
        var iq = OnAir(SelcalEncoder.Call("CE-HK", Rate), 10, random);

        using (var probe = mode.CreateDecoder(new ChannelContext(8_831_000, Rate, "probe", _ => { }, IsProbe: true)))
        {
            probe.Process(iq, DateTimeOffset.UnixEpoch);
            probe.Flush();
        }

        Assert.Empty(heard);

        using var decoder = mode.CreateDecoder(new ChannelContext(8_831_000, Rate, "test", _ => { }));
        decoder.Process(iq, DateTimeOffset.UnixEpoch);
        decoder.Flush();
        var reception = Assert.Single(heard);
        Assert.Equal("CE-HK", reception.Call.Code);
        Assert.Equal(8831, reception.ChannelKhz);
        Assert.False(reception.Repeat);
    }
}
