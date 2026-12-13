namespace Jellyfin.Plugin.DualSub;

// The activity grid uses 100 ms bins. Transform always maps subtitle time to film time.
public record SpeechWindow(double Start, double[] Speech)
{
    public double Center => Start + Speech.Length * .05;
    public double Mean { get; } = Speech.Average();
    public double Variance { get; } = Speech.Sum(x => x * x) - Math.Pow(Speech.Sum(), 2) / Speech.Length;
    public bool Useful => Speech.Length >= 35 && Variance > Speech.Length * .035 &&
        Enumerable.Range(1, Speech.Length - 1).Count(i => (Speech[i] >= .5) != (Speech[i - 1] >= .5)) >= 4;
}
public record Check(double Time, double Score, double Residual, bool Good);
internal record TimingEvidence(int Matches, int Samples, bool Reliable, double Score);
public record Alignment(double Rate, double Offset, bool Reliable, IReadOnlyList<Check> Checks, string? Reason = null,
    bool MatchedEmbedded = false, SubtitleTimeMap? TimeMap = null, Language? TimingReference = null)
{
    public double At(double subtitleTime) => (TimeMap?.At(subtitleTime) ?? Rate * subtitleTime) + Offset;
}

public sealed class SubtitleTimeMap
{
    private readonly double[] source;
    private readonly double[] target;

    internal SubtitleTimeMap(IReadOnlyList<(double Source, double Target)> points)
    {
        source = points.Select(p => p.Source).ToArray();
        target = points.Select(p => p.Target).ToArray();
    }

    internal double At(double time)
    {
        int index = Array.BinarySearch(source, time);
        if (index >= 0) return target[index];
        int end = ~index;
        if (end == 0) return time + target[0] - source[0];
        if (end == source.Length) return time + target[^1] - source[^1];
        int start = end - 1;
        return target[start] + (time - source[start]) * (target[end] - target[start]) / (source[end] - source[start]);
    }
}

public static class Synchronizer
{
    // Include the common film/video rate conversions and small clock errors.
    private static readonly double[] Rates = [1, 1000d/1001, 1001d/1000, 24d/25, 25d/24, 24000d/25025, 25025d/24000, .995, 1.005];

    internal static (double Start, double Length)[] SampleRanges(double duration)
    {
        double length = Math.Min(64, duration / 11);
        return Enumerable.Range(0, 9).Select(i =>
        {
            double center = duration * (.075 + i * .105);
            return (Math.Round(Math.Clamp(center - length / 2, 0, duration - length) * 10) / 10, length);
        }).ToArray();
    }

    internal static Alignment? FitEmbedded(SubtitleTrack track, SubtitleTrack reference, double duration, CancellationToken token)
    {
        if (reference.EmbeddedIndex is not { } index || track.EmbeddedIndex == index) return null;
        var fit = FitReference(track, reference, duration, token);
        return fit == null ? null : fit with { MatchedEmbedded = true };
    }

    internal static Alignment? MatchTimeline(SubtitleTrack track, SubtitleTrack reference, Alignment referenceFit,
        double duration, CancellationToken token, bool allowRetiming)
    {
        if (FitReference(track, reference, duration, token, allowRetiming: false) != null)
            return referenceFit with { TimingReference = reference.Language, Reliable = true, Reason = null };
        if (!allowRetiming) return null;

        var fit = FitReference(track, Project(reference, referenceFit), duration, token);
        return fit == null ? null : fit with { TimingReference = reference.Language };
    }

    private static SubtitleTrack Project(SubtitleTrack track, Alignment fit) => track with {
        Cues = track.Cues.Select(cue => cue with { Start = fit.At(cue.Start), End = fit.At(cue.End) }).ToArray()
    };

    internal static TimingEvidence CheckTimeline(SubtitleTrack track, Alignment fit,
        IReadOnlyList<SpeechWindow> samples, double duration, CancellationToken token)
    {
        var source = Activity(Project(track, fit), duration);
        var windows = samples.Where(window => window.Useful).ToArray();
        if (windows.Length < 3) return new(0, windows.Length, false, 0);

        var checks = CheckWindows(windows, source, 1, 0, PeakRadius(duration), token);
        double score = checks.Average(check => check.Score);
        int matches = checks.Count(check => check.Good);
        bool reliable = score >= .30 && matches >= Math.Ceiling(.75 * checks.Length) && MissingSections(checks, duration).Length == 0;
        return new(matches, windows.Length, reliable, score);
    }

