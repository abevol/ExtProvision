using System.Text.Json;
using ExtProvision.Core.Models;

namespace ExtProvision.Core.Storage;

/// <summary>
/// 本地“停用”扩展暂存状态库（与彻底删除区隔，确保停用后可按原模式与来源还原启用）。
/// </summary>
public sealed class DisabledStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly AppPaths _paths;

    public DisabledStateStore(AppPaths paths)
    {
        _paths = paths;
    }

    public IReadOnlyList<DisabledEntryRecord> GetForBrowser(string browserId)
    {
        return LoadAll()
            .Where(r => string.Equals(r.BrowserId, browserId, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public DisabledEntryRecord? Find(string browserId, string extensionId)
    {
        return LoadAll().FirstOrDefault(r =>
            string.Equals(r.BrowserId, browserId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase));
    }

    public void SaveDisabled(DisabledEntryRecord record)
    {
        var all = LoadAll().ToList();
        all.RemoveAll(r =>
            string.Equals(r.BrowserId, record.BrowserId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.ExtensionId, record.ExtensionId, StringComparison.OrdinalIgnoreCase));
        all.Add(record);
        Persist(all);
    }

    public bool Remove(string browserId, string extensionId)
    {
        var all = LoadAll().ToList();
        int removed = all.RemoveAll(r =>
            string.Equals(r.BrowserId, browserId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            Persist(all);
            return true;
        }
        return false;
    }

    private List<DisabledEntryRecord> LoadAll()
    {
        if (!File.Exists(_paths.DisabledStateFile))
        {
            return new List<DisabledEntryRecord>();
        }

        try
        {
            var json = File.ReadAllText(_paths.DisabledStateFile);
            return JsonSerializer.Deserialize<List<DisabledEntryRecord>>(json, JsonOptions) ?? new List<DisabledEntryRecord>();
        }
        catch
        {
            return new List<DisabledEntryRecord>();
        }
    }

    private void Persist(List<DisabledEntryRecord> entries)
    {
        _paths.EnsureUserDirectories();
        File.WriteAllText(_paths.DisabledStateFile, JsonSerializer.Serialize(entries, JsonOptions));
    }
}
