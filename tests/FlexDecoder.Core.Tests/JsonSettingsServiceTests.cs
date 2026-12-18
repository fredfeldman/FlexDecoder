using FlexDecoder.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Core.Tests;

public sealed class JsonSettingsServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "FlexDecoderTests", Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private JsonSettingsService Create() => new(SettingsPath, NullLogger<JsonSettingsService>.Instance);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void Missing_file_gives_defaults()
    {
        var settings = Create().Current;

        Assert.Equal(AppTheme.System, settings.Theme);
        Assert.Null(settings.MainWindow);
    }

    [Fact]
    public void Saved_settings_round_trip_and_create_the_folder()
    {
        var service = Create();
        service.Current.Theme = AppTheme.Dark;
        service.Current.MainWindow = new WindowPlacement(10, 20, 1000, 700, Maximized: true);
        service.Save();

        var reloaded = Create().Current;

        Assert.Equal(AppTheme.Dark, reloaded.Theme);
        Assert.Equal(new WindowPlacement(10, 20, 1000, 700, true), reloaded.MainWindow);
        Assert.False(File.Exists(SettingsPath + ".tmp"));
    }

    [Fact]
    public void Theme_is_stored_as_text()
    {
        var service = Create();
        service.Current.Theme = AppTheme.Light;
        service.Save();

        Assert.Contains("\"Light\"", File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void Corrupt_file_gives_defaults_and_is_moved_aside()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SettingsPath, "{ this is not json");

        var settings = Create().Current;

        Assert.Equal(AppTheme.System, settings.Theme);
        Assert.False(File.Exists(SettingsPath));
        Assert.True(File.Exists(SettingsPath + ".bad"));
    }

    [Fact]
    public void Null_sections_get_their_defaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SettingsPath, """{ "Theme": "Dark", "Receiver": null, "Ale": { "ChannelsKhz": null }, "Hfdl": null }""");

        var settings = Create().Current;

        Assert.Equal(AppTheme.Dark, settings.Theme);
        Assert.NotNull(settings.Receiver);
        Assert.True(settings.Hfdl.Enabled);
        Assert.Equal(AleSettings.DefaultChannelsKhz, settings.Ale.ChannelsKhz);
    }

    [Fact]
    public void Saved_navtex_lists_gain_new_default_frequencies()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SettingsPath, """{ "Navtex": { "FrequenciesKhz": [490, 518, 4209.5, 4210] } }""");

        var settings = Create().Current;

        Assert.Equal([424, 490, 518, 4209.5, 4210], settings.Navtex.FrequenciesKhz);
    }

    [Fact]
    public void An_unreadable_file_is_not_saved_over()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SettingsPath, """{ "Theme": "Dark" }""");
        JsonSettingsService service;
        using (new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            service = Create();
        }

        service.Save();

        Assert.Equal("""{ "Theme": "Dark" }""", File.ReadAllText(SettingsPath));
    }
}