    private static Alignment? FitReference(SubtitleTrack track, SubtitleTrack reference, double duration, CancellationToken token,
        bool allowRetiming = true)
    {
        if (track.Cues.Count < 30 || reference.Cues.Count < 30 || duration < 90) return null;

        var target = Activity(reference, duration);
        var source = Activity(track, duration);
        SpeechWindow Window(int start, int end) =>
            new(start / 10d, target.AsSpan(start, end - start).ToArray().Select(value => (double)value).ToArray());
        var samples = SampleRanges(duration).Select(range =>
        {
            int start = (int)Math.Round(range.Start * 10);
            return Window(start, Math.Min(target.Length, start + (int)Math.Round(range.Length * 10)));
        }).Where(window => window.Useful).ToArray();
        int Third(double time) => Math.Min(2, (int)(3 * time / duration));
        if (Enumerable.Range(0, 3).Any(third => samples.Count(window => Third(window.Center) == third) < 2)) return null;
        int bins = Math.Min(target.Length, (int)(duration * 10));
        var thirds = Enumerable.Range(0, 3).Select(i => Window(bins * i / 3, bins * (i + 1) / 3)).ToArray();

        Alignment? Confirm(double rate, double offset)
        {
            token.ThrowIfCancellationRequested();
            var checks = samples.Select(window =>
            {
                double score = Correlation(window, source, rate, offset);
                return new Check(window.Center, score, 0, score >= .68);
            }).ToArray();
            // Agreement must hold in both short samples and across all three full sections.
            // A few matching scenes cannot justify applying one offset to a different cut.
            if (checks.Any(check => !check.Good) || checks.Average(check => check.Score) < .82 ||
                thirds.Any(window => Correlation(window, source, rate, offset) < .74)) return null;
            return new(rate, offset, true, checks);
        }

        var unchanged = Confirm(1, 0);
        if (unchanged != null || !allowRetiming) return unchanged;
        var adjusted = Fit(track, samples, duration, token);
        return Confirm(adjusted.Rate, adjusted.Offset) ?? TransferCueTimes(track, reference, duration, token);
    }

    private static Alignment? TransferCueTimes(SubtitleTrack track, SubtitleTrack reference, double duration, CancellationToken token)
    {
        if (track.Cues.Count != reference.Cues.Count) return null;
        var pairs = track.Cues.Zip(reference.Cues).ToArray();
        if (pairs.Any(pair => pair.First.End <= pair.First.Start || pair.Second.End <= pair.Second.Start)) return null;
        var rate = Median(pairs.Select(pair => (pair.Second.End - pair.Second.Start) / (pair.First.End - pair.First.Start)));
        if (rate is < .90 or > 1.10) return null;

        // Before borrowing timestamps, compare the ordered durations and spacing on the whole track.
        // Repeated generic cue lengths and gaps are insufficient evidence that dialogue corresponds.
        for (int third = 0; third < 3; third++)
        {
            token.ThrowIfCancellationRequested();
            var section = pairs.Where(pair => Math.Min(2, (int)(3 * pair.Second.Start / duration)) == third).ToArray();
            if (section.Length < 14) return null;
            var lengths = section.Select(pair => pair.Second.End - pair.Second.Start).ToArray();
            if (lengths.Select(seconds => Math.Round(seconds * 5)).Distinct().Count() < 5) return null;
            int durationMatches = section.Count(pair =>
                Math.Abs(rate * (pair.First.End - pair.First.Start) - (pair.Second.End - pair.Second.Start)) <= .18);
            var gaps = section.Zip(section.Skip(1), (left, right) =>
                (Source: right.First.Start - left.First.End, Target: right.Second.Start - left.Second.End)).ToArray();
            if (gaps.Where(gap => gap.Target > .25).Select(gap => Math.Round(gap.Target * 5)).Distinct().Count() < 4) return null;
            int gapMatches = gaps.Count(gap => Math.Abs(gap.Source * rate - gap.Target) <= .25);
            if (durationMatches < Math.Ceiling(.97 * section.Length) || gapMatches < Math.Ceiling(.92 * gaps.Length)) return null;
        }

        var ordered = pairs.SelectMany(pair => new[] {
            (Source: pair.First.Start, Target: pair.Second.Start),
            (Source: pair.First.End, Target: pair.Second.End)
        }).OrderBy(point => point.Source);
        var points = new List<(double Source, double Target)>(pairs.Length * 2);
        foreach (var point in ordered)
        {
            if (points.Count > 0)
            {
                var previous = points[^1];
                if (point.Source == previous.Source)
                {
                    if (point.Target != previous.Target) return null;
                    continue;
                }
                if (point.Target < previous.Target) return null;
            }
            points.Add(point);
        }
        return new(1, 0, true, [], TimeMap: new(points));
    }

