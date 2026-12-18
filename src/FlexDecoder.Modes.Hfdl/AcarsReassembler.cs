namespace FlexDecoder.Modes.Hfdl;

/// <summary>
/// Joins ACARS messages sent in several blocks (ARINC 618: every block but the last ends with ETB).
/// <para>
/// Downlink blocks of one message share the first three characters of the message sequence
/// number ("M01") and count with its fourth ("A", "B", …). Uplinks carry no message number, so
/// their blocks are collected per aircraft and label in the order they arrive. A block sent again
/// (HFDL repeats what was not acknowledged) replaces the earlier copy. An unfinished uplink is
/// abandoned when its block ID comes again with other text, or after <see cref="UplinkGap"/>
/// without a block, so the start of a message whose end was missed is not joined to the next.
/// </para>
/// <para>
/// <see cref="Apply"/> passes PDUs through, replacing the final block of a message with the
/// whole message (<see cref="AcarsMessage.Blocks"/> &gt; 1). A downlink final block whose earlier
/// blocks are missing is marked <see cref="AcarsMessage.EarlierBlocksMissing"/>; an uplink one
/// cannot be told from a single-block message. Only blocks with a good CRC are used. Thread-safe.
/// </para>
/// </summary>
public sealed class AcarsReassembler(TimeSpan? timeout = null)
{
    /// <summary>How long the blocks of an unfinished message (and a finished one, for repeats) are kept.</summary>
    public TimeSpan Timeout { get; } = timeout ?? TimeSpan.FromMinutes(10);

    /// <summary>The longest wait between two blocks of one uplink before it is taken to be abandoned.</summary>
    public static TimeSpan UplinkGap { get; } = TimeSpan.FromMinutes(2);

    private readonly Lock _lock = new();
    private readonly Dictionary<Key, Pending> _pending = [];
    private readonly Dictionary<Key, (IReadOnlyList<AcarsMessage> Blocks, AcarsMessage Whole, DateTimeOffset At)> _done = [];
    private readonly FlexDecoder.Modes.Acars.MiamFileReassembler _miamFiles = new();

    /// <summary>The PDU with each final ACARS block replaced by its whole message.</summary>
    public HfdlPdu Apply(HfdlPdu pdu, DateTimeOffset at)
    {
        if (pdu is not HfdlMpdu mpdu || !mpdu.Lpdus.Any(l => l is { CrcOk: true, Network: HfnEnvelopedData { Acars: { CrcOk: true } } }))
        {
            return pdu;
        }

        var lpdus = new List<HfdlLpdu>(mpdu.Lpdus.Count);
        var changed = false;
        foreach (var lpdu in mpdu.Lpdus)
        {
            if (lpdu is { CrcOk: true, Network: HfnEnvelopedData { Acars: { CrcOk: true } block } envelope })
            {
                var result = AddMiamFile(Add(block, at), at);
                if (!ReferenceEquals(result, block))
                {
                    lpdus.Add(lpdu with { Network = envelope with { Acars = result } });
                    changed = true;
                    continue;
                }
            }

            lpdus.Add(lpdu);
        }

        return changed ? mpdu with { Lpdus = lpdus } : pdu;
    }

