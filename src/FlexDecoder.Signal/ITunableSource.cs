namespace FlexDecoder.Signal;

/// <summary>A source whose centre frequency the app can move (a FlexRadio pan or slice, an SDR).</summary>
public interface ITunableSource : ISignalSource
{
    /// <summary>
    /// Moves the source to a new centre (for audio sources: the USB dial frequency).
    /// Returns null on success, else why it failed.
    /// </summary>
    Task<string?> RetuneAsync(double centerHz, CancellationToken ct = default);

    /// <summary>Whether retuning can work now (a sound card only with CAT control).</summary>
    bool CanRetune => true;
}
