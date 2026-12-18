namespace FlexDecoder.Modes.Aprs.Tests;

/// <summary>Messages, bulletins and their acks (APRS 1.2 chapter 14), as the APRS page lists them.</summary>
public sealed class MessageLogTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static AprsReception Heard(string monitor, DateTimeOffset time)
    {
        var frame = Ax25Frame.ParseMonitor(monitor);
        return new AprsReception(time, 144_390_000, frame, AprsParser.Parse(frame));
    }

    [Fact]
    public void Message_is_logged_with_its_parts()
    {
        var log = new AprsMessageLog();
        var change = log.Add(Heard("KB2ICI-14>APRS::WU2Z     :Testing{003", T0));
        var m = Assert.IsType<AprsMessage>(change.Added);
        Assert.Null(change.Updated);
        Assert.Equal(AprsMessageKind.Message, m.Kind);
        Assert.Equal("KB2ICI-14", m.From);
        Assert.Equal("WU2Z", m.To);
        Assert.Equal("Testing", m.Text);
        Assert.Equal("003", m.Number);
        Assert.Equal(AprsMessageState.None, m.State);
        Assert.Null(m.RelayedBy);
    }

    [Fact]
    public void Retries_are_counted_not_listed_again()
    {
        var log = new AprsMessageLog();
        log.Add(Heard("KB2ICI-14>APRS::WU2Z     :Testing{003", T0));
        var again = log.Add(Heard("KB2ICI-14>APRS::WU2Z     :Testing{003", T0.AddSeconds(30)));
        Assert.Null(again.Added);
        var m = Assert.Single(log.Messages);
        Assert.Same(m, again.Updated);
        Assert.Equal(2, m.Count);
        Assert.Equal(T0.AddSeconds(30), m.LastHeard);

        // Another number, or the same text much later, is a new message.
        Assert.NotNull(log.Add(Heard("KB2ICI-14>APRS::WU2Z     :Testing{004", T0.AddMinutes(1))).Added);
        Assert.NotNull(log.Add(Heard("KB2ICI-14>APRS::WU2Z     :Testing{003", T0 + AprsMessageLog.RepeatWindow + TimeSpan.FromMinutes(1))).Added);
        Assert.Equal(3, log.Messages.Count);
    }

    [Fact]
    public void Ack_and_reject_mark_the_message_they_answer()
    {
        var log = new AprsMessageLog();
        log.Add(Heard("KB2ICI-14>APRS::WU2Z     :Testing{003", T0));
        log.Add(Heard("KB2ICI-14>APRS::WU2Z     :Other{004", T0));

        // The ack comes from the addressee, addressed to the sender.
        var ack = log.Add(Heard("WU2Z>APRS::KB2ICI-14:ack003", T0.AddSeconds(5)));
        Assert.Equal("Testing", ack.Updated?.Text);
        Assert.Equal(AprsMessageState.Acked, log.Messages[0].State);
        Assert.Equal(AprsMessageState.None, log.Messages[1].State);

        Assert.Equal("Other", log.Add(Heard("WU2Z>APRS::KB2ICI-14:rej004", T0.AddSeconds(6))).Updated?.Text);
        Assert.Equal(AprsMessageState.Rejected, log.Messages[1].State);

        // An ack from someone else, or for a number never sent, changes nothing; acks are not listed.
        Assert.Null(log.Add(Heard("N0CALL>APRS::KB2ICI-14:ack003", T0)).Updated);
        Assert.Null(log.Add(Heard("WU2Z>APRS::KB2ICI-14:ack999", T0)).Updated);
        Assert.Equal(2, log.Messages.Count);
    }

    [Fact]
    public void Reply_ack_number_is_matched_on_its_own_part()
    {
        // Reply-ack form "{MM}AA": the message's own number is MM.
        var log = new AprsMessageLog();
        log.Add(Heard("KB2ICI-14>APRS::WU2Z     :Hello{12}AB", T0));
        Assert.NotNull(log.Add(Heard("WU2Z>APRS::KB2ICI-14:ack12}", T0.AddSeconds(5))).Updated);
        Assert.Equal(AprsMessageState.Acked, Assert.Single(log.Messages).State);
    }

    [Fact]
    public void Bulletins_and_announcements_are_kept_and_other_packets_are_not()
    {
        var log = new AprsMessageLog();
        Assert.Equal(AprsMessageKind.Bulletin, log.Add(Heard("N0CALL>APRS::BLN3     :Snow expected", T0)).Added?.Kind);
        Assert.Equal(AprsMessageKind.Announcement, log.Add(Heard("N0CALL>APRS::BLNQ     :Mt St Helens", T0)).Added?.Kind);
        Assert.Null(log.Add(Heard("N0CALL>APRS::N0CALL   :PARM.Battery,Btemp", T0)).Added);
        Assert.Null(log.Add(Heard("N0CALL>APRS:!4903.50N/07201.75W-", T0)).Added);
        Assert.Null(log.Add(Heard("N0CALL>APRS:>Status", T0)).Added);
        Assert.Equal(2, log.Messages.Count);
    }

    [Fact]
    public void Relayed_message_is_from_its_originator()
    {
        var log = new AprsMessageLog();
        var m = log.Add(Heard("IGATE>APRS:}WB4APR-14>APRS,TCPIP,G9RXG*::WU2Z     :Hi there{7", T0)).Added;
        Assert.NotNull(m);
        Assert.Equal("WB4APR-14", m.From);
        Assert.Equal("IGATE", m.RelayedBy);
        Assert.Equal("Hi there", m.Text);
        Assert.Equal("7", m.Number);
    }
}
