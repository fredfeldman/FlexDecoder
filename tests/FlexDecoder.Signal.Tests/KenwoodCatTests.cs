using System.Text;
using FlexDecoder.Signal.Cat;

namespace FlexDecoder.Signal.Tests;

public sealed class KenwoodCatTests
{
    [Fact]
    public async Task Connect_turns_off_auto_information_and_names_the_model()
    {
        var radio = new FakeKenwood();
        await using var cat = new KenwoodCatClient(() => radio, "COM5 at 9600 Bd");

        await cat.ConnectAsync();

        Assert.Equal("AI0;", radio.Sent[0]);
        Assert.Contains("ID;", radio.Sent);
        Assert.Equal("TS-590SG", cat.Model);
        Assert.Equal("Kenwood CAT on COM5 at 9600 Bd, TS-590SG", cat.Description);
    }

    [Fact]
    public async Task Reads_and_sets_the_frequency_and_reads_the_mode()
    {
        var radio = new FakeKenwood();
        await using var cat = new KenwoodCatClient(() => radio, "COM5");

        Assert.Equal(14_074_000, await cat.GetFrequencyAsync());
        await cat.SetFrequencyAsync(7_074_000);
        Assert.Equal(7_074_000, await cat.GetFrequencyAsync());
        Assert.Equal("USB", await cat.GetModeAsync());
        Assert.Contains("FA00007074000;", radio.Sent);
    }

    [Fact]
    public async Task A_set_the_radio_ignores_is_reported()
    {
        var radio = new FakeKenwood { IgnoreSets = true };
        await using var cat = new KenwoodCatClient(() => radio, "COM5");

        var ex = await Assert.ThrowsAsync<CatException>(() => cat.SetFrequencyAsync(60_000_000));

        Assert.Contains("stayed at 14074 kHz", ex.Message);
    }

    [Fact]
    public async Task Unasked_reports_are_skipped()
    {
        var radio = new FakeKenwood();
        await using var cat = new KenwoodCatClient(() => radio, "COM5");
        await cat.ConnectAsync();

        radio.Unasked = "IF00014074000     +00000000002000000;";

        Assert.Equal(14_074_000, await cat.GetFrequencyAsync());
    }

    [Fact]
    public async Task A_busy_answer_is_retried_once()
    {
        var radio = new FakeKenwood();
        await using var cat = new KenwoodCatClient(() => radio, "COM5");
        await cat.ConnectAsync();

        radio.BusyAnswers = 1;
        Assert.Equal(14_074_000, await cat.GetFrequencyAsync());

        radio.BusyAnswers = 2;
        var ex = await Assert.ThrowsAsync<CatException>(() => cat.GetFrequencyAsync());
        Assert.Contains("not understood, or busy", ex.Message);
    }

    [Fact]
    public async Task Silence_is_explained()
    {
        var radio = new FakeKenwood { Silent = true };
        await using var cat = new KenwoodCatClient(() => radio, "COM5 at 9600 Bd");

        var ex = await Assert.ThrowsAsync<CatException>(() => cat.ConnectAsync());

        Assert.Contains("did not answer \"FA;\"", ex.Message);
        Assert.Contains("at this speed?", ex.Message);
        Assert.True(radio.Disposed);
    }

    [Fact]
    public async Task A_radio_without_id_still_connects()
    {
        var radio = new FakeKenwood { Id = null };
        await using var cat = new KenwoodCatClient(() => radio, "COM5");

        await cat.ConnectAsync();

        Assert.Null(cat.Model);
        Assert.Equal("Kenwood CAT on COM5", cat.Description);
    }

    [Fact]
    public async Task A_lost_port_is_reopened_once()
    {
        var opened = 0;
        FakeKenwood? radio = null;
        await using var cat = new KenwoodCatClient(() => { opened++; return radio = new FakeKenwood(); }, "COM5");
        await cat.ConnectAsync();

        radio!.Unplugged = true;

        Assert.Equal(14_074_000, await cat.GetFrequencyAsync());
        Assert.Equal(2, opened);
    }

