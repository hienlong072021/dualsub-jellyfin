using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.DualSub;

public sealed record ApiUsageSummary(ApiSpend Total, ApiSpend ThisMonth, DateTimeOffset? Since, bool PendingSave);

public sealed class ApiUsageHistory(string dataPath, Action<Exception>? reportStorageError = null)
{
    private static readonly ApiSpend Empty = new(0, 0, 0);
    private readonly string folder = Path.Combine(dataPath, "DualSub");
    private readonly object gate = new();
    private UsageData? data;
    private bool loaded;
    private bool dirty;

    private sealed record UsageData(DateTimeOffset Since, ApiSpend Total, Dictionary<string, ApiSpend> Months);
    private string FilePath => Path.Combine(folder, "api-usage.json");

    public void Record(decimal? charge, DateTimeOffset time)
    {
        lock (gate)
        {
            try
            {
                Load();
                var current = data ?? new UsageData(time, Empty, []);
                string month = Month(time);
                current.Months[month] = current.Months.GetValueOrDefault(month, Empty).Add(charge);
                data = current with { Total = current.Total.Add(charge) };
                dirty = true;
                TrySave();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                reportStorageError?.Invoke(ex);
            }
        }
    }

    public ApiUsageSummary Snapshot(DateTimeOffset time)
    {
        lock (gate)
        {
            Load();
            TrySave();
            return new(data?.Total ?? Empty, data?.Months.GetValueOrDefault(Month(time), Empty) ?? Empty,
                data?.Since, dirty);
        }
    }

    private static string Month(DateTimeOffset time) => time.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private void Load()
    {
        if (loaded) return;
        try
        {
            using var stream = File.OpenRead(FilePath);
            var saved = JsonSerializer.Deserialize<UsageData>(stream);
            if (saved?.Total == null || saved.Months == null) throw new JsonException("DualSub usage history is incomplete.");
            data = saved;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        loaded = true;
    }

    private void TrySave()
    {
        if (!dirty) return;
        string temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(folder);
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                {
                    JsonSerializer.Serialize(stream, data);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, FilePath, overwrite: true);
                dirty = false;
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reportStorageError?.Invoke(ex);
        }
    }
}
