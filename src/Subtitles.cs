using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace Jellyfin.Plugin.DualSub;

public record Language(string Code, string Name, string Style, string[] Aliases)
{
    public static readonly Language Danish = new("da", "Dansk", "Dansk", ["da", "dan", "dansk", "danish"]);
    public static readonly Language Vietnamese = new("vi", "Vietnamesisk", "Vietnamese", ["vi", "vie", "vietnamese", "vietnamesisk"]);
    public static readonly Language English = new("en", "Engelsk", "English", ["en", "eng", "english", "engelsk"]);
    public static readonly Language[] Both = [Danish, Vietnamese];
    private static readonly Language Chinese = new("zh", "Kinesisk", "", ["zh", "chi", "zho", "cmn", "chinese", "kinesisk"]);
    private static readonly Language Simplified = new("zh-Hans", "Forenklet kinesisk", "", ["zh-Hans", "zh-CN", "zh-SG", "chs"]);
    private static readonly Language Traditional = new("zh-Hant", "Traditionelt kinesisk", "", ["zh-Hant", "zh-TW", "zh-HK", "zh-MO", "cht"]);
    private static readonly Dictionary<string, Language> Tags = BuildTags();

    public string PrimaryCode => Code.Split('-', 2)[0];

    internal static Language? FromTag(string? value, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string tag = value.Trim().Replace('_', '-');
        var parts = tag.Split('-', 3);
        if (!Tags.TryGetValue(tag, out var language))
        {
            var variant = parts.Length >= 2 ? parts[0] + "-" + parts[1] : "";
            if (!Tags.TryGetValue(variant, out language) && !Tags.TryGetValue(parts[0], out language)) return null;
        }
        if (language == Chinese)
        {
            if (Regex.IsMatch(title ?? "", "simplified|hans|简体|简中", RegexOptions.IgnoreCase)) return Simplified;
            if (Regex.IsMatch(title ?? "", "traditional|hant|繁體|繁中", RegexOptions.IgnoreCase)) return Traditional;
        }
        return language;
    }

    private static Dictionary<string, Language> BuildTags()
    {
        var tags = new Dictionary<string, Language>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
        {
            var tag = culture.Name;
            if (tag.Length is < 2 or > 3 || tag is "und" or "mul" or "zxx" or "mis") continue;
            var language = new Language(tag, culture.EnglishName, "", []);
            tags.TryAdd(tag, language);
            tags.TryAdd(culture.ThreeLetterISOLanguageName, language);
        }
        foreach (var language in new[] { Danish, Vietnamese, English, Chinese, Simplified, Traditional })
            foreach (var alias in language.Aliases) tags[alias] = language;
        foreach (var (canonical, label, aliases) in new (string, string, string[])[] {
            ("fr", "Fransk", ["fre", "french"]), ("de", "Tysk", ["ger", "german"]),
            ("es", "Spansk", ["spanish"]), ("ja", "Japansk", ["japanese"]),
            ("ko", "Koreansk", ["korean"]), ("pt", "Portugisisk", ["portuguese"]),
            ("ar", "Arabisk", ["arabic"]), ("nl", "Nederlandsk", ["dut", "dutch"]),
            ("sv", "Svensk", ["swedish"]), ("no", "Norsk", ["norwegian"]),
            ("ru", "Russisk", ["russian"]), ("it", "Italiensk", ["italian"])
        })
        {
            if (!tags.TryGetValue(canonical, out var language)) continue;
            var localized = language with { Name = label };
            foreach (string key in tags.Where(pair => pair.Value.Code == canonical).Select(pair => pair.Key).ToArray())
                tags[key] = localized;
            foreach (string alias in aliases) tags[alias] = localized;
        }
        return tags;
    }
}

