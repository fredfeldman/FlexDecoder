using System.Globalization;
using System.Text;

namespace FlexDecoder.Modes.Acars;

/// <summary>Text for MIAM frames, along the lines of libacars' output.</summary>
public static class MiamFormatter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>One line: frame, PDU and the start of the message.</summary>
    public static string Summary(MiamMessage m)
    {
        var sb = new StringBuilder("MIAM ").Append(m.FrameName);
        switch (m.Frame)
        {
            case MiamFrameType.FileTransferRequest:
                sb.Append(Inv, $" {m.FileId}, {m.FileSize} bytes");
                break;
            case MiamFrameType.FileSegment:
                sb.Append(Inv, $" {m.FileId}/{m.SegmentId}").Append(m.FileComplete ? ", file complete" : "");
                break;
            case MiamFrameType.FileTransferAbort:
                sb.Append(Inv, $" {m.FileId}: {m.AbortReasonText}");
                break;
            case MiamFrameType.FileTransferAccept or MiamFrameType.Pause or MiamFrameType.Resume:
                sb.Append(' ').Append(m.AllFiles ? "all files" : m.FileId?.ToString(Inv));
                break;
        }

        if (m.Core is { } c)
        {
            sb.Append(": ").Append(CoreSummary(c));
        }

        return sb.ToString();
    }

    private static string CoreSummary(MiamCorePdu c)
    {
        if (c.HeaderError is not null)
        {
            return c.HeaderError;
        }

        var sb = new StringBuilder(string.Create(Inv, $"v{c.Version} {c.TypeName}"));
        switch (c.Type)
        {
            case MiamPduType.Data:
                if (c.AcarsLabel is { } label)
                {
                    sb.Append(" label ").Append(label).Append(c.AcarsSublabel is { } sub ? $" {sub}" : "");
                }
                else if (c.AppId is { } app)
                {
                    sb.Append(" app ").Append(app);
                }

                if (c.BodyText is { } text)
                {
                    sb.Append(": ").Append(OneLine(text, 100));
                }
                else if (c.Body is { } body)
                {
                    sb.Append(Inv, $": {body.Length} octets");
                }

                break;
            case MiamPduType.Ack:
                sb.Append(Inv, $" of msg {c.AckMessageNumber}: {c.TransferResultText}");
                break;
        }

        if (c.BodyErrors.Count > 0)
        {
            sb.Append(" (").Append(string.Join(", ", c.BodyErrors)).Append(')');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Every field, one per line. <paramref name="downlink"/> decodes an ADS-C or CPDLC message
    /// carried inside.
    /// </summary>
    public static string Details(MiamMessage m, bool downlink)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"MIAM {m.FrameName}");
        switch (m.Frame)
        {
            case MiamFrameType.FileTransferRequest:
                sb.AppendLine(Inv, $"  File ID {m.FileId}, {m.FileSize} bytes, complete until {m.CompleteUntil:yyyy-MM-dd HH:mm:ss}");
                break;
            case MiamFrameType.FileTransferAccept:
                sb.AppendLine(Inv, $"  File ID {m.FileId}, segment size {m.SegmentSize}, segment temporization {m.OnGroundTempoSeconds} s on ground, {m.InFlightTempoSeconds} s in flight");
                break;
            case MiamFrameType.FileSegment:
                sb.AppendLine(Inv, $"  File ID {m.FileId}, segment {m.SegmentId}{(m.FileComplete ? ", completes the file" : ", file not complete yet")}");
                break;
            case MiamFrameType.FileTransferAbort:
                sb.AppendLine(Inv, $"  File ID {m.FileId}, reason {m.AbortReason} ({m.AbortReasonText})");
                break;
            case MiamFrameType.Pause:
                sb.AppendLine(Inv, $"  File ID {(m.AllFiles ? "all" : m.FileId?.ToString(Inv))}");
                break;
            case MiamFrameType.Resume:
                sb.AppendLine(Inv, $"  File ID {(m.AllFiles ? "all" : m.FileId?.ToString(Inv))}, segment temporization {m.OnGroundTempoSeconds} s on ground, {m.InFlightTempoSeconds} s in flight");
                break;
        }

        if (m.Core is { } c)
        {
            Core(sb, c, downlink);
        }

        return sb.ToString().TrimEnd();
    }

    private static void Core(StringBuilder sb, MiamCorePdu c, bool downlink)
    {
        sb.AppendLine(Inv, $"  MIAM core {c.TypeName}, version {c.Version}");
        if (c.HeaderError is not null)
        {
            sb.AppendLine($"    -- {c.HeaderError}");
            return;
        }

        if (c.PduLength is { } length)
        {
            sb.AppendLine(Inv, $"    PDU length {length}");
        }

        if (c.AircraftId is { } aircraft)
        {
            sb.AppendLine($"    Aircraft ID {aircraft}");
        }

        switch (c.Type)
        {
            case MiamPduType.Data:
                sb.AppendLine(Inv, $"    Msg num {c.MessageNumber}, ACK {(c.AckRequired == true ? "required" : "not required")}, compression {c.CompressionText}, encoding {c.EncodingText}");
                if (c.AcarsLabel is { } label)
                {
                    sb.AppendLine($"    ACARS label {label}"
                        + (c.AcarsSublabel is { } sub ? $", sublabel {sub}" : "")
                        + (c.AcarsMfi is { } mfi ? $", MFI {mfi}" : ""));
                }
                else
                {
                    sb.AppendLine($"    Application ID {c.AppId}");
                }

                if (c.BodyText is { } text)
                {
                    sb.AppendLine("    Message:");
                    foreach (var line in text.Split('\n'))
                    {
                        sb.AppendLine($"      {line.TrimEnd('\r')}");
                    }

                    if (c.AcarsLabel is { } inner && AcarsApplications.Decode(inner, text, downlink) is { } app)
                    {
                        foreach (var line in Arinc622Formatter.Details(app).Split('\n'))
                        {
                            sb.AppendLine($"      {line.TrimEnd('\r')}");
                        }
                    }
                }
                else if (c.Body is { } body)
                {
                    sb.AppendLine(Inv, $"    Message: {body.Length} octets {Convert.ToHexString(body, 0, Math.Min(body.Length, 64))}{(body.Length > 64 ? "…" : "")}");
                }

                break;
            case MiamPduType.Ack:
                sb.AppendLine(Inv, $"    Msg ACK num {c.AckMessageNumber}, transfer result {c.TransferResultText}");
                break;
            case MiamPduType.Aloha or MiamPduType.AlohaReply:
                sb.AppendLine($"    Compressions {(c.Type == MiamPduType.Aloha ? "supported" : "selected")}: {string.Join(", ", c.CompressionNames)}");
                sb.AppendLine($"    Networks supported: {string.Join(", ", c.NetworkNames)}");
                break;
        }

        foreach (var e in c.BodyErrors)
        {
            sb.AppendLine($"    -- {e}");
        }
    }

    private static string OneLine(string s, int max)
    {
        var t = s.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        return t.Length > max ? t[..max] + "…" : t;
    }
}
