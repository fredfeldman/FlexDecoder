namespace FlexDecoder;

/// <summary>Options taken from the command line at startup.</summary>
/// <param name="PlayFiles"><c>--play &lt;file.sigmf-meta|file.cf32&gt;</c> (repeatable): play these recordings as streams once started.</param>
/// <param name="StartPage"><c>--page &lt;name&gt;</c>: the page to open first (receiver, spectrum, analyzer, channels, messages, map, stations, navtex, sitorb, dsc, wefax, ale, selcal, aprs, identifier, tracked, log, frequencies, simulator, settings).</param>
/// <param name="DaxIqChannels"><c>--daxiq &lt;1-4&gt;</c> (repeatable): start these DAX IQ channels on the last FlexRadio used.</param>
/// <param name="DaxAudioChannels"><c>--daxaudio &lt;1-8&gt;</c> (repeatable): start these DAX audio channels on the last FlexRadio used.</param>
public sealed record AppOptions(
    IReadOnlyList<string> PlayFiles,
    string? StartPage = null,
    IReadOnlyList<int>? DaxIqChannels = null,
    IReadOnlyList<int>? DaxAudioChannels = null)
{
    public IReadOnlyList<int> DaxIq => DaxIqChannels ?? [];

    public IReadOnlyList<int> DaxAudio => DaxAudioChannels ?? [];

    public static AppOptions FromArgs(IReadOnlyList<string> args)
    {
        var play = new List<string>();
        var daxIq = new List<int>();
        var daxAudio = new List<int>();
        string? page = null;
        for (var i = 0; i < args.Count; i++)
        {
            var hasValue = i + 1 < args.Count;
            if (Is(args[i], "--play") && hasValue)
            {
                play.Add(args[++i]);
            }
            else if (Is(args[i], "--page") && hasValue)
            {
                page = args[++i];
            }
            else if (Is(args[i], "--daxiq") && hasValue && int.TryParse(args[i + 1], out var iq) && iq is >= 1 and <= 4)
            {
                daxIq.Add(iq);
                i++;
            }
            else if (Is(args[i], "--daxaudio") && hasValue && int.TryParse(args[i + 1], out var audio) && audio is >= 1 and <= 8)
            {
                daxAudio.Add(audio);
                i++;
            }
        }

        return new AppOptions(play, page, daxIq, daxAudio);
    }

    private static bool Is(string arg, string name) => string.Equals(arg, name, StringComparison.OrdinalIgnoreCase);
}
