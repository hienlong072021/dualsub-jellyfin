using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DualSub;

public record OnlineSubtitleStatus(string State, string[] Searched, string[] Found, DateTimeOffset? CheckedAt = null);

public sealed class SubtitleLookup(ILibraryManager library, IApplicationPaths paths, Jobs jobs, ILogger<SubtitleLookup> log)
    : BackgroundService
{
    private sealed record Entry(Guid Id, string Path, DateTimeOffset NextAttempt, int Failures,
        OnlineSubtitleStatus Status, string? FileFingerprint = null);

    private static readonly TimeSpan[] RetryDelays = [
        TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)
    ];
    private static readonly string[] Languages = [Language.Danish.Code, Language.Vietnamese.Code, Language.English.Code];
    private readonly string folder = Path.Combine(paths.DataPath, "DualSub", "subtitle-lookups");
    private readonly object sync = new();
    private readonly Dictionary<Guid, Entry> entries = [];

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Restore();
        library.ItemAdded += OnAdded;
        library.ItemRemoved += OnRemoved;
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded -= OnAdded;
        library.ItemRemoved -= OnRemoved;
        await base.StopAsync(cancellationToken);
    }

    public OnlineSubtitleStatus? Status(Video video)
    {
        Entry? entry;
        lock (sync) entries.TryGetValue(video.Id, out entry);
        if (entry == null || entry.Path != video.Path) return null;
        if (entry.FileFingerprint != null)
        {
            try
            {
                if (entry.FileFingerprint != SavedTranslation.ForVideo(video.Path)) return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        return entry.Status;
    }

    private void OnAdded(object? sender, ItemChangeEventArgs args)
    {
        if (args.Item is not Video video || video is not (Movie or Episode) ||
            video.IsVirtualItem || string.IsNullOrWhiteSpace(video.Path)) return;
        lock (sync)
        {
            if (entries.TryGetValue(video.Id, out var existing) && existing.Path == video.Path) return;
            Store(new(video.Id, video.Path, DateTimeOffset.UtcNow.AddSeconds(4), 0, new("pending", [], [])));
        }
    }

    private void OnRemoved(object? sender, ItemChangeEventArgs args)
    {
        lock (sync)
        {
            if (entries.Remove(args.Item.Id)) DeleteRecord(args.Item.Id);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            Entry[] due;
            lock (sync)
                due = entries.Values.Where(entry => entry.Status.State is "pending" or "waiting" &&
                    entry.NextAttempt <= DateTimeOffset.UtcNow).OrderBy(entry => entry.NextAttempt).ToArray();
            foreach (var entry in due)
            {
                stoppingToken.ThrowIfCancellationRequested();
                await LookUp(entry, stoppingToken);
            }
        }
    }

    private async Task LookUp(Entry entry, CancellationToken token)
    {
        try
        {
            if (library.GetItemById(entry.Id) is not Video video || video.Path != entry.Path)
            {
                lock (sync)
                {
                    if (entries.TryGetValue(entry.Id, out var current) && ReferenceEquals(entry, current))
                    {
                        entries.Remove(entry.Id);
                        DeleteRecord(entry.Id);
                    }
                }
                return;
            }
            string fingerprint = SavedTranslation.ForVideo(video.Path);
            var local = jobs.AvailableLanguages(video.Id).Select(language => language.Id).ToHashSet(StringComparer.Ordinal);
            string[] missing = Languages.Where(language => !local.Contains(language)).ToArray();
            if (missing.Length == 0)
            {
                Complete(entry, new("complete", [], [], DateTimeOffset.UtcNow), fingerprint);
                return;
            }
            using var bazarr = new Bazarr();
            if (!bazarr.Connect(Plugin.Instance.Configuration))
            {
                Complete(entry, new("setup", [], []), fingerprint);
                return;
            }
            var media = await bazarr.Resolve(Film.FromVideo(video), token);
            if (media == null)
            {
                Retry(entry, "waiting", "mediaMissing");
                return;
            }
            var (searched, found) = await bazarr.LookupExisting(media, missing, token);
            Complete(entry, new("complete", searched, found, DateTimeOffset.UtcNow), fingerprint);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogDebug(ex, "DualSub subtitle lookup for {ItemId} will be retried", entry.Id);
            Retry(entry, "pending", "unavailable");
        }
    }

    private void Retry(Entry entry, string state, string finalState)
    {
        Update(entry, entry.Failures < RetryDelays.Length
            ? entry with {
                NextAttempt = DateTimeOffset.UtcNow + RetryDelays[entry.Failures],
                Failures = entry.Failures + 1, Status = new(state, [], [])
            }
            : entry with { Status = new(finalState, [], [], DateTimeOffset.UtcNow) });
    }

    private void Complete(Entry entry, OnlineSubtitleStatus status, string fingerprint) =>
        Update(entry, entry with { Status = status, FileFingerprint = fingerprint });

    private void Update(Entry previous, Entry next)
    {
        lock (sync)
        {
            if (entries.TryGetValue(previous.Id, out var current) && ReferenceEquals(previous, current))
                Store(next);
        }
    }

    private void Restore()
    {
        if (!Directory.Exists(folder)) return;
        try
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
            {
                try
                {
                    using var stream = File.OpenRead(file);
                    var entry = JsonSerializer.Deserialize<Entry>(stream);
                    if (entry is { Status: not null, Failures: >= 0 } && entry.Id != Guid.Empty &&
                        entry.Id.ToString("N") == Path.GetFileNameWithoutExtension(file))
                        entries[entry.Id] = entry;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    log.LogWarning(ex, "DualSub could not read a subtitle lookup record");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "DualSub could not list subtitle lookup records");
        }
    }

    private string RecordPath(Guid id) => Path.Combine(folder, id.ToString("N") + ".json");

    private void Store(Entry entry)
    {
        entries[entry.Id] = entry;
        string destination = RecordPath(entry.Id);
        string temporary = destination + ".tmp";
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(temporary, JsonSerializer.Serialize(entry));
            File.Move(temporary, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "DualSub could not save the subtitle lookup for {ItemId}", entry.Id);
        }
    }

    private void DeleteRecord(Guid id)
    {
        try { File.Delete(RecordPath(id)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "DualSub could not remove the subtitle lookup for {ItemId}", id);
        }
    }
}
