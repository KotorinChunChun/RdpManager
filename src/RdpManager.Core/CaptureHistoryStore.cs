using System.Text.Json;

namespace RdpManager.Core;

public sealed record CaptureHistoryEntry(string Path, DateTimeOffset Captured, string Title, string Screens, bool IsRecording,
    byte[]? PreviewPng);

public sealed class CaptureHistoryStore(string directory)
{
    private readonly object _gate = new();

    public CaptureHistoryEntry[] Load(Guid profile)
    {
        lock (_gate)
            return Read(profile);
    }

    public void Add(Guid profile, CaptureHistoryEntry[] entries)
    {
        if (entries.Length == 0) return;
        lock (_gate)
        {
            CaptureHistoryEntry[] combined = entries.Concat(Read(profile))
                .DistinctBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(entry => entry.Captured).ToArray();
            ProfileStore.WriteAtomically(FileFor(profile), combined);
        }
    }

    private string FileFor(Guid id) => Path.Combine(directory, $"{id:N}.json");

    private const long MaximumHistoryBytes = 32L * 1024 * 1024;

    private CaptureHistoryEntry[] Read(Guid profile)
    {
        try
        {
            using var input = File.OpenRead(FileFor(profile));
            if (input.Length > MaximumHistoryBytes)
                throw new IOException("撮影履歴のサイズ上限を超えています。");
            return JsonSerializer.Deserialize<CaptureHistoryEntry[]>(input, ProfileStore.JsonOptions)?
                .Where(entry => entry is not null && CapturePathSafety.IsAllowedCaptureFile(entry.Path, entry.IsRecording))
                .ToArray() ?? [];
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (JsonException ex) { throw new IOException("撮影履歴を読み込めません。", ex); }
    }
}
