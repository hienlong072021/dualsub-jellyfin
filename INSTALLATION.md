# Install DualSub 1.9.20

You need administrator access to Jellyfin Server 12.4 and access to its plugin directory. Use a File Transformation build for Jellyfin ABI 12.4.0.0. DualSub was tested with [File Transformation 3.0.3.0](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation/releases/tag/3.0.3.0).

## Install the plugin

1. Install File Transformation using the [upstream instructions](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation#installation).
2. Download `DualSub-1.9.20-Jellyfin-12.4.zip` from the DualSub release. Open Jellyfin's server data directory and find its `plugins` folder. For Docker, use the directory mounted as Jellyfin's persistent data on the host. See [Jellyfin's plugin guide](https://jellyfin.org/docs/general/server/plugins/) for platform-specific locations.
3. Create `plugins/DualSub` and extract the ZIP contents directly into it. The DLL and `meta.json` should sit in the same folder.
4. Restart Jellyfin. In **Dashboard → Plugins → DualSub**, check the web button status, then reload Jellyfin Web.
5. Give users who create tracks the Jellyfin permission to manage subtitles. Jellyfin needs read access to the video and write access to its folder to save the generated file.

## Verify with two existing subtitles

1. Open a film with both Danish and Vietnamese text tracks and select **Dual-sub → Dansk + vietnamesisk**.
2. Select **Tjek timing** to review a preview if DualSub asks for timing confirmation. The **Gem undertekster** button saves the generated track.
3. In Jellyfin's subtitle menu, select **Dansk og vietnamesisk**. If the film is already playing in another client, reopen it to refresh the subtitle list.

You can also use **Engelsk + vietnamesisk**, **Kun dansk**, or **Kun engelsk**. A Jellyfin client needs external ASS support to render the combined track with both languages in the intended positions.

## Optional translation setup

From **Dashboard → Plugins → DualSub**, choose a provider.

- **Computer** uses Ollama or LM Studio running on a machine that your Jellyfin server can reach. Enter the model name and server address. The address for LM Studio typically ends in `/v1`.
- **Ollama-server** uses an Ollama server on your NAS or another host. Enter its address and the exact installed model name.
- **OpenAI API** uses your own API key. Select one of the model presets or supply a model ID with structured-output support. Usage is [billed separately from ChatGPT](https://help.openai.com/en/articles/9039756-managing-billing-for-chatgpt-and-the-api-platform).

Save the settings. **Klar** in the provider selector means the selected model is reachable. Try a short item with one missing language to verify translation quality before processing a season.

## Troubleshooting

- If the button is missing, verify File Transformation is active, confirm DualSub loaded in the server's plugin list, and reload Jellyfin Web.
- If the model is unavailable, check the exact model name and reachability from the machine or container that runs Jellyfin.
- If saving fails, verify that Jellyfin can write to the folder containing the video.
