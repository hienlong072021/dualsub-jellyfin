# DualSub for Jellyfin

DualSub lets people watch the same film with two subtitle languages on screen. It combines two existing text tracks into a single ASS subtitle track that Jellyfin can offer to compatible clients.

The current version supports Danish + Vietnamese, English + Vietnamese, Danish only, and selection of an existing English track. It works with films and series. You can preview timing, position each language, and apply your choices to multiple episodes. The Jellyfin Web controls are currently in Danish.

## Install

DualSub 1.9.20 targets **Jellyfin Server 12.4**. Install [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) to enable the button in Jellyfin Web. The tested File Transformation build is **3.0.3.0** for Jellyfin ABI 12.4.0.0.

Download `DualSub-1.9.20-Jellyfin-12.4.zip` from this repository's Releases page and follow the [installation guide](INSTALLATION.md). There is also a [Danish guide](INSTALLATION.da.txt).

For your first run, open a film with already available Danish and Vietnamese text subtitles. Select **Dual-sub** and **Dansk + vietnamesisk**. Review the timing if prompted, save the track, and select it in Jellyfin's subtitle menu.

## Subtitle sources and translation

- Existing text tracks embedded in the video or stored alongside it can be combined locally.
- Bazarr is optional and can look for missing subtitle tracks using your existing language profiles.
- Translation is optional. Configure Ollama, LM Studio, or OpenAI when you want to translate a missing track from an available text track.
- If you choose a translation provider, DualSub sends title and subtitle text to the configured endpoint. Ollama and LM Studio can run on your own hardware. OpenAI API requests use billing on the account associated with the API key.

## Build and test

Use the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0).

```sh
dotnet build src/DualSub.csproj -c Release
dotnet run --project tests/SyncChecks.csproj -c Release
```

For a manual install from source, place `Jellyfin.Plugin.DualSub.dll`, `Jellyfin.Plugin.DualSub.deps.json`, and `WebRtcVad.NET.dll` from the plugin build output in `plugins/DualSub` alongside the repository's `meta.json` and third-party notice.

If you report an issue, include the Jellyfin version, client, selected language mode and whether the subtitles are embedded or external. Use a short synthetic example when you can.

## License

DualSub is licensed under [GPL-3.0-only](LICENSE). The release carries the [WebRtcVad.NET and WebRTC notices](NOTICE-WebRtcVad.txt). File Transformation is installed separately from its upstream project.
