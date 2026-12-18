using FlexDecoder.Signal.Cat;

namespace FlexDecoder.Signal.Tests;

public sealed class IcomCivTests
{
    [Theory]
    [InlineData(145_800_000, "0000804501")]
    [InlineData(1_296_200_000, "0000209612")]
    [InlineData(14_074_000, "0040071400")]
    [InlineData(439_987_650, "5076983904")]
    public void Frequencies_are_bcd_least_significant_first(double hz, string hex)
    {
        Assert.Equal(hex, Convert.ToHexString(IcomCivClient.EncodeFrequency(hz)));
        Assert.Equal(hz, IcomCivClient.DecodeFrequency(Convert.FromHexString(hex)));
    }

    [Fact]
    public void A_nibble_that_is_not_a_digit_is_no_frequency() => Assert.Null(IcomCivClient.DecodeFrequency(Convert.FromHexString("00A0804501")));

    [Fact]
    public async Task Connect_reads_the_id_and_names_the_model()
    {
        var radio = new FakeIcom();
        await using var cat = new IcomCivClient(() => radio, "COM7 at 115200 Bd");

        await cat.ConnectAsync();

        Assert.Equal("FEFEA2E01900FD", radio.Sent[0]);
        Assert.Equal("IC-9700", cat.Model);
        Assert.Equal("Icom CI-V on COM7 at 115200 Bd, IC-9700", cat.Description);
    }

    [Fact]
    public async Task Reads_and_sets_the_frequency_and_reads_the_mode()
    {
        var radio = new FakeIcom();
        await using var cat = new IcomCivClient(() => radio, "COM7");

        Assert.Equal(144_800_000, await cat.GetFrequencyAsync());
        await cat.SetFrequencyAsync(145_825_000);
        Assert.Equal(145_825_000, await cat.GetFrequencyAsync());
        Assert.Equal("FM", await cat.GetModeAsync());
        Assert.Contains("FEFEA2E0050050824501FD", radio.Sent);

        radio.DataMode = true;
        Assert.Equal("PKTFM", await cat.GetModeAsync());
    }

    [Fact]
    public async Task The_echo_of_our_own_frames_and_transceive_reports_are_skipped()
    {
        var radio = new FakeIcom { Echo = true };
        await using var cat = new IcomCivClient(() => radio, "COM7");
        await cat.ConnectAsync();

        // A turn of the dial with CI-V Transceive on: broadcast to 00h, ahead of the answer.
        radio.Unasked = "FEFE00A2000000804501FD";

        Assert.Equal(144_800_000, await cat.GetFrequencyAsync());
    }

    [Fact]
    public async Task A_refused_set_is_reported()
    {
        var radio = new FakeIcom { RefuseSets = true };
        await using var cat = new IcomCivClient(() => radio, "COM7");

        var ex = await Assert.ThrowsAsync<CatException>(() => cat.SetFrequencyAsync(50_313_000));

        Assert.Contains("refused 50.313 MHz", ex.Message);
    }

    [Fact]
    public async Task Silence_names_the_address_and_speed()
    {
        var radio = new FakeIcom { Silent = true };
        await using var cat = new IcomCivClient(() => radio, "COM7 at 115200 Bd", 0x94);

        var ex = await Assert.ThrowsAsync<CatException>(() => cat.ConnectAsync());

        Assert.Contains("did not answer CI-V 03h", ex.Message);
        Assert.Contains("CI-V address 94h", ex.Message);
        Assert.True(radio.Disposed);
    }

    [Fact]
    public async Task A_frame_lost_to_a_collision_is_sent_again()
    {
        var radio = new FakeIcom();
        await using var cat = new IcomCivClient(() => radio, "COM7");
        await cat.ConnectAsync();

        radio.Jam = 1;

        Assert.Equal(144_800_000, await cat.GetFrequencyAsync());
    }

    [Fact]
    public async Task Another_radio_on_the_bus_is_ignored()
    {
        var radio = new FakeIcom { Address = 0x94 };
        await using var cat = new IcomCivClient(() => radio, "COM7", 0xA2);

        await Assert.ThrowsAsync<CatException>(() => cat.ConnectAsync());
    }

    [Fact]
    public async Task A_lost_port_is_reopened_once()
    {
        var opened = 0;
        FakeIcom? radio = null;
        await using var cat = new IcomCivClient(() => { opened++; return radio = new FakeIcom(); }, "COM7");
        await cat.ConnectAsync();

        radio!.Unplugged = true;

        Assert.Equal(144_800_000, await cat.GetFrequencyAsync());
        Assert.Equal(2, opened);
    }

    [Theory]
    [InlineData(0x1C, 0x00)] // transmit
    [InlineData(0x1C, 0x01)] // antenna tuner
    [InlineData(0x17, -1)] // send CW
    [InlineData(0x28, 0x00)] // transmit a voice memory
    [InlineData(0x06, -1)] // set the mode
    [InlineData(0x07, 0xB0)] // exchange main and sub
    public void Nothing_that_could_transmit_can_be_sent(byte command, int subCommand) =>
        Assert.Throws<NotSupportedException>(() => IcomCivClient.Frame(0xA2, command, subCommand, [0x01]));

