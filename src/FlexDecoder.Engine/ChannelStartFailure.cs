namespace FlexDecoder.Engine;

/// <summary>A channel a stream was given but could not start, and why.</summary>
/// <param name="Definition">The channel.</param>
/// <param name="Stream">The stream that tried it.</param>
/// <param name="Error">The reason, as the channel list shows it.</param>
internal sealed record ChannelStartFailure(ChannelDefinition Definition, string Stream, string Error)
{
    /// <summary>
    /// The exception's message as one readable line: argument exceptions append
    /// " (Parameter 'x')" and "Actual value was …", which mean nothing to the user.
    /// </summary>
    public static string Describe(Exception ex)
    {
        var message = ex.Message;
        if (ex is ArgumentException { ParamName: { } name })
        {
            message = message.Replace($" (Parameter '{name}')", "", StringComparison.Ordinal);
        }

        var line = message.Split('\n', 2)[0].Trim();
        return line.Length > 0 ? line : ex.GetType().Name;
    }
}
