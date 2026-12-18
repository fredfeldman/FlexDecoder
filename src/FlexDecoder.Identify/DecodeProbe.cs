using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;

namespace FlexDecoder.Identify;

/// <summary>What a trial decode found.</summary>
/// <param name="PublishedHz">Channel frequency tried (as the mode publishes it).</param>
/// <param name="Messages">Messages decoded.</param>
/// <param name="Synced">The decoder locked on (sync found, phasing, start of a chart) at some point.</param>
/// <param name="First">Summary of the first message, if any.</param>
/// <param name="Error">Why it could not run, if it did not.</param>
/// <param name="Fields">Fields of the first message (a decoder may report the speed and shift it locked to).</param>
public sealed record ProbeResult(string ModeId, double PublishedHz, int Messages, bool Synced, string? First, string? Error = null,
    IReadOnlyList<KeyValuePair<string, string>>? Fields = null)
{
    /// <summary>A message decoded: the identification is all but certain.</summary>
    public bool Confirmed => Messages > 0;

    public string Text => Error is not null ? Error
        : Confirmed ? $"decoded {Messages} message{(Messages == 1 ? "" : "s")}" + (First is null ? "" : $": {First}")
        : Synced ? "locked on, nothing decoded yet" : "no decode";
}

/// <summary>Runs a mode's own decoder over a capture for a trial decode.</summary>
public static class DecodeProbe
{
    /// <summary>Whether a message is free text (its summary is the text itself, as RTTY sends).</summary>
    internal static bool IsText(DecodedMessage message) => message.Raw is string raw && raw == message.Summary;

    /// <summary>
    /// Free text from a trial decode must read like text: a decoder fed the wrong signal prints
    /// punctuation, figures and letter salad. Judged on everything the probe printed: at least
    /// 20 characters, mostly letters, enough vowels, spaces between words, no letter four times
    /// running ("Y GOCFAFPffffOIVIO" and "+kX BYIVOVIOCF" are not text).
    /// </summary>
    internal static bool PlausibleText(string raw)
    {
        raw = raw.Trim();
        var letters = raw.Count(c => char.IsAsciiLetter(c) || c == ' ');
        var vowels = raw.Count(c => "AEIOUaeiou".Contains(c));
        var alpha = raw.Count(char.IsAsciiLetter);
        var spaces = raw.Count(c => c == ' ');
        var runs = System.Text.RegularExpressions.Regex.IsMatch(raw, @"([A-Za-z])\1{3}");
        var longest = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).DefaultIfEmpty("").Max(w => w.Length);
        return raw.Length >= 20 && letters >= 0.8 * raw.Length && vowels >= 0.25 * Math.Max(1, alpha)
            && spaces >= 0.07 * raw.Length && longest <= 14 && !runs;
    }

    /// <param name="within">
    /// Count only messages from signals overlapping this band (each spans its reported frequency
    /// and the given width above it): a channel holding many signals, as FT8's 3 kHz, decodes
    /// its neighbours too, and they say nothing about the signal being identified.
    /// </param>
    public static ProbeResult Run(IDecoderMode mode, SignalCapture capture, double publishedHz, CancellationToken ct = default,
        (double LowHz, double HighHz, double SignalWidthHz)? within = null)
    {
        var spec = mode.Channel;
        if (spec.LowHz(publishedHz) < capture.LowHz || spec.HighHz(publishedHz) > capture.HighHz)
        {
            return new ProbeResult(mode.Id, publishedHz, 0, false, null, "channel outside the capture");
        }

        ChannelExtractor extractor;
        try
        {
            extractor = new ChannelExtractor(capture.Rate, capture.CentreHz, publishedHz, spec.SignalOffsetHz, spec.PassbandHalfWidthHz, spec.TargetRate);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return new ProbeResult(mode.Id, publishedHz, 0, false, null, ex.Message);
        }

        var messages = new List<DecodedMessage>();
        var statusSeen = false;
        void Emit(DecodeEvent e)
        {
            lock (messages)
            {
                if (e is DecodedMessage m)
                {
                    messages.Add(m);
                }
                else
                {
                    statusSeen = true;
                }
            }
        }

        var synced = false;
        using var decoder = mode.CreateDecoder(new ChannelContext(publishedHz, extractor.OutputRate, capture.Source, Emit, IsProbe: true));
        var block = 2 * (int)(capture.Rate / 10);
        for (var i = 0; i < capture.Samples.Length && !ct.IsCancellationRequested; i += block)
        {
            var part = capture.Samples.AsSpan(i, Math.Min(block, capture.Samples.Length - i));
            var channel = extractor.Process(part);
            decoder.Process(channel, capture.Start + TimeSpan.FromSeconds(i / 2 / capture.Rate));
            synced |= decoder.Stats.Synced;
        }

        decoder.Flush();
        synced |= decoder.Stats.Synced;
        lock (messages)
        {
            // Free text counts only if, all together, it reads like text.
            var text = string.Join(" ", messages.Where(IsText).Select(m => m.Summary));
            if (text.Length > 0 && !PlausibleText(text))
            {
                statusSeen |= messages.Count > 0;
                messages.RemoveAll(IsText);
            }

            if (within is { } band)
            {
                messages.RemoveAll(m => m.FrequencyHz > band.HighHz || m.FrequencyHz + band.SignalWidthHz < band.LowHz);
            }

            // Too short a capture to be sure of a whole transmission (a slot mode): no decode proves nothing.
            var tooShort = messages.Count == 0 && capture.Seconds < mode.ProbeSeconds
                ? $"{capture.Seconds:0} s is too short to be sure: {mode.DisplayName} needs a {mode.ProbeSeconds:0} s capture"
                : null;
            return new ProbeResult(mode.Id, publishedHz, messages.Count, synced || statusSeen || decoder.Stats.Decoded > 0,
                messages.FirstOrDefault()?.Summary, tooShort, messages.FirstOrDefault()?.Fields);
        }
    }
}
