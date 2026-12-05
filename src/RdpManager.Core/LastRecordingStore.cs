using System.Text.Json;

namespace RdpManager.Core;

public sealed class LastRecordingStore(string directory)
{
    private sealed record Completed(int Part, string[] Files);
    private readonly object _gate = new();

    public string[] ExistingFiles(Guid profile)
    {
        lock (_gate)
            return Read(profile)?.Files.Where(File.Exists).ToArray() ?? [];
    }

    public void Save(Guid profile, int part, string[] files)
    {
        if (files.Length == 0) return;
        lock (_gate)
        {
            var prior = Read(profile);
            if (prior is not null && prior.Part > part &&
                string.Equals(Path.GetDirectoryName(prior.Files[0]), Path.GetDirectoryName(files[0]), StringComparison.OrdinalIgnoreCase))
                return;
            ProfileStore.WriteAtomically(FileFor(profile), new Completed(part, files));
        }
    }

    private string FileFor(Guid id) => Path.Combine(directory, $"{id:N}.json");

    private Completed? Read(Guid profile)
    {
        try
        {
            using var input = File.OpenRead(FileFor(profile));
            var entry = JsonSerializer.Deserialize<Completed>(input, ProfileStore.JsonOptions);
            return entry?.Files is { Length: > 0 } files && files.All(file => file is not null && Path.IsPathFullyQualified(file))
                ? entry : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
