using System.Text;

namespace FlexDecoder.Modes.Pactor;

/// <summary>
/// Builds PACTOR-I packets and whole exchanges as I/Q, for tests, the signal simulator and
/// sensitivity runs. It follows the published structure (see <see cref="PactorProtocol"/>); where
/// the sources are silent it makes the assumptions stated there, and pads a Huffman data field
/// with whole idle characters, then the first bits of one more (a code that never completes).
/// </summary>
public static class PactorEncoder
{
    /// <summary>A data packet's bytes: header, data, status, CRC.</summary>
    public static byte[] DataPacket(int baud, byte header, ReadOnlySpan<byte> data, PactorStatus status, PactorCrc? crc = null)
    {
        var n = PactorProtocol.DataBytes(baud);
        if (data.Length != n)
        {
            throw new ArgumentException($"A {baud} Bd packet holds {n} data bytes.", nameof(data));
        }

        var frame = new byte[n + 4];
        frame[0] = header;
        data.CopyTo(frame.AsSpan(1));
        frame[n + 1] = status.ToByte();
        var (a, b) = (crc ?? PactorCrc.Default).Bytes(frame.AsSpan(1, n + 1));
        frame[n + 2] = a;
        frame[n + 3] = b;
        return frame;
    }

    /// <summary>
    /// Fills a data field with as much of <paramref name="text"/> (from <paramref name="start"/>)
    /// as fits whole; returns the field and how many characters went in.
    /// </summary>
    public static (byte[] Data, int Taken) Fill(int baud, PactorDataFormat format, string text, int start)
    {
        var n = PactorProtocol.DataBytes(baud);
        if (format == PactorDataFormat.Ascii)
        {
            var data = Enumerable.Repeat(PactorHuffman.Idle, n).ToArray();
            var taken = Math.Min(n, text.Length - start);
            for (var i = 0; i < taken; i++)
            {
                data[i] = (byte)(text[start + i] & 0x7F);
            }

            return (data, taken);
        }

        var bits = new StringBuilder();
        var count = 0;
        while (start + count < text.Length && bits.Length + PactorHuffman.Encode((byte)text[start + count]).Length <= n * 8)
        {
            bits.Append(PactorHuffman.Encode((byte)text[start + count]));
            count++;
        }

        var idle = PactorHuffman.Encode(PactorHuffman.Idle);
        while (bits.Length < n * 8)
        {
            bits.Append(idle[..Math.Min(idle.Length, (n * 8) - bits.Length)]);
        }

        var packed = new bool[n * 8];
        for (var i = 0; i < packed.Length; i++)
        {
            packed[i] = bits[i] == '1';
        }

        return (PactorProtocol.ToBytes(packed), count);
    }

    /// <summary>An address field: the callsign in ASCII, filled with 0F to eight bytes.</summary>
    public static byte[] Address(string callsign)
    {
        var a = Enumerable.Repeat(PactorProtocol.AddressFill, PactorProtocol.AddressBytes).ToArray();
        for (var i = 0; i < Math.Min(callsign.Length, a.Length); i++)
        {
            a[i] = (byte)char.ToUpperInvariant(callsign[i]);
        }

        return a;
    }

    /// <summary>The call (synchronisation) packet: header and address at 100 Bd, then six address bytes at 200 Bd.</summary>
    public static IEnumerable<(int Baud, bool Bit)> CallPacket(string callee)
    {
        var address = Address(callee);
        foreach (var b in PactorProtocol.BitsLsbFirst([PactorProtocol.Header, .. address]))
        {
            yield return (100, b);
        }

        foreach (var b in PactorProtocol.BitsLsbFirst(address.Take(PactorProtocol.FastAddressBytes)))
        {
            yield return (200, b);
        }
    }

    /// <summary>Bits of a control signal (0 = CS1 … 3 = CS4), at 100 Bd.</summary>
    public static IEnumerable<bool> ControlSignal(int index) =>
        PactorProtocol.BitsLsbFirst(PactorProtocol.ControlSignals[index], PactorProtocol.ControlSignalBits);

