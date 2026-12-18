namespace FlexDecoder.Core.Decoding;

/// <summary>
/// The Signal Simulator's stream. What is heard on it was made up: it may be shown and decoded,
/// but it is never kept as history (message store, master log, frequency database, HFDL learning).
/// </summary>
public static class SimulatedStream
{
    public const string Name = "Simulator";

    public static bool Is(string? source) => string.Equals(source, Name, StringComparison.Ordinal);
}
