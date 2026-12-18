namespace FlexDecoder.Core.Frequencies;

public interface IFrequencyDatabase
{
    /// <summary>Every known frequency, bundled and bookmarked, ascending by frequency.</summary>
    IReadOnlyList<KnownFrequency> All { get; }

    /// <summary>Entries whose signal centre lies within [<paramref name="lowHz"/>, <paramref name="highHz"/>].</summary>
    IReadOnlyList<KnownFrequency> Between(double lowHz, double highHz);

    /// <summary>Adds a user bookmark (saved in settings).</summary>
    void AddBookmark(KnownFrequency bookmark);

    /// <summary>Removes a user bookmark; bundled entries cannot be removed.</summary>
    bool RemoveBookmark(KnownFrequency bookmark);

    /// <summary>
    /// Adds a frequency learned on the air (kept for this session; the app restores them at start).
    /// One already known for the same mode within 0.5 kHz is not added again.
    /// </summary>
    /// <returns>Whether it was new.</returns>
    bool Learn(KnownFrequency frequency);

    /// <summary>Raised when bookmarks or learned frequencies change.</summary>
    event EventHandler? Changed;
}