    /// <summary>
    /// A connected exchange: the master calls <paramref name="slave"/> (twice), the slave answers CS4 (200 Bd) and the
    /// master sends <paramref name="masterText"/>; if <paramref name="slaveText"/> is given the
    /// slave breaks in (CS3) and sends it; then the master ends the link with a QRT packet.
    /// Every station toggles its shift polarity each cycle. Packets listed in
    /// <paramref name="lostPackets"/> (counting the master's data packets from 0) are not
    /// acknowledged and are sent again, as on a real link.
    /// </summary>
    public static PactorAir ArqExchange(
        string slave,
        string masterText,
        string? slaveText = null,
        int baud = 200,
        PactorDataFormat format = PactorDataFormat.Huffman,
        IReadOnlyCollection<int>? lostPackets = null,
        PactorCrc? crc = null,
        double masterHz = 0,
        double slaveHz = 0,
        double slaveAmplitude = 0.7)
    {
        var air = new PactorAir();
        var lost = lostPackets ?? [];
        var t = 0.3;
        var cycle = 0;
        const double turnaround = 0.05;

        // Calls: the slave answers the second one.
        for (var i = 0; i < 2; i++, cycle++, t += PactorProtocol.CycleSeconds)
        {
            air.Add(t, CallPacket(slave), Inverted(cycle), masterHz, 1);
        }

        air.Add(t - PactorProtocol.CycleSeconds + PactorProtocol.PacketSeconds + turnaround, 100, ControlSignal(baud == 200 ? 3 : 0), false, slaveHz, slaveAmplitude);

        var text = masterText;
        var header = PactorProtocol.Header;
        var count = 0;
        var position = 0;
        var packet = 0;
        while (position < text.Length || packet == 0)
        {
            header = (byte)~header;
            count = (count + 1) & 3;
            var (data, taken) = Fill(baud, format, text, position);
            var frame = DataPacket(baud, header, data, new PactorStatus(count, format, false, false, 0), crc);
            var tries = lost.Contains(packet) ? 2 : 1;
            for (var k = 0; k < tries; k++, cycle++, t += PactorProtocol.CycleSeconds)
            {
                air.Add(t, baud, PactorProtocol.BitsLsbFirst(frame), Inverted(cycle), masterHz, 1);
                var last = k == tries - 1;
                var breakIn = last && slaveText is not null && position + taken >= text.Length;
                if (!breakIn)
                {
                    // A repeated CS asks for the packet again.
                    air.Add(t + PactorProtocol.PacketSeconds + turnaround, 100, ControlSignal(0), false, slaveHz, slaveAmplitude);
                }
            }

            position += taken;
            packet++;
        }

        if (slaveText is not null)
        {
            // Changeover: the slave's CS3 heads its first packet, in the CS slot.
            var s = t - PactorProtocol.CycleSeconds + PactorProtocol.PacketSeconds + turnaround;
            air.Add(s, 100, ControlSignal(2), false, slaveHz, slaveAmplitude);
            s += PactorProtocol.ControlSignalSeconds;
            var sh = PactorProtocol.Header;
            var sc = 0;
            var sp = 0;
            var scycle = 0;
            while (sp < slaveText.Length)
            {
                sh = (byte)~sh;
                sc = (sc + 1) & 3;
                var (data, taken) = Fill(baud, format, slaveText, sp);
                var frame = DataPacket(baud, sh, data, new PactorStatus(sc, format, false, false, 0), crc);
                air.Add(s, baud, PactorProtocol.BitsLsbFirst(frame), Inverted(scycle++), slaveHz, slaveAmplitude);
                air.Add(s + PactorProtocol.PacketSeconds + turnaround, 100, ControlSignal(0), false, masterHz, 1);
                sp += taken;
                s += PactorProtocol.CycleSeconds;
            }

            // The master breaks back in to end the link.
            t = s - PactorProtocol.CycleSeconds + PactorProtocol.PacketSeconds + turnaround;
            air.Add(t, 100, ControlSignal(2), false, masterHz, 1);
            t += PactorProtocol.ControlSignalSeconds;
        }

        // QRT: the QRT bit and the receiving station's address byte-reversed, at 100 Bd.
        header = (byte)~header;
        count = (count + 1) & 3;
        var qrt = DataPacket(100, header, [.. Address(slave).Reverse()], new PactorStatus(count, PactorDataFormat.Ascii, false, true, 0), crc);
        air.Add(t, 100, PactorProtocol.BitsLsbFirst(qrt), Inverted(cycle), masterHz, 1);
        air.Add(t + PactorProtocol.PacketSeconds + turnaround, 100, ControlSignal(0), false, slaveHz, slaveAmplitude);
        air.End = t + PactorProtocol.CycleSeconds + 0.3;
        return air;
    }

