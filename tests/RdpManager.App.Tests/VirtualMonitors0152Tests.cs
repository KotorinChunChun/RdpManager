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

    private static void VerifyGridAndDestinations()
    {
        Rectangle[] offset = [new(0, 0, 800, 600), new(0, 600, 800, 600), new(800, 600, 800, 600),
            new(1600, 600, 800, 600), new(1600, 0, 800, 600)];
        Require(MonitorGeometry.Snap(offset, new HashSet<int> { 4 }, new Point(7, 8), 8, out bool both)
            == Point.Empty && both, "Two-edge snap at the tolerance boundary failed.");
        var layout = EmbeddedMonitorLayout.FromGeometry(MonitorGeometry.ArrangeGrid(
            Enumerable.Repeat(new Rectangle(0, 0, 800, 600), 4).ToArray(), 2), [true, true, true, true]);
        var left = new DesktopMonitor("left", new Rectangle(-1920, 0, 1920, 1080), false, 2);
        var right = new DesktopMonitor("right", new Rectangle(0, 0, 1920, 1080), true, 1);
        var upper = new DesktopMonitor("above", new Rectangle(-1920, -1080, 1920, 1080), false, 3);
        using var dialog = new FullScreenDestinationEditor([right, left, upper], [left, left, right, right],
            0, layout, new(800, 600), new ResolutionPresetStore());
        dialog.Show();
        dialog.Size = dialog.MinimumSize;
        dialog.PerformLayout();
        var field = ControlOf<NumericUpDown>(dialog, c => c.AccessibleName == "リモート画面の枚数");
        void Wheel(int delta) => field.GetType().GetMethod("OnMouseWheel",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(field, [new HandledMouseEventArgs(MouseButtons.None, 0, 0, 0, delta)]);
        Wheel(60);
        Require(field.Value == 4, "A fractional wheel step changed the count.");
        Wheel(60);
        Require(field.Value == 5, "One wheel step did not add exactly one screen.");
        Wheel(-120);
        Require(field.Value == 4, "Wheel down skipped a screen.");
        ButtonNamed(dialog, "画面を追加").PerformClick();
        ButtonNamed(dialog, "画面を追加").PerformClick();
        dialog.AssignAll(right);
        var tile = ButtonNamed(dialog, "モニター 1（主）");
        Require(tile.AccessibleDescription!.Contains("画面 5") && tile.Text.Length != 0 &&
            !tile.AutoEllipsis && tile.Width > 0 && tile.Height > 0, "Assigned screen summary missing.");
        var distribute = ButtonNamed(dialog, "位置で自動割り当て");
        var collect = ButtonNamed(dialog, "1枚に集約 ▼");
        Require(collect.Visible && distribute.Visible && collect.Right <= distribute.Left &&
            distribute.Right <= distribute.Parent!.ClientSize.Width, "Destination buttons are clipped.");
        distribute.PerformClick();
        ((Button)dialog.AcceptButton!).PerformClick();
        Require(dialog.LayoutResult is { } result && result.Monitors.Length == 6 &&
            result.Monitors[4].Location == new Point(0, 1200) &&
            result.Monitors[5].Location == new Point(800, 1200) &&
            result.ScreenIds.Take(4).SequenceEqual(layout.ScreenIds) &&
            dialog.Result.Distinct().Count() == 3, "Grid growth or display assignment failed.");
        Require(MonitorGeometry.AssignByPosition(layout.Monitors, [right.Bounds, left.Bounds])
            .SequenceEqual(new[] { 1, 0, 1, 0 }), "Physical monitor order overrode geometry.");
        Console.WriteLine($"PASS grid 2x2 + 2, wheel, snap, assignment at {dialog.DeviceDpi} dpi");
    }

    private static void VerifyVirtualMonitors0152()
    {
        VerifyConnectionProgress();
        VerifyGridAndDestinations();
        const int maximum = VirtualMonitorLimits.MaximumCount;
        Require(maximum == 15, "The embedded connection must accept at most fifteen screens.");
        var dimensions = Enumerable.Range(0, maximum).Select(index =>
            new Rectangle(0, 0, index % 2 == 0 ? 1024 : 720, index % 3 == 0 ? 900 : 600)).ToArray();
        for (int count = 1; count <= maximum; count++)
        {
            Rectangle[] grid = MonitorGeometry.ArrangeGrid(dimensions[..count], (count + 1) / 2);
            Require(MonitorGeometry.IsValid(grid), $"Grid with {count} mixed-size screens was invalid.");
            var grids = MonitorGridPicker.Choices(dimensions[..count], Enumerable.Repeat(true, count).ToArray());
            Require(grids.Length == count && grids.All(choice => choice.Error is null &&
                choice.Geometry.Select(screen => screen.Size).SequenceEqual(dimensions[..count].Select(screen => screen.Size))),
                $"Not every mixed-size grid option preserved size and connectivity at {count} screens.");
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
        var extra = MonitorGeometry.ArrangeGrid(dimensions.Append(new Rectangle(0, 0, 800, 600)).ToArray(), 4);
        try
        {
            _ = EmbeddedMonitorLayout.FromGeometry(extra, new bool[maximum + 1]);
            throw new InvalidOperationException("A sixteenth embedded screen was accepted.");
        }
        catch (InvalidDataException error) { Require(error.Message.Contains("15枚"), "The new limit was not explained."); }

        var standard = MonitorSelection.FromSelectedIds(string.Join(",", Enumerable.Range(0, 16)));
        var nativeOutputs = extra.Select((bounds, index) => new MonitorDisplay($"Fixture {index}")).ToArray();
        new Profile { Name = "Standard by ID", Host = "fixture.invalid", Monitors = standard }.Validate();
        new Profile { Name = "Standard by name", Host = "fixture.invalid",
            Monitors = new(MonitorMode.Selected, Displays: nativeOutputs,
                Positions: extra.Select(bounds => new MonitorPosition(bounds.X, bounds.Y)).ToArray()) }.Validate();
        try
        {
            _ = MonitorSelection.FromSelectedIds(string.Join(",", Enumerable.Range(0, 17)));
            throw new InvalidOperationException("A seventeenth standard RDP monitor was accepted.");
        }
        catch (InvalidDataException) { }

        var savedDevelopmentLayout = new MonitorSelection(MonitorMode.EmbeddedDual, Layout: new(
            extra.Select(bounds => new RemoteMonitor(bounds.X, bounds.Y, new(bounds.Width, bounds.Height))).ToArray(),
            Enumerable.Repeat("fixture", extra.Length).ToArray()));
        new Profile { Name = "Saved development layout", Host = "fixture.invalid", Monitors = savedDevelopmentLayout }.Validate();
        try
        {
            _ = EmbeddedMonitorLayout.FromSession(savedDevelopmentLayout, new Size(800, 600), null, []);
            throw new InvalidOperationException("A stored sixteen-screen layout reached the embedded connection.");
        }
        catch (InvalidDataException error) { Require(error.Message.Contains("15枚"), "The saved layout has no recovery guidance."); }

        Rectangle[] adjacent = [new(0, 0, 800, 600), new(800, 0, 1024, 768)];
        Require(MonitorGeometry.Snap(adjacent, new HashSet<int> { 1 }, new Point(4, 4), 10) == Point.Empty &&
            MonitorGeometry.Snap(adjacent, new HashSet<int> { 1 }, new Point(220, 60), 10) == new Point(220, 60),
            "Snapping did not align nearby edges or moved a distant screen.");
        Rectangle[] group = [new(0, 100, 800, 900), new(800, 0, 500, 600),
            new(820, 600, 700, 600), new(1300, 0, 500, 600)];
        var selected = new HashSet<int> { 1, 3 };
        Require(MonitorGeometry.Snap(group, selected, new Point(4, 5), 10) == Point.Empty,
            "A multi-screen drag failed to snap each axis to a different stationary screen.");
        Rectangle[] moved = MonitorGeometry.Translate(group, selected, new Point(21, 33));
        Require(moved[0] == group[0] && moved[2] == group[2] && moved[3].Left - moved[1].Left == 500 &&
            moved[1].Location == new Point(821, 33), "The selected screens did not translate as one rigid group.");
        Require(ResolutionPresetStore.DefaultLabels[new ResolutionPreset(8192, 8192)] == "RDP規格上限" &&
            ResolutionPresetStore.DefaultSizes.Contains(new ResolutionPreset(8192, 4096)),
            "The specification limit and usable fallback are not represented as presets.");
        var local = new DesktopMonitor("fixture", new Rectangle(0, 0, 1280, 800), true, 1);
        using var editor = new FullScreenDestinationEditor([local], [local], 0, null, new(800, 600), new ResolutionPresetStore());
        _ = editor.Handle;
        editor.PerformLayout();
        var countField = ControlOf<NumericUpDown>(editor, field => field.AccessibleName == "リモート画面の枚数");
        countField.Value = maximum;
        _ = ButtonNamed(editor, "格子状に整列 ▼");
        var choices = MonitorGridPicker.Choices(Enumerable.Repeat(new Rectangle(0, 0, 1920, 1080), maximum).ToArray(),
            Enumerable.Repeat(true, maximum).ToArray());
        Require(choices.Length == maximum && choices[3].Rows == 4 && choices[3].Error is null &&
            choices[5].Rows == 3 && choices[5].Empty == 3 && choices[5].Error is not null,
            "Grid picker accepted a layout above the desktop area limit or lost valid choices.");
        using var recording = new FullScreenDestinationEditor([local], [local], 0, null, new(800, 600),
            new ResolutionPresetStore(), recordingActive: true);
        _ = recording.Handle;
        var recordingCount = ControlOf<NumericUpDown>(recording, field => field.AccessibleName == "リモート画面の枚数");
        recordingCount.Value = 4;
        Require(((Button)recording.AcceptButton!).Enabled, "A four-screen layout could not be selected while recording.");
        recordingCount.Value = 5;
        Require(!((Button)recording.AcceptButton!).Enabled, "An active recording did not block an unsupported fifth screen.");
        Require(countField.Maximum == maximum && !ButtonNamed(editor, "画面を追加").Enabled &&
            editor.FormBorderStyle == FormBorderStyle.Sizable,
            "The display configuration editor allowed the fifteenth screen to be exceeded.");
    }
}
