namespace Jellyfin.Plugin.DualSub;

public sealed class TranslationProfile
{
    public string Address { get; set; } = "";
    public string Model { get; set; } = "";
    public string Key { get; set; } = "";
    public string Protocol { get; set; } = "ollama";

    public TranslationProfile With(string id, ProfileEdit? edit)
    {
        if (edit == null) return this;
        string address = (edit.Address ?? Address).Trim().TrimEnd('/');
        string model = (edit.Model ?? Model).Trim();
        string protocol = id switch { "server" => "ollama", "openai" => "compatible", _ => edit.Protocol ?? Protocol };
        if (protocol is not ("ollama" or "compatible")) throw new UserMessage("Vælg Ollama eller LM Studio til computeren.");
        if (id == "openai")
        {
            if (address.Length > 0 && address != Providers.OpenAIBase) throw new UserMessage("OpenAI API bruger OpenAI's faste adresse.");
            address = Providers.OpenAIBase;
        }
        if (address.Length > 0 && !Providers.IsAddress(address)) throw new UserMessage("Skriv en HTTP- eller HTTPS-adresse til modelserveren.");
        if (model.Length > 200 || model.Any(char.IsControl)) throw new UserMessage("Kontrollér modelnavnet.");
        bool same = string.Equals(address, Address, StringComparison.Ordinal);
        string key = edit.Key?.Trim() ?? (same || id == "openai" ? Key : "");
        if (key.Any(char.IsControl)) throw new UserMessage("Kontrollér API-nøglen.");
        return new() { Address = address, Model = model, Key = key, Protocol = protocol };
    }

    public ModelConnection? Connect(string id)
    {
        bool openAI = Providers.IsOpenAI(id);
        string address = openAI ? Providers.OpenAIBase : Address;
        string model = OpenAiPricing.ForProvider(id)?.Model ?? Model;
        if (!Providers.IsAddress(address) || string.IsNullOrWhiteSpace(model) || (openAI && string.IsNullOrWhiteSpace(Key))) return null;
        bool ollama = id == "server" || (id == "pc" && Protocol == "ollama");
        var endpoint = new Uri(new Uri(address.TrimEnd('/') + "/"), ollama ? "api/chat" : "chat/completions");
        return new(id, endpoint, model, Key, ollama);
    }
}

public record ProfileEdit(string? Address, string? Model, string? Key, string? Protocol);
public record ModelConnection(string Id, Uri Endpoint, string Model, string Key, bool Ollama);
public record ProviderChoice(string Id, bool Configured, decimal? EstimateUsdPer100Cues = null);

public static class Providers
{
    public const string OpenAIBase = "https://api.openai.com/v1";
    public static readonly string[] Ids = ["pc", "server", "openai-luna", "openai-sol"];
    public static bool IsKnown(string id) => id == "openai" || Ids.Contains(id);
    public static bool IsOpenAI(string id) => id is "openai" or "openai-luna" or "openai-sol";
    public static string Name(string id) => id switch {
        "pc" => "Computer", "server" => "Ollama-server", "openai" => "OpenAI API",
        "openai-luna" => "GPT-5.6 Luna", "openai-sol" => "GPT-6.2 Sol",
        _ => throw new UserMessage("Ukendt oversættelsestjeneste.")
    };
    public static bool IsAddress(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is ("http" or "https") && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
}