    /// <summary>
    /// An FEC (unproto) transmission, as for CQ calls and bulletins: every packet sent
    /// <paramref name="repeats"/> times back to back, no gaps for control signals.
    /// </summary>
    public static PactorAir Fec(string text, int baud = 100, int repeats = 2, PactorDataFormat format = PactorDataFormat.Huffman, PactorCrc? crc = null, double centreHz = 0)
    {
        var air = new PactorAir();
        var t = 0.3;
        var header = PactorProtocol.Header;
        var count = 0;
        var position = 0;
        var n = 0;
        while (position < text.Length)
        {
            header = (byte)~header;
            count = (count + 1) & 3;
            var (data, taken) = Fill(baud, format, text, position);
            var frame = DataPacket(baud, header, data, new PactorStatus(count, format, false, false, 0), crc);
            for (var k = 0; k < repeats; k++, t += PactorProtocol.PacketSeconds)
            {
                air.Add(t, baud, PactorProtocol.BitsLsbFirst(frame), (n++ & 1) == 1, centreHz, 1);
            }

            position += taken;
        }

        air.End = t + 0.3;
        return air;
    }

    private static bool Inverted(int cycle) => (cycle & 1) == 1;
}

/// <summary>Timed FSK bursts (200 Hz shift) to turn into I/Q.</summary>
public sealed class PactorAir
{
    public const double ShiftHz = 200;

    private readonly List<(double Start, List<(int Baud, bool Bit)> Bits, bool Inverted, double CentreHz, double Amplitude)> _bursts = [];

    private readonly List<(double From, double To)> _fades = [];

    /// <summary>Seconds of signal, the end of the last burst plus a little.</summary>
    public double End { get; set; }

    public void Add(double start, int baud, IEnumerable<bool> bits, bool inverted, double centreHz, double amplitude) =>
        Add(start, bits.Select(b => (baud, b)), inverted, centreHz, amplitude);

    public void Add(double start, IEnumerable<(int Baud, bool Bit)> bits, bool inverted, double centreHz, double amplitude)
    {
        var list = bits.ToList();
        _bursts.Add((start, list, inverted, centreHz, amplitude));
        End = Math.Max(End, start + list.Sum(b => 1.0 / b.Baud) + 0.1);
    }

    /// <summary>Silences everything between two times, as a deep fade would (for memory-ARQ tests).</summary>
    public void Fade(double from, double to) => _fades.Add((from, to));

    /// <summary>Interleaved I/Q at <paramref name="sampleRate"/>; mark (a 1 bit, unless inverted) is the higher tone.</summary>
    public float[] ToIq(double sampleRate)
    {
        var total = (int)Math.Ceiling(End * sampleRate);
        var iq = new float[total * 2];
        foreach (var (start, bits, inverted, centre, amplitude) in _bursts)
        {
            var phase = 0.0;
            var t = start;
            foreach (var (baud, bit) in bits)
            {
                var from = (int)Math.Round(t * sampleRate);
                t += 1.0 / baud;
                var to = Math.Min(total, (int)Math.Round(t * sampleRate));
                var hz = centre + ((bit != inverted) ? ShiftHz / 2 : -ShiftHz / 2);
                for (var n = from; n < to; n++)
                {
                    iq[2 * n] += (float)(amplitude * Math.Cos(phase));
                    iq[(2 * n) + 1] += (float)(amplitude * Math.Sin(phase));
                    phase += 2 * Math.PI * hz / sampleRate;
                }

                phase %= 2 * Math.PI;
            }
        }

        foreach (var (from, to) in _fades)
        {
            for (var n = Math.Max(0, (int)(from * sampleRate)); n < Math.Min(total, (int)(to * sampleRate)); n++)
            {
                iq[2 * n] = 0;
                iq[(2 * n) + 1] = 0;
            }
        }

        return iq;
    }
}
