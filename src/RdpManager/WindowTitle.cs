namespace RdpManager;

internal static class WindowTitle
{
    public static string Create(string? screen = null)
    {
        var version = typeof(WindowTitle).Assembly.GetName().Version!;
        string product = $"RdpManager - ver {version.ToString(version.Revision > 0 ? 4 : 3)}";
        return string.IsNullOrWhiteSpace(screen) ? product : screen + " - " + product;
    }
}
