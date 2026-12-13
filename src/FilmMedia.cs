using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Model.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using WebRtcVad.NET;

namespace Jellyfin.Plugin.DualSub;

public sealed record EpisodeInfo(string? SeriesPath, string? Tvdb, int? Season, int? Number);

public sealed record Film(Guid Id, string Name, string File, double Duration, string? Imdb,
    IReadOnlyList<MediaStream> Streams, EpisodeInfo? Episode = null, string? OriginalLanguage = null)
{
    internal static Film FromVideo(Video video)
    {
        video.ProviderIds.TryGetValue("Imdb", out var imdb);
        EpisodeInfo? episode = null;
        if (video is Episode e)
        {
            var series = e.Series;
            string? tvdb = null;
            if (series != null) series.ProviderIds.TryGetValue("Tvdb", out tvdb);
            episode = new(series?.Path, tvdb, e.ParentIndexNumber, e.IndexNumber);
        }
        return new(video.Id, video.Name, video.Path, TimeSpan.FromTicks(video.RunTimeTicks ?? 0).TotalSeconds,
            imdb, [], episode, video.GetInheritedOriginalLanguage());
    }

    internal MediaStream? Audio => Streams.Where(s => s.Type == MediaStreamType.Audio)
        .OrderBy(s => (s.Title ?? "").Contains("comment", StringComparison.OrdinalIgnoreCase))
        .ThenByDescending(s => s.IsDefault).FirstOrDefault();
    public int AudioIndex => Audio?.Index ?? throw new UserMessage("Videoen har intet registreret lydspor.");
}

