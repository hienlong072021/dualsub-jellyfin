using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.DualSub;

public record ResumeChoice(string Provider, string Source, bool RestartRequired = false);

internal sealed record SavedTranslation(string Provider, string Source, string Video,
    string Targets, Guid Run, bool Fresh, string? Track, int Seconds, bool Retranslate = false, ApiSpend? Spend = null,
    string?[]? Models = null, string? TimingReference = null)
{
    [JsonIgnore]
    public ResumeChoice Choice => new(Provider, Source);
    [JsonIgnore]
    public string?[]? UsedModels => Models ?? (Seconds > 0 || Spend != null ? [null] : null);

    public static string ForVideo(string path)
    {
        var file = new FileInfo(path);
        return Hash($"{file.FullName}\n{file.Length}\n{file.LastWriteTimeUtc.Ticks}");
    }

    public static string ForTrack(SubtitleTrack track) =>
        Hash(JsonSerializer.Serialize(track.Cues));

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

internal sealed class TranslationResumeStore(string cacheRoot)
{
    private readonly string folder = Path.Combine(cacheRoot, "DualSub", "resumes-v1");

    private string FilePath(Guid id, SubtitleMode mode) =>
        Path.Combine(folder, id.ToString("N") + (mode switch {
            SubtitleMode.Danish => ".da.json",
            SubtitleMode.EnglishVietnamese => ".en-vi.json",
            SubtitleMode.English => ".en.json",
            _ => ".dual.json"
        }));

    public TranslationBatches Batches(SavedTranslation saved) =>
        new(Path.Combine(cacheRoot, "DualSub", "batches-v1", saved.Run.ToString("N")), !saved.Fresh);

    public SavedTranslation? Read(Guid id, SubtitleMode mode, string? videoPath)
    {
        string path = FilePath(id, mode);
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(path)) return null;
        try
        {
            var saved = JsonSerializer.Deserialize<SavedTranslation>(File.ReadAllText(path));
            return saved is { Seconds: >= 0 } && saved.Run != Guid.Empty && Providers.IsKnown(saved.Provider) &&
                !string.IsNullOrWhiteSpace(saved.Source) && saved.Video == SavedTranslation.ForVideo(videoPath)
                ? saved : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    public void Save(Guid id, SubtitleMode mode, SavedTranslation saved)
    {
        Directory.CreateDirectory(folder);
        string path = FilePath(id, mode);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(saved));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    public void Clear(Guid id, SubtitleMode mode) => File.Delete(FilePath(id, mode));
}
