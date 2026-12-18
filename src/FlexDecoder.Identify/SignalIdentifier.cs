using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;

namespace FlexDecoder.Identify;

/// <summary>What the identifier made of one signal.</summary>
/// <param name="Candidates">Best first; the top one is the answer.</param>
public sealed record Identification(
    DateTimeOffset Time,
    string Source,
    double LowHz,
    double HighHz,
    SignalFeatures Features,
    IReadOnlyList<Candidate> Candidates)
{
    public Candidate? Best => Candidates.Count > 0 ? Candidates[0] : null;

    /// <summary>Nothing in the band stands above the noise floor: no candidates were ranked.</summary>
    public bool OnlyNoiseFloor => SignalIdentifier.UnderNoiseGate(Features);

    /// <summary>The best candidate's trial decode produced a message.</summary>
    public bool Confirmed => Best?.Probe?.Confirmed == true;

    /// <summary>An RS-ID tag the station sent in the band, naming its mode.</summary>
    public RsIdTag? ModeTag { get; init; }

    /// <summary>A Link-11 preamble found in the band: the net's dial and frame rate.</summary>
    public Link11Preamble? Link11 { get; init; }

    /// <summary>
    /// "Olivia 8/500 (RS-ID)" when an RS-ID tag names a mode other than the best candidate's (often
    /// one FlexDecoder has no signature for), else null.
    /// </summary>
    public string? AnnouncedName => ModeTag is { } t && t.SignatureId != Best?.Signature.Id ? $"{t.Name} (RS-ID)" : null;
}

/// <summary>
/// Measures a signal, ranks the known signal types against it, and confirms the likeliest
/// decodable ones with a trial decode.
/// </summary>
public sealed class SignalIdentifier
{
    /// <summary>Candidates whose match is at least this get a trial decode.</summary>
    public const double ProbeMatch = 0.25;

    private const int MaxProbes = 3;

    private readonly SignatureDatabase _signatures;
    private readonly IFrequencyDatabase _frequencies;
    private readonly IReadOnlyDictionary<string, IDecoderMode> _modes;