public record Cue(double Start, double End, string Text);
public record Placement(int Dx = 960, int Dy = 52, int Vx = 960, int Vy = 1028)
{
    public void Validate()
    {
        if (Dx is < 96 or > 1824 || Vx is < 96 or > 1824 || Dy is < 24 or > 1056 || Vy is < 24 or > 1056)
            throw new UserMessage("Placér begge undertekster inden for billedets kanter.");
    }
    public string Position(string style)
    {
        bool vietnamese = style == Language.Vietnamese.Style;
        int x = vietnamese ? Vx : Dx, y = vietnamese ? Vy : Dy;
        if (x == 960 && y == (vietnamese ? 1028 : 52)) return "";
        return "{\\an" + (y <= 540 ? 8 : 2) + "\\pos(" + x + "," + y + ")}";
    }
}
public record SubtitleTrack(Language Language, IReadOnlyList<Cue> Cues, string Source, int? EmbeddedIndex = null);
public record Appearance(string Background = "outline", string Danish = "white", string Vietnamese = "white")
{
    public string Apply(string header)
    {
        string Color(string value) => value switch { "white" => "&H00FFFFFF", "yellow" => "&H009BEAFF",
            "ice" => "&H00FFEAC1", _ => throw new UserMessage("Ugyldig tekstfarve.") };
        string treatment = Background switch {
            "outline" => "1,2.2,0.5", "shadow" => "1,0.6,3", "glass" or "black" => "3,4,0",
            _ => throw new UserMessage("Ugyldigt tekstudseende.") };
        return header.Replace("Dansk,Arial,60,&H00FFFFFF", "Dansk,Arial,60," + Color(Danish))
            .Replace("English,Arial,60,&H00FFFFFF", "English,Arial,60," + Color(Danish))
            .Replace("Vietnamese,Arial,60,&H00FFFFFF", "Vietnamese,Arial,60," + Color(Vietnamese))
            .Replace(",1,2.2,0.5,", "," + treatment + ",")
            .Replace("&H00000000,&H80000000", Background switch {
                "glass" => "&H70000000,&H70000000", "black" => "&H00000000,&H00000000",
                "shadow" => "&H50000000,&H20000000", _ => "&H00000000,&H80000000" });
    }
}
public sealed class UserMessage(string message, Exception? detail=null) : Exception(message,detail);
public enum SubtitleMode { Dual, Danish, EnglishVietnamese, English }

internal static class SubtitleModes
{
    public static bool IncludesVietnamese(this SubtitleMode mode) => mode is SubtitleMode.Dual or SubtitleMode.EnglishVietnamese;