    [Fact]
    public void Every_command_the_client_sends_is_a_read_or_a_frequency_set() =>
        Assert.Equal([0x03, 0x04, 0x05, 0x19, 0x1A], IcomCivClient.AllowedCommands.Select(c => (int)c.Command).Distinct().Order());

    [Fact]
    public void Data_mode_is_only_read() => Assert.Throws<NotSupportedException>(() => IcomCivClient.Frame(0xA2, 0x1A, 0x06, [0x01, 0x01]));

    [Theory]
    [InlineData("A2", 0xA2)]
    [InlineData("a2h", 0xA2)]
    [InlineData("0x94", 0x94)]
    [InlineData(" 7 ", 0x07)]
    public void Civ_addresses_parse(string text, byte address)
    {
        Assert.True(CatOptions.TryParseCivAddress(text, out var parsed));
        Assert.Equal(address, parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("A2A")]
    [InlineData("G1")]
    public void Bad_civ_addresses_are_refused(string text) => Assert.False(CatOptions.TryParseCivAddress(text, out _));

    [Theory]
    [InlineData("COM7", 0xA2, null)]
    [InlineData("nope", 0xA2, "is not a serial port")]
    [InlineData("COM7", 0xE0, "is not a radio's CI-V address")]
    [InlineData("COM7", 0x00, "is not a radio's CI-V address")]
    public void Icom_options_are_checked(string port, byte address, string? problem)
    {
        var options = new CatOptions(CatKind.Icom, port, 115200, address);

        if (problem is null)
        {
            Assert.Null(options.Problem);
        }
        else
        {
            Assert.Contains(problem, options.Problem);
        }
    }

    [Fact]
    public async Task Icom_options_make_a_ci_v_client()
    {
        await using var icom = new CatOptions(CatKind.Icom, "com9", 19200).Create();

        Assert.Equal("Icom CI-V on COM9 at 19200 Bd", icom!.Description);
    }

    /// <summary>
    /// An IC-9700's CI-V port: answers 03, 04, 05, 19 00 and 1A 06, and can echo our frames
    /// back (CI-V USB Echo Back, or a CI-V bus) and send transceive reports.
    /// </summary>
    private sealed class FakeIcom : ICatBytePort
    {
        private readonly Queue<byte> _out = new();
        private double _dial = 144_800_000;

        public byte Address { get; init; } = 0xA2;

        public bool Echo { get; init; }

        public bool RefuseSets { get; init; }

        public bool Silent { get; init; }

        public bool Unplugged { get; set; }

        public bool DataMode { get; set; }

        public string? Unasked { get; set; }

        /// <summary>Frames to spoil with a collision jam.</summary>
        public int Jam { get; set; }

        public bool Disposed { get; private set; }

        public List<string> Sent { get; } = [];

        public string Name => "COM7 at 115200 Bd";

        public void Open()
        {
        }

        public void Write(ReadOnlySpan<byte> bytes)
        {
            if (Unplugged)
            {
                throw new IOException("The device is not connected.");
            }

            var frame = bytes.ToArray();
            Sent.Add(Convert.ToHexString(frame));
            if (Echo)
            {
                Answer(frame);
            }

            if (Silent || frame[2] != Address)
            {
                return;
            }

            if (Jam > 0)
            {
                Jam--;
                Answer([0xFE, 0xFE, 0xE0, Address, 0xFC, 0xFC, 0xFD]);
                return;
            }

            if (Unasked is { } report)
            {
                Answer(Convert.FromHexString(report));
                Unasked = null;
            }

            var body = frame[4..^1];
            switch (body[0])
            {
                case 0x03:
                    Reply([0x03, .. IcomCivClient.EncodeFrequency(_dial)]);
                    break;
                case 0x04:
                    Reply([0x04, 0x05, 0x01]);
                    break;
                case 0x05 when RefuseSets:
                    Reply([0xFA]);
                    break;
                case 0x05:
                    _dial = IcomCivClient.DecodeFrequency(body.AsSpan(1))!.Value;
                    Reply([0xFB]);
                    break;
                case 0x19:
                    Reply([0x19, 0x00, Address]);
                    break;
                case 0x1A:
                    Reply([0x1A, 0x06, (byte)(DataMode ? 1 : 0), (byte)(DataMode ? 1 : 0)]);
                    break;
                default:
                    Reply([0xFA]);
                    break;
            }
        }

        private void Reply(byte[] body) => Answer([0xFE, 0xFE, 0xE0, Address, .. body, 0xFD]);

        private void Answer(byte[] bytes)
        {
            foreach (var b in bytes)
            {
                _out.Enqueue(b);
            }
        }

        public byte ReadByte(TimeSpan timeout) => _out.TryDequeue(out var b) ? b : throw new TimeoutException();

        public void DiscardInput()
        {
            // Our discard runs before each command: a report already waiting is dropped, which is fine.
            _out.Clear();
        }

        public void Dispose() => Disposed = true;
    }
}
