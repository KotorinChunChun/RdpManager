using System.Text.Json;

namespace RdpManager.Core;

public sealed class SidebarWidthStore(string dataDirectory)
{
    public const int DefaultWidth = 190;
    private readonly string _path = Path.Combine(dataDirectory, "sidebar-width.json");

    public int Load()
    {
        try
        {
            using var input = File.OpenRead(_path);
            int width = JsonSerializer.Deserialize<int>(input);
            return width > 0 ? width : DefaultWidth;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return DefaultWidth;
        }
    }

    public void Save(int width) => ProfileStore.WriteAtomically(_path, width);
}
