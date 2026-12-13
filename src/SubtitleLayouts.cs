using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DualSub;

public sealed class SubtitleLayouts(IApplicationPaths paths, ILogger<SubtitleLayouts> log)
{
    private readonly string folder = Path.Combine(paths.DataPath, "DualSub", "layouts");

    private string UserPath(Guid userId, SubtitleMode mode) =>
        Path.Combine(folder, userId.ToString("N") + (mode switch {
            SubtitleMode.Danish => ".da.json",
            SubtitleMode.EnglishVietnamese => ".en-vi.json",
            SubtitleMode.English => ".en.json",
            _ => ".json"
        }));

    public SubtitleLayout Read(Guid userId, SubtitleMode mode)
    {
        try
        {
            using var stream = new FileStream(UserPath(userId, mode), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return (JsonSerializer.Deserialize<SubtitleLayout>(stream) ?? new()).Validated(mode);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return mode == SubtitleMode.Dual ? new SubtitleLayout().Validated(mode) : Read(userId, SubtitleMode.Dual).Validated(mode);
        }
        catch (Exception ex) when (ex is JsonException or UserMessage)
        {
            log.LogWarning("DualSub could not read a saved subtitle layout. The built-in layout will be used.");
            return new SubtitleLayout().Validated(mode);
        }
    }

    public SubtitleLayout Save(Guid userId, SubtitleLayout value, SubtitleMode mode)
    {
        var layout = value.Validated(mode);
        Directory.CreateDirectory(folder);
        var destination = UserPath(userId, mode);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(stream, layout);
            File.Move(temp, destination, overwrite: true);
        }
        finally { File.Delete(temp); }
        return layout;
    }
}
