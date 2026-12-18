using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Engine;

/// <summary>A channel the engine knows about: which mode, where. Immutable; changing a channel replaces it.</summary>
/// <param name="Auto">Brought by its mode (<see cref="IAutoChannelMode"/>) rather than added by the user; not saved.</param>
internal sealed record ChannelDefinition(int Id, string ModeId, double FrequencyHz, bool Enabled, IDecoderMode? Mode, bool Auto = false);
