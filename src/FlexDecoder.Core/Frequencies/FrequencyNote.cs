namespace FlexDecoder.Core.Frequencies;

/// <summary>How a frequency came to be noted.</summary>
public enum FrequencyEvidence
{
    /// <summary>A transmission was heard on it (an HFDL squitter or uplink).</summary>
    Heard,

    /// <summary>A station said it is in use (HFDL squitter frequency mask, aircraft frequency data).</summary>
    InUse,

    /// <summary>A message gave it (a voice frequency in ACARS text).</summary>
    Mentioned,
}

/// <summary>A fact about a frequency, learned on the air, for the frequency database.</summary>
/// <param name="Type">Mode or service: "hfdl", "hfvoice"…</param>
/// <param name="Name">Station or channel name.</param>
/// <param name="Note">Where it came from, for the user.</param>
/// <param name="StationId">HFDL ground-station ID, if it belongs to one.</param>
public sealed record FrequencyNote(
    DateTimeOffset Time,
    string Type,
    double FrequencyHz,
    string Name,
    FrequencyEvidence Evidence,
    string Note,
    int? StationId = null);