    public static Language[] Languages(this SubtitleMode mode) => mode switch {
        SubtitleMode.Dual => Language.Both,
        SubtitleMode.Danish => [Language.Danish],
        SubtitleMode.EnglishVietnamese => [Language.English, Language.Vietnamese],
        SubtitleMode.English => [Language.English],
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}

public record SubtitleLayout(int Size = 60, Placement? Placement = null, Appearance? Appearance = null)
{
    public SubtitleLayout Validated(SubtitleMode mode = SubtitleMode.Dual)
    {
        if (Size is < 28 or > 96) throw new UserMessage("Vælg en størrelse fra 28 til 96.");
        var placement = mode.IncludesVietnamese() ? Placement ?? new() : new Placement(Dy: 1028);
        placement.Validate();
        var appearance = Appearance ?? new();
        appearance.Apply("");
        return new(Size, placement, appearance);
    }
}

internal readonly record struct PreviewScene(double Start, double FrameTime);

public static partial class Subtitles
{
    public const string Title = "Dansk og vietnamesisk";
    public const string SyncedTitle = Title + " (synkroniseret)";
    public const string DanishTitle = "Dansk (DualSub)";
    public const string EnglishVietnameseTitle = "Engelsk og vietnamesisk";
    internal const int PreviewClipSeconds = 30;
    private const string Signature = "; DualSub SHA256 ";
    private const string LayoutTag = "; DualSub layout ";
    private const string TranslationTag = "; DualSub translation seconds ";
    private const string ProofreadingTag = "; DualSub unreviewed cues ";
    private const string ApiSpendTag = "; DualSub API usage ";
    private const string ModelsTag = "; DualSub translation models ";
    private const int FileLimit = 16 * 1024 * 1024;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    [GeneratedRegex(@"(?m)^\s*(?:(\d+):)?(\d{1,2}):(\d{2})[,.](\d{1,3})\s*-->\s*(?:(\d+):)?(\d{1,2}):(\d{2})[,.](\d{1,3})[^\n]*\n")]
    private static partial Regex Timings();
    [GeneratedRegex(@"</?(?:i|b|u|font|span|ruby|rt|c)(?:[ .][^>]*)?>", RegexOptions.IgnoreCase)]
    private static partial Regex Tags();
    [GeneratedRegex(@"\{\\[^}]*\}")]
    private static partial Regex Overrides();
    [GeneratedRegex(@"^(?:(?:danske tekster|undertekster|phụ đề)\s*:|(?:tekstet af|oversat af|(?:under)?tekster? (?:af|fra)|translated by|subtitles? (?:by|provided by)|sync(?:ed|hronized)? (?:and corrected )?by|phụ đề (?:bởi|thực hiện))\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SubtitleCredit();
    [GeneratedRegex(@"\[[^\]\r\n]*\]|\([^()\r\n]*\)")]
    private static partial Regex SoundDescription();

    internal static bool HasDialogue(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(line => SoundDescription().Replace(line, "").TrimStart().TrimStart('-', '–', '—').TrimStart())
        .Any(line => line.Any(char.IsLetterOrDigit) &&
            line.IndexOfAny(['♪', '♫', '♬', '♩']) < 0 &&
            !SubtitleCredit().IsMatch(line));

    internal static PreviewScene[][] PreviewChoices(IEnumerable<(SubtitleTrack Track, Alignment Fit)> tracks, double duration)
    {
        double latestStart = Math.Max(0, duration - PreviewClipSeconds);
        double Bound(double start) => Math.Round(Math.Clamp(start, 0, latestStart), 2);

        var subtitles = tracks.SelectMany(pair => pair.Track.Cues.Select(cue =>
                (Start: Math.Max(0, pair.Fit.At(cue.Start)), End: Math.Min(duration, pair.Fit.At(cue.End)), cue.Text)))
            .Where(cue => cue.End - cue.Start >= .01).OrderBy(cue => cue.Start).ToArray();
        if (subtitles.Length == 0)
            return Enumerable.Range(0, 3).Select(section =>
            {
                double frame = duration * (section + .5) / 3;
                return new[] { new PreviewScene(Bound(frame - PreviewClipSeconds / 2d), frame) };
            }).ToArray();

        var dialogue = subtitles.Where(cue => HasDialogue(cue.Text)).ToArray();
        var candidates = dialogue.Length > 0 ? dialogue : subtitles;
        IEnumerable<(double Start, double End, string Text)>[] ordered =
            [candidates, candidates.OrderBy(cue => Math.Abs(cue.Start - duration / 2)), candidates.Reverse()];
        return ordered.Select((cues, section) => cues.Select(cue =>
        {
            double start = Bound(section switch {
                0 => cue.Start - 2,
                1 => cue.Start - 7,
                _ => cue.End + 2 - PreviewClipSeconds
            });
            double frame = (Math.Max(start, cue.Start) + Math.Min(start + PreviewClipSeconds, cue.End)) / 2;
            return new PreviewScene(start, frame);
        }).DistinctBy(scene => (int)(scene.FrameTime / 8)).ToArray()).ToArray();
    }

    public static List<Cue> Parse(string text)
    {
        text = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        var matches = Timings().Matches(text);
        List<Cue> cues = [];
        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var first = m.Index + m.Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : text.Length;
            var body = text[first..end].TrimEnd();
            int lastBreak = body.LastIndexOf('\n');
            if (i + 1 < matches.Count && lastBreak >= 0 && int.TryParse(body[(lastBreak + 1)..].Trim(), out _))
                body = body[..lastBreak].TrimEnd();
            body = WebUtility.HtmlDecode(Tags().Replace(Overrides().Replace(body, ""), "")).Trim();
            double start = Seconds(m, 1), stop = Seconds(m, 5);
            if (body.Length > 0 && stop > start)
                cues.Add(new(start, stop, body));
        }
        return cues.OrderBy(x => x.Start).ToList();
    }

    private static double Seconds(Match m, int i)
    {
        int.TryParse(m.Groups[i].Value, out int hours);
        return hours * 3600d + int.Parse(m.Groups[i + 1].Value, Inv) * 60 +
            int.Parse(m.Groups[i + 2].Value, Inv) + int.Parse(m.Groups[i + 3].Value.PadRight(3, '0'), Inv) / 1000d;
    }

    public static string ReadText(string path, Language lang)
    {
        if (new FileInfo(path).Length > FileLimit) throw new UserMessage("Undertekstfilen er for stor til at behandle.");
        var bytes = File.ReadAllBytes(path);
        using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true), true);
        try { return reader.ReadToEnd(); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            int page = lang.Code switch {
                "vi" => 1258, "zh-Hant" => 950, "zh" or "zh-Hans" => 54936, "ja" => 932, "ko" => 949,
                _ => CodePage(lang.PrimaryCode)
            };
            return Encoding.GetEncoding(page).GetString(bytes).Normalize();
        }
    }

