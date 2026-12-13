using System.Diagnostics;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DualSub;

public record JobView(Guid Attempt, string State, string Message, string Danish, string Vietnamese, double[] Clips,
    ProviderChoice[]? Providers = null, string? Preferred = null, SubtitleLayout? Layout = null, SourceChoice[]? Sources = null,
    WorkProgress? Work = null, int? TranslationSeconds = null, ResumeChoice? Resume = null, bool CanCancel = false,
    int UnreviewedCues = 0, decimal? EstimatedUsd = null, ApiSpend? Spend = null, string? UncertainSource = null,
    string?[]? Models = null, SourceSuggestion? SuggestedSource = null,
    SourceChoice[]? TimingSources = null, string[]? Aligned = null, string? TimingReference = null);
public record SourceChoice(string Id, string Label);
public record TimingReferenceChoice(Guid Attempt, string? Source);
public record TimingTest(Guid Attempt, double PrimaryOffset, double VietnameseOffset);
public record TimingSourceResult(string Id, int Matches, int Samples, bool Reliable);
public record TimingTestResult(string? Recommended, TimingSourceResult[] Sources);
public record SourceSuggestion(string Id, string Label, string Reason);
public record TranslationOrder(Guid Attempt, string Provider, string? Source = null, bool Restart = false,
    bool AcceptUncertainTiming = false);
public record JobAttempt(Guid Attempt);
public record Approval(Guid Attempt, double Danish, double Vietnamese, int Size = 60, Placement? Placement = null, Appearance? Appearance = null);
public record WorkProgress(int Completed, int Total, bool IsTranslation = false, int? RemainingSeconds = null);
public record EpisodeProgress(string State, string Message, WorkProgress? Work = null, int? TranslationSeconds = null,
    ResumeChoice? Resume = null, bool CanCancel = false, Guid? Attempt = null, int UnreviewedCues = 0,
    bool CanRetranslate = false, decimal? EstimatedUsd = null, ApiSpend? Spend = null, string? UncertainSource = null,
    string?[]? Models = null, string? Preferred = null, SourceSuggestion? SuggestedSource = null,
    string? TimingReference = null)
{
    public EpisodeProgress(JobView view) : this(view.State, view.Message, view.Work, view.TranslationSeconds, view.Resume,
        view.CanCancel, view.CanCancel || view.State is "translation" or "unverified" ? view.Attempt : null, view.UnreviewedCues,
        EstimatedUsd: view.EstimatedUsd, Spend: view.Spend, UncertainSource: view.UncertainSource,
        Models: view.Models, Preferred: view.Preferred, SuggestedSource: view.SuggestedSource, TimingReference: view.TimingReference) { }
}
internal record ReviewData(Film Film, SubtitleTrack[] Tracks, Alignment[] Fits, PreviewScene[] Scenes,
    string? ReferenceIssue = null, Language? Reference = null);
internal record TranslationWork(Film Film, SubtitleTrack?[] Tracks, Language[] Sources, Language[] Targets, SubtitleTiming Timing);
internal record PreparedTranslation(TranslationWork Work, Language Language, ModelConnection Connection);
internal sealed class Job(Film film, SubtitleLayout defaultLayout, ModelConnection? translator, SubtitleMode mode)
{
    public Film Film { get; } = film;
    public SubtitleLayout DefaultLayout { get; } = defaultLayout;
    public ModelConnection? Translator { get; } = translator;
    public SubtitleMode Mode { get; } = mode;
    public Language[] Languages { get; } = mode.Languages();
    public bool Retranslate { get; init; }
    public Language? TimingReference { get; set; }
    public Stopwatch TranslationTimer { get; } = new();
    public int PreviousSeconds { get; set; }
    public int UnreviewedCues { get; set; }
    public ApiSpend? Spend { get; set; }
    public string?[] Models { get; set; } = [];
    public decimal? EstimatedUsd { get; set; }
    public int? TranslationSeconds => PreviousSeconds > 0 || TranslationTimer.IsRunning || TranslationTimer.ElapsedTicks > 0
        ? (int)Math.Min(int.MaxValue, PreviousSeconds + TranslationTimer.Elapsed.TotalSeconds) : null;
    public DateTime FilmWriteTime { get; } = File.GetLastWriteTimeUtc(film.File);
    public JobView View = new(Guid.NewGuid(), film.Episode == null ? "working" : "queued",
        "Venter på undertekstsøgning", "Venter", "Venter", []);
    public ReviewData? Candidate;
    public TranslationWork? Translation;
    public SavedTranslation? Resume;
    public CancellationTokenSource? Operation;
    public bool CancelRequested;
    public bool Publishing;
    public bool RestartRequired;
    public string? UncertainSource;
    public string? UncertainTrack;
    public SourceSuggestion? SuggestedSource;
    public DateTime Changed = DateTime.UtcNow;
}

