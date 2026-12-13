using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Jellyfin.Data.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.DualSub;

[ApiController, Route("DualSub"), Authorize(Policy = Policies.SubtitleManagement)]
public sealed class DualSubController(ILibraryManager library, IAuthorizationContext auth, Jobs jobs,
    SubtitleLayouts layouts, TranslationStatus translationStatus, SubtitleLookup subtitleLookup) : ControllerBase
{
    [AllowAnonymous, HttpGet("assets/{name}")]
    public IActionResult Asset(string name)
    {
        var mime = name switch {
            "app.js" => "application/javascript", "style.css" => "text/css",
            "panel.html" or "series.html" => "text/html", _ => null
        };
        if (mime == null) return NotFound();
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.DualSub.Web." + name);
        return stream == null ? NotFound() : File(stream, mime + "; charset=utf-8");
    }

    private async Task<(Video Video, Guid UserId)?> Allowed(Guid id)
    {
        var user = (await auth.GetAuthorizationInfo(Request)).User;
        if (user != null && library.GetItemById(id) is Video video && video is Movie or Episode && video.IsVisible(user))
            return (video, user.Id);
        return null;
    }

    private async Task<(Guid UserId, Episode[] Episodes)?> VisibleEpisodes(Guid seriesId)
    {
        var user = (await auth.GetAuthorizationInfo(Request)).User;
        if (user == null || library.GetItemById(seriesId) is not Series series || !series.IsVisible(user))
            return null;
        var episodes = library.GetItemList(new InternalItemsQuery(user) {
            ParentId = series.Id, Recursive = true, IncludeItemTypes = [BaseItemKind.Episode]
        }).OfType<Episode>()
          .Where(e => e.SeriesId == series.Id && !e.IsVirtualItem && !string.IsNullOrWhiteSpace(e.Path) && e.IsVisible(user))
          .OrderBy(e => e.ParentIndexNumber == 0 ? int.MaxValue : e.ParentIndexNumber ?? int.MaxValue - 1)
          .ThenBy(e => e.IndexNumber ?? int.MaxValue)
          .ThenBy(e => e.SortName)
          .ThenBy(e => e.Id)
          .ToArray();
        return (user.Id, episodes);
    }

    [HttpGet("series/{seriesId:guid}/episodes")]
    public async Task<IActionResult> Episodes(Guid seriesId, [FromQuery] SubtitleMode mode = SubtitleMode.Dual)
    {
        if (await VisibleEpisodes(seriesId) is not { } permitted) return NotFound();
        return Ok(permitted.Episodes.Select(e => new {
            e.Id, e.Name, Season = e.ParentIndexNumber, Number = e.IndexNumber, EndNumber = e.IndexNumberEnd,
            Progress = jobs.EpisodeProgress(e, mode), Languages = jobs.AvailableLanguages(e.Id), Lookup = subtitleLookup.Status(e)
        }).ToArray());
    }

    [HttpPost("series/{seriesId:guid}/queue")]
    public async Task<IActionResult> Queue(Guid seriesId, [FromBody] EpisodeSelection input, [FromQuery] SubtitleMode mode = SubtitleMode.Dual)
    {
        if (await VisibleEpisodes(seriesId) is not { } permitted) return NotFound();
        var selected = input.Episodes?.ToHashSet();
        if (selected == null || selected.Count == 0) return BadRequest(new { error = "Vælg mindst ét afsnit." });
        var episodes = permitted.Episodes.Where(e => selected.Contains(e.Id)).ToArray();
        if (episodes.Length != selected.Count)
            return BadRequest(new { error = "Et eller flere afsnit er ikke længere tilgængelige i serien. Åbn listen igen." });
        var choices = new Dictionary<Guid, TranslationOrder>();
        foreach (var choice in input.Choices ?? [])
        {
            if (choice?.Order == null || !selected.Contains(choice.Id) || !choices.TryAdd(choice.Id, choice.Order))
                return BadRequest(new { error = "Vælg højst ét sæt oversættelsesvalg pr. valgt afsnit." });
        }
        var retranslate = input.Retranslate?.ToHashSet() ?? [];
        if (retranslate.Count > 0 && (mode != SubtitleMode.Danish ||
            !retranslate.IsSubsetOf(selected) || choices.Keys.Any(retranslate.Contains)))
            return BadRequest(new { error = "Vælg et gemt afsnit under Kun dansk for at oversætte igen." });
        var checkTiming = input.CheckTiming?.ToHashSet() ?? [];
        if (checkTiming.Count > 0 && (mode == SubtitleMode.English || !checkTiming.IsSubsetOf(selected) ||
            checkTiming.Overlaps(retranslate) || choices.Keys.Any(checkTiming.Contains)))
            return BadRequest(new { error = "Vælg kun afsnit med en timingprøve til timingkontrol." });
        var savedChoices = new Dictionary<Guid, ResumeChoice>();
        foreach (var resume in input.ResumeSaved ?? [])
        {
            if (mode == SubtitleMode.English || resume?.Choice == null || !selected.Contains(resume.Id) ||
                choices.ContainsKey(resume.Id) || retranslate.Contains(resume.Id) || checkTiming.Contains(resume.Id) ||
                !savedChoices.TryAdd(resume.Id, resume.Choice))
                return BadRequest(new { error = "Vælg kun afsnit med ét gemt valg til genoptagelse." });
        }
        var timingReference = Language.FromTag(input.TimingReference);
        if (!string.IsNullOrEmpty(input.TimingReference) && (mode == SubtitleMode.English || timingReference?.Code != input.TimingReference))
            return BadRequest(new { error = "Vælg et tilgængeligt sprog som timingreference." });
        ModelConnection? translator = null;
        if (!string.IsNullOrEmpty(input.Provider))
        {
            try
            {
                translator = Plugin.Instance.Configuration.Profile(input.Provider).Connect(input.Provider)
                    ?? throw new UserMessage("Denne tjeneste mangler opsætning i DualSub.");
            }
            catch (UserMessage e) { return BadRequest(new { error = e.Message }); }
        }
        return Ok(episodes.Select(e => new {
            e.Id, Progress = jobs.QueueEpisode(e, permitted.UserId, translator, mode,
                choices.GetValueOrDefault(e.Id), retranslate.Contains(e.Id), timingReference, checkTiming.Contains(e.Id),
                savedChoices.GetValueOrDefault(e.Id))
        }).ToArray());
    }

    [HttpPost("series/{seriesId:guid}/approve-timing")]
    public async Task<IActionResult> ApproveTiming(Guid seriesId, [FromBody] EpisodeTimingApproval[] input,
        [FromQuery] SubtitleMode mode = SubtitleMode.Dual)
    {
        if (await VisibleEpisodes(seriesId) is not { } permitted) return NotFound();
        if (mode == SubtitleMode.English || input is not { Length: > 0 } ||
            input.Any(review => review == null || review.Attempt == Guid.Empty) ||
            input.DistinctBy(review => review.Id).Count() != input.Length)
            return BadRequest(new { error = "Vælg afsnit med en timingprøve." });
        var attempts = input.ToDictionary(review => review.Id, review => review.Attempt);
        var episodes = permitted.Episodes.Where(episode => attempts.ContainsKey(episode.Id)).ToArray();
        if (episodes.Length != attempts.Count)
            return BadRequest(new { error = "Et eller flere afsnit er ikke længere tilgængelige i serien. Åbn listen igen." });
        return Ok(episodes.Select(episode =>
        {
            var (progress, accepted) = jobs.ApproveEpisode(episode, attempts[episode.Id], mode);
            return new { episode.Id, Progress = progress, Accepted = accepted };
        }).ToArray());
    }

    [HttpGet("translation/options")]
    public IActionResult TranslationOptions() => Ok(Plugin.Instance.Configuration.Choices());

    [HttpGet("translation/status"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> TranslationAvailability(CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance.Configuration;
        var checks = configuration.Choices().Select(choice =>
            translationStatus.Get(choice.Id, configuration.Profile(choice.Id).Connect(choice.Id)));
        return Ok(await Task.WhenAll(checks).WaitAsync(cancellationToken));
    }

    [HttpGet("videos/{id:guid}"), HttpGet("movies/{id:guid}")]
    public async Task<IActionResult> Status(Guid id, [FromQuery] SubtitleMode mode = SubtitleMode.Dual) =>
        await Allowed(id) is { } permitted ? Ok(jobs.Status(permitted.Video, mode)) : NotFound();

    [HttpGet("videos/{id:guid}/languages")]
    public async Task<IActionResult> Languages(Guid id) =>
        await Allowed(id) is { } permitted ? Ok(jobs.AvailableLanguages(permitted.Video.Id)) : NotFound();

    [HttpGet("videos/{id:guid}/language-availability")]
    public async Task<IActionResult> LanguageAvailability(Guid id) =>
        await Allowed(id) is { } permitted ? Ok(new { Languages = jobs.AvailableLanguages(permitted.Video.Id),
            Lookup = subtitleLookup.Status(permitted.Video) }) : NotFound();

    [HttpPost("videos/{id:guid}/start"), HttpPost("movies/{id:guid}/start")]
    public async Task<IActionResult> Start(Guid id, [FromQuery] bool retry = false, [FromQuery] SubtitleMode mode = SubtitleMode.Dual,
        [FromQuery] bool resume = false, [FromQuery] Guid? replaceReview = null)
    {
        var access = await Allowed(id);
        if (access is not { } permitted) return NotFound();
        try { return Ok(jobs.Start(permitted.Video, retry, permitted.UserId, mode, resume: resume, replaceReview: replaceReview)); }
        catch (UserMessage e) { return BadRequest(new { error = e.Message }); }
    }

    [HttpPut("layout/default")]
    public async Task<IActionResult> SaveDefault([FromBody] SubtitleLayout input, [FromQuery] SubtitleMode mode = SubtitleMode.Dual)
    {
        var user = (await auth.GetAuthorizationInfo(Request)).User;
        if (user == null) return Unauthorized();
        try { return Ok(layouts.Save(user.Id, input, mode)); }
        catch (UserMessage e) { return BadRequest(new { error = e.Message }); }
    }

    [HttpPost("videos/{id:guid}/translate"), HttpPost("movies/{id:guid}/translate")]
    public async Task<IActionResult> Translate(Guid id, [FromBody] TranslationOrder input, [FromQuery] SubtitleMode mode = SubtitleMode.Dual)
    {
        if (await Allowed(id) == null) return NotFound();
        try { return Ok(jobs.Translate(id, input, mode)); } catch (UserMessage e) { return Conflict(new { error = e.Message }); }
    }

    [HttpPost("videos/{id:guid}/cancel"), HttpPost("movies/{id:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid id, [FromBody] JobAttempt input, [FromQuery] SubtitleMode mode = SubtitleMode.Dual)
    {
        if (await Allowed(id) == null) return NotFound();
        try { return Ok(jobs.Cancel(id, input, mode)); } catch (UserMessage e) { return Conflict(new { error = e.Message }); }
    }

    [HttpPost("videos/{id:guid}/edit"), HttpPost("movies/{id:guid}/edit")]
    public async Task<IActionResult> Edit(Guid id, [FromBody] JobAttempt input, [FromQuery] SubtitleMode mode = SubtitleMode.Dual)
    {
        if (await Allowed(id) == null) return NotFound();
        try { return Ok(jobs.Edit(id, input, mode)); } catch (UserMessage e) { return Conflict(new { error = e.Message }); }
    }

    [HttpPost("videos/{id:guid}/reference-timing")]
    public async Task<IActionResult> MatchReferenceTiming(Guid id, [FromBody] TimingReferenceChoice input, [FromQuery] SubtitleMode mode = SubtitleMode.Dual)
    {
        if (await Allowed(id) == null) return NotFound();
        try { return Ok(await jobs.MatchReferenceTiming(id, input, mode, HttpContext.RequestAborted)); }
        catch (UserMessage e) { return Conflict(new { error = e.Message }); }
    }

    [HttpPost("videos/{id:guid}/test-timing")]
    public async Task<IActionResult> TestTiming(Guid id, [FromBody] TimingTest input, [FromQuery] SubtitleMode mode = SubtitleMode.Dual)
    {
        if (await Allowed(id) == null) return NotFound();
        try { return Ok(await jobs.TestTimingReferences(id, input, mode, HttpContext.RequestAborted)); }
        catch (UserMessage e) { return Conflict(new { error = e.Message }); }
    }

    [HttpGet("videos/{id:guid}/review/{attempt:guid}/{slot:int}/{kind}"),
     HttpGet("movies/{id:guid}/review/{attempt:guid}/{slot:int}/{kind}")]
    public async Task<IActionResult> Preview(Guid id, Guid attempt, int slot, string kind, [FromQuery] int size = 60,
        [FromQuery] int dx = 960, [FromQuery] int dy = 52, [FromQuery] int vx = 960, [FromQuery] int vy = 1028,
        [FromQuery] string background = "outline", [FromQuery] string danish = "white", [FromQuery] string vietnamese = "white",
        [FromQuery] double d = 0, [FromQuery] double v = 0, [FromQuery] SubtitleMode mode = SubtitleMode.Dual)
    {
        if (await Allowed(id) == null) return NotFound();
        Response.Headers.CacheControl = "no-store";
        try
        {
            return kind switch {
                "clip" => File(await jobs.Preview(id, attempt, slot, size, new(dx,dy,vx,vy), new(background,danish,vietnamese), d, v, mode, HttpContext.RequestAborted), "video/mp4"),
                "still" => File(await jobs.Still(id, attempt, slot, size, new(dx,dy,vx,vy), new(background,danish,vietnamese), mode, HttpContext.RequestAborted), "image/jpeg"),
                _ => NotFound()
            };
        }
        catch (UserMessage ex) { return BadRequest(new { error = ex.Message }); }
    }

    [HttpPost("videos/{id:guid}/save"), HttpPost("movies/{id:guid}/save")]
    public async Task<IActionResult> Save(Guid id, [FromBody] Approval input, [FromQuery] SubtitleMode mode = SubtitleMode.Dual)
    {
        if (await Allowed(id) == null) return NotFound();
        try { return Ok(jobs.Approve(id, input, mode)); } catch (UserMessage e) { return Conflict(new { error = e.Message }); }
    }
}

public record EpisodeSelection(Guid[]? Episodes, string? Provider = null, EpisodeChoice[]? Choices = null,
    Guid[]? Retranslate = null, string? TimingReference = null, Guid[]? CheckTiming = null, EpisodeResume[]? ResumeSaved = null);
public record EpisodeChoice(Guid Id, TranslationOrder Order);
public record EpisodeResume(Guid Id, ResumeChoice Choice);
public record EpisodeTimingApproval(Guid Id, Guid Attempt);

public record PluginSettingsEdit(string? Url, string? Key, string? PreferredTranslator,
    ProfileEdit? Computer, ProfileEdit? OllamaServer, ProfileEdit? OpenAI,
    string? TranslationUrl, string? TranslationModel, string? TranslationType, string? TranslationKey);

[ApiController, Route("DualSub/settings"), Authorize(Policy = Policies.RequiresElevation)]
public sealed class DualSubSettingsController : ControllerBase
{
    private static readonly object SettingsLock = new();

    [HttpGet("usage"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Usage([FromServices] ApiUsageHistory usage)
    {
        try { return Ok(usage.Snapshot(DateTimeOffset.Now)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { return StatusCode(503, new { error = "DualSub kunne ikke læse det samlede API-forbrug." }); }
    }

    [HttpGet]
    public IActionResult Read()
    {
        var c = Plugin.Instance.Configuration;
        static object Display(TranslationProfile p) => new { p.Address, p.Model, p.Protocol, hasKey = p.Key.Length > 0 };
        return Ok(new { url = c.BazarrUrl, hasKey = c.BazarrKey.Length > 0, webButton = WebButton.Registered,
            preferredTranslator = c.DisplayProvider(c.PreferredTranslator), computer = Display(c.Computer), ollamaServer = Display(c.OllamaServer), openAI = Display(c.OpenAI) });
    }

    [HttpPost]
    public IActionResult Update([FromBody] PluginSettingsEdit input)
    {
        lock (SettingsLock)
        {
            var c = Plugin.Instance.Configuration;
            string address = (input.Url ?? c.BazarrUrl).Trim().TrimEnd('/');
            if (address.Length > 0 && !Providers.IsAddress(address)) return BadRequest(new {error = "Kontrollér adressen til Bazarr."});
            string preferred = input.PreferredTranslator ?? c.PreferredTranslator;
            var computer = input.Computer;
            var server = input.OllamaServer;
            var openAI = input.OpenAI;
            if (input.TranslationUrl != null && computer == null && server == null && openAI == null)
            {
                var edit = new ProfileEdit(input.TranslationUrl, input.TranslationModel, input.TranslationKey, input.TranslationType);
                if (input.TranslationType == "compatible")
                {
                    if (input.TranslationUrl.TrimEnd('/') == Providers.OpenAIBase) { openAI = edit; preferred = "openai"; }
                    else { computer = edit; preferred = "pc"; }
                }
                else if (input.TranslationType is null or "ollama") { server = edit; preferred = "server"; }
                else return BadRequest(new {error = "Ukendt modeltype."});
            }
            if (!Providers.IsKnown(preferred)) return BadRequest(new {error = "Vælg en gyldig foretrukken tjeneste."});
            try
            {
                var saved = new Settings {
                    BazarrUrl = address,
                    BazarrKey = input.Key?.Trim() ?? (address == c.BazarrUrl ? c.BazarrKey : ""),
                    PreferredTranslator = preferred,
                    Computer = c.Computer.With("pc", computer),
                    OllamaServer = c.OllamaServer.With("server", server),
                    OpenAI = c.OpenAI.With("openai", openAI)
                };
                Plugin.Instance.UpdateConfiguration(saved);
                return Read();
            }
            catch (UserMessage e) { return BadRequest(new {error = e.Message}); }
        }
    }
}
