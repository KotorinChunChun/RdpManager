using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifyMonitorResolutionTools()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var monitors = Enumerable.Range(0, 4).Select(index =>
            new DesktopMonitor($"display-{index}", new Rectangle(index * 800, 0, 800, 600), index == 0, index + 1)).ToArray();
        ResolutionPreset[] original = [new(800, 600), new(900, 700), new(1000, 800), new(1200, 900)];
        var chosen = new ResolutionPreset(1024, 768);
        var selection = new MonitorSelection(MonitorMode.EmbeddedDual, Displays: monitors.Select((monitor, index) =>
            new MonitorDisplay(monitor.DeviceName, original[index])).ToArray());
        var profile = new Profile { Name = "解像度検証", Host = "127.0.0.1", Monitors = selection };
        var store = new ResolutionPresetStore();
        store.SaveChoices(store.List(), [chosen], favoritesOnly: true);
        using var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { }, store,
            preferences: () => new GlobalPreferences { ConfirmResolutionReconnect = true })
        {
            MinimumSize = Size.Empty, ClientSize = new Size(1800, 500)
        };
        typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
        var layout = EmbeddedMonitorLayout.FromSession(selection, new Size(640, 480), null, monitors);
        var view = new DualMonitorView(layout);
        window.DesktopDropArea.Controls.Add(view);
        typeof(SessionWindow).GetField("_dualView", flags)!.SetValue(window, view);
        typeof(SessionWindow).GetProperty("HasConnection", flags)!.SetValue(window, true);
        typeof(SessionWindow).GetMethod("UpdateDualDesktopSize", flags)!.Invoke(window, null);
        typeof(SessionWindow).GetMethod("SetStatus", flags)!.Invoke(window, ["接続中", null, false]);
        // Top-level forms are clamped to the current screen, so host the session to test widths beyond a narrow display.
        using var host = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Size = new Size(400, 300) };
        window.TopLevel = false;
        host.Controls.Add(window);
        host.Show();
        window.CreateControl();
        window.Show();
        window.PerformLayout();
        var toolbar = ControlOf<SessionToolRow>(window);
        var destination = ButtonNamed(toolbar, "画面構成・表示先");
        Require(destination.Visible && destination.Enabled && toolbar.ClientRectangle.Contains(destination.Bounds),
            "The fullscreen destination command did not appear in the toolbar.");
        var folded = ButtonNamed(toolbar, "解像度");
        // Derive the wide case from the toolbar's own expanded width so added commands do not silently turn it
        // into a folded one. A centered full-screen pin needs the whole command set to fit on either side of it.
        const int pinWidth = 150;
        ResizeWindow(1800);
        int wideWidth = window.ClientSize.Width - toolbar.ClientSize.Width + toolbar.ExpandedWidth * 2 + pinWidth;
        ResizeWindow(wideWidth);
        VerifyExpanded();
        ResizeWindow(930);
        Require(folded.Visible && folded.Enabled && toolbar.ClientRectangle.Contains(folded.Bounds) &&
            toolbar.Controls.OfType<ResolutionComboBox>().All(combo => !combo.Visible) && destination.Right <= folded.Left,
            "The narrow multi-monitor toolbar did not fold next to the destination command.");
        ResizeWindow(wideWidth);
        VerifyExpanded();
        int center = toolbar.ClientSize.Width / 2 - pinWidth / 2;
        foreach (int offset in new[] { 0, center, toolbar.ClientSize.Width - pinWidth - 30 })
        {
            var gap = new Rectangle(offset, 0, pinWidth, toolbar.Height);
            toolbar.SetPinGap(gap);
            VerifyExpanded();
            var commands = toolbar.Controls.Cast<Control>().Where(command => command.Visible).ToArray();
            Require(commands.All(command => !gap.IntersectsWith(command.Bounds)), "Toolbar commands overlapped the full-screen pin.");
            if (offset == center)
                Require(commands.Any(command => command.Right <= gap.Left) && commands.Any(command => command.Left >= gap.Right),
                    "Centered full-screen controls did not use both sides.");
        }
        toolbar.SetPinGap(null);
        toolbar.SetRemoteResolutionCount(2);
        Require(toolbar.Controls.OfType<ResolutionComboBox>().Count(combo => combo.Visible) == 2,
            "Changing the count did not update the displayed selectors.");
        toolbar.SetRemoteResolutionCount(4);
        ResizeWindow(930);

        // A hosted (non-top-level) form re-lays out its children only when asked.
        void ResizeWindow(int width)
        {
            window.ClientSize = new Size(width, 500);
            window.PerformLayout();
            toolbar.PerformLayout();
        }

        void VerifyExpanded()
        {
            var fields = toolbar.Controls.OfType<ResolutionComboBox>().Where(combo => combo.Visible).OrderBy(combo => combo.Left).ToArray();
            Require(!folded.Visible && fields.Length == 4 && destination.Right <= fields[0].Left &&
                fields.All(combo => toolbar.ClientRectangle.Contains(combo.Bounds)) &&
                fields.Select(combo => combo.SelectedItem).SequenceEqual(original.Cast<object>()),
                "The wide toolbar did not expand the four resolutions in order beside the destination command. " +
                $"folded={folded.Visible} toolbar={toolbar.ClientRectangle} destination={destination.Bounds} fields=" +
                string.Join(" ", fields.Select(combo => $"{combo.Bounds}:{combo.SelectedItem}")) +
                $" expanded={toolbar.ExpandedWidth} width={toolbar.ClientSize.Width}");
        }

        var screenMenu = (ContextMenuStrip)typeof(SessionWindow).GetField("_monitorResolutionMenu", flags)!.GetValue(window)!;
        folded.PerformClick();
        Require(screenMenu.Visible && screenMenu.SourceControl == folded && screenMenu.Items.OfType<ToolStripMenuItem>()
                .Select(item => item.Text).SequenceEqual(original.Select((size, index) => $"画面 {index + 1} の解像度（{size}）")),
            "The compact menu did not present every current monitor resolution in order.");
        Require(screenMenu.Items.OfType<ToolStripMenuItem>().All(item => Choices(item).Any(choice => choice.Text!.StartsWith(chosen.ToString(), StringComparison.Ordinal)) &&
                Choices(item).All(choice => choice.Text != ResolutionComboBox.AutomaticChoice)),
            "The compact menu did not preserve the favorite resolution choices.");
        CancelChange(Choices((ToolStripMenuItem)screenMenu.Items[1]).Single(item => item.Text!.StartsWith(chosen.ToString(), StringComparison.Ordinal)).PerformClick,
            "画面 2 の解像度　900 × 700 → 1024 × 768");
        screenMenu.Close();
        folded.PerformClick();
        Require(screenMenu.Items[1].Text == "画面 2 の解像度（900 × 700）" && window.HasConnection,
            "Cancelling the resolution change did not restore the live value.");
        screenMenu.Close();
        CancelChange(() =>
        {
            UseModal<FullScreenDestinationEditor>(destination.PerformClick, editor =>
            {
                ControlOf<NumericUpDown>(editor).Value = 2;
                ((Button)editor.AcceptButton!).PerformClick();
            });
            Application.DoEvents();
        }, "リモート画面の枚数　4枚 → 2枚");
        Require(window.HasConnection && view.MonitorLayout.Monitors.Length == 4,
            "Cancelling a monitor-count change interrupted the live configuration.");

        window.ClientSize = new Size(245, 500);
        var menu = (ContextMenuStrip)typeof(SessionToolRow).GetField("_menu", flags)!.GetValue(toolbar)!;
        var more = ButtonNamed(toolbar, "その他");
        Require(folded.Visible && more.Visible, "The dedicated resolution menu did not remain on the toolbar.");
        more.PerformClick();
        Require(menu.Items.OfType<ToolStripMenuItem>().All(item => item.Text != "解像度"),
            "The resolution aid was duplicated in Other.");
        menu.Close();
        folded.PerformClick();
        Require(screenMenu.Visible && screenMenu.SourceControl == folded && screenMenu.Items.Count == 4,
            "The narrow toolbar did not preserve all resolutions at the original anchor.");
        var fourth = (ToolStripMenuItem)screenMenu.Items[3];
        var all = fourth.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == ResolutionComboBox.ShowAllChoice);
        var option = all.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text!.StartsWith("1280 × 960", StringComparison.Ordinal));
        CancelChange(option.PerformClick, "画面 4 の解像度　1200 × 900 → 1280 × 960");
        screenMenu.Close();

        var displayMenu = (ContextMenuStrip)typeof(SessionWindow).GetField("_dualLayoutMenu", flags)!.GetValue(window)!;
        RequireMenuShape(displayMenu, ["すべての画面", "-", .. original.Select((size, index) => $"画面 {index + 1}（{size}）"),
            "-", "2画面を表示", "3画面を表示"], "four remote screens");
        var pairs = displayMenu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "2画面を表示").DropDownItems;
        var oneAndThree = pairs.OfType<ToolStripMenuItem>().Single(item => item.Text ==
            $"画面 1（{original[0]}） ＋ 画面 3（{original[2]}）");
        oneAndThree.PerformClick();
        var shown = view.Projections().ToArray();
        Require(window.HasConnection && oneAndThree.Checked && shown.Select(item => item.Source)
            .SequenceEqual([layout.Source(0), layout.Source(2)]) &&
            shown[0].Destination.Right < shown[1].Destination.Left,
            "Switching to screens 1 and 3 either reconnected, projected screen 2, or changed the original arrangement.");
        var outputs = SessionWindow.BuildFullScreenOutputs(monitors, new[] { 0, 2 });
        using var region = SessionWindow.BuildFullScreenRegion(outputs, Point.Empty);
        Require(region.IsVisible(20, 20) && region.IsVisible(1620, 20) && !region.IsVisible(820, 20) &&
            outputs.Length == 2, "Full screen did not release the unselected local output.");
        displayMenu.Items[0].PerformClick();
        Require(view.Projections().Count() == 4 && window.HasConnection, "Restoring all screens interrupted the session.");
        using var vertical = new DualMonitorView(EmbeddedMonitorLayout.FromGeometry([new(0, 0, 800, 600),
            new(0, 600, 700, 500), new(0, 1100, 600, 480)], [true, true, true])) { Size = new Size(800, 600) };
        vertical.SelectMonitors([0, 2]);
        Require(vertical.Projections().ToArray() is [var top, var bottom] && top.Destination.Bottom < bottom.Destination.Top,
            "A vertical selection changed the relative positions of the source screens.");

        var updated = EmbeddedMonitorLayout.FromSession(selection, new Size(640, 480), [null, chosen, null, null], monitors);
        Require(updated.Monitors.Select(m => new ResolutionPreset(m.Width, m.Height)).SequenceEqual([original[0], chosen, original[2], original[3]]) &&
            selection.Displays![1].Resolution == original[1], "A single monitor override changed the other sizes or the saved profile.");
        var virtualPair = EmbeddedMonitorLayout.FromSession(new(MonitorMode.EmbeddedDual), new Size(800, 600), [null, chosen], []);
        Require(virtualPair.Monitors.SequenceEqual([new Rectangle(0, 0, 800, 600), new Rectangle(800, 0, 1024, 768)]),
            "The virtual pair did not preserve independently selected sizes.");
        using var single = new SessionWindow(profile with { Monitors = selection with { Displays = [selection.Displays![0]] } },
            profile.Options, false, _ => { }, (_, _) => false, () => { }, store);
        typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(single, true);
        single.Show();
        var singleToolbar = ControlOf<SessionToolRow>(single);
        Require(singleToolbar.Controls.OfType<ResolutionComboBox>().Count(combo => combo.Visible) == 1 &&
            !ButtonNamed(singleToolbar, "解像度").Visible,
            "A single screen should retain its directly editable resolution field.");
        // Three screens list the pairs directly after a second line; two screens have no combinations and no trailing line.
        var four = typeof(SessionWindow).GetField("_dualView", flags)!.GetValue(window);
        foreach (var rectangles in new[]
        {
            new[] { new Rectangle(0, 0, 800, 600), new Rectangle(800, 0, 900, 700), new Rectangle(1700, 0, 1000, 800) },
            new[] { new Rectangle(0, 0, 800, 600), new Rectangle(800, 0, 900, 700) }
        })
        {
            using var smaller = new DualMonitorView(EmbeddedMonitorLayout.FromGeometry(rectangles,
                rectangles.Select(_ => true).ToArray()));
            typeof(SessionWindow).GetField("_dualView", flags)!.SetValue(window, smaller);
            typeof(SessionWindow).GetMethod("UpdateRemoteMonitorCommands", flags)!.Invoke(window, null);
            string[] screens = rectangles.Select((bounds, index) => $"画面 {index + 1}（{bounds.Width} × {bounds.Height}）").ToArray();
            string[] expected = rectangles.Length == 3
                ? ["すべての画面", "-", .. screens, "-", $"{screens[0]} ＋ {screens[1]}", $"{screens[0]} ＋ {screens[2]}", $"{screens[1]} ＋ {screens[2]}"]
                : ["すべての画面", "-", .. screens];
            RequireMenuShape(displayMenu, expected, $"{rectangles.Length} remote screens");
            var second = displayMenu.Items.OfType<ToolStripMenuItem>().ElementAt(2);
            second.PerformClick();
            Require(second.Checked && displayMenu.Items.OfType<ToolStripMenuItem>().Count(item => item.Checked) == 1,
                "Choosing a screen after a separator did not keep a single checked choice.");
            displayMenu.Items[0].PerformClick();
        }
        typeof(SessionWindow).GetField("_dualView", flags)!.SetValue(window, four);
        Console.WriteLine("PASS Compact per-monitor resolution menu, narrow overflow, current values and reconnect cancellation");

        static void RequireMenuShape(ContextMenuStrip menu, string[] expected, string context)
        {
            string[] actual = menu.Items.Cast<ToolStripItem>().Select(item => item is ToolStripSeparator ? "-" : item.Text ?? "").ToArray();
            Require(actual.SequenceEqual(expected) && menu.Items.OfType<ToolStripSeparator>().All(line => !line.CanSelect),
                $"The display menu for {context} was not grouped by single separators: {string.Join(" | ", actual)}");
        }

        static IEnumerable<ToolStripMenuItem> Choices(ToolStripMenuItem screen) => screen.DropDownItems.OfType<ToolStripMenuItem>()
            .Where(group => group.Text != ResolutionComboBox.ShowAllChoice)
            .SelectMany(group => group.DropDownItems.OfType<ToolStripMenuItem>());

        static void CancelChange(Action apply, string details) => UseModal<NoticeDialog>(apply, dialog =>
        {
            Require(dialog.AcceptButton is Button { Text: "再接続" } accept && dialog.ActiveControl == accept,
                "The reconnect action was not the default and initially focused.");
            Require(Children(dialog).OfType<Label>().Any(label => label.Text.Contains(details, StringComparison.Ordinal)),
                "The reconnect prompt did not identify the intended screen and both resolutions.");
            ((Button)dialog.CancelButton!).PerformClick();
        });
    }

    private static void VerifyDisplayConfigurationEditor(MainForm owner)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var monitors = new[]
        {
            new DesktopMonitor("left", new Rectangle(-800, 0, 800, 1200), false, 1),
            new DesktopMonitor("primary", new Rectangle(0, 0, 1920, 1080), true, 2),
            new DesktopMonitor("right", new Rectangle(1920, 240, 1280, 720), false, 3)
        };
        var layout = EmbeddedMonitorLayout.Legacy(new Size(800, 600));
        var resolution = new ResolutionPreset(1280, 720);
        var presets = new ResolutionPresetStore();
        presets.SaveChoices(presets.List(), [resolution], favoritesOnly: true);
        using var editor = new FullScreenDestinationEditor(monitors, [monitors[0], monitors[2]], 0, layout,
            new ResolutionPreset(800, 600), presets);
        UseModal<FullScreenDestinationEditor>(() => editor.ShowDialog(owner), form =>
        {
            form.CreateControl();
            form.PerformLayout();
            var count = ControlOf<NumericUpDown>(form, input => input.AccessibleName == "リモート画面の枚数");
            var remote = ControlOf<Panel>(form, panel => panel.AccessibleName == "リモート画面の配置");
            var local = ControlOf<Panel>(form, panel => panel.AccessibleName == "最大化時のモニター");
            var sizes = ControlOf<ResolutionComboBox>(form);
            var remoteBounds = remote.RectangleToScreen(remote.ClientRectangle);
            var localBounds = local.RectangleToScreen(local.ClientRectangle);
            Require(count.Value == 2 && count.Maximum == VirtualMonitorLimits.MaximumCount && remote.Width >= 480 && local.Width >= 480 &&
                remote.Height >= 130 && local.Height >= 160 && remoteBounds.Bottom < localBounds.Top,
                $"The two monitor diagrams are missing, too small or overlap: remote={remoteBounds}, local={localBounds}.");
            var left = ButtonNamed(remote, "画面 1");
            var right = ButtonNamed(remote, "画面 2");
            Require(left.Right <= right.Left && left.Width >= 90 && right.Width >= 90 &&
                remote.ClientRectangle.Contains(left.Bounds) && remote.ClientRectangle.Contains(right.Bounds),
                "The initial remote screen layout was not drawn in the diagram.");

            count.Value = 4;
            var fourth = ButtonNamed(remote, "画面 4");
            Require(remote.Controls.Count == 4 && remote.ClientRectangle.Contains(fourth.Bounds) && fourth.Width >= 75,
                "Adding two screens did not populate the diagram.");
            fourth.PerformClick();
            Require(sizes.AccessibleDescription == "画面 4 の解像度" && sizes.Items.Contains(resolution),
                "Choosing a remote tile did not select its resolution control.");
            sizes.SelectedItem = resolution;
            typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", flags)!.Invoke(sizes, [EventArgs.Empty]);
            ButtonNamed(local, "モニター 3").PerformClick();
            var details = ControlOf<Label>(form, label => label.AccessibleName == "選択中の画面と表示先");
            Require(details.Text.Contains(resolution.ToString(), StringComparison.Ordinal) &&
                details.Text.Contains("モニター 3", StringComparison.Ordinal) &&
                ButtonNamed(local, "モニター 3").Text.Contains("画面 4", StringComparison.Ordinal),
                "The draft resolution and local destination did not update the diagram and its details.");
            ((Button)form.AcceptButton!).PerformClick();
        });
        var result = editor.LayoutResult ?? throw new InvalidOperationException("The editor did not return a remote layout.");
        Require(editor.Result.SequenceEqual(["left", "right", "primary", "right"]) && result.Resolutions.Length == 4 &&
            result.Resolutions[3] == resolution, "The dialog result lost a resolution or a monitor assignment.");
        Require(result.WithResolutions([resolution]).Frame.Size == new Size(1280, 720),
            "Reducing the display configuration to a single screen returned invalid geometry.");
        using var regular = new FullScreenDestinationEditor(monitors, [monitors[1]], 0, null, new(1024, 768), presets);
        UseModal<FullScreenDestinationEditor>(() => regular.ShowDialog(owner), form =>
        {
            var count = ControlOf<NumericUpDown>(form, input => input.AccessibleName == "リモート画面の枚数");
            Require(count.Enabled && count.Value == 1 && count.Maximum == VirtualMonitorLimits.MaximumCount, "An ActiveX session cannot add monitors.");
            count.Value = 2;
            Require(form.MoveRemoteScreen(1, new Point(214, -768)), "Dragging one monitor above the primary was refused.");
            ButtonNamed(form, "画面 2").PerformClick();
            ButtonNamed(form, "モニター 3").PerformClick();
            ((Button)form.AcceptButton!).PerformClick();
        });
        Require(regular.LayoutResult?.Monitors.SequenceEqual([new Rectangle(0, 0, 1024, 768),
                new Rectangle(214, -768, 1024, 768)]) == true &&
            regular.Result.SequenceEqual(["primary", "right"]), "The two-screen drag lost its offset or changed the other destination.");
        Console.WriteLine("PASS Upper and lower diagrams, monitor count, per-screen resolution and four-way destination editing");
    }
}