public sealed class FilmMedia(string ffmpeg)
{
    private static readonly HashSet<string> TextFiles = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".ass", ".ssa", ".vtt", ".ttml" };
    private static readonly HashSet<string> TextCodecs = new(StringComparer.OrdinalIgnoreCase) { "subrip", "srt", "ass", "ssa", "webvtt", "mov_text", "text", "ttml" };
    private static string Number(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);
    private static bool IsPartial(string? name) => Regex.IsMatch(name ?? "", @"(?:^|[ ._-])(forced|foreign|signs|songs)(?:$|[ ._-])", RegexOptions.IgnoreCase);

    // Jellyfin presentation indices may include external tracks ahead of the container streams.
    // FFmpeg -map must use the physical index reported for this exact file.
    public async Task<Film> Inspect(Film film, string probe, CancellationToken ct)
    {
        var bytes = await Run(["-show_entries","stream=index,codec_type,codec_name,color_transfer:stream_tags=language,title:stream_disposition=default,forced",
            "-of","json",film.File], 1_000_000,ct,program:probe);
        using var doc = JsonDocument.Parse(bytes);
        var streams = film.Streams.Where(s=>s.IsExternal).ToList();
        foreach(var row in doc.RootElement.GetProperty("streams").EnumerateArray())
        {
            static string? Value(JsonElement e,string key) => e.ValueKind==JsonValueKind.Object && e.TryGetProperty(key,out var v) ? v.GetString() : null;
            row.TryGetProperty("tags",out var tags);row.TryGetProperty("disposition",out var flags);
            bool Flag(string key) => flags.ValueKind==JsonValueKind.Object && flags.TryGetProperty(key,out var prop) && prop.GetInt32()==1;
            if(!Enum.TryParse<MediaStreamType>(Value(row,"codec_type"),true,out var type)) continue;
            streams.Add(new MediaStream{Index=row.GetProperty("index").GetInt32(),Type=type,Codec=Value(row,"codec_name"),
                ColorTransfer=Value(row,"color_transfer"),Language=Value(tags,"language"),Title=Value(tags,"title"),
                IsDefault=Flag("default"),IsForced=Flag("forced")});
        }
        return film with {Streams=streams};
    }

    public async Task<SubtitleTrack?> Find(Film film, Language lang, CancellationToken token)
    {
        await foreach (var track in Tracks(film, lang, token)) return track;
        return null;
    }

    public async IAsyncEnumerable<SubtitleTrack> Tracks(Film film, Language lang, [EnumeratorCancellation] CancellationToken token)
    {
        var indexed = IndexedText(film).Where(x => x.Language.Code == lang.Code).Select(x => x.Stream)
            .OrderByDescending(s => s.IsDefault).ToArray();
        var files = Sidecars(film).Where(x => x.Language.Code == lang.Code).Select(x => x.Path)
            .OrderBy(p => p.Length).ThenBy(p => p, StringComparer.Ordinal);
        var external = indexed.Where(s => s.IsExternal && !string.IsNullOrEmpty(s.Path)).Select(s => s.Path);
        foreach (var stream in indexed.Where(s => !s.IsExternal))
        {
            var cues = await Extract(film.File, $"0:{stream.Index}", token);
            if (cues.Count > 0) yield return new(lang, cues, "I videofilen", stream.Index);
        }
        foreach (var path in files.Concat(external).Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(path)) continue;
            var cues = Path.GetExtension(path).Equals(".srt", StringComparison.OrdinalIgnoreCase)
                ? Subtitles.Parse(Subtitles.ReadText(path, lang)) : await Extract(path, "0:s:0", token);
            if (cues.Count > 0) yield return new(lang, cues, "Undertekstfil");
        }
    }

    internal async Task<SubtitleTrack?> EmbeddedTimingReference(Film film, CancellationToken token)
    {
        var tracks = IndexedText(film).Where(x => !x.Stream.IsExternal).ToArray();
        string? original = (Language.FromTag(film.OriginalLanguage) ?? Language.FromTag(film.Audio?.Language))?.PrimaryCode;
        var languages = tracks.Select(x => x.Language.PrimaryCode).Distinct().ToArray();
        if (original == null && languages.Length == 1) original = languages[0];
        foreach (var (stream, language) in tracks.Where(x => x.Language.PrimaryCode == original)
                     .OrderByDescending(x => x.Stream.IsDefault))
        {
            try
            {
                var cues = await Extract(film.File, $"0:{stream.Index}", token);
                if (cues.Count >= 30) return new(language, cues, "I videofilen", stream.Index);
            }
            catch (Exception ex) when (ex is UserMessage or IOException || ex is OperationCanceledException && !token.IsCancellationRequested)
            {
                // The additional reference is optional. A read error leaves the original audio result in place.
            }
        }
        return null;
    }

    internal Language[] Sources(Film film)
    {
        var original = Language.FromTag(film.OriginalLanguage) ?? Language.FromTag(film.Audio?.Language);
        return IndexedText(film).Select(x => x.Language).Concat(Sidecars(film).Select(x => x.Language))
            .DistinctBy(l => l.Code)
            .OrderByDescending(l => l == Language.English)
            .ThenByDescending(l => l.PrimaryCode == original?.PrimaryCode)
            .ThenBy(l => Language.Both.Contains(l))
            .ToArray();
    }

    private static IEnumerable<(MediaStream Stream, Language Language)> IndexedText(Film film)
    {
        foreach (var s in film.Streams)
        {
            if (!IsFullSubtitle(s) || !TextCodecs.Contains(s.Codec ?? "")) continue;
            if (s.IsExternal && Subtitles.IsDanishOutput(s.Path!)) continue;
            if (Language.FromTag(s.Language, s.Title) is { } language) yield return (s, language);
        }
    }

    internal static bool IsFullSubtitle(MediaStream stream) =>
        stream.Type == MediaStreamType.Subtitle && !stream.IsForced && !IsPartial(stream.Title) &&
        (!stream.IsExternal || File.Exists(stream.Path) && !IsPartial(Path.GetFileName(stream.Path)));

    private static IEnumerable<(string Path, Language Language)> Sidecars(Film film)
    {
        string folder = Path.GetDirectoryName(film.File)!;
        string stem = Path.GetFileNameWithoutExtension(film.File) + ".";
        foreach (string path in Directory.EnumerateFiles(folder))
        {
            if (!TextFiles.Contains(Path.GetExtension(path)) || Subtitles.IsDanishOutput(path)) continue;
            string name = Path.GetFileNameWithoutExtension(path);
            if (!name.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
            string tail = name[stem.Length..];
            var labels = tail.Split('.');
            if (IsPartial(tail) || labels.Contains("mul", StringComparer.OrdinalIgnoreCase)) continue;
            var language = labels.Select(label => Language.FromTag(label) ??
                label.Split('-', '_', ' ').Select(tag => Language.FromTag(tag)).FirstOrDefault(l => l != null))
                .FirstOrDefault(l => l != null);
            if (language != null) yield return (path, language);
        }
    }

    private async Task<List<Cue>> Extract(string path, string map, CancellationToken ct)
    {
        var bytes = await Run(["-i", path, "-map", map, "-c:s", "srt", "-f", "srt", "pipe:1"], 16_777_216, ct);
        return Subtitles.Parse(Encoding.UTF8.GetString(bytes));
    }

    public async Task<List<SpeechWindow>> Sample(Film film, Action<int,int> progress, CancellationToken ct)
    {
        var windows = new List<SpeechWindow>();
        var ranges = Synchronizer.SampleRanges(film.Duration);
        for (int i = 0; i < ranges.Length; i++)
        {
            progress(i + 1, ranges.Length);
            var (start, length) = ranges[i];
            var window = await ReadSpeech(film, start, length, ct);
            if (window.Speech.Length > 0) windows.Add(window);
        }
        return windows;
    }

    internal async Task<SpeechWindow> ReadSpeech(Film film, double start, double length, CancellationToken ct)
    {
        var pcm = await Run(["-ss", Number(start), "-i", film.File, "-t", Number(length), "-map", $"0:{film.AudioIndex}",
            "-vn", "-sn", "-dn", "-ac", "1", "-ar", "16000", "-f", "s16le", "pipe:1"], 2_500_000, ct);
        using var vad = new WebRtcVad.NET.WebRtcVad { SampleRate = SampleRate.Rate16kHz,
            FrameLength = FrameLength.Length20ms, OperatingMode = OperatingMode.Aggressive };
        double[] voice = new double[pcm.Length / 3200];
        var frame = new byte[640];
        for (int bin = 0; bin < voice.Length; bin++)
            for (int sub = 0; sub < 5; sub++)
            {
                Buffer.BlockCopy(pcm, (bin * 5 + sub) * frame.Length, frame, 0, frame.Length);
                if (vad.HasSpeech(frame)) voice[bin] += .2;
            }
        return new(start, voice);
    }

    public Task<byte[]> Clip(Film film, double start, string ass, CancellationToken ct) =>
        Render(ass, folder => Run(["-ss", Number(start), "-i", film.File, "-t", Number(Subtitles.PreviewClipSeconds), "-map", "0:v:0", "-map", $"0:{film.AudioIndex}", "-sn", "-dn",
            "-vf", PreviewFilter(film,720), "-c:v", "libx264", "-threads", "2", "-preset", "veryfast", "-crf", "25", "-maxrate", "2500k", "-bufsize", "5000k",
            "-c:a", "aac", "-ac", "2", "-b:a", "96k", "-movflags", "frag_keyframe+empty_moov+default_base_moof",
            "-f", "mp4", "pipe:1"], 16_777_216, ct, folder), ct);

    private static string PreviewFilter(Film film, int width)
    {
        var transfer = film.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Video)?.ColorTransfer;
        string tonemap = transfer is "smpte2084" or "arib-std-b67"
            ? "zscale=t=linear:npl=100,format=gbrpf32le,tonemap=mobius,zscale=p=bt709:t=bt709:m=bt709:r=tv," : "";
        return $"setpts=PTS-STARTPTS,scale=w='min({width},iw)':h=-2,setsar=1," + tonemap + "format=yuv420p,ass=sample.ass";
    }
    public Task<byte[]> Still(Film film, double time, string ass, CancellationToken ct) =>
        Render(ass, folder => Run(["-ss", Number(time), "-i", film.File, "-map", "0:v:0", "-frames:v", "1", "-an", "-sn",
            "-vf", PreviewFilter(film,960), "-c:v", "mjpeg", "-q:v", "3", "-f", "image2pipe", "pipe:1"], 5_000_000, ct, folder), ct);

    private static async Task<byte[]> Render(string ass, Func<string,Task<byte[]>> render, CancellationToken ct)
    {
        var folder = Directory.CreateTempSubdirectory("jellyfin-dualsub-");
        string file = Path.Join(folder.FullName, "sample.ass");
        try
        {
            await File.WriteAllTextAsync(file, ass, new UTF8Encoding(false), ct);
            return await render(folder.FullName);
        }
        finally { File.Delete(file); folder.Delete(); }
    }

    private async Task<byte[]> Run(string[] args, int limit, CancellationToken token, string? workingDirectory = null, string? program = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var ct = timeout.Token;
        var info = new ProcessStartInfo(program ?? ffmpeg) { RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true };
        if (workingDirectory != null) info.WorkingDirectory = workingDirectory;
        var prefix = program==null ? new[] { "-hide_banner", "-nostdin", "-loglevel", "error" } : new[] {"-v","error"};
        foreach (string arg in prefix.Concat(args))
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new UserMessage("Jellyfins FFmpeg kunne ikke starte.");
        try
        {
            var errors = process.StandardError.ReadToEndAsync(ct);
            using var data = new MemoryStream();
            byte[] block = new byte[32768]; int read;
            while ((read = await process.StandardOutput.BaseStream.ReadAsync(block, ct)) != 0)
            {
                if (data.Length + read > limit) throw new UserMessage("FFmpeg leverede mere data end forventet.");
                data.Write(block, 0, read);
            }
            await process.WaitForExitAsync(ct);
            string detail = await errors;
            if (process.ExitCode != 0) throw new UserMessage("Jellyfins FFmpeg kunne ikke læse dette spor. Tjek filen og serverens læserettigheder.",
                new InvalidDataException(detail.Length > 1800 ? detail[^1800..] : detail));
            return data.ToArray();
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}

internal sealed class SubtitleTiming(FilmMedia media, Film film)
{
    private IReadOnlyList<SpeechWindow>? samples;
    public SubtitleTrack? Reference { get; private set; }
    private bool checkedReference;

    internal async Task<IReadOnlyList<SpeechWindow>> Samples(Action<int,int> progress, CancellationToken token) =>
        samples ??= await media.Sample(film, progress, token);

    public async Task<Alignment> Fit(SubtitleTrack track, Action<int,int> progress, CancellationToken token)
    {
        var sound = Synchronizer.FitAudio(track, await Samples(progress, token), film.Duration, token);
        if (sound.Reliable) return sound;
        if (!checkedReference)
        {
            Reference = await media.EmbeddedTimingReference(film, token);
            checkedReference = true;
        }
        return Reference == null ? sound : Synchronizer.FitEmbedded(track, Reference, film.Duration, token) ?? sound;
    }

    internal async Task<PreviewScene[]> SelectPreviews(PreviewScene[][] choices, CancellationToken token)
    {
        var windows = new List<SpeechWindow>(samples ?? []);
        var selected = new PreviewScene[choices.Length];
        for (int i = 0; i < choices.Length; i++)
        {
            var scenes = choices[i];
            // Reuse speech measured during sync. Seek only around the most relevant unchecked dialogue.
            foreach (var scene in scenes.Take(6))
            {
                token.ThrowIfCancellationRequested();
                var (start, end) = SpeechInterval(scene);
                var window = FindSpeech(windows, start, end);
                if (window == null)
                {
                    try { window = await media.ReadSpeech(film, start, end - start, token); }
                    catch (UserMessage) when (!token.IsCancellationRequested) { break; }
                    windows.Add(window);
                }
                if (HasSpeech(window, start, end)) break;
            }
            selected[i] = scenes.FirstOrDefault(scene =>
            {
                var (start, end) = SpeechInterval(scene);
                var window = FindSpeech(windows, start, end);
                return window != null && HasSpeech(window, start, end);
            }, scenes[0]);
        }
        return selected;
    }

    private (double Start, double End) SpeechInterval(PreviewScene scene) =>
        (Math.Max(scene.Start, scene.FrameTime - 2.5),
            Math.Min(Math.Min(film.Duration, scene.Start + Subtitles.PreviewClipSeconds), scene.FrameTime + 2.5));

    private static SpeechWindow? FindSpeech(IEnumerable<SpeechWindow> windows, double start, double end) =>
        windows.FirstOrDefault(window => window.Start <= start + .05 && window.Start + window.Speech.Length * .1 >= end - .11);

    private static bool HasSpeech(SpeechWindow window, double start, double end)
    {
        int first = Math.Max(0, (int)Math.Floor((start - window.Start) * 10));
        int last = Math.Min(window.Speech.Length, (int)Math.Ceiling((end - window.Start) * 10));
        int voicedBins = 0;
        for (int i = first; i < last; i++)
            if (window.Speech[i] >= .6 && ++voicedBins >= 6) return true;
        return false;
    }
}
