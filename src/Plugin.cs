using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DualSub;

public sealed class Settings : BasePluginConfiguration
{
    public string BazarrUrl { get; set; } = "";
    public string BazarrKey { get; set; } = "";
    public string PreferredTranslator { get; set; } = "pc";
    public TranslationProfile Computer { get; set; } = new();
    public TranslationProfile OllamaServer { get; set; } = new();
    public TranslationProfile OpenAI { get; set; } = new() { Address = Providers.OpenAIBase, Protocol = "compatible" };
    // The first build stored one endpoint. Preserve it in its corresponding profile.
    public string TranslationUrl { get; set; } = "";
    public string TranslationModel { get; set; } = "";
    public string TranslationType { get; set; } = "ollama";
    public string TranslationKey { get; set; } = "";

    public TranslationProfile Profile(string id) => id switch {
        "pc" => Computer, "server" => OllamaServer, _ when Providers.IsOpenAI(id) => OpenAI,
        _ => throw new UserMessage("Ukendt oversættelsestjeneste.")
    };

    public string DisplayProvider(string id) => id == "openai" ? OpenAI.Model switch {
        "" or "gpt-5.6-luna" => "openai-luna",
        "gpt-6.2-sol" => "openai-sol",
        _ => id
    } : id;

    public ProviderChoice[] Choices()
    {
        var ids = DisplayProvider("openai") == "openai" ? Providers.Ids.Append("openai") : Providers.Ids;
        return ids.Select(id => new ProviderChoice(id, Profile(id).Connect(id) != null,
            OpenAiPricing.ForProvider(id)?.EstimateUsdPer100Cues)).ToArray();
    }

    public void ImportLegacy()
    {
        if (string.IsNullOrWhiteSpace(TranslationUrl) || !Providers.IsAddress(TranslationUrl)) return;
        string address = TranslationUrl.TrimEnd('/');
        string id = TranslationType != "compatible" ? "server" : address == Providers.OpenAIBase ? "openai" : "pc";
        var profile = Profile(id);
        if (profile.Model.Length == 0)
        {
            profile.Address = address;
            profile.Model = TranslationModel;
            profile.Key = TranslationKey;
            profile.Protocol = id == "server" ? "ollama" : "compatible";
            PreferredTranslator = id;
        }
        TranslationUrl = TranslationKey = TranslationModel = "";
    }
}

public sealed class Plugin : BasePlugin<Settings>, IHasWebPages
{
    public Plugin(IApplicationPaths paths, IXmlSerializer xml) : base(paths, xml)
    {
        Instance = this;
        Configuration.ImportLegacy();
    }
    public static Plugin Instance { get; private set; } = null!;
    public override string Name => "DualSub";
    public override string Description => "Danske, vietnamesiske og engelske undertekster til film og afsnit.";
    public override Guid Id => new("8f96fc82-797d-4188-abc2-48ab7decbf59");
    public IEnumerable<PluginPageInfo> GetPages() => [new() {
        Name = "dualsub", EmbeddedResourcePath = "Jellyfin.Plugin.DualSub.Web.settings.html"
    }];
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost app)
    {
        services.AddSingleton<Jobs>();
        services.AddSingleton<SubtitleLayouts>();
        services.AddSingleton(provider => new ApiUsageHistory(provider.GetRequiredService<IApplicationPaths>().DataPath,
            error => provider.GetRequiredService<ILogger<ApiUsageHistory>>()
                .LogWarning(error, "DualSub could not persist OpenAI usage")));
        services.AddSingleton<TranslationStatus>();
        services.AddSingleton<SubtitleLookup>();
        services.AddHostedService(provider => provider.GetRequiredService<SubtitleLookup>());
        services.AddHostedService<WebButton>();
    }
}

public sealed class WebButton(ILogger<WebButton> log) : IHostedService
{
    public sealed class Index { public string Contents { get; set; } = ""; }
    public static bool Registered { get; private set; }
    public Task StartAsync(CancellationToken ct)
    {
        try
        {
            const string assemblyName = "Jellyfin.Plugin.FileTransformation";
            var dependency = AssemblyLoadContext.All.SelectMany(c => c.Assemblies).FirstOrDefault(a => a.GetName().Name == assemblyName);
            var register = dependency?.GetType(assemblyName + ".PluginInterface")?.GetMethod("RegisterTransformation");
            var parse = register?.GetParameters()[0].ParameterType.GetMethod("Parse", [typeof(string)]);
            if (register == null || parse == null) throw new InvalidOperationException("Install a compatible File Transformation plugin.");
            var json = JsonSerializer.Serialize(new { id = Plugin.Instance.Id, fileNamePattern = "index.html",
                callbackAssembly = typeof(WebButton).Assembly.FullName, callbackClass = typeof(WebButton).FullName,
                callbackMethod = nameof(Transform) });
            register.Invoke(null, [parse.Invoke(null, [json])]);
            Registered = true;
        }
        catch (Exception ex) { log.LogWarning(ex, "DualSub web button could not be registered"); }
        return Task.CompletedTask;
    }

    public static string Transform(Index index)
    {
        var html = index.Contents;
        int end = html.LastIndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (end < 0 || html.Contains("data-dualsub-assets", StringComparison.Ordinal)) return html;
        var version = typeof(WebButton).Assembly.GetName().Version;
        return html.Insert(end, $"""<link data-dualsub-assets rel="stylesheet" href="../DualSub/assets/style.css?v={version}"><script defer src="../DualSub/assets/app.js?v={version}"></script>""");
    }
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