    [Theory]
    [InlineData("1", "LSB")]
    [InlineData("2", "USB")]
    [InlineData("6", "FSK")]
    [InlineData("8", "mode 8")]
    public void Modes_are_named_as_hamlib_names_them(string md, string name) => Assert.Equal(name, KenwoodCatClient.ModeName(md));

    [Theory]
    [InlineData(CatKind.Kenwood, "COM5", null)]
    [InlineData(CatKind.Kenwood, "com12", null)]
    [InlineData(CatKind.Kenwood, "/dev/ttyUSB0", "is not a serial port")]
    [InlineData(CatKind.Kenwood, "COM", "is not a serial port")]
    [InlineData(CatKind.Rigctld, "localhost:4532", null)]
    [InlineData(CatKind.Rigctld, "two words", "is not a rigctld address")]
    [InlineData(CatKind.None, "", null)]
    public void Cat_options_are_checked(CatKind kind, string address, string? problem)
    {
        var options = new CatOptions(kind, address);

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
    public async Task Cat_options_make_the_right_client()
    {
        await using var kenwood = new CatOptions(CatKind.Kenwood, "com7", 38400).Create();
        await using var rigctld = new CatOptions(CatKind.Rigctld, "shack:4533").Create();

        Assert.Equal("Kenwood CAT on COM7 at 38400 Bd", kenwood!.Description);
        Assert.Equal("rigctld at shack:4533", rigctld!.Description);
        Assert.Null(new CatOptions(CatKind.None, "").Create());
        Assert.Throws<ArgumentException>(() => new CatOptions(CatKind.Kenwood, "nope").Create());
    }

    /// <summary>A Kenwood radio's CAT port: answers FA, MD and ID; set commands have no answer.</summary>
    private sealed class FakeKenwood : ICatPort
    {
        private readonly Queue<char> _out = new();
        private double _dial = 14_074_000;

        public string? Id { get; init; } = "023";

        public bool IgnoreSets { get; init; }

        public bool Silent { get; init; }

        public bool Unplugged { get; set; }

        public string? Unasked { get; set; }

        public int BusyAnswers { get; set; }

        public bool Disposed { get; private set; }

        public List<string> Sent { get; } = [];

        public string Name => "COM5 at 9600 Bd";

        public void Open()
        {
        }

        public void Write(string text)
        {
            if (Unplugged)
            {
                throw new IOException("The device is not connected.");
            }

            Sent.Add(text);
            if (Silent)
            {
                return;
            }

            if (Unasked is { } report)
            {
                Answer(report);
                Unasked = null;
            }

            var command = text.TrimEnd(';');
            if (BusyAnswers > 0 && !command.StartsWith("AI", StringComparison.Ordinal))
            {
                BusyAnswers--;
                Answer("?;");
                return;
            }

            switch (command)
            {
                case "FA":
                    Answer($"FA{_dial:00000000000};");
                    break;
                case "MD":
                    Answer("MD2;");
                    break;
                case "ID":
                    Answer(Id is null ? "?;" : $"ID{Id};");
                    break;
                case var set when set.StartsWith("FA", StringComparison.Ordinal):
                    if (!IgnoreSets)
                    {
                        _dial = double.Parse(set[2..]);
                    }

                    break;
            }
        }

        private void Answer(string text)
        {
            foreach (var c in text)
            {
                _out.Enqueue(c);
            }
        }

        public string ReadUntil(char terminator, TimeSpan timeout)
        {
            var text = new StringBuilder();
            while (_out.TryDequeue(out var c))
            {
                text.Append(c);
                if (c == terminator)
                {
                    return text.ToString();
                }
            }

            throw new TimeoutException();
        }

        public void DiscardInput() => _out.Clear();

        public void Dispose() => Disposed = true;
    }
}