    private static int CodePage(string code)
    {
        int page = CultureInfo.GetCultureInfo(code).TextInfo.ANSICodePage;
        return page is 0 or 1 or 2 ? 1252 : page;
    }

    public static string Serialize(IEnumerable<(SubtitleTrack Track, Alignment Fit)> tracks, double duration,
        int fontSize = 60, Placement? placement = null, Appearance? appearance = null, SubtitleMode mode = SubtitleMode.Dual,
        int? translationSeconds = null, int unreviewedCues = 0, ApiSpend? spend = null, string?[]? models = null)
    {
        string header = """
[Script Info]
Title: Dansk og vietnamesisk
ScriptType: v4.00+
WrapStyle: 0
PlayResX: 1920
PlayResY: 1080
ScaledBorderAndShadow: yes
YCbCr Matrix: TV.709

[V4+ Styles]
Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
Style: Dansk,Arial,60,&H00FFFFFF,&H00FFFFFF,&H00000000,&H80000000,0,0,0,0,100,100,0,0,1,2.2,0.5,8,106,106,52,1
Style: Vietnamese,Arial,60,&H00FFFFFF,&H00FFFFFF,&H00000000,&H80000000,0,0,0,0,100,100,0,0,1,2.2,0.5,2,106,106,52,1

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
""";
        var layout = new SubtitleLayout(fontSize, placement, appearance).Validated(mode);
        placement = layout.Placement!;
        appearance = layout.Appearance!;
        var languages = mode.Languages();
        tracks = tracks.Where(pair => languages.Contains(pair.Track.Language));
        if (languages[0] == Language.English)
            header = header.Replace("Style: Dansk,", "Style: English,", StringComparison.Ordinal);
        if (!mode.IncludesVietnamese())
        {
            header = header.Replace(",0.5,8,106,106,52,1", ",0.5,2,106,106,52,1");
        }
        header = header.Replace("Title: " + Title, "Title: " + TitleFor(mode), StringComparison.Ordinal);
        var sb = new StringBuilder(appearance.Apply(header).Replace("\r", "").Replace(",Arial,60,", $",Arial,{fontSize},")).Append('\n');
        var metadata = LayoutTag + JsonSerializer.Serialize(layout) + "\n";
        if (translationSeconds is >= 0) metadata += TranslationTag + translationSeconds.Value.ToString(Inv) + "\n";
        if (unreviewedCues > 0) metadata += ProofreadingTag + unreviewedCues.ToString(Inv) + "\n";
        if (spend != null)
            metadata += ApiSpendTag + FormattableString.Invariant($"{spend.Usd} {spend.Reported} {spend.Unreported}\n");
        if (models is { Length: > 0 }) metadata += ModelsTag + JsonSerializer.Serialize(models) + "\n";
        sb.Insert(sb.ToString().IndexOf('\n') + 1, metadata);
        var events = tracks.SelectMany(pair => pair.Track.Cues.Select(c =>
            (start: Math.Max(0, pair.Fit.At(c.Start)), end: Math.Min(duration, pair.Fit.At(c.End)), c.Text, pair.Track.Language.Style)));
        foreach (var e in events.OrderBy(e => e.start).ThenBy(e => e.Style, StringComparer.Ordinal))
        {
            if (e.end - e.start < 0.01) continue;
            var safe = e.Text.Replace("\\", "\\\u200B").Replace("{", "\\{").Replace("}", "\\}").Replace("\n", @"\N");
            sb.Append("Dialogue: 0,").Append(Time(e.start)).Append(',').Append(Time(e.end)).Append(',')
                .Append(e.Style).Append(",,0,0,0,,").Append(placement.Position(e.Style)).Append(safe).Append('\n');
        }
        var body = sb.ToString();
        return body.Insert(body.IndexOf('\n') + 1, Signature + Digest(body) + "\n");
    }

