using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Core.Settings;

/// <summary>
/// Stores <see cref="AppSettings"/> as JSON in a single file. A missing file gives defaults;
/// an unreadable file is renamed to <c>*.bad</c> and defaults are used, so a corrupt
/// settings file never stops the app from starting. Sections set to <c>null</c> in the file
/// get their defaults. If the file exists but cannot be read, it is left alone: nothing is
/// saved over it this session.
/// </summary>
public sealed class JsonSettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _filePath;
    private readonly ILogger<JsonSettingsService> _logger;
    private readonly Lock _saveLock = new();
    private bool _readFailed;

    public JsonSettingsService(string filePath, ILogger<JsonSettingsService> logger)
    {
        _filePath = filePath;
        _logger = logger;
        Current = Load();
    }

    public AppSettings Current { get; }

    public void Save()
    {
        lock (_saveLock)
        {
            if (_readFailed)
            {
                _logger.LogWarning("Not saving settings: {Path} could not be read at startup, and saving would replace it", _filePath);
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_filePath))!);

                // Write to a temp file and swap it in so a crash mid-write cannot corrupt the settings.
                var tempPath = _filePath + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(Current, JsonOptions));
                File.Move(tempPath, _filePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Could not save settings to {Path}", _filePath);
            }
        }
    }

    private AppSettings Load()
    {
        if (!File.Exists(_filePath))
        {
            _logger.LogInformation("No settings file at {Path}; using defaults", _filePath);
            return new AppSettings();
        }

        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_filePath), JsonOptions);
            if (settings is not null)
            {
                return Repaired(settings);
            }

            _logger.LogWarning("Settings file {Path} was empty; using defaults", _filePath);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Settings file {Path} is invalid; moving it aside and using defaults", _filePath);
            TryMoveAside();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read settings file {Path}; using defaults", _filePath);
            _readFailed = true;
        }

        return new AppSettings();
    }

    /// <summary>Gives sections and lists the file set to <c>null</c> their defaults.</summary>
    private AppSettings Repaired(AppSettings s)
    {
        var defaults = new AppSettings();
        var repaired = false;
        T Fix<T>(T? value, T fallback)
            where T : class
        {
            repaired |= value is null;
            return value ?? fallback;
        }

        s.Receiver = Fix(s.Receiver, defaults.Receiver);
        s.Ale = Fix(s.Ale, defaults.Ale);
        s.Hfdl = Fix(s.Hfdl, defaults.Hfdl);
        s.Ale.ChannelsKhz = Fix(s.Ale.ChannelsKhz, defaults.Ale.ChannelsKhz);
        s.Navtex = Fix(s.Navtex, defaults.Navtex);
        s.Navtex.FrequenciesKhz = Fix(s.Navtex.FrequenciesKhz, defaults.Navtex.FrequenciesKhz);

        // The NAVTEX list has no editor: frequencies added to the defaults (424 kHz) join saved lists.
        s.Navtex.FrequenciesKhz = [.. s.Navtex.FrequenciesKhz.Union(NavtexSettings.DefaultFrequenciesKhz).Order()];
        s.Wefax = Fix(s.Wefax, defaults.Wefax);
        s.Wefax.Schedule = Fix(s.Wefax.Schedule, defaults.Wefax.Schedule);
        if (repaired)
        {
            _logger.LogWarning("Settings file {Path} had empty sections; they get their defaults", _filePath);
        }

        return s;
    }

    private void TryMoveAside()
    {
        try
        {
            File.Move(_filePath, _filePath + ".bad", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not move invalid settings file {Path} aside", _filePath);
        }
    }
}
