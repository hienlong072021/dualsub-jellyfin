using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Jellyfin.Plugin.DualSub;

public sealed record BazarrMedia(int Id, int? SeriesId = null, int? ProfileId = null);

public sealed class Bazarr : IDisposable
{
    private readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(45) };
    private Uri? root;
    public bool Connect(Settings cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.BazarrKey) || !Uri.TryCreate(cfg.BazarrUrl.TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length > 0) return false;
        root = uri;
        client.DefaultRequestHeaders.Add("X-API-KEY", cfg.BazarrKey);
        return true;
    }

    public Task<BazarrMedia?> Resolve(Film film, CancellationToken token) =>
        film.Episode is { } episode ? ResolveEpisode(film, episode, token) : ResolveMovie(film, token);

    private async Task<BazarrMedia?> ResolveMovie(Film film, CancellationToken token)
    {
        var found = new HashSet<BazarrMedia>();
        await foreach (var row in Pages("movies", token))
        {
            if (!SameName(Text(row, "path"), film.File)) continue;
            var imdb = Text(row, "imdbId");
            if (!string.IsNullOrEmpty(imdb) && !string.IsNullOrEmpty(film.Imdb) && !string.Equals(imdb, film.Imdb, StringComparison.OrdinalIgnoreCase))
                continue;
            if (Number(row, "radarrId") is > 0 and var id) found.Add(new(id, ProfileId: Number(row, "profileId")));
        }
        return found.Count == 1 ? found.Single() : null;
    }

    private async Task<BazarrMedia?> ResolveEpisode(Film film, EpisodeInfo episode, CancellationToken token)
    {
        var candidates = new Dictionary<int, (string? Path, bool UseFilename, int? ProfileId)>();
        bool hasTvdb = int.TryParse(episode.Tvdb, out var tvdb) && tvdb > 0;
        string? relativePath = RelativePath(episode.SeriesPath, film.File);
        await foreach (var row in Pages("series", token))
        {
            if (Number(row, "sonarrSeriesId") is not (> 0 and var id)) continue;
            var rowTvdb = Number(row, "tvdbId");
            string? path = Text(row, "path");
            bool sameFolder = SameName(path, episode.SeriesPath);
            bool sameId = hasTvdb && rowTvdb == tvdb;
            if (sameId || sameFolder)
                candidates[id] = (sameFolder ? path : null, sameId || sameFolder && (!hasTvdb || rowTvdb is null or <= 0),
                    Number(row, "profileId"));
        }

        var paths = new Dictionary<BazarrMedia, bool>();
        var filenames = new Dictionary<BazarrMedia, bool>();
        foreach (var (seriesId, candidate) in candidates)
        {
            using var doc = await Read($"episodes?seriesid%5B%5D={seriesId}", token);
            foreach (var row in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                string? path = Text(row, "path");
                if (!SameName(path, film.File) || Number(row, "sonarrSeriesId") != seriesId ||
                    Number(row, "sonarrEpisodeId") is not (> 0 and var episodeId)) continue;
                var match = new BazarrMedia(episodeId, seriesId, candidate.ProfileId);
                bool sameEpisode = episode.Season is int season && episode.Number is int number &&
                    Number(row, "season") == season && Number(row, "episode") == number;
                // The two containers may mount the same library at different roots.
                if (relativePath != null && string.Equals(relativePath, RelativePath(candidate.Path, path), StringComparison.OrdinalIgnoreCase))
                    paths[match] = sameEpisode;
                if (candidate.UseFilename) filenames[match] = sameEpisode;
            }
        }
        if (paths.Count == 0 && candidates.Values.Any(c => c.Path != null && !c.UseFilename))
            return null;
        var matches = paths.Count > 0 ? paths : filenames;
        if (matches.Count == 1) return matches.Keys.Single();
        var numbered = matches.Where(m => m.Value).Select(m => m.Key).ToArray();
        return numbered.Length == 1 ? numbered[0] : null;
    }

    private static string? RelativePath(string? directory, string? file)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(file)) return null;
        string prefix = directory.Replace('\\', '/').TrimEnd('/') + "/";
        string path = file.Replace('\\', '/');
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string relative = path[prefix.Length..];
        return relative.Split('/').Any(segment => segment is "" or "." or "..") ? null : relative;
    }

    private async IAsyncEnumerable<JsonElement> Pages(string resource, [EnumeratorCancellation] CancellationToken token)
    {
        const int length = 100;
        for (int offset = 0; ; offset += length)
        {
            using var doc = await Read($"{resource}?start={offset}&length={length}", token);
            var rows = doc.RootElement.GetProperty("data");
            foreach (var row in rows.EnumerateArray()) yield return row;
            if (rows.GetArrayLength() < length || Number(doc.RootElement, "total") is int total && offset + length >= total)
                yield break;
        }
    }

    private async Task<JsonDocument> Read(string endpoint, CancellationToken token)
    {
        using var response = await client.GetAsync(new Uri(root!, "api/" + endpoint), token);
        Ensure(response);
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
    }

    private static string? Text(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) ? n : null;

    private static bool SameName(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
        string.Equals(Leaf(a), Leaf(b), StringComparison.OrdinalIgnoreCase);

    private static string Leaf(string path) => path.Replace('\\', '/').TrimEnd('/').Split('/')[^1];

    public async Task Download(BazarrMedia media, Language lang, CancellationToken token)
    {
        var args = new Dictionary<string, string> { ["language"] = lang.Code, ["forced"] = "false", ["hi"] = "false" };
        string resource;
        if (media.SeriesId is int seriesId)
        {
            resource = "episodes";
            args["seriesid"] = seriesId.ToString();
            args["episodeid"] = media.Id.ToString();
        }
        else
        {
            resource = "movies";
            args["radarrid"] = media.Id.ToString();
        }
        using var request = new HttpRequestMessage(HttpMethod.Patch, new Uri(root!, $"api/{resource}/subtitles")) {
            Content = new FormUrlEncodedContent(args)
        };
        using var response = await client.SendAsync(request, token);
        Ensure(response);
    }

    public async Task<bool> DownloadExistingEnglish(BazarrMedia media, CancellationToken token)
    {
        var (endpoint, idKey) = ProviderEndpoint(media);
        string id = IdText(media.Id);
        using var doc = await Read($"{endpoint}?{idKey}={id}", token);
        var result = ProviderRows(doc).Where(row => MatchesExisting(row, media.SeriesId.HasValue) &&
                Language.FromTag(Text(row, "language")) == Language.English)
            .OrderByDescending(row => Number(row, "orig_score")).ThenByDescending(row => Number(row, "score_without_hash"))
            .FirstOrDefault();
        if (result.ValueKind == JsonValueKind.Undefined) return false;

        var args = new Dictionary<string, string> {
            [idKey] = id,
            ["forced"] = "False",
            ["hi"] = Text(result, "hearing_impaired")!,
            ["original_format"] = "False",
            ["provider"] = Text(result, "provider")!,
            ["subtitle"] = Text(result, "subtitle")!
        };
        if (media.SeriesId is int seriesId) args["seriesid"] = IdText(seriesId);
        using var content = new FormUrlEncodedContent(args);
        using var response = await client.PostAsync(new Uri(root!, "api/" + endpoint), content, token);
        Ensure(response);
        return true;
    }

    internal async Task<(string[] Searched, string[] Found)> LookupExisting(BazarrMedia media, string[] missing, CancellationToken token)
    {
        if (media.ProfileId is not > 0) return ([], []);
        using var document = await Read("system/languages/profiles", token);
        var profiles = document.RootElement;
        if (profiles.ValueKind == JsonValueKind.Object && profiles.TryGetProperty("data", out var list))
            profiles = list;
        if (profiles.ValueKind != JsonValueKind.Array) throw new JsonException("Bazarr returned an invalid profile list.");
        var profile = profiles.EnumerateArray().FirstOrDefault(row =>
            row.ValueKind == JsonValueKind.Object && Number(row, "profileId") == media.ProfileId);
        if (profile.ValueKind == JsonValueKind.Undefined) return ([], []);
        if (!profile.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new JsonException("Bazarr returned an invalid language profile.");
        var searchable = items.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object && bool.TryParse(Text(item, "forced"), out bool forced) && !forced)
            .Select(item => Language.FromTag(Text(item, "language"))?.Code).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var searched = missing.Where(searchable.Contains).ToArray();
        if (searched.Length == 0) return ([], []);

        var (endpoint, idKey) = ProviderEndpoint(media);
        using var results = await Read($"{endpoint}?{idKey}={IdText(media.Id)}", token);
        var found = ProviderRows(results).Where(row => MatchesExisting(row, media.SeriesId.HasValue))
            .Select(row => Language.FromTag(Text(row, "language"))?.Code).OfType<string>()
            .Where(searched.Contains).Distinct(StringComparer.Ordinal).ToArray();
        return (searched, found);
    }

    private static (string Endpoint, string IdKey) ProviderEndpoint(BazarrMedia media) =>
        media.SeriesId.HasValue ? ("providers/episodes", "episodeid") : ("providers/movies", "radarrid");

    private static string IdText(int id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static JsonElement.ArrayEnumerator ProviderRows(JsonDocument document)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new JsonException("Bazarr returned an invalid provider result list.");
        return rows.EnumerateArray();
    }

    private static bool MatchesExisting(JsonElement row, bool episode)
    {
        if (row.ValueKind != JsonValueKind.Object ||
            !bool.TryParse(Text(row, "forced"), out bool forced) || forced ||
            !bool.TryParse(Text(row, "hearing_impaired"), out _) ||
            string.IsNullOrWhiteSpace(Text(row, "subtitle")) || Text(row, "provider") is not { } provider ||
            string.IsNullOrWhiteSpace(provider) || provider.Equals("whisperai", StringComparison.OrdinalIgnoreCase) ||
            !row.TryGetProperty("matches", out var fields) || fields.ValueKind != JsonValueKind.Array) return false;

        var matches = fields.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()).ToHashSet(StringComparer.Ordinal);
        return matches.Contains("hash") || (episode
            ? matches.Contains("series") && matches.Contains("season") && matches.Contains("episode")
            : matches.Contains("title") && matches.Contains("year"));
    }

    private static void Ensure(HttpResponseMessage res)
    {
        if (!res.IsSuccessStatusCode) throw new UserMessage($"Bazarr svarede med HTTP {(int)res.StatusCode}. Tjek forbindelsen i pluginets indstillinger.");
    }
    public void Dispose() => client.Dispose();
}
