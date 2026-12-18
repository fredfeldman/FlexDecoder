using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Model;
using FlexDecoder.Modes.Hfdl;
using Xunit;

namespace FlexDecoder.Modes.Hfdl.Tests;

public sealed class HfdlSystemTableTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_table_split_into_parts_is_put_back_together_in_any_order()
    {
        var bundled = new BuiltInGroundStationDirectory();
        var table = FromDirectory(bundled, 53);
        var parts = Parts(table, 5);
        var assembler = new HfdlSystemTableAssembler();

        SystemTable? result = null;
        // Shuffled, with a part heard twice (as it is, on another frequency).
        foreach (var part in new[] { 4, 2, 0, 2, 3, 1 }.Select(i => parts[i]))
        {
            Assert.Null(result);
            result = assembler.Add(part);
        }

        Assert.NotNull(result);
        Assert.Equal(53, result.Version);
        Assert.Equal(bundled.Stations.Select(s => s.Id), result.Stations.Select(s => s.Id));
        foreach (var (expected, actual) in bundled.Stations.Zip(result.Stations))
        {
            Assert.Equal(expected.FrequenciesKhz, actual.FrequenciesKhz);
            Assert.Equal(expected.Position.Latitude, actual.Position.Latitude, 0.001);
            Assert.Equal(expected.Position.Longitude, actual.Position.Longitude, 0.001);
        }
    }

    [Fact]
    public void Parts_of_another_version_start_the_set_over()
    {
        var bundled = new BuiltInGroundStationDirectory();
        var old = Parts(FromDirectory(bundled, 53), 3);
        var current = Parts(FromDirectory(bundled, 54), 3);
        var assembler = new HfdlSystemTableAssembler();

        Assert.Null(assembler.Add(old[0]));
        Assert.Null(assembler.Add(old[1]));
        Assert.Null(assembler.Add(current[2]));
        Assert.Null(assembler.Add(old[0]));      // back to 53, but 53's part 1 was dropped
        Assert.Null(assembler.Add(current[0]));
        Assert.Null(assembler.Add(current[1]));
        Assert.Equal(54, assembler.Add(current[2])?.Version);
    }

    [Fact]
    public void A_bad_digit_or_a_cut_off_entry_is_rejected()
    {
        var bytes = Encode(FromDirectory(new BuiltInGroundStationDirectory(), 53));
        Assert.NotNull(HfdlSystemTableAssembler.Decode(53, bytes));

        var badDigit = bytes.ToArray();
        badDigit[7] = 0x0A;
        Assert.Null(HfdlSystemTableAssembler.Decode(53, badDigit));

        // Ends inside the first station's frequencies.
        Assert.Null(HfdlSystemTableAssembler.Decode(53, bytes.AsSpan(0, 12)));
    }

    [Fact]
    public void Versions_wrap()
    {
        Assert.True(SystemTable.IsNewer(52, 53));
        Assert.False(SystemTable.IsNewer(53, 52));
        Assert.False(SystemTable.IsNewer(52, 52));
        Assert.True(SystemTable.IsNewer(4095, 0));
        Assert.False(SystemTable.IsNewer(0, 4095));
    }

    [Fact]
    public void A_newer_table_replaces_the_list_is_saved_and_its_masks_apply()
    {
        var path = Path.Combine(Path.GetTempPath(), $"systable-{Guid.NewGuid():N}.json");
        try
        {
            var stations = new BuiltInGroundStationDirectory(path);
            var watcher = new HfdlFrequencyWatcher(stations);
            (SystemTable Table, bool Applied)? received = null;
            watcher.SystemTableReceived += (_, e) => received = e;
            var changed = 0;
            stations.SystemTableChanged += (_, _) => changed++;

            // Before: Shannon (7) heard on 11999 kHz, not in v52, is learned.
            Assert.True(stations.Heard(7, 11999, T0));
            Assert.Equal([11999], stations.Activity(7).LearnedKhz);

            // v53 gives Shannon 11999 kHz as its first frequency and drops station 17.
            var v53 = FromDirectory(stations, 53) with { };
            v53 = v53 with
            {
                Stations = [.. v53.Stations.Where(s => s.Id != 17)
                    .Select(s => s.Id == 7 ? s with { FrequenciesKhz = [11999, .. s.FrequenciesKhz], MasterFrameSlots = [0, .. s.MasterFrameSlots] } : s)],
            };
            foreach (var part in Parts(v53, 4))
            {
                watcher.Apply(Uplink(part));
            }

            Assert.Equal((53, true), (received?.Table.Version, received?.Applied));
            Assert.Equal(1, changed);
            Assert.Equal(53, stations.SystemTableVersion);
            Assert.Null(stations.Find(17));
            Assert.Equal("Shannon, Ireland", stations.Find(7)?.Name);
            Assert.Equal(11999, stations.Find(7)!.FrequenciesKhz[0]);
            Assert.Empty(stations.Activity(7).LearnedKhz);
            Assert.Contains(11999, stations.AllFrequenciesKhz);

            // Squitter masks now index the v53 list; a v52 mask no longer applies.
            Assert.Equal([11999], stations.InUse(7, 0b1, 53, T0));
            Assert.Empty(stations.InUse(7, 0b1, 52, T0));

            // The same table again, or an older one, changes nothing.
            Assert.False(stations.Apply(v53));
            Assert.False(stations.Apply(v53 with { Version = 52 }));
            Assert.Equal(1, changed);

            // Saved: a new directory starts with v53.
            var restarted = new BuiltInGroundStationDirectory(path);
            Assert.Equal(53, restarted.SystemTableVersion);
            Assert.Equal(11999, restarted.Find(7)!.FrequenciesKhz[0]);
            Assert.Equal("Shannon, Ireland", restarted.Find(7)?.Name);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static SystemTable FromDirectory(IGroundStationDirectory d, int version) =>
        new(version, [.. d.Stations.Select(s => new SystemTableStation(s.Id, true, s.Position, 2, s.FrequenciesKhz, [.. s.FrequenciesKhz.Select((_, i) => i % 13)]))]);

    /// <summary>The table's octets (the format in <see cref="HfdlSystemTableAssembler"/>).</summary>
    private static byte[] Encode(SystemTable table)
    {
        var b = new List<byte>();
        foreach (var s in table.Stations)
        {
            var lat = Raw(s.Position.Latitude);
            var lon = Raw(s.Position.Longitude);
            b.Add((byte)(s.Id | (s.UtcSync ? 0x80 : 0)));
            b.Add((byte)lat);
            b.Add((byte)(lat >> 8));
            b.Add((byte)(((lat >> 16) & 0xF) | ((lon & 0xF) << 4)));
            b.Add((byte)(lon >> 4));
            b.Add((byte)(lon >> 12));
            b.Add((byte)(s.SpduVersion | (s.FrequenciesKhz.Count << 3)));
            for (var i = 0; i < s.FrequenciesKhz.Count; i++)
            {
                var units = (long)Math.Round(s.FrequenciesKhz[i] * 10); // 100 Hz
                for (var o = 0; o < 3; o++)
                {
                    b.Add((byte)((units % 10) | (units / 10 % 10 << 4)));
                    units /= 100;
                }

                b.Add((byte)s.MasterFrameSlots[i]);
            }
        }

        return [.. b];
    }

    private static int Raw(double degrees) => (int)Math.Round(degrees / 180 * 0x7FFFF) & 0xFFFFF;

    /// <summary>The table as System Table HFNPDUs, parsed back by the real parser.</summary>
    private static HfnSystemTable[] Parts(SystemTable table, int count)
    {
        var bytes = Encode(table);
        var size = (bytes.Length + count - 1) / count;
        return [.. Enumerable.Range(0, count).Select(i =>
        {
            byte[] header = [0xFF, HfnPdu.SystemTable, (byte)(((count - 1) << 4) | i), (byte)((table.Version & 0xF) << 4), (byte)(table.Version >> 4)];
            var pdu = HfdlPduParser.ParseHfnpdu([.. header, .. bytes.Skip(i * size).Take(size)], downlink: false);
            return Assert.IsType<HfnSystemTable>(pdu);
        })];
    }

    private static HfdlReception Uplink(HfnSystemTable part) =>
        new(T0, 8942, "test", new HfdlBurstResult(true, null, null, 0, 1, 1, 15, null), 20, TimeSpan.FromSeconds(1),
            new HfdlMpdu(false, 7, true, [], [new HfdlLpdu(0, true, 0x30, null, null, null, part, [])], false), []);
}
