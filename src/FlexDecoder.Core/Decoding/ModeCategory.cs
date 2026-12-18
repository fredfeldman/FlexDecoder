namespace FlexDecoder.Core.Decoding;

/// <summary>Who uses a mode; groups modes in the UI and in the frequency database.</summary>
public enum ModeCategory
{
    Aviation,
    Maritime,
    Weather,
    Military,
    Amateur,
    Broadcast,
    Utility,
    Test,

    /// <summary>Not a transmission: receiver birdies, spurs and external noise.</summary>
    Interference,
}
