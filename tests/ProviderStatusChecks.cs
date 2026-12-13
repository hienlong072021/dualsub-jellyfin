using System.Net;
using System.Text;
using Jellyfin.Plugin.DualSub;

internal static class ProviderStatusChecks
{
    private sealed class MockModels : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Check(request.Method == HttpMethod.Get && request.Content == null, "a status check must only read model metadata");
            var (status, body) = request.RequestUri!.AbsoluteUri switch
            {
                "http://pc.test:11434/ollama/api/tags" => (HttpStatusCode.OK, """{"models":[{"name":"model:latest"}]}"""),
                "http://pc.test:1234/v1/models" => (HttpStatusCode.OK, """{"data":[{"id":"loaded"}]}"""),
                "http://nas.test:11434/api/tags" => (HttpStatusCode.ServiceUnavailable, "{}"),
                "http://offline.test:11434/api/tags" => throw new HttpRequestException("fixture"),
                "http://malformed.test:11434/api/tags" => (HttpStatusCode.OK, "<html>"),
                "https://api.openai.com/v1/models/model-a" => request.Headers.Authorization?.Parameter switch
                {
                    "good-key" => (HttpStatusCode.OK, """{"id":"model-a"}"""),
                    "limited-key" => (HttpStatusCode.TooManyRequests, "{}"),
                    _ => (HttpStatusCode.Unauthorized, "{}")
                },
                "https://api.openai.com/v1/models/gone" => (HttpStatusCode.NotFound, "{}"),
                "https://api.openai.com/v1/models/gpt-5.6-luna" => (HttpStatusCode.OK, """{"id":"gpt-5.6-luna"}"""),
                "https://api.openai.com/v1/models/gpt-6.2-sol" => (HttpStatusCode.NotFound, "{}"),
                _ => throw new Exception("unexpected probe route: " + request.RequestUri)
            };
            return Task.FromResult(new HttpResponseMessage(status) {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    public static async Task Run()
    {
        var handler = new MockModels();
        using var client = new HttpClient(handler);
        var checks = new TranslationStatus(client);
        var ollama = new TranslationProfile { Address = "http://pc.test:11434/ollama", Model = "model" }.Connect("pc")!;
        var compatible = new TranslationProfile {
            Address = "http://pc.test:1234/v1", Model = "loaded", Protocol = "compatible"
        }.Connect("pc")!;
        var nas = new TranslationProfile { Address = "http://nas.test:11434", Model = "nas-model" }.Connect("server")!;
        var openai = new TranslationProfile { Model = "model-a", Key = "good-key" }.Connect("openai")!;

        Check((await checks.Get("openai", null)).State == "setup" && handler.Calls == 0, "request for an unconfigured provider");
        var first = checks.Get("pc", ollama);
        Check(first == checks.Get("pc", ollama) && (await first).State == "ready", "probe cache or default Ollama tag");
        Check((await checks.Get("pc", ollama with { Model = "different" })).State == "missing", "changed model was not checked");
        Check((await checks.Get("pc", compatible)).State == "ready", "OpenAI-compatible computer endpoint");
        Check((await checks.Get("server", nas)).State == "unavailable", "unavailable Ollama server");
        Check((await checks.Get("server", nas with { Endpoint = new("http://offline.test:11434/api/chat") })).State == "unavailable", "offline endpoint");
        Check((await checks.Get("server", nas with { Endpoint = new("http://malformed.test:11434/api/chat") })).State == "unknown", "invalid model metadata");
        Check((await checks.Get("openai", openai)).State == "ready", "OpenAI model access");
        Check((await checks.Get("openai", openai with { Key = "wrong-key" })).State == "denied", "invalid credentials");
        Check((await checks.Get("openai", openai with { Key = "limited-key" })).State == "busy", "temporary limit");
        Check((await checks.Get("openai", openai with { Model = "gone" })).State == "missing", "missing OpenAI model");
        var profile = new TranslationProfile { Key = "good-key" };
        Check((await checks.Get("openai-luna", profile.Connect("openai-luna"))).State == "ready" &&
            (await checks.Get("openai-sol", profile.Connect("openai-sol"))).State == "missing",
            "cloud presets must probe their own model access");
        Check(handler.Calls == 12, "unexpected duplicate requests");
        Console.WriteLine("OK read-only model checks, profile changes, cached probes and unavailable services");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}
