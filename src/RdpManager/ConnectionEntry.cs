using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager;

internal sealed class SessionTile
{
    internal required nint Handle { get; init; }
    internal required uint ProcessId { get; init; }
    internal required string Caption { get; set; }
    internal Guid? ProfileId { get; set; }
    internal SessionWindow? Managed { get; init; }
    internal MonitorSelection Monitors { get; set; }
    internal WindowPlacement? PlacementBeforeActivation { get; set; }
    internal bool IsHosted { get; set; }
    internal bool DetachedByUser { get; set; }
    internal nint CurrentHandle => Managed is { IsHandleCreated: true } window ? window.Handle : Handle;
    internal bool IsMinimized => Managed is { } window
        ? window.Visible && window.WindowState == FormWindowState.Minimized
        : DesktopWindows.IsMinimized(Handle);
    internal bool IsAlive => Managed is { } window ? !window.IsDisposed : DesktopWindows.IsAlive(Handle, ProcessId);
    internal bool IsConnected => Managed?.HasConnection ?? IsAlive;
    internal string Status => IsMinimized ? "最小化中" : Managed?.Status ?? "接続中";
}

internal sealed record ConnectionEntry(Profile? Profile, SessionTile? Session)
{
    internal string Name => Profile?.Name ?? Session!.Caption;
    internal Profile? Target => Profile ?? Session?.Managed?.Target;
    internal string? Host => Target?.Host;
    internal bool? LanConnected { get; init; }
    internal bool LanReturnWaiting { get; init; }
    internal bool IsConnected => LanConnected == true || Session?.IsConnected == true;
    internal string Status => LanConnected switch
    {
        true => "画面共有中",
        false when LanReturnWaiting => "再接続待ち",
        false => "共有の承認待ち",
        _ => Session is { IsAlive: true } session ? session.Status : "未接続"
    };

    internal bool SameTarget(ConnectionEntry? other) => other is not null &&
        ((Session is not null && Session == other.Session) ||
         (Profile is { } profile && profile.Id == other.Profile?.Id && (Session is null || other.Session is null)));
}