    private static string Time(double seconds)
    {
        long cs = (long)Math.Round(seconds * 100, MidpointRounding.AwayFromZero);
        return string.Create(Inv, $"{cs / 360000}:{cs / 6000 % 60:00}:{cs / 100 % 60:00}.{cs % 100:00}");
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string? ReadOwnFile(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length > FileLimit ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
        var text = File.ReadAllText(path);
        var first = text.IndexOf('\n') + 1;
        if (first == 0 || !text.AsSpan(first).StartsWith(Signature)) return null;
        var end = text.IndexOf('\n', first);
        return end >= first + Signature.Length &&
            text[(first + Signature.Length)..end] == Digest(text.Remove(first, end + 1 - first)) ? text : null;
    }

    private static string OutputPath(string movie, SubtitleMode mode)
    {
        string stem = Path.Join(Path.GetDirectoryName(movie), Path.GetFileNameWithoutExtension(movie));
        return stem + OutputSuffix(mode);
    }

    internal static string TitleFor(SubtitleMode mode) => mode switch {
        SubtitleMode.Dual => Title,
        SubtitleMode.Danish => DanishTitle,
        SubtitleMode.EnglishVietnamese => EnglishVietnameseTitle,
        SubtitleMode.English => Language.English.Name,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private static string OutputSuffix(SubtitleMode mode) =>
        (mode == SubtitleMode.Danish ? ".dan." : ".mul.") + TitleFor(mode) + ".ass";

    private static string AlternateOutput(string path) => path[..^4] + " (synkroniseret).ass";
    internal static bool IsDanishOutput(string file) =>
        file.EndsWith(OutputSuffix(SubtitleMode.Danish), StringComparison.OrdinalIgnoreCase) ||
        file.EndsWith(AlternateOutput(OutputSuffix(SubtitleMode.Danish)), StringComparison.OrdinalIgnoreCase);

    public static bool HasSavedTrack(string video, SubtitleMode mode = SubtitleMode.Dual)
    {
        if (mode == SubtitleMode.English) return false;
        var path = OutputPath(video, mode);
        return File.Exists(path) || File.Exists(AlternateOutput(path));
    }

    public static string PublishedTitle(string path, SubtitleMode mode = SubtitleMode.Dual)
    {
        string title = TitleFor(mode);
        return path.EndsWith(AlternateOutput(OutputSuffix(mode)), StringComparison.OrdinalIgnoreCase)
            ? title + " (synkroniseret)" : title;
    }

    public static SubtitleLayout? ReadLayout(string movie, SubtitleMode mode = SubtitleMode.Dual)
    {
        string path = OutputPath(movie, mode);
        var text = ReadOwnFile(path) ?? ReadOwnFile(AlternateOutput(path));
        if (text == null) return null;
        int start = text.IndexOf('\n', text.IndexOf('\n') + 1) + 1;
        if (!text.AsSpan(start).StartsWith(LayoutTag, StringComparison.Ordinal)) return null;
        int end = text.IndexOf('\n', start);
        if (end < 0) return null;
        try
        {
            return JsonSerializer.Deserialize<SubtitleLayout>(text[(start + LayoutTag.Length)..end])?.Validated(mode);
        }
        catch (Exception ex) when (ex is JsonException or UserMessage) { return null; }
    }

    public static (int? Seconds, int UnreviewedCues, ApiSpend? Spend, string?[]? Models) ReadTranslationInfo(string video, SubtitleMode mode)
    {
        string output = OutputPath(video, mode);
        return TranslationInfoFrom(output) ?? TranslationInfoFrom(AlternateOutput(output)) ?? default;
    }

    private static (int? Seconds, int UnreviewedCues, ApiSpend? Spend, string?[]? Models)? TranslationInfoFrom(string output)
    {
        static int? ReadNumber(string line, string tag) =>
            line.StartsWith(tag, StringComparison.Ordinal) &&
                int.TryParse(line.AsSpan(tag.Length), NumberStyles.None, Inv, out int value) ? value : null;

        if (!File.Exists(output)) return null;
        try
        {
            using var file = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > FileLimit) return null;
            using var reader = new StreamReader(file);
            if (reader.ReadLine() != "[Script Info]" ||
                reader.ReadLine()?.StartsWith(Signature, StringComparison.Ordinal) != true) return null;
            string line = reader.ReadLine() ?? "";
            if (line.StartsWith(LayoutTag, StringComparison.Ordinal)) line = reader.ReadLine() ?? "";
            int? seconds = ReadNumber(line, TranslationTag);
            if (seconds.HasValue) line = reader.ReadLine() ?? "";
            int? unreviewed = ReadNumber(line, ProofreadingTag);
            if (unreviewed.HasValue) line = reader.ReadLine() ?? "";
            ApiSpend? spend = null;
            if (line.StartsWith(ApiSpendTag, StringComparison.Ordinal))
            {
                spend = ParseApiSpend(line[ApiSpendTag.Length..]);
                line = reader.ReadLine() ?? "";
            }
            var models = ParseModels(line);
            if (models == null && (seconds.HasValue || unreviewed > 0 || spend != null)) models = [null];
            return models == null ? null : (seconds, unreviewed ?? 0, spend, models);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string?[]? ParseModels(string line)
    {
        if (!line.StartsWith(ModelsTag, StringComparison.Ordinal)) return null;
        try { return JsonSerializer.Deserialize<string?[]>(line.AsSpan(ModelsTag.Length)) is { Length: > 0 } models ? models : null; }
        catch (JsonException) { return null; }
    }

    private static ApiSpend? ParseApiSpend(string line)
    {
        string[] fields = line.Split(' ');
        return fields.Length == 3 && decimal.TryParse(fields[0], NumberStyles.AllowDecimalPoint, Inv, out decimal usd) &&
            int.TryParse(fields[1], NumberStyles.None, Inv, out int reported) &&
            int.TryParse(fields[2], NumberStyles.None, Inv, out int unreported) && (reported > 0 || unreported > 0)
            ? new(usd, reported, unreported) : null;
    }

    public static string Save(string movie, string content, SubtitleMode mode = SubtitleMode.Dual, bool keepPrevious = false)
    {
        string target = OutputPath(movie, mode);
        string? owned = ReadOwnFile(target);
        if (owned == null)
        {
            string alternate = AlternateOutput(target);
            owned = ReadOwnFile(alternate);
            if (File.Exists(target) || owned != null) target = alternate;
        }
        if (File.Exists(target) && owned == null)
            throw new UserMessage("Der ligger allerede en redigeret undertekst på denne placering. Begge eksisterende filer er bevaret.");
        if (owned == content) return target;
        string pending = Path.Combine(Path.GetDirectoryName(movie)!, ".dualsub-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(pending, content, new UTF8Encoding(false));
            if (owned != null && ReadOwnFile(target) != owned) throw new UserMessage("Underteksten blev ændret under synkroniseringen. Prøv igen.");
            if (owned != null && keepPrevious)
                File.Replace(pending, target, target + ".previous");
            else
                File.Move(pending, target, owned != null);
            return target;
        }
        finally { File.Delete(pending); }
    }
}
