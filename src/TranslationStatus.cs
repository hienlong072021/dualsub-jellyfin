using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Jellyfin.Plugin.DualSub;

public record ProviderStatus(string Id, string State);

public sealed class TranslationStatus
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(2)
    }) {
        Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 1024 * 1024
    };
    private readonly HttpClient client;
    private readonly Dictionary<string, Cached> cache = new();

    private sealed record Cached(ModelConnection Connection, long Started, Task<ProviderStatus> Check);

    public TranslationStatus() : this(Http) { }
    internal TranslationStatus(HttpClient client) => this.client = client;

    public Task<ProviderStatus> Get(string id, ModelConnection? connection)
    {
        lock (cache)
        {
            if (connection == null)
            {
                cache.Remove(id);
                return Task.FromResult(new ProviderStatus(id, "setup"));
            }

            long now = Environment.TickCount64;
            if (cache.TryGetValue(id, out var cached) && cached.Connection == connection &&
                (!cached.Check.IsCompleted || now - cached.Started < 15_000))
                return cached.Check;

            var check = Probe(connection);
            cache[id] = new(connection, now, check);
            return check;
        }
    }

    private async Task<ProviderStatus> Probe(ModelConnection connection)
    {
        ProviderStatus Result(string state) => new(connection.Id, state);
        bool openAI = Providers.IsOpenAI(connection.Id);
        string modelPath = connection.Ollama ? "tags" : openAI
            ? "../models/" + Uri.EscapeDataString(connection.Model)
            : "../models";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(connection.Endpoint, modelPath));

        try
        {
            if (!string.IsNullOrEmpty(connection.Key))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Key);
            using var response = await client.SendAsync(request);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return Result("denied");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return Result("busy");
            if (openAI && response.StatusCode == HttpStatusCode.NotFound)
                return Result("missing");
            if (!response.IsSuccessStatusCode)
                return Result((int)response.StatusCode >= 500 ? "unavailable" : "unknown");

            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Result("unknown");
            if (openAI)
                return Result(Text(root, "id") == connection.Model ? "ready" : "unknown");
            if (!root.TryGetProperty(connection.Ollama ? "models" : "data", out var models) ||
                models.ValueKind != JsonValueKind.Array)
                return Result("unknown");

            return Result(models.EnumerateArray().Any(model => Matches(model, connection)) ? "ready" : "missing");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            return Result("unavailable");
        }
        catch (Exception e) when (e is JsonException or FormatException)
        {
            return Result("unknown");
        }
    }

    private static bool Matches(JsonElement model, ModelConnection connection)
    {
        if (!connection.Ollama)
            return Text(model, "id") == connection.Model;

        string? name = Text(model, "name") ?? Text(model, "model");
        return name != null && string.Equals(WithTag(name), WithTag(connection.Model), StringComparison.OrdinalIgnoreCase);
    }

    private static string WithTag(string model) =>
        model.LastIndexOf(':') > model.LastIndexOf('/') ? model : model + ":latest";

    private static string? Text(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var member) &&
        member.ValueKind == JsonValueKind.String ? member.GetString() : null;
}
