using System.Text.Json;

namespace RdpManager.Core;

public enum WorkspaceHostKind { Main, Floating, Detached }

public sealed record WorkspaceWindowBounds(int X, int Y, int Width, int Height);

public sealed record WorkspaceHost(WorkspaceHostKind Kind, Guid[] Left, Guid[] Right, double Split,
    WorkspaceWindowBounds? Bounds = null);

public sealed record WorkspaceLayout(WorkspaceHost[] Hosts);

public sealed class WorkspaceLayoutStore(string path)
{
    private readonly string _path = Path.GetFullPath(path);

    public WorkspaceLayout? Load()
    {
        try
        {
            using var input = File.OpenRead(_path);
            return Validate(JsonSerializer.Deserialize<WorkspaceLayout>(input, ProfileStore.JsonOptions));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException ex) { throw new InvalidDataException("作業配置の JSON 形式が正しくありません。", ex); }
    }

    public void Save(WorkspaceLayout layout) => ProfileStore.WriteAtomically(_path, Validate(layout));

    private static WorkspaceLayout Validate(WorkspaceLayout? layout)
    {
        if (layout?.Hosts is not { Length: > 0 } hosts || hosts.Any(host => host is null ||
            !Enum.IsDefined(host.Kind) || host.Left is null || host.Right is null ||
            (host.Left.Length + host.Right.Length) == 0 || !double.IsFinite(host.Split) || host.Split is < 0 or > 1 ||
            (host.Kind != WorkspaceHostKind.Main && host.Bounds is not { Width: > 0 and <= 32768, Height: > 0 and <= 32768 }) ||
            (host.Kind == WorkspaceHostKind.Detached && (host.Left.Length != 1 || host.Right.Length != 0))) ||
            hosts.Count(host => host.Kind == WorkspaceHostKind.Main) > 1)
            throw new InvalidDataException("作業配置に無効な項目があります。");
        var used = new HashSet<Guid>();
        if (hosts.SelectMany(host => host.Left.Concat(host.Right)).Any(id => id == Guid.Empty || !used.Add(id)))
            throw new InvalidDataException("作業配置の接続先が空欄または重複しています。");
        return layout;
    }
}