    private static byte[] Activity(SubtitleTrack track, double duration)
    {
        int size = (int)(Math.Min(duration * 1.1 + 130, 24 * 3600) * 10) + 2;
        var signal = new byte[size];
        foreach (var cue in track.Cues)
        {
            if (cue.Text.StartsWith('[') && cue.Text.EndsWith(']')) continue;
            if (cue.End - cue.Start > 18) continue;
            int s = Math.Clamp((int)Math.Round(cue.Start * 10), 0, size);
            int e = Math.Clamp((int)Math.Round(cue.End * 10), s, size);
            Array.Fill(signal, (byte)1, s, e - s);
        }
        return signal;
    }

    internal static Alignment FitAudio(SubtitleTrack track, IReadOnlyList<SpeechWindow> samples, double duration,
        CancellationToken token)
    {
        var original = new Alignment(1, 0, true, []);
        if (CheckTimeline(track, original, samples, duration, token).Reliable) return original;

        var proposed = Fit(track, samples, duration, token);
        // An unverified guess must not become the timing the user sees and may approve.
        return proposed.Reliable ? proposed : original with {
            Reliable = false, Checks = proposed.Checks, Reason = proposed.Reason
        };
    }

    public static Alignment Fit(SubtitleTrack track, IReadOnlyList<SpeechWindow> samples, double duration, CancellationToken token)
    {
        var windows = samples.Where(w => w.Useful).ToArray();
        if (windows.Length < 3)
            return new(1, 0, false, [], "Der var for lidt tydelig tale i lydprøverne til at kontrollere timingen.");
        var signal = Activity(track, duration);

        // Hold out every third sample for an independent post-fit check.
        var training = windows.Where((w,i) => i % 3 != 1).ToArray();
        var best = (rate: 1d, offset: 0d, score: double.NegativeInfinity);
        double limit = Math.Min(90, Math.Max(5, duration / 10));
        foreach (var rate in Rates)
        {
            token.ThrowIfCancellationRequested();
            // Resample each search region once; then a candidate offset is just an array shift.
            var grids = training.Select(w => SearchGrid.For(w, signal, rate, limit)).ToArray();
            for (int shift = -(int)(limit * 10); shift <= limit * 10; shift += 2)
            {
                double score = grids.Average(g => g.Score(shift));
                if (score > best.score + .00001) best = (rate, shift / 10d, score);
            }
        }

        var points = training.Select(w => (w.Center, peak: Peak(w, signal, best.rate, best.offset, 3.6)))
            .Where(p => p.peak.score > .22).ToArray();
        double rateFit = best.rate, offsetFit = best.offset;
        if (points.Length >= 3)
        {
            List<double> slopes = [];
            for (int i = 0; i < points.Length; i++)
                for (int j = i + 1; j < points.Length; j++)
                    if (points[j].Center - points[i].Center > duration * .14)
                        slopes.Add((points[j].peak.offset - points[i].peak.offset) / (points[j].Center - points[i].Center));
            double slope = Math.Clamp(Median(slopes), -.007, .007);
            rateFit = best.rate * (1 + slope);
            offsetFit = Median(points.Select(p => p.peak.offset - slope * (p.Center - best.offset)));
        }
        // Normal reading lead and VAD hangover should not move an already synchronized track.
        if (Math.Abs(rateFit - 1) * duration < .32) rateFit = 1;
        if (Math.Abs(offsetFit) < .25) offsetFit = 0;

        var checks = CheckWindows(windows, signal, rateFit, offsetFit, PeakRadius(duration), token);
        var unconfirmed = MissingSections(checks, duration);
        bool validation = checks.Where((c,i) => i % 3 == 1).All(c => c.Good);
        int confirmed = checks.Count(c => c.Good);
        bool reliable = best.score >= .30 && unconfirmed.Length == 0 && validation &&
            confirmed >= Math.Ceiling(checks.Length * .75) &&
            !checks.Any(c => !c.Good && c.Score < .12 && Math.Abs(c.Residual) > 2);
        string? reason = reliable ? null
            : best.score < .30 ? "Underteksternes tidskoder gav et svagt match med talen."
            : unconfirmed.Length > 0 ? "Timingen kunne ikke bekræftes ved " + string.Join(", ", unconfirmed) + "."
            : $"Timingen matchede i {confirmed} af {checks.Length} lydudsnit. Kontrollen kræver et mere ensartet match.";
        return new(rateFit, offsetFit, reliable, checks, reason);
    }

