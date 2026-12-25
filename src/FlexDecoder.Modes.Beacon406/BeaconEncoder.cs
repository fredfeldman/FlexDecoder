namespace FlexDecoder.Modes.Beacon406;

/// <summary>
/// Makes what a beacon transmits, as complex baseband of unit amplitude, for tests: 160 ms of plain
/// carrier, then the message in biphase-L at 400 bit/s as phase modulation of ±1.1 rad (a 1 is
/// the phase advanced, then retarded; C/S T.001 figure 2.5).
/// </summary>
public static class BeaconEncoder
{
    public const double BitRate = 400;
    public const double CarrierSeconds = 0.160;
    public const double PhaseRadians = 1.1;

    /// <param name="bitRate">400 bit/s, ±1 % allowed.</param>
    /// <param name="riseSeconds">Time a phase change takes from 10 to 90 %: 50 to 250 µs.</param>
    public static float[] Encode(BeaconBits message, double sampleRate, double bitRate = BitRate, double riseSeconds = 150e-6)
    {
        var ramp = riseSeconds / 0.8;
        var n = (int)Math.Ceiling((CarrierSeconds + (message.Length / bitRate)) * sampleRate);
        var iq = new float[2 * n];
        for (var i = 0; i < n; i++)
        {
            var t = (i / sampleRate) - CarrierSeconds;
            var level = Level(message, t, bitRate);

            // A straight ramp centred on each change: the mean of the level over the ramp's length.
            if (Level(message, t - (ramp / 2), bitRate) != Level(message, t + (ramp / 2), bitRate))
            {
                level = 0;
                const int Steps = 16;
                for (var k = 0; k < Steps; k++)
                {
                    level += Level(message, t + (ramp * (((k + 0.5) / Steps) - 0.5)), bitRate) / Steps;
                }
            }

            iq[2 * i] = (float)Math.Cos(PhaseRadians * level);
            iq[(2 * i) + 1] = (float)Math.Sin(PhaseRadians * level);
        }

        return iq;
    }

    private static double Level(BeaconBits message, double t, double bitRate)
    {
        var half = (int)Math.Floor(t * bitRate * 2);
        if (half < 0 || half >= 2 * message.Length)
        {
            return 0;
        }

        return message[(half / 2) + 1] == ((half & 1) == 0) ? 1 : -1;
    }
}