    /// <summary>
    /// Adds one block. Returns the whole message for a final block (or the block itself when the
    /// message had only one), and the block unchanged otherwise.
    /// </summary>
    public AcarsMessage Add(AcarsMessage block, DateTimeOffset at)
    {
        if (!block.CrcOk)
        {
            return block;
        }

        lock (_lock)
        {
            Expire(at);
            var key = KeyOf(block);
            var sequence = SequenceOf(block);

            // A block sent again after its message was put together: the final one stands for the
            // whole message again, the others are left out so they do not start a new one.
            if (_done.TryGetValue(key, out var done) && done.Blocks.Any(b => SameBlock(b, block)))
            {
                return block.FinalBlock ? done.Whole : block;
            }

            // A different first block means a new message under the same number: drop the unfinished one.
            if (_pending.TryGetValue(key, out var pending) && sequence == 'A'
                && pending.Blocks.Any(b => SequenceOf(b) == 'A' && b.Text != block.Text))
            {
                _pending.Remove(key);
                pending = null;
            }

            // Uplinks have no number to tell messages apart: a block ID already held with other
            // text, or a long pause, means the unfinished one was abandoned and this is a new one.
            if (pending is not null && sequence is null
                && (at - pending.Seen > UplinkGap || pending.Blocks.Any(b => b.BlockId == block.BlockId && b.Text != block.Text)))
            {
                _pending.Remove(key);
                pending = null;
            }

            if (block.FinalBlock && pending is null)
            {
                // Single-block message, or the last block of one whose start was missed.
                return sequence is null or 'A' ? block : block with { EarlierBlocksMissing = true };
            }

            if (pending is null)
            {
                pending = new Pending();
                _pending[key] = pending;
            }

            pending.Seen = at;
            var index = pending.Blocks.FindIndex(b => sequence is not null ? SequenceOf(b) == sequence : b.BlockId == block.BlockId);
            if (index >= 0)
            {
                pending.Blocks[index] = block; // sent again
            }
            else
            {
                pending.Blocks.Add(block);
            }

            if (!block.FinalBlock)
            {
                return block;
            }

            _pending.Remove(key);
            var blocks = sequence is null ? pending.Blocks : [.. pending.Blocks.OrderBy(SequenceOf)];
            var missing = sequence is not null && !Contiguous(blocks);
            var whole = block with
            {
                Text = string.Concat(blocks.Select(b => b.Text)),
                Blocks = blocks.Count,
                EarlierBlocksMissing = missing,
            };
            _done[key] = (blocks, whole, at);
            return whole;
        }
    }

    /// <summary>
    /// Feeds a complete MIAM file transfer request or segment to the file reassembler; the segment
    /// that completes a file comes back with <see cref="AcarsMessage.MiamFile"/> set.
    /// </summary>
    public AcarsMessage AddMiamFile(AcarsMessage message, DateTimeOffset at)
    {
        if (message.DecodeMiam() is not { Frame: FlexDecoder.Modes.Acars.MiamFrameType.FileTransferRequest or FlexDecoder.Modes.Acars.MiamFrameType.FileSegment } frame)
        {
            return message;
        }

        return _miamFiles.Add(message.Registration, frame, message.MiamText, at) is { } file
            ? message with { MiamFile = file }
            : message;
    }

    /// <summary>Unfinished messages held now.</summary>
    public int PendingCount
    {
        get
        {
            lock (_lock)
            {
                return _pending.Count;
            }
        }
    }

    private void Expire(DateTimeOffset at)
    {
        foreach (var k in _pending.Where(p => at - p.Value.Seen > Timeout).Select(p => p.Key).ToList())
        {
            _pending.Remove(k);
        }

        foreach (var k in _done.Where(p => at - p.Value.At > Timeout).Select(p => p.Key).ToList())
        {
            _done.Remove(k);
        }
    }

    private static Key KeyOf(AcarsMessage b) =>
        new(b.IsDownlink, b.Registration, b.Label, b.IsDownlink && SequenceOf(b) is not null ? b.MessageNumber![..3] : "");

    /// <summary>Downlink block letter ('A' for the first block), or null where there is none.</summary>
    private static char? SequenceOf(AcarsMessage b) =>
        b.IsDownlink && b.MessageNumber is { Length: 4 } n && n[3] is >= 'A' and <= 'Z' ? n[3] : null;

    private static bool Contiguous(List<AcarsMessage> ordered)
    {
        for (var i = 0; i < ordered.Count; i++)
        {
            if (SequenceOf(ordered[i]) != (char)('A' + i))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameBlock(AcarsMessage a, AcarsMessage b) =>
        a.BlockId == b.BlockId && a.MessageNumber == b.MessageNumber && a.Text == b.Text;

    private readonly record struct Key(bool Downlink, string Registration, string Label, string Number);

    private sealed class Pending
    {
        public List<AcarsMessage> Blocks { get; } = [];

        public DateTimeOffset Seen { get; set; }
    }
}
