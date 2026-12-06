using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifyMonitorRecovery(string directory)
    {
        var left = new DesktopMonitor("DISPLAY225", new(-1920, 0, 1920, 1080), false, 1);
        var primary = new DesktopMonitor("DISPLAY226", new(0, 0, 1920, 1080), true, 2);
        var right = new DesktopMonitor("DISPLAY227", new(1920, 0, 1920, 1080), false, 3);
        DesktopMonitor[] outputs = [right, primary, left];
        string[] previous = ["DISPLAY354", "DISPLAY355"];
        MonitorPosition[] positions = [left.Position, right.Position];
        var selection = new MonitorSelection(MonitorMode.EmbeddedDual, Displays:
            [new(previous[0], new(1366, 768), false), new(previous[1], new(1280, 1024))], Positions: positions);

        var store = new ProfileStore(Path.Combine(directory, "monitor-recovery", "profiles.json"));
        store.Save([new Profile { Name = "Monitor recovery", Host = "fixture.invalid", Monitors = selection }]);
        var saved = store.Load().Single().Monitors;
        Require(saved.Matches(selection), "The saved monitor coordinates did not round-trip.");
        Require(DesktopMonitorMap.Resolve(previous, outputs, saved.Positions).SequenceEqual([left, right]),
            "Renumbering moved an assignment or covered the unassigned primary monitor.");
        Require(DesktopMonitorMap.Resolve([previous[0], primary.DeviceName], outputs).SequenceEqual([left, primary]),
            "A fallback displaced a still-present monitor.");
        Require(DesktopMonitorMap.Resolve(previous, outputs).SequenceEqual([primary, left]),
            "The legacy configuration failed to select two available monitors.");
        Require(DesktopMonitorMap.Resolve(previous, [primary], positions).SequenceEqual([primary, primary]),
            "An available display did not accept both remote screens.");
        Require(DesktopMonitorMap.Resolve([previous[0], previous[0]], outputs, [right.Position, right.Position])
                .SequenceEqual([right, right]), "An explicit shared destination was split.");

        var geometry = EmbeddedMonitorLayout.FromSession(saved, new(800, 600), null, [primary]);
        Require(geometry.Resolutions.SequenceEqual([new(1366, 768), new(1280, 1024)]) &&
            geometry.RatioLocks.SequenceEqual([false, true]), "Fewer local monitors changed remote resolutions or aspect settings.");

        var standard = new MonitorSelection(MonitorMode.Selected, Displays:
            [new(previous[0]), new(previous[1])], Positions: positions);
        Require(DesktopMonitorMap.ResolveStandard(standard, outputs).SequenceEqual([left, primary]),
            "The standard RDP fallback did not form a contiguous selection.");
        var exact = new MonitorSelection(MonitorMode.Selected, Displays: [new(left.DeviceName), new(right.DeviceName)]);
        Require(!DesktopMonitorMap.IsContiguous(DesktopMonitorMap.ResolveStandard(exact, outputs)),
            "An explicitly selected noncontiguous set was silently changed.");
        string configuration = OfficialRdpLaunch.MakeConfiguration(
            new Profile { Name = "Monitor recovery", Host = "fixture.invalid", Monitors = standard }, [primary]);
        Require(configuration.Contains("selectedmonitors:s:0\r\n", StringComparison.Ordinal),
            "The generated standard RDP request failed to recover to the remaining display.");
        var legacyIds = MonitorSelection.FromSelectedIds("9,8");
        Require(DesktopMonitorMap.ResolveStandard(legacyIds, [primary]).SequenceEqual([primary]),
            "Imported numeric selections did not recover from obsolete IDs.");
        Console.WriteLine("PASS Monitor recovery: persisted placement, RDP renumbering, legacy settings, and fewer local screens.");
    }
}
