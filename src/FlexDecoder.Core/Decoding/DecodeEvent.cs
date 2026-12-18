namespace FlexDecoder.Core.Decoding;

/// <summary>Something a decoder reports. UI, storage and alerts depend only on these, never on a mode.</summary>
/// <param name="ModeId">The mode that produced it, e.g. "hfdl".</param>
/// <param name="Time">When the signal it describes was received (not when it was decoded).</param>
/// <param name="FrequencyHz">The channel's published frequency.</param>
/// <param name="Source">The stream it came from, e.g. "FlexRadio 192.168.1.5 DAX IQ 1".</param>
public abstract record DecodeEvent(string ModeId, DateTimeOffset Time, double FrequencyHz, string Source);

/// <summary>A decoded message: a frame, a call, a text, a measurement.</summary>
/// <param name="Summary">One line for lists.</param>
/// <param name="Fields">Structured content, in display order (name → value).</param>
/// <param name="Raw">Raw content (hex, bits or text) for the detail view, if any.</param>
/// <param name="SnrDb">Signal-to-noise ratio, dB in the channel, if measured.</param>
public sealed record DecodedMessage(
    string ModeId,
    DateTimeOffset Time,
    double FrequencyHz,
    string Source,
    string Summary,
    IReadOnlyList<KeyValuePair<string, string>> Fields,
    string? Raw = null,
    double? SnrDb = null) : DecodeEvent(ModeId, Time, FrequencyHz, Source);

/// <summary>A change of state worth showing but not storing: sync gained or lost, carrier offset found.</summary>
public sealed record DecoderStatus(
    string ModeId,
    DateTimeOffset Time,
    double FrequencyHz,
    string Source,
    string Text) : DecodeEvent(ModeId, Time, FrequencyHz, Source);

/// <summary>Where an image is in its life.</summary>
public enum ImagePhase
{
    /// <summary>A new image has begun; <see cref="DecodedImage.Width"/> is known.</summary>
    Started,

    /// <summary>One more line: <see cref="DecodedImage.Pixels"/> holds it.</summary>
    Line,

    /// <summary>
    /// The image is complete; <see cref="DecodedImage.Path"/> says where it was saved. Its
    /// <see cref="DecodedImage.Lines"/> is the final height, which may be less than the lines
    /// streamed (a mode may drop trailing lines, such as the stop tone, when it closes the image).
    /// </summary>
    Finished,
}

/// <summary>
/// An image being received (WEFAX, later SSTV), line by line. Every event of one image has the
/// same <see cref="ImageId"/>. Not stored in the message history: the finished image is also
/// reported as a <see cref="DecodedMessage"/>, and the picture is saved by its mode.
/// </summary>
/// <param name="ImageId">Stable for the image: mode, frequency and start time.</param>
/// <param name="Phase">Started, a line, or finished.</param>
/// <param name="Width">Pixels per line.</param>
/// <param name="Lines">Lines received so far (for <see cref="ImagePhase.Line"/>, this line's index + 1).</param>
/// <param name="Title">Station or name, for lists.</param>
/// <param name="Pixels">For <see cref="ImagePhase.Line"/>: the line, 8-bit grey, <paramref name="Width"/> bytes.</param>
/// <param name="Path">For <see cref="ImagePhase.Finished"/>: the saved file, or null if it was not saved.</param>
public sealed record DecodedImage(
    string ModeId,
    DateTimeOffset Time,
    double FrequencyHz,
    string Source,
    string ImageId,
    ImagePhase Phase,
    int Width,
    int Lines,
    string Title,
    byte[]? Pixels = null,
    string? Path = null) : DecodeEvent(ModeId, Time, FrequencyHz, Source)
{
    /// <summary>"wefax-7880000-20261209T143000Z": the same for every event of one image.</summary>
    public static string MakeId(string modeId, double frequencyHz, DateTimeOffset started) =>
        $"{modeId}-{Math.Round(frequencyHz):0}-{started.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}";
}
