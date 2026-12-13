using System.Text.Json;

namespace Jellyfin.Plugin.DualSub;

public sealed record ApiSpend(decimal Usd, int Reported, int Unreported)
{
    internal ApiSpend Add(decimal? charge) => charge.HasValue
        ? this with { Usd = Usd + charge.Value, Reported = Reported + 1 }
        : this with { Unreported = Unreported + 1 };
}

internal sealed record OpenAiPricing(string Model, string Effort, decimal Input, decimal CachedInput, decimal CacheWrite,
    decimal Output, decimal EstimateUsdPer100Cues)
{
    // OpenAI Standard text rates, checked 2026-11-25. The comparison uses the
    // subtitle benchmark for one new language with proofreading included.
    private static readonly OpenAiPricing Luna = new("gpt-5.6-luna", "none", .20m, .02m, .25m, 1.20m, .01m);
    private static readonly OpenAiPricing Sol = new("gpt-6.2-sol", "low", 2m, .10m, 2.50m, 10m, .092m);

    public static OpenAiPricing? ForProvider(string id) => id switch {
        "openai-luna" => Luna, "openai-sol" => Sol, _ => null
    };

    public static OpenAiPricing? ForConnection(ModelConnection connection) =>
        !Providers.IsOpenAI(connection.Id) ? null : connection.Model switch {
            "gpt-5.6-luna" => Luna, "gpt-6.2-sol" => Sol, _ => null
        };

    public decimal Estimate(int cues, int languages) => EstimateUsdPer100Cues * cues * languages / 100;

    public decimal? Charge(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object ||
            response.TryGetProperty("service_tier", out var tier) &&
                (tier.ValueKind != JsonValueKind.String || tier.GetString() != "default") ||
            !response.TryGetProperty("usage", out var usage) ||
            Tokens(usage, "prompt_tokens") is not { } prompt ||
            Tokens(usage, "completion_tokens") is not { } completion)
            return null;

        usage.TryGetProperty("prompt_tokens_details", out var details);
        int? cached = Tokens(details, "cached_tokens", optional: true);
        int? written = Tokens(details, "cache_write_tokens", optional: true);
        if (cached == null || written == null || (long)cached + written > prompt) return null;
        decimal multiplier = prompt > 272_000 ? 2 : 1;
        decimal outputMultiplier = prompt > 272_000 ? 1.5m : 1;
        decimal inputCharge = (prompt - cached.Value - written.Value) * Input
            + cached.Value * CachedInput + written.Value * CacheWrite;
        // completion_tokens already includes reasoning tokens.
        return (inputCharge * multiplier + completion * Output * outputMultiplier) / 1_000_000m;
    }

    private static int? Tokens(JsonElement element, string name, bool optional = false)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var token))
            return optional ? 0 : null;
        return token.ValueKind == JsonValueKind.Number && token.TryGetInt32(out int value) && value >= 0
            ? value : null;
    }
}
