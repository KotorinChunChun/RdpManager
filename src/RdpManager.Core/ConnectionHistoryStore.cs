using System.Text.Json;

namespace RdpManager.Core;

public sealed record ConnectionHistoryEntry(Guid ProfileId, DateTimeOffset When, string Action, string Detail);

public sealed class ConnectionHistoryStore(string path)
{
    private const int MaximumEntries = 1000;
    private readonly object _gate = new();

    public IReadOnlyList<ConnectionHistoryEntry> ForProfile(Guid id)
    {
        lock (_gate)
            return Read().Where(entry => entry.ProfileId == id).Take(80).ToArray();
    }

    public ConnectionHistoryEntry? LatestFailure(Guid id)
    {
        lock (_gate)
            return Read().FirstOrDefault(entry => entry.ProfileId == id && entry.Action is
                "接続失敗" or "接続中断" or "通信断" or "認証失敗" or "アカウントロック" or "再起動後の接続待ち終了");
    }

    public void Add(ConnectionHistoryEntry entry)
    {
        lock (_gate)
            ProfileStore.WriteAtomically(path, Read().Prepend(entry).Take(MaximumEntries).ToArray());
    }

    private ConnectionHistoryEntry[] Read()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<ConnectionHistoryEntry[]>(stream, ProfileStore.JsonOptions) is { } entries &&
                entries.All(entry => entry is { Action: not null, Detail: not null })
                ? entries : throw new InvalidDataException("接続履歴の形式を確認してください。");
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (JsonException ex) { throw new InvalidDataException("接続履歴を読み込めません。", ex); }
    }
}
