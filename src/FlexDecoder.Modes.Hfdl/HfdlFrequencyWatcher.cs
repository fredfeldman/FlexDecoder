using System.Globalization;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Modes.Acars;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>
/// Keeps the ground-station list current from what HFDL says about itself, and turns it into
/// notes for the frequency database:
/// <list type="bullet">
/// <item>a squitter or uplink heard on a frequency: the station transmits there (learned if not in its list);</item>
/// <item>a squitter's frequency masks: which frequencies it and two neighbours have in use;</item>
/// <item>aircraft frequency data: which ground-station frequencies aircraft can hear;</item>
/// <item>HF voice frequencies given in ACARS text (see <see cref="VoiceFrequencyFinder"/>);</item>
/// <item>system tables broadcast by the ground stations: reassembled, and applied when newer.</item>
/// </list>
/// Repeated notes of the same frequency are held back for <see cref="Quiet"/>, so the database
/// sees each frequency a few times an hour, not every 32 s frame.
/// </summary>
public sealed class HfdlFrequencyWatcher(IGroundStationDirectory stations)
{
    /// <summary>The same frequency, evidence and type is noted at most this often (a learned one at once).</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(2);

    private readonly Dictionary<(string, long, FrequencyEvidence), DateTimeOffset> _lastNoted = [];
    private readonly HfdlSystemTableAssembler _tables = new();

    /// <summary>A complete system table was received; <c>Applied</c> when it was newer than the one in use.</summary>
    public event EventHandler<(SystemTable Table, bool Applied)>? SystemTableReceived;
    private readonly Lock _lock = new();

    public IReadOnlyList<FrequencyNote> Apply(HfdlReception reception)
    {
        var notes = new List<FrequencyNote>();
        var time = reception.Time;
        var hz = reception.FrequencyKhz * 1e3;
        switch (reception.Pdu)
        {
            case HfdlSquitter sq:
                stations.Announced(sq.SystemTableVersion);
                if (stations.Find(sq.GroundStationId) is { } sender)
                {
                    var learned = stations.Heard(sender.Id, reception.FrequencyKhz, time);
                    Add(notes, new FrequencyNote(time, "hfdl", hz, Name(sender.Id), FrequencyEvidence.Heard,
                        learned ? $"squitter from {Short(sender.Id)}; not in system table v{stations.SystemTableVersion}" : $"squitter from {Short(sender.Id)}",
                        sender.Id), force: learned);
                }

                foreach (var status in sq.Stations)
                {
                    foreach (var khz in stations.InUse(status.Id, status.FrequencyMask, sq.SystemTableVersion, time))
                    {
                        Add(notes, new FrequencyNote(time, "hfdl", khz * 1e3, Name(status.Id), FrequencyEvidence.InUse,
                            $"in use, per a squitter from {Short(sq.GroundStationId)}", status.Id));
                    }
                }

                break;

            case HfdlMpdu { Downlink: false } up when stations.Find(up.GroundStationId) is not null:
                var learnedUp = stations.Heard(up.GroundStationId, reception.FrequencyKhz, time);
                Add(notes, new FrequencyNote(time, "hfdl", hz, Name(up.GroundStationId), FrequencyEvidence.Heard,
                    learnedUp ? $"uplink from {Short(up.GroundStationId)}; not in system table v{stations.SystemTableVersion}" : $"uplink from {Short(up.GroundStationId)}",
                    up.GroundStationId), force: learnedUp);
                break;
        }

        if (reception.Pdu is HfdlMpdu mpdu)
        {
            foreach (var network in mpdu.Lpdus.Select(l => l.Network))
            {
                if (network is HfnFrequencyData data)
                {
                    foreach (var p in data.Stations.Where(p => stations.Find(p.GroundStationId) is not null))
                    {
                        var station = stations.Find(p.GroundStationId)!;
                        foreach (var i in Enumerable.Range(0, 20).Where(i => (p.HeardMask & (1u << i)) != 0 && i < station.FrequenciesKhz.Count))
                        {
                            Add(notes, new FrequencyNote(time, "hfdl", station.FrequenciesKhz[i] * 1e3, Name(station.Id), FrequencyEvidence.InUse,
                                $"heard by aircraft {data.FlightId?.Trim()}", station.Id));
                        }
                    }
                }

                if (network is HfnSystemTable part && _tables.Add(part) is { } table)
                {
                    SystemTableReceived?.Invoke(this, (table, stations.Apply(table)));
                }

                if (network is HfnEnvelopedData { Acars: { } acars })
                {
                    foreach (var voice in VoiceFrequencyFinder.Find(acars.Text))
                    {
                        Add(notes, new FrequencyNote(time, "hfvoice", voice.Khz * 1e3, "HF voice " + voice.Khz.ToString("0.#", CultureInfo.InvariantCulture),
                            FrequencyEvidence.Mentioned, $"in an ACARS message ({acars.Label}{(acars.FlightId is { Length: > 0 } f ? " " + f : "")}, .{acars.Tail}): \"{voice.Context}\""));
                    }
                }
            }
        }

        return notes;
    }

    private void Add(List<FrequencyNote> notes, FrequencyNote note, bool force = false)
    {
        var key = (note.Type, (long)Math.Round(note.FrequencyHz / 100), note.Evidence);
        lock (_lock)
        {
            if (!force && _lastNoted.TryGetValue(key, out var last) && note.Time - last < Quiet && note.Time >= last)
            {
                return;
            }

            _lastNoted[key] = note.Time;
        }

        notes.Add(note);
    }

    private string Name(int id) => "HFDL " + Short(id);

    private string Short(int id) => stations.Find(id)?.Name.Split(',')[0] ?? $"ground station {id}";
}
