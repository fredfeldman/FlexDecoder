using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Engine;

public enum ChannelState
{
    /// <summary>Turned off by the user.</summary>
    Disabled,

    /// <summary>No running stream covers the channel.</summary>
    NotCovered,

    /// <summary>Being decoded.</summary>
    Running,

    /// <summary>The decoder threw; it is recreated when the stream is retuned or the channel is re-enabled.</summary>
    Failed,

    /// <summary>No mode with this channel's ID is installed.</summary>
    UnknownMode,
}

/// <summary>A channel as the channel list shows it.</summary>
/// <param name="Id">Stable ID of the channel within this run.</param>
/// <param name="ModeId">Mode ID.</param>
/// <param name="ModeName">Mode display name (the ID if the mode is unknown).</param>
/// <param name="FrequencyHz">Published frequency.</param>
/// <param name="Enabled">Whether the user wants it decoded.</param>
/// <param name="State">What is happening to it.</param>
/// <param name="Stream">Name of the stream decoding it, if any.</param>
/// <param name="BasebandRate">Rate the decoder is given, if running.</param>
/// <param name="Stats">The decoder's own counters.</param>
/// <param name="DroppedBlocks">Blocks of baseband the decoder fell behind on and lost.</param>
/// <param name="Error">Why it failed, if it did.</param>
/// <param name="Auto">Brought by its mode (e.g. an HFDL ground-station frequency) rather than added by the user.</param>
public sealed record ChannelStatus(
    int Id,
    string ModeId,
    string ModeName,
    double FrequencyHz,
    bool Enabled,
    ChannelState State,
    string? Stream,
    double BasebandRate,
    ChannelDecoderStats Stats,
    long DroppedBlocks,
    string? Error,
    bool Auto = false);
