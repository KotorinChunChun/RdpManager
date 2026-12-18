using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifyConnectionProgress()
    {
        var results = new List<string>();
        var progress = new RdpConnectionProgress(results.Add);
        progress.Receive("internal library line with private metadata");
        progress.Receive("RDPMANAGER_STAGE nla-started invalid");
        Require(results.Count == 0, "Unexpected diagnostic data reached the session report.");
        progress.Receive("RDPMANAGER_STAGE nla-started");
        Require(progress.DescribeWait(multipleMonitors: true) == "NLA認証の応答", "NLA stage was lost.");
        progress.Receive("RDPMANAGER_STAGE nla-exchange-completed");
        Require(progress.DescribeWait(multipleMonitors: true) == "認証交換後の接続の有効化", "Activation stage was lost.");
        progress.Receive("RDPMANAGER_STAGE activated");
        progress.Receive("RDPMANAGER_STAGE first-engine-image");
        Require(progress.DescribeWait(multipleMonitors: true) == "接続先からの画面構成の通知",
            "An image from the engine was mistaken for confirmation of the monitor layout.");
        progress.Receive("RDPMANAGER_STAGE monitor-layout-received 16");
        progress.Receive("RDPMANAGER_STAGE monitor-layout-matched");
        progress.Receive("RDPMANAGER_STAGE monitor-layout-matched");
        Require(results.Count(item => item.StartsWith("stage=monitor-layout-matched ", StringComparison.Ordinal)) == 1 &&
            results.Any(item => item.EndsWith(" monitors=16", StringComparison.Ordinal)) &&
            progress.DescribeWait(multipleMonitors: true) == "最初の画像の受信", "The confirmed layout did not advance the display stage.");
        progress.Receive("RDPMANAGER_STAGE post-logon-redraw-sent");
        Require(progress.DescribeWait(multipleMonitors: true) == "再描画を要求した後の最初の画像更新",
            "The initial wait did not distinguish a sent redraw request.");
        progress.Receive("RDPMANAGER_STAGE wire-fast-path-graphics");
        Require(progress.DescribeWait(multipleMonitors: true) == "受信した最初の画像更新の復号",
            "An incoming update was conflated with corruption or absence of wire graphics.");
        progress.Receive("RDPMANAGER_STAGE graphics-update-decoded");
        Require(progress.DescribeWait(multipleMonitors: true) == "復号した画像の内蔵エンジンからの出力",
            "Decoded graphics were conflated with delivery to the host view.");
        progress.Observe("frame-buffered");
        Require(progress.DescribeWait(multipleMonitors: true) == "本体での初回描画", "The paint stage was lost.");
    }

    private static void VerifyVirtualMonitors0152()
    {
        VerifyConnectionProgress();
        var dimensions = Enumerable.Range(0, 8).Select(index =>
            new Rectangle(0, 0, index % 2 == 0 ? 1024 : 720, index % 3 == 0 ? 900 : 600)).ToArray();
        for (int count = 1; count <= 8; count++)
        {
            Rectangle[] grid = MonitorGeometry.ArrangeGrid(dimensions[..count]);
            Require(MonitorGeometry.IsValid(grid), $"Grid with {count} mixed-size screens was invalid.");
            for (int primary = 0; primary < count; primary++)
            {
                var layout = EmbeddedMonitorLayout.FromGeometry(grid, Enumerable.Repeat(true, count).ToArray(), primaryIndex: primary);
                var transport = layout.TransportMonitors().ToArray();
                Require(transport[0] == new Rectangle(Point.Empty, dimensions[primary].Size) &&
                    layout.Resolutions.Select(size => new Size(size.Width, size.Height)).SequenceEqual(dimensions[..count].Select(screen => screen.Size)),
                    "Primary selection changed the logical dimensions or failed to reorder the transport.");
                var saved = layout.WithDestinations(Enumerable.Repeat("fixture", count).ToArray());
                Profile profile = new() { Name = "Fixture", Host = "fixture.invalid", Monitors = saved };
                profile.Validate();
                var reloaded = EmbeddedMonitorLayout.FromSession(saved, new Size(800, 600), null, []);
                Require(reloaded.PrimaryIndex == primary && reloaded.ScreenIds.SequenceEqual(layout.ScreenIds) &&
                    reloaded.Monitors.SequenceEqual(layout.Monitors), "Saved screen identity or primary did not survive.");
            }
        }
        try
        {
            var ninth = dimensions.Append(new Rectangle(0, 0, 800, 600)).ToArray();
            _ = EmbeddedMonitorLayout.FromGeometry(MonitorGeometry.ArrangeLine(ninth), new bool[9]);
            throw new InvalidOperationException("A ninth embedded screen was accepted.");
        }
        catch (InvalidDataException) { }

        Rectangle[] adjacent = [new(0, 0, 800, 600), new(800, 0, 1024, 768)];
        Require(MonitorGeometry.Snap(adjacent, 1, new Point(804, 4), 10) == new Point(800, 0) &&
            MonitorGeometry.Snap(adjacent, 1, new Point(1020, 60), 10) == new Point(1020, 60),
            "Snapping did not align nearby edges or moved a distant screen.");
        Require(ResolutionPresetStore.DefaultLabels[new ResolutionPreset(8192, 8192)] == "RDP規格上限" &&
            ResolutionPresetStore.DefaultSizes.Contains(new ResolutionPreset(8192, 4096)),
            "The specification limit and usable fallback are not represented as presets.");
        var local = new DesktopMonitor("fixture", new Rectangle(0, 0, 1280, 800), true, 1);
        using var editor = new FullScreenDestinationEditor([local], [local], 0, null, new(800, 600), new ResolutionPresetStore());
        _ = editor.Handle;
        editor.PerformLayout();
        var countField = ControlOf<NumericUpDown>(editor, field => field.AccessibleName == "リモート画面の枚数");
        countField.Value = 8;
        ButtonNamed(editor, "格子状に整列").PerformClick();
        Require(countField.Maximum == 8 && editor.FormBorderStyle == FormBorderStyle.Sizable,
            "The display configuration editor did not offer eight screens in a resizable window.");
    }
}