    public SignalIdentifier(SignatureDatabase signatures, IFrequencyDatabase frequencies, IEnumerable<IDecoderMode> modes)
    {
        _signatures = signatures;
        _frequencies = frequencies;
        _modes = modes.GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<SignalSignature> Signatures => _signatures.All;

    /// <summary>Finds the signals in a capture.</summary>
    public IReadOnlyList<DetectedSignal> Detect(SignalCapture capture) => JoinLink11(capture, SignalDetector.Detect(capture));

    /// <summary>
    /// A Link-11 net's two preamble tones, 2310 Hz apart, are found as two narrow signals (its data
    /// tones, on only between them, rarely stand clear): when they are, they become one signal.
    /// </summary>
    internal static IReadOnlyList<DetectedSignal> JoinLink11(SignalCapture capture, IReadOnlyList<DetectedSignal> regions)
    {
        // A narrow tone with something detected 2310 Hz from it (the other tone, or a wider region
        // that took it in) is worth the closer look.
        static bool Holds(DetectedSignal r, double hz) => r.LowHz - 30 <= hz && r.HighHz + 30 >= hz;
        var result = regions.ToList();
        var nets = new List<Link11Preamble>();
        foreach (var a in regions.Where(r => r.WidthHz < 400).OrderByDescending(r => r.SnrDb))
        {
            if (nets.Any(n => n.LowHz <= a.PeakHz && n.HighHz >= a.PeakHz)
                || !regions.Any(b => b != a && (Holds(b, a.PeakHz + Link11.ToneSpacingHz) || Holds(b, a.PeakHz - Link11.ToneSpacingHz)))
                || Link11.Find(capture, a.LowHz, a.HighHz) is not { } net)
            {
                continue;
            }

            // The regions lying mostly within the waveform are parts of it; a wider one that only
            // reaches into it is left as it is.
            nets.Add(net);
            static double Overlap(DetectedSignal r, Link11Preamble n) => Math.Min(r.HighHz, n.HighHz) - Math.Max(r.LowHz, n.LowHz);
            var inside = result.Where(r => Overlap(r, net) >= 0.5 * r.WidthHz).ToList();
            result.RemoveAll(inside.Contains);
            result.Add(new DetectedSignal(Math.Min(net.LowHz, inside.Select(r => r.LowHz).DefaultIfEmpty(net.LowHz).Min()),
                Math.Max(net.HighHz, inside.Select(r => r.HighHz).DefaultIfEmpty(net.HighHz).Max()),
                net.DopplerToneHz, inside.Select(r => r.SnrDb).DefaultIfEmpty(a.SnrDb).Max()));
        }

        return [.. result.OrderBy(r => r.LowHz)];
    }

    /// <summary>
    /// Below this in-band SNR there is nothing to identify: bare noise measures about −12 to 0 dB
    /// (the narrower the band, the higher), the weakest signals the sweep identifies about +4 dB,
    /// and the detector itself wants 3 dB over the floor.
    /// </summary>
    public const double MinSnrDb = 3;

    /// <summary>
    /// A signal measured at least <see cref="WideHz"/> wide needs only this much: bare noise reads
    /// that wide only when its excess is spread thin (−19 dB or lower), and near 0 dB only a few
    /// hertz wide (one stray bin). A wide OFDM signal in a fade can sit 2–3 dB over the noise.
    /// </summary>
    public const double WideMinSnrDb = 1.5;

    public const double WideHz = 2000;

    /// <summary>Whether the measured band holds nothing but the noise floor.</summary>
    public static bool UnderNoiseGate(SignalFeatures f) => f.SnrDb < (f.BandwidthHz >= WideHz ? WideMinSnrDb : MinSnrDb);

    /// <summary>Identifies the signal between <paramref name="lowHz"/> and <paramref name="highHz"/>.</summary>
    public Identification Identify(SignalCapture capture, double lowHz, double highHz, bool probe = true, CancellationToken ct = default)
    {
        // A Link-11 preamble tone stands for the whole waveform around it: measure all of it.
        var link11 = Link11.Find(capture, lowHz, highHz);
        if (link11 is not null)
        {
            (lowHz, highHz) = (Math.Min(lowHz, link11.LowHz), Math.Max(highHz, link11.HighHz));
        }

        var features = Measure(capture, lowHz, highHz);
        if (link11 is not null)
        {
            // The data block's tones beat against each other and the net's polls come a few a second:
            // no frame-rate line of its own stands out. The preamble's two lines show the rate (they
            // are found 75 or 45.45 Hz apart, a few hertz either way: one station's pair may sit next
            // to another's, so the spacing itself is not measured finer).
            features = features with { EnvelopeRate = new SpectralLine(link11.FrameRate, link11.SidebandDb) };
        }

        // A tag is heard down to −16 dB, so look for one even under the gate.
        var tag = RsId.Find(capture, lowHz, highHz);
        if (UnderNoiseGate(features) && link11 is null)
        {
            // Ranking would only say which signature bare noise fits least badly.
            return new Identification(capture.Start, capture.Source, lowHz, highHz, features, []) { ModeTag = tag };
        }

        var known = _frequencies.Between(features.CentreHz - 5000, features.CentreHz + 5000);
        var withFrequencies = _frequencies.All.Select(f => f.ModeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = Classifier.Rank(features, _signatures.All, known, withFrequencies).ToList();
        if (probe)
        {
            candidates = Probe(capture, features, known, candidates, SubBands(lowHz, highHz, known), lowHz, highHz, ct);
        }

        candidates = Recognised(candidates, link11);
        return new Identification(capture.Start, capture.Source, lowHz, highHz, features, Announced(candidates, tag)) { ModeTag = tag, Link11 = link11 };
    }

    /// <summary>Signature of the Link-11 conventional waveform.</summary>
    public const string Link11ClewId = "link11clew";

    /// <summary>
    /// A Link-11 preamble (two tones 2310 Hz apart keyed together, the upper one turning its phase
    /// every frame) is as plain a mark as an RS-ID tag: Link-11 CLEW goes first, with the preamble
    /// in its "why" table. A trial decode of another mode would still come first.
    /// </summary>
    internal static List<Candidate> Recognised(List<Candidate> candidates, Link11Preamble? link11)
    {
        if (link11 is null || !candidates.Any(c => c.Signature.Id == Link11ClewId))
        {
            return candidates;
        }

        var weights = candidates.Select(c => c.Signature.Id == Link11ClewId
            ? (Candidate: c with { Checks = [new FeatureCheck("Link-11 preamble", link11.Describe(), "605 + 2915 Hz tones, 2915 Hz phase turned each frame", 1), .. c.Checks] },
               Weight: TagWeight * Math.Max(c.Confidence, 0.01))
            : (Candidate: c, Weight: c.Confidence)).ToList();
        var total = weights.Sum(w => w.Weight);
        return [.. weights
            .Select(w => w.Candidate with { Confidence = total > 0 ? w.Weight / total : 0 })
            .OrderByDescending(c => c.Probe?.Confirmed == true)
            .ThenByDescending(c => c.Confidence)];
    }

    /// <summary>How much more an RS-ID tag makes its mode's signature believed than the features alone.</summary>
    public const double TagWeight = 100;

    /// <summary>
    /// The station named its mode with an RS-ID tag: that mode's signature, if there is one, is all
    /// but certain (the code leaves no doubt which tag it was). A trial decode of another mode still
    /// comes first, as the tag may belong to an earlier transmission on the frequency.
    /// </summary>
    internal static List<Candidate> Announced(List<Candidate> candidates, RsIdTag? tag)
    {
        if (tag?.SignatureId is not { } id || !candidates.Any(c => c.Signature.Id == id))
        {
            return candidates;
        }

        var weights = candidates.Select(c => (c, Weight: c.Signature.Id == id ? TagWeight * Math.Max(c.Confidence, 0.01) : c.Confidence)).ToList();
        var total = weights.Sum(w => w.Weight);
        return [.. weights
            .Select(w => w.c with { Confidence = total > 0 ? w.Weight / total : 0 })
            .OrderByDescending(c => c.Probe?.Confirmed == true)
            .ThenByDescending(c => c.Confidence)];
    }

    /// <summary>Measures the features of the signal between the two frequencies.</summary>
    public static SignalFeatures Measure(SignalCapture capture, double lowHz, double highHz)
    {
        var centre = (lowHz + highHz) / 2;
        var half = Math.Max(10, (highHz - lowHz) / 2);

        // Keep noise either side for the floor: twice the width, at least 200 Hz more.
        var keep = (2 * half) + 200;
        var (iq, rate) = capture.Extract(centre, keep, Math.Max(1000, 2.5 * keep));
        // The floor from the extracted passband only (narrowed near the capture edge), not its roll-off.
        var passband = Math.Min(keep, 0.95 * ((0.5 * capture.Rate) - Math.Abs(centre - capture.CentreHz) - 1));
        return FeatureExtractor.Measure(iq, rate, centre, half * 1.1, passband);
    }

    /// <summary>
    /// A region this many times wider than the widest signal of a mode, on that mode's published
    /// channel, is taken for a sub-band full of its signals (FT8's 3 kHz holds dozens 50 Hz wide).
    /// </summary>
    public const double CrowdWidths = 2.5;

    /// <summary>
    /// Modes whose published channel holds most of the region while the region is far wider than
    /// one of their signals: a crowd of them side by side, as on the FT8 and FT4 frequencies. The
    /// features of a crowd match no single signal's signature (they read as one wide multi-tone
    /// signal), so these are tried on their channel whatever the ranking says.
    /// </summary>
    internal IReadOnlyList<(IDecoderMode Mode, double PublishedHz, double SignalWidthHz)> SubBands(double lowHz, double highHz, IReadOnlyList<KnownFrequency> known)
    {
        var width = highHz - lowHz;
        var found = new List<(IDecoderMode, double, double)>();
        foreach (var k in known)
        {
            if (!_modes.TryGetValue(k.ModeId, out var mode) || found.Any(f => f.Item1 == mode))
            {
                continue;
            }

            var widest = WidestSignal(mode);
            var shared = Math.Min(highHz, mode.Channel.HighHz(k.FrequencyHz)) - Math.Max(lowHz, mode.Channel.LowHz(k.FrequencyHz));
            if (widest > 0 && width >= CrowdWidths * widest && shared >= 0.5 * width)
            {
                found.Add((mode, k.FrequencyHz, widest));
            }
        }

        return found;
    }

    /// <summary>
    /// How long a capture of the band must be for a trial decode of each mode published in it
    /// to be sure, s: FT8 26, FT4 12 (<see cref="IDecoderMode.ProbeSeconds"/>); 0 when no such
    /// mode has a frequency there.
    /// </summary>
    public double CaptureSecondsFor(double lowHz, double highHz) =>
        _frequencies.Between(lowHz - 5000, highHz + 5000)
            .Where(k => _modes.TryGetValue(k.ModeId, out var m) && m.ProbeSeconds > 0
                && m.Channel.HighHz(k.FrequencyHz) > lowHz && m.Channel.LowHz(k.FrequencyHz) < highHz)
            .Select(k => _modes[k.ModeId].ProbeSeconds)
            .DefaultIfEmpty(0)
            .Max();

    /// <summary>The widest any signature of the mode says one of its signals is, Hz (0 if none says).</summary>
    private double WidestSignal(IDecoderMode mode) =>
        _signatures.All.Where(s => string.Equals(s.ModeId, mode.Id, StringComparison.OrdinalIgnoreCase))
            .Select(s => s.BandwidthHz.Max).DefaultIfEmpty(0).Max();

    private List<Candidate> Probe(SignalCapture capture, SignalFeatures features, IReadOnlyList<KnownFrequency> known,
        List<Candidate> candidates, IReadOnlyList<(IDecoderMode Mode, double PublishedHz, double SignalWidthHz)> subBands,
        double lowHz, double highHz, CancellationToken ct)
    {
        // Only the region's own signals count: the channel decodes the whole sub-band.
        var results = new Dictionary<string, ProbeResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var (mode, publishedHz, signalWidth) in subBands)
        {
            results[mode.Id] = DecodeProbe.Run(mode, capture, publishedHz, ct, (lowHz, highHz, signalWidth));
        }

        foreach (var c in candidates)
        {
            if (results.Count - subBands.Count >= MaxProbes || c.Match < ProbeMatch)
            {
                break;
            }

            if (c.Signature.ModeId is not { } modeId || results.ContainsKey(modeId) || !_modes.TryGetValue(modeId, out var mode))
            {
                continue;
            }

            // A channel many signals wide (FT8's 3 kHz) decodes the neighbours too: only the region's own count.
            var widest = WidestSignal(mode);
            var within = widest > 0 && 2 * mode.Channel.PassbandHalfWidthHz >= CrowdWidths * widest
                ? (lowHz, highHz, widest)
                : ((double, double, double)?)null;
            results[modeId] = DecodeProbe.Run(mode, capture, PublishedFor(mode, features, known), ct, within);
        }

        if (results.Count == 0)
        {
            return candidates;
        }

        // A decode proves the signal only if the signal is no wider than that mode's: the Carrier
        // detector reads the steady white tone inside a WEFAX signal 1.3 kHz wide, and that says
        // the signal holds a carrier, not that it is one. Such a decode counts as a lock. (A crowd
        // on its own sub-band is wide by nature and keeps its decode.)
        foreach (var (id, r) in results.Where(r => r.Value.Confirmed).ToList())
        {
            var widest = _modes.TryGetValue(id, out var m) ? WidestSignal(m) : 0;
            if (widest > 0 && features.BandwidthHz > Math.Max(3 * widest, widest + 200)
                && !subBands.Any(s => string.Equals(s.Mode.Id, id, StringComparison.OrdinalIgnoreCase)))
            {
                results[id] = r with { Messages = 0, Synced = true };
            }
        }

        // A decode is near-proof; a lock is good evidence. One signature per mode gets the credit:
        // the one agreeing with the speed and shift the decoder reports, else the best match.
        var creditedFor = results.ToDictionary(r => r.Key, r => Credited(candidates, r.Key, r.Value), StringComparer.OrdinalIgnoreCase);
        HandOver(candidates, results, creditedFor);
        var updated = candidates.Select(c =>
        {
            if (c.Signature.ModeId is not { } id || !results.TryGetValue(id, out var r))
            {
                return (Candidate: c, Weight: c.Confidence);
            }

            var first = creditedFor[id] == c.Signature.Id;
            var weight = r.Confirmed && first ? 1000 * Math.Max(c.Confidence, 0.01)
                : r.Synced && first ? 1.5 * Math.Max(c.Confidence, 0.01)
                : r.Error is null ? c.Confidence * 0.5 : c.Confidence;
            return (Candidate: c with { Probe = r }, Weight: weight);
        }).ToList();

        // A crowd on a mode's own sub-band whose trial decode could not run or be sure (too short a capture)
        // is still most likely that mode: put it first, unconfirmed.
        for (var i = 0; i < updated.Count; i++)
        {
            var (c, _) = updated[i];
            if (c.Probe is { Error: not null, Confirmed: false } && c.Signature.ModeId is { } id && creditedFor[id] == c.Signature.Id
                && subBands.Any(s => string.Equals(s.Mode.Id, id, StringComparison.OrdinalIgnoreCase)))
            {
                var others = updated.Where((_, j) => j != i).Select(u => u.Weight).DefaultIfEmpty(0).Max();
                updated[i] = (c, Math.Max(1.5 * others, 0.01));
            }
        }

        var total = updated.Sum(u => u.Weight);
        return [.. updated
            .Select(u => u.Candidate with { Confidence = total > 0 ? u.Weight / total : 0 })
            .OrderByDescending(c => c.Probe?.Confirmed == true)
            .ThenByDescending(c => c.Confidence)];
    }

    /// <summary>
    /// One signal, two decoders: NAVTEX is SITOR-B text in a message frame, so the SITOR-B decoder
    /// reads a NAVTEX station mid-message while the NAVTEX decoder, still waiting for ZCZC, has
    /// only locked on. When a decode comes from one mode and another mode locks on to a signature
    /// with the same modulation, symbol rate and shift that fits better (a NAVTEX frequency), the
    /// decode counts for the better-fitting signature and the decoding mode's own is left as a lock.
    /// </summary>
    private static void HandOver(List<Candidate> candidates, Dictionary<string, ProbeResult> results, Dictionary<string, string?> creditedFor)
    {
        foreach (var (id, result) in results.Where(r => r.Value.Confirmed).ToList())
        {
            var decoded = candidates.FirstOrDefault(c => c.Signature.Id == creditedFor[id]);
            if (decoded is null)
            {
                continue;
            }

            var better = candidates
                .Where(c => c.Signature.ModeId is { } other && !string.Equals(other, id, StringComparison.OrdinalIgnoreCase)
                    && results.TryGetValue(other, out var o) && o.Synced && !o.Confirmed
                    && creditedFor[other] == c.Signature.Id && c.Match > decoded.Match && SameSignal(c.Signature, decoded.Signature))
                .MaxBy(c => c.Match);
            if (better?.Signature.ModeId is { } takes)
            {
                results[takes] = result;
                results[id] = result with { Messages = 0 };
            }
        }
    }

    private static bool SameSignal(SignalSignature a, SignalSignature b) =>
        a.Modulation == b.Modulation
        && a.SymbolRates is { Length: > 0 } ra && b.SymbolRates is { Length: > 0 } rb && Math.Abs(ra[0] - rb[0]) < 0.5
        && a.ShiftHz is { Length: > 0 } sa && b.ShiftHz is { Length: > 0 } sb && sa.Any(x => sb.Any(y => Math.Abs(x - y) < 1));

    private static string? Credited(List<Candidate> candidates, string modeId, ProbeResult result)
    {
        var ofMode = candidates.Where(c => string.Equals(c.Signature.ModeId, modeId, StringComparison.OrdinalIgnoreCase)).ToList();
        var speed = Number(result.Fields, "Speed");
        var shift = Number(result.Fields, "Shift");
        if (ofMode.Count <= 1 || (speed is null && shift is null))
        {
            return ofMode.FirstOrDefault()?.Signature.Id;
        }

        double Agreement(SignalSignature s)
        {
            var a = 1.0;
            if (speed is { } b && s.SymbolRates is { Length: > 0 } rates)
            {
                // Its main rate (the first) beats a rate listed for the clock line at twice the speed.
                a *= Math.Abs(rates[0] - b) <= (0.03 * rates[0]) + 0.5 ? 1 : rates.Any(r => Math.Abs(r - b) <= (0.03 * r) + 0.5) ? 0.5 : 0.1;
            }

            if (shift is { } h && s.ShiftHz is { Length: > 0 } shifts)
            {
                a *= shifts.Any(x => Math.Abs(x - h) <= (0.12 * x) + 10) ? 1 : 0.2;
            }

            return a;
        }

        return ofMode.OrderByDescending(c => Agreement(c.Signature) * c.Match).First().Signature.Id;
    }

    /// <summary>The first number in the field of that name ("50 Bd" → 50).</summary>
    private static double? Number(IReadOnlyList<KeyValuePair<string, string>>? fields, string name)
    {
        var text = fields?.FirstOrDefault(f => string.Equals(f.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        var match = text is null ? null : System.Text.RegularExpressions.Regex.Match(text, @"\d+(\.\d+)?");
        return match is { Success: true } && double.TryParse(match.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>The channel to try: a known frequency of the mode near the signal, else the centre less the mode's offset.</summary>
    public static double PublishedFor(IDecoderMode mode, SignalFeatures features, IReadOnlyList<KnownFrequency> known) =>
        known.Where(k => k.ModeId == mode.Id && Math.Abs(k.CentreHz - features.CentreHz) <= Math.Max(250, (k.BandwidthHz / 2) + 150))
            .OrderBy(k => Math.Abs(k.CentreHz - features.CentreHz))
            .Select(k => (double?)k.FrequencyHz)
            .FirstOrDefault()
        ?? Math.Round((features.CentreHz - mode.Channel.SignalOffsetHz) / 10) * 10;
}
