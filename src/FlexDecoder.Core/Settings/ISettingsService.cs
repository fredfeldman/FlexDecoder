namespace FlexDecoder.Core.Settings;

public interface ISettingsService
{
    /// <summary>The live settings object. Change its properties, then call <see cref="Save"/>.</summary>
    AppSettings Current { get; }

    void Save();
}
