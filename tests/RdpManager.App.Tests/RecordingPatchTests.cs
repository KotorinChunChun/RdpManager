using System.Diagnostics;
using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.Recording;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static void VerifyRecordingSelectionAndHistory(MainForm owner, string root)
    {
        Rectangle[] screens = [new(0, 0, 320, 240), new(320, 0, 280, 215), new(600, 0, 272, 204)];
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string folder = Path.Combine(root, "saved-recordings");
        string historyFolder = Path.Combine(root, "recording-index");
        var history = new LastRecordingStore(historyFolder);
        var profile = new Profile { Name = "試験:PC/?", Host = "fixture.invalid" };
        var options = new RecordingOptions(folder, RecordingFormat.Apng, 5, false, ScreenMask: 5);
        using (var editor = new RecordingEditor(profile.Name, false, null, "FFmpegのない試験", [], null, monitors: screens))
        {
            UseModal<RecordingEditor>(() => editor.ShowDialog(owner), form =>
            {
                var chosen = ControlOf<CheckedListBox>(form);
                var format = ControlOf<ComboBox>(form, input => input.AccessibleName == "形式");
                Require(format.SelectedIndex == (int)RecordingFormat.Mp4 && chosen.CheckedItems.Count == 3 && chosen.Visible,
                    "The manual defaults do not offer MP4 and all screens.");
                for (int index = 0; index < 3; index++) chosen.SetItemChecked(index, false);
                format.SelectedIndex = (int)RecordingFormat.Apng;
                ((Button)form.AcceptButton!).PerformClick();
                Require(form.Visible && form.Result is null, "Manual recording started with no screens.");
                chosen.SetItemChecked(0, true);
                chosen.SetItemChecked(2, true);
                ControlOf<TextBox>(form, input => input.AccessibleName == "保存先").Text = folder;
                ((Button)form.AcceptButton!).PerformClick();
            });
            Require(editor.Result?.ScreenMask == 5, "The manual editor did not preserve screens 1 and 3.");
        }
        using (var editor = new RecordingEditor(profile.Name, false, null, null, [], null, configureAuto: true, monitors: screens))
            Require(ControlOf<CheckBox>(editor, input => input.Text == "ポインターを含める").Checked,
                "A new automatic configuration defaults to hiding the pointer.");
        using (var editor = new RecordingEditor(profile.Name, false, null, null, [], null, configureAuto: true,
            saved: options.ToPreference(), monitors: screens))
            Require(!ControlOf<CheckBox>(editor, input => input.Text == "ポインターを含める").Checked &&
                ControlOf<CheckedListBox>(editor).CheckedIndices.Cast<int>().SequenceEqual([0, 2]),
                "Saved automatic recording choices were not restored.");

        using var firstView = new DualMonitorView(EmbeddedMonitorLayout.FromGeometry(screens, [true, true, true]));
        using var laterView = new DualMonitorView(firstView.MonitorLayout);
        using var missing = new DualMonitorView(EmbeddedMonitorLayout.FromGeometry(screens[..2], [true, true]));
        foreach (var view in new[] { firstView, laterView, missing })
            typeof(DualMonitorView).GetField("_hasFrame", flags)!.SetValue(view, true);
        var firstResults = new System.Collections.Concurrent.ConcurrentBag<SavedRecording>();
        var secondResults = new System.Collections.Concurrent.ConcurrentBag<SavedRecording>();
        RecordingSession NewRecording(Action<SavedRecording> completed, Profile target) =>
            new(options, completed, () => owner.Bounds, owner.Bounds, target, [0, 2]);
        var first = NewRecording(firstResults.Add, profile);
        var second = NewRecording(secondResults.Add, profile);
        var other = NewRecording(_ => { }, profile with { Id = Guid.NewGuid() });
        Require(first.Directory == second.Directory && other.Directory != first.Directory &&
            Path.GetFileName(first.Directory).StartsWith("試験_PC__", StringComparison.Ordinal),
            "Recording folders did not group by profile id or sanitize the name.");
        firstView.SelectMonitor(1);
        first.Sample(firstView);
        first.Sample(missing);
        Require(first.IsPaused, "Recording substituted another screen when selected screen 3 was removed.");
        first.Sample(laterView);
        second.Sample(firstView);
        string[][] errors = Task.WhenAll(first.FinishAsync(), second.FinishAsync(), other.FinishAsync()).GetAwaiter().GetResult();
        Require(errors.All(result => result.Length == 0), "A selected recording failed when another recording used the same folder.");
        var all = firstResults.Concat(secondResults).SelectMany(item => item.Files).ToArray();
        Require(all.Length == 6 && all.Select(item => item.Path).Distinct().Count() == 6 &&
            all.All(item => item.Screen is 1 or 3 &&
                Path.GetFileName(item.Path).Contains($"_画面{item.Screen}", StringComparison.Ordinal)),
            "A simultaneous recording was overwritten or screen numbers changed.");
        foreach (var item in all)
        {
            using var image = Image.FromFile(item.Path);
            Require(image.Size == screens[item.Screen - 1].Size, "The recorded image did not preserve its source dimensions.");
        }

        var newResult = secondResults.Single();
        var oldSegment = firstResults.Single(item => item.Part == 2);
        string[] Paths(SavedRecording item) => item.Files.Select(file => file.Path).ToArray();
        history.Save(profile.Id, newResult.Part, Paths(newResult), newResult.Started);
        history.Save(profile.Id, oldSegment.Part, Paths(oldSegment), oldSegment.Started);
        Require(new LastRecordingStore(historyFolder).ExistingFiles(profile.Id).SequenceEqual(Paths(newResult)) &&
            Paths(oldSegment).All(file => file.EndsWith("_区間02.apng", StringComparison.Ordinal)),
            "A late interval from an older recording superseded the newer one.");
        foreach (string path in Paths(newResult)) File.Delete(path);
        Require(history.ExistingFiles(profile.Id).Length == 0 && history.ExistingFolder(profile.Id) == first.Directory,
            "The folder is no longer available after removing the recording files.");
        Console.WriteLine("PASS Manual MP4 defaults, automatic pointer setting, screens 1 and 3, stable folders and latest recording history");
    }

    private static void VerifyRecordingIndependentMp4(string root)
    {
        string directory = Path.Combine(root, "multi-mp4");
        Directory.CreateDirectory(directory);
        string ffmpeg = FfmpegRecording.Find();
        string occupied = Path.Combine(directory, "画面01-区間001.mp4");
        string copied = Path.Combine(directory, "画面02-区間001.mp4");
        byte[] existing = "Existing test file"u8.ToArray();
        File.WriteAllBytes(occupied, existing);

        var dimensions = new Size(80, 60);
        var options = new RecordingOptions(directory, RecordingFormat.Mp4, 30, false, Ffmpeg: ffmpeg);
        SavedRecording? delivered = null;
        var segment = new RecordingSegment(directory, 1, options, [dimensions, dimensions], result => delivered = result);
        segment.Sample(screen => FixtureFrame(dimensions, screen == 1));
        string[] errors = segment.Seal().GetAwaiter().GetResult();

        Require(errors is [var error] && error.Contains(Path.GetFileName(occupied), StringComparison.Ordinal) &&
            File.ReadAllBytes(occupied).AsSpan().SequenceEqual(existing),
            "The rejected save was not attributed to the occupied destination or it altered the existing file.");
        Require(File.Exists(occupied + ".in-progress") &&
            delivered?.Files is [{ Screen: 2, PreviewPng.Length: > 8 } saved] &&
            saved.Path == copied && File.Exists(copied),
            "A blocked final path prevented the other screen from saving or was presented as a success.");
        string ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        using var media = Probe(ffprobe, copied, "-show_streams");
        var stream = media.RootElement.GetProperty("streams").EnumerateArray().Single();
        Require(stream.GetProperty("codec_type").GetString() == "video" &&
            stream.GetProperty("width").GetInt32() == dimensions.Width &&
            stream.GetProperty("height").GetInt32() == dimensions.Height, "The second screen MP4 lost dimensions or gained an audio track.");
        byte[] decoded = RunEncoder(ffmpeg, "-i", copied, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1");
        Require(decoded.Length == dimensions.Width * dimensions.Height * 4, "The saved second screen has no decodable frame.");
        Console.WriteLine("PASS An occupied screen 1 MP4 leaves its destination intact and only screen 2 is delivered and decodable.");
    }

    private static void VerifyRecordingAudioRecovery(string root)
    {
        string ffmpeg = FfmpegRecording.Find();
        string ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        string directory = Path.Combine(root, "recording-audio-recovery");
        Directory.CreateDirectory(directory);
        string pcm = Path.Combine(directory, "fixture.pcm");
        string wav = Path.Combine(directory, "fixture.wav");
        _ = RunEncoder(ffmpeg, "-f", "lavfi", "-i", "sine=frequency=770:sample_rate=48000:duration=0.25",
            "-ac", "2", "-f", "s16le", pcm);
        _ = RunEncoder(ffmpeg, "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000:duration=0.25",
            "-c:a", "pcm_s16le", wav);
        byte[] audio = File.ReadAllBytes(pcm);
        var size = new Size(80, 60);

        foreach (var (count, block) in new[] { (1, true), (2, true), (1, false) })
        {
            string folder = Path.Combine(directory, $"case-{count}-{block}");
            Directory.CreateDirectory(folder);
            string first = Path.Combine(folder, "画面01-区間001.mp4");
            string blockedFile = first + ".audio-in-progress";
            string material = Path.Combine(folder, ".audio-001.pcm");
            if (block) File.WriteAllText(blockedFile, "existing fixture");
            var options = new RecordingOptions(folder, RecordingFormat.Mp4, 30, false, RemoteAudio: true, Ffmpeg: ffmpeg);
            SavedRecording? delivered = null;
            var segment = new RecordingSegment(folder, 1, options, Enumerable.Repeat(size, count).ToArray(), result => delivered = result);
            segment.Sample(index => FixtureFrame(size, index == 1));
            segment.AppendRemoteAudio(audio);
            string[] errors = segment.Seal().GetAwaiter().GetResult();

            Require(delivered?.Files.Length == count, "A mux failure prevented fallback video or a different screen from being saved.");
            for (int index = 0; index < count; index++)
            {
                var file = delivered!.Files[index];
                using var info = Probe(ffprobe, file.Path, "-show_streams");
                var streams = info.RootElement.GetProperty("streams").EnumerateArray();
                Require(streams.Count(stream => stream.GetProperty("codec_type").GetString() == "audio") == (block && index == 0 ? 0 : 1),
                    "The failing and successful screens did not produce the expected audio tracks.");
                Require(RunEncoder(ffmpeg, "-i", file.Path, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1").Length ==
                    size.Width * size.Height * 4, "The saved screen MP4 did not contain decodable video.");
            }

            if (block)
            {
                Require(errors.Any(error => error.Contains("音声を追加できませんでした", StringComparison.Ordinal)) &&
                    errors.Any(error => error.Contains(material, StringComparison.Ordinal)) &&
                    File.ReadAllText(blockedFile) == "existing fixture" &&
                    File.ReadAllBytes(material).AsSpan().EndsWith(audio),
                    "The mux failure did not report and preserve the original audio and existing file.");
                string remuxed = Path.Combine(folder, "recovered.mp4");
                FfmpegRecording.Mux(ffmpeg, first, wav, material, remuxed, duration: 0.25);
                using var recovered = Probe(ffprobe, remuxed, "-show_streams");
                Require(recovered.RootElement.GetProperty("streams").EnumerateArray().Count(stream =>
                    stream.GetProperty("codec_type").GetString() == "audio") == 2, "The preserved media could not be remuxed with two audio tracks.");
                foreach (string track in new[] { "0:a:0", "0:a:1" })
                {
                    byte[] decoded = RunEncoder(ffmpeg, "-i", remuxed, "-map", track, "-f", "s16le", "pipe:1");
                    Require(decoded.Any(sampleByte => sampleByte != 0), "A recovered audio track was empty or silent.");
                }
            }
            else
                Require(errors.Length == 0 && !File.Exists(material), "A successful mux left a recovery file.");
        }
        Console.WriteLine("PASS MP4 single/partial multi-screen mux failures preserved decodable video and recoverable synthetic PCM; successful mux cleaned up.");
    }

    private static void VerifyRecordingNotificationPlacement(MainForm owner, string root)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string folder = Path.Combine(root, "recording-area");
        Directory.CreateDirectory(folder);
        var options = new RecordingOptions(folder, RecordingFormat.Apng, 5, false);
        var size = new Size(320, 240);
        var layout = EmbeddedMonitorLayout.Legacy(size);
        using var source = new DualMonitorView(layout);
        typeof(DualMonitorView).GetField("_hasFrame", flags)!.SetValue(source, true);

        var firstArea = new Rectangle(0, 0, 1280, 680);
        var secondArea = new Rectangle(1280, 0, 1600, 852);
        var scenarios = new[] { (Move: false, Hide: false), (Move: true, Hide: false), (Move: true, Hide: true) };
        foreach (var (move, hide) in scenarios)
        {
            Rectangle area = firstArea;
            SavedRecording? result = null;
            var recording = new RecordingSession(options, item => result = item, () => area, firstArea);
            recording.Sample(source);
            Rectangle expected = move ? secondArea : firstArea;
            area = expected;
            if (hide)
            {
                recording.Sample(source);
                area = Rectangle.Empty;
            }
            Require(recording.FinishAsync().GetAwaiter().GetResult().Length == 0 && result?.WorkingArea == expected,
                "Sealing did not use the latest visible work area or changed it after the window was hidden.");
        }
        Console.WriteLine("PASS CLI work areas: stop in place, move without another frame, and fall back after hiding.");

        Rectangle[] areas = Screen.AllScreens.OrderBy(screen => screen.Bounds.Left).Select(screen => screen.WorkingArea).Distinct().ToArray();
        if (areas.Length < 2)
            Console.WriteLine("SKIP Moving between physical monitors: Windows reports one work area.");

        var profile = new Profile { Name = "録画通知の検証", Host = "fixture.invalid", Options = new(800, 600, AudioChoice.Disabled, AudioChoice.Disabled) };
        using var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { },
            isTest: true, noticeHost: owner);
        typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
        window.ShowDetached();
        typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!.SetValue(window, true);
        typeof(SessionWindow).GetField("_dualView", flags)!.SetValue(window, source);
        void Place(Rectangle area)
        {
            window.Bounds = new Rectangle(area.Left + 24, area.Top + 24, Math.Min(700, area.Width - 48), Math.Min(560, area.Height - 48));
            Require(Screen.FromControl(window).WorkingArea == area, "The test window did not reach the requested monitor.");
        }
        try
        {
            foreach (var (move, hide) in scenarios.Where(scenario => !scenario.Move || areas.Length > 1))
            {
                if (!window.Visible) window.ShowDetached();
                Place(areas[0]);
                string output = window.StartRecording(options);
                string[] previous = Directory.GetFiles(output, "*.apng");
                Rectangle expected = move ? areas[1] : areas[0];
                if (move) Place(expected);
                if (hide)
                {
                    typeof(SessionWindow).GetMethod("CaptureRecordingTick", flags)!.Invoke(window, null);
                    window.Hide();
                    Place(areas[0]);
                }

                Task saving = (Task)typeof(SessionWindow).GetMethod("StopRecordingAsync", flags)!.Invoke(window, [null])!;
                var clock = Stopwatch.StartNew();
                CaptureToast? toast = null;
                while (clock.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Application.DoEvents();
                    toast = Application.OpenForms.OfType<CaptureToast>().FirstOrDefault(item => item.Visible &&
                        Children(item).OfType<Label>().Any(label => label.Text.Contains(output, StringComparison.Ordinal)));
                    if (toast is not null && saving.IsCompleted) break;
                    Thread.Sleep(15);
                }
                try
                {
                    Require(saving.IsCompleted && toast is not null, "The recording did not produce its completion notification.");
                    saving.GetAwaiter().GetResult();
                    int gap = toast!.LogicalToDeviceUnits(12);
                    Require(expected.Contains(toast.Bounds) && toast.Right == expected.Right - gap && toast.Bottom == expected.Bottom - gap,
                        $"Toast {toast.Bounds} was not at the bottom right of {expected} (moved {move}, hidden {hide}).");
                    Require(Directory.GetFiles(output, "*.apng").Except(previous).Count() == 2,
                        "The recorded test screens were not saved.");
                }
                finally { toast?.Close(); }
            }
            Console.WriteLine(areas.Length > 1
                ? "PASS Two Windows monitors: toast follows the screen and keeps the last visible monitor after hiding."
                : "PASS The notification window is at the bottom right of the actual Windows work area.");
        }
        finally
        {
            window.DisconnectAndClose();
        }
    }
}