public sealed class Jobs(IMediaEncoder encoder, ILibraryManager library, IMediaSourceManager sources, IFileSystem fs, IApplicationPaths paths, SubtitleLayouts layouts,
    ApiUsageHistory usage, IHostApplicationLifetime host, ILogger<Jobs> log)
{
    private readonly object sync = new();
    private readonly Dictionary<(Guid Id, SubtitleMode Mode), Job> jobs = [];
    private readonly SemaphoreSlim preparation = new(1);
    private readonly SemaphoreSlim translations = new(1);
    private readonly SemaphoreSlim subtitleIndex = new(1);
    private readonly SemaphoreSlim clips = new(1);
    private readonly TranslationResumeStore resumes = new(paths.CachePath);
    private static readonly JobView Idle = new(Guid.Empty, "idle", "Klar til at starte", "Venter", "Venter", []);
    private const string EnglishPlayback = "Vælg Engelsk i Jellyfins undertekstmenu.";
    private static bool Active(Job job) => job.View.State is "working" or "queued";
    private static bool CanCancel(Job job) =>
        Active(job) && !job.Publishing && job.Operation is { IsCancellationRequested: false };

    private static bool IsEnglishTrack(MediaBrowser.Model.Entities.MediaStream stream) =>
        FilmMedia.IsFullSubtitle(stream) && Language.FromTag(stream.Language, stream.Title) == Language.English;

    private bool HasIndexedEnglish(Guid id) => sources.GetMediaStreams(id).Any(IsEnglishTrack);

    public SourceChoice[] AvailableLanguages(Guid id) => sources.GetMediaStreams(id)
        .Where(FilmMedia.IsFullSubtitle).Select(stream => Language.FromTag(stream.Language, stream.Title))
        .OfType<Language>().DistinctBy(language => language.Code)
        .OrderBy(language => language.Name, StringComparer.Ordinal)
        .Select(language => new SourceChoice(language.Code, language.Name)).ToArray();

    private JobView View(Job j)
    {
        var choice = j.Resume?.Choice;
        if (j.UncertainSource != null && j.Resume?.Track == null) choice = null;
        if (choice != null && j.RestartRequired) choice = choice with { RestartRequired = true };
        var view = j.View with {
            TranslationSeconds = j.TranslationSeconds, Resume = choice, CanCancel = CanCancel(j),
            EstimatedUsd = Active(j) ? j.EstimatedUsd : null, Spend = j.Spend, UncertainSource = j.UncertainSource,
            Models = j.Models, SuggestedSource = j.SuggestedSource, TimingReference = j.Candidate?.Reference?.Name
        };
        if (Active(j) && j.CancelRequested) return view with { Message = "Annullerer …", Work = null };
        if (view.State is "ready" or "saved" or "unverified")
            return view with { Message = NoteUnreviewed(view.Message, j.UnreviewedCues), UnreviewedCues = j.UnreviewedCues };
        if (view.State != "translation") return view;
        var config = Plugin.Instance.Configuration;
        string message = j.Translation?.Sources.Contains(Language.English) == true && HasIndexedEnglish(j.Film.Id)
            ? view.Message + " Du kan også vælge engelsk i Jellyfins undertekstmenu."
            : view.Message;
        return view with { Message = message, Providers = config.Choices(),
            Preferred = config.DisplayProvider(j.Resume?.Provider ?? config.PreferredTranslator),
            Sources = j.Translation?.Sources.Select(s => new SourceChoice(s.Code, s.Name)).ToArray() };
    }
    public JobView Status(Video video, SubtitleMode mode) => Status(video, mode, includeSavedInfo: true);

    private JobView Status(Video video, SubtitleMode mode, bool includeSavedInfo)
    {
        lock (sync)
        {
            if (jobs.TryGetValue((video.Id, mode), out var job) && (mode != SubtitleMode.English || Active(job)))
                return View(job);
            if (mode == SubtitleMode.English)
            {
                if (HasIndexedEnglish(video.Id)) return Idle with { State = "ready", Message = EnglishPlayback, Danish = "Klar" };
                return job != null && job.View.State != "ready" ? View(job) : Idle;
            }
            var saved = resumes.Read(video.Id, mode, video.Path);
            if (saved != null)
                return Idle with {
                    State = "interrupted", Message = "Vælg en tjeneste for at fortsætte eller starte forfra.",
                    TranslationSeconds = saved.Seconds > 0 ? saved.Seconds : null, Resume = saved.Choice, Spend = saved.Spend,
                    Models = saved.UsedModels
                };
            if (includeSavedInfo && !string.IsNullOrEmpty(video.Path))
            {
                var translation = Subtitles.ReadTranslationInfo(video.Path, mode);
                return Idle with { TranslationSeconds = translation.Seconds, Spend = translation.Spend, Models = translation.Models };
            }
            return Idle;
        }
    }

    public EpisodeProgress EpisodeProgress(Episode episode, SubtitleMode mode)
    {
        var view = Status(episode, mode, includeSavedInfo: false);
        if (view.State != "idle")
        {
            bool canRetranslate = mode == SubtitleMode.Danish &&
                view.State is ("ready" or "saved" or "failed" or "canceled" or "missing") &&
                Subtitles.HasSavedTrack(episode.Path, mode);
            return new EpisodeProgress(view) with { CanRetranslate = canRetranslate };
        }
        if (!Subtitles.HasSavedTrack(episode.Path, mode)) return new(view);
        var translation = Subtitles.ReadTranslationInfo(episode.Path, mode);
        string message = $"Gemt som {Subtitles.TitleFor(mode)}.";
        return new("saved", NoteUnreviewed(message, translation.UnreviewedCues),
            TranslationSeconds: translation.Seconds, UnreviewedCues: translation.UnreviewedCues,
            CanRetranslate: mode == SubtitleMode.Danish, Spend: translation.Spend, Models: translation.Models);
    }

    private static string NoteUnreviewed(string message, int count) => count switch
    {
        0 => message,
        1 => message + " Én replik mangler korrektur.",
        _ => message + $" {count} replikker mangler korrektur."
    };

    public EpisodeProgress QueueEpisode(Episode episode, Guid userId, ModelConnection? translator, SubtitleMode mode,
        TranslationOrder? choice = null, bool retranslate = false, Language? timingReference = null, bool checkTiming = false,
        ResumeChoice? resumeSaved = null)
    {
        lock (sync)
        {
            var current = EpisodeProgress(episode, mode);
            try
            {
                if (resumeSaved != null)
                {
                    if (current.State is not ("interrupted" or "translation")) return current;
                    if (current.Resume is not { RestartRequired: false } saved || current.UncertainSource != null ||
                        saved.Provider != resumeSaved.Provider || saved.Source != resumeSaved.Source)
                        return current with { Message = "Den gemte kilde eller tjeneste er ændret. Åbn Fortsæt for at vælge igen." };

                    var config = Plugin.Instance.Configuration;
                    string provider = config.DisplayProvider(saved.Provider);
                    translator ??= config.Profile(provider).Connect(provider);
                    if (translator == null)
                        return current with { Message = $"Den gemte tjeneste {Providers.Name(provider)} mangler opsætning. Vælg en tjeneste under Fortsæt." };
                    if (current.Attempt is { } attempt)
                        choice = new(attempt, translator.Id, saved.Source);
                }
                if (retranslate)
                    return current.CanRetranslate
                        ? new(Start(episode, true, userId, mode, translator, retranslate: true, timingReference: timingReference))
                        : current;
                if (current.CanRetranslate) return current;
                if ((checkTiming || timingReference != null) && current.State == "unverified" &&
                    jobs.TryGetValue((episode.Id, mode), out var checking) && checking.Candidate is { } candidate)
                {
                    checking.TimingReference = timingReference;
                    checking.View = checking.View with { Attempt = Guid.NewGuid() };
                    Set(checking, "queued", "Venter på timingkontrol");
                    Schedule(checking, preparation, ct =>
                    {
                        CheckedVideo(checking);
                        var media = new FilmMedia(encoder.EncoderPath);
                        return FinishTiming(checking, candidate.Film, candidate.Tracks, candidate.Fits.ToArray(),
                            media, new SubtitleTiming(media, candidate.Film), ct, recheck: true);
                    }, cancelReview: current.Message);
                    return new(View(checking));
                }
                if (checkTiming) return current;
                if (current.State == "translation" && jobs.TryGetValue((episode.Id, mode), out var waiting))
                {
                    if (translator != null)
                    {
                        if (choice != null) choice = choice with { Provider = translator.Id };
                        else if (!waiting.RestartRequired && waiting.UncertainSource == null)
                            choice = new(waiting.View.Attempt, translator.Id, waiting.Resume?.Source);
                    }
                    return choice == null ? current : new(Translate(episode.Id, choice, mode, timingReference));
                }
                if (choice != null) return current.State == "idle" ? new("failed", "Oversættelsesvalget er udløbet. Vælg afsnittet igen.") : current;
                if (current.State is not ("idle" or "failed" or "missing" or "interrupted" or "canceled")) return current;
                var started = Start(episode, true, userId, mode, translator, resume: current.State == "interrupted",
                    timingReference: timingReference);
                return new(started);
            }
            catch (UserMessage ex)
            {
                return current.State == "translation" ? current with { Message = ex.Message } : new("failed", ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning(ex, "DualSub could not queue episode {ItemId}", episode.Id);
                return new("failed", "Jellyfin kunne ikke åbne afsnittets fil.");
            }
        }
    }

    public JobView Start(Video video, bool retry, Guid userId, SubtitleMode mode, ModelConnection? translator = null,
        bool resume = false, bool retranslate = false, Guid? replaceReview = null, Language? timingReference = null)
    {
        lock (sync)
        {
            var keyForVideo = (video.Id, mode);
            jobs.TryGetValue(keyForVideo, out var current);
            if (current?.View.State == "unverified" && replaceReview != current.View.Attempt)
                return View(current);
            if (replaceReview.HasValue && current?.View.State != "unverified")
                throw new UserMessage("Timingprøven har ændret sig. Åbn Dual-sub igen.");
            foreach (var key in jobs.Where(p => p.Value.View.State is not ("working" or "queued") && DateTime.UtcNow - p.Value.Changed > TimeSpan.FromHours(3)).Select(p => p.Key).ToArray())
                jobs.Remove(key);
            if (jobs.TryGetValue(keyForVideo, out var old) && (!retry || old.View.State is "working" or "queued" or "translation"))
                return View(old);
            if (string.IsNullOrEmpty(video.Path) || !File.Exists(video.Path))
                throw new UserMessage("Videofilen er ikke tilgængelig for Jellyfin.");
            var remembered = resume ? resumes.Read(video.Id, mode, video.Path)
                ?? throw new UserMessage("Jobbet kan ikke fortsættes med den aktuelle videofil. Åbn panelet på ny.") : null;
            var film = Film.FromVideo(video);
            if (film.Duration < 15 || film.Duration > 24 * 3600) throw new UserMessage("Jellyfin mangler en brugbar spilletid.");
            var j = new Job(film, layouts.Read(userId, mode), translator, mode) {
                Resume = remembered, PreviousSeconds = remembered?.Seconds ?? 0,
                Retranslate = retranslate || remembered?.Retranslate == true,
                TimingReference = timingReference ?? Language.FromTag(remembered?.TimingReference), Spend = remembered?.Spend,
                Models = remembered?.UsedModels ?? []
            };
            jobs[keyForVideo] = j;
            Enqueue(j, preparation, ct => Prepare(j, ct));
            return View(j);
        }
    }

    public JobView Cancel(Guid id, JobAttempt input, SubtitleMode mode)
    {
        lock (sync)
        {
            if (!jobs.TryGetValue((id, mode), out var j) || j.View.Attempt != input.Attempt)
                throw new UserMessage("Jobbet har skiftet status. Åbn panelet igen.");
            if (!CanCancel(j)) return View(j);
            j.CancelRequested = true;
            j.Operation!.Cancel();
            return View(j);
        }
    }

    private void Set(Job j, string state, string message, string? da = null, string? vi = null, double[]? starts = null,
        WorkProgress? progress = null)
    {
        lock (sync)
        {
            j.Changed = DateTime.UtcNow;
            j.View = j.View with { State = state, Message = message, Danish = da ?? j.View.Danish,
                Vietnamese = vi ?? j.View.Vietnamese, Clips = starts ?? j.View.Clips, Work = progress };
        }
    }

    private void Schedule(Job j, SemaphoreSlim queue, Func<CancellationToken, Task> run, string? cancelReview = null) =>
        Enqueue(j, queue, async ct => { await run(ct); return null; }, cancelReview);

    private void Enqueue(Job j, SemaphoreSlim queue, Func<CancellationToken, Task<PreparedTranslation?>> run, string? cancelReview = null)
    {
        var operation = CancellationTokenSource.CreateLinkedTokenSource(host.ApplicationStopping);
        j.Operation = operation;
        j.CancelRequested = j.Publishing = false;
        var turn = queue.WaitAsync(operation.Token);
        _ = Task.Run(() => Guard(j, queue, turn, run, operation, cancelReview));
    }

    private async Task Guard(Job j, SemaphoreSlim queue, Task turn, Func<CancellationToken, Task<PreparedTranslation?>> run,
        CancellationTokenSource operation, string? cancelReview)
    {
        var ct = operation.Token;
        try
        {
            await turn;
            PreparedTranslation? next;
            Task? translationTurn;
            try
            {
                ct.ThrowIfCancellationRequested();
                next = await run(ct);
                translationTurn = next != null ? translations.WaitAsync(ct) : null;
            }
            finally { queue.Release(); }

            if (next != null)
            {
                // Reserve the translation in order before freeing preparation for the next search.
                await translationTurn!;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    await TranslateAndSync(j, next.Work, next.Language, next.Connection, ct);
                }
                finally { translations.Release(); }
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (j.CancelRequested)
        {
            lock (sync)
            {
                if (j.Operation != operation) return;
                if (cancelReview != null) Set(j, "unverified", cancelReview);
                else Set(j, j.Resume == null ? "canceled" : "interrupted", j.Resume == null
                        ? "Jobbet er annulleret."
                        : "Jobbet er stoppet. Færdige dele genbruges, når du fortsætter.");
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "DualSub job {ItemId} did not finish", j.Film.Id);
            string message = ex switch {
                UserMessage u => u.Message,
                UnauthorizedAccessException => "Jellyfin mangler adgang til at læse videoen eller gemme underteksten ved den.",
                HttpRequestException => "Forbindelsen til Bazarr mislykkedes. Tjek adressen i pluginets indstillinger.",
                OperationCanceledException => "Arbejdet blev afbrudt. Prøv igen.",
                _ => "Arbejdet blev afbrudt. Se DualSub i Jellyfins serverlog." };
            lock (sync)
                if (j.Operation == operation)
                    Set(j, cancelReview != null && !j.Publishing ? "unverified" :
                        j.Resume == null ? "failed" : "interrupted", message);
        }
        finally
        {
            lock (sync)
            {
                if (j.Operation == operation) j.Operation = null;
                operation.Dispose();
            }
        }
    }

    private async Task<PreparedTranslation?> Prepare(Job j, CancellationToken ct)
    {
        var media = new FilmMedia(encoder.EncoderPath);
        Set(j, "working", "Finder undertekster", "Søger", "Søger");
        CheckedVideo(j);
        var indexed = j.Film with { Streams = sources.GetMediaStreams(j.Film.Id).ToList() };
        if (j.Mode == SubtitleMode.English && indexed.Streams.Any(IsEnglishTrack))
        {
            Set(j, "ready", EnglishPlayback, "Klar");
            return null;
        }
        var film = await media.Inspect(indexed,encoder.ProbePath,ct);
        var targets = j.Languages;
        var tracks = new SubtitleTrack?[targets.Length];
        if (!j.Retranslate)
            for (int i = 0; i < tracks.Length; i++) tracks[i] = await media.Find(film, targets[i], ct);
        void Show(string state, string message) => Set(j, state, message,
            tracks[0]?.Source ?? "Mangler", tracks.Length > 1 ? tracks[1]?.Source ?? "Mangler" : null);
        if (tracks.Any(t => t is null))
        {
            using var bazarr = new Bazarr();
            BazarrMedia? bazarrMedia = null;
            string missingReason = j.Resume != null ? "Det gemte kildespor er ikke længere tilgængeligt." : "Bazarr er ikke tilsluttet.";
            if (j.Resume == null && bazarr.Connect(Plugin.Instance.Configuration))
            {
                Show("working", "Finder videoen i Bazarr");
                try
                {
                    bazarrMedia = await bazarr.Resolve(film, ct);
                    missingReason = bazarrMedia == null ? "Den valgte videofil blev ikke fundet i Bazarr."
                        : "Bazarr har ikke fundet en passende tekst.";
                }
                catch (Exception e) when (BazarrFailure(e, ct))
                {
                    missingReason = BazarrMessage(e);
                    log.LogWarning(e, "DualSub could not resolve item {ItemId} in Bazarr", j.Film.Id);
                }
            }
            if (targets[0] == Language.English && tracks[0] == null)
            {
                if (bazarrMedia != null) tracks[0] = await FindExistingEnglish(j, media, film, bazarr, bazarrMedia, ct);
                if (tracks[0] == null)
                {
                    Show("missing", "Der blev ikke fundet et eksisterende engelsk tekstspor. " + missingReason);
                    return null;
                }
            }
            if (!j.Retranslate && bazarrMedia != null && tracks.Any(t => t == null))
            {
                try
                {
                    for (int i = 0; i < tracks.Length; i++)
                        if (tracks[i] == null)
                        {
                            Show("working", "Henter " + targets[i].Name.ToLowerInvariant() + " med Bazarr");
                            await bazarr.Download(bazarrMedia, targets[i], ct);
                        }
                    for (int turn = 0; turn < 41 && tracks.Any(t => t == null); turn++)
                    {
                        if (turn > 0) await Task.Delay(TimeSpan.FromSeconds(3), ct);
                        for (int i = 0; i < tracks.Length; i++)
                            if (tracks[i] == null) tracks[i] = await media.Find(film, targets[i], ct);
                        if (tracks.Any(t => t == null)) Show("working", "Venter på undertekster fra Bazarr");
                    }
                }
                catch (Exception e) when (BazarrFailure(e, ct))
                {
                    missingReason = BazarrMessage(e);
                    log.LogWarning(e, "DualSub could not download target subtitles for {ItemId}", j.Film.Id);
                }
            }
            if (tracks.Any(t => t == null))
            {
                var wanted = targets.Where((_,i) => tracks[i] == null).ToArray();
                var names = string.Join(" og ",wanted.Select(l=>l.Name.ToLowerInvariant()));
                var sourceLanguages = media.Sources(film).Where(l => !wanted.Contains(l)).ToArray();
                if (tracks[0]?.Language != Language.English && sourceLanguages.Contains(Language.English) &&
                    await media.Find(film, Language.English, ct) == null)
                    sourceLanguages = sourceLanguages.Where(language => language != Language.English).ToArray();
                if (!sourceLanguages.Contains(Language.English) && bazarrMedia != null &&
                    await FindExistingEnglish(j, media, film, bazarr, bazarrMedia, ct) != null)
                {
                    sourceLanguages = [Language.English, ..sourceLanguages];
                }
                if (sourceLanguages.Length == 0)
                {
                    Show("missing", "Mangler " + names + ". " + missingReason + " Der blev heller ikke fundet et læsbart kildespor.");
                    return null;
                }
                var translation = new TranslationWork(film, tracks, sourceLanguages, wanted, new(media, film));
                var connection = j.Translator;
                var language = j.Resume == null ? sourceLanguages[0] : sourceLanguages.FirstOrDefault(l => l.Code == j.Resume.Source);
                bool restartRequired = j.Resume != null && (language == null || j.Resume.Targets != TargetKey(translation));
                if (restartRequired) connection = null;
                if (connection != null && Plugin.Instance.Configuration.Profile(connection.Id).Connect(connection.Id) != connection)
                    connection = null;
                lock (sync)
                {
                    j.Translation = translation;
                    j.RestartRequired = restartRequired;
                    if (connection == null) Show("translation", restartRequired
                        ? "Kilden eller sprogene på skærmen er ændret. Vælg Start forfra."
                        : j.Resume != null ? "Fortsæt med de gemte dele, eller start forfra."
                        : j.Retranslate ? "Vælg kilde og tjeneste til den nye oversættelse."
                        : "Der mangler " + names + ".");
                    else Show("queued", "Venter på oversættelse");
                }
                return connection != null && language != null ? new(translation, language, connection) : null;
            }
        }
        if (j.Mode == SubtitleMode.English)
        {
            if (!HasIndexedEnglish(j.Film.Id))
                await RefreshSubtitleIndex(CheckedVideo(j), ct);
            bool indexedEnglish = HasIndexedEnglish(j.Film.Id);
            Show(indexedEnglish ? "ready" : "saved", indexedEnglish ? EnglishPlayback
                : "Det engelske spor ligger ved videoen. Jellyfin mangler at registrere det.");
            return null;
        }
        await Synchronize(j, film, tracks.Select(t => t!).ToArray(), ct);
        return null;
    }

    private static bool BazarrFailure(Exception e, CancellationToken token) =>
        e is UserMessage or HttpRequestException or System.Text.Json.JsonException ||
        e is OperationCanceledException && !token.IsCancellationRequested;

    private static string BazarrMessage(Exception e) => e switch {
        UserMessage message => message.Message,
        OperationCanceledException => "Bazarr svarede ikke i tide.",
        _ => "Bazarr kunne ikke kontaktes."
    };

    private async Task<SubtitleTrack?> FindExistingEnglish(Job j, FilmMedia media, Film film, Bazarr bazarr,
        BazarrMedia bazarrMedia, CancellationToken ct)
    {
        Set(j, "working", "Leder efter et eksisterende engelsk spor i Bazarr");
        try
        {
            if (!await bazarr.DownloadExistingEnglish(bazarrMedia, ct)) return null;
            Set(j, "working", "Venter på det engelske spor fra Bazarr");
            for (int n = 0; n < 41; n++)
            {
                if (n > 0) await Task.Delay(TimeSpan.FromSeconds(3), ct);
                var track = await media.Find(film, Language.English, ct);
                if (track == null) continue;
                await RefreshSubtitleIndex(CheckedVideo(j), ct);
                return track;
            }
        }
        catch (Exception e) when (BazarrFailure(e, ct))
        {
            log.LogWarning(e, "DualSub could not get an existing English subtitle for {ItemId}", j.Film.Id);
        }
        return null;
    }

    public JobView Translate(Guid id, TranslationOrder input, SubtitleMode mode, Language? timingReference = null)
    {
        lock (sync)
        {
            if (!jobs.TryGetValue((id, mode), out var j) || j.View.Attempt != input.Attempt)
                throw new UserMessage("Jobbet har skiftet status. Åbn panelet igen.");
            if (j.View.State != "translation") return View(j);
            if (j.Translation == null) throw new UserMessage("Oversættelsen er udløbet. Åbn panelet igen.");
            var source = j.Translation;
            var language = input.Source == null ? source.Sources[0]
                : source.Sources.FirstOrDefault(l => string.Equals(l.Code, input.Source, StringComparison.OrdinalIgnoreCase))
                    ?? throw new UserMessage("Kildesporet er ikke tilgængeligt for dette job.");
            var connection = Plugin.Instance.Configuration.Profile(input.Provider).Connect(input.Provider)
                ?? throw new UserMessage("Denne tjeneste mangler opsætning i DualSub.");
            if (!input.Restart && j.Resume is { Track: not null } && (j.RestartRequired || language.Code != j.Resume.Source))
                throw new UserMessage("Vælg Start forfra for at bruge den valgte kilde.");
            string? approvedTrack = input.AcceptUncertainTiming && j.UncertainSource == language.Code ? j.UncertainTrack : null;
            CheckedVideo(j);
            j.TimingReference = timingReference ?? j.TimingReference;
            Remember(j, source, language, connection, track: null, restart: input.Restart);
            j.EstimatedUsd = null;
            j.UncertainSource = null;
            j.UncertainTrack = null;
            j.SuggestedSource = null;
            Set(j, "queued", "Venter på oversættelse");
            Schedule(j, translations, ct => TranslateAndSync(j, source, language, connection, ct, approvedTrack));
            return View(j);
        }
    }

    private async Task TranslateAndSync(Job j, TranslationWork source, Language language, ModelConnection connection,
        CancellationToken ct, string? approvedTrack = null)
    {
        CheckedVideo(j);
        if (Plugin.Instance.Configuration.Profile(connection.Id).Connect(connection.Id) != connection)
        {
            Set(j, "translation", "Oversættelsestjenestens opsætning er ændret. Vælg den igen.");
            return;
        }
        string? expectedTrack = j.Resume?.Track;
        Remember(j, source, language, connection, expectedTrack);
        Set(j, "working", "Læser kildesporet på " + language.Name.ToLowerInvariant());
        var media = new FilmMedia(encoder.EncoderPath);
        using var translator = new Translator(connection, paths.CachePath, reportCharge: charge =>
        {
            usage.Record(charge, DateTimeOffset.Now);
            lock (sync)
            {
                j.Spend = (j.Spend ?? new ApiSpend(0, 0, 0)).Add(charge);
                SaveElapsed(j);
            }
        }, reportModels: models =>
        {
            lock (sync)
            {
                j.Models = models;
                SaveElapsed(j);
            }
        });
        TranslationResult generated;
        Alignment sourceFit;
        try
        {
            var (track, fit) = await SelectSource(j, media, source, language, expectedTrack, ct);
            if (track == null)
            {
                if (expectedTrack == null)
                    throw new UserMessage("Kildesporet har ingen læsbare replikker. Vælg et andet kildespor.");
                lock (sync) j.RestartRequired = true;
                throw new UserMessage("Det gemte kildespor har ændret sig eller mangler. Vælg Start forfra.");
            }
            string fingerprint = SavedTranslation.ForTrack(track);
            if (expectedTrack == null && fit is { Reliable: false } && fingerprint != approvedTrack)
            {
                var suggestion = await SuggestSource(j, media, source, language, ct);
                if (suggestion != null || Providers.IsOpenAI(connection.Id))
                {
                    lock (sync)
                    {
                        j.UncertainSource = language.Code;
                        j.UncertainTrack = fingerprint;
                        j.SuggestedSource = suggestion;
                        Set(j, "translation", "Usikker timing på " + language.Name.ToLowerInvariant() + ". " + fit.Reason);
                    }
                    return;
                }
            }
            sourceFit = fit ?? await source.Timing.Fit(track, (i, total) =>
                Set(j, "working", $"Kontrollerer kildesporets timing · prøve {i} af {total}", progress: new(i - 1, total)), ct);
            var saved = Remember(j, source, language, connection, fingerprint);
            lock (sync)
            {
                j.EstimatedUsd = OpenAiPricing.ForConnection(connection)?.Estimate(track.Cues.Count, source.Targets.Length);
                j.TranslationTimer.Start();
            }
            try
            {
                generated = await translator.Produce(source.Film.Name, track, source.Targets, step =>
                {
                    SaveElapsed(j);
                    string action = step.Proofreading ? "Korrekturlæser" : "Oversætter";
                    Set(j, "working", $"{action} · del {step.Part} af {step.Total}",
                        progress: new((step.Part - 1) * 2 + (step.Proofreading ? 1 : 0), step.Total * 2,
                            IsTranslation: true, RemainingSeconds: step.RemainingSeconds));
                }, ct, resumes.Batches(saved));
            }
            finally
            {
                lock (sync) j.TranslationTimer.Stop();
                SaveElapsed(j);
            }
        }
        catch (Exception e) when (e is UserMessage or System.Text.Json.JsonException or HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            Set(j, "translation", e is UserMessage ? e.Message : "Tjenesten leverede ikke et brugbart svar. Prøv igen, eller vælg en anden tjeneste.");
            return;
        }
        foreach (var track in generated.Tracks) source.Tracks[Array.IndexOf(j.Languages, track.Language)] = track;
        lock (sync)
        {
            j.Translation = null;
            j.UnreviewedCues = generated.UnreviewedCues;
            j.Models = generated.Models;
        }
        if (generated.UnreviewedCues > 0)
            log.LogWarning("DualSub retained the translation for {CueCount} cues without a usable proofreading response for {ItemId}",
                generated.UnreviewedCues, j.Film.Id);
        // The translated lines inherit both the source timestamps and their verification.
        var knownFits = source.Targets.ToDictionary(target => target, _ => sourceFit);
        await Synchronize(j, source.Film, source.Tracks.Select(t => t!).ToArray(), ct, source.Timing, knownFits);
    }

    private async Task<(SubtitleTrack? Track, Alignment? Fit)> SelectSource(Job j, FilmMedia media, TranslationWork work,
        Language language, string? expectedTrack, CancellationToken ct)
    {
        SubtitleTrack? first = null;
        Alignment? firstFit = null;
        await foreach (var track in media.Tracks(work.Film, language, ct))
        {
            if (expectedTrack != null)
            {
                if (SavedTranslation.ForTrack(track) == expectedTrack) return (track, null);
                continue;
            }
            if (first != null && track.Cues.SequenceEqual(first.Cues)) continue;
            Set(j, "working", "Kontrollerer timingen på " + language.Name.ToLowerInvariant());
            var fit = await work.Timing.Fit(track, (i, n) =>
                Set(j, "working", $"Kontrollerer kildesporets timing · prøve {i} af {n}", progress: new(i - 1, n)), ct);
            if (fit.Reliable) return (track, fit);
            first ??= track;
            firstFit ??= fit;
        }
        return (first, firstFit);
    }

    private async Task<SourceSuggestion?> SuggestSource(Job j, FilmMedia media, TranslationWork work, Language rejected,
        CancellationToken ct)
    {
        var embedded = work.Timing.Reference;
        var alternatives = work.Sources.Where(language => language.PrimaryCode != rejected.PrimaryCode)
            .OrderByDescending(language => language == embedded?.Language).ToArray();
        foreach (var language in alternatives)
        {
            try
            {
                var (_, fit) = await SelectSource(j, media, work, language, null, ct);
                if (fit is { Reliable: true })
                    return new(language.Code, language.Name, fit.MatchedEmbedded
                        ? "Timingen matcher et indlejret spor." : "Timingen matcher talen.");
            }
            catch (Exception ex) when (ex is UserMessage or IOException or UnauthorizedAccessException ||
                ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                // A failed alternative leaves the original timing decision available.
            }
        }
        if (embedded != null && alternatives.Contains(embedded.Language))
            return new(embedded.Language.Code, embedded.Language.Name, "Indlejret i videofilen. Timing mod talen er usikker.");
        return null;
    }

    private static string TargetKey(TranslationWork work) => string.Join(",", work.Targets.Select(l => l.Code));

    private SavedTranslation Remember(Job j, TranslationWork work, Language language, ModelConnection connection,
        string? track, bool restart = false)
    {
        try
        {
            lock (sync)
            {
                var previous = restart ? null : j.Resume;
                var saved = new SavedTranslation(connection.Id, language.Code, SavedTranslation.ForVideo(j.Film.File),
                    TargetKey(work), previous?.Run ?? Guid.NewGuid(), restart || j.Retranslate || previous?.Fresh == true,
                    track ?? previous?.Track, restart ? 0 : j.TranslationSeconds ?? 0, j.Retranslate,
                    restart ? null : j.Spend, restart ? [] : j.Models, j.TimingReference?.Code);
                resumes.Save(j.Film.Id, j.Mode, saved);
                if (restart)
                {
                    j.PreviousSeconds = 0;
                    j.TranslationTimer.Reset();
                    j.RestartRequired = false;
                    j.Spend = null;
                    j.Models = [];
                }
                j.Resume = saved;
                return saved;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(e, "DualSub could not save the restart point for {ItemId}", j.Film.Id);
            throw new UserMessage("Jellyfin kunne ikke gemme et kontrolpunkt for oversættelsen.");
        }
    }

    private void SaveElapsed(Job j)
    {
        lock (sync)
        {
            if (j.Resume == null) return;
            var saved = j.Resume with { Seconds = j.TranslationSeconds ?? 0, Spend = j.Spend, Models = j.Models };
            if (saved == j.Resume) return;
            resumes.Save(j.Film.Id, j.Mode, saved);
            j.Resume = saved;
        }
    }

    private async Task Synchronize(Job j, Film film, SubtitleTrack[] available, CancellationToken ct,
        SubtitleTiming? timing = null, IReadOnlyDictionary<Language, Alignment>? knownFits = null)
    {
        var media = new FilmMedia(encoder.EncoderPath);
        void Show(string state, string message, WorkProgress? progress = null) =>
            Set(j, state, message, available[0].Source, available.ElementAtOrDefault(1)?.Source, progress: progress);
        timing ??= new(media, film);
        void ReportSamples(int sample, int total) => Show("working", $"Analyserer lyd · prøve {sample} af {total}", new(sample - 1, total));
        var fits = new Alignment[available.Length];
        for (int i = 0; i < available.Length; i++)
        {
            var track = available[i];
            // A pair that already shares a clock should receive the same correction.
            if (i == 1 && j.Mode == SubtitleMode.Dual && fits[0].Reliable &&
                Synchronizer.MatchTimeline(track, available[0], fits[0], film.Duration, ct, allowRetiming: false) is { } shared)
            {
                fits[i] = shared;
                continue;
            }
            string language = track.Language.Name.ToLowerInvariant();
            Show("working", "Synkroniserer " + language + " med lyden");
            fits[i] = knownFits?.GetValueOrDefault(track.Language) ?? await timing.Fit(track, ReportSamples, ct);
            if (fits[i].Reliable) continue;
            Show("working", "Kontrollerer andre spor på " + language);
            await foreach (var alternative in media.Tracks(film, track.Language, ct))
            {
                if (track.Cues.SequenceEqual(alternative.Cues)) continue;
                var fit = await timing.Fit(alternative, ReportSamples, ct);
                if (!fit.Reliable) continue;
                available[i] = alternative;
                fits[i] = fit;
                break;
            }
        }
        await FinishTiming(j, film, available, fits, media, timing, ct);
    }

    private async Task FinishTiming(Job j, Film film, SubtitleTrack[] available, Alignment[] fits,
        FilmMedia media, SubtitleTiming timing, CancellationToken ct, bool recheck = false)
    {
        var reference = j.TimingReference;
        string? issue = null;
        if (recheck)
            (reference, issue) = await RecheckQueueTiming(j, film, available, fits, media, timing, ct);
        else if (reference != null)
            issue = await CheckQueueReference(j, film, available, fits, reference, media, timing, ct);
        bool reliable = issue == null && fits.All(f => f.Reliable);
        Set(j, "working", "Finder klip med dialog", available[0].Source, available.ElementAtOrDefault(1)?.Source);
        var scenes = await timing.SelectPreviews(Subtitles.PreviewChoices(available.Zip(fits), film.Duration), ct);
        var candidate = new ReviewData(film, available, fits, scenes, issue, issue == null ? reference : null);
        var layout = Subtitles.ReadLayout(film.File, j.Mode) ?? j.DefaultLayout;
        lock (sync)
        {
            j.Candidate = candidate;
            j.View = j.View with { Layout = layout };
            Set(j, reliable ? "working" : "unverified",
                reliable ? "Gemmer det synkroniserede spor" : (issue ?? ExplainTiming(fits)) + " Se prøven før gemning.",
                TrackStatus(available[0], fits[0]), available.Length > 1 ? TrackStatus(available[1], fits[1]) : null,
                scenes.Select(scene => scene.Start).ToArray());
        }
        if (reliable) await Publish(j, candidate, layout, ct);
    }

    private async Task<(Language? Reference, string? Issue)> RecheckQueueTiming(Job j, Film film, SubtitleTrack[] tracks,
        Alignment[] fits, FilmMedia media, SubtitleTiming timing, CancellationToken ct)
    {
        Set(j, "working", "Kontrollerer de eksisterende underteksters timing");
        var samples = await timing.Samples((i, total) =>
            Set(j, "working", $"Kontrollerer timing · lydprøve {i} af {total}", progress: new(i - 1, total)), ct);
        var selected = j.TimingReference;
        var languages = selected == null ? TimingLanguages(film, tracks, media) : [selected];
        var verified = new List<(SubtitleTrack Track, Alignment Fit, double Score)>();

        void Check(SubtitleTrack track, Alignment fit)
        {
            if (fit.Reliable)
            {
                var existing = Synchronizer.CheckTimeline(track, fit, samples, film.Duration, ct);
                if (existing.Reliable)
                {
                    verified.Add((track, fit, existing.Score));
                    return;
                }
            }
            var corrected = Synchronizer.FitAudio(track, samples, film.Duration, ct);
            if (!corrected.Reliable) return;
            var evidence = Synchronizer.CheckTimeline(track, corrected, samples, film.Duration, ct);
            if (evidence.Reliable) verified.Add((track, corrected, evidence.Score));
        }

        foreach (var language in languages)
        {
            ct.ThrowIfCancellationRequested();
            Set(j, "working", $"Tjekker og justerer timing på {language.Name.ToLowerInvariant()}");
            int index = Array.FindIndex(tracks, track => track.Language == language);
            if (index >= 0)
            {
                Check(tracks[index], fits[index]);
                continue;
            }
            try
            {
                await foreach (var track in media.Tracks(film, language, ct))
                    Check(track, new Alignment(1, 0, true, []));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or UserMessage ||
                e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                // A reference that could not be read leaves the existing draft and other references available.
            }
        }

        foreach (var candidate in verified.OrderByDescending(candidate => candidate.Score))
        {
            var language = candidate.Track.Language;
            var updated = MatchTracks(tracks, (candidate.Track, candidate.Fit), film.Duration, ct);
            for (int i = 0; i < tracks.Length; i++)
                if (tracks[i].Language == language) updated[i] = candidate.Fit with { Reason = null };
            if (updated.Any(fit => fit == null)) continue;
            for (int i = 0; i < fits.Length; i++) fits[i] = updated[i]!;
            return (language, null);
        }

        var result = verified.Count == 0 ? "Ingen timingreference kunne bekræftes mod talen."
            : "Kunne ikke overføre timingen sikkert til de valgte undertekster.";
        if (selected != null) result += " Prøv Automatisk under Timing til køen.";
        return (null, "Timingkontrollen er færdig. " + result);
    }

    private async Task<string?> CheckQueueReference(Job j, Film film, SubtitleTrack[] tracks, Alignment[] fits,
        Language language, FilmMedia media, SubtitleTiming timing, CancellationToken ct)
    {
        string name = language.Name.ToLowerInvariant();
        Set(j, "working", $"Kontrollerer timing med {name}");
        (SubtitleTrack Track, Alignment Fit)? source;
        try { source = await ReadTimingReference(film, tracks, fits, language, media, ct); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or UserMessage) { source = null; }
        if (source is not { } reference) return $"Der mangler et læsbart spor på {name} til timing.";

        var samples = await timing.Samples((i, total) =>
            Set(j, "working", $"Kontrollerer timing med {name} · prøve {i} af {total}", progress: new(i - 1, total)), ct);
        if (!Synchronizer.CheckTimeline(reference.Track, reference.Fit, samples, film.Duration, ct).Reliable)
            return $"Timingen på {name} matchede ikke talen sikkert.";

        var matched = MatchTracks(tracks, reference, film.Duration, ct);
        List<string> remaining = [];
        for (int i = 0; i < tracks.Length; i++)
        {
            if (tracks[i].Language == language) fits[i] = reference.Fit with { Reliable = true, Reason = null };
            else if (matched[i] is { } updated) fits[i] = updated;
            else remaining.Add(tracks[i].Language.Name.ToLowerInvariant());
        }
        return remaining.Count == 0 ? null
            : $"Kunne ikke matche {string.Join(" og ", remaining)} sikkert til {name}.";
    }

    private static string TrackStatus(SubtitleTrack track, Alignment fit, bool confirmed = false) =>
        (track.Source.StartsWith("Oversat fra ", StringComparison.Ordinal) ? track.Source + " · " : "") +
        (fit.TimingReference is { } reference ? $"Timing matchet til {reference.Name.ToLowerInvariant()}" :
            fit.TimeMap != null ? "Tidskoder fra et indlejret spor" : fit.MatchedEmbedded ? "Timing bekræftet med spor i videofilen" :
            fit.Reliable ? "Synkroniseret" : confirmed ? "Godkendt manuelt" : "Usikker timing");

    private static string ExplainTiming(IEnumerable<Alignment> fits) =>
        string.Join(" ", fits.Where(fit => !fit.Reliable).Select(fit => fit.Reason).OfType<string>().Distinct());

    public JobView Edit(Guid id, JobAttempt input, SubtitleMode mode)
    {
        ReviewData candidate;
        JobView view;
        lock (sync)
        {
            if (!jobs.TryGetValue((id, mode), out var j) || j.View.Attempt != input.Attempt || j.Candidate == null)
                throw new UserMessage("Denne prøve er udløbet. Åbn panelet igen.");
            if (j.View.State is not ("ready" or "saved" or "unverified"))
                throw new UserMessage("Vent til arbejdet med underteksterne er færdigt.");
            bool needsReview = j.View.State == "unverified";
            j.Changed = DateTime.UtcNow;
            candidate = j.Candidate;
            string issue = candidate.ReferenceIssue ?? ExplainTiming(candidate.Fits);
            view = View(j) with {
                State = needsReview ? "review" : "style", Message = needsReview
                    ? (string.IsNullOrEmpty(issue) ? "" : issue + " ") + "Afspil et klip for at tjekke timingen før gemning."
                    : "Se sporet i en scene, og gem dine ændringer."
            };
        }
        return view with { TimingSources = TimingOptions(TimingLanguages(candidate.Film, candidate.Tracks, new(encoder.EncoderPath))) };
    }

    private ReviewData Review(Guid id, Guid attempt, SubtitleMode mode)
    {
        lock (sync)
        {
            if (!jobs.TryGetValue((id, mode), out var j) || j.View.Attempt != attempt || j.View.State is not ("ready" or "saved" or "unverified") || j.Candidate == null)
                throw new UserMessage("Denne prøve er udløbet. Åbn panelet igen.");
            return j.Candidate;
        }
    }

    private static Language[] TimingLanguages(Film film, SubtitleTrack[] tracks, FilmMedia media) =>
        tracks.Select(track => track.Language).Concat(media.Sources(film))
            .Where(language => tracks.Length > 1 || language != tracks[0].Language)
            .DistinctBy(language => language.Code).ToArray();

    private static SourceChoice[] TimingOptions(Language[] languages) =>
        languages.Select(language => new SourceChoice(language.Code, language.Name)).ToArray();

    private static async Task<(SubtitleTrack Track, Alignment Fit)?> ReadTimingReference(
        Film film, SubtitleTrack[] tracks, Alignment[] fits, Language language, FilmMedia media, CancellationToken ct)
    {
        int i = Array.FindIndex(tracks, candidate => candidate.Language == language);
        if (i >= 0) return (tracks[i], fits[i]);
        var track = await media.Find(film, language, ct);
        return track == null ? null : (track, new Alignment(1, 0, true, []));
    }

    private static Alignment?[] MatchTracks(SubtitleTrack[] tracks, (SubtitleTrack Track, Alignment Fit) reference,
        double duration, CancellationToken ct) =>
        tracks.Select(track => track.Language == reference.Track.Language ? null :
            Synchronizer.MatchTimeline(track, reference.Track, reference.Fit, duration, ct, allowRetiming: true)).ToArray();

    public async Task<TimingTestResult> TestTimingReferences(Guid id, TimingTest input, SubtitleMode mode, CancellationToken ct)
    {
        if (!double.IsFinite(input.PrimaryOffset) || !double.IsFinite(input.VietnameseOffset) ||
            Math.Max(Math.Abs(input.PrimaryOffset), Math.Abs(input.VietnameseOffset)) > 30)
            throw new UserMessage("Justeringen skal ligge inden for 30 sekunder.");
        var review = Review(id, input.Attempt, mode);
        var media = new FilmMedia(encoder.EncoderPath);
        var evidence = new List<(Language Language, TimingEvidence Timing)>();
        await clips.WaitAsync(ct);
        try
        {
            var samples = await media.Sample(review.Film, (_, _) => { }, ct);
            foreach (var language in TimingLanguages(review.Film, review.Tracks, media))
            {
                (SubtitleTrack Track, Alignment Fit)? source;
                try { source = await ReadTimingReference(review.Film, review.Tracks, review.Fits, language, media, ct); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or UserMessage) { continue; }
                if (source is not { } reference) continue;

                double extra = language == review.Tracks[0].Language ? input.PrimaryOffset :
                    review.Tracks.Length > 1 && language == review.Tracks[1].Language ? input.VietnameseOffset : 0;
                var timing = reference.Fit with { Offset = reference.Fit.Offset + extra };
                evidence.Add((language, Synchronizer.CheckTimeline(reference.Track, timing, samples, review.Film.Duration, ct)));
            }
        }
        finally { clips.Release(); }
        Review(id, input.Attempt, mode);
        string? recommended = evidence.Where(entry => entry.Timing.Reliable).OrderByDescending(entry => entry.Timing.Score)
            .Select(entry => entry.Language.Code).FirstOrDefault();
        return new(recommended, evidence.Select(entry => new TimingSourceResult(entry.Language.Code, entry.Timing.Matches,
            entry.Timing.Samples, entry.Timing.Reliable)).ToArray());
    }

    public async Task<JobView> MatchReferenceTiming(Guid id, TimingReferenceChoice input, SubtitleMode mode, CancellationToken ct)
    {
        var review = Review(id, input.Attempt, mode);
        var media = new FilmMedia(encoder.EncoderPath);
        var languages = TimingLanguages(review.Film, review.Tracks, media);
        var language = languages.FirstOrDefault(option => option.Code == input.Source);
        if (language == null || await ReadTimingReference(review.Film, review.Tracks, review.Fits, language, media, ct) is not { } reference)
            throw new UserMessage("Timingreferencen er ikke tilgængelig. Vælg et andet spor.");

        var matches = MatchTracks(review.Tracks, reference, review.Film.Duration, ct);
        var aligned = review.Tracks.Where((_, i) => matches[i] != null).Select(track => track.Language.Code).ToArray();
        if (aligned.Length == 0)
            throw new UserMessage($"Intet sikkert match til {language.Name.ToLowerInvariant()}. Prøv et andet spor eller justér i sekunder.");
        var remaining = review.Tracks.Where((track, i) => track.Language != language && matches[i] == null)
            .Select(track => track.Language.Name.ToLowerInvariant()).ToArray();
        var fits = review.Fits.Select((fit, i) => matches[i] ?? fit).ToArray();
        string? issue = remaining.Length > 0 ? $"Timingen for {string.Join(" og ", remaining)} kunne ikke bekræftes." : null;
        string message = (issue == null ? "" : issue + " ") + "Afspil et klip og tjek timingen før gemning.";

        lock (sync)
        {
            ct.ThrowIfCancellationRequested();
            Review(id, input.Attempt, mode);
            var j = jobs[(id, mode)];
            j.Candidate = review with { Fits = fits, ReferenceIssue = issue, Reference = issue == null ? language : null };
            j.View = j.View with { Attempt = Guid.NewGuid() };
            Set(j, "unverified", message, TrackStatus(review.Tracks[0], fits[0]),
                fits.Length > 1 ? TrackStatus(review.Tracks[1], fits[1]) : null);
            return View(j) with { State = "review", TimingSources = TimingOptions(languages), Aligned = aligned };
        }
    }

    public async Task<byte[]> Preview(Guid id, Guid attempt, int slot, int size, Placement placement, Appearance appearance, double da, double vi, SubtitleMode mode, CancellationToken ct)
    {
        var d = Review(id, attempt, mode);
        if ((uint)slot >= d.Scenes.Length) throw new UserMessage("Ugyldigt klip.");
        if (!double.IsFinite(da) || !double.IsFinite(vi) || Math.Max(Math.Abs(da),Math.Abs(vi)) > 30) throw new UserMessage("Ugyldig tidsjustering.");
        double start = d.Scenes[slot].Start;
        var transforms = d.Tracks.Select((track,i) => (track, d.Fits[i] with {Offset = d.Fits[i].Offset + (i == 0 ? da : vi) - start}));
        string ass = Subtitles.Serialize(transforms, Subtitles.PreviewClipSeconds, size, placement, appearance, mode);
        await clips.WaitAsync(ct);
        try { return await new FilmMedia(encoder.EncoderPath).Clip(d.Film, start, ass, ct); }
        finally { clips.Release(); }
    }

    public async Task<byte[]> Still(Guid id, Guid attempt, int slot, int size, Placement placement, Appearance appearance, SubtitleMode mode, CancellationToken ct)
    {
        var d = Review(id, attempt, mode);
        if ((uint)slot >= d.Scenes.Length || size is < 28 or > 96) throw new UserMessage("Ugyldig billedprøve.");
        double moment = d.Scenes[slot].FrameTime;
        var sample = d.Tracks.Select((track,i) =>
        {
            double Distance(Cue cue) => Math.Max(0, Math.Max(d.Fits[i].At(cue.Start) - moment, moment - d.Fits[i].At(cue.End)));
            var closest = track.Cues.Where(cue => Subtitles.HasDialogue(cue.Text)).MinBy(Distance) ?? track.Cues.MinBy(Distance)!;
            return (new SubtitleTrack(track.Language, [new Cue(0, 5, closest.Text)], track.Source), new Alignment(1,0,true,[]));
        });
        var ass = Subtitles.Serialize(sample, 5, size, placement, appearance, mode);
        await clips.WaitAsync(ct);
        try { return await new FilmMedia(encoder.EncoderPath).Still(d.Film, moment, ass, ct); }
        finally { clips.Release(); }
    }

    public JobView Approve(Guid id, Approval input, SubtitleMode mode)
    {
        var layout = new SubtitleLayout(input.Size, input.Placement, input.Appearance).Validated(mode);
        if (!double.IsFinite(input.Danish) || !double.IsFinite(input.Vietnamese) || Math.Max(Math.Abs(input.Danish),Math.Abs(input.Vietnamese)) > 30)
            throw new UserMessage("Justeringen skal ligge inden for 30 sekunder.");
        lock (sync)
        {
            var d = Review(id, input.Attempt, mode);
            return QueueApproval(jobs[(id, mode)], d, layout, input.Danish, input.Vietnamese);
        }
    }

    public (EpisodeProgress Progress, bool Accepted) ApproveEpisode(Episode episode, Guid attempt, SubtitleMode mode)
    {
        lock (sync)
        {
            if (!jobs.TryGetValue((episode.Id, mode), out var job) || job.View.State != "unverified" ||
                job.View.Attempt != attempt || job.Candidate is not { } review)
                return (EpisodeProgress(episode, mode), false);
            var view = QueueApproval(job, review, job.View.Layout ?? job.DefaultLayout, 0, 0);
            return (new(view), true);
        }
    }

    private JobView QueueApproval(Job job, ReviewData review, SubtitleLayout layout, double primaryOffset, double vietnameseOffset)
    {
        var final = review.Fits.Select((fit, i) => fit with {
            Offset = fit.Offset + (i == 0 ? primaryOffset : vietnameseOffset)
        }).ToArray();
        string? cancelReview = job.View.State == "unverified" ? job.View.Message : null;
        job.View = job.View with { Attempt = Guid.NewGuid() };
        Set(job, "working", "Gemmer undertekster",
            TrackStatus(review.Tracks[0], final[0], confirmed: true),
            final.Length > 1 ? TrackStatus(review.Tracks[1], final[1], confirmed: true) : null);
        Schedule(job, preparation, ct => Publish(job, review with { Fits = final }, layout, ct), cancelReview);
        return View(job);
    }

    private Video CheckedVideo(Job j)
    {
        var film = j.Film;
        if (library.GetItemById(film.Id) is not Video item || item is not (Movie or Episode) ||
            item.Path != film.File || !File.Exists(film.File) || File.GetLastWriteTimeUtc(film.File) != j.FilmWriteTime)
            throw new UserMessage("Videofilen er ændret. Prøv at synkronisere igen.");
        return item;
    }

    private async Task Publish(Job j, ReviewData data, SubtitleLayout layout, CancellationToken ct)
    {
        var film = data.Film;
        var item = CheckedVideo(j);
        lock (sync)
        {
            ct.ThrowIfCancellationRequested();
            j.Publishing = true;
        }
        var output = Subtitles.Save(film.File,
            Subtitles.Serialize(data.Tracks.Zip(data.Fits), film.Duration, layout.Size, layout.Placement, layout.Appearance,
                j.Mode, j.TranslationSeconds, j.UnreviewedCues, j.Spend, j.Models), j.Mode, keepPrevious: j.Retranslate);
        lock (sync)
        {
            if (j.Resume != null || resumes.Read(j.Film.Id, j.Mode, film.File) != null)
            {
                try { resumes.Clear(j.Film.Id, j.Mode); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { log.LogWarning(e, "DualSub could not clear the restart point for {ItemId}", j.Film.Id); }
                j.Resume = null;
            }
            j.Candidate = data;
            j.View = j.View with { Layout = layout };
        }
        Set(j, "working", "Registrerer sporet i Jellyfin");
        await RefreshSubtitleIndex(item, ct);
        bool indexed = sources.GetMediaStreams(film.Id).Any(s => s.IsExternal && s.Path == output);
        Set(j, indexed ? "ready" : "saved", indexed
            ? $"Vælg {Subtitles.PublishedTitle(output, j.Mode)} i Jellyfins undertekstmenu."
            : "Underteksterne er gemt. Jellyfin mangler at registrere sporet.");
    }

    private async Task RefreshSubtitleIndex(Video item, CancellationToken ct)
    {
        await subtitleIndex.WaitAsync(ct);
        try
        {
            var options = new MetadataRefreshOptions(new DirectoryService(fs)) { EnableRemoteContentProbe = false };
            await item.RefreshMetadata(options, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "DualSub could not refresh the subtitle index for {ItemId}", item.Id);
        }
        finally { subtitleIndex.Release(); }
    }
}
