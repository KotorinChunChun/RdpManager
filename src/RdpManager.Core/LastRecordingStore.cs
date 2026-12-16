using System.Text.Json;

namespace RdpManager.Core;

public sealed class LastRecordingStore(string directory)
{
    private sealed record Completed(int Part, string[] Files, long? Started = null, string? RecordingId = null);
    private readonly object _gate = new();

    public string[] ExistingFiles(Guid profile)
    {
        lock (_gate)
            return Read(profile)?.Files.Where(File.Exists).ToArray() ?? [];
    }

    public string? ExistingFolder(Guid profile)
    {
        lock (_gate)
        {
            string? folder = Path.GetDirectoryName(Read(profile)?.Files[0]);
            return Directory.Exists(folder) ? folder : null;
        }
    }

    public void Save(Guid profile, int part, string[] files, long? started = null, string? recordingId = null)
    {
        if (files.Length == 0) return;
        lock (_gate)
        {
            var prior = Read(profile);
            if (prior is { Started: long priorStart } && started is long currentStart)
            {
                if (priorStart > currentStart ||
                    priorStart == currentStart && prior.RecordingId == recordingId && prior.Part > part) return;
            }
            else if (prior is { Started: null } && started is null && prior.Part > part &&
                string.Equals(Path.GetDirectoryName(prior.Files[0]), Path.GetDirectoryName(files[0]), StringComparison.OrdinalIgnoreCase))
                return;
            ProfileStore.WriteAtomically(FileFor(profile), new Completed(part, files, started, recordingId));
        }
    }

    private string FileFor(Guid id) => Path.Combine(directory, $"{id:N}.json");

    private const long MaximumIndexBytes = 2L * 1024 * 1024;

    private Completed? Read(Guid profile)
    {
        try
        {
            using var input = File.OpenRead(FileFor(profile));
            if (input.Length > MaximumIndexBytes)
                return null;
            var entry = JsonSerializer.Deserialize<Completed>(input, ProfileStore.JsonOptions);
            return entry?.Files is { Length: > 0 } files &&
                files.All(file => CapturePathSafety.IsAllowedCaptureFile(file, isRecording: true))
                ? entry : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