    private static double PeakRadius(double duration) => Math.Clamp(duration / 10, 5, 10);

    private static string[] MissingSections(Check[] checks, double duration)
    {
        string[] sections = ["starten", "midten", "slutningen"];
        return sections.Where((_, third) =>
            !checks.Any(c => c.Good && Math.Min(2, (int)(3 * c.Time / duration)) == third)).ToArray();
    }

    private static Check[] CheckWindows(SpeechWindow[] windows, byte[] signal, double rate, double offset, double radius,
        CancellationToken token) => windows.Select(window =>
    {
        token.ThrowIfCancellationRequested();
        double exact = Correlation(window, signal, rate, offset);
        var peak = Peak(window, signal, rate, offset, radius);
        double residual = peak.offset - offset;
        bool good = exact >= .24 && peak.score - exact < .10 &&
            (Math.Abs(residual) <= 1.05 || peak.score - exact < .025);
        return new Check(window.Center, exact, residual, good);
    }).ToArray();

    private static double Median(IEnumerable<double> numbers)
    {
        var a = numbers.Order().ToArray();
        return a.Length == 0 ? 0 : (a[(a.Length - 1) / 2] + a[a.Length / 2]) / 2;
    }

    private static (double offset, double score) Peak(SpeechWindow w, byte[] signal, double rate, double center, double radius)
    {
        double best = Correlation(w, signal, rate, center), offset = center;
        for (int step = 1; step <= Math.Round(radius * 10); step++)
            foreach (var sign in Signs)
            {
                double candidate = center + sign * step / 10d;
                double score = Correlation(w, signal, rate, candidate);
                if (score > best + .001) { best = score; offset = candidate; }
            }
        return (offset, best);
    }
    private static readonly int[] Signs = [-1, 1];

    private static double Correlation(SpeechWindow w, byte[] source, double rate, double offset)
    {
        int count = 0; double cross = 0;
        for (int i = 0; i < w.Speech.Length; i++)
        {
            int k = (int)Math.Floor((w.Start * 10 + i + .5 - offset * 10) / rate);
            if ((uint)k < source.Length && source[k] != 0) { count++; cross += w.Speech[i]; }
        }
        return Normalized(w, cross, count);
    }

    private static double Normalized(SpeechWindow w, double cross, int count)
    {
        double variance = count * (1 - (double)count / w.Speech.Length);
        return variance < 1 || w.Variance < 1 ? 0 : (cross - count * w.Mean) / Math.Sqrt(variance * w.Variance);
    }

    private sealed record SearchGrid(SpeechWindow Window, byte[] Data, int Margin)
    {
        public static SearchGrid For(SpeechWindow w, byte[] src, double rate, double limit)
        {
            int margin = (int)Math.Ceiling(limit * 10) + 1;
            byte[] data = new byte[w.Speech.Length + margin * 2];
            for (int i = 0; i < data.Length; i++)
            {
                int k = (int)Math.Floor((w.Start * 10 + i - margin + .5) / rate);
                if ((uint)k < src.Length) data[i] = src[k];
            }
            return new(w, data, margin);
        }
        public double Score(int shift)
        {
            int start = Margin - shift, count = 0; double cross = 0;
            for (int i = 0; i < Window.Speech.Length; i++)
            {
                int active = Data[start + i];
                count += active;
                cross += active * Window.Speech[i];
            }
            return Normalized(Window, cross, count);
        }
    }
}
