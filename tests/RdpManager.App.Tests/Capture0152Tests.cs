using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.Recording;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static void VerifyCapture0152(string root)
    {
        Rectangle[] grid = Enumerable.Range(0, 8).Select(i => new Rectangle(i % 4 * 1280, i / 4 * 720, 1280, 720)).ToArray();
        Rectangle[] row = Enumerable.Range(0, 8).Select(i => new Rectangle(i * 1280, 0, 1280, 720)).ToArray();
        Rectangle[] stairs = Enumerable.Range(0, 8).Select(i => new Rectangle(i * 800, i * 590, 800, 600)).ToArray();
        Require(CompositeCapture.Validate(grid, RecordingFormat.Mp4, sideLimit: 8192) == new Size(5120, 1440), "Eight-screen grid rejected.");
        ExpectSizeError(() => CompositeCapture.Validate(row, RecordingFormat.Mp4, sideLimit: 8192), "10240 × 720");
        ExpectSizeError(() => CompositeCapture.Validate(stairs, RecordingFormat.Apng, pixelLimit: 9_000_000), "6400 × 4730");

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Rectangle[] geometry = [new(-240, 0, 240, 200), new(0, 0, 200, 256)];
        var layout = EmbeddedMonitorLayout.FromGeometry(geometry, [true, true], primaryIndex: 1);
        using var view = new DualMonitorView(layout);
        var frame = (Bitmap)typeof(DualMonitorView).GetField("_frame", flags)!.GetValue(view)!;
        using (Graphics graphics = Graphics.FromImage(frame))
        {
            graphics.Clear(Color.Yellow);
            graphics.FillRectangle(Brushes.Red, layout.Source(0));
            graphics.FillRectangle(Brushes.Blue, layout.Source(1));
        }
        typeof(DualMonitorView).GetField("_hasFrame", flags)!.SetValue(view, true);
        using var expected = CompositeCapture.Snapshot(view, false);
        Require(expected.Size == new Size(440, 256) && expected.GetPixel(30, 230).ToArgb() == Color.Black.ToArgb(),
            "Composite snapshot did not clear unused pixels.");
        string ffmpeg = FfmpegRecording.Find();
        FfmpegRecording.CheckCompositeEncoderAsync(ffmpeg, expected.Size).GetAwaiter().GetResult();

        string folder = Path.Combine(root, "capture-0152");
        Directory.CreateDirectory(folder);
        var store = new CaptureHistoryStore(Path.Combine(folder, "history"));
        Guid profile = Guid.NewGuid();
        var selected = new RecordingOptions(folder, RecordingFormat.Apng, 5, false, ScreenIds: [layout.ScreenIds[1]]);
        Require(selected.ResolveScreens(layout).SequenceEqual([1]), "Changing primary reassigned the selected recording screen.");
        foreach (RecordingFormat format in Enum.GetValues<RecordingFormat>())
        {
            var options = new RecordingOptions(folder, format, format == RecordingFormat.Mp4 ? 30 : 5, false,
                Ffmpeg: ffmpeg, CombineScreens: true, Title: "試験:合成");
            SavedRecording? done = null;
            var area = new Rectangle(0, 0, 800, 600);
            var session = new RecordingSession(options, result => done = result, () => area, area);
            session.Sample(view);
            Require(session.FinishAsync().GetAwaiter().GetResult().Length == 0, $"Could not save composite {format}.");
            RecordingFile saved = done?.Files.Single() ?? throw new Exception("Missing notification.");
            Require(saved.Screen == 0 && saved.PreviewPng is { Length: > 8 } &&
                Path.GetFileNameWithoutExtension(saved.Path).EndsWith("全画面-区間001_試験_合成", StringComparison.Ordinal),
                "Composite filename, metadata or thumbnail was incorrect.");
            byte[] decoded = RunEncoder(ffmpeg, "-i", saved.Path, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1");
            Require(decoded.Length == expected.Width * expected.Height * 4, "Composite output lost the original bounds.");
            AssertPixel(decoded, 20, 20, Color.Red);
            AssertPixel(decoded, 300, 20, Color.Blue);
            AssertPixel(decoded, 30, 230, Color.Black);
            if (format == RecordingFormat.Apng)
                Require(decoded.AsSpan().SequenceEqual(RecordingSegment.ReadPixels(expected)), "APNG changed source pixels.");
            store.Add(profile, [new(saved.Path, DateTimeOffset.Now, done!.Title!, "全画面", true, saved.PreviewPng)]);
        }

        var reopened = new CaptureHistoryStore(Path.Combine(folder, "history"));
        CaptureHistoryEntry[] entries = reopened.Load(profile);
        Require(entries.Length == 3 && reopened.Load(Guid.NewGuid()).Length == 0 &&
            entries.All(item => item.IsRecording && item.Title == "試験:合成" && File.Exists(item.Path)),
            "Capture history lost metadata or leaked between profiles.");
        using var history = new CaptureHistoryDialog("Fixture", entries);
        history.Show();
        Application.DoEvents();
        var list = (ListView)typeof(CaptureHistoryDialog).GetField("_entries", flags)!.GetValue(history)!;
        Require(list.Items.Count == 3 && list.ClientSize.Height >= 200 && list.Items.Cast<ListViewItem>().All(item => item.ImageIndex >= 0),
            "The capture history has no visible list or thumbnail.");
        history.Close();

        void AssertPixel(byte[] pixels, int x, int y, Color color)
        {
            int offset = (y * expected.Width + x) * 4;
            Require(Math.Abs(pixels[offset] - color.B) <= 26 && Math.Abs(pixels[offset + 1] - color.G) <= 26 &&
                Math.Abs(pixels[offset + 2] - color.R) <= 26, "An output pixel did not correspond to the intended remote screen.");
        }

        static void ExpectSizeError(Func<Size> validate, string dimensions)
        {
            try { _ = validate(); }
            catch (InvalidDataException ex) when (ex.Message.Contains(dimensions) && ex.Message.Contains("画面別録画")) { return; }
            throw new Exception("Composite validation did not report its rejected dimensions.");
        }
    }

    private static void VerifyKeyFavorites0152(string root)
    {
        var store = new GlobalPreferenceStore(Path.Combine(root, "favorites-0152.json"));
        var favorite = new RemoteKeyFavorite("試験", (int)Keys.Right, RemoteKeyModifiers.Ctrl | RemoteKeyModifiers.Shift);
        store.Save(new GlobalPreferences { RemoteKeyFavorites = [favorite] });
        Require(store.Load().RemoteKeyFavorites is [var saved] && saved == favorite, "A favorite did not survive reloading.");
        int[] scans = RemoteKeyFavoriteEditor.Chord(favorite).Select(key => key.ScanCode).ToArray();
        var shortcut = RemoteKeyFavoriteEditor.Builtin(new("切り取り", (int)Keys.S, RemoteKeyModifiers.Win | RemoteKeyModifiers.Shift));
        Require(scans.SequenceEqual([0x1d, 0x2a, 0x14d]) && shortcut == RemoteShortcut.SnipRegion,
            $"Modifier order, extended scan codes, or special-key reuse was incorrect: [{string.Join(", ", scans)}], {shortcut}.");
        var profile = new Profile { Name = "Fixture", Host = "fixture.invalid" };
        using var session = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { },
            preferences: store.Load, saveRemoteKeyFavorites: items => store.Save(store.Load() with { RemoteKeyFavorites = items }));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var menu = (ContextMenuStrip)typeof(SessionWindow).GetField("_keyMenu", flags)!.GetValue(session)!;
        using var host = new Form();
        host.Show();
        menu.Show(host, new Point(20, 20));
        Application.DoEvents();
        var items = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "お気に入り").DropDownItems;
        Require(items.OfType<ToolStripMenuItem>().Select(item => item.Text).SequenceEqual(["試験", "登録…", "削除"]),
            "The existing key menu did not populate the saved favorite.");
        menu.Close();
        host.Close();
    }
}
