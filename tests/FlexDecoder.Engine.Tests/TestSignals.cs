using FlexDecoder.Signal;

namespace FlexDecoder.Engine.Tests;

/// <summary>A source the test pushes samples into.</summary>
internal sealed class FakeSource(string name, SampleKind kind = SampleKind.Complex) : SignalSourceBase
{
    public override string Name => name;

    public override SampleKind Kind => kind;

    public override Task StartAsync(CancellationToken cancellationToken = default)
    {
        SetState(SignalSourceState.Starting);
        SetState(SignalSourceState.Running);
        return Task.CompletedTask;
    }

    public override Task StopAsync()
    {
        SetState(SignalSourceState.Stopped);
        return Task.CompletedTask;
    }

    public void Push(float[] samples, double rate, double centreHz)
    {
        SetTuning(rate, centreHz);
        Publish(samples);
    }
}

internal static class TestSignals
{
    /// <summary>Complex tone at <paramref name="offsetHz"/> from centre plus Gaussian noise of the given power per sample.</summary>
    public static float[] Tone(int pairs, double rate, double offsetHz, double amplitude, double noisePower, Random random, ref double phase)
    {
        var iq = new float[pairs * 2];
        var sigma = Math.Sqrt(noisePower / 2);
        var step = 2 * Math.PI * offsetHz / rate;
        for (var n = 0; n < pairs; n++)
        {
            iq[2 * n] = (float)((amplitude * Math.Cos(phase)) + (sigma * Gaussian(random)));
            iq[(2 * n) + 1] = (float)((amplitude * Math.Sin(phase)) + (sigma * Gaussian(random)));
            phase += step;
        }

        return iq;
    }

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    /// <summary>Polls until <paramref name="condition"/> holds or the timeout passes.</summary>
    public static async Task<bool> WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }
}
